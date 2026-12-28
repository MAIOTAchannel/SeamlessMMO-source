using System.Threading.Channels;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace StarterTown.RemoteLoad;

internal sealed record MetricSample(DateTimeOffset AtUtc, int ZoneId, bool Valid, string? Failure,
    string? Raw, Dictionary<string, double>? Values, double ElapsedMs, DateTimeOffset StartedUtc = default);

internal static class Metrics
{
    internal static Dictionary<string, double> Parse(string text)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (string line in text.Split('\n'))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            int at = line.LastIndexOf(' ');
            if (at < 1 || !double.TryParse(line.AsSpan(at + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double n) || !double.IsFinite(n))
                throw new ToolFailure("InvalidMetricsValue");
            if (!values.TryAdd(line[..at], n)) throw new ToolFailure("DuplicateMetricsSeries");
        }
        foreach (string key in new[] { "zoneserver_ticks_total", "zoneserver_active_players", "zoneserver_active_npcs", "zoneserver_frame_interval_seconds{stat=\"last\"}", "zoneserver_gc_heap_bytes", "zoneserver_gateway_packets_total" })
            if (!values.TryGetValue(key, out double n) || n < 0 || ((key.Contains("ticks_total") || key.Contains("interval")) && n <= 0))
                throw new ToolFailure("MissingOrZeroMetrics:" + key);
        return values;
    }

    internal static async Task Collect(Configuration config, ChannelWriter<MetricSample> samples, CancellationToken stop)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
        while (!stop.IsCancellationRequested)
        {
            await Task.WhenAll(config.Zones.Select(async zone =>
            {
                long started = Stopwatch.GetTimestamp();
                DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
                try
                {
                    using var requestStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    requestStop.CancelAfter(TimeSpan.FromSeconds(3));
                    using var response = await http.GetAsync(zone.MetricsUri, HttpCompletionOption.ResponseHeadersRead, requestStop.Token);
                    if (!response.IsSuccessStatusCode) throw new ToolFailure("MetricsHttpFailure");
                    await using var stream = await response.Content.ReadAsStreamAsync(requestStop.Token);
                    using var memory = new MemoryStream(); var buffer = new byte[8192];
                    int n;
                    while ((n = await stream.ReadAsync(buffer, requestStop.Token)) != 0)
                    {
                        if (memory.Length + n > 1024 * 1024) throw new ToolFailure("MetricsBodyTooLarge");
                        memory.Write(buffer, 0, n);
                    }
                    string raw = Encoding.UTF8.GetString(memory.ToArray());
                    await samples.WriteAsync(new(DateTimeOffset.UtcNow, zone.Id, true, null, raw, Parse(raw), Stopwatch.GetElapsedTime(started).TotalMilliseconds, startedUtc), stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception error)
                {
                    string code = error is ToolFailure failure ? failure.Code : error is OperationCanceledException ? "MetricsTimeout" : "MetricsRequestFailed";
                    try { await samples.WriteAsync(new(DateTimeOffset.UtcNow, zone.Id, false, code, null, null, Stopwatch.GetElapsedTime(started).TotalMilliseconds, startedUtc), stop); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }));
            try { await Task.Delay(TimeSpan.FromSeconds(5), stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        }
    }
}
