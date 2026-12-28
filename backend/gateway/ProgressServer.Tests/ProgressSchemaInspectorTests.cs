using Npgsql;
using Seamless.Progress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressSchemaInspectorTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    public Task InitializeAsync() => _postgres.StartAsync();
    public async Task DisposeAsync() => await _postgres.DisposeAsync();

    [Fact]
    public async Task FreshV6MatchesPinnedDescriptorAndV5InspectorRejectsIt()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.V6.FullSql);
        string fingerprint = await ProgressSchemaInspector.FingerprintAsync(c, null, ProgressCanonicalSchema.V6, default);
        Assert.True(ProgressCanonicalSchema.V6.ExpectedFingerprint == fingerprint, "Actual schema fingerprint: " + fingerprint);
        Assert.Equal(ProgressCanonicalSchema.V6.ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await ProgressSchemaInspector.ObjectManifestAsync(c, null, default));
        await RecordVersionAsync(c, ProgressCanonicalSchema.V6);
        Assert.True(await ProgressSchemaInspector.ValidateAsync(c, null, ProgressCanonicalSchema.V6, default));
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, ProgressCanonicalSchema.V5, default));
    }

    [Fact]
    public async Task FreshV5MatchesPinnedDescriptorAndV4InspectorRejectsIt()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.V5.FullSql);
        string fingerprint = await ProgressSchemaInspector.FingerprintAsync(c, null, ProgressCanonicalSchema.V5, default);
        Assert.True(ProgressCanonicalSchema.V5.ExpectedFingerprint == fingerprint, "Actual schema fingerprint: " + fingerprint);
        Assert.Equal(ProgressCanonicalSchema.V5.ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await ProgressSchemaInspector.ObjectManifestAsync(c, null, default));
        await RecordVersionAsync(c, ProgressCanonicalSchema.V5);
        Assert.True(await ProgressSchemaInspector.ValidateAsync(c, null, ProgressCanonicalSchema.V5, default));
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, ProgressCanonicalSchema.V4, default));
    }

    [Fact]
    public async Task FreshV3MatchesPinnedDescriptorAndV2InspectorRejectsIt()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.V3.FullSql);
        Assert.DoesNotContain('\r', ProgressCanonicalSchema.V3.FullSql);
        Assert.DoesNotContain('\r', ProgressCanonicalSchema.V3.UpgradeFromPreviousSql!);
        Assert.Equal(ProgressCanonicalSchema.V3.ExpectedFingerprint, await ProgressSchemaInspector.FingerprintAsync(c, null, ProgressCanonicalSchema.V3, default));
        Assert.Equal(ProgressCanonicalSchema.V3.ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await ProgressSchemaInspector.ObjectManifestAsync(c, null, default));
        await RecordVersionAsync(c, ProgressCanonicalSchema.V3);
        Assert.True(await ProgressSchemaInspector.ValidateAsync(c, null, ProgressCanonicalSchema.V3, default));
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, ProgressCanonicalSchema.V2, default));
    }

    [Fact]
    public async Task FreshV2MatchesPinnedDescriptorAndV1InspectorRejectsIt()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        Assert.DoesNotContain('\r', ProgressCanonicalSchema.V2.FullSql);
        Assert.DoesNotContain('\r', ProgressCanonicalSchema.V2.UpgradeFromPreviousSql!);
        await ExecuteAsync(c, ProgressCanonicalSchema.V2.FullSql);
        Assert.Equal(ProgressCanonicalSchema.V2.ExpectedFingerprint, await ProgressSchemaInspector.FingerprintAsync(c, null, ProgressCanonicalSchema.V2, default));
        Assert.Equal(ProgressCanonicalSchema.V2.ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await ProgressSchemaInspector.ObjectManifestAsync(c, null, default));
        await RecordVersionAsync(c, ProgressCanonicalSchema.V2);
        Assert.True(await ProgressSchemaInspector.ValidateAsync(c, null, ProgressCanonicalSchema.V2, default));
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, ProgressCanonicalSchema.V1, default));
    }

    [Fact]
    public async Task V1UpgradeAndFreshV2HaveTheSameCatalogIncludingColumnNumbers()
    {
        await using var upgraded = new NpgsqlConnection(_postgres.GetConnectionString());
        await upgraded.OpenAsync();
        await ExecuteAsync(upgraded, ProgressCanonicalSchema.V1.FullSql);
        await ExecuteAsync(upgraded, ProgressCanonicalSchema.V2.UpgradeFromPreviousSql!);
        string[] upgradedManifest = await ProgressSchemaInspector.ObjectManifestAsync(upgraded, null, default);
        string upgradedFingerprint = await ProgressSchemaInspector.FingerprintAsync(upgraded, null, ProgressCanonicalSchema.V2, default);
        string[] upgradedColumns = await CatalogColumnsAsync(upgraded);

        string database = "schema_v2_fresh_" + Guid.NewGuid().ToString("N");
        var builder = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = "postgres", Pooling = false };
        await using (var admin = new NpgsqlConnection(builder.ConnectionString))
        {
            await admin.OpenAsync();
            await ExecuteAsync(admin, "CREATE DATABASE " + database + ";");
        }
        try
        {
            builder.Database = database;
            await using var fresh = new NpgsqlConnection(builder.ConnectionString);
            await fresh.OpenAsync();
            await ExecuteAsync(fresh, ProgressCanonicalSchema.V2.FullSql);
            Assert.Equal(upgradedManifest, await ProgressSchemaInspector.ObjectManifestAsync(fresh, null, default));
            Assert.Equal(upgradedFingerprint, await ProgressSchemaInspector.FingerprintAsync(fresh, null, ProgressCanonicalSchema.V2, default));
            Assert.Equal(upgradedColumns, await CatalogColumnsAsync(fresh));
        }
        finally
        {
            builder.Database = "postgres";
            await using var admin = new NpgsqlConnection(builder.ConnectionString);
            await admin.OpenAsync();
            await ExecuteAsync(admin, "DROP DATABASE IF EXISTS " + database + " WITH (FORCE);");
        }
    }

    [Fact]
    public async Task V2UpgradeBackfillsClosedPlacementAndEnforcesAuthAndConsumerFences()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.V1.FullSql);
        await ExecuteAsync(c, "INSERT INTO trade_proof.player_root(user_id) VALUES('v2-user'); INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch) VALUES('v2-user','legacy-session',1); INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state,final_event_sequence) VALUES('v2-user','00000000-0000-0000-0000-000000000020',1,'zone','Zone','Closed',7);");
        await ExecuteAsync(c, ProgressCanonicalSchema.V2.UpgradeFromPreviousSql!);
        Assert.Equal("Sealed", await ScalarAsync(c, "SELECT close_reason FROM trade_proof.player_zone_placement WHERE user_id='v2-user';"));

        Guid auth = Guid.Parse("00000000-0000-0000-0000-000000000021");
        await AssertConstraintAsync(c, "23514", "ck_session_registration_positive_session_epoch", "UPDATE trade_proof.session_registration SET session_epoch=0 WHERE user_id='v2-user' AND session_id='legacy-session';");
        await AssertConstraintAsync(c, "23514", "ck_session_registration_auth_session_id", "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES('v2-user','auth-v3:00000000-0000-0000-0000-000000000000',3,'00000000-0000-0000-0000-000000000000');");
        await AssertConstraintAsync(c, "23514", "ck_session_registration_auth_session_id", "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES('v2-user','wrong',3,'00000000-0000-0000-0000-000000000021');");
        await ExecuteAsync(c, "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES('v2-user','auth-v3:00000000-0000-0000-0000-000000000021',2,'00000000-0000-0000-0000-000000000021');");
        await AssertConstraintAsync(c, "23505", "uq_session_registration_user_session_epoch", "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES('v2-user','auth-v3:00000000-0000-0000-0000-000000000023',2,'00000000-0000-0000-0000-000000000023');");
        Assert.Contains("UNIQUE (user_id, auth_session_id)", (string)(await ScalarAsync(c, "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='uq_session_registration_user_auth_session';"))!);
        Assert.Contains("UNIQUE (user_id, auth_session_id, session_epoch)", (string)(await ScalarAsync(c, "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='uq_session_registration_user_auth_session_epoch';"))!);
        Assert.Contains("octet_length", (string)(await ScalarAsync(c, "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='player_progress_consumer_gateway_instance_id_check';"))!);

        await AssertConstraintAsync(c, "23503", "fk_player_progress_consumer_registration", "INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('v2-user',3,'00000000-0000-0000-0000-000000000021',1,'00000000-0000-0000-0000-000000000022','gateway',1);");
        await AssertConstraintAsync(c, "23514", "player_progress_consumer_auth_session_id_check", "INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('v2-user',2,'00000000-0000-0000-0000-000000000000',1,'00000000-0000-0000-0000-000000000022','gateway',1);");
        await AssertConstraintAsync(c, "23514", "player_progress_consumer_session_epoch_check", "INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('v2-user',0,'00000000-0000-0000-0000-000000000021',1,'00000000-0000-0000-0000-000000000022','gateway',1);");
        await AssertConstraintAsync(c, "23514", "player_progress_consumer_consumer_claim_id_check", "INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('v2-user',2,'00000000-0000-0000-0000-000000000021',1,'00000000-0000-0000-0000-000000000000','gateway',1);");
        await AssertConstraintAsync(c, "23514", "player_progress_consumer_consumer_epoch_check", "INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('v2-user',2,'00000000-0000-0000-0000-000000000021',0,'00000000-0000-0000-0000-000000000022','gateway',1);");
        await AssertConstraintAsync(c, "23514", "player_progress_consumer_routing_owner_fencing_token_check", "INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('v2-user',2,'00000000-0000-0000-0000-000000000021',1,'00000000-0000-0000-0000-000000000022','gateway',0);");
        await AssertConstraintAsync(c, "23514", "player_progress_consumer_gateway_instance_id_check", "INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('v2-user',2,'00000000-0000-0000-0000-000000000021',1,'00000000-0000-0000-0000-000000000022',repeat('x',129),1);");
        await ExecuteAsync(c, "INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('v2-user',2,'00000000-0000-0000-0000-000000000021',1,'00000000-0000-0000-0000-000000000022','gateway',1);");
        Assert.Equal(auth, await ScalarAsync(c, "SELECT auth_session_id FROM trade_proof.player_progress_consumer WHERE user_id='v2-user';"));
        await ExecuteAsync(c, "INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state) VALUES('v2-user','00000000-0000-0000-0000-000000000024',2,'zone','Zone','Prepared'); INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state,final_event_sequence,close_reason) VALUES('v2-user','00000000-0000-0000-0000-000000000025',2,'zone','Zone','Closed',0,'PreparedCanceled'); INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state,final_event_sequence,close_reason) VALUES('v2-user','00000000-0000-0000-0000-000000000026',2,'zone','Zone','Closed',9,'Sealed');");
        await AssertConstraintAsync(c, "23514", "ck_player_zone_placement_closed_final_sequence_and_reason", "UPDATE trade_proof.player_zone_placement SET close_reason='Sealed' WHERE user_id='v2-user' AND placement_id='00000000-0000-0000-0000-000000000024';");
        await ExecuteAsync(c, "UPDATE trade_proof.player_zone_placement SET state='Active' WHERE user_id='v2-user' AND placement_id='00000000-0000-0000-0000-000000000024';");
        await AssertConstraintAsync(c, "23514", "ck_player_zone_placement_closed_final_sequence_and_reason", "UPDATE trade_proof.player_zone_placement SET final_event_sequence=0 WHERE user_id='v2-user' AND placement_id='00000000-0000-0000-0000-000000000024';");
        await AssertConstraintAsync(c, "23514", "ck_player_zone_placement_closed_final_sequence_and_reason", "UPDATE trade_proof.player_zone_placement SET final_event_sequence=1 WHERE user_id='v2-user' AND placement_id='00000000-0000-0000-0000-000000000025';");
    }

    [Fact]
    public async Task V1ToV2ToV3MatchesFreshV3AndGuildConstraintsAreEnforced()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.V1.FullSql);
        await ExecuteAsync(c, ProgressCanonicalSchema.V2.UpgradeFromPreviousSql!);
        await ExecuteAsync(c, ProgressCanonicalSchema.V3.UpgradeFromPreviousSql!);
        Assert.Equal(ProgressCanonicalSchema.V3.ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await ProgressSchemaInspector.ObjectManifestAsync(c, null, default));
        Assert.Equal(ProgressCanonicalSchema.V3.ExpectedFingerprint, await ProgressSchemaInspector.FingerprintAsync(c, null, ProgressCanonicalSchema.V3, default));

        await AssertConstraintAsync(c, "23514", "ck_guild_state_master_by_state", "INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('missing-master','Active','Guild',NULL,1,1);");
        await AssertConstraintAsync(c, "23514", "guild_command_result_operation_id_check", "INSERT INTO trade_proof.guild_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES('actor',1,'00000000-0000-0000-0000-000000000000',decode(repeat('aa',32),'hex'),'Join','Ok','{}');");
        await AssertConstraintAsync(c, "23514", "guild_command_result_request_sha256_check", "INSERT INTO trade_proof.guild_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES('actor',1,'00000000-0000-0000-0000-000000000001',decode(repeat('aa',31),'hex'),'Join','Ok','{}');");
        await AssertConstraintAsync(c, "23514", "guild_command_result_payload_check", "INSERT INTO trade_proof.guild_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES('actor',1,'00000000-0000-0000-0000-000000000002',decode(repeat('aa',32),'hex'),'Join','Ok','[]');");
        await AssertConstraintAsync(c, "23514", "guild_import_marker_source_identity_sha256_check", "INSERT INTO trade_proof.guild_import_marker(guild_id,source_logical_id,source_identity_sha256,source_revision,payload_sha256,canonical_revision) VALUES('none','source','A',0,repeat('a',64),1);");

        await using (var transaction = await c.BeginTransactionAsync())
        {
            await ExecuteAsync(c, transaction, "INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('guild-a','Active','Guild','alice',1,2); INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('alice','guild-a',1);");
            await transaction.CommitAsync();
        }
        await using (var transaction = await c.BeginTransactionAsync())
        {
            await ExecuteAsync(c, transaction, "INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('orphan-master','Active','Other','nobody',1,1);");
            PostgresException master = await Assert.ThrowsAsync<PostgresException>(() => transaction.CommitAsync());
            Assert.Equal("23503", master.SqlState);
            Assert.Equal("fk_guild_state_master_member", master.ConstraintName);
        }
        await AssertConstraintAsync(c, "23505", "uq_guild_member_guild_join_order", "INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('bob','guild-a',1);");
        await ExecuteAsync(c, "UPDATE trade_proof.guild_state SET state='Disbanded',master_user_id=NULL WHERE guild_id='guild-a'; INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('guild-b','Disbanded','Guild',NULL,1,1);");
        Assert.Equal(2L, await ScalarAsync(c, "SELECT count(*) FROM trade_proof.guild_state WHERE name='Guild';"));

        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await ExecuteAsync(c, "INSERT INTO trade_proof.guild_cutover_state(id,state) VALUES(1,'Pending'); UPDATE trade_proof.guild_cutover_state SET state='Importing',operation_id='00000000-0000-0000-0000-000000000003',source_manifest_sha256='" + hash + "',batch_manifest_sha256='" + hash + "',started_at=clock_timestamp() WHERE id=1; UPDATE trade_proof.guild_cutover_state SET state='Ready',ready_at=clock_timestamp() WHERE id=1;");
        Assert.Contains("trigger|trade_proof\\x1fguild_cutover_state\\x1fguild_cutover_ready_is_irreversible|", ProgressCanonicalSchema.V3.ExpectedObjectManifest);
        Assert.Contains("BEFORE DELETE OR UPDATE", (string)(await ScalarAsync(c, "SELECT pg_get_triggerdef(oid) FROM pg_trigger WHERE tgrelid='trade_proof.guild_cutover_state'::regclass AND tgname='guild_cutover_ready_is_irreversible';"))!);
        Assert.Contains("SET search_path TO 'pg_catalog'", (string)(await ScalarAsync(c, "SELECT pg_get_functiondef('trade_proof.prevent_guild_cutover_reopen()'::regprocedure);"))!);
        Assert.Contains("search_path=pg_catalog", (string[])(await ScalarAsync(c, "SELECT proconfig FROM pg_proc WHERE oid='trade_proof.prevent_guild_cutover_reopen()'::regprocedure;"))!);
        string readyTuple = (string)(await ScalarAsync(c, "SELECT concat_ws('|',id,state,operation_id::text,source_manifest_sha256,batch_manifest_sha256,started_at::text,ready_at::text,updated_at::text) FROM trade_proof.guild_cutover_state WHERE id=1;"))!;
        PostgresException irreversible = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(c, "UPDATE trade_proof.guild_cutover_state SET state='Pending',operation_id=NULL,source_manifest_sha256=NULL,batch_manifest_sha256=NULL,started_at=NULL,ready_at=NULL WHERE id=1;"));
        Assert.Equal("23514", irreversible.SqlState);
        PostgresException delete = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(c, "DELETE FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.Equal("23514", delete.SqlState);
        Assert.Equal("Ready", await ScalarAsync(c, "SELECT state FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.Equal(readyTuple, await ScalarAsync(c, "SELECT concat_ws('|',id,state,operation_id::text,source_manifest_sha256,batch_manifest_sha256,started_at::text,ready_at::text,updated_at::text) FROM trade_proof.guild_cutover_state WHERE id=1;"));
    }

    [Fact]
    public async Task FreshSchemaMatchesPinnedFingerprintAndDataChangesDoNotAffectIt()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.Sql);
        string fingerprint = await ProgressSchemaInspector.FingerprintAsync(c, null, default);
        Assert.Equal(ProgressCanonicalSchema.ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await ProgressSchemaInspector.ObjectManifestAsync(c, null, default));
        Assert.True(fingerprint == ProgressCanonicalSchema.ExpectedFingerprint, "Actual schema fingerprint: " + fingerprint);
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, default));
        await RecordVersionAsync(c);
        Assert.True(await ProgressSchemaInspector.ValidateAsync(c, null, default));
        await ExecuteAsync(c, "INSERT INTO trade_proof.player_root(user_id) VALUES('schema-test'); INSERT INTO trade_proof.wallet(user_id,balance) VALUES('schema-test',123);");
        Assert.True(await ProgressSchemaInspector.ValidateAsync(c, null, default));
    }

    [Fact]
    public void CanonicalDdlNormalizesLfAndCrLfBeforeExecution()
    {
        const string lf = "CREATE FUNCTION f() RETURNS void AS $$\nBEGIN\nEND $$;\n";
        string crlf = lf.Replace("\n", "\r\n", StringComparison.Ordinal);
        Assert.Equal(ProgressCanonicalSchema.NormalizeDdlForExecution(lf), ProgressCanonicalSchema.NormalizeDdlForExecution(crlf));
        Assert.DoesNotContain('\r', ProgressCanonicalSchema.BaseSql);
        Assert.DoesNotContain('\r', ProgressCanonicalSchema.Sql);
    }



    [Theory]
    [InlineData("DROP TABLE trade_proof.player_skill_loadout;")]
    [InlineData("ALTER TABLE trade_proof.wallet DROP CONSTRAINT wallet_balance_check;")]
    [InlineData("DROP INDEX trade_proof.one_active_zone_placement_per_user;")]
    [InlineData("ALTER TABLE trade_proof.inventory_stack DISABLE TRIGGER lock_inventory_stack_identity;")]
    [InlineData("CREATE OR REPLACE FUNCTION trade_proof.lock_stack_identity() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$;")]
    [InlineData("ALTER TABLE trade_proof.wallet ALTER COLUMN balance DROP NOT NULL;")]
    [InlineData("ALTER TABLE trade_proof.player_progress_outbox ALTER COLUMN event_kind TYPE varchar(128);")]
    [InlineData("ALTER SEQUENCE trade_proof.player_progress_outbox_event_sequence_seq OWNED BY NONE;")]
    [InlineData("CREATE TABLE public.unexpected(value integer);")]
    [InlineData("CREATE SCHEMA unexpected_namespace;")]
    [InlineData("CREATE TYPE trade_proof.unexpected_type AS ENUM ('one');")]
    [InlineData("CREATE DOMAIN trade_proof.unexpected_domain AS text;")]
    [InlineData("CREATE RULE discard_wallet_updates AS ON UPDATE TO trade_proof.wallet DO INSTEAD NOTHING;")]
    public async Task DefinitionDamageIsRejectedWithoutRepair(string damage)
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.Sql);
        await RecordVersionAsync(c);
        Assert.True(await ProgressSchemaInspector.ValidateAsync(c, null, default));
        await ExecuteAsync(c, damage);
        string before = await ProgressSchemaInspector.FingerprintAsync(c, null, default);
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, default));
        Assert.Equal(before, await ProgressSchemaInspector.FingerprintAsync(c, null, default));
    }

    [Theory]
    [InlineData("public", "CREATE INDEX extra_index ON public.extension_table(value);")]
    [InlineData("public", "ALTER TABLE public.extension_table ADD CONSTRAINT extra_check CHECK(value>0);")]
    [InlineData("trade_proof", "CREATE INDEX extra_index ON trade_proof.extension_table(value);")]
    [InlineData("trade_proof", "ALTER TABLE trade_proof.extension_table ADD CONSTRAINT extra_check CHECK(value>0);")]
    public async Task UserObjectsAddedToExtensionRelationRemainVisible(string schema, string addition)
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.Sql);
        await RecordVersionAsync(c);
        // The fixture explicitly gives the table to the extension before adding an unrelated user object.
        await ExecuteAsync(c, $"CREATE EXTENSION hstore; CREATE TABLE {schema}.extension_table(value integer); ALTER EXTENSION hstore ADD TABLE {schema}.extension_table;");
        Assert.True(await ProgressSchemaInspector.ValidateAsync(c, null, default));
        await ExecuteAsync(c, addition);
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, default));
    }

    [Fact]
    public async Task CatalogShadowingDoesNotChangeCanonicalFingerprintOrManifest()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.Sql);
        await RecordVersionAsync(c);
        await ExecuteAsync(c, "CREATE FUNCTION public.hashtextextended(text,bigint) RETURNS bigint LANGUAGE sql AS $$ SELECT 0::bigint $$; SET search_path = public, pg_catalog;");
        Assert.Equal(ProgressCanonicalSchema.ExpectedFingerprint, await ProgressSchemaInspector.FingerprintAsync(c, null, default));
        Assert.Equal(ProgressCanonicalSchema.ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await ProgressSchemaInspector.ObjectManifestAsync(c, null, default));
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, default));
    }

    [Fact]
    public async Task HasUnexpectedObjectsStandaloneUsesReadOnlyCatalogScopedSnapshot()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.Sql);
        await ExecuteAsync(c, "SET search_path = public, pg_catalog;");
        Assert.False(await ProgressSchemaInspector.HasUnexpectedObjectsAsync(c, null, default));
    }

    [Fact]
    public async Task ExtensionOwnedSearchPathShadowCannotBypassStackIdentityLock()
    {
        await using var first = new NpgsqlConnection(_postgres.GetConnectionString());
        await using var second = new NpgsqlConnection(_postgres.GetConnectionString());
        await first.OpenAsync();
        await second.OpenAsync();
        await ExecuteAsync(first, ProgressCanonicalSchema.Sql);
        await ExecuteAsync(first, "CREATE EXTENSION hstore; CREATE FUNCTION public.hashtextextended(text,bigint) RETURNS bigint LANGUAGE sql IMMUTABLE AS $$ SELECT 0::bigint $$; ALTER EXTENSION hstore ADD FUNCTION public.hashtextextended(text,bigint); SET search_path = public, pg_catalog; INSERT INTO trade_proof.player_root(user_id) VALUES('stack-lock-shadow');");
        Assert.False(await ProgressSchemaInspector.HasUnexpectedObjectsAsync(first, null, default));

        Guid stackId = Guid.NewGuid();
        await using var transaction = await first.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand("INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES(@stackId,'stack-lock-shadow',0,'test-item',1,1);", first, transaction))
        {
            insert.Parameters.AddWithValue("stackId", stackId);
            await insert.ExecuteNonQueryAsync();
        }
        await using var probe = new NpgsqlCommand("SELECT pg_catalog.pg_try_advisory_xact_lock(pg_catalog.hashtextextended(@stackId::text,0));", second);
        probe.Parameters.AddWithValue("stackId", stackId);
        Assert.False((bool)(await probe.ExecuteScalarAsync())!);
        await transaction.RollbackAsync();
    }

    [Theory]
    [InlineData("CREATE TYPE trade_proof.inventory_probe AS ENUM ('x');")]
    [InlineData("CREATE TABLE trade_proof.inventory_probe(value integer); CREATE INDEX inventory_probe_index ON trade_proof.inventory_probe(value);")]
    [InlineData("CREATE STATISTICS trade_proof.inventory_probe_statistics ON user_id, balance FROM trade_proof.wallet;")]
    [InlineData("CREATE POLICY inventory_probe_policy ON trade_proof.wallet USING (true);")]
    public async Task AdditionalCatalogRootsAreRejected(string sql)
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.Sql);
        await RecordVersionAsync(c);
        await ExecuteAsync(c, sql);
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, default));
    }

    [Theory]
    [InlineData("CREATE FUNCTION trade_proof.inventory_probe_function() RETURNS integer LANGUAGE sql AS $$ SELECT 1 $$;")]
    [InlineData("CREATE SEQUENCE trade_proof.inventory_probe_sequence;")]
    [InlineData("CREATE TEXT SEARCH CONFIGURATION trade_proof.inventory_probe_configuration (COPY = pg_catalog.simple);")]
    [InlineData("CREATE TABLE trade_proof.inventory_probe_trigger(value integer); CREATE FUNCTION trade_proof.inventory_probe_trigger_function() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$; CREATE TRIGGER inventory_probe_trigger BEFORE INSERT ON trade_proof.inventory_probe_trigger FOR EACH ROW EXECUTE FUNCTION trade_proof.inventory_probe_trigger_function();")]
    public async Task SchemaScopedCatalogSpecimensAreRejected(string sql)
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.Sql);
        await RecordVersionAsync(c);
        await ExecuteAsync(c, sql);
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, default));
    }

    [Theory]
    [InlineData("CREATE FUNCTION trade_proof.inventory_probe_aggregate_state(state integer, value integer) RETURNS integer LANGUAGE sql IMMUTABLE AS $$ SELECT state + value $$; CREATE AGGREGATE trade_proof.inventory_probe_aggregate(integer) (SFUNC = trade_proof.inventory_probe_aggregate_state, STYPE = integer, INITCOND = '0');")]
    [InlineData("CREATE FUNCTION trade_proof.inventory_probe_operator_add(left_value integer, right_value integer) RETURNS integer LANGUAGE sql IMMUTABLE AS $$ SELECT left_value + right_value $$; CREATE OPERATOR trade_proof.## (FUNCTION = trade_proof.inventory_probe_operator_add, LEFTARG = integer, RIGHTARG = integer);")]
    [InlineData("CREATE COLLATION trade_proof.inventory_probe_collation (provider = libc, locale = 'C');")]
    [InlineData("CREATE CONVERSION trade_proof.inventory_probe_conversion FOR 'UTF8' TO 'LATIN1' FROM pg_catalog.utf8_to_iso8859_1;")]
    [InlineData("CREATE OPERATOR FAMILY trade_proof.inventory_probe_family USING btree;")]
    [InlineData("CREATE OPERATOR FAMILY trade_proof.inventory_probe_family USING btree; CREATE OPERATOR CLASS trade_proof.inventory_probe_class FOR TYPE integer USING btree FAMILY trade_proof.inventory_probe_family AS OPERATOR 1 < (integer, integer), OPERATOR 2 <= (integer, integer), OPERATOR 3 = (integer, integer), OPERATOR 4 >= (integer, integer), OPERATOR 5 > (integer, integer), FUNCTION 1 pg_catalog.btint4cmp(integer, integer);")]
    [InlineData("CREATE TEXT SEARCH DICTIONARY trade_proof.inventory_probe_dictionary (TEMPLATE = pg_catalog.simple);")]
    [InlineData("CREATE TEXT SEARCH TEMPLATE trade_proof.inventory_probe_template (INIT = pg_catalog.dsimple_init, LEXIZE = pg_catalog.dsimple_lexize);")]
    [InlineData("CREATE TEXT SEARCH PARSER trade_proof.inventory_probe_parser (START = pg_catalog.prsd_start, GETTOKEN = pg_catalog.prsd_nexttoken, END = pg_catalog.prsd_end, LEXTYPES = pg_catalog.prsd_lextype, HEADLINE = pg_catalog.prsd_headline);")]
    [InlineData("CREATE TABLE trade_proof.inventory_probe_parent(value integer); CREATE TABLE trade_proof.inventory_probe_child(value integer) INHERITS (trade_proof.inventory_probe_parent);")]
    public async Task EveryAdditionalSchemaScopedCatalogRootIsRejected(string sql)
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await ExecuteAsync(c, ProgressCanonicalSchema.Sql);
        await RecordVersionAsync(c);
        await ExecuteAsync(c, sql);
        Assert.False(await ProgressSchemaInspector.ValidateAsync(c, null, default));
    }

    [Fact]
    public async Task TwoFreshDatabasesProduceThePinnedManifest()
    {
        string database = "schema_inventory_" + Guid.NewGuid().ToString("N");
        var builder = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = "postgres", Pooling = false };
        await using (var admin = new NpgsqlConnection(builder.ConnectionString))
        {
            await admin.OpenAsync();
            await ExecuteAsync(admin, "CREATE DATABASE " + database + ";");
        }

        try
        {
            builder.Database = database;
            await using var c = new NpgsqlConnection(builder.ConnectionString);
            await c.OpenAsync();
            await ExecuteAsync(c, ProgressCanonicalSchema.Sql);
            await RecordVersionAsync(c);
            Assert.Equal(ProgressCanonicalSchema.ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await ProgressSchemaInspector.ObjectManifestAsync(c, null, default));
            Assert.True(await ProgressSchemaInspector.ValidateAsync(c, null, default));
        }
        finally
        {
            builder.Database = "postgres";
            await using var admin = new NpgsqlConnection(builder.ConnectionString);
            await admin.OpenAsync();
            await ExecuteAsync(admin, "DROP DATABASE IF EXISTS " + database + " WITH (FORCE);");
        }
    }

    private static Task RecordVersionAsync(NpgsqlConnection c) => RecordVersionAsync(c, ProgressCanonicalSchema.V1);

    private static async Task RecordVersionAsync(NpgsqlConnection c, ProgressSchemaDescriptor descriptor)
    {
        await using var q = new NpgsqlCommand("INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,@version,@fingerprint,16);", c);
        q.Parameters.AddWithValue("version", descriptor.Version);
        q.Parameters.AddWithValue("fingerprint", descriptor.ExpectedFingerprint);
        await q.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(NpgsqlConnection c, string sql)
    {
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task TwoIndependentFreshV3DatabasesProduceThePinnedManifest()
    {
        await using var first = new NpgsqlConnection(_postgres.GetConnectionString());
        await first.OpenAsync();
        await ExecuteAsync(first, ProgressCanonicalSchema.V3.FullSql);
        string[] expected = ProgressCanonicalSchema.V3.ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(expected, await ProgressSchemaInspector.ObjectManifestAsync(first, null, default));
        Assert.Equal(ProgressCanonicalSchema.V3.ExpectedFingerprint, await ProgressSchemaInspector.FingerprintAsync(first, null, ProgressCanonicalSchema.V3, default));

        string database = "schema_v3_inventory_" + Guid.NewGuid().ToString("N");
        var builder = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = "postgres", Pooling = false };
        await using (var admin = new NpgsqlConnection(builder.ConnectionString))
        {
            await admin.OpenAsync();
            await ExecuteAsync(admin, "CREATE DATABASE " + database + ";");
        }
        try
        {
            builder.Database = database;
            await using var second = new NpgsqlConnection(builder.ConnectionString);
            await second.OpenAsync();
            await ExecuteAsync(second, ProgressCanonicalSchema.V3.FullSql);
            Assert.Equal(expected, await ProgressSchemaInspector.ObjectManifestAsync(second, null, default));
            Assert.Equal(ProgressCanonicalSchema.V3.ExpectedFingerprint, await ProgressSchemaInspector.FingerprintAsync(second, null, ProgressCanonicalSchema.V3, default));
        }
        finally
        {
            builder.Database = "postgres";
            await using var admin = new NpgsqlConnection(builder.ConnectionString);
            await admin.OpenAsync();
            await ExecuteAsync(admin, "DROP DATABASE IF EXISTS " + database + " WITH (FORCE);");
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, c, transaction);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection c, string sql)
    {
        await using var command = new NpgsqlCommand(sql, c);
        return await command.ExecuteScalarAsync();
    }

    private static async Task AssertConstraintAsync(NpgsqlConnection connection, string sqlState, string constraint, string sql)
    {
        PostgresException exception = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, sql));
        Assert.Equal(sqlState, exception.SqlState);
        Assert.Equal(constraint, exception.ConstraintName);
    }

    private static async Task<string[]> CatalogColumnsAsync(NpgsqlConnection connection)
    {
        const string sql = """
            SELECT c.relname || ':' || a.attnum::text || ':' || a.attname
            FROM pg_catalog.pg_attribute a
            JOIN pg_catalog.pg_class c ON c.oid=a.attrelid
            JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname='trade_proof' AND c.relkind='r' AND a.attnum>0 AND NOT a.attisdropped
            ORDER BY c.relname COLLATE "C",a.attnum;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        var columns = new List<string>();
        while (await reader.ReadAsync()) columns.Add(reader.GetString(0));
        return columns.ToArray();
    }
}
