using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using Seamless.LegacyProgress;
using Seamless.Progress;

namespace StarterTownBootstrap;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length != 6 || args[0] != "--output-directory" || args[2] != "--catalog-directory" || args[4] != "--expected-database")
                throw new BootstrapException("ArgumentsInvalid");
            string output = Path.GetFullPath(args[1]);
            string catalogs = Path.GetFullPath(args[3]);
            string expectedDatabase = args[5];
            if (!expectedDatabase.StartsWith("startertown_", StringComparison.Ordinal) || expectedDatabase.Length > 63 ||
                expectedDatabase.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                throw new BootstrapException("DedicatedDatabaseNameRequired");
            RejectReparseAncestors(output);
            if (Directory.Exists(output) || File.Exists(output)) throw new BootstrapException("OutputAlreadyExists");
            string connectionString = Environment.GetEnvironmentVariable("PROGRESS_POSTGRES_CONNECTION_STRING") ?? throw new BootstrapException("TargetEnvironmentRequired");
            var settings = new NpgsqlConnectionStringBuilder(connectionString);
            if (settings.Database != expectedDatabase) throw new BootstrapException("TargetDatabaseMismatch");
            // Retain the exact configured identity used by the migration APIs; only pooling is disabled for this connection.
            string configuredIdentity = SourceIdentity.ForPostgresConfig(settings);
            settings.Pooling = false;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            CancellationToken ct = deadline.Token;
            await using var target = new NpgsqlConnection(settings.ConnectionString);
            await target.OpenAsync(ct);
            if (target.PostgreSqlVersion.Major != 16) throw new BootstrapException("Postgres16Required");
            await using (var gate = new NpgsqlCommand("SELECT pg_catalog.pg_try_advisory_lock(pg_catalog.hashtextextended(@name,0));", target))
            {
                gate.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
                if (await gate.ExecuteScalarAsync(ct) is not true) throw new BootstrapException("CutoverBusy");
            }
            string targetIdentity;
            await using (var identity = new NpgsqlCommand("SELECT current_database(),current_user;", target))
            await using (var reader = await identity.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct) || reader.GetString(0) != expectedDatabase) throw new BootstrapException("TargetDatabaseMismatch");
                targetIdentity = SourceIdentity.ForPostgresResolved(configuredIdentity, reader.GetString(1), "trade_proof");
            }
            await RequireEmptyTarget(target, ct);
            // Claim a new directory with a CreateNew marker. A raced/partial directory is never reused.
            Directory.CreateDirectory(output);
            using (var claim = new FileStream(Path.Combine(output, "generation.claim"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                claim.Write(Guid.NewGuid().ToByteArray());
            RejectReparseAncestors(output);
            if (Directory.EnumerateFileSystemEntries(output).Count() != 1) throw new BootstrapException("OutputNotDedicated");
            var copies = new Dictionary<string, string>();
            foreach (string name in new[] { "items.json", "quests.json", "skills.json" })
            {
                using var source = new FileStream(Path.Combine(catalogs, name), FileMode.Open, FileAccess.Read, FileShare.Read);
                if (source.Length > 16_777_216) throw new BootstrapException("CatalogTooLarge");
                string copy = Path.Combine(output, name);
                using var destination = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await source.CopyToAsync(destination, ct);
                copies.Add(name, copy);
            }
            LegacyValidationContext validation = LegacyCatalogLoader.Load(copies["items.json"], copies["quests.json"], copies["skills.json"]);
            string sqlite = Path.Combine(output, "empty-source.db");
            using (new FileStream(sqlite, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sqlite, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
            {
                await connection.OpenAsync(ct);
                await using var ddl = connection.CreateCommand();
                ddl.CommandText = "CREATE TABLE player_progress(user_id TEXT PRIMARY KEY,revision INTEGER NOT NULL,payload TEXT NOT NULL,updated_at_utc TEXT NOT NULL);";
                await ddl.ExecuteNonQueryAsync(ct);
            }
            await using var playerReader = new SqliteLegacyProgressReader(sqlite);
            IReadOnlyList<LegacyStoredRecord> records = await playerReader.ReadAllAsync(new LegacyReadLimits(), ct);
            if (records.Count != 0) throw new BootstrapException("EmptySourceRequired");
            LegacyInspectionReport report = LegacyManifestBuilder.Build("dry-run", playerReader.SourceKind, playerReader.SourceIdentitySha256, records, validation.Validator, validation.Identity);
            if (!report.Passed || report.RecordCount != 0 || report.PlanSha256 is null) throw new BootstrapException("EmptySourceRequired");
            var planned = new PlannedLegacySource(report.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256, "empty-world", records, report);
            string batch = PlayerBatchHash([planned]);
            var player = CutoverPlanArtifact.Create(Guid.NewGuid(), targetIdentity, batch,
                new(copies["items.json"], validation.Identity.ItemsSha256), new(copies["quests.json"], validation.Identity.QuestsSha256), new(copies["skills.json"], validation.Identity.SkillsSha256), validation.Identity,
                [new("empty-world", "sqlite", sqlite, report.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256)]);
            await using var guildReader = new SqliteLegacyGuildReader(sqlite);
            LegacyGuildSourceSnapshot guildSnapshot = await guildReader.ReadAsync(new LegacyReadLimits(), ct);
            if (guildSnapshot.Layout != "empty" || guildSnapshot.Guilds.Count != 0 || guildSnapshot.SourceIdentitySha256 != report.SourceIdentitySha256)
                throw new BootstrapException("EmptyGuildSourceRequired");
            LegacyGuildInspectionReport guildReport = LegacyGuildManifestBuilder.Build(guildSnapshot);
            string guildBatch = CanonicalGuildImportPlanner.ComputeBatchHash([new("empty-world", report.SourceIdentitySha256, guildReport.SourceManifestSha256, [])]);
            var guild = GuildCutoverPlanArtifact.Create(Guid.NewGuid(), player, guildBatch,
                [new("empty-world", "sqlite", sqlite, report.SourceIdentitySha256, guildReport.SourceManifestSha256)]);
            byte[] playerBytes = JsonSerializer.SerializeToUtf8Bytes(PlayerJson(player));
            byte[] guildBytes = JsonSerializer.SerializeToUtf8Bytes(GuildJson(guild));
            CutoverPlanArtifact.ParseUtf8(playerBytes);
            GuildCutoverPlanArtifact.ValidateParentBinding(GuildCutoverPlanArtifact.ParseUtf8(guildBytes), player);
            await RequireEmptyTarget(target, ct);
            WriteNew(output, "player-plan.json", playerBytes);
            WriteNew(output, "guild-plan.json", guildBytes);
            WriteNew(output, "source-report.json", JsonSerializer.SerializeToUtf8Bytes(report));
            WriteNew(output, "generation-proof.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1, targetIdentitySha256 = targetIdentity, targetEmpty = true, sourceRecordCount = 0,
                guildRecordCount = 0, player.CutoverPlanSha256, guild.GuildPlanSha256,
                sourceAssemblySha256 = HashFile(typeof(CutoverPlanArtifact).Assembly.Location),
                helperAssemblySha256 = HashFile(typeof(Program).Assembly.Location),
                sourceSha256 = HashFile(sqlite), playerPlanFileSha256 = Convert.ToHexStringLower(SHA256.HashData(playerBytes)),
                guildPlanFileSha256 = Convert.ToHexStringLower(SHA256.HashData(guildBytes)), applied = false
            }));
            Console.WriteLine("EmptyPlansGenerated");
            return 0;
        }
        catch (BootstrapException e) { Console.Error.WriteLine(e.Code); return 1; }
        catch (LegacyMigrationException e) { Console.Error.WriteLine(e.Code); return 1; }
        catch (Exception) { Console.Error.WriteLine("BootstrapUnavailable"); return 1; }
    }

    private static async Task RequireEmptyTarget(NpgsqlConnection target, CancellationToken ct)
    {
        if (await ProgressSchemaInspector.HasUnexpectedObjectsAsync(target, null, ct, requireEmpty: true))
            throw new BootstrapException("EmptyTargetRequired");
        // The inspector permits extension-owned objects; bootstrap is narrower and permits only the default plpgsql extension.
        await using var check = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_extension WHERE extname<>'plpgsql') OR EXISTS(SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname='trade_proof');", target);
        if (await check.ExecuteScalarAsync(ct) is true) throw new BootstrapException("EmptyTargetRequired");
    }

    private static string PlayerBatchHash(IReadOnlyList<PlannedLegacySource> sources)
    {
        // Reuse the sole production implementation; do not duplicate its private length-prefixed hash format.
        MethodInfo? method = typeof(CanonicalImportPlanner).GetMethod("ComputeBatchHash", BindingFlags.NonPublic | BindingFlags.Static, null, [typeof(IReadOnlyList<PlannedLegacySource>)], null);
        if (method is null || method.ReturnType != typeof(string)) throw new BootstrapException("BatchHashApiUnavailable");
        return method.Invoke(null, [sources]) as string ?? throw new BootstrapException("BatchHashApiUnavailable");
    }

    private static object PlayerJson(CutoverPlanArtifact p) => new
    {
        protocolVersion = p.Version, operationId = p.OperationId.ToString("D"), targetIdentitySha256 = p.TargetIdentitySha256,
        batchManifestSha256 = p.BatchManifestSha256, cutoverPlanSha256 = p.CutoverPlanSha256,
        catalogs = new { items = Catalog(p.ItemsCatalog), quests = Catalog(p.QuestsCatalog), skills = Catalog(p.SkillsCatalog) },
        catalogIdentity = new { itemsSha256 = p.CatalogIdentity.ItemsSha256, questsSha256 = p.CatalogIdentity.QuestsSha256, skillsSha256 = p.CatalogIdentity.SkillsSha256 },
        sources = p.Sources.Select(s => new { logicalId = s.LogicalId, storeKind = s.StoreKind, connectionReference = s.ConnectionReference,
            sourceIdentitySha256 = s.SourceIdentitySha256, sourceManifestSha256 = s.SourceManifestSha256, planSha256 = s.PlanSha256 })
    };
    private static object Catalog(CutoverCatalogReference c) => new { path = c.Path, rawSha256 = c.RawSha256 };
    private static object GuildJson(GuildCutoverPlanArtifact g) => new
    {
        protocolVersion = g.Version, guildOperationId = g.GuildOperationId.ToString("D"), parentPlayerOperationId = g.ParentPlayerOperationId.ToString("D"),
        parentPlayerCutoverPlanSha256 = g.ParentPlayerCutoverPlanSha256, targetIdentitySha256 = g.TargetIdentitySha256,
        requiredCanonicalV3Fingerprint = g.RequiredCanonicalV3Fingerprint, guildBatchManifestSha256 = g.GuildBatchManifestSha256, guildPlanSha256 = g.GuildPlanSha256,
        sources = g.Sources.Select(s => new { logicalId = s.LogicalId, storeKind = s.StoreKind, connectionReference = s.ConnectionReference,
            sourceIdentitySha256 = s.SourceIdentitySha256, guildSourceManifestSha256 = s.GuildSourceManifestSha256 })
    };
    private static void WriteNew(string directory, string name, byte[] bytes)
    {
        using var stream = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes); stream.Flush(true);
    }
    private static string HashFile(string path) { using var s = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(s)); }
    private static void RejectReparseAncestors(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new BootstrapException("ReparsePathRejected");
    }
    private sealed class BootstrapException(string code) : Exception { internal string Code { get; } = code; }
}
