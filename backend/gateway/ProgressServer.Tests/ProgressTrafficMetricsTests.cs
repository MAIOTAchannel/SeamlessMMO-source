using System.Text;
using Npgsql;
using Prometheus;
using Seamless.Progress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressTrafficMetricsTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();

    public Task InitializeAsync() => _postgres.StartAsync();
    public async Task DisposeAsync() => await _postgres.DisposeAsync();

    [Fact]
    public async Task NamedProgressPoolExportsActualNpgsqlSuccessFailureDurationAndTransportBytes()
    {
        CollectorRegistry registry = Metrics.NewCustomRegistry();
        using var metrics = new ProgressTrafficMetrics(registry);
        await using var database = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(CancellationToken.None);

        await using (var create = new NpgsqlCommand("CREATE TEMP TABLE traffic_metric_probe (payload text NOT NULL);", connection))
            await create.ExecuteNonQueryAsync();
        string payload = new('x', 64 * 1024);
        await using (var insert = new NpgsqlCommand("INSERT INTO traffic_metric_probe(payload) VALUES (@payload);", connection))
        {
            insert.Parameters.AddWithValue("payload", payload);
            Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        }
        await using (var read = new NpgsqlCommand("SELECT payload FROM traffic_metric_probe;", connection))
            Assert.Equal(payload, await read.ExecuteScalarAsync());
        ProgressTrafficSnapshot afterSuccessfulQueries = await WaitForSnapshotAsync(metrics, 1);
        Assert.True(afterSuccessfulQueries.ReadBytes > 0);
        Assert.True(afterSuccessfulQueries.WrittenBytes > 0);

        await using (var failed = new NpgsqlCommand("SELECT * FROM traffic_metric_missing_table;", connection))
            await Assert.ThrowsAsync<PostgresException>(() => failed.ExecuteNonQueryAsync());
        ProgressTrafficSnapshot afterFailedQuery = await WaitForSnapshotAsync(metrics, afterSuccessfulQueries.ObservedCommands + 1);
        Assert.True(afterFailedQuery.DurationCount >= afterFailedQuery.ObservedCommands);
        Assert.True(afterFailedQuery.DurationSeconds >= 0);

        string exposition = await ScrapeAsync(registry);
        Assert.Contains("progress_postgres_commands_total{outcome=\"observed\"}", exposition, StringComparison.Ordinal);
        Assert.Contains("progress_postgres_bytes_total{direction=\"read\"}", exposition, StringComparison.Ordinal);
        Assert.Contains("progress_postgres_bytes_total{direction=\"write\"}", exposition, StringComparison.Ordinal);
        Assert.Contains("progress_postgres_duration_seconds_count", exposition, StringComparison.Ordinal);
        Assert.DoesNotContain("pool.name", exposition, StringComparison.Ordinal);
        Assert.DoesNotContain("error.type", exposition, StringComparison.Ordinal);
        Assert.DoesNotContain("traffic_metric_probe", exposition, StringComparison.Ordinal);
        Assert.DoesNotContain("seamless-progress", exposition, StringComparison.Ordinal);
    }

    private static async Task<ProgressTrafficSnapshot> WaitForSnapshotAsync(ProgressTrafficMetrics metrics, long minimumObservedCommands)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            ProgressTrafficSnapshot snapshot = metrics.Snapshot();
            if (snapshot.ObservedCommands >= minimumObservedCommands && snapshot.ReadBytes > 0 && snapshot.WrittenBytes > 0)
                return snapshot;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Npgsql metrics were not fully observed: {metrics.Snapshot()}");
    }

    private static async Task<string> ScrapeAsync(CollectorRegistry registry)
    {
        await using var output = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(output);
        return Encoding.UTF8.GetString(output.ToArray());
    }
}
