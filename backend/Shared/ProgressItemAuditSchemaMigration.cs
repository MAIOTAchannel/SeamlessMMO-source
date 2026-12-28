using Npgsql;
namespace Seamless.Progress;

/// <summary>Explicit V6 -> V7 migration under the same exclusive cutover gate as canonical migrations.</summary>
internal static class ProgressItemAuditSchemaMigration
{
    internal static async Task MigrateAsync(string connectionString, string expectedDatabase, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectedDatabase) || expectedDatabase.Length > 128)
            throw new InvalidOperationException("ItemAuditDatabaseNotConfigured");
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(ct);
        await using (var boundary = new NpgsqlCommand("SELECT current_database();", connection))
            if (await boundary.ExecuteScalarAsync(ct) is not string actual || actual != expectedDatabase)
                throw new InvalidOperationException("ItemAuditDatabaseBoundaryMismatch");
        await using (var gate = new NpgsqlCommand("SELECT pg_catalog.pg_try_advisory_lock(pg_catalog.hashtextextended(@name,0));", connection))
        {
            gate.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
            if (await gate.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("ItemAuditCutoverBusy");
        }
        await using var transaction = await connection.BeginTransactionAsync(ct);
        if (await ProgressSchemaInspector.ValidateAsync(connection, transaction, ProgressCanonicalSchema.V7, ct))
            return; // Exact already-committed target; read-only idempotent retry.
        if (!await ProgressSchemaInspector.ValidateAsync(connection, transaction, ProgressCanonicalSchema.V6, ct))
            throw new InvalidOperationException("ItemAuditUpgradeSourceMismatch");
        await using (var readiness = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM trade_proof.progress_cutover_state c
                JOIN trade_proof.progress_cutover_operation o ON o.id=c.id
                WHERE c.id=1 AND c.state='Ready' AND o.phase='Completed' AND c.source_manifest_sha256=o.batch_manifest_sha256)
                AND EXISTS(SELECT 1 FROM trade_proof.guild_cutover_state WHERE id=1 AND state='Ready')
                AND NOT EXISTS(SELECT 1 FROM trade_proof.player_zone_placement WHERE state IN ('Prepared','Active'));
            """, connection, transaction))
            if (await readiness.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("ItemAuditCutoverNotDrained");
        await using (var ddl = new NpgsqlCommand(ProgressCanonicalSchema.V7.UpgradeFromPreviousSql!, connection, transaction))
            await ddl.ExecuteNonQueryAsync(ct);
        if (!await ProgressSchemaInspector.ValidateDefinitionAsync(connection, transaction, ProgressCanonicalSchema.V7, ct))
            throw new InvalidOperationException("ItemAuditTargetDefinitionMismatch");
        await using (var state = new NpgsqlCommand("""
            UPDATE trade_proof.service_state SET generation=generation+1 WHERE id=1 AND generation<9223372036854775807;
            UPDATE trade_proof.progress_schema_state SET schema_version=7,schema_fingerprint=@fingerprint,applied_at=pg_catalog.clock_timestamp() WHERE id=1;
            """, connection, transaction))
        {
            state.Parameters.AddWithValue("fingerprint", ProgressCanonicalSchema.V7.ExpectedFingerprint);
            if (await state.ExecuteNonQueryAsync(ct) != 2) throw new InvalidOperationException("ItemAuditMigrationStateMismatch");
        }
        if (!await ProgressSchemaInspector.ValidateAsync(connection, transaction, ProgressCanonicalSchema.V7, ct))
            throw new InvalidOperationException("ItemAuditTargetDefinitionMismatch");
        await transaction.CommitAsync(ct);
    }
}
