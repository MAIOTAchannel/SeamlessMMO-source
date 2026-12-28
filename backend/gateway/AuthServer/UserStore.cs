using Microsoft.Data.Sqlite;

namespace AuthServer;

/// <summary>
/// AuthServer が本番・開発の両環境で使用する、SQLite 永続化のユーザーアカウントリポジトリ。
/// 接続はクエリごとに開閉し、SQLite 側の直列化に任せます。
/// </summary>
internal sealed class UserStore
{
    private readonly string _connectionString;
    private readonly string _databasePath;

    public UserStore(string dbPath, bool requireExisting = false)
    {
        _databasePath = dbPath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = requireExisting ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate,
        }.ToString();
    }

    /// <summary>ユーザーの永続化レコード。</summary>
    public sealed record UserRecord(
        string UserId,
        string Username,
        byte[] PasswordSalt,
        byte[] PasswordHash,
        int HashIterations);

    public sealed record ControlPanelUserRecord(
        string UserId,
        string Username,
        string CreatedAtUtc,
        string? LastLoginUtc,
        long ManagementRevision);

    /// <summary>
    /// users テーブルが無ければ作成します（起動時に一度呼ぶ）。
    /// </summary>
    public void EnsureCreated()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS users (
                user_id         TEXT PRIMARY KEY,
                username        TEXT NOT NULL UNIQUE COLLATE NOCASE,
                password_salt   BLOB NOT NULL,
                password_hash   BLOB NOT NULL,
                hash_iterations INTEGER NOT NULL,
                created_at_utc  TEXT NOT NULL,
                last_login_utc  TEXT,
                management_revision INTEGER NOT NULL DEFAULT 0
            );
            """;
        command.ExecuteNonQuery();
        EnsureManagementRevisionColumn(connection);
    }

    /// <summary>
    /// ユーザーを新規作成します。ユーザー名が既に存在する場合は失敗します。
    /// </summary>
    /// <param name="user">作成するユーザー。</param>
    /// <returns>作成できた場合は <c>true</c>、ユーザー名重複の場合は <c>false</c>。</returns>
    public bool TryCreate(UserRecord user)
    {
        // Pi の PVC が遅いときは接続確立自体が効くため、Open() とコマンド構築も計測に含める。
        long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO users (user_id, username, password_salt, password_hash, hash_iterations, created_at_utc)
            VALUES ($userId, $username, $salt, $hash, $iterations, $createdAt);
            """;
        command.Parameters.AddWithValue("$userId", user.UserId);
        command.Parameters.AddWithValue("$username", user.Username);
        command.Parameters.AddWithValue("$salt", user.PasswordSalt);
        command.Parameters.AddWithValue("$hash", user.PasswordHash);
        command.Parameters.AddWithValue("$iterations", user.HashIterations);
        command.Parameters.AddWithValue("$createdAt", DateTime.UtcNow.ToString("O"));

        try
        {
            command.ExecuteNonQuery();
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT（UNIQUE 違反）
        {
            return false;
        }
        finally
        {
            AuthMetrics.SqliteOperationDuration.WithLabels("insert").Observe(AuthMetrics.ElapsedSeconds(startTimestamp));
        }
    }

    /// <summary>
    /// ユーザー名（大文字小文字を区別しない）でユーザーを検索します。
    /// </summary>
    /// <param name="username">検索するユーザー名。</param>
    /// <returns>見つかったユーザー。存在しない場合は <c>null</c>。</returns>
    public UserRecord? FindByUsername(string username)
    {
        // Pi の PVC が遅いときは接続確立自体が効くため、Open() とコマンド構築も計測に含める。
        long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT user_id, username, password_salt, password_hash, hash_iterations
            FROM users WHERE username = $username;
            """;
        command.Parameters.AddWithValue("$username", username);

        try
        {
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return null;

            return new UserRecord(
                reader.GetString(0),
                reader.GetString(1),
                (byte[])reader[2],
                (byte[])reader[3],
                reader.GetInt32(4));
        }
        finally
        {
            AuthMetrics.SqliteOperationDuration.WithLabels("select").Observe(AuthMetrics.ElapsedSeconds(startTimestamp));
        }
    }

    /// <summary>
    /// 最終ログイン時刻を現在時刻（UTC）へ更新します。
    /// </summary>
    /// <param name="userId">対象ユーザーの ID。</param>
    public void UpdateLastLogin(string userId)
    {
        // Pi の PVC が遅いときは接続確立自体が効くため、Open() とコマンド構築も計測に含める。
        long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE users SET last_login_utc = $now WHERE user_id = $userId;";
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$userId", userId);
        try
        {
            command.ExecuteNonQuery();
        }
        finally
        {
            AuthMetrics.SqliteOperationDuration.WithLabels("update").Observe(AuthMetrics.ElapsedSeconds(startTimestamp));
        }
    }

    /// <summary>
    /// 登録済みユーザー数を返します（監視 API 用）。
    /// </summary>
    /// <returns>ユーザー数。</returns>
    public long CountUsers()
    {
        // Pi の PVC が遅いときは接続確立自体が効くため、Open() とコマンド構築も計測に含める。
        long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM users;";
        try
        {
            return (long)command.ExecuteScalar()!;
        }
        finally
        {
            AuthMetrics.SqliteOperationDuration.WithLabels("select").Observe(AuthMetrics.ElapsedSeconds(startTimestamp));
        }
    }

    public bool Exists() => File.Exists(_databasePath);

    public bool HasManagementRevisionColumn()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(users);";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), "management_revision", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public (IReadOnlyList<ControlPanelUserRecord> Rows, bool HasMore) ListControlPanelUsers(string search, int limit, int offset)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT user_id, username, created_at_utc, last_login_utc, management_revision
            FROM users
            WHERE username LIKE $search ESCAPE '\' COLLATE NOCASE
            ORDER BY username COLLATE NOCASE, user_id
            LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$search", $"%{EscapeLike(search)}%");
        command.Parameters.AddWithValue("$limit", limit + 1);
        command.Parameters.AddWithValue("$offset", offset);
        using var reader = command.ExecuteReader();
        var rows = new List<ControlPanelUserRecord>();
        while (reader.Read() && rows.Count <= limit)
            rows.Add(ReadControlPanelUser(reader));
        bool hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        return (rows, hasMore);
    }

    public ControlPanelUserRecord CreateControlPanelUser(string username, string password)
    {
        var (salt, hash, iterations) = PasswordHasher.Hash(password);
        string userId = Guid.NewGuid().ToString("N");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO users (user_id, username, password_salt, password_hash, hash_iterations, created_at_utc, management_revision)
                VALUES ($userId, $username, $salt, $hash, $iterations, $createdAt, 0);
                """;
            insert.Parameters.AddWithValue("$userId", userId);
            insert.Parameters.AddWithValue("$username", username);
            insert.Parameters.AddWithValue("$salt", salt);
            insert.Parameters.AddWithValue("$hash", hash);
            insert.Parameters.AddWithValue("$iterations", iterations);
            insert.Parameters.AddWithValue("$createdAt", DateTime.UtcNow.ToString("O"));
            if (insert.ExecuteNonQuery() != 1) throw new InvalidOperationException("Account creation did not affect one row.");
        }
        ControlPanelUserRecord created = ReadControlPanelUser(connection, transaction, userId);
        transaction.Commit();
        return created;
    }

    public ControlPanelUserRecord UpdateControlPanelUser(string userId, long version, string username, string? password)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = password is null
            ? "UPDATE users SET username=$username, management_revision=management_revision+1 WHERE user_id=$userId AND management_revision=$version;"
            : "UPDATE users SET username=$username, password_salt=$salt, password_hash=$hash, hash_iterations=$iterations, management_revision=management_revision+1 WHERE user_id=$userId AND management_revision=$version;";
        update.Parameters.AddWithValue("$userId", userId);
        update.Parameters.AddWithValue("$version", version);
        update.Parameters.AddWithValue("$username", username);
        if (password is not null)
        {
            var (salt, hash, iterations) = PasswordHasher.Hash(password);
            update.Parameters.AddWithValue("$salt", salt);
            update.Parameters.AddWithValue("$hash", hash);
            update.Parameters.AddWithValue("$iterations", iterations);
        }
        if (update.ExecuteNonQuery() != 1) throw new ControlPanelConcurrencyException();
        ControlPanelUserRecord changed = ReadControlPanelUser(connection, transaction, userId);
        transaction.Commit();
        return changed;
    }

    public void DeleteControlPanelUser(string userId, long version)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM users WHERE user_id=$userId AND management_revision=$version;";
        delete.Parameters.AddWithValue("$userId", userId);
        delete.Parameters.AddWithValue("$version", version);
        if (delete.ExecuteNonQuery() != 1) throw new ControlPanelConcurrencyException();
        transaction.Commit();
    }

    private static ControlPanelUserRecord ReadControlPanelUser(SqliteDataReader reader)
        => new(
            reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4));

    private static ControlPanelUserRecord ReadControlPanelUser(SqliteConnection connection, SqliteTransaction transaction, string userId)
    {
        using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT user_id, username, created_at_utc, last_login_utc, management_revision FROM users WHERE user_id=$userId;";
        select.Parameters.AddWithValue("$userId", userId);
        using var reader = select.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Account was not found after mutation.");
        return ReadControlPanelUser(reader);
    }

    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private static void EnsureManagementRevisionColumn(SqliteConnection connection)
    {
        bool exists = false;
        using (var columns = connection.CreateCommand())
        {
            columns.CommandText = "PRAGMA table_info(users);";
            using var reader = columns.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "management_revision", StringComparison.Ordinal))
                {
                    exists = true;
                    break;
                }
            }
        }
        if (exists) return;
        using var alter = connection.CreateCommand();
        alter.CommandText = "ALTER TABLE users ADD COLUMN management_revision INTEGER NOT NULL DEFAULT 0;";
        alter.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}

internal sealed class ControlPanelConcurrencyException : Exception;
