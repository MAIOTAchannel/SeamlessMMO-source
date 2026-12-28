using Npgsql;

namespace Seamless.Progress;

internal static class ProgressRuntimeGate
{
    // Acquire before any user lock. Failure still permits looking up an exact recorded result, but never a new write.
    internal static async Task<bool> TryEnterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT pg_catalog.pg_try_advisory_xact_lock_shared(pg_catalog.hashtextextended(@name,0));", connection, transaction);
        command.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    internal static async Task<bool> AllowsAsync(ProgressDatabase database, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
    {
        if (database.HasSchemaFailure || database.HasCatalogFailure) return false;
        try
        {
            if (database.Mode == ProgressRuntimeMode.IsolatedProof)
                return await IsProofTargetAsync(connection, transaction, ct);
            bool ready = await HasRecordedVersionAsync(connection, transaction, database.CanonicalSchema, ct) &&
                await ProgressCutoverReadiness.IsReadyAsync(connection, transaction, ct, throwDatabaseErrors: true);
            if (!ready) database.MarkSchemaInvalid();
            return ready;
        }
        catch (NpgsqlException exception) { database.ObserveDatabaseFailure(exception); return false; }
        catch (InvalidCastException) { database.MarkSchemaInvalid(); return false; }
    }

    internal static async Task<bool> IsProofTargetAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
    {
        await using (var exists = new NpgsqlCommand("SELECT pg_catalog.to_regclass('trade_proof.progress_cutover_operation') IS NOT NULL;", connection, transaction))
            if (await exists.ExecuteScalarAsync(ct) is not true) return true;
        await using var operation = new NpgsqlCommand("SELECT NOT EXISTS(SELECT 1 FROM trade_proof.progress_cutover_operation);", connection, transaction);
        return await operation.ExecuteScalarAsync(ct) is true;
    }

    internal static Task<bool> HasRecordedVersionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct) =>
        HasRecordedVersionAsync(connection, transaction, ProgressCanonicalSchema.V1, ct);
    internal static async Task<bool> HasRecordedVersionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, ProgressSchemaDescriptor descriptor, CancellationToken ct)
    {
        await using (var exists = new NpgsqlCommand("SELECT pg_catalog.to_regclass('trade_proof.progress_schema_state') IS NOT NULL;", connection, transaction))
            if (await exists.ExecuteScalarAsync(ct) is not true) return false;
        await using var state = new NpgsqlCommand("SELECT schema_version,schema_fingerprint,postgres_major FROM trade_proof.progress_schema_state WHERE id=1;", connection, transaction);
        await using NpgsqlDataReader reader = await state.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && reader.GetInt32(0) == descriptor.Version &&
            reader.GetString(1) == descriptor.ExpectedFingerprint && reader.GetInt32(2) == 16;
    }
}
