using System.Text;
using Npgsql;
using Seamless.LegacyProgress;
using Testcontainers.PostgreSql;

namespace LegacyProgressMigration.Tests;

[CollectionDefinition(Name)]
public sealed class LegacyPostgresCollection : ICollectionFixture<LegacyPostgresFixture>
{
    public const string Name = "legacy-progress-postgres";
}

public sealed class LegacyPostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16-alpine").Build();

    internal string ConnectionString => _container.GetConnectionString();
    public Task InitializeAsync() => _container.StartAsync();
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    internal async Task<string> CreateDatabaseAsync()
    {
        string database = "legacy_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("CREATE DATABASE \"" + database + "\";", connection);
        await command.ExecuteNonQueryAsync();
        // Each test gets a unique database. Keeping the default pool for every
        // returned connection string retains one idle PostgreSQL backend per
        // database until the whole test host exits and can exhaust the shared
        // test container before the suite reaches its final collection.
        return new NpgsqlConnectionStringBuilder(ConnectionString) { Database = database, Pooling = false }.ToString();
    }
}

[Collection(LegacyPostgresCollection.Name)]
public sealed class PostgresLegacyProgressTests(LegacyPostgresFixture fixture)
{
    [Fact]
    public async Task SourceIdentity_DoesNotDependOnPostgresCredentials()
    {
        await using var first = new PostgresLegacyProgressReader("Host=localhost;Port=5432;Database=legacy;Username=one;Password=first-secret;Search Path=a");
        await using var second = new PostgresLegacyProgressReader("Host=localhost;Port=5432;Database=legacy;Username=one;Password=second-secret;Search Path=a");
        await using var otherRole = new PostgresLegacyProgressReader("Host=localhost;Port=5432;Database=legacy;Username=two;Password=first-secret;Search Path=a");
        await using var otherPath = new PostgresLegacyProgressReader("Host=localhost;Port=5432;Database=legacy;Username=one;Password=first-secret;Search Path=b");

        Assert.Equal(first.SourceIdentitySha256, second.SourceIdentitySha256);
        Assert.NotEqual(first.SourceIdentitySha256, otherRole.SourceIdentitySha256);
        Assert.NotEqual(first.SourceIdentitySha256, otherPath.SourceIdentitySha256);
        Assert.DoesNotContain("secret", first.SourceIdentitySha256, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Reader_UsesRealPostgresAndReturnsOrdinallySortedRows()
    {
        string connectionString = await fixture.CreateDatabaseAsync();
        await CreateSourceAsync(connectionString);
        await InsertAsync(connectionString, "b", 2, "{\"word\":\"日本\"}");
        await InsertAsync(connectionString, "a", 1, TestData.ValidJson);
        await using var reader = new PostgresLegacyProgressReader(connectionString);

        IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None);

        Assert.Equal(new[] { "a", "b" }, records.Select(static record => record.UserId));
        Assert.Equal(Encoding.UTF8.GetByteCount("{\"word\":\"日本\"}"), records[1].PayloadBytes);
        Assert.Equal(64, reader.SourceIdentitySha256.Length);
    }

    [Fact]
    public async Task ResolvedSchemaChangesPostgresSourceIdentity()
    {
        string connectionString = await fixture.CreateDatabaseAsync();
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            const string sql = "CREATE SCHEMA a; CREATE SCHEMA b; CREATE TABLE a.player_progress(user_id text PRIMARY KEY, revision bigint NOT NULL, payload text NOT NULL, updated_at_utc timestamptz NOT NULL); CREATE TABLE b.player_progress(LIKE a.player_progress INCLUDING ALL); INSERT INTO a.player_progress VALUES('a-user',1,'{}',clock_timestamp()); INSERT INTO b.player_progress VALUES('b-user',1,'{}',clock_timestamp());";
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
        string sourceA = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = "a" }.ToString();
        string sourceB = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = "b" }.ToString();
        await using var readerA = new PostgresLegacyProgressReader(sourceA);
        await using var readerB = new PostgresLegacyProgressReader(sourceB);

