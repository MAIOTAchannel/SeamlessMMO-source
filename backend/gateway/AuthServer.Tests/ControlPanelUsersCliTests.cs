using System.Text.Json;
using AuthServer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AuthServer.Tests;

[CollectionDefinition("console", DisableParallelization = true)]
public sealed class ConsoleCollection;

[Collection("console")]
public sealed class ControlPanelUsersCliTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "seamless-auth-cli-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;
    private readonly string? _oldPath = Environment.GetEnvironmentVariable("AUTH_DB_PATH");
    private readonly string? _oldEnvironment = Environment.GetEnvironmentVariable("AUTH_ENVIRONMENT");

    public ControlPanelUsersCliTests()
    {
        Directory.CreateDirectory(_directory);
        _db = Path.Combine(_directory, "auth.db");
        Environment.SetEnvironmentVariable("AUTH_DB_PATH", _db);
        Environment.SetEnvironmentVariable("AUTH_ENVIRONMENT", "Development");
    }

    [Fact]
    public async Task Cli_UsesExistingSqliteForCreateUpdateDeleteAndDoesNotLeakSecrets()
    {
        var store = new UserStore(_db);
        store.EnsureCreated();
        JsonElement created = await Run("{\"action\":\"create\",\"username\":\"cli_user\",\"password\":\"correct-password\"}");
        string userId = created.GetProperty("row").GetProperty("userId").GetString()!;
        string version = created.GetProperty("row").GetProperty("version").GetString()!;
        string serialized = created.GetRawText();
        Assert.DoesNotContain("password_hash", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password_salt", serialized, StringComparison.OrdinalIgnoreCase);
        UserStore.UserRecord user = store.FindByUsername("cli_user")!;
        Assert.True(PasswordHasher.Verify("correct-password", user.PasswordSalt, user.PasswordHash, user.HashIterations));
        store.UpdateLastLogin(userId);
        string versionAfterLogin = Assert.Single(store.ListControlPanelUsers("cli_user", 10, 0).Rows).ManagementRevision.ToString();
        Assert.Equal(version, versionAfterLogin);
        JsonElement updated = await Run($"{{\"action\":\"update\",\"userId\":\"{userId}\",\"version\":\"{version}\",\"username\":\"renamed_user\"}}");
        string updatedVersion = updated.GetProperty("row").GetProperty("version").GetString()!;
        user = store.FindByUsername("renamed_user")!;
        Assert.True(PasswordHasher.Verify("correct-password", user.PasswordSalt, user.PasswordHash, user.HashIterations));
        JsonElement changedPassword = await Run($"{{\"action\":\"update\",\"userId\":\"{userId}\",\"version\":\"{updatedVersion}\",\"username\":\"renamed_user\",\"password\":\"new-password\"}}");
        Assert.True(PasswordHasher.Verify("new-password", store.FindByUsername("renamed_user")!.PasswordSalt, store.FindByUsername("renamed_user")!.PasswordHash, store.FindByUsername("renamed_user")!.HashIterations));
        JsonElement stale = await Run($"{{\"action\":\"delete\",\"userId\":\"{userId}\",\"version\":\"{version}\"}}");
        Assert.Equal(409, stale.GetProperty("status").GetInt32());
        await Run($"{{\"action\":\"delete\",\"userId\":\"{userId}\",\"version\":\"{changedPassword.GetProperty("row").GetProperty("version").GetString()}\"}}");
        Assert.Null(store.FindByUsername("renamed_user"));
    }

    [Fact]
    public async Task Cli_ListsExistingMigratedDatabaseAndNeverCreatesMissingPath()
    {
        var store = new UserStore(_db);
        store.EnsureCreated();
        JsonElement list = await Run("{\"action\":\"list\",\"search\":\"%\",\"limit\":1,\"offset\":0}");
        Assert.True(list.GetProperty("ok").GetBoolean());
        string missing = Path.Combine(_directory, "missing.db");
        Environment.SetEnvironmentVariable("AUTH_DB_PATH", missing);
        JsonElement error = await Run("{\"action\":\"list\"}");
        Assert.Equal(400, error.GetProperty("status").GetInt32());
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public async Task Cli_AcceptsOneLeadingUtf8Bom()
    {
        var store = new UserStore(_db);
        store.EnsureCreated();

        JsonElement list = await Run("\uFEFF{\"action\":\"list\",\"limit\":1,\"offset\":0}");

        Assert.True(list.GetProperty("ok").GetBoolean());
        Assert.Empty(list.GetProperty("rows").EnumerateArray());
    }

    [Fact]
    public void NormalStartup_MigratesExistingUsersWithoutRebuildingTheTable()
    {
        using (var connection = new SqliteConnection($"Data Source={_db}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE users (user_id TEXT PRIMARY KEY, username TEXT NOT NULL UNIQUE COLLATE NOCASE, password_salt BLOB NOT NULL, password_hash BLOB NOT NULL, hash_iterations INTEGER NOT NULL, created_at_utc TEXT NOT NULL, last_login_utc TEXT); INSERT INTO users VALUES ('legacy-user','legacy_user',X'01',X'02',1,'2026-01-01T00:00:00.0000000Z',NULL);";
            command.ExecuteNonQuery();
        }
        var store = new UserStore(_db);
        store.EnsureCreated();
        Assert.True(store.HasManagementRevisionColumn());
        (IReadOnlyList<UserStore.ControlPanelUserRecord> rows, bool hasMore) = store.ListControlPanelUsers("legacy", 10, 0);
        Assert.False(hasMore);
        UserStore.ControlPanelUserRecord legacy = Assert.Single(rows);
        Assert.Equal(0, legacy.ManagementRevision);
        UserStore.ControlPanelUserRecord updated = store.UpdateControlPanelUser(legacy.UserId, legacy.ManagementRevision, "legacy_renamed", null);
        Assert.Equal(1, updated.ManagementRevision);
    }

    private static async Task<JsonElement> Run(string request)
    {
        TextReader oldIn = Console.In;
        TextWriter oldOut = Console.Out;
        try
        {
            using var input = new StringReader(request);
            using var output = new StringWriter();
            Console.SetIn(input); Console.SetOut(output);
            Assert.Equal(0, await ControlPanelUsersCli.RunAsync());
            using JsonDocument document = JsonDocument.Parse(output.ToString());
            return document.RootElement.Clone();
        }
        finally { Console.SetIn(oldIn); Console.SetOut(oldOut); }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("AUTH_DB_PATH", _oldPath);
        Environment.SetEnvironmentVariable("AUTH_ENVIRONMENT", _oldEnvironment);
        try { Directory.Delete(_directory, true); } catch { }
    }
}
