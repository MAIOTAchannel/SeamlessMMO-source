using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Seamless.LegacyProgress;

internal sealed record LegacyReadLimits(
    int MaxRecords = 100_000,
    int MaxPayloadBytes = 1_048_576,
    long MaxTotalPayloadBytes = 268_435_456)
{
    internal const int AbsoluteMaxRecords = 1_000_000;
    internal const int AbsoluteMaxPayloadBytes = 16_777_216;
    internal const long AbsoluteMaxTotalPayloadBytes = 1_073_741_824;
    internal const int MaxUserIdCharacters = 128;
    internal const int MaxUserIdBytes = 512;

    internal void Validate()
    {
        if (MaxRecords < 1 || MaxRecords > AbsoluteMaxRecords)
            throw new LegacyMigrationException("InvalidLimit", "MaxRecords is outside the supported range.");
        if (MaxPayloadBytes < 1 || MaxPayloadBytes > AbsoluteMaxPayloadBytes)
            throw new LegacyMigrationException("InvalidLimit", "MaxPayloadBytes is outside the supported range.");
        if (MaxTotalPayloadBytes < 1 || MaxTotalPayloadBytes > AbsoluteMaxTotalPayloadBytes)
            throw new LegacyMigrationException("InvalidLimit", "MaxTotalPayloadBytes is outside the supported range.");
    }
}

internal sealed record LegacyStoredRecord(string UserId, long Revision, string Payload, int PayloadBytes);

internal interface ILegacyProgressReader : IAsyncDisposable
{
    string SourceKind { get; }
    string SourceIdentitySha256 { get; }
    Task<IReadOnlyList<LegacyStoredRecord>> ReadAllAsync(LegacyReadLimits limits, CancellationToken cancellationToken);
    Task<bool> IsWriteFenceActiveAsync(CancellationToken cancellationToken);
}

internal sealed class SqliteLegacyProgressReader : ILegacyProgressReader
{
    private readonly string _databasePath;

    internal SqliteLegacyProgressReader(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new LegacyMigrationException("MissingSqlitePath", "A SQLite path is required.");
        _databasePath = Path.GetFullPath(databasePath);
        SourceIdentitySha256 = SourceIdentity.ForSqlitePath(_databasePath);
    }

    public string SourceKind => "Sqlite";
    public string SourceIdentitySha256 { get; }

    public async Task<IReadOnlyList<LegacyStoredRecord>> ReadAllAsync(LegacyReadLimits limits, CancellationToken cancellationToken)
    {
        limits.Validate();
        if (!File.Exists(_databasePath))
            throw new LegacyMigrationException("LegacySourceUnavailable", "The SQLite legacy source does not exist.");

        try
        {
            var builder = new SqliteConnectionStringBuilder { DataSource = _databasePath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private };
            await using var connection = new SqliteConnection(builder.ToString());
            await connection.OpenAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction();
            (long count, long maxPayloadBytes, long totalPayloadBytes, long maxUserCharacters, long maxUserBytes) =
                await ReadBoundsAsync(connection, transaction, cancellationToken);
            EnforceBounds(count, maxPayloadBytes, totalPayloadBytes, maxUserCharacters, maxUserBytes, limits);

            var records = new List<LegacyStoredRecord>((int)count);
            await using (SqliteCommand command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT user_id, revision, payload, length(CAST(payload AS BLOB)) FROM player_progress ORDER BY user_id COLLATE BINARY;";
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    records.Add(new LegacyStoredRecord(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3)));
            }
            await transaction.CommitAsync(cancellationToken);
            return records;
        }
        catch (LegacyMigrationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            throw new LegacyMigrationException("LegacySourceUnavailable", "The SQLite legacy source could not be read.", exception);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async Task<bool> IsWriteFenceActiveAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_databasePath)) return false;
        try
        {
            var builder = new SqliteConnectionStringBuilder { DataSource = _databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private };
            await using var connection = new SqliteConnection(builder.ToString());
            await connection.OpenAsync(cancellationToken);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE((SELECT state='Frozen' FROM legacy_progress_cutover WHERE id=1),0) AND (SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND tbl_name='player_progress' AND name IN ('legacy_player_progress_frozen_insert','legacy_player_progress_frozen_update','legacy_player_progress_frozen_delete'))=3;";
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) != 1)
                return false;

            command.CommandText = "SELECT user_id FROM player_progress ORDER BY user_id COLLATE BINARY LIMIT 1;";
            string? existingUser = (string?)await command.ExecuteScalarAsync(cancellationToken);
            string probeUser = "__seamless_fence_probe__" + Guid.NewGuid().ToString("N");
            if (!await ProbeSqliteWriteAsync(connection, "INSERT INTO player_progress(user_id,revision,payload,updated_at_utc) VALUES($u,1,'{}','probe');", probeUser, cancellationToken))
                return false;
            if (existingUser is null)
                return true;
            return await ProbeSqliteWriteAsync(connection, "UPDATE player_progress SET revision=revision WHERE user_id=$u;", existingUser, cancellationToken) &&
                   await ProbeSqliteWriteAsync(connection, "DELETE FROM player_progress WHERE user_id=$u;", existingUser, cancellationToken);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static async Task<bool> ProbeSqliteWriteAsync(SqliteConnection connection, string sql, string userId, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = connection.BeginTransaction();
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$u", userId);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        catch (SqliteException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            return exception.SqliteErrorCode == 19 &&
                   exception.Message.Contains("legacy player_progress writes are frozen", StringComparison.Ordinal);
        }
    }

    private static async Task<(long Count, long MaxPayloadBytes, long TotalPayloadBytes, long MaxUserCharacters, long MaxUserBytes)> ReadBoundsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*), COALESCE(MAX(length(CAST(payload AS BLOB))), 0), COALESCE(SUM(length(CAST(payload AS BLOB))), 0), COALESCE(MAX(length(user_id)), 0), COALESCE(MAX(length(CAST(user_id AS BLOB))), 0) FROM player_progress;";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }

    private static void EnforceBounds(
        long count,
        long maxPayloadBytes,
        long totalPayloadBytes,
        long maxUserCharacters,
        long maxUserBytes,
        LegacyReadLimits limits)
    {
        if (count > limits.MaxRecords)
            throw new LegacyMigrationException("LegacyRecordLimitExceeded", "The legacy source contains more records than the configured bound.");
        if (maxPayloadBytes > limits.MaxPayloadBytes)
            throw new LegacyMigrationException("LegacyPayloadLimitExceeded", "A legacy payload exceeds the configured byte bound.");
        if (totalPayloadBytes > limits.MaxTotalPayloadBytes)
            throw new LegacyMigrationException("LegacyTotalPayloadLimitExceeded", "The legacy source exceeds the configured total payload byte bound.");
        if (maxUserCharacters > LegacyReadLimits.MaxUserIdCharacters || maxUserBytes > LegacyReadLimits.MaxUserIdBytes)
            throw new LegacyMigrationException("LegacyUserIdLimitExceeded", "A legacy user identifier exceeds the canonical bound.");
    }
}

