using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class GuildCutoverPlanArtifactTests
{
    [Fact]
    public void Artifact_BindsEveryHashFieldAndExactParentOrdinalTuple()
    {
        CutoverPlanArtifact parent = Parent(); GuildCutoverPlanArtifact artifact = Artifact(parent, Hash("batch"));
        Assert.Equal(artifact.GuildPlanSha256, GuildCutoverPlanArtifact.ComputeHash(artifact));
        GuildCutoverPlanArtifact.ValidateParentBinding(artifact, parent);
        Assert.NotEqual(artifact.GuildPlanSha256, GuildCutoverPlanArtifact.ComputeHash(artifact with { GuildBatchManifestSha256 = Hash("other") }));
        CutoverPlanArtifact changed = parent with { Sources = [parent.Sources[1], parent.Sources[0]] };
        Assert.Equal("GuildParentBindingConflict", Assert.Throws<LegacyMigrationException>(() => GuildCutoverPlanArtifact.ValidateParentBinding(artifact, changed)).Code);
    }

    [Fact]
    public void Artifact_StrictJsonRejectsUnknownPathsEnvironmentAndDuplicateAliases()
    {
        CutoverPlanArtifact parent = Parent(); GuildCutoverPlanArtifact artifact = Artifact(parent, Hash("batch"));
        string json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["protocolVersion"] = artifact.Version, ["guildOperationId"] = artifact.GuildOperationId.ToString("D"), ["parentPlayerOperationId"] = artifact.ParentPlayerOperationId.ToString("D"),
            ["parentPlayerCutoverPlanSha256"] = artifact.ParentPlayerCutoverPlanSha256, ["targetIdentitySha256"] = artifact.TargetIdentitySha256, ["requiredCanonicalV3Fingerprint"] = artifact.RequiredCanonicalV3Fingerprint,
            ["guildBatchManifestSha256"] = artifact.GuildBatchManifestSha256, ["guildPlanSha256"] = artifact.GuildPlanSha256,
            ["sources"] = artifact.Sources.Select(static source => new Dictionary<string, object?> { ["logicalId"] = source.LogicalId, ["storeKind"] = source.StoreKind, ["connectionReference"] = source.ConnectionReference, ["sourceIdentitySha256"] = source.SourceIdentitySha256, ["guildSourceManifestSha256"] = source.GuildSourceManifestSha256 }),
        });
        Assert.Equal(artifact.GuildPlanSha256, GuildCutoverPlanArtifact.ParseUtf8(Encoding.UTF8.GetBytes(json)).GuildPlanSha256);
        Assert.Equal("InvalidGuildCutoverPlan", Assert.Throws<LegacyMigrationException>(() => GuildCutoverPlanArtifact.ParseUtf8(Encoding.UTF8.GetBytes(json.Replace("\"sources\"", "\"unknown\":1,\"sources\"", StringComparison.Ordinal)))).Code);
        Assert.Throws<LegacyMigrationException>(() => GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, Hash("batch"), [new("a", "sqlite", "relative.db", Hash("a"), Hash("m"))]));
        string path = Path.GetFullPath("same.db");
        Assert.Throws<LegacyMigrationException>(() => GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, Hash("batch"), [new("a", "sqlite", path, Hash("a"), Hash("m")), new("b", "sqlite", path, Hash("b"), Hash("n"))]));
        Assert.Throws<LegacyMigrationException>(() => GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, Hash("batch"), [new("a", "postgres", "Host=secret", Hash("a"), Hash("m"))]));
    }

    [Fact]
    public async Task Planner_UsesSQLiteAndPostgresManifestsAndPreservesImmutableJoinOrder()
    {
        CutoverPlanArtifact parent = Parent(); var members = new List<string> { "a", "master" };
        LegacyGuildSourceSnapshot sqlite = Snapshot("Sqlite", Hash("sqlite"), "g1", members, 4, "master", "Guild Name");
        LegacyGuildSourceSnapshot postgres = Snapshot("Postgres", Hash("postgres"), "g2", ["c"], 7);
        string reviewedCanonicalHash = LegacyGuildManifestBuilder.CanonicalHash(sqlite.Guilds.Single().Snapshot);
        GuildCutoverPlanArtifact artifact = Artifact(parent, Batch(("a", sqlite), ("b", postgres)), sqlite, postgres);
        var sqliteReader = new SnapshotGuildReader(sqlite); var postgresReader = new SnapshotGuildReader(postgres);
        CanonicalGuildImportPlan plan = await CanonicalGuildImportPlanner.BuildAsync(artifact,
            [new(sqliteReader, "a", sqlite.SourceIdentitySha256, LegacyGuildManifestBuilder.Build(sqlite).SourceManifestSha256), new(postgresReader, "b", postgres.SourceIdentitySha256, LegacyGuildManifestBuilder.Build(postgres).SourceManifestSha256)], new LegacyReadLimits(), CancellationToken.None);
        members[0] = "changed";
        PlannedGuildRecord guild = plan.Sources.Single(static source => source.LogicalId == "a").Guilds.Single();
        Assert.Equal(4, guild.CanonicalRevision); Assert.Equal("Guild Name", guild.Name); Assert.Equal("master", guild.MasterUserId); Assert.Equal(reviewedCanonicalHash, guild.MarkerCanonicalPayloadSha256); Assert.Equal(["a", "master"], guild.Members.Select(static member => member.UserId)); Assert.Equal([1, 2], guild.Members.Select(static member => member.JoinOrdinal));
    }

    [Fact]
    public async Task Planner_RejectsCrossSourceDuplicatesAndSnapshotMutation()
    {
        CutoverPlanArtifact parent = Parent(); LegacyGuildSourceSnapshot first = Snapshot("Sqlite", Hash("sqlite"), "g", ["a"], 1); LegacyGuildSourceSnapshot second = Snapshot("Postgres", Hash("postgres"), "g", ["b"], 1);
        GuildCutoverPlanArtifact duplicateArtifact = Artifact(parent, Batch(("a", first), ("b", second)), first, second);
        await Assert.ThrowsAsync<LegacyMigrationException>(() => CanonicalGuildImportPlanner.BuildAsync(duplicateArtifact, [Source("a", first), Source("b", second)], new LegacyReadLimits(), CancellationToken.None));
        LegacyGuildSourceSnapshot original = Snapshot("Sqlite", Hash("sqlite"), "ok", ["a"], 1); LegacyGuildSourceSnapshot changed = Snapshot("Sqlite", Hash("sqlite"), "changed", ["a"], 1);
        GuildCutoverPlanArtifact mutationArtifact = Artifact(Parent(single: true), Batch(("a", original)), original);
        var mutatedReader = new SnapshotGuildReader(changed);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(() => CanonicalGuildImportPlanner.BuildAsync(mutationArtifact,
            [new CanonicalGuildImportSource(mutatedReader, "a", original.SourceIdentitySha256, LegacyGuildManifestBuilder.Build(original).SourceManifestSha256)], new LegacyReadLimits(), CancellationToken.None));
        Assert.Equal("ReviewedPlanConflict", exception.Code);
    }

    [Fact]
    public async Task Planner_UsesRegistryContainersOnceForBatchPayloadBudget()
    {
        CutoverPlanArtifact parent = Parent();
        LegacyGuildSourceSnapshot first = RegistrySnapshot("Sqlite", Hash("sqlite"), "g1", ["a"]);
        LegacyGuildSourceSnapshot second = RegistrySnapshot("Postgres", Hash("postgres"), "g2", ["b"]);
        long physicalTotal = CanonicalGuildImportPlanner.PhysicalPayloadBytes(first) + CanonicalGuildImportPlanner.PhysicalPayloadBytes(second);
        long entryTotal = first.Guilds.Sum(static guild => (long)guild.PayloadBytes) + second.Guilds.Sum(static guild => (long)guild.PayloadBytes);
        Assert.True(entryTotal < physicalTotal);
        GuildCutoverPlanArtifact artifact = Artifact(parent, Batch(("a", first), ("b", second)), first, second);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(() => CanonicalGuildImportPlanner.BuildAsync(artifact, [Source("a", first), Source("b", second)], new LegacyReadLimits(10, 1_048_576, physicalTotal - 1), CancellationToken.None));
        Assert.Equal("LegacyBatchPayloadLimitExceeded", exception.Code);
    }

    private static CanonicalGuildImportSource Source(string logicalId, LegacyGuildSourceSnapshot snapshot) => new(new SnapshotGuildReader(snapshot), logicalId, snapshot.SourceIdentitySha256, LegacyGuildManifestBuilder.Build(snapshot).SourceManifestSha256);
    private static GuildCutoverPlanArtifact Artifact(CutoverPlanArtifact parent, string batch, params LegacyGuildSourceSnapshot[] snapshots)
    {
        LegacyGuildSourceSnapshot[] selected = snapshots.Length == 0 ? [Snapshot("Sqlite", parent.Sources[0].SourceIdentitySha256, "x", ["u"], 1), Snapshot("Postgres", parent.Sources[1].SourceIdentitySha256, "y", ["v"], 1)] : snapshots;
        return GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, batch, selected.Select((snapshot, index) => new GuildCutoverPlanSource(parent.Sources[index].LogicalId, parent.Sources[index].StoreKind, parent.Sources[index].ConnectionReference, snapshot.SourceIdentitySha256, LegacyGuildManifestBuilder.Build(snapshot).SourceManifestSha256)).ToArray());
    }
    private static string Batch(params (string LogicalId, LegacyGuildSourceSnapshot Snapshot)[] sources) => CanonicalGuildImportPlanner.ComputeBatchHash(sources.Select(source => new PlannedGuildSource(source.LogicalId, source.Snapshot.SourceIdentitySha256, LegacyGuildManifestBuilder.Build(source.Snapshot).SourceManifestSha256, [])).ToArray());
    private static LegacyGuildSourceSnapshot Snapshot(string kind, string identity, string guildId, IReadOnlyList<string> members, long revision, string? master = null, string? name = null)
    {
        master ??= members[0]; name ??= guildId;
        string payload = JsonSerializer.Serialize(new { SchemaVersion = 1, GuildId = guildId, Name = name, MasterUserId = master, MemberUserIds = members });
        var snapshot = new LegacyGuildSnapshotV1(guildId, name, master, members);
        return new(kind, identity, "guild_progress", null, null, [new LegacyGuildStoredRecord(guildId, revision, payload, Encoding.UTF8.GetByteCount(payload), snapshot)]);
    }
    private static LegacyGuildSourceSnapshot RegistrySnapshot(string kind, string identity, string guildId, IReadOnlyList<string> members)
    {
        LegacyGuildSourceSnapshot perGuild = Snapshot(kind, identity, guildId, members, 1);
        string container = "{\"SchemaVersion\":1,\"Guilds\":[" + perGuild.Guilds.Single().RawPayload + "]}";
        return new(kind, identity, "registry", 3, container, perGuild.Guilds);
    }
    private static CutoverPlanArtifact Parent(bool single = false)
    {
        string basePath = Path.GetFullPath("guild-artifact.db"); var catalogs = new CutoverCatalogReference(basePath, Hash("catalog")); var identity = new LegacyCatalogIdentity(Hash("items"), Hash("quests"), Hash("skills"));
        CutoverPlanSource[] sources = single ? [new("a", "sqlite", basePath, Hash("sqlite"), Hash("pm1"), Hash("pp1"))] : [new("a", "sqlite", basePath, Hash("sqlite"), Hash("pm1"), Hash("pp1")), new("b", "postgres", "GUILD_POSTGRES", Hash("postgres"), Hash("pm2"), Hash("pp2"))];
        return CutoverPlanArtifact.Create(Guid.NewGuid(), Hash("target"), Hash("player-batch"), catalogs, catalogs, catalogs, identity, sources);
    }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class SnapshotGuildReader(LegacyGuildSourceSnapshot snapshot) : ILegacyGuildReader
    {
        public string SourceKind => snapshot.SourceKind; public string SourceIdentitySha256 => snapshot.SourceIdentitySha256;
        public Task<LegacyGuildSourceSnapshot> ReadAsync(LegacyReadLimits limits, CancellationToken cancellationToken) => Task.FromResult(snapshot);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

[Collection(LegacyPostgresCollection.Name)]
public sealed class GuildCutoverPlanArtifactProviderTests(LegacyPostgresFixture fixture)
{
    [Fact]
    public async Task Planner_BuildsFromSqliteAndPostgresGuildReaders()
    {
        string directory = Path.Combine(Path.GetTempPath(), "guild-cutover-provider-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        string sqlitePath = Path.Combine(directory, "legacy.db");
        try
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sqlitePath }.ToString()))
            { connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "CREATE TABLE guild_progress(guild_id text,revision integer,payload text,updated_at_utc text); INSERT INTO guild_progress VALUES('sqlite-guild',3,@payload,'n');"; command.Parameters.AddWithValue("@payload", LegacyGuildReaderTests.Guild("sqlite-guild", "Sqlite", "sqlite-user", "sqlite-user")); command.ExecuteNonQuery(); }
            string connectionString = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;
            await using (var connection = new NpgsqlConnection(connectionString))
            { await connection.OpenAsync(); await using var command = new NpgsqlCommand("CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE guild_progress(guild_id text,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO guild_progress VALUES('postgres-guild',5,@payload,clock_timestamp());", connection); command.Parameters.AddWithValue("payload", LegacyGuildReaderTests.Guild("postgres-guild", "Postgres", "postgres-user", "postgres-user")); await command.ExecuteNonQueryAsync(); }
            await using var sqliteReader = new SqliteLegacyGuildReader(sqlitePath); await using var postgresReader = new PostgresLegacyGuildReader(connectionString);
            LegacyGuildSourceSnapshot sqlite = await sqliteReader.ReadAsync(new LegacyReadLimits(), CancellationToken.None); LegacyGuildSourceSnapshot postgres = await postgresReader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
            LegacyGuildInspectionReport sqliteReport = LegacyGuildManifestBuilder.Build(sqlite); LegacyGuildInspectionReport postgresReport = LegacyGuildManifestBuilder.Build(postgres);
            string path = Path.GetFullPath(Path.Combine(directory, "catalog.json")); var catalog = new CutoverCatalogReference(path, Hash("catalog")); var identity = new LegacyCatalogIdentity(Hash("items"), Hash("quests"), Hash("skills"));
            CutoverPlanArtifact parent = CutoverPlanArtifact.Create(Guid.NewGuid(), Hash("target"), Hash("player-batch"), catalog, catalog, catalog, identity,
                [new CutoverPlanSource("sqlite", "sqlite", sqlitePath, sqlite.SourceIdentitySha256, Hash("player-sqlite"), Hash("player-plan-sqlite")), new CutoverPlanSource("postgres", "postgres", "GUILD_PLAN_POSTGRES", postgres.SourceIdentitySha256, Hash("player-postgres"), Hash("player-plan-postgres"))]);
            string batch = CanonicalGuildImportPlanner.ComputeBatchHash([new PlannedGuildSource("sqlite", sqlite.SourceIdentitySha256, sqliteReport.SourceManifestSha256, []), new PlannedGuildSource("postgres", postgres.SourceIdentitySha256, postgresReport.SourceManifestSha256, [])]);
            GuildCutoverPlanArtifact artifact = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), parent, batch,
                [new GuildCutoverPlanSource("sqlite", "sqlite", sqlitePath, sqlite.SourceIdentitySha256, sqliteReport.SourceManifestSha256), new GuildCutoverPlanSource("postgres", "postgres", "GUILD_PLAN_POSTGRES", postgres.SourceIdentitySha256, postgresReport.SourceManifestSha256)]);
            CanonicalGuildImportPlan plan = await CanonicalGuildImportPlanner.BuildAsync(artifact,
                [new CanonicalGuildImportSource(sqliteReader, "sqlite", sqlite.SourceIdentitySha256, sqliteReport.SourceManifestSha256), new CanonicalGuildImportSource(postgresReader, "postgres", postgres.SourceIdentitySha256, postgresReport.SourceManifestSha256)], new LegacyReadLimits(), CancellationToken.None);
            Assert.Equal(batch, plan.GuildBatchManifestSha256); Assert.Equal(["sqlite-guild", "postgres-guild"], plan.Sources.SelectMany(static source => source.Guilds).Select(static guild => guild.GuildId));
        }
        finally { SqliteConnection.ClearAllPools(); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
