using Npgsql;
using Seamless.Progress;

MigrationCommand command = Parse(args);
if (command == MigrationCommand.Invalid)
{
    Console.Error.WriteLine("Usage: ProgressSchemaMigration status [--expect-version 1|2|3|4|5|6|7]|apply [--to-version 2|3|4|5|6|7]");
    return 2;
}
string? connectionString = Environment.GetEnvironmentVariable("PROGRESS_POSTGRES_CONNECTION_STRING");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("ConnectionSettingRequired");
    return 2;
}

try
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    CancellationToken ct = deadline.Token;
    var settings = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
    await using var connection = new NpgsqlConnection(settings.ConnectionString);
    await connection.OpenAsync(ct);
    if (connection.PostgreSqlVersion.Major != 16)
    {
        Console.Error.WriteLine("PostgreSqlVersionMismatch");
        return 1;
    }
    if (command is MigrationCommand.StatusV1 or MigrationCommand.StatusV2 or MigrationCommand.StatusV3 or MigrationCommand.StatusV4 or MigrationCommand.StatusV5 or MigrationCommand.StatusV6 or MigrationCommand.StatusV7)
    {
        ProgressSchemaDescriptor descriptor = command switch
        {
            MigrationCommand.StatusV1 => ProgressCanonicalSchema.V1,
            MigrationCommand.StatusV2 => ProgressCanonicalSchema.V2,
            MigrationCommand.StatusV3 => ProgressCanonicalSchema.V3,
            MigrationCommand.StatusV4 => ProgressCanonicalSchema.V4,
            MigrationCommand.StatusV5 => ProgressCanonicalSchema.V5,
            MigrationCommand.StatusV6 => ProgressCanonicalSchema.V6,
            _ => ProgressCanonicalSchema.V7
        };
        bool ready = await ProgressSchemaInspector.ValidateAsync(connection, null, descriptor, ct);
        Console.WriteLine(ready ? "SchemaReady" : "SchemaMismatch");
        return ready ? 0 : 1;
    }

    if (command == MigrationCommand.ApplyV7)
    {
        await ProgressItemAuditSchemaMigration.MigrateAsync(connectionString, settings.Database!, ct);
        Console.WriteLine("SchemaReady");
        return 0;
    }

    await using (var gate = new NpgsqlCommand("SELECT pg_catalog.pg_try_advisory_lock(pg_catalog.hashtextextended(@name,0));", connection))
    {
        gate.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
        if (await gate.ExecuteScalarAsync(ct) is not true)
        {
            Console.Error.WriteLine("CutoverBusy");
            return 1;
        }
    }
    await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
    await using (var searchPath = new NpgsqlCommand("SET LOCAL search_path = pg_catalog;", connection, transaction))
        await searchPath.ExecuteNonQueryAsync(ct);
    bool hasMetadata;
    await using (var metadata = new NpgsqlCommand("SELECT pg_catalog.to_regclass('trade_proof.progress_schema_state') IS NOT NULL;", connection, transaction))
        hasMetadata = await metadata.ExecuteScalarAsync(ct) is true;

    if (command == MigrationCommand.ApplyV1)
    {
        if (hasMetadata)
        {
            bool matches = await ProgressSchemaInspector.ValidateAsync(connection, transaction, ProgressCanonicalSchema.V1, ct);
            Console.WriteLine(matches ? "SchemaReady" : "SchemaMismatch");
            return matches ? 0 : 1;
        }
        if (await ProgressSchemaInspector.HasUnexpectedObjectsAsync(connection, transaction, ct, requireEmpty: true))
        {
            Console.Error.WriteLine("EmptyTargetRequired");
            return 1;
        }
        await using (var ddl = new NpgsqlCommand(ProgressCanonicalSchema.V1.FullSql, connection, transaction))
            await ddl.ExecuteNonQueryAsync(ct);
        if (!await ProgressSchemaInspector.ValidateDefinitionAsync(connection, transaction, ProgressCanonicalSchema.V1, ct))
        {
            Console.Error.WriteLine("SchemaDefinitionMismatch");
            return 1;
        }
        await InsertSchemaStateAsync(connection, transaction, ProgressCanonicalSchema.V1, ct);
        await transaction.CommitAsync(ct);
        Console.WriteLine("SchemaApplied");
        return 0;
    }

    ProgressSchemaDescriptor sourceDescriptor = command switch
    {
        MigrationCommand.ApplyV2 => ProgressCanonicalSchema.V1,
        MigrationCommand.ApplyV3 => ProgressCanonicalSchema.V2,
        MigrationCommand.ApplyV4 => ProgressCanonicalSchema.V3,
        MigrationCommand.ApplyV5 => ProgressCanonicalSchema.V4,
        _ => ProgressCanonicalSchema.V5,
    };
    ProgressSchemaDescriptor targetDescriptor = command switch
    {
        MigrationCommand.ApplyV2 => ProgressCanonicalSchema.V2,
        MigrationCommand.ApplyV3 => ProgressCanonicalSchema.V3,
        MigrationCommand.ApplyV4 => ProgressCanonicalSchema.V4,
        MigrationCommand.ApplyV5 => ProgressCanonicalSchema.V5,
        _ => ProgressCanonicalSchema.V6,
    };

    // An uncertain prior COMMIT converges to the strict target no-op before source preflight.
    if (hasMetadata && await ProgressSchemaInspector.ValidateAsync(connection, transaction, targetDescriptor, ct))
    {
        Console.WriteLine("SchemaReady");
        return 0;
    }
    if (!hasMetadata)
    {
        Console.Error.WriteLine("UpgradeSourceRequired");
        return 1;
    }
    if (!await ProgressSchemaInspector.ValidateAsync(connection, transaction, sourceDescriptor, ct))
    {
        Console.Error.WriteLine("SchemaMismatch");
        return 1;
    }
    if (!await IsReadyCompletedWithMatchingBatchAsync(connection, transaction, ct))
    {
        Console.Error.WriteLine("CutoverStateRequired");
        return 1;
    }
    if ((command == MigrationCommand.ApplyV4 || command == MigrationCommand.ApplyV5 || command == MigrationCommand.ApplyV6) && !await IsGuildCutoverReadyAsync(connection, transaction, ct))
    {
        Console.Error.WriteLine("GuildCutoverStateRequired");
        return 1;
    }
    if (await HasOpenPlacementsAsync(connection, transaction, ct))
    {
        Console.Error.WriteLine("PlacementDrainRequired");
        return 1;
    }
    await using (var ddl = new NpgsqlCommand(targetDescriptor.UpgradeFromPreviousSql!, connection, transaction))
        await ddl.ExecuteNonQueryAsync(ct);
    if (command == MigrationCommand.ApplyV3)
    {
        await using var pending = new NpgsqlCommand("INSERT INTO trade_proof.guild_cutover_state(id,state,operation_id,source_manifest_sha256,batch_manifest_sha256,started_at,ready_at) VALUES(1,'Pending',NULL,NULL,NULL,NULL,NULL);", connection, transaction);
        await pending.ExecuteNonQueryAsync(ct);
    }
    if (!await ProgressSchemaInspector.ValidateDefinitionAsync(connection, transaction, targetDescriptor, ct))
    {
        Console.Error.WriteLine("SchemaDefinitionMismatch");
        return 1;
    }
    await using (var generation = new NpgsqlCommand("UPDATE trade_proof.service_state SET generation=generation+1 WHERE id=1 AND generation < 9223372036854775807;", connection, transaction))
        if (await generation.ExecuteNonQueryAsync(ct) != 1)
        {
            Console.Error.WriteLine("GenerationExhausted");
            return 1;
        }
    await using (var state = new NpgsqlCommand("UPDATE trade_proof.progress_schema_state SET schema_version=@version,schema_fingerprint=@fingerprint,applied_at=pg_catalog.clock_timestamp() WHERE id=1;", connection, transaction))
    {
        state.Parameters.AddWithValue("version", targetDescriptor.Version);
        state.Parameters.AddWithValue("fingerprint", targetDescriptor.ExpectedFingerprint);
        if (await state.ExecuteNonQueryAsync(ct) != 1)
        {
            Console.Error.WriteLine("SchemaMigrationStateMismatch");
            return 1;
        }
    }
    await transaction.CommitAsync(ct);
    Console.WriteLine("SchemaUpgraded");
    return 0;
}
catch (Exception exception) when (exception is NpgsqlException or OperationCanceledException or ArgumentException or InvalidOperationException)
{
    Console.Error.WriteLine("SchemaUnavailable");
    return 3;
}

