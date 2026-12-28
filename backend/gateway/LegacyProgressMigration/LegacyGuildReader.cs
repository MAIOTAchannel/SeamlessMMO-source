using System.Data;
using System.Text;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Seamless.LegacyProgress;

internal sealed record LegacyGuildStoredRecord(string GuildId, long Revision, string RawPayload, int PayloadBytes, LegacyGuildSnapshotV1 Snapshot);
internal sealed record LegacyGuildSourceSnapshot(string SourceKind, string SourceIdentitySha256, string Layout, long? ContainerRevision, string? ContainerRawPayload, IReadOnlyList<LegacyGuildStoredRecord> Guilds);
internal interface ILegacyGuildReader : IAsyncDisposable
{
    string SourceKind { get; }
    string SourceIdentitySha256 { get; }
    Task<LegacyGuildSourceSnapshot> ReadAsync(LegacyReadLimits limits, CancellationToken cancellationToken);
}

internal enum LegacyGuildLayoutKind { Empty, Registry, GuildProgress, GuildProgressWithMembership }
internal sealed record GuildRegistryInventory(long Count, long MinId, long MaxId, long MinRevision, long MaxRevision, long MaxPayloadBytes);
internal sealed record GuildResolvedSchemas(string PlayerProgress, string? GuildProgress, string? Membership, string? Registry);
internal sealed record GuildPhysicalInventory(string SourceIdentitySha256, GuildResolvedSchemas Schemas, bool GuildProgressExists, bool MembershipExists, bool RegistryExists, GuildRegistryInventory Registry, long GuildCount, long GuildMaxPayloadBytes, long GuildTotalPayloadBytes, long MemberCount);
internal sealed record LegacyGuildLayoutPlan(LegacyGuildLayoutKind Kind, long RegistryRevision, long GuildCount, long MemberCount)
{
    internal string Name => Kind switch
    {
        LegacyGuildLayoutKind.Empty => "empty",
        LegacyGuildLayoutKind.Registry => "registry",
        LegacyGuildLayoutKind.GuildProgress => "guild_progress",
        LegacyGuildLayoutKind.GuildProgressWithMembership => "guild_progress+membership",
        _ => throw new InvalidOperationException(),
    };
}

internal static class LegacyGuildLayoutPlanner
{
    internal static LegacyGuildLayoutPlan CreatePlan(GuildPhysicalInventory inventory, LegacyReadLimits limits)
    {
        if (inventory.GuildCount > limits.MaxRecords || inventory.MemberCount > checked((long)limits.MaxRecords * 50)) LimitRecords();
        if (inventory.GuildMaxPayloadBytes > limits.MaxPayloadBytes || inventory.Registry.MaxPayloadBytes > limits.MaxPayloadBytes) LimitPayload();
        if (inventory.GuildTotalPayloadBytes > limits.MaxTotalPayloadBytes || inventory.Registry.MaxPayloadBytes > limits.MaxTotalPayloadBytes) LimitTotal();
        if (inventory.Registry.Count > 1 || (inventory.Registry.Count == 1 &&
            (inventory.Registry.MinId != 1 || inventory.Registry.MaxId != 1 || inventory.Registry.MinRevision != inventory.Registry.MaxRevision || inventory.Registry.MinRevision < 1))) Reject();

        bool hasContainer = inventory.Registry.Count == 1;
        if (!inventory.GuildProgressExists)
        {
            if (hasContainer)
            {
                if (inventory.MemberCount != 0) Reject();
                return new(LegacyGuildLayoutKind.Registry, inventory.Registry.MinRevision, 0, 0);
            }
            if (!inventory.RegistryExists && !inventory.MembershipExists) return new(LegacyGuildLayoutKind.Empty, 0, 0, 0);
            Reject();
        }
        if (hasContainer)
        {
            if (inventory.GuildCount != 0 || inventory.MemberCount != 0) Reject();
            return new(LegacyGuildLayoutKind.Registry, inventory.Registry.MinRevision, 0, 0);
        }
        return new(inventory.MembershipExists ? LegacyGuildLayoutKind.GuildProgressWithMembership : LegacyGuildLayoutKind.GuildProgress, 0, inventory.GuildCount, inventory.MemberCount);
    }

    private static void LimitRecords() => throw new LegacyMigrationException("LegacyRecordLimitExceeded", "The legacy guild source exceeds the record bound.");
    private static void LimitPayload() => throw new LegacyMigrationException("LegacyPayloadLimitExceeded", "A legacy guild payload exceeds the byte bound.");
    private static void LimitTotal() => throw new LegacyMigrationException("LegacyTotalPayloadLimitExceeded", "The legacy guild source exceeds the total byte bound.");
    internal static void Reject() => throw new LegacyMigrationException("InvalidLegacyGuildSource", "The legacy guild source has an unsupported or inconsistent layout.");
}

