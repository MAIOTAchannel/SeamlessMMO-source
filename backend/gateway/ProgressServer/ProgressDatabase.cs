using Npgsql;

namespace Seamless.Progress;

internal sealed class ProgressDatabase : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private int _catalogValidationState;
    private int _schemaFailure;
    internal ProgressRuntimeMode Mode { get; }
    internal ProgressSchemaDescriptor CanonicalSchema { get; private set; } = ProgressCanonicalSchema.V6;
    internal bool HasSchemaFailure => Volatile.Read(ref _schemaFailure) != 0;
    internal void MarkSchemaInvalid() => Interlocked.Exchange(ref _schemaFailure, 1);
    internal long Generation { get; private set; }
    internal bool IsCatalogValidated => Volatile.Read(ref _catalogValidationState) == 1;
    internal bool HasCatalogFailure => Volatile.Read(ref _catalogValidationState) == 2;
    internal void MarkCatalogValidated() => Interlocked.CompareExchange(ref _catalogValidationState, 1, 0);
    internal void MarkCatalogInvalid() => Interlocked.Exchange(ref _catalogValidationState, 2);

    internal ProgressSaveMetrics SaveMetrics { get; }

    internal ProgressDatabase(string connectionString, ProgressRuntimeMode mode = ProgressRuntimeMode.Canonical, ProgressSaveMetrics? saveMetrics = null)
    {
        Mode = mode;
        SaveMetrics = saveMetrics ?? ProgressSaveMetrics.Default;
        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString)
        {
            Name = ProgressTrafficMetrics.PoolName
        };
        _dataSource = dataSourceBuilder.Build();
    }

    internal void ObserveDatabaseFailure(NpgsqlException exception)
    {
        if (exception is PostgresException postgres && postgres.SqlState is "42P01" or "42703" or "42804" or "23502" or "23503" or "23514")
            Interlocked.Exchange(ref _schemaFailure, 1);
    }
    internal ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken) => _dataSource.OpenConnectionAsync(cancellationToken);

    internal async Task<bool> IsCurrentGenerationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using NpgsqlConnection connection = await OpenConnectionAsync(cancellationToken);
            await using NpgsqlCommand command = new(
                "SELECT generation FROM trade_proof.service_state WHERE id=1;", connection);
            object? current = await command.ExecuteScalarAsync(cancellationToken);
            if (current is not long generation)
            {
                MarkSchemaInvalid();
                return false;
            }
            return generation == Generation;
        }
        catch (NpgsqlException exception) { ObserveDatabaseFailure(exception); return false; }
        catch (InvalidCastException) { MarkSchemaInvalid(); return false; }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return false;
        }
    }

    internal async Task EnsureCurrentGenerationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using NpgsqlCommand command = new("SELECT generation FROM trade_proof.service_state WHERE id=1 FOR SHARE;", connection, transaction);
        object? current = await command.ExecuteScalarAsync(ct);
        if (current is not long generation)
        {
            MarkSchemaInvalid();
            throw new NpgsqlException("Progress service generation is missing or has an invalid type.");
        }
        if (generation != Generation)
            throw new NpgsqlException("Progress service generation changed.");
    }

    internal async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (Mode != ProgressRuntimeMode.IsolatedProof) throw new InvalidOperationException("Automatic schema initialization requires IsolatedProof mode.");
        await using NpgsqlConnection connection = await OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await ProgressRuntimeGate.TryEnterAsync(connection, transaction, cancellationToken) ||
            Mode == ProgressRuntimeMode.IsolatedProof && !await ProgressRuntimeGate.IsProofTargetAsync(connection, transaction, cancellationToken))
            throw new NpgsqlException("Proof target is reserved for cutover.");
        await ExecuteAsync(connection, transaction, Schema, cancellationToken);
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.service_state (id, generation) VALUES (1, 0) ON CONFLICT (id) DO NOTHING;", cancellationToken);
        await using (NpgsqlCommand command = new("UPDATE trade_proof.service_state SET generation = generation + 1 WHERE id = 1 RETURNING generation;", connection, transaction))
            Generation = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        await transaction.CommitAsync(cancellationToken);
    }

    internal async Task<bool> IsRuntimeReadyAsync(CancellationToken ct)
    {
        if (!IsCatalogValidated || HasSchemaFailure) return false;
        try
        {
            await using NpgsqlConnection connection = await OpenConnectionAsync(ct);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
            if (!await ProgressRuntimeGate.TryEnterAsync(connection, transaction, ct) ||
                !await ProgressRuntimeGate.AllowsAsync(this, connection, transaction, ct)) return false;
            await using var generation = new NpgsqlCommand("SELECT generation FROM trade_proof.service_state WHERE id=1;", connection, transaction);
            object? current = await generation.ExecuteScalarAsync(ct);
            if (current is not long value)
            {
                MarkSchemaInvalid();
                return false;
            }
            return value == Generation;
        }
        catch (NpgsqlException exception) { ObserveDatabaseFailure(exception); return false; }
        catch (InvalidCastException) { MarkSchemaInvalid(); return false; }
        catch (ObjectDisposedException) { return false; }
    }

    internal async Task InitializeCanonicalAsync(GatewayServer.ItemCatalog catalog, CancellationToken ct)
    {
        if (Mode != ProgressRuntimeMode.Canonical) throw new InvalidOperationException("Canonical mode is required.");
        await using NpgsqlConnection connection = await OpenConnectionAsync(ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
        var descriptor = await ProgressSchemaInspector.ReadRuntimeDescriptorAsync(connection, transaction, ct)
            ?? throw new NpgsqlException("Canonical schema version is unsupported.");
        if (!await ProgressRuntimeGate.TryEnterAsync(connection, transaction, ct) ||
            !await ProgressSchemaInspector.ValidateAsync(connection, transaction, descriptor, ct) ||
            !await ProgressCutoverReadiness.IsReadyAsync(connection, transaction, ct) ||
            !await CatalogStateValidation.CheckRowsAsync(connection, transaction, catalog, null, ct))
            throw new NpgsqlException("Canonical startup validation failed.");
        long nextGeneration;
        await using (var generation = new NpgsqlCommand("UPDATE trade_proof.service_state SET generation=generation+1 WHERE id=1 RETURNING generation;", connection, transaction))
        {
            object? value = await generation.ExecuteScalarAsync(ct);
            if (value is not long known) throw new NpgsqlException("Service generation is missing.");
            nextGeneration = known;
        }
        if (!await ProgressSchemaInspector.ValidateAsync(connection, transaction, descriptor, ct) ||
            !await ProgressCutoverReadiness.IsReadyAsync(connection, transaction, ct))
            throw new NpgsqlException("Canonical startup validation changed.");
        await transaction.CommitAsync(ct);
        Generation = nextGeneration;
        CanonicalSchema = descriptor;
        MarkCatalogValidated();
    }

    internal static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static readonly string Schema = ProgressCanonicalSchema.BaseSql;

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}
