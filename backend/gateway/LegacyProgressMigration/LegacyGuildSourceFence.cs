using System.Data;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Seamless.LegacyProgress;

/// <summary>
/// Ownership of the guild fence.  The parent tuple is intentionally stored as
/// values rather than as a reference: a guild cutover may only run under the
/// precise player freeze that protected the reviewed source.
/// </summary>
internal sealed record LegacyGuildSourceFenceOwner(
    Guid GuildOperationId,
    string GuildPlanSha256,
    LegacySourceFenceOwner ParentOwner,
    string GuildManifestSha256)
{
    internal void Validate()
    {
        if (GuildOperationId == Guid.Empty || ParentOwner is null)
            throw new LegacyMigrationException("InvalidGuildFenceOwner", "A guild fence owner is incomplete.");
        ParentOwner.Validate(); ValidateHash(GuildPlanSha256); ValidateHash(GuildManifestSha256);
    }

    private static void ValidateHash(string value)
    {
        if (value?.Length != 64 || value.Any(static c => !((c is >= '0' and <= '9') || (c is >= 'a' and <= 'f'))))
            throw new LegacyMigrationException("InvalidGuildFenceOwner", "A guild fence hash is invalid.");
    }
}

internal sealed record LegacyGuildSourceFenceContext(
    LegacyGuildSourceFenceOwner Owner,
    ILegacyGuildReader Reader,
    LegacyReadLimits Limits)
{
    internal void Validate()
    {
        Owner.Validate(); Limits.Validate();
        if (Reader is null) throw new LegacyMigrationException("InvalidGuildFenceContext", "A guild source reader is required.");
    }
}

internal sealed record LegacyGuildSourceFenceStatus(
    string State,
    LegacyGuildSourceFenceOwner? Owner,
    bool TriggerDefinitionMatches,
    bool IsOwnedFrozen);

/// <summary>
/// Test-only failure seam for the points where a durable fence commit happened
/// but the caller cannot safely know its outcome. AsyncLocal keeps parallel
/// source-fence tests isolated.
/// </summary>
internal static class LegacyGuildSourceFenceTestHooks
{
    private static readonly AsyncLocal<Func<string, Exception?>?> FailureFactory = new();

    internal static IDisposable FailOnceAt(string point, Exception failure)
    {
        Func<string, Exception?>? previous = FailureFactory.Value;
        int remaining = 1;
        FailureFactory.Value = actual => actual == point && Interlocked.Decrement(ref remaining) == 0 ? failure : null;
        return new Restore(previous);
    }

    internal static void ThrowIfRequested(string point)
    {
        Exception? failure = FailureFactory.Value?.Invoke(point);
        if (failure is not null) throw failure;
    }

    private sealed class Restore(Func<string, Exception?>? previous) : IDisposable
    {
        public void Dispose() => FailureFactory.Value = previous;
    }
}

/// <summary>
/// Source-local guild-write fence.  It has no target or journal knowledge.
/// Freeze is intentionally fail-closed: after a commit, a mismatch during the
/// fresh reader review leaves the legacy guild relations frozen.
/// </summary>
internal sealed class LegacyGuildSourceFence
{
    private const string ParentMetadata = "legacy_progress_cutover";
    private const string Metadata = "legacy_guild_cutover";
    private const string FrozenMessage = "legacy guild writes are frozen";
    private static readonly string[] Relations = ["guild_membership", "guild_progress", "guild_registry"];
    private readonly string _sqlitePath;
    private readonly string? _postgresConnectionString;
    private readonly string _configuredIdentity;

    private sealed record PgRelation(uint Oid, string Schema, string Name)
    {
        internal string Qualified => Q(Schema) + "." + Q(Name);
    }

    private sealed record PgSource(PgRelation Player, IReadOnlyList<PgRelation> Guilds)
    {
        internal string GuildMetadata => Q(Player.Schema) + "." + Q(Metadata);
        internal string ParentMetadata => Q(Player.Schema) + "." + Q(LegacyGuildSourceFence.ParentMetadata);
    }

    private LegacyGuildSourceFence(string sqlitePath, string? postgresConnectionString, string configuredIdentity)
    {
        _sqlitePath = sqlitePath; _postgresConnectionString = postgresConnectionString; _configuredIdentity = configuredIdentity;
    }

    internal static LegacyGuildSourceFence ForSqlite(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new LegacyMigrationException("MissingSqlitePath", "A SQLite path is required.");
        string path = Path.GetFullPath(databasePath);
        return new LegacyGuildSourceFence(path, null, SourceIdentity.ForSqlitePath(path));
    }