internal sealed record LegacyGuildMaterializationInput(string SourceKind, string SourceIdentitySha256,
    Func<CancellationToken, Task<(long Revision, string Payload)>> ReadRegistryAsync,
    Func<CancellationToken, Task<IReadOnlyList<(string GuildId, long Revision, string Payload)>>> ReadGuildsAsync,
    Func<CancellationToken, Task<IReadOnlyList<(string UserId, string GuildId)>>> ReadMembershipAsync);

internal static class LegacyGuildMaterializer
{
    internal static async Task<LegacyGuildSourceSnapshot> MaterializeAsync(LegacyGuildLayoutPlan plan, LegacyGuildMaterializationInput input, LegacyReadLimits limits, CancellationToken ct)
    {
        if (plan.Kind == LegacyGuildLayoutKind.Empty) return new(input.SourceKind, input.SourceIdentitySha256, plan.Name, null, null, []);
        if (plan.Kind == LegacyGuildLayoutKind.Registry)
        {
            (long revision, string payload) = await input.ReadRegistryAsync(ct);
            if (revision != plan.RegistryRevision) LegacyGuildLayoutPlanner.Reject();
            return new(input.SourceKind, input.SourceIdentitySha256, plan.Name, revision, payload, DecodeRegistry(payload, revision, limits));
        }
        IReadOnlyList<(string GuildId, long Revision, string Payload)> sourceRows = await input.ReadGuildsAsync(ct);
        if (sourceRows.Count != plan.GuildCount) LegacyGuildLayoutPlanner.Reject();
        var guilds = new List<LegacyGuildStoredRecord>(sourceRows.Count);
        foreach ((string guildId, long revision, string payload) in sourceRows)
        {
            LegacyGuildSnapshotV1 snapshot = LegacyGuildSnapshotDecoder.DecodeGuild(payload);
            if (revision < 1 || !string.Equals(snapshot.GuildId, guildId, StringComparison.Ordinal)) LegacyGuildLayoutPlanner.Reject();
            guilds.Add(new(guildId, revision, payload, Utf8Bytes(payload), snapshot));
        }
        LegacyGuildSnapshotDecoder.ValidateAcrossGuilds(guilds.Select(static row => row.Snapshot).ToArray());
        if (plan.Kind == LegacyGuildLayoutKind.GuildProgressWithMembership) await ValidateExactMembershipAsync(guilds, plan.MemberCount, input.ReadMembershipAsync, ct);
        return new(input.SourceKind, input.SourceIdentitySha256, plan.Name, null, null, guilds);
    }

    private static IReadOnlyList<LegacyGuildStoredRecord> DecodeRegistry(string payload, long revision, LegacyReadLimits limits)
    {
        LegacyGuildRegistrySnapshotV1 registry = LegacyGuildSnapshotDecoder.DecodeRegistry(payload);
        if (registry.Guilds.Count > limits.MaxRecords) throw new LegacyMigrationException("LegacyRecordLimitExceeded", "The legacy guild source exceeds the record bound.");
        return registry.Guilds.Select(guild => new LegacyGuildStoredRecord(guild.Snapshot.GuildId, 1, guild.RawPayload, Utf8Bytes(guild.RawPayload), guild.Snapshot)).ToArray();
    }

    private static async Task ValidateExactMembershipAsync(IReadOnlyList<LegacyGuildStoredRecord> guilds, long memberCount, Func<CancellationToken, Task<IReadOnlyList<(string UserId, string GuildId)>>> readMembershipAsync, CancellationToken ct)
    {
        var expected = new HashSet<GuildMembership>(guilds.SelectMany(static guild => guild.Snapshot.MemberUserIds.Select(user => new GuildMembership(guild.GuildId, user))));
        if (expected.Count != memberCount) LegacyGuildLayoutPlanner.Reject();
        IReadOnlyList<(string UserId, string GuildId)> sourceRows = await readMembershipAsync(ct);
        if (sourceRows.Count != memberCount) LegacyGuildLayoutPlanner.Reject();
        var actual = new HashSet<GuildMembership>();
        foreach ((string userId, string guildId) in sourceRows)
        {
            var value = new GuildMembership(guildId, userId);
            if (!actual.Add(value) || !expected.Contains(value)) LegacyGuildLayoutPlanner.Reject();
        }
        if (!actual.SetEquals(expected)) LegacyGuildLayoutPlanner.Reject();
    }

