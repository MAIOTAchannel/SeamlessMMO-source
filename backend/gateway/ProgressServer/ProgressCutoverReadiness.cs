using Npgsql;

namespace Seamless.Progress;

/// <summary>移行の確定済み状態だけを読み、runtimeから移行状態を作成・修復しない。</summary>
internal static class ProgressCutoverReadiness
{
    internal static async Task<bool> IsReadyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        CancellationToken cancellationToken, bool throwDatabaseErrors = false)
    {
        try
        {
            // Importer locks cutover before player rows. Never take a cutover row lock from a runtime user transaction.
            await using NpgsqlCommand command = new("""
                SELECT EXISTS (
                  SELECT 1 FROM trade_proof.progress_cutover_state s
                  JOIN trade_proof.progress_cutover_operation o ON o.id=s.id
                  WHERE s.id=1 AND s.state='Ready' AND o.phase='Completed'
                    AND s.source_manifest_sha256 ~ '^[0-9a-f]{64}$'
                    AND o.batch_manifest_sha256=s.source_manifest_sha256);
                """, connection, transaction);
            return await command.ExecuteScalarAsync(cancellationToken) is true;
        }
        catch (NpgsqlException) when (!throwDatabaseErrors) { return false; }
    }
}