        IReadOnlyList<LegacyStoredRecord> recordsA = await readerA.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None);
        IReadOnlyList<LegacyStoredRecord> recordsB = await readerB.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None);

        Assert.Equal("a-user", Assert.Single(recordsA).UserId);
        Assert.Equal("b-user", Assert.Single(recordsB).UserId);
        Assert.NotEqual(readerA.SourceIdentitySha256, readerB.SourceIdentitySha256);
    }

    [Fact]
    public async Task Reader_EnforcesTotalPayloadBoundInRealPostgres()
    {
        string connectionString = await fixture.CreateDatabaseAsync();
        await CreateSourceAsync(connectionString);
        await InsertAsync(connectionString, "a", 1, "{}");
        await InsertAsync(connectionString, "b", 1, "{}");
        await using var reader = new PostgresLegacyProgressReader(connectionString);

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => reader.ReadAllAsync(new LegacyReadLimits(10, 1024, 3), CancellationToken.None));

        Assert.Equal("LegacyTotalPayloadLimitExceeded", exception.Code);
    }

    [Fact]
    public async Task Reader_RejectsOversizedUserIdInRealPostgres()
    {
        string connectionString = await fixture.CreateDatabaseAsync();
        await CreateSourceAsync(connectionString);
        await InsertAsync(connectionString, new string('u', 129), 1, "{}");
        await using var reader = new PostgresLegacyProgressReader(connectionString);

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => reader.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("LegacyUserIdLimitExceeded", exception.Code);
    }

    [Fact]
    public async Task GeneratedFence_RejectsOldWritesInRealPostgresAndPreservesRows()
    {
        string connectionString = await fixture.CreateDatabaseAsync();
        await CreateSourceAsync(connectionString);
        await InsertAsync(connectionString, "before", 1, "{}");
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
            foreach (string sql in LegacyWriteFenceSql.PostgresStatements)
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }

        await AssertWriteRejectedAsync(connectionString, "INSERT INTO player_progress VALUES('after',1,'{}',clock_timestamp());");
        await AssertWriteRejectedAsync(connectionString, "UPDATE player_progress SET revision=2 WHERE user_id='before';");
        await AssertWriteRejectedAsync(connectionString, "DELETE FROM player_progress WHERE user_id='before';");
        await using var verify = new NpgsqlConnection(connectionString);
        await verify.OpenAsync();
        await using var read = new NpgsqlCommand("SELECT revision FROM player_progress WHERE user_id='before';", verify);
        Assert.Equal(1L, (long)(await read.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task FenceCommit_RejectsAWriterAlreadyWaitingOnTheExclusiveLock()
    {
        string connectionString = await fixture.CreateDatabaseAsync();
        await CreateSourceAsync(connectionString);
        await InsertAsync(connectionString, "before", 1, "{}");
        await using var fenceConnection = new NpgsqlConnection(connectionString);
        await fenceConnection.OpenAsync();
        await using NpgsqlTransaction transaction = await fenceConnection.BeginTransactionAsync();
        await using (var takeLock = new NpgsqlCommand(LegacyWriteFenceSql.PostgresStatements[0], fenceConnection, transaction))
            await takeLock.ExecuteNonQueryAsync();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<PostgresException> waitingWriter = Task.Run(async () =>
        {
            await using var writerConnection = new NpgsqlConnection(connectionString);
            await writerConnection.OpenAsync();
            await using var update = new NpgsqlCommand("UPDATE player_progress SET revision=2 WHERE user_id='before';", writerConnection) { CommandTimeout = 5 };
            Task<int> execution = update.ExecuteNonQueryAsync();
            started.SetResult();
            return await Assert.ThrowsAsync<PostgresException>(() => execution);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.False(waitingWriter.IsCompleted);

        foreach (string sql in LegacyWriteFenceSql.PostgresStatements.Skip(1))
        {
            await using var command = new NpgsqlCommand(sql, fenceConnection, transaction);
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        PostgresException exception = await waitingWriter.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("55000", exception.SqlState);
        await using var verify = new NpgsqlConnection(connectionString);
        await verify.OpenAsync();
        await using var read = new NpgsqlCommand("SELECT revision FROM player_progress WHERE user_id='before';", verify);
        Assert.Equal(1L, (long)(await read.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task FenceCheck_RejectsDisabledAndNamedNoOpTriggers()
    {
        string connectionString = await fixture.CreateDatabaseAsync();
        await CreateSourceAsync(connectionString);
        await InsertAsync(connectionString, "before", 1, "{}");
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync())
        {
            foreach (string sql in LegacyWriteFenceSql.PostgresStatements)
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        await using var reader = new PostgresLegacyProgressReader(connectionString);

        await using (var disable = new NpgsqlCommand("ALTER TABLE player_progress DISABLE TRIGGER legacy_player_progress_frozen_write;", connection))
            await disable.ExecuteNonQueryAsync();
        Assert.False(await reader.IsWriteFenceActiveAsync(CancellationToken.None));

        const string replace = """
            ALTER TABLE player_progress ENABLE TRIGGER legacy_player_progress_frozen_write;
            CREATE OR REPLACE FUNCTION reject_frozen_legacy_player_progress_write()
            RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN CASE WHEN TG_OP='DELETE' THEN OLD ELSE NEW END; END $$;
            """;
        await using (var noOp = new NpgsqlCommand(replace, connection))
            await noOp.ExecuteNonQueryAsync();
        Assert.False(await reader.IsWriteFenceActiveAsync(CancellationToken.None));
        await using var count = new NpgsqlCommand("SELECT COUNT(*) FROM player_progress;", connection);
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
    }

    private static async Task CreateSourceAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("CREATE TABLE player_progress(user_id text PRIMARY KEY, revision bigint NOT NULL, payload text NOT NULL, updated_at_utc timestamptz NOT NULL);", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertAsync(string connectionString, string userId, long revision, string payload)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("INSERT INTO player_progress(user_id,revision,payload,updated_at_utc) VALUES(@user,@revision,@payload,clock_timestamp());", connection);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("payload", payload);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertWriteRejectedAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        PostgresException exception = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal("55000", exception.SqlState);
        Assert.Contains("writes are frozen", exception.MessageText, StringComparison.Ordinal);
    }
}