    private static int Utf8Bytes(string value) => Encoding.UTF8.GetByteCount(value);
    private readonly record struct GuildMembership(string GuildId, string UserId);
}

internal sealed class SqliteLegacyGuildReader : ILegacyGuildReader
{
    private readonly string _path;
    internal SqliteLegacyGuildReader(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new LegacyMigrationException("MissingSqlitePath", "A SQLite path is required.");
        _path = Path.GetFullPath(path); SourceIdentitySha256 = SourceIdentity.ForSqlitePath(_path);
    }
    public string SourceKind => "Sqlite";
    public string SourceIdentitySha256 { get; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async Task<LegacyGuildSourceSnapshot> ReadAsync(LegacyReadLimits limits, CancellationToken ct)
    {
        limits.Validate(); if (!File.Exists(_path)) throw new LegacyMigrationException("LegacySourceUnavailable", "The SQLite legacy source does not exist.");
        try
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private }.ToString());
            await connection.OpenAsync(ct); await using SqliteTransaction transaction = connection.BeginTransaction();
            GuildPhysicalInventory inventory = await ReadInventoryAsync(connection, transaction, SourceIdentitySha256, ct);
            LegacyGuildLayoutPlan plan = LegacyGuildLayoutPlanner.CreatePlan(inventory, limits);
            var input = new LegacyGuildMaterializationInput(SourceKind, SourceIdentitySha256,
                token => ReadRegistryAsync(connection, transaction, token), token => ReadGuildsAsync(connection, transaction, token), token => ReadMembershipAsync(connection, transaction, token));
            LegacyGuildSourceSnapshot result = await LegacyGuildMaterializer.MaterializeAsync(plan, input, limits, ct);
            await transaction.CommitAsync(ct); return result;
        }
        catch (LegacyMigrationException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException) { throw new LegacyMigrationException("LegacySourceUnavailable", "The SQLite guild source could not be read.", exception); }
    }

    private static async Task<GuildPhysicalInventory> ReadInventoryAsync(SqliteConnection c, SqliteTransaction tx, string identity, CancellationToken ct)
    {
        bool guilds = await ExistsAsync(c, tx, "guild_progress", ct), members = await ExistsAsync(c, tx, "guild_membership", ct), registry = await ExistsAsync(c, tx, "guild_registry", ct);
        GuildRegistryInventory registryInventory = registry ? await ReadRegistryInventoryAsync(c, tx, ct) : new(0, 0, 0, 0, 0, 0);
        (long count, long max, long total) guild = guilds ? await ReadGuildBoundsAsync(c, tx, ct) : (0, 0, 0);
        long memberCount = members ? await ScalarAsync(c, tx, "SELECT COUNT(*) FROM main.guild_membership;", ct) : 0;
        return new(identity, new GuildResolvedSchemas("main", guilds ? "main" : null, members ? "main" : null, registry ? "main" : null), guilds, members, registry, registryInventory, guild.count, guild.max, guild.total, memberCount);
    }
    private static async Task<GuildRegistryInventory> ReadRegistryInventoryAsync(SqliteConnection c, SqliteTransaction tx, CancellationToken ct)
    {
        await using var command = Command(c, tx, "SELECT COUNT(*),COALESCE(MIN(id),0),COALESCE(MAX(id),0),COALESCE(MIN(revision),0),COALESCE(MAX(revision),0),COALESCE(MAX(length(CAST(payload AS BLOB))),0) FROM main.guild_registry;");
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct); await reader.ReadAsync(ct);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5));
    }
    private static async Task<(long count, long max, long total)> ReadGuildBoundsAsync(SqliteConnection c, SqliteTransaction tx, CancellationToken ct)
    {
        await using var command = Command(c, tx, "SELECT COUNT(*),COALESCE(MAX(length(CAST(payload AS BLOB))),0),COALESCE(SUM(length(CAST(payload AS BLOB))),0) FROM main.guild_progress;");
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct); await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }
    private static async Task<(long Revision, string Payload)> ReadRegistryAsync(SqliteConnection c, SqliteTransaction tx, CancellationToken ct)
    {
        await using var command = Command(c, tx, "SELECT revision,payload FROM main.guild_registry WHERE id=1;"); await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) LegacyGuildLayoutPlanner.Reject(); return (reader.GetInt64(0), reader.GetString(1));
    }
    private static async Task<IReadOnlyList<(string GuildId, long Revision, string Payload)>> ReadGuildsAsync(SqliteConnection c, SqliteTransaction tx, CancellationToken ct)
    {
        var rows = new List<(string, long, string)>();
        await using (var command = Command(c, tx, "SELECT guild_id,revision,payload FROM main.guild_progress ORDER BY guild_id COLLATE BINARY;"))
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct)) rows.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
        return rows;
    }
    private static async Task<IReadOnlyList<(string UserId, string GuildId)>> ReadMembershipAsync(SqliteConnection c, SqliteTransaction tx, CancellationToken ct)
    {
        var rows = new List<(string, string)>();
        await using (var command = Command(c, tx, "SELECT user_id,guild_id FROM main.guild_membership;"))
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct)) rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows;
    }
    private static async Task<bool> ExistsAsync(SqliteConnection c, SqliteTransaction tx, string name, CancellationToken ct)
    {
        await using var command = Command(c, tx, "SELECT EXISTS(SELECT 1 FROM main.sqlite_master WHERE type='table' AND name=$name);"); command.Parameters.AddWithValue("$name", name);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
    }
    private static async Task<long> ScalarAsync(SqliteConnection c, SqliteTransaction tx, string sql, CancellationToken ct) { await using var command = Command(c, tx, sql); return Convert.ToInt64(await command.ExecuteScalarAsync(ct)); }
    private static SqliteCommand Command(SqliteConnection c, SqliteTransaction tx, string sql) { SqliteCommand command = c.CreateCommand(); command.Transaction = tx; command.CommandText = sql; return command; }
}

