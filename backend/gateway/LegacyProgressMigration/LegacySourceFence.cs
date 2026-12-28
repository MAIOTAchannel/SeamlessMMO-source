using Microsoft.Data.Sqlite;
using Npgsql;

namespace Seamless.LegacyProgress;

/// <summary>
/// Immutable ownership tuple for one reviewed legacy source. Every hash is a
/// lower-case SHA-256 value from the approved cutover plan.
/// </summary>
internal sealed record LegacySourceFenceOwner(
    Guid OperationId,
    string CutoverPlanSha256,
    string LogicalId,
    string SourceIdentitySha256,
    string SourceManifestSha256,
    string SourcePlanSha256)
{
    internal void Validate()
    {
        if (OperationId == Guid.Empty || string.IsNullOrWhiteSpace(LogicalId))
            throw new LegacyMigrationException("InvalidFenceOwner", "A source fence owner is incomplete.");
        ValidateHash(CutoverPlanSha256);
        ValidateHash(SourceIdentitySha256);
        ValidateHash(SourceManifestSha256);
        ValidateHash(SourcePlanSha256);
    }

    private static void ValidateHash(string value)
    {
        if (value.Length != 64 || value.Any(static c => !((c is >= '0' and <= '9') || (c is >= 'a' and <= 'f'))))
            throw new LegacyMigrationException("InvalidFenceOwner", "A source fence hash is invalid.");
    }
}

/// <summary>
/// The reviewer is called only after the fence transaction commits. It must
/// create the existing source reader, rebuild one ordered source snapshot, and
/// return the reader's resolved identity plus the manifest and plan calculated
/// from that same snapshot. This post-fence read closes the hash-read to lock
/// interval; a caller must not cache a pre-freeze result here.
/// </summary>
internal interface ILegacySourceFenceReviewer
{
    Task<LegacySourceFenceReview> RebuildAfterFenceAsync(CancellationToken cancellationToken);
}

internal sealed record LegacySourceFenceReview(
    string SourceIdentitySha256,
    string SourceManifestSha256,
    string SourcePlanSha256);

internal sealed record LegacySourceFenceContext(
    LegacySourceFenceOwner Owner,
    ILegacySourceFenceReviewer Reviewer)
{
    internal void Validate()
    {
        Owner.Validate();
        if (Reviewer is null)
            throw new LegacyMigrationException("InvalidFenceContext", "A post-fence source reviewer is required.");
    }
}

internal sealed record LegacySourceFenceStatus(
    string State,
    LegacySourceFenceOwner? Owner,
    bool TriggerDefinitionMatches,
    bool IsOwnedFrozen);

/// <summary>
/// Source-local primitive. It never operates on the canonical target or a
/// journal. Freeze is deliberately irreversible here: a failed post-commit
/// review leaves the source frozen for reconciliation by the caller.
/// </summary>
internal sealed class LegacySourceFence
{
    private const string MetadataTable = "legacy_progress_cutover";
    private const string FrozenMessage = "legacy player_progress writes are frozen";
    private readonly string _sqlitePath;
    private readonly string? _postgresConnectionString;
    private readonly string _configuredSourceIdentitySha256;

    private sealed record PostgresSourceRelation(uint Oid, string Schema, string Table, string PlayerProgress, string Metadata, string FenceFunction);

    private LegacySourceFence(string sqlitePath, string? postgresConnectionString, string configuredSourceIdentitySha256)
    {
        _sqlitePath = sqlitePath;
        _postgresConnectionString = postgresConnectionString;
        _configuredSourceIdentitySha256 = configuredSourceIdentitySha256;
    }

    internal static LegacySourceFence ForSqlite(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new LegacyMigrationException("MissingSqlitePath", "A SQLite path is required.");
        string fullPath = Path.GetFullPath(databasePath);
        return new LegacySourceFence(fullPath, null, SourceIdentity.ForSqlitePath(fullPath));
    }

