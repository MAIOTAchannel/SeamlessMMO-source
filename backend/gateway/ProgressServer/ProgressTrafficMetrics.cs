using System.Diagnostics.Metrics;
using Prometheus;

namespace Seamless.Progress;

/// <summary>
/// Npgsql の標準 Meter を、このサービス名付きプールだけに絞って制御パネル用 Prometheus 指標へ写す。
/// Meter は失敗分類を常に出さないため、操作数は outcome=observed としてのみ公開する。
/// </summary>
internal sealed class ProgressTrafficMetrics : IDisposable
{
    internal const string PoolName = "seamless-progress";
    private const string NpgsqlMeterName = "Npgsql";
    private const string OperationDurationName = "db.client.operation.duration";
    private const string BytesReadName = "db.client.operation.npgsql.bytes_read";
    private const string BytesWrittenName = "db.client.operation.npgsql.bytes_written";

    private readonly MeterListener _listener = new();
    private readonly Counter _commands;
    private readonly Counter _bytes;
    private readonly Histogram _duration;
    private readonly object _snapshotLock = new();
    private long _observedCommands;
    private long _readBytes;
    private long _writtenBytes;
    private long _durationCount;
    private double _durationSeconds;
    private int _disposed;

    internal ProgressTrafficMetrics(CollectorRegistry? registry = null)
    {
        MetricFactory factory = registry is null ? Metrics.DefaultFactory : Metrics.WithCustomRegistry(registry);
        _commands = factory.CreateCounter(
            "progress_postgres_commands_total",
            "PostgreSQL operations observed by Npgsql; source Meter does not classify outcomes.",
            new CounterConfiguration { LabelNames = ["outcome"] });
        _bytes = factory.CreateCounter(
            "progress_postgres_bytes_total",
            "PostgreSQL transport bytes observed from Npgsql.",
            new CounterConfiguration { LabelNames = ["direction"] });
        _duration = factory.CreateHistogram(
            "progress_postgres_duration_seconds",
            "PostgreSQL operation duration observed from Npgsql.",
            new HistogramConfiguration { Buckets = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10] });

        _listener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == NpgsqlMeterName &&
                instrument.Name is OperationDurationName or BytesReadName or BytesWrittenName)
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<double>(OnDoubleMeasurement);
        _listener.SetMeasurementEventCallback<long>(OnLongMeasurement);
        _listener.Start();
    }

    internal ProgressTrafficSnapshot Snapshot()
    {
        lock (_snapshotLock)
            return new(_observedCommands, _readBytes, _writtenBytes, _durationCount, _durationSeconds);
    }

    private void OnDoubleMeasurement(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? _)
    {
        if (instrument.Name != OperationDurationName || !HasProgressPool(tags) || !double.IsFinite(value) || value < 0)
            return;

        _commands.WithLabels("observed").Inc();
        _duration.Observe(value);
        lock (_snapshotLock)
        {
            _observedCommands++;
            _durationCount++;
            _durationSeconds += value;
        }
    }

    private void OnLongMeasurement(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? _)
    {
        if (value < 0 || !HasProgressPool(tags)) return;
        if (instrument.Name == BytesReadName)
        {
            _bytes.WithLabels("read").Inc(value);
            Interlocked.Add(ref _readBytes, value);
        }
        else if (instrument.Name == BytesWrittenName)
        {
            _bytes.WithLabels("write").Inc(value);
            Interlocked.Add(ref _writtenBytes, value);
        }
    }

    private static bool HasProgressPool(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        foreach (KeyValuePair<string, object?> tag in tags)
            if (tag.Key == "db.client.connection.pool.name" && string.Equals(tag.Value as string, PoolName, StringComparison.Ordinal))
                return true;
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _listener.Dispose();
    }
}

internal readonly record struct ProgressTrafficSnapshot(
    long ObservedCommands,
    long ReadBytes,
    long WrittenBytes,
    long DurationCount,
    double DurationSeconds);