internal sealed class PostgresLegacyGuildReader : ILegacyGuildReader
{
    private readonly NpgsqlDataSource _source; private readonly string _configuredIdentity;
    internal PostgresLegacyGuildReader(string connectionString)
    {
        try { var builder = new NpgsqlConnectionStringBuilder(connectionString); _configuredIdentity = SourceIdentity.ForPostgresConfig(builder); SourceIdentitySha256 = _configuredIdentity; _source = NpgsqlDataSource.Create(connectionString); }
        catch (Exception exception) when (exception is ArgumentException or NpgsqlException) { throw new LegacyMigrationException("InvalidPostgresConnection", "The PostgreSQL legacy source configuration is invalid.", exception); }
    }
    public string SourceKind => "Postgres";
    public string SourceIdentitySha256 { get; private set; }
    public async ValueTask DisposeAsync() => await _source.DisposeAsync();

    public async Task<LegacyGuildSourceSnapshot> ReadAsync(LegacyReadLimits limits, CancellationToken ct)
    {
        limits.Validate();
        try
        {
            await using NpgsqlConnection connection = await _source.OpenConnectionAsync(ct); await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY;", connection, transaction)) await readOnly.ExecuteNonQueryAsync(ct);
            string playerSchema = await ResolveSchemaAsync(connection, transaction, "player_progress", ct) ?? throw new LegacyMigrationException("LegacySourceUnavailable", "The PostgreSQL player source relation is missing.");
            SourceIdentitySha256 = SourceIdentity.ForPostgresResolved(_configuredIdentity, await CurrentUserAsync(connection, transaction, ct), playerSchema);
            string? guildSchema = await ResolveSchemaAsync(connection, transaction, "guild_progress", ct), membershipSchema = await ResolveSchemaAsync(connection, transaction, "guild_membership", ct), registrySchema = await ResolveSchemaAsync(connection, transaction, "guild_registry", ct);
            if ((guildSchema is not null && guildSchema != playerSchema) || (membershipSchema is not null && membershipSchema != playerSchema) || (registrySchema is not null && registrySchema != playerSchema)) LegacyGuildLayoutPlanner.Reject();
            GuildPhysicalInventory inventory = await ReadInventoryAsync(connection, transaction, SourceIdentitySha256, playerSchema, guildSchema, membershipSchema, registrySchema, ct);
            LegacyGuildLayoutPlan plan = LegacyGuildLayoutPlanner.CreatePlan(inventory, limits);
            var input = new LegacyGuildMaterializationInput(SourceKind, SourceIdentitySha256,
                token => ReadRegistryAsync(connection, transaction, registrySchema!, token), token => ReadGuildsAsync(connection, transaction, guildSchema!, token), token => ReadMembershipAsync(connection, transaction, membershipSchema!, token));
            LegacyGuildSourceSnapshot result = await LegacyGuildMaterializer.MaterializeAsync(plan, input, limits, ct);
            await transaction.CommitAsync(ct); return result;
        }
        catch (LegacyMigrationException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException) { throw new LegacyMigrationException("LegacySourceUnavailable", "The PostgreSQL guild source could not be read.", exception); }
    }

