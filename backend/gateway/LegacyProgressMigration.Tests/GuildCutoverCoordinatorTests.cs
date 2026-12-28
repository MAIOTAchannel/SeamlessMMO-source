using System.Buffers.Binary;
using Microsoft.Data.Sqlite;
using Npgsql;
using Seamless.LegacyProgress;
using Seamless.Progress;

namespace LegacyProgressMigration.Tests;

[Collection(LegacyPostgresCollection.Name)]
public sealed class GuildCutoverCoordinatorTests(LegacyPostgresFixture fixture)
{
    [Fact]
    public async Task FreezeThenRollback_LeavesTheExactParentFrozenAndRestoresOnlyGuildWrites()
    {
        string target = await fixture.CreateDatabaseAsync();
        string path = Path.Combine(Path.GetTempPath(), "guild-coordinator-" + Guid.NewGuid().ToString("N") + ".db");
        string journal = Path.Combine(Path.GetTempPath(), "guild-coordinator-journal-" + Guid.NewGuid().ToString("N"));
        try
        {
            await InitializeAsync(target);
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                await source.OpenAsync();
                await new SqliteCommand("CREATE TABLE player_progress(user_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO player_progress VALUES('u',1,'{}','now'); INSERT INTO guild_progress VALUES('g',1,'{\"SchemaVersion\":1,\"GuildId\":\"g\",\"Name\":\"Guild\",\"MasterUserId\":\"u\",\"MemberUserIds\":[\"u\"]}','now');", source).ExecuteNonQueryAsync();
            }
            var playerReviewer = new SqliteReviewer(path);
            LegacySourceFenceReview playerReview = await playerReviewer.RebuildAfterFenceAsync(CancellationToken.None);
            Guid operation = Guid.NewGuid();
            string targetIdentity = await TargetIdentityAsync(target);
            CutoverCatalogReference catalog = new(Path.GetFullPath(path), Hash("catalog"));
            CutoverPlanArtifact parent = CutoverPlanArtifact.Create(operation, targetIdentity, Hash("player-batch"), catalog, catalog, catalog,
                new LegacyCatalogIdentity(Hash("items"), Hash("quests"), Hash("skills")), [new("a", "sqlite", Path.GetFullPath(path), playerReview.SourceIdentitySha256, playerReview.SourceManifestSha256, playerReview.SourcePlanSha256)]);
            LegacySourceFenceOwner parentOwner = new(operation, parent.CutoverPlanSha256, "a", playerReview.SourceIdentitySha256, playerReview.SourceManifestSha256, playerReview.SourcePlanSha256);
            LegacySourceFence parentFence = LegacySourceFence.ForSqlite(path);
            LegacySourceFenceContext parentContext = new(parentOwner, playerReviewer);
            await parentFence.FreezeAsync(parentContext, CancellationToken.None);
            await ExecuteAsync(target, "INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,@id,'Frozen',@target,@batch,@plan);", ("id", operation), ("target", targetIdentity), ("batch", parent.BatchManifestSha256), ("plan", parent.CutoverPlanSha256));

            await using var guildReader = new SqliteLegacyGuildReader(path);
            LegacyGuildSourceSnapshot guildSnapshot = await guildReader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
            string guildManifest = LegacyGuildManifestBuilder.Build(guildSnapshot).SourceManifestSha256;
            string guildBatch = CanonicalGuildImportPlanner.ComputeBatchHash([new PlannedGuildSource("a", playerReview.SourceIdentitySha256, guildManifest, [])]);
            GuildCutoverPlanArtifact guild = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, guildBatch, [new("a", "sqlite", Path.GetFullPath(path), playerReview.SourceIdentitySha256, guildManifest)]);
            LegacyGuildSourceFenceContext guildContext = new(new LegacyGuildSourceFenceOwner(guild.GuildOperationId, guild.GuildPlanSha256, parentOwner, guildManifest), guildReader, new LegacyReadLimits());
            GuildCutoverCoordinatorSource reviewed = new(parentFence, parentContext, LegacyGuildSourceFence.ForSqlite(path), guildContext);
            var coordinator = new GuildCutoverCoordinator(target);