    internal static LegacySourceFence ForPostgres(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new LegacyMigrationException("MissingPostgresConnection", "A PostgreSQL connection string is required.");
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            return new LegacySourceFence(string.Empty, connectionString, SourceIdentity.ForPostgresConfig(builder));
        }
        catch (ArgumentException exception)
        {
            throw new LegacyMigrationException("InvalidPostgresConnection", "The PostgreSQL legacy source configuration is invalid.", exception);
        }
    }

    internal async Task FreezeAsync(LegacySourceFenceContext context, CancellationToken cancellationToken)
    {
        context.Validate();
        bool installed = _postgresConnectionString is null
            ? await FreezeSqliteAsync(context.Owner, cancellationToken)
            : await FreezePostgresAsync(context.Owner, cancellationToken);

        // Always reconstruct after commit, including a verified same-owner
        // no-op. The state can otherwise be stale relative to the reviewed
        // manifest even when ownership is unchanged.
        await VerifyReviewAsync(context, cancellationToken);
        if (!await ProbeFrozenAsync(cancellationToken))
            throw new LegacyMigrationException("LegacyWriteFenceMissing", "The legacy source did not reject all write probes.");
        _ = installed;
    }

    internal async Task UnfreezeAsync(LegacySourceFenceContext context, CancellationToken cancellationToken)
    {
        context.Validate();
        if (_postgresConnectionString is null)
            await UnfreezeSqliteAsync(context.Owner, cancellationToken);
        else
            await UnfreezePostgresAsync(context.Owner, cancellationToken);

        // A retry after an unknown COMMIT result may find Legacy/null owner
        // already persisted.  It is accepted only after this fresh reader
        // reconstruction and the rollback-only writable probe below.
        await VerifyReviewAsync(context, cancellationToken);
        if (!await ProbeWritableAsync(cancellationToken))
            throw new LegacyMigrationException("LegacyWriteFenceStillActive", "The legacy source did not accept the rollback write probe.");
    }

    internal async Task<LegacySourceFenceStatus> GetStatusAsync(LegacySourceFenceContext context, CancellationToken cancellationToken)
    {
        context.Validate();
        LegacySourceFenceStatus status = _postgresConnectionString is null
            ? await ReadSqliteStatusAsync(context.Owner, cancellationToken)
            : await ReadPostgresStatusAsync(context.Owner, cancellationToken);
        await VerifyReviewAsync(context, cancellationToken);
        if (status.State == "Legacy" && (status.Owner is not null || await FenceObjectsExistAsync(cancellationToken)))
            throw new LegacyMigrationException("LegacyWriteFenceMismatch", "The legacy source has residual or foreign fence objects.");
        if (status.State == "Frozen" && (!status.IsOwnedFrozen || !await ProbeFrozenAsync(cancellationToken)))
            throw new LegacyMigrationException("LegacyWriteFenceMismatch", "The frozen source does not match the reviewed owner and fence definition.");
        return status;
    }

    /// <summary>
    /// Confirms that a source has no fence and accepts rollback-only writes.
    /// This path is deliberately DDL-free so it can validate a source that was
    /// never frozen by the operation.
    /// </summary>
    internal async Task VerifyUnfencedWritableAsync(LegacySourceFenceContext context, CancellationToken cancellationToken)
    {
        context.Validate();
        LegacySourceFenceStatus status = _postgresConnectionString is null
            ? await ReadSqliteStatusAsync(context.Owner, cancellationToken)
            : await ReadPostgresStatusAsync(context.Owner, cancellationToken);
        await VerifyReviewAsync(context, cancellationToken);
        if (status.State != "Legacy" || status.Owner is not null || status.TriggerDefinitionMatches ||
            await FenceObjectsExistAsync(cancellationToken) || !await ProbeWritableAsync(cancellationToken))
            throw new LegacyMigrationException("LegacyWriteFenceMismatch", "The legacy source is not an unfenced writable source.");
    }

    private async Task<bool> FreezeSqliteAsync(LegacySourceFenceOwner expected, CancellationToken cancellationToken)
    {
        await using var connection = OpenSqlite();
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        EnsureSqliteSourceIdentity(expected);
        await EnsureSqliteMetadataAsync(connection, transaction, cancellationToken);
        LegacySourceFenceStatus status = await ReadSqliteStatusAsync(connection, transaction, expected, cancellationToken);
        if (status.State == "Frozen")
        {
            if (!status.IsOwnedFrozen || !status.TriggerDefinitionMatches)
                throw new LegacyMigrationException("LegacyWriteFenceOwned", "A legacy source is frozen by another or an inconsistent owner.");
            await transaction.CommitAsync(cancellationToken);
            return false;
        }
        if (status.State != "Legacy" || status.Owner is not null || await SqliteFenceObjectsExistAsync(connection, transaction, cancellationToken))
            throw new LegacyMigrationException("LegacyWriteFenceMismatch", "A legacy source metadata state is inconsistent.");

        foreach (string sql in LegacyWriteFenceSql.SqliteUnfreezeStatements)
            await ExecuteSqliteAsync(connection, transaction, sql, cancellationToken);
        foreach (string sql in LegacyWriteFenceSql.SqliteStatements.Skip(4).Take(3))
            await ExecuteSqliteAsync(connection, transaction, sql, cancellationToken);
        await WriteSqliteOwnerAsync(connection, transaction, expected, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<bool> FreezePostgresAsync(LegacySourceFenceOwner expected, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_postgresConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        PostgresSourceRelation source = await LockAndVerifyPostgresSourceAsync(connection, transaction, expected, cancellationToken);
        await EnsurePostgresMetadataAsync(connection, transaction, source, cancellationToken);
        LegacySourceFenceStatus status = await ReadPostgresStatusAsync(connection, source, expected, transaction, cancellationToken);
        if (status.State == "Frozen")
        {
            if (!status.IsOwnedFrozen || !status.TriggerDefinitionMatches)
                throw new LegacyMigrationException("LegacyWriteFenceOwned", "A legacy source is frozen by another or an inconsistent owner.");
            await transaction.CommitAsync(cancellationToken);
            return false;
        }
        if (status.State != "Legacy" || status.Owner is not null || await PostgresFenceObjectsExistAsync(connection, transaction, source, cancellationToken))
            throw new LegacyMigrationException("LegacyWriteFenceMismatch", "A legacy source metadata state is inconsistent.");

        await ExecutePostgresAsync(connection, transaction, LegacyWriteFenceSql.PostgresCreateFunction(source.FenceFunction, source.Metadata), cancellationToken);
        await ExecutePostgresAsync(connection, transaction, LegacyWriteFenceSql.PostgresDropTrigger(source.PlayerProgress), cancellationToken);
        await ExecutePostgresAsync(connection, transaction, LegacyWriteFenceSql.PostgresCreateTrigger(source.PlayerProgress, source.FenceFunction), cancellationToken);
        await WritePostgresOwnerAsync(connection, transaction, source, expected, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<bool> UnfreezeSqliteAsync(LegacySourceFenceOwner expected, CancellationToken cancellationToken)
    {
        await using var connection = OpenSqlite();
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        EnsureSqliteSourceIdentity(expected);
        await EnsureSqliteMetadataAsync(connection, transaction, cancellationToken);
        LegacySourceFenceStatus status = await ReadSqliteStatusAsync(connection, transaction, expected, cancellationToken);
        if (status.State == "Legacy" && status.Owner is null && !await SqliteFenceObjectsExistAsync(connection, transaction, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }
        if (!status.IsOwnedFrozen || !status.TriggerDefinitionMatches)
            throw new LegacyMigrationException("RollbackDenied", "The source fence is not exactly owned by this operation.");
        foreach (string sql in LegacyWriteFenceSql.SqliteUnfreezeStatements)
            await ExecuteSqliteAsync(connection, transaction, sql, cancellationToken);
        await ClearSqliteOwnerAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<bool> UnfreezePostgresAsync(LegacySourceFenceOwner expected, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_postgresConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        PostgresSourceRelation source = await LockAndVerifyPostgresSourceAsync(connection, transaction, expected, cancellationToken);
        await EnsurePostgresMetadataAsync(connection, transaction, source, cancellationToken);
        LegacySourceFenceStatus status = await ReadPostgresStatusAsync(connection, source, expected, transaction, cancellationToken);
        if (status.State == "Legacy" && status.Owner is null && !await PostgresFenceObjectsExistAsync(connection, transaction, source, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }
        if (!status.IsOwnedFrozen || !status.TriggerDefinitionMatches)
            throw new LegacyMigrationException("RollbackDenied", "The source fence is not exactly owned by this operation.");
        await ExecutePostgresAsync(connection, transaction, LegacyWriteFenceSql.PostgresDropTrigger(source.PlayerProgress), cancellationToken);
        await ExecutePostgresAsync(connection, transaction, LegacyWriteFenceSql.PostgresDropFunction(source.FenceFunction), cancellationToken);
        await ClearPostgresOwnerAsync(connection, transaction, source, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task VerifyReviewAsync(LegacySourceFenceContext context, CancellationToken cancellationToken)
    {
        LegacySourceFenceReview review = await context.Reviewer.RebuildAfterFenceAsync(cancellationToken);
        LegacySourceFenceOwner owner = context.Owner;
        if (!Same(owner.SourceIdentitySha256, review.SourceIdentitySha256) ||
            !Same(owner.SourceManifestSha256, review.SourceManifestSha256) ||
            !Same(owner.SourcePlanSha256, review.SourcePlanSha256))
            throw new LegacyMigrationException("ReviewedPlanMismatch", "The source changed from the reviewed manifest or plan.");
    }

    private async Task<LegacySourceFenceStatus> ReadSqliteStatusAsync(LegacySourceFenceOwner expected, CancellationToken cancellationToken)
    {
        await using var connection = OpenSqlite();
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        EnsureSqliteSourceIdentity(expected);
        if (!await SqliteTableExistsAsync(connection, transaction, cancellationToken))
            return new LegacySourceFenceStatus("Legacy", null, false, false);
        return await ReadSqliteStatusAsync(connection, transaction, expected, cancellationToken);
    }

    private async Task<LegacySourceFenceStatus> ReadSqliteStatusAsync(SqliteConnection connection, SqliteTransaction transaction, LegacySourceFenceOwner expected, CancellationToken cancellationToken)
    {
        if (!await SqliteTableExistsAsync(connection, transaction, cancellationToken))
            return new LegacySourceFenceStatus("Legacy", null, false, false);
        await using var command = new SqliteCommand($"SELECT state,operation_id,cutover_plan_sha256,logical_id,source_identity_sha256,source_manifest_sha256,source_plan_sha256 FROM {MetadataTable} WHERE id=1;", connection, transaction);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return new LegacySourceFenceStatus("Legacy", null, false, false);
        string state = reader.GetString(0);
        LegacySourceFenceOwner? owner = ReadSqliteOwner(reader);
        bool triggers = await SqliteTriggerDefinitionMatchesAsync(connection, transaction, cancellationToken);
        bool exact = state == "Frozen" && owner == expected && triggers;
        return new LegacySourceFenceStatus(state, owner, triggers, exact);
    }

    private async Task<LegacySourceFenceStatus> ReadPostgresStatusAsync(LegacySourceFenceOwner expected, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_postgresConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using NpgsqlTransaction readTransaction = await connection.BeginTransactionAsync(cancellationToken);
        PostgresSourceRelation source = await ResolvePostgresSourceAsync(connection, readTransaction, cancellationToken);
        await EnsurePostgresSourceIdentityAsync(connection, readTransaction, source, expected, cancellationToken);
        return await ReadPostgresStatusAsync(connection, source, expected, readTransaction, cancellationToken);
    }

    private static async Task<LegacySourceFenceStatus> ReadPostgresStatusAsync(NpgsqlConnection connection, PostgresSourceRelation source, LegacySourceFenceOwner expected, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        bool table = await PostgresTableExistsAsync(connection, transaction, source, cancellationToken);
        if (!table) return new LegacySourceFenceStatus("Legacy", null, false, false);
        await using var command = new NpgsqlCommand($"SELECT state,operation_id,cutover_plan_sha256,logical_id,source_identity_sha256,source_manifest_sha256,source_plan_sha256 FROM {source.Metadata} WHERE id=1;", connection, transaction);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new LegacySourceFenceStatus("Legacy", null, false, false);
        string state = reader.GetString(0);
        LegacySourceFenceOwner? owner = ReadPostgresOwner(reader);
        await reader.DisposeAsync();
        bool triggers = await PostgresTriggerDefinitionMatchesAsync(connection, transaction, source, cancellationToken);
        bool exact = state == "Frozen" && owner == expected && triggers;
        return new LegacySourceFenceStatus(state, owner, triggers, exact);
    }

    private static LegacySourceFenceOwner? ReadSqliteOwner(SqliteDataReader reader)
    {
        if (Enumerable.Range(1, 6).All(reader.IsDBNull)) return null;
        if (Enumerable.Range(1, 6).Any(reader.IsDBNull))
            throw new LegacyMigrationException("LegacyWriteFenceMismatch", "A legacy source owner tuple is partially populated.");
        return new LegacySourceFenceOwner(Guid.ParseExact(reader.GetString(1), "D"), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6));
    }

    private static LegacySourceFenceOwner? ReadPostgresOwner(NpgsqlDataReader reader)
    {
        if (Enumerable.Range(1, 6).All(reader.IsDBNull)) return null;
        if (Enumerable.Range(1, 6).Any(reader.IsDBNull))
            throw new LegacyMigrationException("LegacyWriteFenceMismatch", "A legacy source owner tuple is partially populated.");
        return new LegacySourceFenceOwner(reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6));
    }

    private static async Task<PostgresSourceRelation> ResolvePostgresSourceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        const string sql = "SELECT c.oid,n.nspname,c.relname,c.relkind,c.relpersistence FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace WHERE c.oid=pg_catalog.to_regclass('player_progress');";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new LegacyMigrationException("LegacySourceUnavailable", "The PostgreSQL legacy player_progress relation is unavailable.");
        uint oid = reader.GetFieldValue<uint>(0);
        string schema = reader.GetString(1);
        string table = reader.GetString(2);
        char kind = reader.GetChar(3);
        char persistence = reader.GetChar(4);
        if (kind is not ('r' or 'p') || persistence == 't' || schema.StartsWith("pg_temp_", StringComparison.Ordinal))
            throw new LegacyMigrationException("SourceIdentityConflict", "The PostgreSQL legacy relation resolved through an unsafe search path.");
        string qualifiedSchema = QuotePostgresIdentifier(schema);
        return new PostgresSourceRelation(
            oid,
            schema,
            table,
            qualifiedSchema + "." + QuotePostgresIdentifier(table),
            qualifiedSchema + "." + QuotePostgresIdentifier(MetadataTable),
            qualifiedSchema + "." + QuotePostgresIdentifier("reject_frozen_legacy_player_progress_write"));
    }

    private async Task<PostgresSourceRelation> LockAndVerifyPostgresSourceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LegacySourceFenceOwner expected,
        CancellationToken cancellationToken)
    {
        PostgresSourceRelation first = await ResolvePostgresSourceAsync(connection, transaction, cancellationToken);
        await ExecutePostgresAsync(connection, transaction, LegacyWriteFenceSql.PostgresLockTable(first.PlayerProgress), cancellationToken);
        PostgresSourceRelation locked = await ResolvePostgresSourceAsync(connection, transaction, cancellationToken);
        if (first.Oid != locked.Oid || !Same(first.Schema, locked.Schema) || !Same(first.Table, locked.Table))
            throw new LegacyMigrationException("SourceIdentityConflict", "The PostgreSQL source relation changed while acquiring the fence lock.");
        await EnsurePostgresSourceIdentityAsync(connection, transaction, locked, expected, cancellationToken);
        return locked;
    }

    private async Task EnsurePostgresSourceIdentityAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PostgresSourceRelation source,
        LegacySourceFenceOwner expected,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT current_user;", connection, transaction);
        string currentUser = (string)(await command.ExecuteScalarAsync(cancellationToken))!;
        string actual = SourceIdentity.ForPostgresResolved(_configuredSourceIdentitySha256, currentUser, source.Schema);
        if (!Same(expected.SourceIdentitySha256, actual))
            throw new LegacyMigrationException("SourceIdentityConflict", "The PostgreSQL source does not match the reviewed owner identity.");
    }

    private static string QuotePostgresIdentifier(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static async Task EnsureSqliteMetadataAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        if (await SqliteTableExistsAsync(connection, transaction, cancellationToken) &&
            await SqliteMetadataIsFrozenAsync(connection, transaction, cancellationToken) &&
            !await SqliteOwnershipColumnsExistAsync(connection, transaction, cancellationToken))
            throw new LegacyMigrationException("LegacyWriteFenceOwned", "An unowned frozen SQLite metadata row cannot be adopted.");
        await ExecuteSqliteAsync(connection, transaction, LegacyWriteFenceSql.SqliteCreateMetadataTable, cancellationToken);
        foreach (string column in new[] { "operation_id TEXT NULL", "cutover_plan_sha256 TEXT NULL", "logical_id TEXT NULL", "source_identity_sha256 TEXT NULL", "source_manifest_sha256 TEXT NULL", "source_plan_sha256 TEXT NULL" })
        {
            string name = column.Split(' ')[0];
            if (!await SqliteColumnExistsAsync(connection, transaction, name, cancellationToken))
                await ExecuteSqliteAsync(connection, transaction, $"ALTER TABLE {MetadataTable} ADD COLUMN {column};", cancellationToken);
        }
    }

    private static async Task EnsurePostgresMetadataAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgresSourceRelation source, CancellationToken cancellationToken)
    {
        if (await PostgresTableExistsAsync(connection, transaction, source, cancellationToken) &&
            await PostgresMetadataIsFrozenAsync(connection, transaction, source, cancellationToken) &&
            !await PostgresOwnershipColumnsExistAsync(connection, transaction, source, cancellationToken))
            throw new LegacyMigrationException("LegacyWriteFenceOwned", "An unowned frozen PostgreSQL metadata row cannot be adopted.");
        await ExecutePostgresAsync(connection, transaction, LegacyWriteFenceSql.PostgresCreateMetadataTableFor(source.Metadata), cancellationToken);
        await ExecutePostgresAsync(connection, transaction, LegacyWriteFenceSql.PostgresAddOwnershipColumns(source.Metadata), cancellationToken);
    }

    private static async Task WriteSqliteOwnerAsync(SqliteConnection connection, SqliteTransaction transaction, LegacySourceFenceOwner owner, CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand("INSERT INTO legacy_progress_cutover(id,state,frozen_at_utc,operation_id,cutover_plan_sha256,logical_id,source_identity_sha256,source_manifest_sha256,source_plan_sha256) VALUES(1,'Frozen',strftime('%Y-%m-%dT%H:%M:%fZ','now'),@operation,@cutover,@logical,@identity,@manifest,@plan) ON CONFLICT(id) DO UPDATE SET state='Frozen',frozen_at_utc=excluded.frozen_at_utc,operation_id=excluded.operation_id,cutover_plan_sha256=excluded.cutover_plan_sha256,logical_id=excluded.logical_id,source_identity_sha256=excluded.source_identity_sha256,source_manifest_sha256=excluded.source_manifest_sha256,source_plan_sha256=excluded.source_plan_sha256 WHERE legacy_progress_cutover.state='Legacy' AND legacy_progress_cutover.operation_id IS NULL AND legacy_progress_cutover.cutover_plan_sha256 IS NULL AND legacy_progress_cutover.logical_id IS NULL AND legacy_progress_cutover.source_identity_sha256 IS NULL AND legacy_progress_cutover.source_manifest_sha256 IS NULL AND legacy_progress_cutover.source_plan_sha256 IS NULL;", connection, transaction);
        AddSqliteOwner(command, owner);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new LegacyMigrationException("LegacyWriteFenceOwned", "A legacy source metadata row changed during fence installation.");
    }

    private static async Task WritePostgresOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgresSourceRelation source, LegacySourceFenceOwner owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"INSERT INTO {source.Metadata}(id,state,frozen_at_utc,operation_id,cutover_plan_sha256,logical_id,source_identity_sha256,source_manifest_sha256,source_plan_sha256) VALUES(1,'Frozen',pg_catalog.clock_timestamp(),@operation,@cutover,@logical,@identity,@manifest,@plan) ON CONFLICT(id) DO UPDATE SET state='Frozen',frozen_at_utc=EXCLUDED.frozen_at_utc,operation_id=EXCLUDED.operation_id,cutover_plan_sha256=EXCLUDED.cutover_plan_sha256,logical_id=EXCLUDED.logical_id,source_identity_sha256=EXCLUDED.source_identity_sha256,source_manifest_sha256=EXCLUDED.source_manifest_sha256,source_plan_sha256=EXCLUDED.source_plan_sha256 WHERE {source.Metadata}.state='Legacy' AND {source.Metadata}.operation_id IS NULL AND {source.Metadata}.cutover_plan_sha256 IS NULL AND {source.Metadata}.logical_id IS NULL AND {source.Metadata}.source_identity_sha256 IS NULL AND {source.Metadata}.source_manifest_sha256 IS NULL AND {source.Metadata}.source_plan_sha256 IS NULL;", connection, transaction);
        AddPostgresOwner(command, owner);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new LegacyMigrationException("LegacyWriteFenceOwned", "A legacy source metadata row changed during fence installation.");
    }

    private static async Task ClearSqliteOwnerAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await ExecuteSqliteAsync(connection, transaction, "UPDATE legacy_progress_cutover SET state='Legacy',frozen_at_utc=NULL,operation_id=NULL,cutover_plan_sha256=NULL,logical_id=NULL,source_identity_sha256=NULL,source_manifest_sha256=NULL,source_plan_sha256=NULL WHERE id=1;", cancellationToken);
    }

    private static async Task ClearPostgresOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgresSourceRelation source, CancellationToken cancellationToken)
    {
        await ExecutePostgresAsync(connection, transaction, $"UPDATE {source.Metadata} SET state='Legacy',frozen_at_utc=NULL,operation_id=NULL,cutover_plan_sha256=NULL,logical_id=NULL,source_identity_sha256=NULL,source_manifest_sha256=NULL,source_plan_sha256=NULL WHERE id=1;", cancellationToken);
    }

    private async Task<bool> ProbeFrozenAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_postgresConnectionString is null)
            {
                await using var sqliteConnection = OpenSqlite();
                await sqliteConnection.OpenAsync(cancellationToken);
                return await ProbeFrozenSqliteAsync(sqliteConnection, cancellationToken);
            }
            await using var postgresConnection = new NpgsqlConnection(_postgresConnectionString);
            await postgresConnection.OpenAsync(cancellationToken);
            return await ProbeFrozenPostgresAsync(postgresConnection, cancellationToken);
        }
        catch (Exception exception) when (exception is SqliteException or PostgresException) { return false; }
    }

    private async Task<bool> FenceObjectsExistAsync(CancellationToken cancellationToken)
    {
        if (_postgresConnectionString is null)
        {
            await using var connection = OpenSqlite();
            await connection.OpenAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction();
            return await SqliteFenceObjectsExistAsync(connection, transaction, cancellationToken);
        }
        await using var postgresConnection = new NpgsqlConnection(_postgresConnectionString);
        await postgresConnection.OpenAsync(cancellationToken);
        await using NpgsqlTransaction postgresTransaction = await postgresConnection.BeginTransactionAsync(cancellationToken);
        PostgresSourceRelation source = await ResolvePostgresSourceAsync(postgresConnection, postgresTransaction, cancellationToken);
        return await PostgresFenceObjectsExistAsync(postgresConnection, postgresTransaction, source, cancellationToken);
    }

    private async Task<bool> ProbeWritableAsync(CancellationToken cancellationToken)
    {
        try
        {
            string user = "__cutover_unfreeze_probe_" + Guid.NewGuid().ToString("N");
            if (_postgresConnectionString is null)
            {
                await using var sqliteConnection = OpenSqlite();
                await sqliteConnection.OpenAsync(cancellationToken);
                await using SqliteTransaction sqliteTransaction = sqliteConnection.BeginTransaction(deferred: false);
                await ExecuteSqliteAsync(sqliteConnection, sqliteTransaction, "INSERT INTO player_progress(user_id,revision,payload,updated_at_utc) VALUES(@u,1,'{}','probe');", cancellationToken, ("@u", user));
                await ExecuteSqliteAsync(sqliteConnection, sqliteTransaction, "UPDATE player_progress SET revision=revision WHERE user_id=@u;", cancellationToken, ("@u", user));
                await ExecuteSqliteAsync(sqliteConnection, sqliteTransaction, "DELETE FROM player_progress WHERE user_id=@u;", cancellationToken, ("@u", user));
                await sqliteTransaction.RollbackAsync(cancellationToken);
                return true;
            }
            await using var postgresConnection = new NpgsqlConnection(_postgresConnectionString);
            await postgresConnection.OpenAsync(cancellationToken);
            await using NpgsqlTransaction postgresTransaction = await postgresConnection.BeginTransactionAsync(cancellationToken);
            PostgresSourceRelation source = await ResolvePostgresSourceAsync(postgresConnection, postgresTransaction, cancellationToken);
            await ExecutePostgresAsync(postgresConnection, postgresTransaction, $"INSERT INTO {source.PlayerProgress}(user_id,revision,payload,updated_at_utc) VALUES(@u,1,'{{}}',pg_catalog.clock_timestamp());", cancellationToken, ("u", user));
            await ExecutePostgresAsync(postgresConnection, postgresTransaction, $"UPDATE {source.PlayerProgress} SET revision=revision WHERE user_id=@u;", cancellationToken, ("u", user));
            await ExecutePostgresAsync(postgresConnection, postgresTransaction, $"DELETE FROM {source.PlayerProgress} WHERE user_id=@u;", cancellationToken, ("u", user));
            await postgresTransaction.RollbackAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is SqliteException or PostgresException) { return false; }
    }

    private static async Task<bool> ProbeFrozenSqliteAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
        {
            await using SqliteTransaction transaction = connection.BeginTransaction();
            try
            {
                string user = "__cutover_frozen_probe_" + Guid.NewGuid().ToString("N");
                string sql = operation switch
                {
                    "INSERT" => "INSERT INTO player_progress(user_id,revision,payload,updated_at_utc) VALUES(@u,1,'{}','probe');",
                    "UPDATE" => "UPDATE player_progress SET revision=revision WHERE user_id=(SELECT user_id FROM player_progress LIMIT 1);",
                    _ => "DELETE FROM player_progress WHERE user_id=(SELECT user_id FROM player_progress LIMIT 1);",
                };
                await ExecuteSqliteAsync(connection, transaction, sql, cancellationToken, ("@u", user));
                await transaction.RollbackAsync(cancellationToken);
                if (operation != "INSERT") continue;
                return false;
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode == 19 && exception.Message.Contains(FrozenMessage, StringComparison.Ordinal))
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            catch { await transaction.RollbackAsync(cancellationToken); return false; }
        }
        return true;
    }

    private static async Task<bool> ProbeFrozenPostgresAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using NpgsqlTransaction resolutionTransaction = await connection.BeginTransactionAsync(cancellationToken);
        PostgresSourceRelation source = await ResolvePostgresSourceAsync(connection, resolutionTransaction, cancellationToken);
        await resolutionTransaction.CommitAsync(cancellationToken);
        foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
        {
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                string user = "__cutover_frozen_probe_" + Guid.NewGuid().ToString("N");
                string sql = operation switch
                {
                    "INSERT" => $"INSERT INTO {source.PlayerProgress}(user_id,revision,payload,updated_at_utc) VALUES(@u,1,'{{}}',pg_catalog.clock_timestamp());",
                    "UPDATE" => $"UPDATE {source.PlayerProgress} SET revision=revision WHERE user_id=(SELECT user_id FROM {source.PlayerProgress} LIMIT 1);",
                    _ => $"DELETE FROM {source.PlayerProgress} WHERE user_id=(SELECT user_id FROM {source.PlayerProgress} LIMIT 1);",
                };
                await ExecutePostgresAsync(connection, transaction, sql, cancellationToken, ("u", user));
                await transaction.RollbackAsync(cancellationToken);
                if (operation != "INSERT") continue;
                return false;
            }
            catch (PostgresException exception) when (exception.SqlState == "55000" && exception.MessageText.Contains(FrozenMessage, StringComparison.Ordinal))
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            catch { await transaction.RollbackAsync(cancellationToken); return false; }
        }
        return true;
    }

    private static async Task<bool> SqliteTriggerDefinitionMatchesAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var command = new SqliteCommand("SELECT name,sql FROM sqlite_master WHERE type='trigger' AND tbl_name='player_progress' AND name IN ('legacy_player_progress_frozen_insert','legacy_player_progress_frozen_update','legacy_player_progress_frozen_delete');", connection, transaction);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) actual.Add(reader.GetString(0), reader.GetString(1));
        string[] expected = LegacyWriteFenceSql.SqliteStatements.Skip(4).Take(3).ToArray();
        return expected.All(sql => actual.TryGetValue(TriggerName(sql), out string? definition) && SameSql(sql, definition)) && actual.Count == 3;
    }

    private static async Task<bool> PostgresTriggerDefinitionMatchesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgresSourceRelation source, CancellationToken cancellationToken)
    {
        const string sql = "SELECT t.tgenabled,(t.tgtype::integer & 31),p.prosrc,l.lanname FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_proc p ON p.oid=t.tgfoid JOIN pg_catalog.pg_language l ON l.oid=p.prolang WHERE t.tgrelid=pg_catalog.to_regclass(@player) AND t.tgname='legacy_player_progress_frozen_write' AND NOT t.tgisinternal;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("player", source.PlayerProgress);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return false;
        return reader.GetChar(0) == 'O' && reader.GetInt32(1) == 31 && reader.GetString(3) == "plpgsql" && SameSql(ExpectedPostgresFunctionBody(source.Metadata), reader.GetString(2));
    }

    private static string ExpectedPostgresFunctionBody(string metadata) => $"""
        BEGIN
            IF (SELECT state FROM {metadata} WHERE id = 1) = 'Frozen' THEN
                RAISE EXCEPTION 'legacy player_progress writes are frozen' USING ERRCODE = '55000';
            END IF;
            RETURN CASE WHEN TG_OP = 'DELETE' THEN OLD ELSE NEW END;
        END;
        """;

    private static async Task<bool> SqliteTableExistsAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='legacy_progress_cutover');", connection, transaction);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<bool> SqliteColumnExistsAsync(SqliteConnection connection, SqliteTransaction transaction, string name, CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand("PRAGMA table_info(legacy_progress_cutover);", connection, transaction);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) if (reader.GetString(1) == name) return true;
        return false;
    }

    private static async Task<bool> SqliteOwnershipColumnsExistAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        foreach (string name in OwnershipColumnNames)
            if (!await SqliteColumnExistsAsync(connection, transaction, name, cancellationToken)) return false;
        return true;
    }

    private static async Task<bool> SqliteMetadataIsFrozenAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand("SELECT state='Frozen' FROM legacy_progress_cutover WHERE id=1;", connection, transaction);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken) ?? 0, System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<bool> PostgresTableExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgresSourceRelation source, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_catalog.to_regclass(@metadata) IS NOT NULL;", connection, transaction);
        command.Parameters.AddWithValue("metadata", source.Metadata);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<bool> PostgresOwnershipColumnsExistAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgresSourceRelation source, CancellationToken cancellationToken)
    {
        const string sql = "SELECT COUNT(*) FROM pg_catalog.pg_attribute WHERE attrelid=pg_catalog.to_regclass(@metadata) AND NOT attisdropped AND attname = ANY(@names);";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("metadata", source.Metadata);
        command.Parameters.AddWithValue("names", OwnershipColumnNames);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))! == OwnershipColumnNames.Length;
    }

    private static async Task<bool> PostgresMetadataIsFrozenAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgresSourceRelation source, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT state='Frozen' FROM {source.Metadata} WHERE id=1;", connection, transaction);
        return (bool?)await command.ExecuteScalarAsync(cancellationToken) == true;
    }

    private static async Task<bool> SqliteFenceObjectsExistAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='trigger' AND tbl_name='player_progress' AND name IN ('legacy_player_progress_frozen_insert','legacy_player_progress_frozen_update','legacy_player_progress_frozen_delete'));", connection, transaction);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<bool> PostgresFenceObjectsExistAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgresSourceRelation source, CancellationToken cancellationToken)
    {
        const string sql = "SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_trigger WHERE tgrelid=pg_catalog.to_regclass(@player) AND tgname='legacy_player_progress_frozen_write' AND NOT tgisinternal) OR EXISTS(SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname=@schema AND p.proname='reject_frozen_legacy_player_progress_write' AND p.pronargs=0);";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("player", source.PlayerProgress);
        command.Parameters.AddWithValue("schema", source.Schema);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static void AddSqliteOwner(SqliteCommand command, LegacySourceFenceOwner owner)
    {
        command.Parameters.AddWithValue("@operation", owner.OperationId.ToString("D"));
        command.Parameters.AddWithValue("@cutover", owner.CutoverPlanSha256);
        command.Parameters.AddWithValue("@logical", owner.LogicalId);
        command.Parameters.AddWithValue("@identity", owner.SourceIdentitySha256);
        command.Parameters.AddWithValue("@manifest", owner.SourceManifestSha256);
        command.Parameters.AddWithValue("@plan", owner.SourcePlanSha256);
    }

    private static void AddPostgresOwner(NpgsqlCommand command, LegacySourceFenceOwner owner)
    {
        command.Parameters.AddWithValue("operation", owner.OperationId);
        command.Parameters.AddWithValue("cutover", owner.CutoverPlanSha256);
        command.Parameters.AddWithValue("logical", owner.LogicalId);
        command.Parameters.AddWithValue("identity", owner.SourceIdentitySha256);
        command.Parameters.AddWithValue("manifest", owner.SourceManifestSha256);
        command.Parameters.AddWithValue("plan", owner.SourcePlanSha256);
    }

    private static async Task ExecuteSqliteAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new SqliteCommand(sql, connection, transaction);
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ExecutePostgresAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private SqliteConnection OpenSqlite() => new(new SqliteConnectionStringBuilder { DataSource = _sqlitePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private }.ToString());

    private void EnsureSqliteSourceIdentity(LegacySourceFenceOwner expected)
    {
        if (!Same(expected.SourceIdentitySha256, _configuredSourceIdentitySha256))
            throw new LegacyMigrationException("SourceIdentityConflict", "The SQLite source does not match the reviewed owner identity.");
    }

    private static bool Same(string expected, string actual) => string.Equals(expected, actual, StringComparison.Ordinal);
    private static string TriggerName(string createSql) => createSql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[2];
    private static bool SameSql(string left, string right) => NormalizeSql(left) == NormalizeSql(right);
    private static string NormalizeSql(string value) => string.Concat(value.Where(static c => !char.IsWhiteSpace(c))).TrimEnd(';').ToUpperInvariant();
    private static readonly string[] OwnershipColumnNames = ["operation_id", "cutover_plan_sha256", "logical_id", "source_identity_sha256", "source_manifest_sha256", "source_plan_sha256"];
}