    private static async Task<GuildPhysicalInventory> ReadInventoryAsync(NpgsqlConnection c, NpgsqlTransaction tx, string identity, string playerSchema, string? guildSchema, string? membershipSchema, string? registrySchema, CancellationToken ct)
    {
        GuildRegistryInventory registry = registrySchema is null ? new(0, 0, 0, 0, 0, 0) : await RegistryInventoryAsync(c, tx, registrySchema, ct);
        (long count, long max, long total) guild = guildSchema is null ? (0, 0, 0) : await GuildBoundsAsync(c, tx, guildSchema, ct);
        long members = membershipSchema is null ? 0 : await ScalarAsync(c, tx, $"SELECT COUNT(*) FROM {Q(membershipSchema)}.guild_membership;", ct);
        return new(identity, new GuildResolvedSchemas(playerSchema, guildSchema, membershipSchema, registrySchema), guildSchema is not null, membershipSchema is not null, registrySchema is not null, registry, guild.count, guild.max, guild.total, members);
    }
    private static async Task<GuildRegistryInventory> RegistryInventoryAsync(NpgsqlConnection c, NpgsqlTransaction tx, string schema, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT COUNT(*),COALESCE(MIN(id),0),COALESCE(MAX(id),0),COALESCE(MIN(revision),0),COALESCE(MAX(revision),0),COALESCE(MAX(octet_length(payload)),0) FROM {Q(schema)}.guild_registry;", c, tx);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct); await reader.ReadAsync(ct);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5));
    }
    private static async Task<(long count, long max, long total)> GuildBoundsAsync(NpgsqlConnection c, NpgsqlTransaction tx, string schema, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT COUNT(*),COALESCE(MAX(octet_length(payload)),0),COALESCE(SUM(octet_length(payload)),0) FROM {Q(schema)}.guild_progress;", c, tx);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct); await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }
    private static async Task<(long Revision, string Payload)> ReadRegistryAsync(NpgsqlConnection c, NpgsqlTransaction tx, string schema, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT revision,payload FROM {Q(schema)}.guild_registry WHERE id=1;", c, tx); await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) LegacyGuildLayoutPlanner.Reject(); return (reader.GetInt64(0), reader.GetString(1));
    }
    private static async Task<IReadOnlyList<(string GuildId, long Revision, string Payload)>> ReadGuildsAsync(NpgsqlConnection c, NpgsqlTransaction tx, string schema, CancellationToken ct)
    {
        var rows = new List<(string, long, string)>();
        await using (var command = new NpgsqlCommand($"SELECT guild_id,revision,payload FROM {Q(schema)}.guild_progress ORDER BY guild_id COLLATE \"C\";", c, tx))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct)) rows.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
        return rows;
    }
    private static async Task<IReadOnlyList<(string UserId, string GuildId)>> ReadMembershipAsync(NpgsqlConnection c, NpgsqlTransaction tx, string schema, CancellationToken ct)
    {
        var rows = new List<(string, string)>();
        await using (var command = new NpgsqlCommand($"SELECT user_id,guild_id FROM {Q(schema)}.guild_membership;", c, tx))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct)) rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows;
    }
    internal static async Task<string?> ResolveSchemaAsync(NpgsqlConnection c, NpgsqlTransaction tx, string relation, CancellationToken ct)
    {
        const string sql = "SELECT namespace.nspname FROM pg_catalog.pg_class item JOIN pg_catalog.pg_namespace namespace ON namespace.oid=item.relnamespace WHERE item.oid=pg_catalog.to_regclass(@relation);";
        await using var command = new NpgsqlCommand(sql, c, tx); command.Parameters.AddWithValue("relation", relation); string? schema = (string?)await command.ExecuteScalarAsync(ct);
        if (schema?.StartsWith("pg_temp", StringComparison.Ordinal) == true) LegacyGuildLayoutPlanner.Reject(); return schema;
    }
    private static async Task<string> CurrentUserAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct) { await using var command = new NpgsqlCommand("SELECT current_user;", c, tx); return (string)(await command.ExecuteScalarAsync(ct))!; }
    private static async Task<long> ScalarAsync(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct) { await using var command = new NpgsqlCommand(sql, c, tx); return Convert.ToInt64(await command.ExecuteScalarAsync(ct)); }
    private static string Q(string value) => '"' + value.Replace("\"", "\"\"") + '"';
}