    internal static LegacyGuildSourceFence ForPostgres(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) throw new LegacyMigrationException("MissingPostgresConnection", "A PostgreSQL connection string is required.");
        try { return new LegacyGuildSourceFence(string.Empty, connectionString, SourceIdentity.ForPostgresConfig(new NpgsqlConnectionStringBuilder(connectionString))); }
        catch (ArgumentException e) { throw new LegacyMigrationException("InvalidPostgresConnection", "The PostgreSQL legacy source configuration is invalid.", e); }
    }

    internal async Task FreezeAsync(LegacyGuildSourceFenceContext context, CancellationToken cancellationToken)
    {
        context.Validate();
        if (_postgresConnectionString is null) await FreezeSqliteAsync(context.Owner, cancellationToken);
        else await FreezePostgresAsync(context.Owner, cancellationToken);
        await VerifyFreshReviewAsync(context, cancellationToken);
        if (!await ProbeFrozenAsync(cancellationToken)) throw new LegacyMigrationException("LegacyGuildWriteFenceMissing", "The guild source did not reject all write probes.");
    }

    internal async Task UnfreezeAsync(LegacyGuildSourceFenceContext context, CancellationToken cancellationToken)
    {
        context.Validate();
        if (_postgresConnectionString is null) await UnfreezeSqliteAsync(context.Owner, cancellationToken);
        else await UnfreezePostgresAsync(context.Owner, cancellationToken);
        // This makes an unknown COMMIT result converge only on Legacy/null
        // metadata with no residual guild trigger or function.
        LegacyGuildSourceFenceStatus status = await GetStatusAsync(context, cancellationToken);
        if (status.State != "Legacy" || status.Owner is not null || status.TriggerDefinitionMatches)
            throw new LegacyMigrationException("LegacyGuildWriteFenceStillActive", "The guild fence did not converge to legacy metadata.");
        if (!await ProbeWritableAsync(cancellationToken)) throw new LegacyMigrationException("LegacyGuildWriteFenceStillActive", "The guild source did not accept the rollback write probe.");
    }

    internal async Task<LegacyGuildSourceFenceStatus> GetStatusAsync(LegacyGuildSourceFenceContext context, CancellationToken cancellationToken)
    {
        context.Validate();
        LegacyGuildSourceFenceStatus status = _postgresConnectionString is null
            ? await ReadSqliteStatusValidatedAsync(context.Owner, cancellationToken)
            : await ReadPostgresStatusValidatedAsync(context.Owner, cancellationToken);
        await VerifyFreshReviewAsync(context, cancellationToken);
        if (status.State == "Legacy" && (status.Owner is not null || status.TriggerDefinitionMatches || await FenceObjectsExistAsync(cancellationToken)))
            throw new LegacyMigrationException("LegacyGuildWriteFenceMismatch", "The guild source has residual or foreign fence objects.");
        if (status.State == "Frozen" && !status.IsOwnedFrozen)
            throw new LegacyMigrationException("LegacyGuildWriteFenceMismatch", "The guild fence does not exactly match the reviewed owner.");
        return status;
    }

    /// <summary>DDL-free validation for a source that should still be writable.</summary>
    internal async Task VerifyUnfencedWritableAsync(LegacyGuildSourceFenceContext context, CancellationToken cancellationToken)
    {
        context.Validate();
        LegacyGuildSourceFenceStatus status = _postgresConnectionString is null
            ? await ReadSqliteStatusValidatedAsync(context.Owner, cancellationToken)
            : await ReadPostgresStatusValidatedAsync(context.Owner, cancellationToken);
        await VerifyFreshReviewAsync(context, cancellationToken);
        if (status.State != "Legacy" || status.Owner is not null || status.TriggerDefinitionMatches || await FenceObjectsExistAsync(cancellationToken) || !await ProbeWritableAsync(cancellationToken))
            throw new LegacyMigrationException("LegacyGuildWriteFenceMismatch", "The guild source is not an unfenced writable source.");
    }

    private async Task FreezeSqliteAsync(LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        await using SqliteConnection c = OpenSqlite(); await c.OpenAsync(ct);
        await using SqliteTransaction tx = c.BeginTransaction(deferred: false);
        EnsureSqliteIdentity(owner); await RequireSqliteParentAsync(c, tx, owner.ParentOwner, ct);
        IReadOnlyList<string> relations = await SqliteGuildRelationsAsync(c, tx, ct);
        if (!await ValidateExistingSqliteGuildMetadataAsync(c, tx, ct)) await ExecAsync(c, tx, LegacyWriteFenceSql.SqliteCreateGuildMetadataTable, ct);
        LegacyGuildSourceFenceStatus status = await ReadSqliteStatusAsync(c, tx, owner, ct);
        if (status.State == "Frozen")
        {
            if (!status.IsOwnedFrozen || !status.TriggerDefinitionMatches) throw new LegacyMigrationException("LegacyGuildWriteFenceOwned", "The guild source is frozen by another or inconsistent owner.");
            await tx.CommitAsync(ct); return;
        }
        if (status.State != "Legacy" || status.Owner is not null || await SqliteObjectsExistAsync(c, tx, ct))
            throw new LegacyMigrationException("LegacyGuildWriteFenceMismatch", "The guild metadata state is inconsistent.");
        foreach (string relation in relations) await CreateSqliteTriggersAsync(c, tx, relation, ct);
        LegacyGuildSourceFenceTestHooks.ThrowIfRequested("before-freeze-owner");
        await WriteSqliteOwnerAsync(c, tx, owner, ct); await tx.CommitAsync(ct);
        LegacyGuildSourceFenceTestHooks.ThrowIfRequested("after-freeze-commit");
    }

    private async Task UnfreezeSqliteAsync(LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        await using SqliteConnection c = OpenSqlite(); await c.OpenAsync(ct);
        await using SqliteTransaction tx = c.BeginTransaction(deferred: false);
        EnsureSqliteIdentity(owner); await RequireSqliteParentAsync(c, tx, owner.ParentOwner, ct);
        await ValidateExistingSqliteGuildMetadataAsync(c, tx, ct);
        LegacyGuildSourceFenceStatus status = await ReadSqliteStatusAsync(c, tx, owner, ct);
        if (status.State == "Legacy" && status.Owner is null && !await SqliteObjectsExistAsync(c, tx, ct)) { await tx.CommitAsync(ct); return; }
        if (!status.IsOwnedFrozen || !status.TriggerDefinitionMatches) throw new LegacyMigrationException("RollbackDenied", "The guild fence is not exactly owned by this operation.");
        foreach (string name in TriggerNames()) await ExecAsync(c, tx, $"DROP TRIGGER IF EXISTS {name};", ct);
        await ClearSqliteOwnerAsync(c, tx, ct); await tx.CommitAsync(ct);
        LegacyGuildSourceFenceTestHooks.ThrowIfRequested("after-unfreeze-commit");
    }

    private async Task FreezePostgresAsync(LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_postgresConnectionString); await c.OpenAsync(ct);
        await using NpgsqlTransaction tx = await c.BeginTransactionAsync(ct);
        PgSource source = await LockPostgresSourceAsync(c, tx, owner, ct);
        await RequirePostgresParentAsync(c, tx, source, owner.ParentOwner, ct);
        if (!await ValidateExistingPgGuildMetadataAsync(c, tx, source, lockOwnerRow: true, ct)) await ExecAsync(c, tx, LegacyWriteFenceSql.PostgresCreateGuildMetadataTableFor(source.GuildMetadata), ct);
        LegacyGuildSourceFenceStatus status = await ReadPostgresStatusAsync(c, tx, source, owner, ct);
        if (status.State == "Frozen")
        {
            if (!status.IsOwnedFrozen || !status.TriggerDefinitionMatches) throw new LegacyMigrationException("LegacyGuildWriteFenceOwned", "The guild source is frozen by another or inconsistent owner.");
            await tx.CommitAsync(ct); return;
        }
        if (status.State != "Legacy" || status.Owner is not null || await PgObjectsExistAsync(c, tx, source, ct))
            throw new LegacyMigrationException("LegacyGuildWriteFenceMismatch", "The guild metadata state is inconsistent.");
        await CreatePgFunctionAsync(c, tx, source, ct);
        foreach (PgRelation relation in source.Guilds) await CreatePgTriggerAsync(c, tx, relation, source, ct);
        LegacyGuildSourceFenceTestHooks.ThrowIfRequested("before-freeze-owner");
        await WritePgOwnerAsync(c, tx, source, owner, ct); await tx.CommitAsync(ct);
        LegacyGuildSourceFenceTestHooks.ThrowIfRequested("after-freeze-commit");
    }

    private async Task UnfreezePostgresAsync(LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_postgresConnectionString); await c.OpenAsync(ct);
        await using NpgsqlTransaction tx = await c.BeginTransactionAsync(ct);
        PgSource source = await LockPostgresSourceAsync(c, tx, owner, ct);
        await RequirePostgresParentAsync(c, tx, source, owner.ParentOwner, ct);
        await ValidateExistingPgGuildMetadataAsync(c, tx, source, lockOwnerRow: true, ct);
        LegacyGuildSourceFenceStatus status = await ReadPostgresStatusAsync(c, tx, source, owner, ct);
        if (status.State == "Legacy" && status.Owner is null && !await PgObjectsExistAsync(c, tx, source, ct)) { await tx.CommitAsync(ct); return; }
        if (!status.IsOwnedFrozen || !status.TriggerDefinitionMatches) throw new LegacyMigrationException("RollbackDenied", "The guild fence is not exactly owned by this operation.");
        foreach (PgRelation relation in source.Guilds) await ExecAsync(c, tx, $"DROP TRIGGER IF EXISTS {TriggerName(relation.Name)} ON {relation.Qualified};", ct);
        await ExecAsync(c, tx, $"DROP FUNCTION IF EXISTS {GuildFunction(source)}();", ct);
        await ClearPgOwnerAsync(c, tx, source, ct); await tx.CommitAsync(ct);
        LegacyGuildSourceFenceTestHooks.ThrowIfRequested("after-unfreeze-commit");
    }

    private async Task VerifyFreshReviewAsync(LegacyGuildSourceFenceContext context, CancellationToken ct)
    {
        LegacyGuildSourceSnapshot snapshot = await context.Reader.ReadAsync(context.Limits, ct);
        LegacyGuildInspectionReport report = LegacyGuildManifestBuilder.Build(snapshot);
        if (!Same(context.Owner.ParentOwner.SourceIdentitySha256, snapshot.SourceIdentitySha256) || !Same(context.Owner.GuildManifestSha256, report.SourceManifestSha256))
            throw new LegacyMigrationException("ReviewedGuildPlanMismatch", "The guild source changed from its reviewed manifest.");
    }

    private async Task<LegacyGuildSourceFenceStatus> ReadSqliteStatusAsync(LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        await using SqliteConnection c = OpenSqlite(); await c.OpenAsync(ct); await using SqliteTransaction tx = c.BeginTransaction();
        EnsureSqliteIdentity(owner); return await ReadSqliteStatusAsync(c, tx, owner, ct);
    }

    private async Task<LegacyGuildSourceFenceStatus> ReadSqliteStatusValidatedAsync(LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        await using SqliteConnection c = OpenSqlite(); await c.OpenAsync(ct); await using SqliteTransaction tx = c.BeginTransaction();
        EnsureSqliteIdentity(owner); await ValidateExistingSqliteGuildMetadataAsync(c, tx, ct); return await ReadSqliteStatusAsync(c, tx, owner, ct);
    }

    private static async Task<LegacyGuildSourceFenceStatus> ReadSqliteStatusAsync(SqliteConnection c, SqliteTransaction tx, LegacyGuildSourceFenceOwner expected, CancellationToken ct)
    {
        if (!await SqliteTableAsync(c, tx, Metadata, ct)) return new("Legacy", null, false, false);
        await using var cmd = new SqliteCommand($"SELECT state,guild_operation_id,guild_plan_sha256,parent_operation_id,parent_cutover_plan_sha256,parent_logical_id,parent_source_identity_sha256,parent_source_manifest_sha256,parent_source_plan_sha256,guild_manifest_sha256 FROM {Metadata} WHERE id=1;", c, tx);
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return new("Legacy", null, false, false);
        LegacyGuildSourceFenceOwner? owner = ReadSqliteOwner(r); string state = r.GetString(0);
        bool triggers = state == "Frozen" && await SqliteDefinitionsMatchAsync(c, tx, ct); return new(state, owner, triggers, state == "Frozen" && owner == expected && triggers);
    }

    private async Task<LegacyGuildSourceFenceStatus> ReadPostgresStatusAsync(LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_postgresConnectionString); await c.OpenAsync(ct); await using NpgsqlTransaction tx = await c.BeginTransactionAsync(ct);
        PgSource source = await ResolvePgSourceAsync(c, tx, ct); await EnsurePgIdentityAsync(c, tx, source, owner, ct);
        return await ReadPostgresStatusAsync(c, tx, source, owner, ct);
    }

    private async Task<LegacyGuildSourceFenceStatus> ReadPostgresStatusValidatedAsync(LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_postgresConnectionString); await c.OpenAsync(ct); await using NpgsqlTransaction tx = await c.BeginTransactionAsync(ct);
        PgSource source = await ResolvePgSourceAsync(c, tx, ct); await EnsurePgIdentityAsync(c, tx, source, owner, ct);
        await ValidateExistingPgGuildMetadataAsync(c, tx, source, lockOwnerRow: false, ct); return await ReadPostgresStatusAsync(c, tx, source, owner, ct);
    }

    private static async Task<LegacyGuildSourceFenceStatus> ReadPostgresStatusAsync(NpgsqlConnection c, NpgsqlTransaction tx, PgSource source, LegacyGuildSourceFenceOwner expected, CancellationToken ct)
    {
        if (!await PgTableAsync(c, tx, source.GuildMetadata, ct)) return new("Legacy", null, false, false);
        await using var cmd = new NpgsqlCommand($"SELECT state,guild_operation_id,guild_plan_sha256,parent_operation_id,parent_cutover_plan_sha256,parent_logical_id,parent_source_identity_sha256,parent_source_manifest_sha256,parent_source_plan_sha256,guild_manifest_sha256 FROM {source.GuildMetadata} WHERE id=1;", c, tx);
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return new("Legacy", null, false, false);
        LegacyGuildSourceFenceOwner? owner = ReadPgOwner(r); string state = r.GetString(0); await r.DisposeAsync();
        bool triggers = state == "Frozen" && await PgDefinitionsMatchAsync(c, tx, source, ct); return new(state, owner, triggers, state == "Frozen" && owner == expected && triggers);
    }

    private async Task<PgSource> LockPostgresSourceAsync(NpgsqlConnection c, NpgsqlTransaction tx, LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        PgSource first = await ResolvePgSourceAsync(c, tx, ct);
        await ExecAsync(c, tx, $"LOCK TABLE {first.Player.Qualified} IN ACCESS EXCLUSIVE MODE;", ct);
        foreach (PgRelation relation in first.Guilds) await ExecAsync(c, tx, $"LOCK TABLE {relation.Qualified} IN ACCESS EXCLUSIVE MODE;", ct);
        PgSource locked = await ResolvePgSourceAsync(c, tx, ct);
        if (first.Player != locked.Player || !first.Guilds.SequenceEqual(locked.Guilds)) throw new LegacyMigrationException("SourceIdentityConflict", "The guild relations changed while acquiring the fence lock.");
        await EnsurePgIdentityAsync(c, tx, locked, owner, ct); return locked;
    }

    private static async Task<PgSource> ResolvePgSourceAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct)
    {
        PgRelation player = await ResolvePgRelationAsync(c, tx, "player_progress", required: true, ct) ?? throw new LegacyMigrationException("LegacySourceUnavailable", "The PostgreSQL player source relation is unavailable.");
        var guilds = new List<PgRelation>();
        foreach (string name in Relations)
        {
            PgRelation? relation = await ResolvePgRelationAsync(c, tx, name, required: false, ct);
            if (relation is not null)
            {
                if (!Same(player.Schema, relation.Schema)) LegacyGuildLayoutPlanner.Reject();
                guilds.Add(relation);
            }
        }
        return new PgSource(player, guilds);
    }

    private static async Task<PgRelation?> ResolvePgRelationAsync(NpgsqlConnection c, NpgsqlTransaction tx, string name, bool required, CancellationToken ct)
    {
        const string sql = "SELECT item.oid,namespace.nspname,item.relname,item.relkind,item.relpersistence FROM pg_catalog.pg_class item JOIN pg_catalog.pg_namespace namespace ON namespace.oid=item.relnamespace WHERE item.oid=pg_catalog.to_regclass(@name);";
        await using var cmd = new NpgsqlCommand(sql, c, tx); cmd.Parameters.AddWithValue("name", name); await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return required ? throw new LegacyMigrationException("LegacySourceUnavailable", "The PostgreSQL source relation is unavailable.") : null;
        char kind = r.GetChar(3), persistence = r.GetChar(4); string schema = r.GetString(1);
        if (kind is not ('r' or 'p') || persistence == 't' || schema.StartsWith("pg_temp_", StringComparison.Ordinal)) throw new LegacyMigrationException("SourceIdentityConflict", "The source relation resolved through an unsafe search path.");
        return new PgRelation(r.GetFieldValue<uint>(0), schema, r.GetString(2));
    }

    private async Task EnsurePgIdentityAsync(NpgsqlConnection c, NpgsqlTransaction tx, PgSource source, LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT current_user;", c, tx); string user = (string)(await cmd.ExecuteScalarAsync(ct))!;
        if (!Same(owner.ParentOwner.SourceIdentitySha256, SourceIdentity.ForPostgresResolved(_configuredIdentity, user, source.Player.Schema)))
            throw new LegacyMigrationException("SourceIdentityConflict", "The PostgreSQL source does not match the reviewed parent owner.");
    }

    private static async Task RequireSqliteParentAsync(SqliteConnection c, SqliteTransaction tx, LegacySourceFenceOwner parent, CancellationToken ct)
    {
        if (!await SqliteTableAsync(c, tx, ParentMetadata, ct)) throw new LegacyMigrationException("ParentFenceRequired", "The player source is not frozen by the required owner.");
        await using var cmd = new SqliteCommand($"SELECT state,operation_id,cutover_plan_sha256,logical_id,source_identity_sha256,source_manifest_sha256,source_plan_sha256 FROM {ParentMetadata} WHERE id=1;", c, tx);
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.GetString(0) != "Frozen" || ReadParentSqlite(r) != parent) throw new LegacyMigrationException("ParentFenceRequired", "The player source is not frozen by the required owner.");
    }

    private static async Task RequirePostgresParentAsync(NpgsqlConnection c, NpgsqlTransaction tx, PgSource source, LegacySourceFenceOwner parent, CancellationToken ct)
    {
        if (!await PgTableAsync(c, tx, source.ParentMetadata, ct)) throw new LegacyMigrationException("ParentFenceRequired", "The player source is not frozen by the required owner.");
        await using var cmd = new NpgsqlCommand($"SELECT state,operation_id,cutover_plan_sha256,logical_id,source_identity_sha256,source_manifest_sha256,source_plan_sha256 FROM {source.ParentMetadata} WHERE id=1 FOR UPDATE;", c, tx);
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.GetString(0) != "Frozen" || ReadParentPg(r) != parent) throw new LegacyMigrationException("ParentFenceRequired", "The player source is not frozen by the required owner.");
    }

    private static async Task<bool> ValidateExistingSqliteGuildMetadataAsync(SqliteConnection c, SqliteTransaction tx, CancellationToken ct)
    {
        if (!await SqliteTableAsync(c, tx, Metadata, ct)) return false;
        await using (var definition = new SqliteCommand("SELECT sql FROM sqlite_master WHERE type='table' AND name=@name;", c, tx))
        {
            definition.Parameters.AddWithValue("@name", Metadata); string? sql = (string?)await definition.ExecuteScalarAsync(ct);
            if (sql is null || !SameSqliteMetadataDefinition(sql, LegacyWriteFenceSql.SqliteGuildMetadataStoredDefinition)) MetadataMismatch();
        }
        await using var count = new SqliteCommand($"SELECT COUNT(*),SUM(CASE WHEN id=1 THEN 1 ELSE 0 END) FROM {Metadata};", c, tx);
        await using SqliteDataReader row = await count.ExecuteReaderAsync(ct); if (!await row.ReadAsync(ct) || row.GetInt64(0) != 1 || row.IsDBNull(1) || row.GetInt64(1) != 1) MetadataMismatch();
        return true;
    }

    private static async Task<bool> ValidateExistingPgGuildMetadataAsync(NpgsqlConnection c, NpgsqlTransaction tx, PgSource source, bool lockOwnerRow, CancellationToken ct)
    {
        if (!await PgTableAsync(c, tx, source.GuildMetadata, ct)) return false;
        string[] names = ["id", "state", "frozen_at_utc", "guild_operation_id", "guild_plan_sha256", "parent_operation_id", "parent_cutover_plan_sha256", "parent_logical_id", "parent_source_identity_sha256", "parent_source_manifest_sha256", "parent_source_plan_sha256", "guild_manifest_sha256"];
        string[] types = ["smallint", "text", "timestamp with time zone", "uuid", "text", "uuid", "text", "text", "text", "text", "text", "text"];
        await using (var relation = new NpgsqlCommand("SELECT relkind,relpersistence,relispartition FROM pg_catalog.pg_class WHERE oid=pg_catalog.to_regclass(@table);", c, tx))
        {
            relation.Parameters.AddWithValue("table", source.GuildMetadata); await using NpgsqlDataReader row = await relation.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct) || row.GetChar(0) != 'r' || row.GetChar(1) != 'p' || row.GetBoolean(2)) MetadataMismatch();
        }
        await using (var columns = new NpgsqlCommand("SELECT a.attnum,a.attname,pg_catalog.format_type(a.atttypid,a.atttypmod),a.attnotnull,a.atthasdef,a.attgenerated,a.attidentity FROM pg_catalog.pg_attribute a WHERE a.attrelid=pg_catalog.to_regclass(@table) AND a.attnum>0 AND NOT a.attisdropped ORDER BY a.attnum;", c, tx))
        {
            columns.Parameters.AddWithValue("table", source.GuildMetadata); await using NpgsqlDataReader rows = await columns.ExecuteReaderAsync(ct); int index = 0;
            while (await rows.ReadAsync(ct))
            {
                if (index >= names.Length || rows.GetInt16(0) != index + 1 || rows.GetString(1) != names[index] || !Same(rows.GetString(2), types[index]) || rows.GetBoolean(3) != (index is 0 or 1) || rows.GetBoolean(4) || rows.GetChar(5) != '\0' || rows.GetChar(6) != '\0') MetadataMismatch();
                index++;
            }
            if (index != names.Length) MetadataMismatch();
        }
        var constraints = new List<string>();
        await using (var command = new NpgsqlCommand("SELECT c.contype::text,pg_catalog.pg_get_constraintdef(c.oid,false),c.convalidated,c.condeferrable,c.condeferred FROM pg_catalog.pg_constraint c WHERE c.conrelid=pg_catalog.to_regclass(@table);", c, tx))
        {
            command.Parameters.AddWithValue("table", source.GuildMetadata); await using NpgsqlDataReader rows = await command.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
            {
                if (!rows.GetBoolean(2) || rows.GetBoolean(3) || rows.GetBoolean(4)) MetadataMismatch();
                constraints.Add(rows.GetString(0) + "|" + rows.GetString(1));
            }
        }
        string[] expected = ["p|PRIMARY KEY (id)", "c|CHECK ((id = 1))", "c|CHECK ((state = ANY (ARRAY['Legacy'::text, 'Frozen'::text])))"];
        if (!constraints.OrderBy(static value => value, StringComparer.Ordinal).SequenceEqual(expected.OrderBy(static value => value, StringComparer.Ordinal), StringComparer.Ordinal)) MetadataMismatch();
        await using (var count = new NpgsqlCommand($"SELECT COUNT(*) FROM {source.GuildMetadata};", c, tx)) if (Convert.ToInt64(await count.ExecuteScalarAsync(ct)) != 1) MetadataMismatch();
        await using (var owner = new NpgsqlCommand($"SELECT id FROM {source.GuildMetadata} WHERE id=1" + (lockOwnerRow ? " FOR UPDATE;" : ";"), c, tx)) if ((short?)await owner.ExecuteScalarAsync(ct) != 1) MetadataMismatch();
        return true;
    }

    private static void MetadataMismatch() => throw new LegacyMigrationException("LegacyGuildWriteFenceMismatch", "The existing guild fence metadata has an unsupported shape or cardinality.");

    private static async Task<IReadOnlyList<string>> SqliteGuildRelationsAsync(SqliteConnection c, SqliteTransaction tx, CancellationToken ct)
    {
        var result = new List<string>(); foreach (string relation in Relations) if (await SqliteTableAsync(c, tx, relation, ct)) result.Add(relation); return result;
    }

    private static async Task CreateSqliteTriggersAsync(SqliteConnection c, SqliteTransaction tx, string relation, CancellationToken ct)
    {
        foreach (string operation in new[] { "insert", "update", "delete" })
        {
            string name = TriggerName(relation, operation);
            await ExecAsync(c, tx, $"CREATE TRIGGER {name} BEFORE {operation.ToUpperInvariant()} ON {relation} WHEN (SELECT state FROM {Metadata} WHERE id=1)='Frozen' BEGIN SELECT RAISE(ABORT, '{FrozenMessage}'); END;", ct);
        }
    }

    private static async Task CreatePgFunctionAsync(NpgsqlConnection c, NpgsqlTransaction tx, PgSource source, CancellationToken ct) =>
        await ExecAsync(c, tx, $"CREATE OR REPLACE FUNCTION {GuildFunction(source)}() RETURNS trigger LANGUAGE plpgsql AS $f$ {PgFunctionBody(source)} $f$;", ct);

    private static string PgFunctionBody(PgSource source) => $"BEGIN IF (SELECT state FROM {source.GuildMetadata} WHERE id=1)='Frozen' THEN RAISE EXCEPTION '{FrozenMessage}' USING ERRCODE='55000'; END IF; RETURN CASE WHEN TG_OP='DELETE' THEN OLD ELSE NEW END; END;";

    private static async Task CreatePgTriggerAsync(NpgsqlConnection c, NpgsqlTransaction tx, PgRelation relation, PgSource source, CancellationToken ct) =>
        await ExecAsync(c, tx, $"CREATE TRIGGER {TriggerName(relation.Name)} BEFORE INSERT OR UPDATE OR DELETE ON {relation.Qualified} FOR EACH ROW EXECUTE FUNCTION {GuildFunction(source)}();", ct);

    private static async Task WriteSqliteOwnerAsync(SqliteConnection c, SqliteTransaction tx, LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        const string sql = "INSERT INTO legacy_guild_cutover(id,state,frozen_at_utc,guild_operation_id,guild_plan_sha256,parent_operation_id,parent_cutover_plan_sha256,parent_logical_id,parent_source_identity_sha256,parent_source_manifest_sha256,parent_source_plan_sha256,guild_manifest_sha256) VALUES(1,'Frozen',strftime('%Y-%m-%dT%H:%M:%fZ','now'),@go,@gp,@po,@pc,@pl,@pi,@pm,@pp,@gm) ON CONFLICT(id) DO UPDATE SET state='Frozen',frozen_at_utc=excluded.frozen_at_utc,guild_operation_id=excluded.guild_operation_id,guild_plan_sha256=excluded.guild_plan_sha256,parent_operation_id=excluded.parent_operation_id,parent_cutover_plan_sha256=excluded.parent_cutover_plan_sha256,parent_logical_id=excluded.parent_logical_id,parent_source_identity_sha256=excluded.parent_source_identity_sha256,parent_source_manifest_sha256=excluded.parent_source_manifest_sha256,parent_source_plan_sha256=excluded.parent_source_plan_sha256,guild_manifest_sha256=excluded.guild_manifest_sha256 WHERE legacy_guild_cutover.state='Legacy' AND legacy_guild_cutover.guild_operation_id IS NULL AND legacy_guild_cutover.guild_plan_sha256 IS NULL AND legacy_guild_cutover.parent_operation_id IS NULL AND legacy_guild_cutover.parent_cutover_plan_sha256 IS NULL AND legacy_guild_cutover.parent_logical_id IS NULL AND legacy_guild_cutover.parent_source_identity_sha256 IS NULL AND legacy_guild_cutover.parent_source_manifest_sha256 IS NULL AND legacy_guild_cutover.parent_source_plan_sha256 IS NULL AND legacy_guild_cutover.guild_manifest_sha256 IS NULL;";
        await using var cmd = new SqliteCommand(sql, c, tx); AddOwner(cmd, owner); if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new LegacyMigrationException("LegacyGuildWriteFenceOwned", "The guild metadata row changed during installation.");
    }

    private static async Task WritePgOwnerAsync(NpgsqlConnection c, NpgsqlTransaction tx, PgSource source, LegacyGuildSourceFenceOwner owner, CancellationToken ct)
    {
        string sql = $"INSERT INTO {source.GuildMetadata}(id,state,frozen_at_utc,guild_operation_id,guild_plan_sha256,parent_operation_id,parent_cutover_plan_sha256,parent_logical_id,parent_source_identity_sha256,parent_source_manifest_sha256,parent_source_plan_sha256,guild_manifest_sha256) VALUES(1,'Frozen',pg_catalog.clock_timestamp(),@go,@gp,@po,@pc,@pl,@pi,@pm,@pp,@gm) ON CONFLICT(id) DO UPDATE SET state='Frozen',frozen_at_utc=EXCLUDED.frozen_at_utc,guild_operation_id=EXCLUDED.guild_operation_id,guild_plan_sha256=EXCLUDED.guild_plan_sha256,parent_operation_id=EXCLUDED.parent_operation_id,parent_cutover_plan_sha256=EXCLUDED.parent_cutover_plan_sha256,parent_logical_id=EXCLUDED.parent_logical_id,parent_source_identity_sha256=EXCLUDED.parent_source_identity_sha256,parent_source_manifest_sha256=EXCLUDED.parent_source_manifest_sha256,parent_source_plan_sha256=EXCLUDED.parent_source_plan_sha256,guild_manifest_sha256=EXCLUDED.guild_manifest_sha256 WHERE {source.GuildMetadata}.state='Legacy' AND {source.GuildMetadata}.guild_operation_id IS NULL AND {source.GuildMetadata}.guild_plan_sha256 IS NULL AND {source.GuildMetadata}.parent_operation_id IS NULL AND {source.GuildMetadata}.parent_cutover_plan_sha256 IS NULL AND {source.GuildMetadata}.parent_logical_id IS NULL AND {source.GuildMetadata}.parent_source_identity_sha256 IS NULL AND {source.GuildMetadata}.parent_source_manifest_sha256 IS NULL AND {source.GuildMetadata}.parent_source_plan_sha256 IS NULL AND {source.GuildMetadata}.guild_manifest_sha256 IS NULL;";
        await using var cmd = new NpgsqlCommand(sql, c, tx); AddOwner(cmd, owner); if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new LegacyMigrationException("LegacyGuildWriteFenceOwned", "The guild metadata row changed during installation.");
    }

    private static async Task ClearSqliteOwnerAsync(SqliteConnection c, SqliteTransaction tx, CancellationToken ct) => await ExecAsync(c, tx, $"UPDATE {Metadata} SET state='Legacy',frozen_at_utc=NULL,guild_operation_id=NULL,guild_plan_sha256=NULL,parent_operation_id=NULL,parent_cutover_plan_sha256=NULL,parent_logical_id=NULL,parent_source_identity_sha256=NULL,parent_source_manifest_sha256=NULL,parent_source_plan_sha256=NULL,guild_manifest_sha256=NULL WHERE id=1;", ct);
    private static async Task ClearPgOwnerAsync(NpgsqlConnection c, NpgsqlTransaction tx, PgSource source, CancellationToken ct) => await ExecAsync(c, tx, $"UPDATE {source.GuildMetadata} SET state='Legacy',frozen_at_utc=NULL,guild_operation_id=NULL,guild_plan_sha256=NULL,parent_operation_id=NULL,parent_cutover_plan_sha256=NULL,parent_logical_id=NULL,parent_source_identity_sha256=NULL,parent_source_manifest_sha256=NULL,parent_source_plan_sha256=NULL,guild_manifest_sha256=NULL WHERE id=1;", ct);

    private async Task<bool> FenceObjectsExistAsync(CancellationToken ct)
    {
        if (_postgresConnectionString is null) { await using SqliteConnection c = OpenSqlite(); await c.OpenAsync(ct); await using SqliteTransaction tx = c.BeginTransaction(); return await SqliteObjectsExistAsync(c, tx, ct); }
        await using var postgres = new NpgsqlConnection(_postgresConnectionString); await postgres.OpenAsync(ct); await using NpgsqlTransaction postgresTransaction = await postgres.BeginTransactionAsync(ct); return await PgObjectsExistAsync(postgres, postgresTransaction, await ResolvePgSourceAsync(postgres, postgresTransaction, ct), ct);
    }

    private async Task<bool> ProbeFrozenAsync(CancellationToken ct)
    {
        try { return _postgresConnectionString is null ? await ProbeSqliteAsync(true, ct) : await ProbePgAsync(true, ct); }
        catch (Exception e) when (e is SqliteException or PostgresException) { return false; }
    }
    private async Task<bool> ProbeWritableAsync(CancellationToken ct)
    {
        try { return _postgresConnectionString is null ? await ProbeSqliteAsync(false, ct) : await ProbePgAsync(false, ct); }
        catch (Exception e) when (e is SqliteException or PostgresException) { return false; }
    }

    private async Task<bool> ProbeSqliteAsync(bool frozen, CancellationToken ct)
    {
        await using SqliteConnection c = OpenSqlite(); await c.OpenAsync(ct); await using SqliteTransaction tx = c.BeginTransaction(deferred: false);
        IReadOnlyList<string> relations = await SqliteGuildRelationsAsync(c, tx, ct);
        if (frozen)
        {
            foreach (string relation in relations) try { await ExecAsync(c, tx, SqliteProbe(relation, "INSERT"), ct); return false; } catch (SqliteException) { }
        }
        else
        {
            bool related = relations.Contains("guild_progress", StringComparer.Ordinal) && relations.Contains("guild_membership", StringComparer.Ordinal);
            if (related)
            {
                await ExecAsync(c, tx, SqliteProbe("guild_progress", "INSERT"), ct);
                foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" }) await ExecAsync(c, tx, SqliteProbe("guild_membership", operation), ct);
                foreach (string operation in new[] { "UPDATE", "DELETE" }) await ExecAsync(c, tx, SqliteProbe("guild_progress", operation), ct);
            }
            foreach (string relation in relations.Where(relation => !related || (relation != "guild_progress" && relation != "guild_membership"))) foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" }) await ExecAsync(c, tx, SqliteProbe(relation, operation), ct);
        }
        await tx.RollbackAsync(ct); return true;
    }

    private async Task<bool> ProbePgAsync(bool frozen, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_postgresConnectionString); await c.OpenAsync(ct); await using NpgsqlTransaction tx = await c.BeginTransactionAsync(ct);
        PgSource source = await ResolvePgSourceAsync(c, tx, ct);
        if (frozen)
        {
            foreach (PgRelation relation in source.Guilds) try { await ExecAsync(c, tx, PgProbe(relation.Qualified, relation.Name, "INSERT"), ct); return false; } catch (PostgresException) { }
        }
        else
        {
            PgRelation? guild = source.Guilds.SingleOrDefault(value => value.Name == "guild_progress");
            PgRelation? membership = source.Guilds.SingleOrDefault(value => value.Name == "guild_membership");
            bool related = guild is not null && membership is not null;
            if (related)
            {
                await ExecAsync(c, tx, PgProbe(guild!.Qualified, guild.Name, "INSERT"), ct);
                foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" }) await ExecAsync(c, tx, PgProbe(membership!.Qualified, membership.Name, operation), ct);
                foreach (string operation in new[] { "UPDATE", "DELETE" }) await ExecAsync(c, tx, PgProbe(guild.Qualified, guild.Name, operation), ct);
            }
            foreach (PgRelation relation in source.Guilds.Where(relation => !related || (relation.Name != "guild_progress" && relation.Name != "guild_membership"))) foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" }) await ExecAsync(c, tx, PgProbe(relation.Qualified, relation.Name, operation), ct);
        }
        await tx.RollbackAsync(ct); return true;
    }

    private static string SqliteProbe(string relation, string op) => Probe(relation, relation, op, "'probe'");
    private static string PgProbe(string qualified, string relation, string op) => Probe(qualified, relation, op, "pg_catalog.clock_timestamp()");
    private static string Probe(string qualified, string relation, string op, string timestamp) => (relation, op) switch
    {
        ("guild_progress", "INSERT") => $"INSERT INTO {qualified}(guild_id,revision,payload,updated_at_utc) VALUES('__guild_fence_probe__',1,'{{}}',{timestamp});",
        ("guild_progress", "UPDATE") => $"UPDATE {qualified} SET revision=revision WHERE guild_id='__guild_fence_probe__';",
        ("guild_progress", "DELETE") => $"DELETE FROM {qualified} WHERE guild_id='__guild_fence_probe__';",
        ("guild_registry", "INSERT") => $"INSERT INTO {qualified}(id,revision,payload,updated_at_utc) VALUES(-9223372036854775807,1,'{{}}',{timestamp});",
        ("guild_registry", "UPDATE") => $"UPDATE {qualified} SET revision=revision WHERE id=-9223372036854775807;",
        ("guild_registry", "DELETE") => $"DELETE FROM {qualified} WHERE id=-9223372036854775807;",
        ("guild_membership", "INSERT") => $"INSERT INTO {qualified}(user_id,guild_id) VALUES('__guild_fence_probe_user__','__guild_fence_probe__');",
        ("guild_membership", "UPDATE") => $"UPDATE {qualified} SET guild_id=guild_id WHERE user_id='__guild_fence_probe_user__';",
        _ => $"DELETE FROM {qualified} WHERE user_id='__guild_fence_probe_user__';",
    };

    private static async Task<bool> SqliteDefinitionsMatchAsync(SqliteConnection c, SqliteTransaction tx, CancellationToken ct)
    {
        IReadOnlyList<string> relations = await SqliteGuildRelationsAsync(c, tx, ct);
        foreach (string relation in relations) foreach (string op in new[] { "insert", "update", "delete" })
        {
            string name = TriggerName(relation, op); await using var cmd = new SqliteCommand("SELECT sql FROM sqlite_master WHERE type='trigger' AND name=@n AND tbl_name=@t;", c, tx); cmd.Parameters.AddWithValue("@n", name); cmd.Parameters.AddWithValue("@t", relation);
            string? sql = (string?)await cmd.ExecuteScalarAsync(ct); if (sql is null || !SameSql(sql, $"CREATE TRIGGER {name} BEFORE {op.ToUpperInvariant()} ON {relation} WHEN (SELECT state FROM {Metadata} WHERE id=1)='Frozen' BEGIN SELECT RAISE(ABORT, '{FrozenMessage}'); END")) return false;
        }
        await using var excess = new SqliteCommand("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'legacy_guild_%_frozen_%';", c, tx);
        if (Convert.ToInt32(await excess.ExecuteScalarAsync(ct)) != relations.Count * 3) return false;
        return true;
    }

    private static async Task<bool> PgDefinitionsMatchAsync(NpgsqlConnection c, NpgsqlTransaction tx, PgSource source, CancellationToken ct)
    {
        string function = GuildFunction(source);
        await using (var count = new NpgsqlCommand("SELECT COUNT(*) FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname=@schema AND p.proname='reject_frozen_legacy_guild_write';", c, tx)) { count.Parameters.AddWithValue("schema", source.Player.Schema); if (Convert.ToInt32(await count.ExecuteScalarAsync(ct)) != 1) return false; }
        await using (var f = new NpgsqlCommand("SELECT p.prosrc FROM pg_catalog.pg_proc p WHERE p.oid=pg_catalog.to_regprocedure(@function);", c, tx)) { f.Parameters.AddWithValue("function", function + "()"); string? body = (string?)await f.ExecuteScalarAsync(ct); if (body is null || !SameSql(body, PgFunctionBody(source))) return false; }
        foreach (PgRelation relation in source.Guilds)
        {
            await using var cmd = new NpgsqlCommand("SELECT t.tgenabled,t.tgtype,t.tgfoid=pg_catalog.to_regprocedure(@function) FROM pg_catalog.pg_trigger t WHERE t.tgrelid=pg_catalog.to_regclass(@table) AND t.tgname=@name AND NOT t.tgisinternal;", c, tx); cmd.Parameters.AddWithValue("table", relation.Qualified); cmd.Parameters.AddWithValue("name", TriggerName(relation.Name)); cmd.Parameters.AddWithValue("function", function + "()"); await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct) || r.GetChar(0) != 'O' || r.GetInt16(1) != 31 || !r.GetBoolean(2)) return false;
        }
        await using var excess = new NpgsqlCommand("SELECT COUNT(*) FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class r ON r.oid=t.tgrelid JOIN pg_catalog.pg_namespace n ON n.oid=r.relnamespace WHERE n.nspname=@schema AND t.tgname LIKE 'legacy_guild_%_frozen_write' AND NOT t.tgisinternal;", c, tx); excess.Parameters.AddWithValue("schema", source.Player.Schema);
        if (Convert.ToInt32(await excess.ExecuteScalarAsync(ct)) != source.Guilds.Count) return false;
        return true;
    }

    private static async Task<bool> SqliteObjectsExistAsync(SqliteConnection c, SqliteTransaction tx, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='trigger' AND name LIKE 'legacy_guild_%_frozen_%');", c, tx); return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) != 0;
    }
    private static async Task<bool> PgObjectsExistAsync(NpgsqlConnection c, NpgsqlTransaction tx, PgSource source, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class r ON r.oid=t.tgrelid JOIN pg_catalog.pg_namespace n ON n.oid=r.relnamespace WHERE n.nspname=@schema AND t.tgname LIKE 'legacy_guild_%_frozen_write' AND NOT t.tgisinternal) OR EXISTS(SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname=@schema AND p.proname='reject_frozen_legacy_guild_write');", c, tx); cmd.Parameters.AddWithValue("schema", source.Player.Schema); return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task<bool> SqliteTableAsync(SqliteConnection c, SqliteTransaction tx, string name, CancellationToken ct) { await using var cmd = new SqliteCommand("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=@name);", c, tx); cmd.Parameters.AddWithValue("@name", name); return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) != 0; }
    private static async Task<bool> PgTableAsync(NpgsqlConnection c, NpgsqlTransaction tx, string qualified, CancellationToken ct) { await using var cmd = new NpgsqlCommand("SELECT pg_catalog.to_regclass(@name) IS NOT NULL;", c, tx); cmd.Parameters.AddWithValue("name", qualified); return (bool)(await cmd.ExecuteScalarAsync(ct))!; }

    private static LegacyGuildSourceFenceOwner? ReadSqliteOwner(SqliteDataReader r)
    {
        if (Enumerable.Range(1, 9).All(r.IsDBNull)) return null; if (Enumerable.Range(1, 9).Any(r.IsDBNull)) throw new LegacyMigrationException("LegacyGuildWriteFenceMismatch", "A guild owner tuple is partially populated.");
        return new(Guid.ParseExact(r.GetString(1), "D"), r.GetString(2), new(Guid.ParseExact(r.GetString(3), "D"), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8)), r.GetString(9));
    }
    private static LegacyGuildSourceFenceOwner? ReadPgOwner(NpgsqlDataReader r)
    {
        if (Enumerable.Range(1, 9).All(r.IsDBNull)) return null; if (Enumerable.Range(1, 9).Any(r.IsDBNull)) throw new LegacyMigrationException("LegacyGuildWriteFenceMismatch", "A guild owner tuple is partially populated.");
        return new(r.GetGuid(1), r.GetString(2), new(r.GetGuid(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8)), r.GetString(9));
    }
    private static LegacySourceFenceOwner? ReadParentSqlite(SqliteDataReader r) => Enumerable.Range(1, 6).All(r.IsDBNull) ? null : Enumerable.Range(1, 6).Any(r.IsDBNull) ? throw new LegacyMigrationException("ParentFenceRequired", "The parent owner tuple is partial.") : new(Guid.ParseExact(r.GetString(1), "D"), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6));
    private static LegacySourceFenceOwner? ReadParentPg(NpgsqlDataReader r) => Enumerable.Range(1, 6).All(r.IsDBNull) ? null : Enumerable.Range(1, 6).Any(r.IsDBNull) ? throw new LegacyMigrationException("ParentFenceRequired", "The parent owner tuple is partial.") : new(r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6));

    private static void AddOwner(SqliteCommand c, LegacyGuildSourceFenceOwner o) { c.Parameters.AddWithValue("@go", o.GuildOperationId.ToString("D")); c.Parameters.AddWithValue("@gp", o.GuildPlanSha256); c.Parameters.AddWithValue("@po", o.ParentOwner.OperationId.ToString("D")); c.Parameters.AddWithValue("@pc", o.ParentOwner.CutoverPlanSha256); c.Parameters.AddWithValue("@pl", o.ParentOwner.LogicalId); c.Parameters.AddWithValue("@pi", o.ParentOwner.SourceIdentitySha256); c.Parameters.AddWithValue("@pm", o.ParentOwner.SourceManifestSha256); c.Parameters.AddWithValue("@pp", o.ParentOwner.SourcePlanSha256); c.Parameters.AddWithValue("@gm", o.GuildManifestSha256); }
    private static void AddOwner(NpgsqlCommand c, LegacyGuildSourceFenceOwner o) { c.Parameters.AddWithValue("go", o.GuildOperationId); c.Parameters.AddWithValue("gp", o.GuildPlanSha256); c.Parameters.AddWithValue("po", o.ParentOwner.OperationId); c.Parameters.AddWithValue("pc", o.ParentOwner.CutoverPlanSha256); c.Parameters.AddWithValue("pl", o.ParentOwner.LogicalId); c.Parameters.AddWithValue("pi", o.ParentOwner.SourceIdentitySha256); c.Parameters.AddWithValue("pm", o.ParentOwner.SourceManifestSha256); c.Parameters.AddWithValue("pp", o.ParentOwner.SourcePlanSha256); c.Parameters.AddWithValue("gm", o.GuildManifestSha256); }
    private static async Task ExecAsync(SqliteConnection c, SqliteTransaction tx, string sql, CancellationToken ct) { await using var cmd = new SqliteCommand(sql, c, tx); await cmd.ExecuteNonQueryAsync(ct); }
    private static async Task ExecAsync(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct) { await using var cmd = new NpgsqlCommand(sql, c, tx); await cmd.ExecuteNonQueryAsync(ct); }
    private SqliteConnection OpenSqlite() => new(new SqliteConnectionStringBuilder { DataSource = _sqlitePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private, ForeignKeys = true }.ToString());
    private void EnsureSqliteIdentity(LegacyGuildSourceFenceOwner owner) { if (!Same(owner.ParentOwner.SourceIdentitySha256, _configuredIdentity)) throw new LegacyMigrationException("SourceIdentityConflict", "The SQLite source does not match the reviewed parent owner."); }
    private static IEnumerable<string> TriggerNames() => Relations.SelectMany(r => new[] { TriggerName(r, "insert"), TriggerName(r, "update"), TriggerName(r, "delete") });
    private static string TriggerName(string relation) => "legacy_guild_" + relation + "_frozen_write";
    private static string TriggerName(string relation, string op) => "legacy_guild_" + relation + "_frozen_" + op;
    private static string GuildFunction(PgSource source) => Q(source.Player.Schema) + "." + Q("reject_frozen_legacy_guild_write");
    private static string Q(string value) => '"' + value.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';
    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);
    private static bool SameSqliteMetadataDefinition(string left, string right) => NormalizeSqliteMetadataDefinition(left) == NormalizeSqliteMetadataDefinition(right);
    private static string NormalizeSqliteMetadataDefinition(string value) => value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
    private static string Normalize(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c))).TrimEnd(';').ToUpperInvariant();
    private static bool SameSql(string left, string right) => Normalize(left) == Normalize(right);
}
