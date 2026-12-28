using Prometheus;
using StackExchange.Redis;

/// <summary>Redis 接続が実行した操作数と接続状態だけを公開し、キーや接続文字列を記録しません。</summary>
internal sealed class ZoneManagerTrafficMetrics
{
    private readonly IConnectionMultiplexer _connection;
    private readonly Gauge _operations;
    private readonly Gauge _connected;

    internal ZoneManagerTrafficMetrics(IConnectionMultiplexer connection, CollectorRegistry? registry = null)
    {
        _connection = connection;
        registry ??= Metrics.DefaultRegistry;
        var factory = Metrics.WithCustomRegistry(registry);
        _operations = factory.CreateGauge("zonemanager_redis_operations_total",
            "Cumulative Redis multiplexer operations, including registry, lease and monitoring reads; not network bytes.");
        _connected = factory.CreateGauge("zonemanager_redis_connected", "Whether the Redis multiplexer currently has a connection.");
        registry.AddBeforeCollectCallback(Collect);
    }

    private void Collect()
    {
        try
        {
            _operations.Set(_connection.OperationCount);
            _connected.Set(_connection.IsConnected ? 1 : 0);
        }
        catch (ObjectDisposedException) { _connected.Set(0); }
    }
}
