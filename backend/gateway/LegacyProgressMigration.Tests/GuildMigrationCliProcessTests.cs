using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using Seamless.LegacyProgress;
using Seamless.Progress;

namespace LegacyProgressMigration.Tests;

[Collection(LegacyPostgresCollection.Name)]
public sealed class GuildMigrationCliProcessTests(LegacyPostgresFixture fixture)
{
    [Fact]
    public async Task MixedSourcesFollowExplicitPlayerThenV2ThenV3GuildCutover()
    {
        string directory = Path.Combine(Path.GetTempPath(), "guild-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sqlite = Path.Combine(directory, "legacy.db");
        string postgres = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        string target = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        try
        {
            await CreateSqliteSourceAsync(sqlite);
            await CreatePostgresSourceAsync(postgres);
            await InitializeV1Async(target);
            (string parentPlan, string guildPlan) = await CreateArtifactsAsync(directory, target, sqlite, postgres);
            string parentJournal = Path.Combine(directory, "player.journal");
            string guildJournal = Path.Combine(directory, "guild.journal");

            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "freeze", "--plan", parentPlan, "--journal", parentJournal));
            string statusOutput = Path.Combine(directory, "guild-status.json");
            Assert.Equal((0, "Unstarted"), await RunAsync(target, postgres, "guild-status", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal, "--output", statusOutput));
            GuildCutoverPlanArtifact artifact = await GuildCutoverPlanArtifact.LoadAsync(guildPlan, CancellationToken.None);
            using (JsonDocument status = JsonDocument.Parse(await File.ReadAllTextAsync(statusOutput)))
            {
                Assert.Equal("Unstarted", status.RootElement.GetProperty("code").GetString());
                Assert.Equal(1, status.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal(artifact.GuildBatchManifestSha256, status.RootElement.GetProperty("sourceManifestSha256").GetString());
                Assert.Equal(artifact.GuildPlanSha256, status.RootElement.GetProperty("batchManifestSha256").GetString());
                Assert.DoesNotContain("Password", await File.ReadAllTextAsync(statusOutput), StringComparison.OrdinalIgnoreCase);
            }
            Assert.Equal(1, (await RunAsync(target, postgres, "guild-status", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal, "--output", statusOutput)).ExitCode);
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "guild-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal((0, "Applied"), await RunAsync(target, postgres, "apply", "--plan", parentPlan, "--journal", parentJournal));

            await UpgradeAsync(target, ProgressCanonicalSchema.V2);
            string readOnlyTarget = new NpgsqlConnectionStringBuilder(target) { Options = "-c default_transaction_read_only=on" }.ConnectionString;
            Assert.Equal((0, "ForwardRequiredV2"), await RunAsync(readOnlyTarget, postgres, "guild-status", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal(1, (await RunAsync(target, postgres, "guild-apply", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal)).ExitCode);

            await UpgradeAsync(target, ProgressCanonicalSchema.V3);
            string beforeDryRun = await GuildTargetSnapshotAsync(target);
            Assert.Equal((0, "DryRunReady"), await RunAsync(readOnlyTarget, postgres, "guild-dry-run", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal(beforeDryRun, await GuildTargetSnapshotAsync(target));
            await ExecuteAsync(target, "UPDATE trade_proof.guild_cutover_state SET state='Importing',operation_id=@operation,source_manifest_sha256=@source,batch_manifest_sha256=@batch,started_at=clock_timestamp(),ready_at=NULL WHERE id=1;", ("operation", artifact.GuildOperationId), ("source", artifact.GuildBatchManifestSha256), ("batch", artifact.GuildPlanSha256));
            string importingBeforeDryRun = await GuildTargetSnapshotAsync(target);
            Assert.Equal((0, "DryRunReady"), await RunAsync(readOnlyTarget, postgres, "guild-dry-run", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal(importingBeforeDryRun, await GuildTargetSnapshotAsync(target));
            Assert.Equal((0, "Applied"), await RunAsync(target, postgres, "guild-apply", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal((0, "Ready"), await RunAsync(readOnlyTarget, postgres, "guild-status", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal((0, "ReadyAlreadyApplied"), await RunAsync(target, postgres, "guild-apply", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task ArgumentsOutputAndConnectionFailuresAreSanitized()
    {
        Assert.Equal(2, (await RunAsync(null, null, "guild-status", "--plan", "x", "--journal", "j")).ExitCode);
        Assert.Equal(2, (await RunAsync(null, null, "guild-status", "--plan", "x", "--plan", "y", "--guild-plan", "g", "--journal", "j")).ExitCode);
        const string secret = "guild-cli-target-secret";
        (int code, string output) = await RunAsync("Host=invalid;Port=1;Database=x;Username=x;Password=" + secret, null, "guild-status", "--plan", "x", "--guild-plan", "g", "--journal", "j");
        Assert.Equal(1, code);
        Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RollbackDoesNotAdvanceTheParentFence()
    {
        string directory = Path.Combine(Path.GetTempPath(), "guild-cli-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sqlite = Path.Combine(directory, "legacy.db");
        string postgres = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        string target = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        try
        {
            await CreateSqliteSourceAsync(sqlite); await CreatePostgresSourceAsync(postgres); await InitializeV1Async(target);
            (string parentPlan, string guildPlan) = await CreateArtifactsAsync(directory, target, sqlite, postgres);
            string playerJournal = Path.Combine(directory, "player.journal"), guildJournal = Path.Combine(directory, "guild.journal");
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "freeze", "--plan", parentPlan, "--journal", playerJournal));
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "guild-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal((0, "RolledBack"), await RunAsync(target, postgres, "guild-rollback-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal("Frozen", await ScalarAsync<string>(target, "SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
            await Assert.ThrowsAsync<SqliteException>(() => WriteSqlitePlayerAsync(sqlite));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task RecoveryRequiredParentAndPartialJournalResumeGuildOnlyRollback()
    {
        string directory = Path.Combine(Path.GetTempPath(), "guild-cli-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sqlite = Path.Combine(directory, "legacy.db");
        string postgres = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        string target = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        try
        {
            await CreateSqliteSourceAsync(sqlite); await CreatePostgresSourceAsync(postgres); await InitializeV1Async(target);
            (string parentPlan, string guildPlan) = await CreateArtifactsAsync(directory, target, sqlite, postgres);
            string playerJournal = Path.Combine(directory, "player.journal"), guildJournal = Path.Combine(directory, "guild.journal");
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "freeze", "--plan", parentPlan, "--journal", playerJournal));
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "guild-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_operation SET phase='RecoveryRequired' WHERE id=1;");
            string parentBefore = await ParentSnapshotAsync(target);
            await File.AppendAllTextAsync(guildJournal, "x");

            Assert.Equal((0, "RolledBack"), await RunAsync(target, postgres, "guild-rollback-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal(parentBefore, await ParentSnapshotAsync(target));
            await Assert.ThrowsAsync<SqliteException>(() => WriteSqlitePlayerAsync(sqlite));
            await Assert.ThrowsAsync<PostgresException>(() => WritePostgresPlayerAsync(postgres));
            await WriteSqliteGuildAsync(sqlite);
            await WritePostgresGuildAsync(postgres);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task RollbackRejectsForwardV1WithoutChangingGuildJournal()
    {
        string directory = Path.Combine(Path.GetTempPath(), "guild-cli-forward-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sqlite = Path.Combine(directory, "legacy.db");
        string postgres = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        string target = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        try
        {
            await CreateSqliteSourceAsync(sqlite); await CreatePostgresSourceAsync(postgres); await InitializeV1Async(target);
            (string parentPlan, string guildPlan) = await CreateArtifactsAsync(directory, target, sqlite, postgres);
            string playerJournal = Path.Combine(directory, "player.journal"), guildJournal = Path.Combine(directory, "guild.journal");
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "freeze", "--plan", parentPlan, "--journal", playerJournal));
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "guild-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal((0, "Applied"), await RunAsync(target, postgres, "apply", "--plan", parentPlan, "--journal", playerJournal));
            string targetBefore = await ParentSnapshotAsync(target);
            byte[] journalBefore = await File.ReadAllBytesAsync(guildJournal);

            Assert.Equal((0, "ForwardRequiredV1"), await RunAsync(target, postgres, "guild-status", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal(1, (await RunAsync(target, postgres, "guild-rollback-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal)).ExitCode);
            Assert.Equal(targetBefore, await ParentSnapshotAsync(target));
            Assert.Equal(journalBefore, await File.ReadAllBytesAsync(guildJournal));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task StatusUsesAReadOnlyTargetTransaction()
    {
        string directory = Path.Combine(Path.GetTempPath(), "guild-cli-readonly-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sqlite = Path.Combine(directory, "legacy.db");
        string postgres = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        string target = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        try
        {
            await CreateSqliteSourceAsync(sqlite); await CreatePostgresSourceAsync(postgres); await InitializeV1Async(target);
            (string parentPlan, string guildPlan) = await CreateArtifactsAsync(directory, target, sqlite, postgres);
            string playerJournal = Path.Combine(directory, "player.journal"), guildJournal = Path.Combine(directory, "guild.journal");
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "freeze", "--plan", parentPlan, "--journal", playerJournal));
            string before = await ParentSnapshotAsync(target);
            string readOnlyTarget = new NpgsqlConnectionStringBuilder(target) { Options = "-c default_transaction_read_only=on" }.ConnectionString;

            Assert.Equal((0, "Unstarted"), await RunAsync(readOnlyTarget, postgres, "guild-status", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal(before, await ParentSnapshotAsync(target));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CorruptGuildJournalIsRejectedWithoutUnfreezingSources()
    {
        string directory = Path.Combine(Path.GetTempPath(), "guild-cli-corrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sqlite = Path.Combine(directory, "legacy.db");
        string postgres = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        string target = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        try
        {
            await CreateSqliteSourceAsync(sqlite); await CreatePostgresSourceAsync(postgres); await InitializeV1Async(target);
            (string parentPlan, string guildPlan) = await CreateArtifactsAsync(directory, target, sqlite, postgres);
            string playerJournal = Path.Combine(directory, "player.journal"), guildJournal = Path.Combine(directory, "guild.journal");
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "freeze", "--plan", parentPlan, "--journal", playerJournal));
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "guild-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            await File.WriteAllTextAsync(guildJournal, "corrupt");
            byte[] corrupt = await File.ReadAllBytesAsync(guildJournal);

            string output = Path.Combine(directory, "corrupt-status.json");
            Assert.Equal((0, "RecoveryRequired"), await RunAsync(target, postgres, "guild-status", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal, "--output", output));
            using (JsonDocument status = JsonDocument.Parse(await File.ReadAllTextAsync(output)))
            {
                Assert.Equal("RecoveryRequired", status.RootElement.GetProperty("code").GetString());
                Assert.Equal(1, status.RootElement.GetProperty("schemaVersion").GetInt32());
            }
            Assert.Equal(corrupt, await File.ReadAllBytesAsync(guildJournal));
            Assert.Equal(3, (await RunAsync(target, postgres, "guild-rollback-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal)).ExitCode);
            Assert.Equal(corrupt, await File.ReadAllBytesAsync(guildJournal));
            await Assert.ThrowsAsync<SqliteException>(() => WriteSqlitePlayerAsync(sqlite));
            await Assert.ThrowsAsync<PostgresException>(() => WritePostgresPlayerAsync(postgres));
            await Assert.ThrowsAsync<SqliteException>(() => WriteSqliteGuildAsync(sqlite));
            await Assert.ThrowsAsync<PostgresException>(() => WritePostgresGuildAsync(postgres));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task ExclusiveAndSharedCutoverLocksReturnBusyWithoutMutation()
    {
        string directory = Path.Combine(Path.GetTempPath(), "guild-cli-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sqlite = Path.Combine(directory, "legacy.db");
        string postgres = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        string target = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        try
        {
            await CreateSqliteSourceAsync(sqlite); await CreatePostgresSourceAsync(postgres); await InitializeV1Async(target);
            (string parentPlan, string guildPlan) = await CreateArtifactsAsync(directory, target, sqlite, postgres);
            string playerJournal = Path.Combine(directory, "player.journal"), guildJournal = Path.Combine(directory, "guild.journal");
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "freeze", "--plan", parentPlan, "--journal", playerJournal));
            await using (var held = new NpgsqlConnection(target))
            {
                await held.OpenAsync(); await new NpgsqlCommand("SELECT pg_catalog.pg_advisory_lock(pg_catalog.hashtextextended(@name,0));", held) { Parameters = { new NpgsqlParameter("name", ProgressCutoverSchema.AdvisoryLockName) } }.ExecuteNonQueryAsync();
                Assert.Equal(3, (await RunAsync(target, postgres, "guild-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal)).ExitCode);
                Assert.False(File.Exists(guildJournal));
            }
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "guild-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.Equal((0, "Applied"), await RunAsync(target, postgres, "apply", "--plan", parentPlan, "--journal", playerJournal));
            await UpgradeAsync(target, ProgressCanonicalSchema.V2); await UpgradeAsync(target, ProgressCanonicalSchema.V3);
            string before = await GuildSnapshotAsync(target);
            await using (var held = new NpgsqlConnection(target))
            {
                await held.OpenAsync(); await new NpgsqlCommand("SELECT pg_catalog.pg_advisory_lock(pg_catalog.hashtextextended(@name,0));", held) { Parameters = { new NpgsqlParameter("name", ProgressCutoverSchema.AdvisoryLockName) } }.ExecuteNonQueryAsync();
                Assert.Equal(3, (await RunAsync(target, postgres, "guild-dry-run", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal)).ExitCode);
            }
            Assert.Equal(before, await GuildSnapshotAsync(target));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task NonEmptyV3TargetAndPostOperationOutputFailureDoNotHideTheOperation()
    {
        string directory = Path.Combine(Path.GetTempPath(), "guild-cli-output-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sqlite = Path.Combine(directory, "legacy.db");
        string postgres = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        string target = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        try
        {
            await CreateSqliteSourceAsync(sqlite); await CreatePostgresSourceAsync(postgres); await InitializeV1Async(target);
            (string parentPlan, string guildPlan) = await CreateArtifactsAsync(directory, target, sqlite, postgres);
            string playerJournal = Path.Combine(directory, "player.journal"), guildJournal = Path.Combine(directory, "guild.journal");
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "freeze", "--plan", parentPlan, "--journal", playerJournal));
            // File.Exists(directory) is false; CreateNew fails only after the guild fence commits.
            Assert.Equal(3, (await RunAsync(target, postgres, "guild-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal, "--output", directory)).ExitCode);
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "guild-status", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            Assert.True(Directory.Exists(directory));
            Assert.Equal((0, "Applied"), await RunAsync(target, postgres, "apply", "--plan", parentPlan, "--journal", playerJournal));
            await UpgradeAsync(target, ProgressCanonicalSchema.V2); await UpgradeAsync(target, ProgressCanonicalSchema.V3);
            await ExecuteAsync(target, "INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('foreign','Disbanded','Foreign',NULL,1,1);");
            string before = await GuildSnapshotAsync(target);
            Assert.Equal(3, (await RunAsync(target, postgres, "guild-dry-run", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal)).ExitCode);
            Assert.Equal(before, await GuildSnapshotAsync(target));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task ForeignParentAndGuildFencePlansAreRejectedWithoutChangingOwnedFence()
    {
        string directory = Path.Combine(Path.GetTempPath(), "guild-cli-foreign-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sqlite = Path.Combine(directory, "legacy.db");
        string postgres = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        string target = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
        try
        {
            await CreateSqliteSourceAsync(sqlite); await CreatePostgresSourceAsync(postgres); await InitializeV1Async(target);
            (string parentPlan, string guildPlan) = await CreateArtifactsAsync(directory, target, sqlite, postgres);
            string playerJournal = Path.Combine(directory, "player.journal"), guildJournal = Path.Combine(directory, "guild.journal");
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "freeze", "--plan", parentPlan, "--journal", playerJournal));
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "guild-freeze", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
            CutoverPlanArtifact parent = await CutoverPlanArtifact.LoadAsync(parentPlan, CancellationToken.None);
            GuildCutoverPlanArtifact guild = await GuildCutoverPlanArtifact.LoadAsync(guildPlan, CancellationToken.None);
            CutoverPlanArtifact foreignParent = CutoverPlanArtifact.Create(Guid.NewGuid(), parent.TargetIdentitySha256, parent.BatchManifestSha256, parent.ItemsCatalog, parent.QuestsCatalog, parent.SkillsCatalog, parent.CatalogIdentity, parent.Sources);
            GuildCutoverPlanArtifact foreignGuild = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), foreignParent, guild.GuildBatchManifestSha256, guild.Sources);
            GuildCutoverPlanArtifact foreignGuildForOwnedParent = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, guild.GuildBatchManifestSha256, guild.Sources);
            string foreignParentPath = Path.Combine(directory, "foreign-parent.json"), foreignGuildPath = Path.Combine(directory, "foreign-guild.json"), foreignOwnedParentGuildPath = Path.Combine(directory, "foreign-owned-parent-guild.json");
            await WriteParentPlanAsync(foreignParentPath, foreignParent); await WriteGuildPlanAsync(foreignGuildPath, foreignGuild);
            await WriteGuildPlanAsync(foreignOwnedParentGuildPath, foreignGuildForOwnedParent);

            Assert.Equal(3, (await RunAsync(target, postgres, "guild-freeze", "--plan", foreignParentPath, "--guild-plan", foreignGuildPath, "--journal", guildJournal)).ExitCode);
            Assert.Equal(3, (await RunAsync(target, postgres, "guild-freeze", "--plan", parentPlan, "--guild-plan", foreignOwnedParentGuildPath, "--journal", guildJournal)).ExitCode);
            Assert.Equal((0, "Frozen"), await RunAsync(target, postgres, "guild-status", "--plan", parentPlan, "--guild-plan", guildPlan, "--journal", guildJournal));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private static async Task<(string Parent, string Guild)> CreateArtifactsAsync(string directory, string target, string sqlite, string postgres)
    {
        LegacyValidationContext validation = TestData.CreateValidationContext();
        await using var sqlitePlayer = new SqliteLegacyProgressReader(sqlite);
        await using var postgresPlayer = new PostgresLegacyProgressReader(postgres);
        await using var sqliteGuild = new SqliteLegacyGuildReader(sqlite);
        await using var postgresGuild = new PostgresLegacyGuildReader(postgres);
        ILegacyProgressReader[] players = [sqlitePlayer, postgresPlayer];
        ILegacyGuildReader[] guildReaders = [sqliteGuild, postgresGuild];
        // Parent artifacts are canonicalized by logical ID on load, so the
        // guild artifact uses the same reviewed ordinal order.
        string[] logical = ["a", "b"];
        LegacyInspectionReport[] reports = new LegacyInspectionReport[2];
        string[] guildManifests = new string[2];
        for (int index = 0; index < players.Length; index++)
        {
            IReadOnlyList<LegacyStoredRecord> records = await players[index].ReadAllAsync(new LegacyReadLimits(), CancellationToken.None);
            reports[index] = LegacyManifestBuilder.Build("dry-run", players[index].SourceKind, players[index].SourceIdentitySha256, records, validation.Validator, validation.Identity);
            guildManifests[index] = LegacyGuildManifestBuilder.Build(await guildReaders[index].ReadAsync(new LegacyReadLimits(), CancellationToken.None)).SourceManifestSha256;
        }
        string items = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "items.json"));
        string quests = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "quests.json"));
        string skills = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "skills.json"));
        CutoverPlanSource[] sources =
        [
            new(logical[0], "sqlite", Path.GetFullPath(sqlite), players[0].SourceIdentitySha256, reports[0].SourceManifestSha256, reports[0].PlanSha256!),
            new(logical[1], "postgres", "GUILD_CLI_SOURCE", players[1].SourceIdentitySha256, reports[1].SourceManifestSha256, reports[1].PlanSha256!),
        ];
        CutoverPlanArtifact parent = CutoverPlanArtifact.Create(Guid.NewGuid(), await TargetIdentityAsync(target), PlayerBatch(sources), new(items, validation.Identity.ItemsSha256), new(quests, validation.Identity.QuestsSha256), new(skills, validation.Identity.SkillsSha256), validation.Identity, sources);
        GuildCutoverPlanArtifact guild = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent,
            CanonicalGuildImportPlanner.ComputeBatchHash([new(logical[0], sources[0].SourceIdentitySha256, guildManifests[0], []), new(logical[1], sources[1].SourceIdentitySha256, guildManifests[1], [])]),
            [new(logical[0], "sqlite", Path.GetFullPath(sqlite), sources[0].SourceIdentitySha256, guildManifests[0]), new(logical[1], "postgres", "GUILD_CLI_SOURCE", sources[1].SourceIdentitySha256, guildManifests[1])]);
        string parentPath = Path.Combine(directory, "parent.json"), guildPath = Path.Combine(directory, "guild.json");
        await WriteParentPlanAsync(parentPath, parent);
        await WriteGuildPlanAsync(guildPath, guild);
        return (parentPath, guildPath);
    }
    private static async Task WriteParentPlanAsync(string path, CutoverPlanArtifact parent)
    {
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["protocolVersion"] = parent.Version, ["operationId"] = parent.OperationId.ToString("D"), ["targetIdentitySha256"] = parent.TargetIdentitySha256, ["batchManifestSha256"] = parent.BatchManifestSha256, ["cutoverPlanSha256"] = parent.CutoverPlanSha256,
            ["catalogs"] = new Dictionary<string, object?> { ["items"] = Catalog(parent.ItemsCatalog), ["quests"] = Catalog(parent.QuestsCatalog), ["skills"] = Catalog(parent.SkillsCatalog) },
            ["catalogIdentity"] = new Dictionary<string, object?> { ["itemsSha256"] = parent.CatalogIdentity.ItemsSha256, ["questsSha256"] = parent.CatalogIdentity.QuestsSha256, ["skillsSha256"] = parent.CatalogIdentity.SkillsSha256 },
            ["sources"] = parent.Sources.Select(source => new Dictionary<string, object?> { ["logicalId"] = source.LogicalId, ["storeKind"] = source.StoreKind, ["connectionReference"] = source.ConnectionReference, ["sourceIdentitySha256"] = source.SourceIdentitySha256, ["sourceManifestSha256"] = source.SourceManifestSha256, ["planSha256"] = source.PlanSha256 }).ToArray(),
        }));
    }
    private static async Task WriteGuildPlanAsync(string path, GuildCutoverPlanArtifact guild)
    {
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["protocolVersion"] = guild.Version, ["guildOperationId"] = guild.GuildOperationId.ToString("D"), ["parentPlayerOperationId"] = guild.ParentPlayerOperationId.ToString("D"), ["parentPlayerCutoverPlanSha256"] = guild.ParentPlayerCutoverPlanSha256, ["targetIdentitySha256"] = guild.TargetIdentitySha256, ["requiredCanonicalV3Fingerprint"] = guild.RequiredCanonicalV3Fingerprint, ["guildBatchManifestSha256"] = guild.GuildBatchManifestSha256, ["guildPlanSha256"] = guild.GuildPlanSha256,
            ["sources"] = guild.Sources.Select(source => new Dictionary<string, object?> { ["logicalId"] = source.LogicalId, ["storeKind"] = source.StoreKind, ["connectionReference"] = source.ConnectionReference, ["sourceIdentitySha256"] = source.SourceIdentitySha256, ["guildSourceManifestSha256"] = source.GuildSourceManifestSha256 }).ToArray(),
        }));
    }

    private static Dictionary<string, string> Catalog(CutoverCatalogReference catalog) => new() { ["path"] = catalog.Path, ["rawSha256"] = catalog.RawSha256 };
    private static async Task InitializeV1Async(string target)
    {
        await ExecuteAsync(target, ProgressCanonicalSchema.V1.FullSql + ProgressCutoverSchema.Sql);
        await ExecuteAsync(target, "INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,1,@fingerprint,16); INSERT INTO trade_proof.service_state(id,generation) VALUES(1,0);", ("fingerprint", ProgressCanonicalSchema.ExpectedFingerprint));
    }
    private static async Task UpgradeAsync(string target, ProgressSchemaDescriptor descriptor)
    {
        await ExecuteAsync(target, descriptor.UpgradeFromPreviousSql!);
        if (descriptor.Version == 3) await ExecuteAsync(target, "INSERT INTO trade_proof.guild_cutover_state(id,state) VALUES(1,'Pending');");
        await ExecuteAsync(target, "UPDATE trade_proof.progress_schema_state SET schema_version=@version,schema_fingerprint=@fingerprint WHERE id=1;", ("version", descriptor.Version), ("fingerprint", descriptor.ExpectedFingerprint));
    }
    private static async Task CreateSqliteSourceAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()); await connection.OpenAsync();
        await new SqliteCommand("CREATE TABLE player_progress(user_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO player_progress VALUES('u-sqlite',1,@player,'now'); INSERT INTO guild_progress VALUES('g-sqlite',1,@guild,'now');", connection) { Parameters = { new SqliteParameter("@player", TestData.ValidJson), new SqliteParameter("@guild", GuildJson("g-sqlite", "SQLite Guild", "u-sqlite")) } }.ExecuteNonQueryAsync();
    }
    private static async Task CreatePostgresSourceAsync(string source)
    {
        await ExecuteAsync(source, "CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO player_progress VALUES('u-postgres',1,@player,clock_timestamp()); INSERT INTO guild_progress VALUES('g-postgres',1,@guild,clock_timestamp());", ("player", TestData.ValidJson), ("guild", GuildJson("g-postgres", "Postgres Guild", "u-postgres")));
    }
    private static string GuildJson(string id, string name, string user) => "{\"SchemaVersion\":1,\"GuildId\":\"" + id + "\",\"Name\":\"" + name + "\",\"MasterUserId\":\"" + user + "\",\"MemberUserIds\":[\"" + user + "\"]}";
    private static async Task WriteSqlitePlayerAsync(string path) { await using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()); await c.OpenAsync(); await new SqliteCommand("UPDATE player_progress SET revision=2 WHERE user_id='u-sqlite';", c).ExecuteNonQueryAsync(); }
    private static async Task WritePostgresPlayerAsync(string source) => await ExecuteAsync(source, "UPDATE player_progress SET revision=2 WHERE user_id='u-postgres';");
    private static async Task WriteSqliteGuildAsync(string path) { await using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()); await c.OpenAsync(); await new SqliteCommand("UPDATE guild_progress SET revision=2 WHERE guild_id='g-sqlite';", c).ExecuteNonQueryAsync(); }
    private static async Task WritePostgresGuildAsync(string source) => await ExecuteAsync(source, "UPDATE guild_progress SET revision=2 WHERE guild_id='g-postgres';");
    private static async Task<string> TargetIdentityAsync(string target) { var builder = new NpgsqlConnectionStringBuilder(target) { Pooling = false }; await using var c = new NpgsqlConnection(builder.ConnectionString); await c.OpenAsync(); await using var command = new NpgsqlCommand("SELECT current_user;", c); return SourceIdentity.ForPostgresResolved(SourceIdentity.ForPostgresConfig(builder), (string)(await command.ExecuteScalarAsync())!, "trade_proof"); }
    private static string PlayerBatch(IReadOnlyList<CutoverPlanSource> sources) { using var stream = new MemoryStream(); Write(stream, "legacy-progress-batch-v1"); WriteInt(stream, sources.Count); foreach (CutoverPlanSource source in sources) { Write(stream, source.LogicalId); Write(stream, source.SourceIdentitySha256); Write(stream, source.SourceManifestSha256); Write(stream, source.PlanSha256); } return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray())); }
    private static void Write(Stream stream, string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); WriteInt(stream, bytes.Length); stream.Write(bytes); }
    private static void WriteInt(Stream stream, int value) { Span<byte> bytes = stackalloc byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, value); stream.Write(bytes); }
    private static async Task<string> GuildSnapshotAsync(string target) => await ScalarAsync<string>(target, "SELECT state || '|' || (SELECT COUNT(*) FROM trade_proof.guild_state) || '|' || (SELECT COUNT(*) FROM trade_proof.guild_import_marker) FROM trade_proof.guild_cutover_state WHERE id=1;");
    private static async Task<string> GuildTargetSnapshotAsync(string target) => await ScalarAsync<string>(target, "SELECT state || '|' || coalesce(operation_id::text,'') || '|' || coalesce(source_manifest_sha256,'') || '|' || coalesce(batch_manifest_sha256,'') || '|' || coalesce(started_at::text,'') || '|' || coalesce(ready_at::text,'') || '|' || updated_at::text || '|' || (SELECT COUNT(*) FROM trade_proof.guild_state) || '|' || (SELECT COUNT(*) FROM trade_proof.guild_import_marker) FROM trade_proof.guild_cutover_state WHERE id=1;");
    private static async Task<string> ParentSnapshotAsync(string target) => await ScalarAsync<string>(target, "SELECT state || '|' || coalesce(source_manifest_sha256,'') || '|' || (SELECT operation_id::text || '|' || phase || '|' || target_identity_sha256 || '|' || batch_manifest_sha256 || '|' || cutover_plan_sha256 FROM trade_proof.progress_cutover_operation WHERE id=1) FROM trade_proof.progress_cutover_state WHERE id=1;");
    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters) { await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(); await using var command = new NpgsqlCommand(sql, connection); foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value); await command.ExecuteNonQueryAsync(); }
    private static async Task<T> ScalarAsync<T>(string connectionString, string sql) { await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(); await using var command = new NpgsqlCommand(sql, connection); return (T)(await command.ExecuteScalarAsync())!; }
    private static async Task<(int ExitCode, string Output)> RunAsync(string? target, string? source, params string[] args)
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../LegacyProgressMigration/bin", configuration, "net10.0/LegacyProgressMigration.dll"));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(dll); foreach (string arg in args) start.ArgumentList.Add(arg);
        start.Environment.Remove("GUILD_CLI_SOURCE"); if (target is not null) start.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"] = target; if (source is not null) start.Environment["GUILD_CLI_SOURCE"] = source;
        using Process process = Process.Start(start)!; await process.WaitForExitAsync(); return (process.ExitCode, ((await process.StandardOutput.ReadToEndAsync()) + (await process.StandardError.ReadToEndAsync())).Trim());
    }
}