static MigrationCommand Parse(string[] arguments) => arguments switch
{
    ["status"] => MigrationCommand.StatusV1,
    ["status", "--expect-version", "1"] => MigrationCommand.StatusV1,
    ["status", "--expect-version", "2"] => MigrationCommand.StatusV2,
    ["status", "--expect-version", "3"] => MigrationCommand.StatusV3,
    ["status", "--expect-version", "4"] => MigrationCommand.StatusV4,
    ["status", "--expect-version", "5"] => MigrationCommand.StatusV5,
    ["status", "--expect-version", "6"] => MigrationCommand.StatusV6,
    ["status", "--expect-version", "7"] => MigrationCommand.StatusV7,
    ["apply"] => MigrationCommand.ApplyV1,
    ["apply", "--to-version", "2"] => MigrationCommand.ApplyV2,
    ["apply", "--to-version", "3"] => MigrationCommand.ApplyV3,
    ["apply", "--to-version", "4"] => MigrationCommand.ApplyV4,
    ["apply", "--to-version", "5"] => MigrationCommand.ApplyV5,
    ["apply", "--to-version", "6"] => MigrationCommand.ApplyV6,
    ["apply", "--to-version", "7"] => MigrationCommand.ApplyV7,
    _ => MigrationCommand.Invalid
};

