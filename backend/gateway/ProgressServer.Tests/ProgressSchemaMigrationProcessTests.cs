using System.Diagnostics;
using Npgsql;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressSchemaMigrationProcessTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    public Task InitializeAsync() => _postgres.StartAsync();
    public async Task DisposeAsync() => await _postgres.DisposeAsync();

    [Fact]
    public async Task FreshApplyAndReadOnlyStatusSucceedButExistingSchemaCannotBeOverwritten()
    {
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("status"));
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("status"));
        await SqlAsync("INSERT INTO trade_proof.player_root(user_id) VALUES('alice'); INSERT INTO trade_proof.wallet(user_id,balance) VALUES('alice',123);");
        Assert.Equal((0, "SchemaReady"), await RunAsync("apply"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("status"));
        Assert.Equal(123L, await ScalarAsync("SELECT balance FROM trade_proof.wallet WHERE user_id='alice';"));
    }

    [Fact]
    public async Task UnversionedTargetIsRejectedAndStatusCreatesNothing()
    {
        await SqlAsync("CREATE SCHEMA trade_proof; CREATE TABLE trade_proof.keep_data(value integer); INSERT INTO trade_proof.keep_data VALUES(42);");
        Assert.Equal((1, "EmptyTargetRequired"), await RunAsync("apply"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("status"));
        Assert.Equal(42, await ScalarAsync("SELECT value FROM trade_proof.keep_data;"));
        Assert.Equal(true, await ScalarAsync("SELECT to_regclass('trade_proof.player_root') IS NULL;"));
        Assert.Equal(true, await ScalarAsync("SELECT to_regclass('trade_proof.progress_schema_state') IS NULL;"));
    }

    [Fact]
    public async Task ExclusiveCutoverLockReturnsBusyWithoutCreatingSchema()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await using var t = await c.BeginTransactionAsync();
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('legacy-progress-import-cutover',0));", c, t))
            await gate.ExecuteNonQueryAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal((1, "CutoverBusy"), await RunAsync("apply", timeout.Token));
        Assert.Equal(true, await ScalarAsync("SELECT to_regclass('trade_proof.progress_schema_state') IS NULL;"));
    }

    [Theory]
    [InlineData("public")]
    [InlineData("trade_proof")]
    public async Task ExtensionOwnedObjectsAreAllowedAndDamagedSchemaIsNeverRepaired(string schema)
    {
        await SqlAsync($"CREATE SCHEMA IF NOT EXISTS {schema}; CREATE EXTENSION hstore WITH SCHEMA {schema};");
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("status"));
        await SqlAsync("ALTER TABLE trade_proof.wallet DROP CONSTRAINT wallet_balance_check;");
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("apply"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("status"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM pg_constraint WHERE conname='wallet_balance_check' AND connamespace='trade_proof'::regnamespace;"));
    }

    [Fact]
    public async Task NonExtensionTriggerOnExtensionRelationIsNotAnEmptyTarget()
    {
        await SqlAsync("""
            CREATE EXTENSION hstore;
            CREATE TABLE public.extension_relation(value integer);
            ALTER EXTENSION hstore ADD TABLE public.extension_relation;
            CREATE FUNCTION public.extension_trigger() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$;
            ALTER EXTENSION hstore ADD FUNCTION public.extension_trigger();
            CREATE TRIGGER unexpected_trigger BEFORE INSERT ON public.extension_relation FOR EACH ROW EXECUTE FUNCTION public.extension_trigger();
            """);
        Assert.Equal((1, "EmptyTargetRequired"), await RunAsync("apply"));
        Assert.Equal(true, await ScalarAsync("SELECT to_regclass('trade_proof.progress_schema_state') IS NULL;"));
    }

    [Fact]
    public async Task UsageAndInvalidConnectionDoNotExposeConnectionDetails()
    {
        Assert.Equal((2, "Usage: ProgressSchemaMigration status [--expect-version 1|2|3|4|5|6|7]|apply [--to-version 2|3|4|5|6|7]"), await RunAsync("unknown"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("status", default, null, "--expect-version", "3"));
        Assert.Equal((2, "Usage: ProgressSchemaMigration status [--expect-version 1|2|3|4|5|6|7]|apply [--to-version 2|3|4|5|6|7]"), await RunAsync("apply", default, null, "--to-version", "1"));
        Assert.Equal((3, "SchemaUnavailable"), await RunAsync("status", default, "invalid-connection-setting"));
    }

    [Fact]
    public async Task ExplicitV2UpgradeRequiresExactReadyV1AndThenConvergesAsANoop()
    {
        Assert.Equal((1, "UpgradeSourceRequired"), await RunAsync("apply", default, null, "--to-version", "2"));
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("status", default, null, "--expect-version", "2"));
        Assert.Equal((1, "CutoverStateRequired"), await RunAsync("apply", default, null, "--to-version", "2"));
        string v1AppliedAt = (string)(await ScalarAsync("SELECT applied_at::text FROM trade_proof.progress_schema_state WHERE id=1;"))!;
        await SetCutoverReadyAsync();

        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "2"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("status"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("apply"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("status", default, null, "--expect-version", "2"));
        string appliedAt = (string)(await ScalarAsync("SELECT applied_at::text FROM trade_proof.progress_schema_state WHERE id=1;"))!;
        Assert.NotEqual(v1AppliedAt, appliedAt);
        string rowCounts = (string)(await ScalarAsync("SELECT concat_ws(':',(SELECT count(*) FROM trade_proof.progress_schema_state),(SELECT count(*) FROM trade_proof.service_state),(SELECT count(*) FROM trade_proof.progress_cutover_state),(SELECT count(*) FROM trade_proof.progress_cutover_operation),(SELECT count(*) FROM trade_proof.player_root),(SELECT count(*) FROM trade_proof.session_registration),(SELECT count(*) FROM trade_proof.player_progress_consumer),(SELECT count(*) FROM trade_proof.player_zone_placement));"))!;
        Assert.Equal((0, "SchemaReady"), await RunAsync("apply", default, null, "--to-version", "2"));
        Assert.Equal(2, await ScalarAsync("SELECT schema_version FROM trade_proof.progress_schema_state WHERE id=1;"));
        Assert.Equal(1L, await ScalarAsync("SELECT generation FROM trade_proof.service_state WHERE id=1;"));
        Assert.Equal(appliedAt, await ScalarAsync("SELECT applied_at::text FROM trade_proof.progress_schema_state WHERE id=1;"));
        Assert.Equal(rowCounts, await ScalarAsync("SELECT concat_ws(':',(SELECT count(*) FROM trade_proof.progress_schema_state),(SELECT count(*) FROM trade_proof.service_state),(SELECT count(*) FROM trade_proof.progress_cutover_state),(SELECT count(*) FROM trade_proof.progress_cutover_operation),(SELECT count(*) FROM trade_proof.player_root),(SELECT count(*) FROM trade_proof.session_registration),(SELECT count(*) FROM trade_proof.player_progress_consumer),(SELECT count(*) FROM trade_proof.player_zone_placement));"));
        Assert.Equal(true, await ScalarAsync("SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema='trade_proof' AND table_name='session_registration' AND column_name='auth_session_id');"));
    }

    [Fact]
    public async Task ExplicitV3UpgradeRequiresExactReadyV2CreatesPendingAndConvergesAsANoop()
    {
        Assert.Equal((1, "UpgradeSourceRequired"), await RunAsync("apply", default, null, "--to-version", "3"));
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("apply", default, null, "--to-version", "3"));
        await SetCutoverReadyAsync();
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "2"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("status", default, null, "--expect-version", "3"));

        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "3"));
        Assert.Equal(3, await ScalarAsync("SELECT schema_version FROM trade_proof.progress_schema_state WHERE id=1;"));
        Assert.Equal(2L, await ScalarAsync("SELECT generation FROM trade_proof.service_state WHERE id=1;"));
        Assert.Equal("Pending", await ScalarAsync("SELECT state FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.Equal(true, await ScalarAsync("SELECT operation_id IS NULL AND source_manifest_sha256 IS NULL AND batch_manifest_sha256 IS NULL AND started_at IS NULL AND ready_at IS NULL FROM trade_proof.guild_cutover_state WHERE id=1;"));
        string appliedAt = (string)(await ScalarAsync("SELECT applied_at::text FROM trade_proof.progress_schema_state WHERE id=1;"))!;
        string rows = (string)(await ScalarAsync("SELECT concat_ws(':',(SELECT count(*) FROM trade_proof.progress_schema_state),(SELECT count(*) FROM trade_proof.service_state),(SELECT count(*) FROM trade_proof.guild_state),(SELECT count(*) FROM trade_proof.guild_member),(SELECT count(*) FROM trade_proof.guild_command_result),(SELECT count(*) FROM trade_proof.guild_cutover_state),(SELECT count(*) FROM trade_proof.guild_import_marker));"))!;
        Assert.Equal((0, "SchemaReady"), await RunAsync("apply", default, null, "--to-version", "3"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("status", default, null, "--expect-version", "3"));
        Assert.Equal(2L, await ScalarAsync("SELECT generation FROM trade_proof.service_state WHERE id=1;"));
        Assert.Equal(appliedAt, await ScalarAsync("SELECT applied_at::text FROM trade_proof.progress_schema_state WHERE id=1;"));
        Assert.Equal(rows, await ScalarAsync("SELECT concat_ws(':',(SELECT count(*) FROM trade_proof.progress_schema_state),(SELECT count(*) FROM trade_proof.service_state),(SELECT count(*) FROM trade_proof.guild_state),(SELECT count(*) FROM trade_proof.guild_member),(SELECT count(*) FROM trade_proof.guild_command_result),(SELECT count(*) FROM trade_proof.guild_cutover_state),(SELECT count(*) FROM trade_proof.guild_import_marker));"));

        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await SqlAsync("UPDATE trade_proof.guild_cutover_state SET state='Importing',operation_id='00000000-0000-0000-0000-000000000099',source_manifest_sha256='" + hash + "',batch_manifest_sha256='" + hash + "',started_at=clock_timestamp() WHERE id=1; UPDATE trade_proof.guild_cutover_state SET state='Ready',ready_at=clock_timestamp() WHERE id=1;");
        string readyTuple = (string)(await ScalarAsync("SELECT concat_ws('|',id,state,operation_id::text,source_manifest_sha256,batch_manifest_sha256,started_at::text,ready_at::text,updated_at::text) FROM trade_proof.guild_cutover_state WHERE id=1;"))!;
        PostgresException delete = await Assert.ThrowsAsync<PostgresException>(() => SqlAsync("DELETE FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.Equal("23514", delete.SqlState);
        Assert.Equal(readyTuple, await ScalarAsync("SELECT concat_ws('|',id,state,operation_id::text,source_manifest_sha256,batch_manifest_sha256,started_at::text,ready_at::text,updated_at::text) FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("status", default, null, "--expect-version", "3"));
    }

    [Fact]
    public async Task V3UpgradeRejectsOpenPlacementsAndRollsBackOnGenerationOverflow()
    {
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        await SetCutoverReadyAsync();
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "2"));
        await SqlAsync("INSERT INTO trade_proof.player_root(user_id) VALUES('v3-placement-user'); INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state) VALUES('v3-placement-user','00000000-0000-0000-0000-000000000090',1,'zone','Zone','Prepared');");
        Assert.Equal((1, "PlacementDrainRequired"), await RunAsync("apply", default, null, "--to-version", "3"));
        await AssertV2ShapeAsync();
        await SqlAsync("DELETE FROM trade_proof.player_zone_placement; UPDATE trade_proof.service_state SET generation=9223372036854775807 WHERE id=1;");
        Assert.Equal((1, "GenerationExhausted"), await RunAsync("apply", default, null, "--to-version", "3"));
        await AssertV2ShapeAsync(long.MaxValue);
    }

    [Fact]
    public async Task ExplicitV4UpgradePreservesClosedPlacementsAndPinsTheSwitchReceiptSchema()
    {
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        await SetCutoverReadyAsync();
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "2"));
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "3"));
        await SetGuildReadyAsync();
        await SqlAsync("INSERT INTO trade_proof.player_root(user_id) VALUES('v4-preserved'); INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state,final_event_sequence,close_reason) VALUES('v4-preserved','00000000-0000-0000-0000-000000000094',1,' zone ',' Zone ','Closed',0,'Sealed');");

        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "4"));
        Assert.Equal(4, await ScalarAsync("SELECT schema_version FROM trade_proof.progress_schema_state WHERE id=1;"));
        Assert.Equal(3L, await ScalarAsync("SELECT generation FROM trade_proof.service_state WHERE id=1;"));
        Assert.Equal(true, await ScalarAsync("SELECT to_regclass('trade_proof.player_zone_switch_result') IS NOT NULL;"));
        Assert.Equal(" zone | Zone ", await ScalarAsync("SELECT zone_id || '|' || zone_name FROM trade_proof.player_zone_placement WHERE user_id='v4-preserved';"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("status", default, null, "--expect-version", "4"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("apply", default, null, "--to-version", "4"));
    }

    [Fact]
    public async Task ExplicitV5UpgradeIsStrictlyV4ToV5AndBackfillsConsumerHighWater()
    {
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        await SetCutoverReadyAsync();
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "2"));
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "3"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("apply", default, null, "--to-version", "5"));
        await SetGuildReadyAsync();
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "4"));
        await SqlAsync("INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES('v5-consumer',1); INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES('v5-consumer','auth-v3:00000000-0000-0000-0000-000000000501',1,'00000000-0000-0000-0000-000000000501'); INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('v5-consumer',1,'00000000-0000-0000-0000-000000000501',7,'00000000-0000-0000-0000-000000000502','gateway-v5',1);");

        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "5"));
        Assert.Equal(5, await ScalarAsync("SELECT schema_version FROM trade_proof.progress_schema_state WHERE id=1;"));
        Assert.Equal(4L, await ScalarAsync("SELECT generation FROM trade_proof.service_state WHERE id=1;"));
        Assert.Equal(7L, await ScalarAsync("SELECT last_consumer_epoch FROM trade_proof.player_progress_consumer_epoch WHERE user_id='v5-consumer';"));
        Assert.Equal(true, await ScalarAsync("SELECT to_regclass('trade_proof.player_lifecycle_recovery_claim') IS NOT NULL AND to_regclass('trade_proof.player_lifecycle_recovery_completion') IS NOT NULL;"));
        await SqlAsync("INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES('v5-claim',1); INSERT INTO trade_proof.player_lifecycle_recovery_claim(user_id,recovery_id,original_authority_key,original_authority_sha256,original_auth_session_id,original_session_epoch,original_consumer_epoch,original_placement_id,original_zone_id,original_zone_name,recovery_epoch,gateway_instance_id,routing_owner_fencing_token,sidecar_generation,sidecar_sha256,main_phase,permit_phase,recovery_role,operation_intent,recovery_action,claim_version) VALUES('v5-claim','00000000-0000-0000-0000-000000000513','authority-key',repeat('a',64),'00000000-0000-0000-0000-000000000514',1,1,'00000000-0000-0000-0000-000000000515',' zone-id ',' Zone name ',1,' gateway-v5 ',1,1,repeat('b',64),'ReadyAuthorized','None','Main','None','None',1);");
        Assert.Equal(" zone-id | Zone name ", await ScalarAsync("SELECT original_zone_id || '|' || original_zone_name FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id='v5-claim';"));
        Assert.Equal(" gateway-v5 ", await ScalarAsync("SELECT gateway_instance_id FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id='v5-claim';"));
        foreach (string invalidAssignment in new[]
        {
            "sidecar_generation=0", "sidecar_generation=-1",
            "original_zone_id='   '", "original_zone_name='   '", "gateway_instance_id='   '",
            "original_zone_id=repeat('z',129)", "original_zone_name=repeat('界',43)",
            "gateway_instance_id=repeat('g',129)"
        })
        {
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_claim SET " + invalidAssignment + " WHERE user_id='v5-claim';"))).SqlState);
        }
        Assert.Equal(1L, await ScalarAsync("SELECT sidecar_generation FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id='v5-claim';"));
        await SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_claim SET recovery_role='TransferPrepared'; UPDATE trade_proof.player_lifecycle_recovery_claim SET operation_intent='CancelPrepared',recovery_action='CancelPrepared'; UPDATE trade_proof.player_lifecycle_recovery_claim SET operation_intent='None',recovery_action='RecoveredActiveForDrain'; UPDATE trade_proof.player_lifecycle_recovery_claim SET operation_intent='Close',recovery_action='RecoveryClose' WHERE user_id='v5-claim';");
        Assert.Equal("TransferPrepared|Close|RecoveryClose", await ScalarAsync("SELECT recovery_role || '|' || operation_intent || '|' || recovery_action FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id='v5-claim';"));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_claim SET recovery_role='Source' WHERE user_id='v5-claim';"))).SqlState);
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_claim SET operation_intent='Unknown' WHERE user_id='v5-claim';"))).SqlState);
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_claim SET recovery_action='Unknown' WHERE user_id='v5-claim';"))).SqlState);
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_claim SET original_zone_name=repeat('z',129) WHERE user_id='v5-claim';"))).SqlState);
        Assert.Equal((0, "SchemaReady"), await RunAsync("status", default, null, "--expect-version", "5"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("apply", default, null, "--to-version", "5"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("status", default, null, "--expect-version", "4"));
    }

    [Fact]
    public async Task ExplicitV6UpgradeIsStrictlyV5ToV6AndPinsFriendConstraints()
    {
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        await SetCutoverReadyAsync();
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "2"));
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "3"));
        await SetGuildReadyAsync();
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "4"));
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "5"));
        await SqlAsync("INSERT INTO trade_proof.player_root(user_id) VALUES('friend-a'),('friend-b');");

        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "6"));
        Assert.Equal(6, await ScalarAsync("SELECT schema_version FROM trade_proof.progress_schema_state WHERE id=1;"));
        Assert.Equal(5L, await ScalarAsync("SELECT generation FROM trade_proof.service_state WHERE id=1;"));
        await SqlAsync("INSERT INTO trade_proof.friend_pair(user_low,user_high,state,requester_user_id,revision) VALUES('friend-a','friend-b','Pending','friend-a',1);");
        Assert.Equal("23514", (await Assert.ThrowsAsync<PostgresException>(() => SqlAsync("INSERT INTO trade_proof.friend_pair(user_low,user_high,state,requester_user_id,revision) VALUES('friend-b','friend-a','Pending','friend-a',1);"))).SqlState);
        await SqlAsync("INSERT INTO trade_proof.player_root(user_id) VALUES('\U0001F600'),('\uE000'); INSERT INTO trade_proof.friend_pair(user_low,user_high,state,requester_user_id,revision) VALUES('\uE000','\U0001F600','Pending','\uE000',1);");
        Assert.Equal("23514", (await Assert.ThrowsAsync<PostgresException>(() => SqlAsync("INSERT INTO trade_proof.friend_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES('friend-a',1,'00000000-0000-0000-0000-000000000000',decode(repeat('aa',32),'hex'),'Request','Changed','{}');"))).SqlState);
        Assert.Equal((0, "SchemaReady"), await RunAsync("status", default, null, "--expect-version", "6"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("apply", default, null, "--to-version", "6"));
        Assert.Equal((1, "SchemaMismatch"), await RunAsync("status", default, null, "--expect-version", "5"));
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Importing")]
    public async Task V4UpgradeRequiresCompletedGuildCutoverWithoutMutatingV3(string guildState)
    {
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        await SetCutoverReadyAsync();
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "2"));
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "3"));
        if (guildState == "Importing")
        {
            const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            await SqlAsync("UPDATE trade_proof.guild_cutover_state SET state='Importing',operation_id='00000000-0000-0000-0000-000000000098',source_manifest_sha256='" + hash + "',batch_manifest_sha256='" + hash + "',started_at=clock_timestamp() WHERE id=1;");
        }
        string before = (string)(await ScalarAsync("SELECT concat_ws('|',schema_version,schema_fingerprint,generation,(SELECT state FROM trade_proof.guild_cutover_state WHERE id=1)) FROM trade_proof.progress_schema_state CROSS JOIN trade_proof.service_state WHERE progress_schema_state.id=1 AND service_state.id=1;"))!;

        Assert.Equal((1, "GuildCutoverStateRequired"), await RunAsync("apply", default, null, "--to-version", "4"));
        Assert.Equal(before, await ScalarAsync("SELECT concat_ws('|',schema_version,schema_fingerprint,generation,(SELECT state FROM trade_proof.guild_cutover_state WHERE id=1)) FROM trade_proof.progress_schema_state CROSS JOIN trade_proof.service_state WHERE progress_schema_state.id=1 AND service_state.id=1;"));
        Assert.Equal(true, await ScalarAsync("SELECT to_regclass('trade_proof.player_zone_switch_result') IS NULL;"));
        Assert.Equal((0, "SchemaReady"), await RunAsync("status", default, null, "--expect-version", "3"));
    }

    [Fact]
    public async Task V2UpgradeRejectsOpenPlacementsAndRollsBackOnGenerationOverflow()
    {
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        await SetCutoverReadyAsync();
        await SqlAsync("INSERT INTO trade_proof.player_root(user_id) VALUES('placement-user'); INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state) VALUES('placement-user','00000000-0000-0000-0000-000000000001',1,'zone','Zone','Prepared');");
        Assert.Equal((1, "PlacementDrainRequired"), await RunAsync("apply", default, null, "--to-version", "2"));
        await AssertV1ShapeAsync();
        await SqlAsync("DELETE FROM trade_proof.player_zone_placement; UPDATE trade_proof.service_state SET generation=9223372036854775807 WHERE id=1;");
        Assert.Equal((1, "GenerationExhausted"), await RunAsync("apply", default, null, "--to-version", "2"));
        await AssertV1ShapeAsync(generation: long.MaxValue);
    }

    [Fact]
    public async Task V2PreflightRejectsEveryNonReadyStateWithoutChangingV1()
    {
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        Assert.Equal((1, "CutoverStateRequired"), await RunAsync("apply", default, null, "--to-version", "2"));
        await AssertV1ShapeAsync();
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await SqlAsync($"UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256='{hash}' WHERE id=1; INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,'00000000-0000-0000-0000-000000000011','Frozen','{hash}','{hash}','{hash}');");
        Assert.Equal((1, "CutoverStateRequired"), await RunAsync("apply", default, null, "--to-version", "2"));
        await AssertV1ShapeAsync();
        await SqlAsync($"UPDATE trade_proof.progress_cutover_operation SET phase='Completed',batch_manifest_sha256='{new string('b', 64)}' WHERE id=1;");
        Assert.Equal((1, "CutoverStateRequired"), await RunAsync("apply", default, null, "--to-version", "2"));
        await AssertV1ShapeAsync();
        await SqlAsync($"UPDATE trade_proof.progress_cutover_operation SET batch_manifest_sha256='{hash}' WHERE id=1; INSERT INTO trade_proof.player_root(user_id) VALUES('drain-user'); INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state) VALUES('drain-user','00000000-0000-0000-0000-000000000030',1,'zone','Zone','Prepared');");
        Assert.Equal((1, "PlacementDrainRequired"), await RunAsync("apply", default, null, "--to-version", "2"));
        await AssertV1ShapeAsync();
        await SqlAsync("UPDATE trade_proof.player_zone_placement SET state='Active' WHERE user_id='drain-user';");
        Assert.Equal((1, "PlacementDrainRequired"), await RunAsync("apply", default, null, "--to-version", "2"));
        await AssertV1ShapeAsync();
    }

    [Fact]
    public async Task V2UpgradePreservesLegacyRowsAndCutoverData()
    {
        Assert.Equal((0, "SchemaApplied"), await RunAsync("apply"));
        await SqlAsync("""
            INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES('legacy-a',7),('legacy-b',8);
            INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch) VALUES('legacy-a','opaque-session',7);
            INSERT INTO trade_proof.wallet(user_id,balance) VALUES('legacy-a',123);
            INSERT INTO trade_proof.trade(trade_id,user_a,user_b,state,offer_version,trade_revision,offer_hash,gold_a,gold_b,expires_at) VALUES('00000000-0000-0000-0000-000000000040','legacy-a','legacy-b','Completed',0,1,'hash',0,0,clock_timestamp());
            INSERT INTO trade_proof.asset_ledger(trade_id,entry_no,user_id,asset_kind,definition_id,amount) VALUES('00000000-0000-0000-0000-000000000040',1,'legacy-a','Gold',NULL,42);
            INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state,final_event_sequence) VALUES('legacy-a','00000000-0000-0000-0000-000000000041',7,'zone','Zone','Closed',4);
            """);
        await SetCutoverReadyAsync();
        Assert.Equal((0, "SchemaUpgraded"), await RunAsync("apply", default, null, "--to-version", "2"));
        Assert.Equal(true, await ScalarAsync("SELECT auth_session_id IS NULL FROM trade_proof.session_registration WHERE user_id='legacy-a';"));
        Assert.Equal("Sealed", await ScalarAsync("SELECT close_reason FROM trade_proof.player_zone_placement WHERE user_id='legacy-a';"));
        Assert.Equal(42L, await ScalarAsync("SELECT amount FROM trade_proof.asset_ledger WHERE entry_no=1;"));
        Assert.Equal(7L, await ScalarAsync("SELECT session_epoch FROM trade_proof.player_root WHERE user_id='legacy-a';"));
        Assert.Equal(7L, await ScalarAsync("SELECT session_epoch FROM trade_proof.session_registration WHERE user_id='legacy-a';"));
        Assert.Equal("Ready", await ScalarAsync("SELECT state FROM trade_proof.progress_cutover_state WHERE id=1;"));
        Assert.Equal("Completed", await ScalarAsync("SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
        Assert.Equal(true, await ScalarAsync("SELECT source_manifest_sha256=batch_manifest_sha256 FROM trade_proof.progress_cutover_state JOIN trade_proof.progress_cutover_operation ON progress_cutover_operation.id=1 WHERE progress_cutover_state.id=1;"));
        Assert.Equal(1L, await ScalarAsync("SELECT generation FROM trade_proof.service_state WHERE id=1;"));
    }

    private async Task SetCutoverReadyAsync()
    {
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await SqlAsync($"UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256='{hash}' WHERE id=1; INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,'00000000-0000-0000-0000-000000000010','Completed','{hash}','{hash}','{hash}');");
    }

    private async Task SetGuildReadyAsync()
    {
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await SqlAsync("UPDATE trade_proof.guild_cutover_state SET state='Importing',operation_id='00000000-0000-0000-0000-000000000099',source_manifest_sha256='" + hash + "',batch_manifest_sha256='" + hash + "',started_at=clock_timestamp() WHERE id=1; UPDATE trade_proof.guild_cutover_state SET state='Ready',ready_at=clock_timestamp() WHERE id=1;");
    }

    private async Task AssertV1ShapeAsync(long generation = 0)
    {
        Assert.Equal(1, await ScalarAsync("SELECT schema_version FROM trade_proof.progress_schema_state WHERE id=1;"));
        Assert.Equal(generation, await ScalarAsync("SELECT generation FROM trade_proof.service_state WHERE id=1;"));
        Assert.Equal(false, await ScalarAsync("SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema='trade_proof' AND table_name='session_registration' AND column_name='auth_session_id');"));
        Assert.Equal(false, await ScalarAsync("SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema='trade_proof' AND table_name='player_zone_placement' AND column_name='close_reason');"));
        Assert.Equal(true, await ScalarAsync("SELECT to_regclass('trade_proof.player_progress_consumer') IS NULL;"));
    }

    private async Task AssertV2ShapeAsync(long generation = 1)
    {
        Assert.Equal(2, await ScalarAsync("SELECT schema_version FROM trade_proof.progress_schema_state WHERE id=1;"));
        Assert.Equal(generation, await ScalarAsync("SELECT generation FROM trade_proof.service_state WHERE id=1;"));
        Assert.Equal(false, await ScalarAsync("SELECT to_regclass('trade_proof.guild_state') IS NOT NULL;"));
        Assert.Equal(false, await ScalarAsync("SELECT to_regclass('trade_proof.guild_cutover_state') IS NOT NULL;"));
    }

    private async Task<(int ExitCode, string Output)> RunAsync(string command, CancellationToken ct = default, string? connection = null, params string[] extra)
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string applicationDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../ProgressSchemaMigration/bin", configuration, "net10.0"));
        string executableName = OperatingSystem.IsWindows() ? "ProgressSchemaMigration.exe" : "ProgressSchemaMigration";
        string executable = Path.Combine(applicationDirectory, executableName);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = applicationDirectory
        };
        start.ArgumentList.Add(command);
        foreach (string argument in extra) start.ArgumentList.Add(argument);
        start.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"] = connection ?? _postgres.GetConnectionString();
        using Process process = Process.Start(start)!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            return (process.ExitCode, ((await stdout) + (await stderr)).Trim());
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private async Task SqlAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString()); await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c); await command.ExecuteNonQueryAsync();
    }
    private async Task<object?> ScalarAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString()); await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c); return await command.ExecuteScalarAsync();
    }
}
