using GatewayServer;
using Npgsql;
using Seamless.Progress;
using Testcontainers.PostgreSql;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressCanonicalStartupTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    public Task InitializeAsync() => _postgres.StartAsync();
    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    [Fact]
    public async Task EmptyCanonicalTargetFailsWithoutCreatingSchema()
    {
        await using var database = new ProgressDatabase(_postgres.GetConnectionString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.InitializeAsync(default));
        await Assert.ThrowsAsync<NpgsqlException>(() => database.InitializeCanonicalAsync(Catalog(), CancellationToken.None));
        await using var connection = await database.OpenConnectionAsync(CancellationToken.None);
        await using var query = new NpgsqlCommand("SELECT count(*) FROM pg_namespace WHERE nspname='trade_proof';", connection);
        Assert.Equal(0L, await query.ExecuteScalarAsync());
        Assert.Equal(0, database.Generation);
        Assert.False(database.IsCatalogValidated);
    }

    [Theory]
    [InlineData("UPDATE trade_proof.progress_cutover_operation SET phase='Frozen';")]
    [InlineData("UPDATE trade_proof.progress_schema_state SET schema_version=1;")]
    [InlineData("DROP TABLE trade_proof.progress_schema_state;")]
    public async Task InvalidCanonicalTargetDoesNotAdvanceGenerationOrRepair(string damage)
    {
        await using var setup = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await setup.InitializeAsync(CancellationToken.None);
        await CanonicalCutoverFixture.ReadyAsync(setup);
        await using var connection = await setup.OpenConnectionAsync(CancellationToken.None);
        await using (var command = new NpgsqlCommand(damage, connection)) await command.ExecuteNonQueryAsync();
        await using var database = new ProgressDatabase(_postgres.GetConnectionString());
        await Assert.ThrowsAsync<NpgsqlException>(() => database.InitializeCanonicalAsync(Catalog(), CancellationToken.None));
        await using var generation = new NpgsqlCommand("SELECT generation FROM trade_proof.service_state WHERE id=1;", connection);
        Assert.Equal(setup.Generation, await generation.ExecuteScalarAsync());
        Assert.False(database.IsCatalogValidated);
        if (damage.StartsWith("DROP", StringComparison.Ordinal))
        {
            await using var missing = new NpgsqlCommand("SELECT to_regclass('trade_proof.progress_schema_state') IS NULL;", connection);
            Assert.Equal(true, await missing.ExecuteScalarAsync());
        }
    }

    [Fact]
    public async Task CompletedCanonicalTargetStartsAndExclusiveCutoverBlocksReadiness()
    {
        await using var setup = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await setup.InitializeAsync(CancellationToken.None);
        await CanonicalCutoverFixture.ReadyAsync(setup);
        await using var database = new ProgressDatabase(_postgres.GetConnectionString());
        await database.InitializeCanonicalAsync(Catalog(), CancellationToken.None);
        Assert.Equal(setup.Generation + 1, database.Generation);
        Assert.True(await database.IsRuntimeReadyAsync(CancellationToken.None));
        await using var connection = await setup.OpenConnectionAsync(CancellationToken.None);
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var fence = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@name,0));", connection, transaction))
        {
            fence.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
            await fence.ExecuteNonQueryAsync();
        }
        Assert.False(await database.IsRuntimeReadyAsync(CancellationToken.None));
        await transaction.RollbackAsync();
        Assert.True(await database.IsRuntimeReadyAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ProofInitializationRejectsReservedTargetBeforeChangingGeneration()
    {
        await using var setup = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await setup.InitializeAsync(CancellationToken.None);
        await CanonicalCutoverFixture.ReadyAsync(setup);
        await using var proof = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await Assert.ThrowsAsync<NpgsqlException>(() => proof.InitializeAsync(CancellationToken.None));
        await using var connection = await setup.OpenConnectionAsync(CancellationToken.None);
        await using var generation = new NpgsqlCommand("SELECT generation FROM trade_proof.service_state WHERE id=1;", connection);
        Assert.Equal(setup.Generation, await generation.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("ALTER TABLE trade_proof.progress_cutover_state RENAME TO damaged_cutover_state;", "ALTER TABLE trade_proof.damaged_cutover_state RENAME TO progress_cutover_state;")]
    [InlineData("UPDATE trade_proof.progress_schema_state SET schema_version=1;", "UPDATE trade_proof.progress_schema_state SET schema_version=6;")]
    [InlineData("UPDATE trade_proof.progress_cutover_operation SET phase='Frozen';", "UPDATE trade_proof.progress_cutover_operation SET phase='Completed';")]
    public async Task CommittedInvariantFailureRequiresRestartEvenAfterDefinitionIsRestored(string damage, string restore)
    {
        await using var database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(database, _postgres.GetConnectionString());
        Assert.True(await database.IsRuntimeReadyAsync(default));
        await using var connection = await database.OpenConnectionAsync(default);
        await using (var command = new NpgsqlCommand(damage, connection)) await command.ExecuteNonQueryAsync();
        Assert.False(await database.IsRuntimeReadyAsync(default));
        Assert.True(database.HasSchemaFailure);
        await using (var command = new NpgsqlCommand(restore, connection)) await command.ExecuteNonQueryAsync();
        Assert.False(await database.IsRuntimeReadyAsync(default));
        await using var restarted = new ProgressDatabase(_postgres.GetConnectionString());
        await restarted.InitializeCanonicalAsync(Catalog(), default);
        Assert.True(await restarted.IsRuntimeReadyAsync(default));
    }

    [Fact]
    public async Task TemporaryDatabaseOutageDoesNotLatchSchemaFailure()
    {
        await using PostgreSqlContainer postgres = await CreateAndStartPostgresWithFixedPortAsync();
        var settings = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString()) { Timeout = 1, CommandTimeout = 2 };
        await using var database = new ProgressDatabase(settings.ConnectionString);
        await CanonicalCutoverFixture.BootstrapAsync(database, postgres.GetConnectionString());
        Assert.True(await database.IsRuntimeReadyAsync(default));
        await postgres.StopAsync();
        Assert.False(await database.IsRuntimeReadyAsync(default));
        Assert.False(database.HasSchemaFailure);
        await postgres.StartAsync();
        Assert.Equal(settings.Port, postgres.GetMappedPublicPort(5432));
        using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!await database.IsRuntimeReadyAsync(recovery.Token))
        {
            Assert.False(database.HasSchemaFailure);
            await Task.Delay(100, recovery.Token);
        }
    }

    private static int ReservePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// ReservePort() で取った番号は取得直後に close されるため、コンテナが実際に bind するまでの
    /// 間だけ他プロセスに奪われる余地がある。「address already in use」系のコンテナ起動失敗だけを
    /// ポートを取り直して再試行する（MultiGatewayTestCluster と同じ対処）。
    /// </summary>
    private static async Task<PostgreSqlContainer> CreateAndStartPostgresWithFixedPortAsync()
    {
        const int maxAttempts = 5;
        for (int attempt = 1; ; attempt++)
        {
            var postgres = new PostgreSqlBuilder("postgres:16-alpine").WithPortBinding(ReservePort(), 5432).Build();
            try
            {
                await postgres.StartAsync();
                return postgres;
            }
            catch (Docker.DotNet.DockerApiException ex) when (attempt < maxAttempts && IsPortAlreadyInUse(ex))
            {
                await postgres.DisposeAsync();
            }
        }
    }

    private static bool IsPortAlreadyInUse(Docker.DotNet.DockerApiException ex)
        => ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("port is already allocated", StringComparison.OrdinalIgnoreCase);

    private static ItemCatalog Catalog()
    {
        Assert.True(ItemCatalog.TryParse("""{"startingGold":0,"startingItems":[],"items":[],"recipes":[]}""", out var catalog, out var error), error);
        return catalog;
    }
}
