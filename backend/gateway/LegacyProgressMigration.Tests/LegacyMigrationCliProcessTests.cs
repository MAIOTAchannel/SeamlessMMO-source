using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

[Collection(LegacyPostgresCollection.Name)]
public sealed class LegacyMigrationCliProcessTests(LegacyPostgresFixture fixture)
{
    [Fact]
    public async Task SQLiteFreezeApplyStatusAndRollbackUseStrictArtifactAndNeverOverwriteOutput()
    {
        string directory = Path.Combine(Path.GetTempPath(), "legacy-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        string source = Path.Combine(directory, "legacy.db");
        await CreateSqliteSourceAsync(source);
        string plan = await CreatePlanAsync(directory, target, source);
        string journal = Path.Combine(directory, "freeze.journal");
        try
        {
            string output = Path.Combine(directory, "freeze-result.json");
            Assert.Equal((0, "Frozen"), await RunAsync(target, "freeze", "--plan", plan, "--journal", journal, "--output", output));
            using (JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(output)))
            {
                Assert.Equal("Frozen", document.RootElement.GetProperty("code").GetString());
                Assert.Equal("1", document.RootElement.GetProperty("protocolVersion").GetString());
                Assert.Equal(64, document.RootElement.GetProperty("targetIdentitySha256").GetString()!.Length);
                Assert.Equal(64, document.RootElement.GetProperty("cutoverPlanSha256").GetString()!.Length);
                Assert.Equal(64, document.RootElement.GetProperty("batchManifestSha256").GetString()!.Length);
            }
            await Assert.ThrowsAsync<SqliteException>(() => WriteSourceAsync(source));
            Assert.Equal((0, "Frozen"), await RunAsync(target, "status", "--plan", plan, "--journal", journal));
            await AssertCutoverStateAsync(target, "Legacy", "Frozen");
            Assert.Equal((0, "Applied"), await RunAsync(target, "apply", "--plan", plan, "--journal", journal));
            Assert.Equal((0, "Completed"), await RunAsync(target, "status", "--plan", plan, "--journal", journal));

            string existingOutput = Path.Combine(directory, "result.json");
            await File.WriteAllTextAsync(existingOutput, "keep");
            Assert.Equal(1, (await RunAsync(target, "status", "--plan", plan, "--journal", journal, "--output", existingOutput)).ExitCode);
            Assert.Equal("keep", await File.ReadAllTextAsync(existingOutput));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task StrictArgumentsAndUnavailableTargetUseFixedSanitizedExitCodes()
    {
        Assert.Equal(2, (await RunAsync(null, "status", "--plan", "x", "--journal", "y", "--extra", "z")).ExitCode);
        Assert.Equal(2, (await RunAsync(null, "status", "--plan", "x", "--plan", "y", "--journal", "z")).ExitCode);
        Assert.Equal(2, (await RunAsync(null, "status", "--store", "sqlite", "--plan", "x", "--journal", "y")).ExitCode);
        const string secret = "cli-target-secret";
        (int code, string output) = await RunAsync("Host=invalid;Port=1;Database=x;Username=x;Password=" + secret, "status", "--plan", "x", "--journal", "y");
        Assert.Equal(1, code);
        Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SQLiteFreezeThenRollbackMakesOnlyTheOwnedSourceWritableAgain()
    {
        string directory = Path.Combine(Path.GetTempPath(), "legacy-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        string source = Path.Combine(directory, "legacy.db");
        await CreateSqliteSourceAsync(source);
        string plan = await CreatePlanAsync(directory, target, source);
        string journal = Path.Combine(directory, "freeze.journal");
        try
        {
            Assert.Equal((0, "Frozen"), await RunAsync(target, "freeze", "--plan", plan, "--journal", journal));
            Assert.Equal((0, "RolledBack"), await RunAsync(target, "rollback-freeze", "--plan", plan, "--journal", journal));
            await WriteSourceAsync(source);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task PostgresLegacySourceFreezesAndAppliesThroughEnvironmentReference()
    {
        string directory = Path.Combine(Path.GetTempPath(), "legacy-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string target = await fixture.CreateDatabaseAsync();
        string source = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await CreatePostgresSourceAsync(source);
        string plan = await CreatePostgresPlanAsync(directory, target, source);
        string journal = Path.Combine(directory, "freeze.journal");
        try
        {
            Assert.Equal((0, "Frozen"), await RunWithSourceAsync(target, source, "freeze", "--plan", plan, "--journal", journal));
            Assert.Equal((0, "Applied"), await RunWithSourceAsync(target, source, "apply", "--plan", plan, "--journal", journal));
            Assert.Equal((0, "Completed"), await RunWithSourceAsync(target, source, "status", "--plan", plan, "--journal", journal));
            Assert.Equal(3, (await RunAsync(target, "status", "--plan", plan, "--journal", journal)).ExitCode);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CorruptOrForeignJournalIsRecoveryAndCannotApply()
    {
        string directory = Path.Combine(Path.GetTempPath(), "legacy-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        string source = Path.Combine(directory, "legacy.db");
        await CreateSqliteSourceAsync(source);
        string plan = await CreatePlanAsync(directory, target, source);
        string journal = Path.Combine(directory, "freeze.journal");
        try
        {
            Assert.Equal((0, "Frozen"), await RunAsync(target, "freeze", "--plan", plan, "--journal", journal));
            await File.WriteAllTextAsync(journal, "corrupt");
            (int code, string output) = await RunAsync(target, "apply", "--plan", plan, "--journal", journal);
            Assert.Equal(3, code);
            Assert.Equal("RecoveryRequired", output);
            await AssertCutoverStateAsync(target, "Legacy", "Frozen");
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CompetingPlanCannotReuseFrozenOperationOrItsJournal()
    {
        string directory = Path.Combine(Path.GetTempPath(), "legacy-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        string source = Path.Combine(directory, "legacy.db");
        await CreateSqliteSourceAsync(source);
        string firstPlan = await CreatePlanAsync(directory, target, source, "first-plan.json");
        string competingPlan = await CreatePlanAsync(directory, target, source, "competing-plan.json");
        string journal = Path.Combine(directory, "freeze.journal");
        try
        {
            Assert.Equal((0, "Frozen"), await RunAsync(target, "freeze", "--plan", firstPlan, "--journal", journal));
            (int code, string output) = await RunAsync(target, "apply", "--plan", competingPlan, "--journal", journal);
            Assert.Equal(3, code);
            Assert.Equal("RecoveryRequired", output);
            await AssertCutoverStateAsync(target, "Legacy", "Frozen");
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CompletedMarkerMutationRequiresRecoveryForStatusAndApplyRetry()
    {
        string directory = Path.Combine(Path.GetTempPath(), "legacy-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        string source = Path.Combine(directory, "legacy.db");
        await CreateSqliteSourceAsync(source);
        string plan = await CreatePlanAsync(directory, target, source);
        string journal = Path.Combine(directory, "freeze.journal");
        try
        {
            Assert.Equal((0, "Frozen"), await RunAsync(target, "freeze", "--plan", plan, "--journal", journal));
            Assert.Equal((0, "Applied"), await RunAsync(target, "apply", "--plan", plan, "--journal", journal));
            await ExecuteAsync(target, "UPDATE trade_proof.legacy_player_import SET source_revision=2,imported_progress_revision=2 WHERE user_id='legacy-user';");

            await AssertCompletedVerificationRequiresRecoveryAsync(directory, target, plan, journal);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CompletedRuntimeMutationRequiresRecoveryForStatusAndApplyRetry()
    {
        string directory = Path.Combine(Path.GetTempPath(), "legacy-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        string source = Path.Combine(directory, "legacy.db");
        await CreateSqliteSourceAsync(source);
        string plan = await CreatePlanAsync(directory, target, source);
        string journal = Path.Combine(directory, "freeze.journal");
        try
        {
            Assert.Equal((0, "Frozen"), await RunAsync(target, "freeze", "--plan", plan, "--journal", journal));
            Assert.Equal((0, "Applied"), await RunAsync(target, "apply", "--plan", plan, "--journal", journal));
            await ExecuteAsync(target, "UPDATE trade_proof.player_root SET session_epoch=1,last_issued_command_epoch=1 WHERE user_id='legacy-user'; INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch) VALUES('legacy-user','runtime-session',1);");

            await AssertCompletedVerificationRequiresRecoveryAsync(directory, target, plan, journal);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task InspectAndDryRunRemainCompatibleForSqliteSource()
    {
        string directory = Path.Combine(Path.GetTempPath(), "legacy-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string source = Path.Combine(directory, "legacy.db");
        await CreateSqliteSourceAsync(source);
        try
        {
            (int inspectCode, string inspectOutput) = await RunAsync(null, "inspect", "--store", "sqlite", "--sqlite-path", source);
            Assert.Equal(0, inspectCode);
            Assert.Contains("SourceManifestSha256", inspectOutput, StringComparison.Ordinal);
            (int dryRunCode, string dryRunOutput) = await RunAsync(null, "dry-run", "--store", "sqlite", "--sqlite-path", source);
            Assert.Equal(0, dryRunCode);
            Assert.Contains("PlanSha256", dryRunOutput, StringComparison.Ordinal);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private static async Task<string> CreatePlanAsync(string directory, string target, string sourcePath, string planName = "plan.json")
    {
        LegacyValidationContext validation = TestData.CreateValidationContext();
        await using var reader = new SqliteLegacyProgressReader(sourcePath);
        IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None);
        LegacyInspectionReport report = LegacyManifestBuilder.Build("dry-run", reader.SourceKind, reader.SourceIdentitySha256, records, validation.Validator, validation.Identity);
        string logicalId = "source-a";
        string batch = Batch(logicalId, reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!);
        string identity = await TargetIdentityAsync(target);
        string items = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "items.json"));
        string quests = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "quests.json"));
        string skills = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "skills.json"));
        CutoverPlanArtifact artifact = CutoverPlanArtifact.Create(Guid.NewGuid(), identity, batch,
            new CutoverCatalogReference(items, validation.Identity.ItemsSha256), new CutoverCatalogReference(quests, validation.Identity.QuestsSha256), new CutoverCatalogReference(skills, validation.Identity.SkillsSha256), validation.Identity,
            [new CutoverPlanSource(logicalId, "sqlite", Path.GetFullPath(sourcePath), reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!)]);
        string path = Path.Combine(directory, planName);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["protocolVersion"] = artifact.Version, ["operationId"] = artifact.OperationId.ToString("D"), ["targetIdentitySha256"] = artifact.TargetIdentitySha256, ["batchManifestSha256"] = artifact.BatchManifestSha256, ["cutoverPlanSha256"] = artifact.CutoverPlanSha256,
            ["catalogs"] = new Dictionary<string, object?> { ["items"] = Catalog(artifact.ItemsCatalog), ["quests"] = Catalog(artifact.QuestsCatalog), ["skills"] = Catalog(artifact.SkillsCatalog) },
            ["catalogIdentity"] = new Dictionary<string, object?> { ["itemsSha256"] = validation.Identity.ItemsSha256, ["questsSha256"] = validation.Identity.QuestsSha256, ["skillsSha256"] = validation.Identity.SkillsSha256 },
            ["sources"] = new[] { new Dictionary<string, object?> { ["logicalId"] = logicalId, ["storeKind"] = "sqlite", ["connectionReference"] = Path.GetFullPath(sourcePath), ["sourceIdentitySha256"] = reader.SourceIdentitySha256, ["sourceManifestSha256"] = report.SourceManifestSha256, ["planSha256"] = report.PlanSha256 } },
        }));
        return path;
    }

    private static Dictionary<string, string> Catalog(CutoverCatalogReference value) => new() { ["path"] = value.Path, ["rawSha256"] = value.RawSha256 };
    private static async Task<string> CreatePostgresPlanAsync(string directory, string target, string source)
    {
        LegacyValidationContext validation = TestData.CreateValidationContext();
        await using var reader = new PostgresLegacyProgressReader(source);
        IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None);
        LegacyInspectionReport report = LegacyManifestBuilder.Build("dry-run", reader.SourceKind, reader.SourceIdentitySha256, records, validation.Validator, validation.Identity);
        const string logicalId = "source-pg";
        string items = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "items.json")); string quests = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "quests.json")); string skills = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "skills.json"));
        CutoverPlanArtifact artifact = CutoverPlanArtifact.Create(Guid.NewGuid(), await TargetIdentityAsync(target), Batch(logicalId, reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!), new(items, validation.Identity.ItemsSha256), new(quests, validation.Identity.QuestsSha256), new(skills, validation.Identity.SkillsSha256), validation.Identity,
            [new(logicalId, "postgres", "LEGACY_CLI_SOURCE", reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!)]);
        string path = Path.Combine(directory, "plan.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["protocolVersion"] = artifact.Version, ["operationId"] = artifact.OperationId.ToString("D"), ["targetIdentitySha256"] = artifact.TargetIdentitySha256, ["batchManifestSha256"] = artifact.BatchManifestSha256, ["cutoverPlanSha256"] = artifact.CutoverPlanSha256,
            ["catalogs"] = new Dictionary<string, object?> { ["items"] = Catalog(artifact.ItemsCatalog), ["quests"] = Catalog(artifact.QuestsCatalog), ["skills"] = Catalog(artifact.SkillsCatalog) }, ["catalogIdentity"] = new Dictionary<string, object?> { ["itemsSha256"] = validation.Identity.ItemsSha256, ["questsSha256"] = validation.Identity.QuestsSha256, ["skillsSha256"] = validation.Identity.SkillsSha256 },
            ["sources"] = new[] { new Dictionary<string, object?> { ["logicalId"] = logicalId, ["storeKind"] = "postgres", ["connectionReference"] = "LEGACY_CLI_SOURCE", ["sourceIdentitySha256"] = reader.SourceIdentitySha256, ["sourceManifestSha256"] = report.SourceManifestSha256, ["planSha256"] = report.PlanSha256 } },
        }));
        return path;
    }
    private static string Batch(string logical, string identity, string manifest, string plan)
    {
        using var stream = new MemoryStream(); Write(stream, "legacy-progress-batch-v1"); WriteInt(stream, 1); Write(stream, logical); Write(stream, identity); Write(stream, manifest); Write(stream, plan); return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }
    private static void Write(Stream stream, string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); WriteInt(stream, bytes.Length); stream.Write(bytes); }
    private static void WriteInt(Stream stream, int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, value); stream.Write(bytes); }

    private static async Task CreateSqliteSourceAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE player_progress(user_id TEXT PRIMARY KEY,revision INTEGER NOT NULL,payload TEXT NOT NULL,updated_at_utc TEXT NOT NULL); INSERT INTO player_progress VALUES('legacy-user',1,@payload,'now');";
        command.Parameters.AddWithValue("@payload", TestData.ValidJson);
        await command.ExecuteNonQueryAsync();
    }
    private static async Task WriteSourceAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()); await connection.OpenAsync();
        await using var command = connection.CreateCommand(); command.CommandText = "UPDATE player_progress SET revision=2 WHERE user_id='legacy-user';"; await command.ExecuteNonQueryAsync();
    }
    private static async Task CreatePostgresSourceAsync(string source)
    {
        await using var connection = new NpgsqlConnection(source); await connection.OpenAsync();
        await using var command = new NpgsqlCommand("CREATE TABLE player_progress(user_id text PRIMARY KEY,revision bigint NOT NULL,payload text NOT NULL,updated_at_utc timestamptz NOT NULL); INSERT INTO player_progress VALUES('legacy-user',1,@payload,clock_timestamp());", connection);
        command.Parameters.AddWithValue("payload", TestData.ValidJson); await command.ExecuteNonQueryAsync();
    }
    private static async Task InitializeTargetAsync(string target)
    {
        await using var connection = new NpgsqlConnection(target); await connection.OpenAsync();
        await using (var ddl = new NpgsqlCommand(Seamless.Progress.ProgressCanonicalSchema.Sql, connection)) await ddl.ExecuteNonQueryAsync();
        await using var state = new NpgsqlCommand("INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,1,@fingerprint,16);", connection); state.Parameters.AddWithValue("fingerprint", Seamless.Progress.ProgressCanonicalSchema.ExpectedFingerprint); await state.ExecuteNonQueryAsync();
    }
    private static async Task<string> TargetIdentityAsync(string target)
    {
        var builder = new NpgsqlConnectionStringBuilder(target) { Pooling = false }; await using var connection = new NpgsqlConnection(builder.ConnectionString); await connection.OpenAsync(); await using var command = new NpgsqlCommand("SELECT current_user;", connection); return SourceIdentity.ForPostgresResolved(SourceIdentity.ForPostgresConfig(builder), (string)(await command.ExecuteScalarAsync())!, "trade_proof");
    }
    private static async Task AssertCutoverStateAsync(string target, string state, string phase)
    {
        await using var connection = new NpgsqlConnection(target); await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT (SELECT state FROM trade_proof.progress_cutover_state WHERE id=1),(SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1);", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(); await reader.ReadAsync();
        Assert.Equal(state, reader.GetString(0)); Assert.Equal(phase, reader.GetString(1));
    }
    private static async Task AssertCompletedVerificationRequiresRecoveryAsync(string directory, string target, string plan, string journal)
    {
        string before = await CompletedTargetSnapshotAsync(target);
        string statusOutput = Path.Combine(directory, "failed-status.json");
        (int statusCode, string statusText) = await RunAsync(target, "status", "--plan", plan, "--journal", journal, "--output", statusOutput);
        Assert.Equal(3, statusCode); Assert.Equal("RecoveryRequired", statusText); Assert.False(File.Exists(statusOutput));
        Assert.Equal(before, await CompletedTargetSnapshotAsync(target));
        string applyOutput = Path.Combine(directory, "failed-apply.json");
        (int applyCode, string applyText) = await RunAsync(target, "apply", "--plan", plan, "--journal", journal, "--output", applyOutput);
        Assert.Equal(3, applyCode); Assert.Equal("RecoveryRequired", applyText); Assert.False(File.Exists(applyOutput));
        Assert.Equal(before, await CompletedTargetSnapshotAsync(target));
    }
    private static async Task<string> CompletedTargetSnapshotAsync(string target)
    {
        await using var connection = new NpgsqlConnection(target); await connection.OpenAsync();
        const string sql = """
            SELECT jsonb_build_object(
              'state',(SELECT to_jsonb(value) FROM (SELECT state,source_manifest_sha256 FROM trade_proof.progress_cutover_state WHERE id=1) value),
              'operation',(SELECT to_jsonb(value) FROM (SELECT operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256 FROM trade_proof.progress_cutover_operation WHERE id=1) value),
              'marker',(SELECT to_jsonb(value) FROM (SELECT source_identity_sha256,source_revision,source_payload_sha256,imported_progress_revision FROM trade_proof.legacy_player_import WHERE user_id='legacy-user') value),
              'root',(SELECT to_jsonb(value) FROM (SELECT progress_revision,session_epoch,last_issued_command_epoch,current_command_epoch,active_trade_id FROM trade_proof.player_root WHERE user_id='legacy-user') value),
              'sessions',(SELECT COALESCE(jsonb_agg(to_jsonb(value) ORDER BY session_id),'[]'::jsonb) FROM (SELECT session_id,session_epoch FROM trade_proof.session_registration WHERE user_id='legacy-user') value))::text;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }
    private static async Task ExecuteAsync(string target, string sql)
    {
        await using var connection = new NpgsqlConnection(target); await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection); await command.ExecuteNonQueryAsync();
    }
    private static async Task<(int ExitCode, string Output)> RunAsync(string? target, params string[] args)
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../LegacyProgressMigration/bin", configuration, "net10.0/LegacyProgressMigration.dll"));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(dll); foreach (string arg in args) start.ArgumentList.Add(arg); start.Environment.Remove("LEGACY_CLI_SOURCE"); if (target is not null) start.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"] = target;
        using Process process = Process.Start(start)!; await process.WaitForExitAsync(); return (process.ExitCode, ((await process.StandardOutput.ReadToEndAsync()) + (await process.StandardError.ReadToEndAsync())).Trim());
    }
    private static async Task<(int ExitCode, string Output)> RunWithSourceAsync(string target, string source, params string[] args)
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../LegacyProgressMigration/bin", configuration, "net10.0/LegacyProgressMigration.dll"));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(dll); foreach (string arg in args) start.ArgumentList.Add(arg); start.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"] = target; start.Environment["LEGACY_CLI_SOURCE"] = source;
        using Process process = Process.Start(start)!; await process.WaitForExitAsync(); return (process.ExitCode, ((await process.StandardOutput.ReadToEndAsync()) + (await process.StandardError.ReadToEndAsync())).Trim());
    }
}
