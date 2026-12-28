using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;

if (args.Length != 4) return 2; // helper DLL, schema DLL, catalog directory, new evidence directory
string evidence = Path.GetFullPath(args[3]);
if (Directory.Exists(evidence) || File.Exists(evidence)) return 2;
Directory.CreateDirectory(evidence);
string token = Guid.NewGuid().ToString("N"), name = "startertown-bootstrap-" + token;
string database = "startertown_" + token, password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
string? connection = null;
var steps = new List<object>();
bool owned = false;
try
{
    var start = await Run("docker", ["run", "-d", "--name", name, "--label", "seamless.bootstrap.validation=" + token, "-p", "127.0.0.1::5432", "-e", "POSTGRES_DB=" + database, "-e", "POSTGRES_PASSWORD", "postgres:16"], null, password);
    Check(start.Code == 0, "ContainerStartFailed"); owned = true;
    var port = await Run("docker", ["port", name, "5432/tcp"]);
    Check(port.Code == 0, "PortUnavailable");
    int number = int.Parse(port.Out.Trim().Split(':')[^1]);
    connection = new NpgsqlConnectionStringBuilder { Host = "127.0.0.1", Port = number, Database = database, Username = "postgres", Password = password, Pooling = false, Timeout = 2 }.ConnectionString;
    bool ready = false;
    for (int i = 0; i < 60 && !ready; i++)
    {
        try { await Sql("SELECT 1"); ready = true; } catch { await Task.Delay(500); }
    }
    Check(ready, "DatabaseNotReady");
    string plan = Path.Combine(evidence, "plans");
    string[] generate = ["--output-directory", plan, "--catalog-directory", Path.GetFullPath(args[2]), "--expected-database", database];
    await Step("generate", args[0], generate);
    byte[] before = File.ReadAllBytes(Path.Combine(plan, "player-plan.json"));
    await Step("duplicate-output", args[0], generate, false, "OutputAlreadyExists");
    Check(before.SequenceEqual(File.ReadAllBytes(Path.Combine(plan, "player-plan.json"))), "OverwriteDetected");
    await Sql("CREATE TABLE public.validation_blocker(id integer)");
    string blocked = Path.Combine(evidence, "blocked");
    await Step("nonempty-target", args[0], ["--output-directory", blocked, "--catalog-directory", Path.GetFullPath(args[2]), "--expected-database", database], false, "EmptyTargetRequired");
    Check(!Directory.Exists(blocked), "RejectedTargetProducedOutput");
    await Sql("DROP TABLE public.validation_blocker");
    string player = Path.Combine(plan, "player-plan.json"), guild = Path.Combine(plan, "guild-plan.json");
    string journal = Path.Combine(evidence, "player-journal"), guildJournal = Path.Combine(evidence, "guild-journal");
    string legacy = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0]))!, "LegacyProgressMigration.dll");
    await Step("schema-v1", args[1], ["apply"]);
    // A changed source must fail the real freeze path; restore only our own generated SQLite.
    string source = Path.Combine(plan, "empty-source.db");
    byte[] sourceBytes = File.ReadAllBytes(source);
    await using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Pooling = false }.ToString()))
    {
        await sqlite.OpenAsync(); await using var command = sqlite.CreateCommand();
        command.CommandText = "INSERT INTO player_progress VALUES('validation-only',0,'{}','2026-10-01T00:00:00Z')";
        await command.ExecuteNonQueryAsync();
    }
    await Step("changed-source-freeze", legacy, ["freeze", "--plan", player, "--journal", Path.Combine(evidence, "rejected-journal")], false);
    File.WriteAllBytes(source, sourceBytes);
    await Step("player-freeze", legacy, ["freeze", "--plan", player, "--journal", journal]);
    await Step("guild-freeze-v1", legacy, ["guild-freeze", "--plan", player, "--guild-plan", guild, "--journal", guildJournal]);
    await Step("player-apply", legacy, ["apply", "--plan", player, "--journal", journal]);
    await Step("schema-v2", args[1], ["apply", "--to-version", "2"]);
    await Step("schema-v3", args[1], ["apply", "--to-version", "3"]);
    await Step("guild-apply-v3", legacy, ["guild-apply", "--plan", player, "--guild-plan", guild, "--journal", guildJournal]);
    foreach (string version in new[] { "4", "5", "6" }) await Step("schema-v" + version, args[1], ["apply", "--to-version", version]);
    await Step("status-v6", args[1], ["status", "--expect-version", "6"]);
    Check(Convert.ToString(await Sql("SELECT state FROM trade_proof.progress_cutover_state WHERE id=1")) == "Ready", "PlayerNotReady");
    Check(Convert.ToString(await Sql("SELECT state FROM trade_proof.guild_cutover_state WHERE id=1")) == "Ready", "GuildNotReady");
    Check(Convert.ToInt64(await Sql("SELECT count(*) FROM trade_proof.player_root")) == 0, "PlayerNotEmpty");
    Check(Convert.ToInt64(await Sql("SELECT count(*) FROM trade_proof.guild_state")) == 0, "GuildNotEmpty");
    using var playerJson = JsonDocument.Parse(File.ReadAllBytes(player));
    using var guildJson = JsonDocument.Parse(File.ReadAllBytes(guild));
    string playerBatch = playerJson.RootElement.GetProperty("batchManifestSha256").GetString()!;
    string guildBatch = guildJson.RootElement.GetProperty("guildBatchManifestSha256").GetString()!;
    Check(Convert.ToString(await Sql("SELECT source_manifest_sha256 FROM trade_proof.progress_cutover_state WHERE id=1")) == playerBatch, "PlayerBatchMismatch");
    Check(Convert.ToString(await Sql("SELECT source_manifest_sha256 FROM trade_proof.guild_cutover_state WHERE id=1")) == guildBatch, "GuildSourceBatchMismatch");
    Check(Convert.ToString(await Sql("SELECT batch_manifest_sha256 FROM trade_proof.guild_cutover_state WHERE id=1")) == guildJson.RootElement.GetProperty("guildPlanSha256").GetString(), "GuildPlanMismatch");
    Check(Convert.ToString(await Sql("SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1")) == "Completed", "PlayerOperationIncomplete");
    Check(Convert.ToString(await Sql("SELECT cutover_plan_sha256 FROM trade_proof.progress_cutover_operation WHERE id=1")) == playerJson.RootElement.GetProperty("cutoverPlanSha256").GetString(), "PlayerPlanMismatch");
    Save(true, null); return 0;
}
catch (Exception e) { Save(false, e is ValidationException ? e.Message : "ValidationUnavailable"); return 1; }
finally
{
    if (owned)
    {
        var label = await Run("docker", ["inspect", "--format", "{{ index .Config.Labels \"seamless.bootstrap.validation\" }}", name]);
        Check(label.Code == 0 && label.Out.Trim() == token, "CleanupOwnershipMismatch");
        var removed = await Run("docker", ["rm", "-f", "-v", name]);
        File.WriteAllText(Path.Combine(evidence, "cleanup.json"), JsonSerializer.Serialize(new { ownershipLabelMatched = true, containerRemoved = removed.Code == 0 }));
        Check(removed.Code == 0, "CleanupFailed");
    }
}