            await using (var wrongReader = new SqliteLegacyGuildReader(path))
            {
                GuildCutoverPlanArtifact wrongBatch = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, Hash("wrong-batch"), [new("a", "sqlite", Path.GetFullPath(path), playerReview.SourceIdentitySha256, guildManifest)]);
                LegacyGuildSourceFenceContext wrongContext = new(new LegacyGuildSourceFenceOwner(wrongBatch.GuildOperationId, wrongBatch.GuildPlanSha256, parentOwner, guildManifest), wrongReader, new LegacyReadLimits());
                LegacyMigrationException wrong = await Assert.ThrowsAsync<LegacyMigrationException>(() => coordinator.FreezeAsync(parent, wrongBatch, [new(parentFence, parentContext, LegacyGuildSourceFence.ForSqlite(path), wrongContext)], journal + ".wrong", CancellationToken.None));
                Assert.Equal("ReviewedPlanConflict", wrong.Code);
                Assert.Equal(0L, await ScalarSqliteAsync<long>(path, "SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_guild_cutover';"));
            }

            await coordinator.FreezeAsync(parent, guild, [reviewed], journal, CancellationToken.None);
            Assert.Equal("Frozen", (await coordinator.StatusAsync(parent, guild, [reviewed], journal, CancellationToken.None)).Phase);
            await Assert.ThrowsAsync<SqliteException>(() => ExecuteSqliteAsync(path, "UPDATE guild_progress SET revision=2 WHERE guild_id='g';"));
            await Assert.ThrowsAsync<SqliteException>(() => ExecuteSqliteAsync(path, "UPDATE player_progress SET revision=2 WHERE user_id='u';"));

            await coordinator.RollbackAsync(parent, guild, [reviewed], journal, CancellationToken.None);
            Assert.Equal("RolledBack", (await coordinator.StatusAsync(parent, guild, [reviewed], journal, CancellationToken.None)).Phase);
            await ExecuteSqliteAsync(path, "UPDATE guild_progress SET revision=2 WHERE guild_id='g';");
            Assert.Equal("Frozen", await ScalarAsync<string>(target, "SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
            Assert.True((await parentFence.GetStatusAsync(parentContext, CancellationToken.None)).IsOwnedFrozen);
        }
        finally { File.Delete(journal); SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task FreshGuildManifestChangeAfterFirstFence_RejectsWithoutUnfreezingTheConfirmedPrefix()
    {
        await using GuildCoordinatorFixture setup = await GuildCoordinatorFixture.CreateAsync(fixture);
        var coordinator = new GuildCutoverCoordinator(setup.Target, new GuildCutoverCoordinatorHooks(async (action, index, _, _) =>
        {
            if (action == "freeze" && index == 1)
                await ExecuteSqliteAsync(setup.Paths[1], "UPDATE guild_progress SET payload='{\"SchemaVersion\":1,\"GuildId\":\"g1\",\"Name\":\"changed\",\"MasterUserId\":\"u1\",\"MemberUserIds\":[\"u1\"]}' WHERE guild_id='g1';");
        }));

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(() => coordinator.FreezeAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None));

        Assert.Equal("ReviewedPlanConflict", exception.Code);
        Assert.True((await setup.Sources[0].GuildFence.GetStatusAsync(setup.Sources[0].GuildContext, CancellationToken.None)).IsOwnedFrozen);
        Assert.Equal(0L, await ScalarSqliteAsync<long>(setup.Paths[1], "SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'legacy_guild_%';"));
    }

    [Fact]
    public async Task EntrySnapshot_KeepsTheReviewedSourcesWhenCallerReplacesItsInputList()
    {
        await using GuildCoordinatorFixture setup = await GuildCoordinatorFixture.CreateAsync(fixture);
        var supplied = setup.Sources.ToList();
        var coordinator = new GuildCutoverCoordinator(setup.Target, new GuildCutoverCoordinatorHooks((action, index, _, _) =>
        {
            if (action == "freeze" && index == 1) supplied[1] = supplied[0];
            return Task.CompletedTask;
        }));

        await coordinator.FreezeAsync(setup.Parent, setup.Guild, supplied, setup.Journal, CancellationToken.None);

        Assert.Equal("Frozen", (await coordinator.StatusAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None)).Phase);
        foreach (GuildCutoverCoordinatorSource source in setup.Sources)
            Assert.True((await source.GuildFence.GetStatusAsync(source.GuildContext, CancellationToken.None)).IsOwnedFrozen);
    }

    [Fact]
    public async Task JournalByteCutMatrix_StatusFailsClosedAndResumeRepairsOnlyAConfirmedTail()
    {
        await using GuildCoordinatorFixture setup = await GuildCoordinatorFixture.CreateAsync(fixture);
        var coordinator = new GuildCutoverCoordinator(setup.Target);
        await coordinator.FreezeAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None);
        byte[] complete = await File.ReadAllBytesAsync(setup.Journal);
        string unchangedTarget = await ScalarAsync<string>(setup.Target, "SELECT state || '|' || coalesce(source_manifest_sha256,'') FROM trade_proof.progress_cutover_state WHERE id=1;");
        long[] unchangedFences = await Task.WhenAll(setup.Paths.Select(path => ScalarSqliteAsync<long>(path, "SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'legacy_guild_%';")));

        int finalFrameStart = LastFrameStart(complete);
        for (int length = finalFrameStart + 1; length < complete.Length; length++)
        {
            await File.WriteAllBytesAsync(setup.Journal, complete[..length]);
            Assert.Equal("RecoveryRequired", (await coordinator.StatusAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None)).Phase);
            Assert.Equal(unchangedTarget, await ScalarAsync<string>(setup.Target, "SELECT state || '|' || coalesce(source_manifest_sha256,'') FROM trade_proof.progress_cutover_state WHERE id=1;"));
            Assert.Equal(unchangedFences, await Task.WhenAll(setup.Paths.Select(path => ScalarSqliteAsync<long>(path, "SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'legacy_guild_%';"))));
        }
        await File.WriteAllBytesAsync(setup.Journal, complete[..^1]);
        await coordinator.FreezeAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None);
        Assert.Equal("Frozen", (await coordinator.StatusAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None)).Phase);

        await coordinator.RollbackAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None);
        byte[] rolledBack = await File.ReadAllBytesAsync(setup.Journal);
        int unfrozenFinalFrameStart = LastFrameStart(rolledBack);
        for (int length = unfrozenFinalFrameStart + 1; length < rolledBack.Length; length++)
        {
            await File.WriteAllBytesAsync(setup.Journal, rolledBack[..length]);
            Assert.Equal("RecoveryRequired", (await coordinator.StatusAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None)).Phase);
        }
        await File.WriteAllBytesAsync(setup.Journal, rolledBack[..^1]);
        await coordinator.RollbackAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None);
        Assert.Equal("RolledBack", (await coordinator.StatusAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None)).Phase);
    }

    [Fact]
    public async Task CorruptJournalAndBindingMatrix_StatusFailsClosedWithoutMutation()
    {
        await using GuildCoordinatorFixture setup = await GuildCoordinatorFixture.CreateAsync(fixture);
        var coordinator = new GuildCutoverCoordinator(setup.Target);
        await coordinator.FreezeAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None);
        byte[] complete = await File.ReadAllBytesAsync(setup.Journal);
        string before = await StatusFingerprintAsync(setup.Target, setup.Paths, setup.Journal);
        var cases = new List<byte[]> { complete[..Math.Min(2, complete.Length)], complete[..(complete.Length / 2)], complete.ToArray() };
        cases[2][^1] ^= 0x40;
        foreach (byte[] corrupt in cases)
        {
            await File.WriteAllBytesAsync(setup.Journal, corrupt);
            Assert.Equal("RecoveryRequired", (await coordinator.StatusAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None)).Phase);
            await Assert.ThrowsAsync<LegacyMigrationException>(() => coordinator.FreezeAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None));
            await Assert.ThrowsAsync<LegacyMigrationException>(() => coordinator.RollbackAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None));
            Assert.Equal(before[..before.LastIndexOf('|')], (await StatusFingerprintAsync(setup.Target, setup.Paths, setup.Journal))[..before.LastIndexOf('|')]);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Status_UsesExactSupportedSchemaAndOnlyReadsUnderReadOnlyTargetSession(int schemaVersion)
    {
        await using GuildCoordinatorFixture setup = await GuildCoordinatorFixture.CreateAsync(fixture);
        await new GuildCutoverCoordinator(setup.Target).FreezeAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None);
        if (schemaVersion >= 2)
            await ExecuteAsync(setup.Target, ProgressCanonicalSchema.V2UpgradeFromV1Sql);
        if (schemaVersion >= 3)
            await ExecuteAsync(setup.Target, ProgressCanonicalSchema.V3UpgradeFromV2Sql);
        ProgressSchemaDescriptor descriptor = schemaVersion switch { 1 => ProgressCanonicalSchema.V1, 2 => ProgressCanonicalSchema.V2, _ => ProgressCanonicalSchema.V3 };
        await ExecuteAsync(setup.Target, "UPDATE trade_proof.progress_schema_state SET schema_version=@version,schema_fingerprint=@fingerprint; UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=@manifest; UPDATE trade_proof.progress_cutover_operation SET phase='Completed' WHERE id=1;", ("version", schemaVersion), ("fingerprint", descriptor.ExpectedFingerprint), ("manifest", setup.Parent.BatchManifestSha256));
        string before = await StatusFingerprintAsync(setup.Target, setup.Paths, setup.Journal);
        string readOnly = new NpgsqlConnectionStringBuilder(setup.Target) { Pooling = false, Options = "-c default_transaction_read_only=on" }.ConnectionString;

        GuildCutoverCoordinatorStatus status = await new GuildCutoverCoordinator(readOnly).StatusAsync(setup.Parent, setup.Guild, setup.Sources, setup.Journal, CancellationToken.None);

        Assert.Equal("ForwardRequired", status.Phase);
        Assert.Equal(before, await StatusFingerprintAsync(setup.Target, setup.Paths, setup.Journal));
    }

    [Fact]
    public async Task MixedSqliteAndPostgresSources_FreezeAndRollbackEveryGuildFenceWithoutReleasingParents()
    {
        string target = await fixture.CreateDatabaseAsync(); string postgres = await fixture.CreateDatabaseAsync();
        string sqlite = Path.Combine(Path.GetTempPath(), "guild-coordinator-mixed-" + Guid.NewGuid().ToString("N") + ".db");
        string journal = Path.Combine(Path.GetTempPath(), "guild-coordinator-mixed-journal-" + Guid.NewGuid().ToString("N"));
        try
        {
            await InitializeAsync(target);
            await using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sqlite }.ToString()))
            { await c.OpenAsync(); await new SqliteCommand("CREATE TABLE player_progress(user_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO player_progress VALUES('su',1,'{}','now'); INSERT INTO guild_progress VALUES('sg',1,'{\"SchemaVersion\":1,\"GuildId\":\"sg\",\"Name\":\"Sqlite\",\"MasterUserId\":\"su\",\"MemberUserIds\":[\"su\"]}','now');", c).ExecuteNonQueryAsync(); }
            await ExecuteAsync(postgres, "CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO player_progress VALUES('pu',1,'{}',clock_timestamp()); INSERT INTO guild_progress VALUES('pg',1,@payload,clock_timestamp());", ("payload", "{\"SchemaVersion\":1,\"GuildId\":\"pg\",\"Name\":\"Postgres\",\"MasterUserId\":\"pu\",\"MemberUserIds\":[\"pu\"]}"));

            var sqliteReviewer = new SqliteReviewer(sqlite); var postgresReviewer = new PostgresReviewer(postgres);
            LegacySourceFenceReview sqlitePlayer = await sqliteReviewer.RebuildAfterFenceAsync(CancellationToken.None); LegacySourceFenceReview postgresPlayer = await postgresReviewer.RebuildAfterFenceAsync(CancellationToken.None);
            await using var sqliteGuildReader = new SqliteLegacyGuildReader(sqlite); await using var postgresGuildReader = new PostgresLegacyGuildReader(postgres);
            string sqliteGuildManifest = LegacyGuildManifestBuilder.Build(await sqliteGuildReader.ReadAsync(new LegacyReadLimits(), CancellationToken.None)).SourceManifestSha256;
            string postgresGuildManifest = LegacyGuildManifestBuilder.Build(await postgresGuildReader.ReadAsync(new LegacyReadLimits(), CancellationToken.None)).SourceManifestSha256;
            Guid operation = Guid.NewGuid(); string targetIdentity = await TargetIdentityAsync(target); CutoverCatalogReference catalog = new(Path.GetFullPath(sqlite), Hash("mixed-catalog"));
            CutoverPlanArtifact parent = CutoverPlanArtifact.Create(operation, targetIdentity, Hash("mixed-player-batch"), catalog, catalog, catalog, new LegacyCatalogIdentity(Hash("mixed-items"), Hash("mixed-quests"), Hash("mixed-skills")),
                [new("a", "sqlite", Path.GetFullPath(sqlite), sqlitePlayer.SourceIdentitySha256, sqlitePlayer.SourceManifestSha256, sqlitePlayer.SourcePlanSha256), new("b", "postgres", "MIXED_GUILD_POSTGRES", postgresPlayer.SourceIdentitySha256, postgresPlayer.SourceManifestSha256, postgresPlayer.SourcePlanSha256)]);
            LegacySourceFenceOwner sqliteOwner = new(operation, parent.CutoverPlanSha256, "a", sqlitePlayer.SourceIdentitySha256, sqlitePlayer.SourceManifestSha256, sqlitePlayer.SourcePlanSha256);
            LegacySourceFenceOwner postgresOwner = new(operation, parent.CutoverPlanSha256, "b", postgresPlayer.SourceIdentitySha256, postgresPlayer.SourceManifestSha256, postgresPlayer.SourcePlanSha256);
            LegacySourceFence sqliteParentFence = LegacySourceFence.ForSqlite(sqlite); LegacySourceFence postgresParentFence = LegacySourceFence.ForPostgres(postgres);
            LegacySourceFenceContext sqliteParentContext = new(sqliteOwner, sqliteReviewer); LegacySourceFenceContext postgresParentContext = new(postgresOwner, postgresReviewer);
            await sqliteParentFence.FreezeAsync(sqliteParentContext, CancellationToken.None); await postgresParentFence.FreezeAsync(postgresParentContext, CancellationToken.None);
            await ExecuteAsync(target, "INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,@id,'Frozen',@target,@batch,@plan);", ("id", operation), ("target", targetIdentity), ("batch", parent.BatchManifestSha256), ("plan", parent.CutoverPlanSha256));
            string batch = CanonicalGuildImportPlanner.ComputeBatchHash([new PlannedGuildSource("a", sqlitePlayer.SourceIdentitySha256, sqliteGuildManifest, []), new PlannedGuildSource("b", postgresPlayer.SourceIdentitySha256, postgresGuildManifest, [])]);
            GuildCutoverPlanArtifact guild = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, batch, [new("a", "sqlite", Path.GetFullPath(sqlite), sqlitePlayer.SourceIdentitySha256, sqliteGuildManifest), new("b", "postgres", "MIXED_GUILD_POSTGRES", postgresPlayer.SourceIdentitySha256, postgresGuildManifest)]);
            GuildCutoverCoordinatorSource sqliteSource = new(sqliteParentFence, sqliteParentContext, LegacyGuildSourceFence.ForSqlite(sqlite), new(new(guild.GuildOperationId, guild.GuildPlanSha256, sqliteOwner, sqliteGuildManifest), sqliteGuildReader, new LegacyReadLimits()));
            GuildCutoverCoordinatorSource postgresSource = new(postgresParentFence, postgresParentContext, LegacyGuildSourceFence.ForPostgres(postgres), new(new(guild.GuildOperationId, guild.GuildPlanSha256, postgresOwner, postgresGuildManifest), postgresGuildReader, new LegacyReadLimits()));
            var coordinator = new GuildCutoverCoordinator(target);

            await coordinator.FreezeAsync(parent, guild, [sqliteSource, postgresSource], journal, CancellationToken.None);
            Assert.Equal("Frozen", (await coordinator.StatusAsync(parent, guild, [sqliteSource, postgresSource], journal, CancellationToken.None)).Phase);
            await Assert.ThrowsAsync<SqliteException>(() => ExecuteSqliteAsync(sqlite, "UPDATE guild_progress SET revision=2 WHERE guild_id='sg';"));
            await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(postgres, "UPDATE guild_progress SET revision=2 WHERE guild_id='pg';"));

            await coordinator.RollbackAsync(parent, guild, [sqliteSource, postgresSource], journal, CancellationToken.None);
            Assert.Equal("RolledBack", (await coordinator.StatusAsync(parent, guild, [sqliteSource, postgresSource], journal, CancellationToken.None)).Phase);
            await ExecuteSqliteAsync(sqlite, "UPDATE guild_progress SET revision=revision WHERE guild_id='sg';"); await ExecuteAsync(postgres, "UPDATE guild_progress SET revision=revision WHERE guild_id='pg';");
            Assert.True((await sqliteParentFence.GetStatusAsync(sqliteParentContext, CancellationToken.None)).IsOwnedFrozen);
            Assert.True((await postgresParentFence.GetStatusAsync(postgresParentContext, CancellationToken.None)).IsOwnedFrozen);
            await ExecuteSqliteAsync(sqlite, "DROP TABLE legacy_guild_cutover;");
            await ExecuteAsync(postgres, "DROP TABLE legacy_guild_cutover;");

            GuildCutoverPlanArtifact next = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, batch, [new("a", "sqlite", Path.GetFullPath(sqlite), sqlitePlayer.SourceIdentitySha256, sqliteGuildManifest), new("b", "postgres", "MIXED_GUILD_POSTGRES", postgresPlayer.SourceIdentitySha256, postgresGuildManifest)]);
            GuildCutoverCoordinatorSource nextSqlite = new(sqliteParentFence, sqliteParentContext, LegacyGuildSourceFence.ForSqlite(sqlite), new(new(next.GuildOperationId, next.GuildPlanSha256, sqliteOwner, sqliteGuildManifest), sqliteGuildReader, new LegacyReadLimits()));
            GuildCutoverCoordinatorSource nextPostgres = new(postgresParentFence, postgresParentContext, LegacyGuildSourceFence.ForPostgres(postgres), new(new(next.GuildOperationId, next.GuildPlanSha256, postgresOwner, postgresGuildManifest), postgresGuildReader, new LegacyReadLimits()));
            async Task AssertNoGuildDdlAsync(Func<Task> attempt)
            {
                await Assert.ThrowsAsync<LegacyMigrationException>(attempt);
                Assert.Equal(0L, await ScalarSqliteAsync<long>(sqlite, "SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_guild_cutover';"));
                Assert.True(await ScalarAsync<bool>(postgres, "SELECT pg_catalog.to_regclass('legacy_guild_cutover') IS NULL;"));
            }
            await AssertNoGuildDdlAsync(() => coordinator.FreezeAsync(parent, next with { GuildPlanSha256 = Hash("bad-guild-plan") }, [nextSqlite, nextPostgres], journal + ".hash", CancellationToken.None));
            await AssertNoGuildDdlAsync(() => coordinator.FreezeAsync(parent with { CutoverPlanSha256 = Hash("bad-parent-plan") }, next, [nextSqlite, nextPostgres], journal + ".parenthash", CancellationToken.None));
            CutoverPlanArtifact otherParent = CutoverPlanArtifact.Create(Guid.NewGuid(), targetIdentity, Hash("other-batch"), catalog, catalog, catalog, new LegacyCatalogIdentity(Hash("other-items"), Hash("other-quests"), Hash("other-skills")), parent.Sources);
            await AssertNoGuildDdlAsync(() => coordinator.FreezeAsync(otherParent, next, [nextSqlite, nextPostgres], journal + ".binding", CancellationToken.None));
            await AssertNoGuildDdlAsync(() => coordinator.FreezeAsync(parent, next, [nextPostgres, nextSqlite], journal + ".order", CancellationToken.None));
            await AssertNoGuildDdlAsync(() => coordinator.FreezeAsync(parent, next, [nextSqlite], journal + ".count", CancellationToken.None));
            await AssertNoGuildDdlAsync(() => coordinator.FreezeAsync(parent, next, [nextSqlite, nextSqlite], journal + ".duplicate", CancellationToken.None));
            LegacyGuildSourceFenceContext alteredContext = nextSqlite.GuildContext with { Owner = nextSqlite.GuildContext.Owner with { GuildManifestSha256 = Hash("wrong-owner-manifest") } };
            await AssertNoGuildDdlAsync(() => coordinator.FreezeAsync(parent, next, [nextSqlite with { GuildContext = alteredContext }, nextPostgres], journal + ".owner", CancellationToken.None));

            await using (var foreignReader = new PostgresLegacyGuildReader(postgres))
            {
                LegacyGuildSourceFence foreignFence = LegacyGuildSourceFence.ForPostgres(postgres);
                LegacyGuildSourceFenceContext foreign = new(new(Guid.NewGuid(), Hash("foreign-plan"), postgresOwner, postgresGuildManifest), foreignReader, new LegacyReadLimits());
                await foreignFence.FreezeAsync(foreign, CancellationToken.None);
                await Assert.ThrowsAsync<LegacyMigrationException>(() => coordinator.FreezeAsync(parent, next, [nextSqlite, nextPostgres], journal + ".foreign", CancellationToken.None));
                Assert.Equal(0L, await ScalarSqliteAsync<long>(sqlite, "SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_guild_cutover';"));
                Assert.True((await foreignFence.GetStatusAsync(foreign, CancellationToken.None)).IsOwnedFrozen);
                await foreignFence.UnfreezeAsync(foreign, CancellationToken.None);
            }
            await ExecuteAsync(postgres, "DROP TABLE legacy_guild_cutover;");

            var changedParent = new GuildCutoverCoordinator(target, new GuildCutoverCoordinatorHooks(async (_, index, held, token) =>
            {
                if (index == 1) { await using var command = new NpgsqlCommand("UPDATE trade_proof.progress_cutover_operation SET phase='RecoveryRequired' WHERE id=1;", held); await command.ExecuteNonQueryAsync(token); }
            }));
            LegacyMigrationException race = await Assert.ThrowsAsync<LegacyMigrationException>(() => changedParent.FreezeAsync(parent, next, [nextSqlite, nextPostgres], journal + ".parent-race", CancellationToken.None));
            Assert.Equal("RecoveryRequired", race.Code);
            Assert.True((await nextSqlite.GuildFence.GetStatusAsync(nextSqlite.GuildContext, CancellationToken.None)).IsOwnedFrozen);
            Assert.Equal(0L, await ScalarAsync<long>(postgres, "SELECT COUNT(*) FROM pg_catalog.pg_class WHERE oid=pg_catalog.to_regclass('legacy_guild_cutover');"));

            // k=1 rollback resumes from a RecoveryRequired parent without
            // unfreezing either parent player fence.
            await coordinator.RollbackAsync(parent, next, [nextSqlite, nextPostgres], journal + ".parent-race", CancellationToken.None);
            Assert.Equal("RecoveryRequired", (await coordinator.StatusAsync(parent, next, [nextSqlite, nextPostgres], journal + ".parent-race", CancellationToken.None)).Phase);
            await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_operation SET phase='Frozen' WHERE id=1;");

            string emptyRollbackJournal = journal + ".k0";
            JournalContext nextContext = new(next.GuildOperationId, next.GuildPlanSha256, [new("a", sqlitePlayer.SourceIdentitySha256), new("b", postgresPlayer.SourceIdentitySha256)]);
            await using (CutoverJournal ignored = await CutoverJournal.CreateNewAsync(emptyRollbackJournal, nextContext, CancellationToken.None)) { }
            await coordinator.RollbackAsync(parent, next, [nextSqlite, nextPostgres], emptyRollbackJournal, CancellationToken.None);

            string unknownJournal = journal + ".unknown-frame";
            using (LegacyGuildSourceFenceTestHooks.FailOnceAt("after-freeze-commit", new IOException("unknown guild freeze commit")))
                await Assert.ThrowsAsync<IOException>(() => coordinator.FreezeAsync(parent, next, [nextSqlite, nextPostgres], unknownJournal, CancellationToken.None));
            Assert.Empty((await CutoverJournal.InspectAsync(unknownJournal, nextContext, CancellationToken.None)).Records);
            Assert.True((await nextSqlite.GuildFence.GetStatusAsync(nextSqlite.GuildContext, CancellationToken.None)).IsOwnedFrozen);
            Assert.Equal("Freezing", (await coordinator.StatusAsync(parent, next, [nextSqlite, nextPostgres], unknownJournal, CancellationToken.None)).Phase);
            await coordinator.FreezeAsync(parent, next, [nextSqlite, nextPostgres], unknownJournal, CancellationToken.None);
            using (LegacyGuildSourceFenceTestHooks.FailOnceAt("after-unfreeze-commit", new IOException("unknown guild unfreeze commit")))
                await Assert.ThrowsAsync<IOException>(() => coordinator.RollbackAsync(parent, next, [nextSqlite, nextPostgres], unknownJournal, CancellationToken.None));
            Assert.Equal("RollingBack", (await coordinator.StatusAsync(parent, next, [nextSqlite, nextPostgres], unknownJournal, CancellationToken.None)).Phase);
            await coordinator.RollbackAsync(parent, next, [nextSqlite, nextPostgres], unknownJournal, CancellationToken.None);
            CutoverJournalInspection resumed = await CutoverJournal.InspectAsync(unknownJournal, nextContext, CancellationToken.None);
            Assert.Equal(["Frozen", "Frozen", "Unfrozen", "Unfrozen"], resumed.Records.Select(static record => record.Kind));
            Assert.True((await sqliteParentFence.GetStatusAsync(sqliteParentContext, CancellationToken.None)).IsOwnedFrozen);
            Assert.True((await postgresParentFence.GetStatusAsync(postgresParentContext, CancellationToken.None)).IsOwnedFrozen);

            string directJournal = journal + ".second-commit-before-frame";
            IDisposable? secondCommitFailure = null;
            var secondUnknown = new GuildCutoverCoordinator(target, new GuildCutoverCoordinatorHooks((action, index, _, _) =>
            {
                if (action == "freeze" && index == 1) secondCommitFailure = LegacyGuildSourceFenceTestHooks.FailOnceAt("after-freeze-commit", new IOException("second guild freeze commit"));
                return Task.CompletedTask;
            }));
            try { await Assert.ThrowsAsync<IOException>(() => secondUnknown.FreezeAsync(parent, next, [nextSqlite, nextPostgres], directJournal, CancellationToken.None)); }
            finally { secondCommitFailure?.Dispose(); }
            Assert.Equal("Freezing", (await coordinator.StatusAsync(parent, next, [nextSqlite, nextPostgres], directJournal, CancellationToken.None)).Phase);
            await coordinator.RollbackAsync(parent, next, [nextSqlite, nextPostgres], directJournal, CancellationToken.None);
            CutoverJournalInspection direct = await CutoverJournal.InspectAsync(directJournal, nextContext, CancellationToken.None);
            Assert.Equal(["Frozen", "Frozen", "Unfrozen", "Unfrozen"], direct.Records.Select(static record => record.Kind));

            string forwardJournal = journal + ".forward";
            await coordinator.FreezeAsync(parent, next, [nextSqlite, nextPostgres], forwardJournal, CancellationToken.None);
            await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=@manifest; UPDATE trade_proof.progress_cutover_operation SET phase='Completed' WHERE id=1;", ("manifest", parent.BatchManifestSha256));
            Assert.Equal("ForwardRequired", (await coordinator.StatusAsync(parent, next, [nextSqlite, nextPostgres], forwardJournal, CancellationToken.None)).Phase);
            await Assert.ThrowsAsync<LegacyMigrationException>(() => coordinator.FreezeAsync(parent, next, [nextSqlite, nextPostgres], forwardJournal, CancellationToken.None));
            await Assert.ThrowsAsync<LegacyMigrationException>(() => coordinator.RollbackAsync(parent, next, [nextSqlite, nextPostgres], forwardJournal, CancellationToken.None));
            Assert.True((await nextSqlite.GuildFence.GetStatusAsync(nextSqlite.GuildContext, CancellationToken.None)).IsOwnedFrozen);
            Assert.True((await nextPostgres.GuildFence.GetStatusAsync(nextPostgres.GuildContext, CancellationToken.None)).IsOwnedFrozen);

            await using (var competing = new NpgsqlConnection(target))
            {
                await competing.OpenAsync();
                await using (var take = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_lock(pg_catalog.hashtextextended(@name,0));", competing)) { take.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName); await take.ExecuteNonQueryAsync(); }
                LegacyMigrationException busy = await Assert.ThrowsAsync<LegacyMigrationException>(() => coordinator.FreezeAsync(parent, next, [nextSqlite, nextPostgres], forwardJournal + ".busy", CancellationToken.None));
                Assert.Equal("CutoverBusy", busy.Code);
            }

            // Simulate the player forward transition after source 0 is frozen.
            // Source 1 must not receive guild DDL after the shared-lock check.
            await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_state SET state='Legacy',source_manifest_sha256=NULL; UPDATE trade_proof.progress_cutover_operation SET phase='Frozen' WHERE id=1;");
            await coordinator.RollbackAsync(parent, next, [nextSqlite, nextPostgres], forwardJournal, CancellationToken.None);
            var postReady = new GuildCutoverCoordinator(target, new GuildCutoverCoordinatorHooks(async (_, index, held, token) =>
            {
                if (index == 1) { await using var command = new NpgsqlCommand("UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=@manifest; UPDATE trade_proof.progress_cutover_operation SET phase='Completed' WHERE id=1;", held); command.Parameters.AddWithValue("manifest", parent.BatchManifestSha256); await command.ExecuteNonQueryAsync(token); }
            }));
            LegacyMigrationException postReadyFailure = await Assert.ThrowsAsync<LegacyMigrationException>(() => postReady.FreezeAsync(parent, next, [nextSqlite, nextPostgres], forwardJournal + ".post-ready", CancellationToken.None));
            Assert.Equal("RecoveryRequired", postReadyFailure.Code);
            Assert.True((await nextSqlite.GuildFence.GetStatusAsync(nextSqlite.GuildContext, CancellationToken.None)).IsOwnedFrozen);
            Assert.Equal("Legacy", (await nextPostgres.GuildFence.GetStatusAsync(nextPostgres.GuildContext, CancellationToken.None)).State);
        }
        finally { File.Delete(journal); SqliteConnection.ClearAllPools(); File.Delete(sqlite); }
    }

    private static async Task InitializeAsync(string target)
    {
        await ExecuteAsync(target, ProgressCanonicalSchema.Sql);
        await ExecuteAsync(target, "INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,1,@fingerprint,16);", ("fingerprint", ProgressCanonicalSchema.ExpectedFingerprint));
    }
    private static async Task<string> TargetIdentityAsync(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        await using var connection = new NpgsqlConnection(builder.ConnectionString); await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT current_user;", connection);
        return SourceIdentity.ForPostgresResolved(SourceIdentity.ForPostgresConfig(builder), (string)(await command.ExecuteScalarAsync())!, "trade_proof");
    }
    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(); await using var command = new NpgsqlCommand(sql, connection);
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }
    private static async Task ExecuteSqliteAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()); await connection.OpenAsync(); await new SqliteCommand(sql, connection).ExecuteNonQueryAsync();
    }
    private static async Task<T> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(); await using var command = new NpgsqlCommand(sql, connection); return (T)(await command.ExecuteScalarAsync())!;
    }
    private static async Task<T> ScalarSqliteAsync<T>(string path, string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()); await connection.OpenAsync(); await using var command = new SqliteCommand(sql, connection); return (T)(await command.ExecuteScalarAsync())!;
    }
    private static string Hash(string value) => SourceIdentity.Hash(value);

    private static int LastFrameStart(byte[] journal)
    {
        const int magicLength = 23;
        const int frameOverhead = 72;
        int headerLength = BinaryPrimitives.ReadInt32BigEndian(journal.AsSpan(magicLength + sizeof(int), sizeof(int)));
        int offset = magicLength + frameOverhead + headerLength;
        int last = -1;
        while (offset < journal.Length)
        {
            last = offset;
            int payloadLength = BinaryPrimitives.ReadInt32BigEndian(journal.AsSpan(offset + sizeof(int), sizeof(int)));
            offset += frameOverhead + payloadLength;
        }
        return last;
    }

    private static async Task<string> StatusFingerprintAsync(string target, IReadOnlyList<string> paths, string journal)
    {
        string targetState = await ScalarAsync<string>(target, "SELECT state || '|' || coalesce(source_manifest_sha256,'') FROM trade_proof.progress_cutover_state WHERE id=1;");
        string sourceState = string.Join("|", await Task.WhenAll(paths.Select(path => ScalarSqliteAsync<long>(path, "SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'legacy_guild_%';"))));
        byte[] journalBytes = await File.ReadAllBytesAsync(journal);
        return targetState + "|" + sourceState + "|" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(journalBytes));
    }

    private sealed class GuildCoordinatorFixture : IAsyncDisposable
    {
        private readonly ILegacyGuildReader[] _readers;
        private GuildCoordinatorFixture(string target, string[] paths, string journal, CutoverPlanArtifact parent, GuildCutoverPlanArtifact guild, List<GuildCutoverCoordinatorSource> sources, ILegacyGuildReader[] readers)
            => (Target, Paths, Journal, Parent, Guild, Sources, _readers) = (target, paths, journal, parent, guild, sources, readers);

        internal string Target { get; }
        internal string[] Paths { get; }
        internal string Journal { get; }
        internal CutoverPlanArtifact Parent { get; }
        internal GuildCutoverPlanArtifact Guild { get; }
        internal List<GuildCutoverCoordinatorSource> Sources { get; }

        internal static async Task<GuildCoordinatorFixture> CreateAsync(LegacyPostgresFixture fixture)
        {
            string target = await fixture.CreateDatabaseAsync(); await InitializeAsync(target);
            string[] paths = [Path.Combine(Path.GetTempPath(), "guild-coordinator-matrix-" + Guid.NewGuid().ToString("N") + "-0.db"), Path.Combine(Path.GetTempPath(), "guild-coordinator-matrix-" + Guid.NewGuid().ToString("N") + "-1.db")];
            string journal = Path.Combine(Path.GetTempPath(), "guild-coordinator-matrix-journal-" + Guid.NewGuid().ToString("N"));
            try
            {
                for (int index = 0; index < paths.Length; index++)
                {
                    await using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths[index] }.ToString()); await source.OpenAsync();
                    await new SqliteCommand($"CREATE TABLE player_progress(user_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO player_progress VALUES('u{index}',1,'{{}}','now'); INSERT INTO guild_progress VALUES('g{index}',1,'{{\"SchemaVersion\":1,\"GuildId\":\"g{index}\",\"Name\":\"Guild{index}\",\"MasterUserId\":\"u{index}\",\"MemberUserIds\":[\"u{index}\"]}}','now');", source).ExecuteNonQueryAsync();
                }
                LegacySourceFenceReview[] reviews = await Task.WhenAll(paths.Select(async path => await new SqliteReviewer(path).RebuildAfterFenceAsync(CancellationToken.None)));
                Guid operation = Guid.NewGuid(); string identity = await TargetIdentityAsync(target);
                CutoverCatalogReference catalog = new(Path.GetFullPath(paths[0]), Hash("matrix-catalog"));
                CutoverPlanArtifact parent = CutoverPlanArtifact.Create(operation, identity, Hash("matrix-parent-batch"), catalog, catalog, catalog, new LegacyCatalogIdentity(Hash("matrix-items"), Hash("matrix-quests"), Hash("matrix-skills")), reviews.Select((review, index) => new CutoverPlanSource(((char)('a' + index)).ToString(), "sqlite", Path.GetFullPath(paths[index]), review.SourceIdentitySha256, review.SourceManifestSha256, review.SourcePlanSha256)).ToArray());
                LegacySourceFence[] parentFences = paths.Select(LegacySourceFence.ForSqlite).ToArray();
                LegacySourceFenceContext[] parentContexts = reviews.Select((review, index) => new LegacySourceFenceContext(new LegacySourceFenceOwner(operation, parent.CutoverPlanSha256, ((char)('a' + index)).ToString(), review.SourceIdentitySha256, review.SourceManifestSha256, review.SourcePlanSha256), new SqliteReviewer(paths[index]))).ToArray();
                for (int index = 0; index < paths.Length; index++) await parentFences[index].FreezeAsync(parentContexts[index], CancellationToken.None);
                await ExecuteAsync(target, "INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,@id,'Frozen',@target,@batch,@plan);", ("id", operation), ("target", identity), ("batch", parent.BatchManifestSha256), ("plan", parent.CutoverPlanSha256));
                ILegacyGuildReader[] readers = paths.Select(path => (ILegacyGuildReader)new SqliteLegacyGuildReader(path)).ToArray();
                string[] manifests = await Task.WhenAll(readers.Select(async reader => LegacyGuildManifestBuilder.Build(await reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None)).SourceManifestSha256));
                GuildCutoverPlanArtifact guild = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, CanonicalGuildImportPlanner.ComputeBatchHash(reviews.Select((review, index) => new PlannedGuildSource(((char)('a' + index)).ToString(), review.SourceIdentitySha256, manifests[index], [])).ToArray()), reviews.Select((review, index) => new GuildCutoverPlanSource(((char)('a' + index)).ToString(), "sqlite", Path.GetFullPath(paths[index]), review.SourceIdentitySha256, manifests[index])).ToArray());
                var sources = new List<GuildCutoverCoordinatorSource>(paths.Length);
                for (int index = 0; index < paths.Length; index++) sources.Add(new(parentFences[index], parentContexts[index], LegacyGuildSourceFence.ForSqlite(paths[index]), new LegacyGuildSourceFenceContext(new LegacyGuildSourceFenceOwner(guild.GuildOperationId, guild.GuildPlanSha256, parentContexts[index].Owner, manifests[index]), readers[index], new LegacyReadLimits())));
                return new(target, paths, journal, parent, guild, sources, readers);
            }
            catch
            {
                SqliteConnection.ClearAllPools(); foreach (string path in paths) File.Delete(path); throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (ILegacyGuildReader reader in _readers) await reader.DisposeAsync();
            File.Delete(Journal); SqliteConnection.ClearAllPools(); foreach (string path in Paths) File.Delete(path);
        }
    }
}
