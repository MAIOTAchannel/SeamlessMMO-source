using System.Text;
using Microsoft.Data.Sqlite;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class SqliteLegacyProgressTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "legacy-progress-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _databasePath;

    public SqliteLegacyProgressTests()
    {
        Directory.CreateDirectory(_directory);
        _databasePath = Path.Combine(_directory, "progress.db");
        using var connection = Open();
        Execute(connection, "CREATE TABLE player_progress(user_id TEXT PRIMARY KEY, revision INTEGER NOT NULL, payload TEXT NOT NULL, updated_at_utc TEXT NOT NULL);");
    }

    [Fact]
    public async Task Reader_UsesOneOrderedSnapshotAndExactUtf8ByteCounts()
    {
        using (SqliteConnection connection = Open())
        {
            Insert(connection, "b", 2, "{\"word\":\"日本\"}");
            Insert(connection, "a", 1, TestData.ValidJson);
        }
        await using var reader = new SqliteLegacyProgressReader(_databasePath);

        IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None);

        Assert.Equal(new[] { "a", "b" }, records.Select(static record => record.UserId));
        Assert.Equal(Encoding.UTF8.GetByteCount("{\"word\":\"日本\"}"), records[1].PayloadBytes);
        Assert.Equal(64, reader.SourceIdentitySha256.Length);
    }

    [Fact]
    public async Task Reader_RejectsRecordAndPayloadBoundsBeforeReturningRows()
    {
        using (SqliteConnection connection = Open())
        {
            Insert(connection, "a", 1, "{}");
            Insert(connection, "b", 1, "{\"large\":true}");
        }
        await using var reader = new SqliteLegacyProgressReader(_databasePath);

        Assert.Equal("LegacyRecordLimitExceeded", (await Assert.ThrowsAsync<LegacyMigrationException>(() => reader.ReadAllAsync(new LegacyReadLimits(1, 1024), CancellationToken.None))).Code);
        Assert.Equal("LegacyPayloadLimitExceeded", (await Assert.ThrowsAsync<LegacyMigrationException>(() => reader.ReadAllAsync(new LegacyReadLimits(10, 2), CancellationToken.None))).Code);
        Assert.Equal("LegacyTotalPayloadLimitExceeded", (await Assert.ThrowsAsync<LegacyMigrationException>(() => reader.ReadAllAsync(new LegacyReadLimits(10, 1024, 3), CancellationToken.None))).Code);
    }

    [Fact]
    public async Task Reader_RejectsOversizedUserIdBeforeReturningRows()
    {
        using (SqliteConnection connection = Open()) Insert(connection, new string('u', 129), 1, "{}");
        await using var reader = new SqliteLegacyProgressReader(_databasePath);

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => reader.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("LegacyUserIdLimitExceeded", exception.Code);
    }

    [Fact]
    public void GeneratedFence_RejectsOldInsertUpdateAndDeleteButKeepsExistingRows()
    {
        using (SqliteConnection connection = Open())
        {
            Insert(connection, "before", 1, "{}");
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            foreach (string sql in LegacyWriteFenceSql.SqliteStatements) Execute(connection, sql, transaction);
            transaction.Commit();
        }

        AssertWriteRejected("INSERT INTO player_progress VALUES('after',1,'{}','now');");
        AssertWriteRejected("UPDATE player_progress SET revision=2 WHERE user_id='before';");
        AssertWriteRejected("DELETE FROM player_progress WHERE user_id='before';");
        using SqliteConnection verify = Open();
        using SqliteCommand command = verify.CreateCommand();
        command.CommandText = "SELECT revision FROM player_progress WHERE user_id='before';";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public async Task FenceCommit_RejectsAWriterAlreadyWaitingOnTheImmediateLock()
    {
        using SqliteConnection fenceConnection = Open();
        Insert(fenceConnection, "before", 1, "{}");
        using SqliteTransaction transaction = fenceConnection.BeginTransaction(deferred: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SqliteException> waitingWriter = Task.Run(() =>
        {
            using SqliteConnection writerConnection = Open();
            started.SetResult();
            return Assert.Throws<SqliteException>(() => Execute(writerConnection, "UPDATE player_progress SET revision=2 WHERE user_id='before';"));
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.False(waitingWriter.IsCompleted);

        foreach (string sql in LegacyWriteFenceSql.SqliteStatements) Execute(fenceConnection, sql, transaction);
        transaction.Commit();
        SqliteException exception = await waitingWriter.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("writes are frozen", exception.Message, StringComparison.Ordinal);
        using SqliteConnection verify = Open();
        using SqliteCommand command = verify.CreateCommand();
        command.CommandText = "SELECT revision FROM player_progress WHERE user_id='before';";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public async Task FenceCheck_RejectsNamedNoOpTrigger()
    {
        using (SqliteConnection connection = Open())
        {
            Insert(connection, "before", 1, "{}");
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            foreach (string sql in LegacyWriteFenceSql.SqliteStatements) Execute(connection, sql, transaction);
            Execute(connection, "DROP TRIGGER legacy_player_progress_frozen_insert;", transaction);
            Execute(connection, "CREATE TRIGGER legacy_player_progress_frozen_insert BEFORE INSERT ON player_progress BEGIN SELECT 1; END;", transaction);
            transaction.Commit();
        }
        await using var reader = new SqliteLegacyProgressReader(_databasePath);

        Assert.False(await reader.IsWriteFenceActiveAsync(CancellationToken.None));
        using SqliteConnection verify = Open();
        using SqliteCommand command = verify.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM player_progress;";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void CliSurface_ContainsOnlyInspectAndDryRun()
    {
        Assert.Equal("inspect", LegacyMigrationOptions.Parse(["inspect", "--store", "sqlite", "--sqlite-path", _databasePath]).Mode);
        Assert.Equal("dry-run", LegacyMigrationOptions.Parse(["dry-run", "--store", "sqlite", "--sqlite-path", _databasePath]).Mode);
        Assert.Throws<LegacyMigrationException>(() => LegacyMigrationOptions.Parse(["freeze", "--store", "sqlite", "--sqlite-path", _databasePath]));
    }

    [Fact]
    public async Task DryRunCli_WritesAValidatedManifestAndNeverOverwritesIt()
    {
        using (SqliteConnection connection = Open()) Insert(connection, "user-a", 1, TestData.ValidJson);
        string output = Path.Combine(_directory, "manifest.json");

        int first = await LegacyMigrationCli.RunAsync(["dry-run", "--store", "sqlite", "--sqlite-path", _databasePath, "--output", output]);
        string report = await File.ReadAllTextAsync(output);
        int second = await LegacyMigrationCli.RunAsync(["dry-run", "--store", "sqlite", "--sqlite-path", _databasePath, "--output", output]);

        Assert.Equal(0, first);
        Assert.Equal(1, second);
        Assert.Contains("\"Passed\": true", report, StringComparison.Ordinal);
        Assert.Contains("\"SourceManifestSha256\"", report, StringComparison.Ordinal);
        Assert.Contains("\"PlanSha256\"", report, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Status\"", report, StringComparison.Ordinal);
        Assert.DoesNotContain(TestData.ValidJson, report, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_directory)) return;
        SqliteConnection.ClearAllPools();
        foreach (string file in Directory.EnumerateFiles(_directory)) File.Delete(file);
        Directory.Delete(_directory);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath, DefaultTimeout = 5 }.ToString());
        connection.Open();
        return connection;
    }

    private void AssertWriteRejected(string sql)
    {
        using SqliteConnection connection = Open();
        SqliteException exception = Assert.Throws<SqliteException>(() => Execute(connection, sql));
        Assert.Contains("writes are frozen", exception.Message, StringComparison.Ordinal);
    }

    private static void Insert(SqliteConnection connection, string userId, long revision, string payload)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "INSERT INTO player_progress(user_id,revision,payload,updated_at_utc) VALUES($user,$revision,$payload,'now');";
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$payload", payload);
        command.ExecuteNonQuery();
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