async Task<object?> Sql(string sql)
{
    await using var c = new NpgsqlConnection(connection); await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 10 }; return await cmd.ExecuteScalarAsync();
}
async Task Step(string id, string dll, string[] command, bool success = true, string? expected = null)
{
    var result = await Run("dotnet", [Path.GetFullPath(dll), ..command], connection);
    string Safe(string value) => value.Replace(connection ?? "not-a-connection", "[redacted]", StringComparison.Ordinal).Replace(password, "[redacted]", StringComparison.Ordinal);
    steps.Add(new { id, exitCode = result.Code, output = Safe(result.Out.Trim()), error = Safe(result.Err.Trim()) });
    Check(success ? result.Code == 0 : result.Code != 0, id + "UnexpectedExit");
    if (expected != null) Check(result.Err.Contains(expected, StringComparison.Ordinal), id + "UnexpectedRejection");
}
void Save(bool passed, string? failure) => File.WriteAllText(Path.Combine(evidence, "validation.json"), JsonSerializer.Serialize(new { passed, failure, isolatedOwnedDatabase = true, steps }, new JsonSerializerOptions { WriteIndented = true }));
static void Check(bool valid, string code) { if (!valid) throw new ValidationException(code); }
static async Task<(int Code, string Out, string Err)> Run(string exe, string[] arguments, string? conn = null, string? pass = null)
{
    var info = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
    foreach (string argument in arguments) info.ArgumentList.Add(argument);
    info.Environment.Remove("PROGRESS_POSTGRES_CONNECTION_STRING"); info.Environment.Remove("POSTGRES_PASSWORD");
    if (conn != null) info.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"] = conn;
    if (pass != null) info.Environment["POSTGRES_PASSWORD"] = pass;
    using var process = Process.Start(info) ?? throw new ValidationException("ProcessUnavailable");
    Task<string> stdout = process.StandardOutput.ReadToEndAsync(), stderr = process.StandardError.ReadToEndAsync();
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    try { await process.WaitForExitAsync(limit.Token); } catch { process.Kill(true); throw new ValidationException("ProcessTimeout"); }
    return (process.ExitCode, await stdout, await stderr);
}
sealed class ValidationException(string code) : Exception(code);
