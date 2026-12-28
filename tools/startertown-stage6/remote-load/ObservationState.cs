namespace StarterTown.RemoteLoad;

internal sealed record ZoneObservation(int ZoneId, long SampleCount, long WindowSampleCount, long CounterResets,
    long TickAdvances, double? FirstTicks, double? LastTicks, string? Failure);

/// <summary>Missing or restarted collectors cannot turn a zero-sample observation into completion.</summary>
internal sealed class ObservationState
{
    private sealed class Entry
    {
        internal MetricSample? Latest;
        internal long Samples, WindowSamples, Resets, TickAdvances;
        internal double? FirstTicks;
        internal string? Failure;
    }
    private readonly Dictionary<int, Entry> _zones = new() { [21] = new(), [22] = new(), [23] = new(), [24] = new() };
    internal string? Failure => _zones.Values.Select(z => z.Failure).FirstOrDefault(f => f != null);

    internal void Add(MetricSample sample, bool window)
    {
        var z = _zones[sample.ZoneId];
        z.Samples++; if (window) z.WindowSamples++;
        if (!sample.Valid || sample.Values == null) { z.Failure ??= sample.Failure ?? "MetricsMissing"; z.Latest = sample; return; }
        if (z.Latest is { Valid: true, Values: { } previous })
        {
            foreach ((string key, double old) in previous.Where(v => v.Key.Split('{')[0].EndsWith("_total")))
            {
                if (!sample.Values.TryGetValue(key, out double current)) z.Failure ??= "MetricsCounterSeriesMissing";
                else if (current < old) { z.Resets++; z.Failure ??= "MetricsCounterReset"; }
            }
            if (window)
            {
                if (sample.Values["zoneserver_ticks_total"] > previous["zoneserver_ticks_total"]) z.TickAdvances++;
                else z.Failure ??= "ZoneTicksStalled";
            }
        }
        z.FirstTicks ??= sample.Values["zoneserver_ticks_total"];
        z.Latest = sample;
        if (window && sample.Values["zoneserver_active_players"] != 2) z.Failure ??= "UnexpectedZoneOccupancy";
    }

    internal bool PreflightReady(DateTimeOffset now) => Failure == null && _zones.Values.All(z => z.Latest is { Valid: true, Values: { } values } latest &&
        (now - latest.AtUtc).TotalSeconds <= 12 && values["zoneserver_active_players"] == 2);
    internal bool AllPlayers(int expected, DateTimeOffset after) => Failure == null && _zones.Values.All(z => z.Latest is { Valid: true, Values: { } values } latest && latest.AtUtc >= after && values["zoneserver_active_players"] == expected);

    internal void CheckFresh(DateTimeOffset now)
    {
        foreach (var z in _zones.Values)
            if (z.Latest == null || (now - z.Latest.AtUtc).TotalSeconds > 12) z.Failure ??= "MetricsObservationGap";
    }

    internal void ValidateWindow()
    {
        foreach (var z in _zones.Values)
            if (z.WindowSamples < 1 || z.TickAdvances < 1) z.Failure ??= "InsufficientWindowSamples";
    }

    internal ZoneObservation[] Results() => _zones.Select(pair => new ZoneObservation(pair.Key, pair.Value.Samples, pair.Value.WindowSamples,
        pair.Value.Resets, pair.Value.TickAdvances, pair.Value.FirstTicks,
        pair.Value.Latest?.Values?.GetValueOrDefault("zoneserver_ticks_total"), pair.Value.Failure)).ToArray();
}
