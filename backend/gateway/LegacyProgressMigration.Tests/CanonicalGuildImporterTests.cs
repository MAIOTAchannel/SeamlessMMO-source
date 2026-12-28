using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Npgsql;
using Seamless.LegacyProgress;
using Seamless.Progress;

namespace LegacyProgressMigration.Tests;

[Collection(LegacyPostgresCollection.Name)]
public sealed class CanonicalGuildImporterTests(LegacyPostgresFixture postgres)
{
    [Fact]
    public async Task Import_PendingBatchPersistsCanonicalRowsAndReplayIsNoOp()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await using var importer = new CanonicalGuildImporter(setup.Target);

        CanonicalGuildImportResult applied = await importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
        CanonicalGuildImportResult replay = await importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);

        Assert.Equal("Applied", applied.Outcome); Assert.Equal(2, applied.ImportedGuilds);
        Assert.Equal("AlreadyApplied", replay.Outcome); Assert.Equal(2, replay.ExistingGuilds);
        Assert.Equal("Ready", await ScalarAsync<string>(setup.Target, "SELECT state FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.Equal(2L, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_state WHERE state='Active' AND revision=3 AND next_join_order=3;"));
        Assert.Equal(4L, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_member;"));
        Assert.Equal(2L, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_import_marker;"));
        Assert.Equal(0L, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_command_result;"));
        Assert.Equal("u0", await ScalarAsync<string>(setup.Target, "SELECT master_user_id FROM trade_proof.guild_state WHERE guild_id='g0';"));
        Assert.Equal(2L, await ScalarAsync<long>(setup.Target, "SELECT join_order FROM trade_proof.guild_member WHERE guild_id='g0' AND user_id='m0';"));
    }

    [Fact]
    public async Task Import_AfterClaimFailureNeedsSubsequentInvocationToResume()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        var hooks = new CanonicalGuildImporterHooks((name, _) => name == "after-claim-commit" ? throw new IOException("unknown commit") : Task.CompletedTask);
        await using (var failed = new CanonicalGuildImporter(setup.Target, hooks))
            await Assert.ThrowsAsync<IOException>(() => failed.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("Importing", await ScalarAsync<string>(setup.Target, "SELECT state FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.Equal(0L, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_state;"));
        await using var resumed = new CanonicalGuildImporter(setup.Target);
        Assert.Equal("Applied", (await resumed.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Inspect_ReadyAcceptsRuntimeMutationButRejectsMarkerCorruption()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await using var importer = new CanonicalGuildImporter(setup.Target);
        await importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
        await ExecuteAsync(setup.Target, "BEGIN; SET CONSTRAINTS ALL DEFERRED; DELETE FROM trade_proof.guild_member WHERE guild_id='g0'; UPDATE trade_proof.guild_state SET state='Disbanded',master_user_id=NULL,revision=4,next_join_order=1 WHERE guild_id='g0'; UPDATE trade_proof.guild_state SET name='Changed',master_user_id='m1',revision=4,next_join_order=3 WHERE guild_id='g1'; INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('runtime','Active','Runtime','runtime-user',1,2); INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('runtime-user','runtime',1); INSERT INTO trade_proof.guild_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES('u0',1,@id,decode(repeat('a',64),'hex'),'x','ok','{}'); COMMIT;", ("id", Guid.NewGuid()));
        Assert.Equal("Ready", (await importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None)).State);
        await ExecuteAsync(setup.Target, "UPDATE trade_proof.guild_import_marker SET payload_sha256=repeat('a',64) WHERE guild_id='g0';");
        Assert.Equal("RecoveryRequired", (await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None))).Code);
    }

    [Fact]
    public async Task Inspect_ReportsActualPendingCountsAndConflictsWithExclusiveLock()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await using var importer = new CanonicalGuildImporter(setup.Target);
        CanonicalGuildImportStatus pending = await importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
        Assert.Equal("Pending", pending.State); Assert.Equal(0, pending.GuildCount); Assert.Equal(0, pending.MarkerCount);
        await using var held = new NpgsqlConnection(setup.Target); await held.OpenAsync();
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_lock(pg_catalog.hashtextextended(@name,0));", held))
        { lockCommand.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName); await lockCommand.ExecuteNonQueryAsync(); }
        try
        {
            Assert.Equal("CutoverBusy", (await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None))).Code);
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(pg_catalog.hashtextextended(@name,0));", held); unlock.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName); await unlock.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData("guild_state")]
    [InlineData("guild_member")]
    [InlineData("guild_import_marker")]
    [InlineData("guild_command_result")]
    public async Task Import_RejectsEveryPreexistingPendingGuildTableWithoutAdoption(string table)
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        string sql = table switch
        {
            "guild_state" => "BEGIN; SET CONSTRAINTS ALL DEFERRED; INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('existing','Active','Existing','existing-user',1,2); INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('existing-user','existing',1); COMMIT;",
            "guild_member" => "BEGIN; SET CONSTRAINTS ALL DEFERRED; INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('existing','Active','Existing','existing-user',1,2); INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('existing-user','existing',1); COMMIT;",
            "guild_import_marker" => "BEGIN; SET CONSTRAINTS ALL DEFERRED; INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('existing','Active','Existing','existing-user',1,2); INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('existing-user','existing',1); INSERT INTO trade_proof.guild_import_marker(guild_id,source_logical_id,source_identity_sha256,source_revision,payload_sha256,canonical_revision) VALUES('existing','x',repeat('a',64),1,repeat('b',64),1); COMMIT;",
            _ => "INSERT INTO trade_proof.guild_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES('existing-user',1,@id,decode(repeat('a',64),'hex'),'x','ok','{}');"
        };
        if (table == "guild_command_result") await ExecuteAsync(setup.Target, sql, ("id", Guid.NewGuid())); else await ExecuteAsync(setup.Target, sql);

        await using var importer = new CanonicalGuildImporter(setup.Target);
        LegacyMigrationException failure = await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("RecoveryRequired", failure.Code);
        Assert.Equal("Pending", await ScalarAsync<string>(setup.Target, "SELECT state FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.True(await ScalarAsync<long>(setup.Target, $"SELECT COUNT(*) FROM trade_proof.{table};") > 0);
    }

    [Theory]
    [InlineData("UPDATE trade_proof.progress_schema_state SET schema_fingerprint=repeat('0',64) WHERE id=1;", "TargetSchemaMismatch")]
    [InlineData("UPDATE trade_proof.progress_cutover_state SET state='Importing' WHERE id=1;", "CutoverOperationConflict")]
    [InlineData("UPDATE trade_proof.progress_cutover_operation SET phase='Frozen' WHERE id=1;", "CutoverOperationConflict")]
    [InlineData("UPDATE trade_proof.progress_cutover_operation SET operation_id=gen_random_uuid() WHERE id=1;", "CutoverOperationConflict")]
    public async Task Import_PreflightMismatchFailsBeforeGuildDml(string mutation, string code)
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await ExecuteAsync(setup.Target, mutation);
        await using var importer = new CanonicalGuildImporter(setup.Target);

        LegacyMigrationException failure = await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal(code, failure.Code);
        await AssertNoGuildImportAsync(setup.Target, "Pending");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Import_RejectsV1AndV2TargetBeforeGuildDml(int version)
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await ExecuteAsync(setup.Target, "UPDATE trade_proof.progress_schema_state SET schema_version=@version WHERE id=1;", ("version", version));
        await using var importer = new CanonicalGuildImporter(setup.Target);

        LegacyMigrationException failure = await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("TargetSchemaMismatch", failure.Code);
        await AssertNoGuildImportAsync(setup.Target, "Pending");
    }

    [Fact]
    public async Task Import_RejectsWrongTargetArtifactBeforeReadingOrGuildDml()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        CutoverPlanArtifact parent = CutoverPlanArtifact.Create(setup.Parent.OperationId, SourceIdentity.Hash("other-target"), setup.Parent.BatchManifestSha256, setup.Parent.ItemsCatalog, setup.Parent.QuestsCatalog, setup.Parent.SkillsCatalog, setup.Parent.CatalogIdentity, setup.Parent.Sources);
        GuildCutoverPlanArtifact guild = GuildCutoverPlanArtifact.Create(setup.Guild.GuildOperationId, parent, setup.Guild.GuildBatchManifestSha256, setup.Guild.Sources);
        CanonicalGuildImporterSource original = setup.Sources[0];
        LegacySourceFenceOwner parentOwner = original.ParentSource.FenceContext.Owner with { CutoverPlanSha256 = parent.CutoverPlanSha256 };
        LegacyGuildSourceFenceOwner guildOwner = original.GuildContext.Owner with { GuildPlanSha256 = guild.GuildPlanSha256, ParentOwner = parentOwner };
        var source = new CanonicalGuildImporterSource(original.ParentSource with { FenceContext = new LegacySourceFenceContext(parentOwner, original.ParentSource.FenceContext.Reviewer) }, original.GuildFence, new LegacyGuildSourceFenceContext(guildOwner, original.GuildContext.Reader, new LegacyReadLimits()));
        await using var importer = new CanonicalGuildImporter(setup.Target);

        Assert.Equal("TargetIdentityConflict", (await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.ImportAsync(parent, guild, [source], new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None))).Code);
        await AssertNoGuildImportAsync(setup.Target, "Pending");
    }

    [Theory]
    [InlineData("guild_command_result")]
    [InlineData("guild_import_marker")]
    public async Task Import_RejectsImportingResidueWithoutRepair(string table)
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        var hooks = new CanonicalGuildImporterHooks((name, _) => name == "after-claim-commit" ? throw new IOException("leave importing") : Task.CompletedTask);
        await using (var claimed = new CanonicalGuildImporter(setup.Target, hooks)) await Assert.ThrowsAsync<IOException>(() => claimed.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));
        string sql = table == "guild_command_result"
            ? "INSERT INTO trade_proof.guild_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES('x',1,@id,decode(repeat('a',64),'hex'),'x','ok','{}');"
            : "BEGIN; SET CONSTRAINTS ALL DEFERRED; INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('x','Active','X','x',1,2); INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('x','x',1); INSERT INTO trade_proof.guild_import_marker(guild_id,source_logical_id,source_identity_sha256,source_revision,payload_sha256,canonical_revision) VALUES('x','x',repeat('a',64),1,repeat('b',64),1); COMMIT;";
        if (table == "guild_command_result") await ExecuteAsync(setup.Target, sql, ("id", Guid.NewGuid())); else await ExecuteAsync(setup.Target, sql);
        await using var importer = new CanonicalGuildImporter(setup.Target);

        Assert.Equal("RecoveryRequired", (await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None))).Code);
        Assert.Equal("Importing", await ScalarAsync<string>(setup.Target, "SELECT state FROM trade_proof.guild_cutover_state WHERE id=1;"));
    }

    [Theory]
    [InlineData("before-claim-commit", "Pending", 0L)]
    [InlineData("after-claim-commit", "Importing", 0L)]
    [InlineData("before-ready-commit", "Importing", 0L)]
    [InlineData("after-ready-commit", "Ready", 2L)]
    public async Task Import_UnknownCommitBarriersLeaveOnlyThePrecedingDurableState(string barrier, string expectedState, long expectedRows)
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        var hooks = new CanonicalGuildImporterHooks((name, _) => name == barrier ? throw new IOException("injected unknown commit") : Task.CompletedTask);
        await using var importer = new CanonicalGuildImporter(setup.Target, hooks);

        await Assert.ThrowsAsync<IOException>(() => importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal(expectedState, await ScalarAsync<string>(setup.Target, "SELECT state FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.Equal(expectedRows, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_state;"));
        if (expectedState != "Ready")
        {
            await using var resumed = new CanonicalGuildImporter(setup.Target);
            Assert.Equal("Applied", (await resumed.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None)).Outcome);
        }
    }

    [Theory]
    [InlineData("UPDATE trade_proof.guild_cutover_state SET state='Importing',operation_id=gen_random_uuid(),source_manifest_sha256=repeat('a',64),batch_manifest_sha256=repeat('b',64),started_at=clock_timestamp() WHERE id=1;", "RecoveryRequired")]
    [InlineData("DELETE FROM trade_proof.guild_cutover_state WHERE id=1;", "TargetStateMissing")]
    public async Task Import_RejectsForeignOrMissingGuildSingleton(string mutation, string code)
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await ExecuteAsync(setup.Target, mutation);
        await using var importer = new CanonicalGuildImporter(setup.Target);

        LegacyMigrationException failure = await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal(code, failure.Code);
        Assert.Equal(0L, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_state;"));
    }

    [Fact]
    public async Task Import_RejectsCrossWiredParentTupleBeforeAnyTargetDml()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        CanonicalImportSource wrongParent = setup.Sources[0].ParentSource with { ExpectedSourceIdentitySha256 = SourceIdentity.Hash("different-source") };
        IReadOnlyList<CanonicalGuildImporterSource> crossed = [setup.Sources[0] with { ParentSource = wrongParent }];
        await using var importer = new CanonicalGuildImporter(setup.Target);

        LegacyMigrationException failure = await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.ImportAsync(setup.Parent, setup.Guild, crossed, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("GuildSourceBindingConflict", failure.Code);
        await AssertNoGuildImportAsync(setup.Target, "Pending");
    }

    [Fact]
    public async Task Import_MissingParentMarkerRejectsBeforeClaimWithoutChangingGuildRowsOrTimestamp()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        DateTime timestamp = await ScalarAsync<DateTime>(setup.Target, "SELECT updated_at FROM trade_proof.guild_cutover_state WHERE id=1;");
        await ExecuteAsync(setup.Target, "DELETE FROM trade_proof.legacy_player_import WHERE user_id='u0';");
        await using var importer = new CanonicalGuildImporter(setup.Target);

        LegacyMigrationException failure = await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("ImportVerificationFailed", failure.Code);
        await AssertNoGuildImportAsync(setup.Target, "Pending");
        Assert.Equal(timestamp, await ScalarAsync<DateTime>(setup.Target, "SELECT updated_at FROM trade_proof.guild_cutover_state WHERE id=1;"));
    }

    [Fact]
    public async Task Import_CancellationBeforeClaimDoesNotCreateDurableState()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await using var importer = new CanonicalGuildImporter(setup.Target);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), cancelled.Token));

        await AssertNoGuildImportAsync(setup.Target, "Pending");
    }

    [Fact]
    public async Task Import_AfterClaimSourceFailureLeavesOnlyEmptyImporting()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        var fail = new ToggleGuildReader(setup.Sources[0].GuildContext.Reader);
        IReadOnlyList<CanonicalGuildImporterSource> sources = [setup.Sources[0] with { GuildContext = new LegacyGuildSourceFenceContext(setup.Sources[0].GuildContext.Owner, fail, new LegacyReadLimits()) }];
        var hooks = new CanonicalGuildImporterHooks((name, _) =>
        {
            if (name == "after-claim-commit") fail.Unavailable = true;
            return Task.CompletedTask;
        });
        await using var importer = new CanonicalGuildImporter(setup.Target, hooks);

        LegacyMigrationException failure = await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.ImportAsync(setup.Parent, setup.Guild, sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("LegacySourceUnavailable", failure.Code);
        await AssertNoGuildImportAsync(setup.Target, "Importing");
    }

    [Theory]
    [InlineData("DELETE FROM trade_proof.guild_import_marker WHERE guild_id='g0';")]
    [InlineData("UPDATE trade_proof.guild_import_marker SET source_revision=99 WHERE guild_id='g0';")]
    [InlineData("DELETE FROM trade_proof.guild_member WHERE guild_id='g0'; DELETE FROM trade_proof.guild_import_marker WHERE guild_id='g0'; DELETE FROM trade_proof.guild_state WHERE guild_id='g0';")]
    [InlineData("UPDATE trade_proof.guild_state SET revision=1 WHERE guild_id='g0';")]
    public async Task Inspect_ReadyTamperRequiresRecoveryWithoutRepair(string mutation)
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await using var importer = new CanonicalGuildImporter(setup.Target);
        await importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
        await ExecuteAsync(setup.Target, mutation);
        DateTime timestamp = await ScalarAsync<DateTime>(setup.Target, "SELECT updated_at FROM trade_proof.guild_cutover_state WHERE id=1;");

        LegacyMigrationException failure = await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("RecoveryRequired", failure.Code);
        Assert.Equal(timestamp, await ScalarAsync<DateTime>(setup.Target, "SELECT updated_at FROM trade_proof.guild_cutover_state WHERE id=1;"));
    }

    [Theory]
    [InlineData("UPDATE trade_proof.progress_cutover_state SET source_manifest_sha256=repeat('a',64) WHERE id=1;")]
    [InlineData("UPDATE trade_proof.progress_schema_state SET schema_fingerprint=repeat('a',64) WHERE id=1;")]
    public async Task Inspect_ReadyParentOrSchemaCorruptionRequiresRecovery(string mutation)
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await using var importer = new CanonicalGuildImporter(setup.Target);
        await importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
        await ExecuteAsync(setup.Target, mutation);

        Assert.Equal("RecoveryRequired", (await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None))).Code);
    }

    [Fact]
    public async Task Inspect_ReadyLostSourceFenceRequiresRecovery()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await using var importer = new CanonicalGuildImporter(setup.Target);
        await importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
        await setup.Sources[0].GuildFence.UnfreezeAsync(setup.Sources[0].GuildContext, CancellationToken.None);

        Assert.Equal("RecoveryRequired", (await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None))).Code);
    }

    [Fact]
    public async Task Inspect_ReadyForeignOperationTupleRequiresRecoveryWithoutChangingRowsOrTimestamp()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await using var importer = new CanonicalGuildImporter(setup.Target);
        await importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
        long guilds = await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_state;");
        long members = await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_member;");
        long markers = await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_import_marker;");
        await ExecuteAsync(setup.Target, "UPDATE trade_proof.guild_cutover_state SET operation_id=gen_random_uuid() WHERE id=1;");
        DateTime timestamp = await ScalarAsync<DateTime>(setup.Target, "SELECT updated_at FROM trade_proof.guild_cutover_state WHERE id=1;");

        LegacyMigrationException failure = await Assert.ThrowsAsync<LegacyMigrationException>(() => importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("RecoveryRequired", failure.Code);
        Assert.Equal(guilds, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_state;"));
        Assert.Equal(members, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_member;"));
        Assert.Equal(markers, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_import_marker;"));
        Assert.Equal(timestamp, await ScalarAsync<DateTime>(setup.Target, "SELECT updated_at FROM trade_proof.guild_cutover_state WHERE id=1;"));
    }

    [Fact]
    public async Task Inspect_ReadOnlyDefaultLeavesEveryTimestampUntouched()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        DateTime guildBefore = await ScalarAsync<DateTime>(setup.Target, "SELECT updated_at FROM trade_proof.guild_cutover_state WHERE id=1;");
        DateTime parentBefore = await ScalarAsync<DateTime>(setup.Target, "SELECT updated_at FROM trade_proof.progress_cutover_state WHERE id=1;");
        string readOnly = setup.Target + ";Options=-c default_transaction_read_only=on";
        await using var importer = new CanonicalGuildImporter(readOnly);

        CanonicalGuildImportStatus result = await importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);

        Assert.Equal("Pending", result.State);
        Assert.Equal(guildBefore, await ScalarAsync<DateTime>(setup.Target, "SELECT updated_at FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.Equal(parentBefore, await ScalarAsync<DateTime>(setup.Target, "SELECT updated_at FROM trade_proof.progress_cutover_state WHERE id=1;"));
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Importing")]
    [InlineData("Ready")]
    public async Task Inspect_ReadOnlyWorksForEveryExactState(string state)
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        if (state == "Importing")
        {
            var hooks = new CanonicalGuildImporterHooks((name, _) => name == "after-claim-commit" ? throw new IOException("claimed") : Task.CompletedTask);
            await using var claimed = new CanonicalGuildImporter(setup.Target, hooks);
            await Assert.ThrowsAsync<IOException>(() => claimed.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None));
        }
        else if (state == "Ready") { await using var applied = new CanonicalGuildImporter(setup.Target); await applied.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None); }
        await using var readOnly = new CanonicalGuildImporter(setup.Target + ";Options=-c default_transaction_read_only=on");

        Assert.Equal(state, (await readOnly.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None)).State);
    }

    [Fact]
    public async Task Inspect_SharedLockCoexistsWithAnotherSharedReader()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        await using var held = new NpgsqlConnection(setup.Target); await held.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_lock_shared(pg_catalog.hashtextextended(@name,0));", held)) { command.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName); await command.ExecuteNonQueryAsync(); }
        try
        {
            await using var importer = new CanonicalGuildImporter(setup.Target);
            Assert.Equal("Pending", (await importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None)).State);
        }
        finally { await using var command = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock_shared(pg_catalog.hashtextextended(@name,0));", held); command.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName); await command.ExecuteNonQueryAsync(); }
    }

    [Fact]
    public async Task Import_HoldsExclusiveLockAgainstSharedRuntimeAndAnotherImporter()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooks = new CanonicalGuildImporterHooks(async (name, _) => { if (name == "after-claim-commit") { reached.TrySetResult(); await release.Task; } });
        await using var first = new CanonicalGuildImporter(setup.Target, hooks);
        Task<CanonicalGuildImportResult> running = first.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.False(await TrySharedLockAsync(setup.Target));
            await using var second = new CanonicalGuildImporter(setup.Target);
            Assert.Equal("CutoverBusy", (await Assert.ThrowsAsync<LegacyMigrationException>(() => second.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None))).Code);
        }
        finally { release.TrySetResult(); }
        Assert.Equal("Applied", (await running).Outcome);
    }

    [Fact]
    public async Task Import_SnapshotsCallerSourceListBeforeBarrierMutation()
    {
        await using GuildImportFixture setup = await GuildImportFixture.CreateAsync(postgres);
        var callerList = setup.Sources.ToList();
        var hooks = new CanonicalGuildImporterHooks((name, _) => { if (name == "before-claim-commit") callerList.Clear(); return Task.CompletedTask; });
        await using var importer = new CanonicalGuildImporter(setup.Target, hooks);

        CanonicalGuildImportResult result = await importer.ImportAsync(setup.Parent, setup.Guild, callerList, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);

        Assert.Equal("Applied", result.Outcome);
        Assert.Empty(callerList);
        Assert.Equal("Ready", (await importer.InspectAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None)).State);
    }

    [Fact]
    public async Task Import_MixedSqliteAndPostgresSourcesPreservesOrderedMarkersAndFences()
    {
        await using MixedGuildImportFixture setup = await MixedGuildImportFixture.CreateAsync(postgres);
        await using var importer = new CanonicalGuildImporter(setup.Target);

        CanonicalGuildImportResult applied = await importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
        CanonicalGuildImportResult replay = await importer.ImportAsync(setup.Parent, setup.Guild, setup.Sources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);

        Assert.Equal("Applied", applied.Outcome); Assert.Equal(2, applied.ImportedGuilds);
        Assert.Equal("AlreadyApplied", replay.Outcome);
        Assert.Equal("a", await ScalarAsync<string>(setup.Target, "SELECT source_logical_id FROM trade_proof.guild_import_marker WHERE guild_id='g0';"));
        Assert.Equal("b", await ScalarAsync<string>(setup.Target, "SELECT source_logical_id FROM trade_proof.guild_import_marker WHERE guild_id='g1';"));
        Assert.Equal(2L, await ScalarAsync<long>(setup.Target, "SELECT COUNT(*) FROM trade_proof.guild_import_marker;"));
        foreach (CanonicalGuildImporterSource source in setup.Sources)
        {
            Assert.True((await source.ParentSource.Fence.GetStatusAsync(source.ParentSource.FenceContext, CancellationToken.None)).IsOwnedFrozen);
            Assert.True((await source.GuildFence.GetStatusAsync(source.GuildContext, CancellationToken.None)).IsOwnedFrozen);
        }
    }

    private static async Task AssertNoGuildImportAsync(string target, string state)
    {
        Assert.Equal(state, await ScalarAsync<string>(target, "SELECT state FROM trade_proof.guild_cutover_state WHERE id=1;"));
        Assert.Equal(0L, await ScalarAsync<long>(target, "SELECT COUNT(*) FROM trade_proof.guild_state;"));
        Assert.Equal(0L, await ScalarAsync<long>(target, "SELECT COUNT(*) FROM trade_proof.guild_member;"));
        Assert.Equal(0L, await ScalarAsync<long>(target, "SELECT COUNT(*) FROM trade_proof.guild_import_marker;"));
    }

    private static async Task<bool> TrySharedLockAsync(string target)
    {
        await using var connection = new NpgsqlConnection(target); await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT pg_catalog.pg_try_advisory_lock_shared(pg_catalog.hashtextextended(@name,0));", connection);
        command.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
        bool acquired = (bool)(await command.ExecuteScalarAsync())!;
        if (acquired)
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock_shared(pg_catalog.hashtextextended(@name,0));", connection);
            unlock.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName); await unlock.ExecuteNonQueryAsync();
        }
        return acquired;
    }

    private static async Task ExecuteAsync(string cs, string sql, params (string Name, object Value)[] values)
    { await using var c = new NpgsqlConnection(cs); await c.OpenAsync(); await using var command = new NpgsqlCommand(sql, c); foreach ((string name, object value) in values) command.Parameters.AddWithValue(name, value); await command.ExecuteNonQueryAsync(); }
    private static async Task<T> ScalarAsync<T>(string cs, string sql)
    { await using var c = new NpgsqlConnection(cs); await c.OpenAsync(); await using var command = new NpgsqlCommand(sql, c); return (T)(await command.ExecuteScalarAsync())!; }

    private sealed class GuildImportFixture : IAsyncDisposable
    {
        private readonly SqliteLegacyProgressReader _player; private readonly SqliteLegacyGuildReader _guild; private readonly string _path;
        private GuildImportFixture(string target, string path, SqliteLegacyProgressReader player, SqliteLegacyGuildReader guild, CutoverPlanArtifact parent, GuildCutoverPlanArtifact artifact, IReadOnlyList<CanonicalGuildImporterSource> sources)
            => (Target, _path, _player, _guild, Parent, Guild, Sources) = (target, path, player, guild, parent, artifact, sources);
        internal string Target { get; } internal CutoverPlanArtifact Parent { get; } internal GuildCutoverPlanArtifact Guild { get; } internal IReadOnlyList<CanonicalGuildImporterSource> Sources { get; }

        internal static async Task<GuildImportFixture> CreateAsync(LegacyPostgresFixture postgres)
        {
            string path = Path.Combine(Path.GetTempPath(), "canonical-guild-import-" + Guid.NewGuid().ToString("N") + ".db");
            await using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                await sqlite.OpenAsync();
                await new SqliteCommand("CREATE TABLE player_progress(user_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO player_progress VALUES('u0',3,@p,'now'); INSERT INTO player_progress VALUES('u1',3,@p,'now'); INSERT INTO guild_progress VALUES('g0',3,@g0,'now'); INSERT INTO guild_progress VALUES('g1',3,@g1,'now');", sqlite) { Parameters = { new SqliteParameter("@p", TestData.ValidJson), new SqliteParameter("@g0", GuildJson("g0", "Guild Zero", "u0", "u0", "m0")), new SqliteParameter("@g1", GuildJson("g1", "Guild One", "u1", "u1", "m1")) } }.ExecuteNonQueryAsync();
            }
            var player = new SqliteLegacyProgressReader(path); var guildReader = new SqliteLegacyGuildReader(path); LegacyValidationContext validation = TestData.CreateValidationContext();
            IReadOnlyList<LegacyStoredRecord> records = await player.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None);
            LegacyInspectionReport playerReview = LegacyManifestBuilder.Build("dry-run", player.SourceKind, player.SourceIdentitySha256, records, validation.Validator, validation.Identity);
            string target = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync()) { Pooling = false }.ConnectionString; string identity = await TargetIdentityAsync(target);
            string items = Path.Combine(AppContext.BaseDirectory, "items.json"), quests = Path.Combine(AppContext.BaseDirectory, "quests.json"), skills = Path.Combine(AppContext.BaseDirectory, "skills.json");
            CutoverPlanSource source = new("source-a", "sqlite", Path.GetFullPath(path), player.SourceIdentitySha256, playerReview.SourceManifestSha256, playerReview.PlanSha256!);
            CutoverPlanArtifact unsigned = CutoverPlanArtifact.Create(Guid.NewGuid(), identity, PlayerBatch([source]), new(items, validation.Identity.ItemsSha256), new(quests, validation.Identity.QuestsSha256), new(skills, validation.Identity.SkillsSha256), validation.Identity, [source]);
            var parentOwner = new LegacySourceFenceOwner(unsigned.OperationId, unsigned.CutoverPlanSha256, source.LogicalId, source.SourceIdentitySha256, source.SourceManifestSha256, source.PlanSha256);
            var parentFence = LegacySourceFence.ForSqlite(path); var parentContext = new LegacySourceFenceContext(parentOwner, new PlayerReviewer(path, validation));
            await parentFence.FreezeAsync(parentContext, CancellationToken.None);
            LegacyGuildSourceSnapshot guildSnapshot = await guildReader.ReadAsync(new LegacyReadLimits(), CancellationToken.None); string guildManifest = LegacyGuildManifestBuilder.Build(guildSnapshot).SourceManifestSha256;
            string guildBatch = CanonicalGuildImportPlanner.ComputeBatchHash([new PlannedGuildSource(source.LogicalId, source.SourceIdentitySha256, guildManifest, [])]);
            GuildCutoverPlanArtifact guild = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), unsigned, guildBatch, [new(source.LogicalId, "sqlite", Path.GetFullPath(path), source.SourceIdentitySha256, guildManifest)]);
            var guildOwner = new LegacyGuildSourceFenceOwner(guild.GuildOperationId, guild.GuildPlanSha256, parentOwner, guildManifest);
            var guildFence = LegacyGuildSourceFence.ForSqlite(path); var guildContext = new LegacyGuildSourceFenceContext(guildOwner, guildReader, new LegacyReadLimits());
            await guildFence.FreezeAsync(guildContext, CancellationToken.None);
            var parentSource = new CanonicalImportSource(player, source.SourceIdentitySha256, source.SourceManifestSha256, source.PlanSha256, source.LogicalId, parentFence, parentContext);
            CanonicalImportPlan parentPlan = await CanonicalImportPlanner.BuildAsync([parentSource], validation, new LegacyReadLimits(), CancellationToken.None);
            await ExecuteAsync(target, ProgressCanonicalSchema.V3.FullSql + ProgressCutoverSchema.Sql);
            await ExecuteAsync(target, "INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,3,@fingerprint,16); INSERT INTO trade_proof.guild_cutover_state(id,state) VALUES(1,'Pending'); UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=@batch; INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,@operation,'Completed',@target,@batch,@plan);", ("fingerprint", ProgressCanonicalSchema.V3ExpectedFingerprint), ("batch", unsigned.BatchManifestSha256), ("operation", unsigned.OperationId), ("target", identity), ("plan", unsigned.CutoverPlanSha256));
            foreach ((PlannedLegacySource planned, LegacyStoredRecord record) in parentPlan.Records)
            {
                LegacyManifestEntry entry = planned.Report.Records.Single(value => value.UserId == record.UserId);
                await ExecuteAsync(target, "INSERT INTO trade_proof.player_root(user_id,progress_revision) VALUES(@user,@revision); INSERT INTO trade_proof.legacy_player_import(user_id,source_identity_sha256,source_revision,source_payload_sha256,imported_progress_revision) VALUES(@user,@identity,@revision,@payload,@revision);", ("user", record.UserId), ("revision", record.Revision), ("identity", planned.SourceIdentitySha256), ("payload", entry.PayloadSha256));
            }
            return new(target, path, player, guildReader, unsigned, guild, [new(parentSource, guildFence, guildContext)]);
        }
        internal static string PlayerBatch(IReadOnlyList<CutoverPlanSource> sources)
        { using var stream = new MemoryStream(); Write(stream, "legacy-progress-batch-v1"); WriteInt(stream, sources.Count); foreach (CutoverPlanSource source in sources) { Write(stream, source.LogicalId); Write(stream, source.SourceIdentitySha256); Write(stream, source.SourceManifestSha256); Write(stream, source.PlanSha256); } return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray())); }
        private static void Write(Stream stream, string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); WriteInt(stream, bytes.Length); stream.Write(bytes); }
        private static void WriteInt(Stream stream, int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, value); stream.Write(bytes); }
        internal static string GuildJson(string id, string name, string master, params string[] members) => "{\"SchemaVersion\":1,\"GuildId\":\"" + id + "\",\"Name\":\"" + name + "\",\"MasterUserId\":\"" + master + "\",\"MemberUserIds\":[\"" + string.Join("\",\"", members) + "\"]}";
        internal static async Task<string> TargetIdentityAsync(string cs) { var builder = new NpgsqlConnectionStringBuilder(cs) { Pooling = false }; await using var c = new NpgsqlConnection(builder.ConnectionString); await c.OpenAsync(); await using var command = new NpgsqlCommand("SELECT current_user;", c); return SourceIdentity.ForPostgresResolved(SourceIdentity.ForPostgresConfig(builder), (string)(await command.ExecuteScalarAsync())!, "trade_proof"); }
        public async ValueTask DisposeAsync() { await _player.DisposeAsync(); await _guild.DisposeAsync(); SqliteConnection.ClearAllPools(); File.Delete(_path); }
    }
    private sealed class PlayerReviewer(string path, LegacyValidationContext validation) : ILegacySourceFenceReviewer
    { public async Task<LegacySourceFenceReview> RebuildAfterFenceAsync(CancellationToken ct) { await using var reader = new SqliteLegacyProgressReader(path); IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(new LegacyReadLimits(), ct); LegacyInspectionReport report = LegacyManifestBuilder.Build("dry-run", reader.SourceKind, reader.SourceIdentitySha256, records, validation.Validator, validation.Identity); return new(reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!); } }

    private sealed class MixedGuildImportFixture : IAsyncDisposable
    {
        private readonly string _sqlitePath; private readonly ILegacyProgressReader[] _players; private readonly ILegacyGuildReader[] _guilds;
        private MixedGuildImportFixture(string target, string sqlitePath, ILegacyProgressReader[] players, ILegacyGuildReader[] guilds, CutoverPlanArtifact parent, GuildCutoverPlanArtifact guild, IReadOnlyList<CanonicalGuildImporterSource> sources)
            => (Target, _sqlitePath, _players, _guilds, Parent, Guild, Sources) = (target, sqlitePath, players, guilds, parent, guild, sources);
        internal string Target { get; } internal CutoverPlanArtifact Parent { get; } internal GuildCutoverPlanArtifact Guild { get; } internal IReadOnlyList<CanonicalGuildImporterSource> Sources { get; }

        internal static async Task<MixedGuildImportFixture> CreateAsync(LegacyPostgresFixture fixture)
        {
            string sqlitePath = Path.Combine(Path.GetTempPath(), "canonical-guild-mixed-" + Guid.NewGuid().ToString("N") + ".db");
            string postgresSource = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
            try
            {
                await using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sqlitePath }.ToString()))
                { await sqlite.OpenAsync(); await new SqliteCommand("CREATE TABLE player_progress(user_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO player_progress VALUES('u0',3,@p,'now'); INSERT INTO guild_progress VALUES('g0',3,@g,'now');", sqlite) { Parameters = { new SqliteParameter("@p", TestData.ValidJson), new SqliteParameter("@g", GuildImportFixture.GuildJson("g0", "Guild Zero", "u0", "u0", "m0")) } }.ExecuteNonQueryAsync(); }
                await ExecuteAsync(postgresSource, "CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO player_progress VALUES('u1',3,@p,clock_timestamp()); INSERT INTO guild_progress VALUES('g1',3,@g,clock_timestamp());", ("p", TestData.ValidJson), ("g", GuildImportFixture.GuildJson("g1", "Guild One", "u1", "u1", "m1")));
                var players = new ILegacyProgressReader[] { new SqliteLegacyProgressReader(sqlitePath), new PostgresLegacyProgressReader(postgresSource) };
                var guildReaders = new ILegacyGuildReader[] { new SqliteLegacyGuildReader(sqlitePath), new PostgresLegacyGuildReader(postgresSource) };
                LegacyValidationContext validation = TestData.CreateValidationContext();
                var reports = new LegacyInspectionReport[2]; var guildManifests = new string[2];
                for (int i = 0; i < 2; i++) { reports[i] = LegacyManifestBuilder.Build("dry-run", players[i].SourceKind, players[i].SourceIdentitySha256, await players[i].ReadAllAsync(new LegacyReadLimits(), CancellationToken.None), validation.Validator, validation.Identity); guildManifests[i] = LegacyGuildManifestBuilder.Build(await guildReaders[i].ReadAsync(new LegacyReadLimits(), CancellationToken.None)).SourceManifestSha256; }
                string target = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString; string identity = await GuildImportFixture.TargetIdentityAsync(target);
                string items = Path.Combine(AppContext.BaseDirectory, "items.json"), quests = Path.Combine(AppContext.BaseDirectory, "quests.json"), skills = Path.Combine(AppContext.BaseDirectory, "skills.json");
                ILegacySourceFenceReviewer[] reviewers = [new PlayerReviewer(sqlitePath, validation), new PostgresPlayerReviewer(postgresSource, validation)];
                LegacySourceFenceReview[] reviews = [await reviewers[0].RebuildAfterFenceAsync(CancellationToken.None), await reviewers[1].RebuildAfterFenceAsync(CancellationToken.None)];
                CutoverPlanSource[] sourceDefs = [new("a", "sqlite", Path.GetFullPath(sqlitePath), reviews[0].SourceIdentitySha256, reviews[0].SourceManifestSha256, reviews[0].SourcePlanSha256), new("b", "postgres", "MIXED_POSTGRES_SOURCE", reviews[1].SourceIdentitySha256, reviews[1].SourceManifestSha256, reviews[1].SourcePlanSha256)];
                CutoverPlanArtifact parent = CutoverPlanArtifact.Create(Guid.NewGuid(), identity, GuildImportFixture.PlayerBatch(sourceDefs), new(items, validation.Identity.ItemsSha256), new(quests, validation.Identity.QuestsSha256), new(skills, validation.Identity.SkillsSha256), validation.Identity, sourceDefs);
                LegacySourceFence[] parentFences = [LegacySourceFence.ForSqlite(sqlitePath), LegacySourceFence.ForPostgres(postgresSource)];
                var parentContexts = new LegacySourceFenceContext[2];
                for (int i = 0; i < 2; i++) { parentContexts[i] = new(new(parent.OperationId, parent.CutoverPlanSha256, sourceDefs[i].LogicalId, sourceDefs[i].SourceIdentitySha256, sourceDefs[i].SourceManifestSha256, sourceDefs[i].PlanSha256), reviewers[i]); await parentFences[i].FreezeAsync(parentContexts[i], CancellationToken.None); }
                GuildCutoverPlanArtifact guild = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, CanonicalGuildImportPlanner.ComputeBatchHash([new("a", sourceDefs[0].SourceIdentitySha256, guildManifests[0], []), new("b", sourceDefs[1].SourceIdentitySha256, guildManifests[1], [])]), [new("a", "sqlite", Path.GetFullPath(sqlitePath), sourceDefs[0].SourceIdentitySha256, guildManifests[0]), new("b", "postgres", "MIXED_POSTGRES_SOURCE", sourceDefs[1].SourceIdentitySha256, guildManifests[1])]);
                var sources = new CanonicalGuildImporterSource[2];
                for (int i = 0; i < 2; i++) { var guildFence = i == 0 ? LegacyGuildSourceFence.ForSqlite(sqlitePath) : LegacyGuildSourceFence.ForPostgres(postgresSource); var guildContext = new LegacyGuildSourceFenceContext(new(guild.GuildOperationId, guild.GuildPlanSha256, parentContexts[i].Owner, guildManifests[i]), guildReaders[i], new LegacyReadLimits()); await guildFence.FreezeAsync(guildContext, CancellationToken.None); sources[i] = new(new(players[i], sourceDefs[i].SourceIdentitySha256, sourceDefs[i].SourceManifestSha256, sourceDefs[i].PlanSha256, sourceDefs[i].LogicalId, parentFences[i], parentContexts[i]), guildFence, guildContext); }
                CanonicalImportPlan parentPlan = await CanonicalImportPlanner.BuildAsync(sources.Select(static s => s.ParentSource).ToArray(), validation, new LegacyReadLimits(), CancellationToken.None);
                await ExecuteAsync(target, ProgressCanonicalSchema.V3.FullSql + ProgressCutoverSchema.Sql); await ExecuteAsync(target, "INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,3,@f,16); INSERT INTO trade_proof.guild_cutover_state(id,state) VALUES(1,'Pending'); UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=@batch; INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,@op,'Completed',@target,@batch,@plan);", ("f", ProgressCanonicalSchema.V3ExpectedFingerprint), ("batch", parent.BatchManifestSha256), ("op", parent.OperationId), ("target", identity), ("plan", parent.CutoverPlanSha256));
                foreach ((PlannedLegacySource source, LegacyStoredRecord record) in parentPlan.Records) { string payload = source.Report.Records.First(x => x.UserId == record.UserId).PayloadSha256; await ExecuteAsync(target, "INSERT INTO trade_proof.player_root(user_id,progress_revision) VALUES(@u,@r); INSERT INTO trade_proof.legacy_player_import(user_id,source_identity_sha256,source_revision,source_payload_sha256,imported_progress_revision) VALUES(@u,@i,@r,@p,@r);", ("u", record.UserId), ("r", record.Revision), ("i", source.SourceIdentitySha256), ("p", payload)); }
                return new(target, sqlitePath, players, guildReaders, parent, guild, sources);
            }
            catch { SqliteConnection.ClearAllPools(); File.Delete(sqlitePath); throw; }
        }
        public async ValueTask DisposeAsync() { foreach (ILegacyProgressReader player in _players) await player.DisposeAsync(); foreach (ILegacyGuildReader guild in _guilds) await guild.DisposeAsync(); SqliteConnection.ClearAllPools(); File.Delete(_sqlitePath); }
    }

    private sealed class PostgresPlayerReviewer(string connectionString, LegacyValidationContext validation) : ILegacySourceFenceReviewer
    { public async Task<LegacySourceFenceReview> RebuildAfterFenceAsync(CancellationToken ct) { await using var reader = new PostgresLegacyProgressReader(connectionString); IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(new LegacyReadLimits(), ct); LegacyInspectionReport report = LegacyManifestBuilder.Build("dry-run", reader.SourceKind, reader.SourceIdentitySha256, records, validation.Validator, validation.Identity); return new(reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!); } }

    private sealed class ToggleGuildReader(ILegacyGuildReader inner) : ILegacyGuildReader
    {
        internal bool Unavailable { get; set; }
        public string SourceKind => inner.SourceKind;
        public string SourceIdentitySha256 => inner.SourceIdentitySha256;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<LegacyGuildSourceSnapshot> ReadAsync(LegacyReadLimits limits, CancellationToken cancellationToken) => Unavailable ? throw new LegacyMigrationException("LegacySourceUnavailable", "Injected unavailable guild source.") : inner.ReadAsync(limits, cancellationToken);
    }
}
