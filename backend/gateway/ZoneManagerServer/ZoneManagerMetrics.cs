using Prometheus;

/// <summary>ZoneManager の割当とレジストリ状態を記録する Prometheus メトリクスです。</summary>
internal static class ZoneManagerMetrics
{
    internal static readonly Histogram GetZoneDuration = Metrics.CreateHistogram(
        "zonemanager_getzone_duration_seconds", "GetZone request duration.", Buckets());
    internal static readonly Histogram GlobalLockWaitDuration = Metrics.CreateHistogram(
        "zonemanager_global_lock_wait_duration_seconds", "Wait time to acquire the GetZone global assignment lock.", Buckets());
    internal static readonly Gauge RegisteredZones = Metrics.CreateGauge(
        "zonemanager_registered_zones", "Registered zone server entries, including expired entries before cleanup.");
    internal static readonly Counter Heartbeats = Metrics.CreateCounter(
        "zonemanager_heartbeats_total", "Received zone heartbeat updates.");
    internal static readonly Counter ExpiredZones = Metrics.CreateCounter(
        "zonemanager_expired_zones_total", "Zone registry entries removed after heartbeat expiry.");

    internal static double ElapsedSeconds(long startTimestamp)
        => (System.Diagnostics.Stopwatch.GetTimestamp() - startTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;

    private static HistogramConfiguration Buckets() => new()
    {
        Buckets = [0.001, 0.0025, 0.005, 0.01, 0.02, 0.05, 0.1, 0.25, 0.5, 1.0]
    };
}
