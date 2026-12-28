using Prometheus;

namespace AuthServer;

/// <summary>認証処理と SQLite 操作を記録する Prometheus メトリクスです。</summary>
internal static class AuthMetrics
{
    internal static void Initialize() => Metrics.CreateGauge("auth_route_metrics_version", "Version of Auth route observations.").Set(1);
    // login SLO は 1.5s のため、1.0s で頭打ちだと histogram_quantile が違反を表現できない。
    // 内訳を見るための 2.5 / 5.0 まで伸ばしてある。
    private static readonly double[] OperationBuckets =
        [0.001, 0.0025, 0.005, 0.01, 0.02, 0.05, 0.1, 0.25, 0.5, 1.0, 1.5, 2.5, 5.0];

    internal static readonly Counter Operations = Metrics.CreateCounter(
        "auth_operations_total", "Login and registration operations by result.",
        new CounterConfiguration { LabelNames = ["operation", "outcome"] });
    internal static readonly Histogram OperationDuration = Metrics.CreateHistogram(
        "auth_operation_duration_seconds", "Login and registration operation duration.",
        new HistogramConfiguration { LabelNames = ["operation", "outcome"], Buckets = OperationBuckets });
    internal static readonly Histogram Pbkdf2Duration = Metrics.CreateHistogram(
        "auth_pbkdf2_duration_seconds", "PBKDF2 hash and verification duration.", Buckets());
    internal static readonly Histogram SqliteOperationDuration = Metrics.CreateHistogram(
        "auth_sqlite_operation_duration_seconds", "SQLite INSERT, SELECT, and UPDATE duration.",
        new HistogramConfiguration { LabelNames = ["operation"], Buckets = Buckets().Buckets });

    internal static void RecordOperation(string operation, string outcome, long startTimestamp)
    {
        Operations.WithLabels(operation, outcome).Inc();
        OperationDuration.WithLabels(operation, outcome).Observe(ElapsedSeconds(startTimestamp));
    }

    internal static double ElapsedSeconds(long startTimestamp)
        => (System.Diagnostics.Stopwatch.GetTimestamp() - startTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;

    private static HistogramConfiguration Buckets() => new()
    {
        Buckets = [0.001, 0.0025, 0.005, 0.01, 0.02, 0.05, 0.1, 0.25, 0.5, 1.0]
    };
}