static async Task InsertSchemaStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProgressSchemaDescriptor descriptor, CancellationToken ct)
{
    await using var state = new NpgsqlCommand("INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,@version,@fingerprint,16); INSERT INTO trade_proof.service_state(id,generation) VALUES(1,0);", connection, transaction);
    state.Parameters.AddWithValue("version", descriptor.Version);
    state.Parameters.AddWithValue("fingerprint", descriptor.ExpectedFingerprint);
    await state.ExecuteNonQueryAsync(ct);
}

static async Task<bool> IsReadyCompletedWithMatchingBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
{
    await using var command = new NpgsqlCommand("""
        SELECT c.state,o.phase,c.source_manifest_sha256=o.batch_manifest_sha256
        FROM trade_proof.progress_cutover_state c
        JOIN trade_proof.progress_cutover_operation o ON o.id=1
        WHERE c.id=1;
        """, connection, transaction);
    await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
    return await reader.ReadAsync(ct) && reader.GetString(0) == "Ready" && reader.GetString(1) == "Completed" && reader.GetBoolean(2);
}

static async Task<bool> HasOpenPlacementsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
{
    await using var command = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM trade_proof.player_zone_placement WHERE state IN ('Prepared','Active'));", connection, transaction);
    return await command.ExecuteScalarAsync(ct) is true;
}

static async Task<bool> IsGuildCutoverReadyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
{
    await using var command = new NpgsqlCommand("SELECT state='Ready' FROM trade_proof.guild_cutover_state WHERE id=1 FOR UPDATE;", connection, transaction);
    return await command.ExecuteScalarAsync(ct) is true;
}

enum MigrationCommand { Invalid, StatusV1, StatusV2, StatusV3, StatusV4, StatusV5, StatusV6, StatusV7, ApplyV1, ApplyV2, ApplyV3, ApplyV4, ApplyV5, ApplyV6, ApplyV7 }
