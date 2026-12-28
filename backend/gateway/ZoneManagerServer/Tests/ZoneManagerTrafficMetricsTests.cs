using System.Text;
using Prometheus;
using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

public sealed class ZoneManagerTrafficMetricsTests
{
    [Fact]
    public async Task RedisOperationsAreCollectedWithoutKeysOrConnectionStrings()
    {
        await using var container = new RedisBuilder("redis:7.4-alpine").Build();
        await container.StartAsync();
        using var connection = await ConnectionMultiplexer.ConnectAsync(container.GetConnectionString());
        var registry = Metrics.NewCustomRegistry();
        _ = new ZoneManagerTrafficMetrics(connection, registry);
        var before = connection.OperationCount;
        await connection.GetDatabase().StringSetAsync("private-test-key", "private-test-value");
        await connection.GetDatabase().StringGetAsync("private-test-key");
        await using var stream = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(stream);
        var text = Encoding.UTF8.GetString(stream.ToArray());
        Assert.True(connection.OperationCount >= before + 2);
        Assert.Contains("zonemanager_redis_connected 1", text);
        Assert.Contains($"zonemanager_redis_operations_total {connection.OperationCount}", text);
        Assert.DoesNotContain("private-test", text);
        Assert.DoesNotContain(container.GetConnectionString(), text);
    }
}