internal sealed class PostgresLegacyProgressReader : ILegacyProgressReader
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _configuredSourceIdentitySha256;

    internal PostgresLegacyProgressReader(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new LegacyMigrationException("MissingPostgresConnection", "The PostgreSQL legacy source environment variable is required.");
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            _configuredSourceIdentitySha256 = SourceIdentity.ForPostgresConfig(builder);
            SourceIdentitySha256 = _configuredSourceIdentitySha256;
            _dataSource = NpgsqlDataSource.Create(connectionString);
        }
        catch (Exception exception) when (exception is ArgumentException or NpgsqlException)
        {
            throw new LegacyMigrationException("InvalidPostgresConnection", "The PostgreSQL legacy source configuration is invalid.", exception);
        }
    }

    public string SourceKind => "Postgres";
    public string SourceIdentitySha256 { get; private set; }

    public async Task<IReadOnlyList<LegacyStoredRecord>> ReadAllAsync(LegacyReadLimits limits, CancellationToken cancellationToken)
    {
        limits.Validate();
        try
        {
            await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY;", connection, transaction))
                await readOnly.ExecuteNonQueryAsync(cancellationToken);
            SourceIdentitySha256 = await ResolveSourceIdentityAsync(connection, transaction, cancellationToken);
            (long count, long maxPayloadBytes, long totalPayloadBytes, long maxUserCharacters, long maxUserBytes) =
                await ReadBoundsAsync(connection, transaction, cancellationToken);
            EnforceBounds(count, maxPayloadBytes, totalPayloadBytes, maxUserCharacters, maxUserBytes, limits);

            var records = new List<LegacyStoredRecord>((int)count);
            await using (var command = new NpgsqlCommand("SELECT user_id, revision, payload, octet_length(payload) FROM player_progress ORDER BY user_id COLLATE \"C\";", connection, transaction))
            {
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    records.Add(new LegacyStoredRecord(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3)));
            }
            await transaction.CommitAsync(cancellationToken);
            return records;
        }
        catch (LegacyMigrationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            throw new LegacyMigrationException("LegacySourceUnavailable", "The PostgreSQL legacy source could not be read.", exception);
        }
    }

    public async ValueTask DisposeAsync() => await _dataSource.DisposeAsync();

    public async Task<bool> IsWriteFenceActiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            SourceIdentitySha256 = await ResolveSourceIdentityAsync(connection, transaction, cancellationToken);
            const string sql = "SELECT COALESCE((SELECT state='Frozen' FROM legacy_progress_cutover WHERE id=1),false) AND EXISTS(SELECT 1 FROM pg_catalog.pg_trigger WHERE tgrelid=pg_catalog.to_regclass('player_progress') AND tgname='legacy_player_progress_frozen_write' AND NOT tgisinternal AND tgenabled IN ('O','A') AND (tgtype::integer & 31)=31), (SELECT user_id FROM player_progress ORDER BY user_id COLLATE \"C\" LIMIT 1);";
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            bool active = reader.GetBoolean(0);
            string? existingUser = reader.IsDBNull(1) ? null : reader.GetString(1);
            await reader.DisposeAsync();
            await transaction.CommitAsync(cancellationToken);
            if (!active)
                return false;

            string probeUser = "__seamless_fence_probe__" + Guid.NewGuid().ToString("N");
            if (!await ProbePostgresWriteAsync(connection, "INSERT INTO player_progress(user_id,revision,payload,updated_at_utc) VALUES(@u,1,'{}',pg_catalog.clock_timestamp());", probeUser, cancellationToken))
                return false;
            if (existingUser is null)
                return true;
            return await ProbePostgresWriteAsync(connection, "UPDATE player_progress SET revision=revision WHERE user_id=@u;", existingUser, cancellationToken) &&
                   await ProbePostgresWriteAsync(connection, "DELETE FROM player_progress WHERE user_id=@u;", existingUser, cancellationToken);
        }
        catch (NpgsqlException)
        {
            return false;
        }
    }

    private static async Task<bool> ProbePostgresWriteAsync(NpgsqlConnection connection, string sql, string userId, CancellationToken cancellationToken)
    {
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        catch (PostgresException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            return exception.SqlState == "55000" &&
                   exception.MessageText.Contains("legacy player_progress writes are frozen", StringComparison.Ordinal);
        }
    }

    private async Task<string> ResolveSourceIdentityAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        const string sql = "SELECT current_user, COALESCE((SELECT namespace.nspname FROM pg_catalog.pg_class relation JOIN pg_catalog.pg_namespace namespace ON namespace.oid=relation.relnamespace WHERE relation.oid=pg_catalog.to_regclass('player_progress')), '');";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return SourceIdentity.ForPostgresResolved(_configuredSourceIdentitySha256, reader.GetString(0), reader.GetString(1));
    }

    private static async Task<(long Count, long MaxPayloadBytes, long TotalPayloadBytes, long MaxUserCharacters, long MaxUserBytes)> ReadBoundsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT COUNT(*), COALESCE(MAX(char_length(user_id)), 0), COALESCE(MAX(octet_length(user_id)), 0), COALESCE(MAX(octet_length(payload)), 0), COALESCE(SUM(octet_length(payload)), 0) FROM player_progress;", connection, transaction);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt64(0), reader.GetInt32(3), reader.GetInt64(4), reader.GetInt32(1), reader.GetInt32(2));
    }

    private static void EnforceBounds(
        long count,
        long maxPayloadBytes,
        long totalPayloadBytes,
        long maxUserCharacters,
        long maxUserBytes,
        LegacyReadLimits limits)
    {
        if (count > limits.MaxRecords)
            throw new LegacyMigrationException("LegacyRecordLimitExceeded", "The legacy source contains more records than the configured bound.");
        if (maxPayloadBytes > limits.MaxPayloadBytes)
            throw new LegacyMigrationException("LegacyPayloadLimitExceeded", "A legacy payload exceeds the configured byte bound.");
        if (totalPayloadBytes > limits.MaxTotalPayloadBytes)
            throw new LegacyMigrationException("LegacyTotalPayloadLimitExceeded", "The legacy source exceeds the configured total payload byte bound.");
        if (maxUserCharacters > LegacyReadLimits.MaxUserIdCharacters || maxUserBytes > LegacyReadLimits.MaxUserIdBytes)
            throw new LegacyMigrationException("LegacyUserIdLimitExceeded", "A legacy user identifier exceeds the canonical bound.");
    }
}

internal static class SourceIdentity
{
    internal static string ForSqlitePath(string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        return Hash("sqlite", OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath);
    }

    internal static string ForPostgresConfig(NpgsqlConnectionStringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return Hash(
            "postgres-config-v1",
            builder.Host ?? string.Empty,
            builder.Port.ToString(),
            builder.Database ?? string.Empty,
            builder.SslMode.ToString(),
            builder.Username ?? string.Empty,
            builder.SearchPath ?? string.Empty);
    }

    internal static string ForPostgresResolved(string configHash, string currentUser, string resolvedSchema) =>
        Hash("postgres-resolved-v1", configHash, currentUser, resolvedSchema);

    internal static string Hash(params string[] fields)
    {
        using var stream = new MemoryStream();
        foreach (string field in fields)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(field);
            byte[] length = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            stream.Write(length);
            stream.Write(bytes);
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }
}
