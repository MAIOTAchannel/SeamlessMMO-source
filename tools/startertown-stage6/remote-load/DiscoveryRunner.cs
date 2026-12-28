using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace StarterTown.RemoteLoad;

internal sealed record DiscoveryReport(string Status, string? Failure, string? CleanupFailure, bool CleanupConfirmed,
    DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc, string InputSha256, string? PostInputSha256,
    DiscoveryIdentityDocument ParentIdentity, DiscoveryIdentityDocument? ParentPostIdentity,
    DiscoveryAccountResult[] Accounts, PhaseResult[] Phases, object[] AuthSamples, object[] ZoneObservations,
    string? ManifestSha256, string BootEvidenceSource, bool IndependentPidBootAuthentication,
    bool ParentIdentityEvidenceRequired, bool PerformancePassClaimed, bool Stage6Complete, string[] Unmeasured);

/// <summary>Passive four-account Boot discovery. A complete manifest is published only after cleanup and fresh parent re-attestation.</summary>
internal sealed class DiscoveryRunner(DiscoveryConfiguration config, IAuthentication auth, DiscoveryBounds? fixtureBounds = null)
{
    private sealed class MetricEntry
    {
        internal MetricSample? Latest;
        internal long Samples, Advances, Resets;
        internal bool ZeroBefore, OneReady, ZeroAfter;
    }
    private readonly DiscoveryBounds _bounds = fixtureBounds ?? new();
    private readonly Dictionary<int, MetricEntry> _metrics = new() { [21] = new(), [22] = new(), [23] = new(), [24] = new() };
    private readonly Channel<MetricSample> _samples = Channel.CreateBounded<MetricSample>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly List<DiscoveryClient> _clients = [];
    private readonly List<PhaseResult> _phases = [];
    private StreamWriter? _events;
    private string? _metricFailure;
    private string _phase = "identity_preflight";
    private DateTimeOffset _started;
    private long _heartbeat;

    internal async Task<DiscoveryReport> Run(CancellationToken cancel)
    {
        config.ValidateStart(); _started = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(config.Output);
        string? failure = null, cleanupFailure = null, postHash = null, manifestHash = null, manifestJson = null;
        bool cleanup = false, ready = false;
        DiscoveryIdentityDocument? post = null;
        ZoneTarget[]? manifest = null;
        using var collectionStop = new CancellationTokenSource();
        using var authStop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Task? collector = null, authentication = null;
        DateTimeOffset disconnectedAt = default;
        try
        {
            _events = new StreamWriter(Path.Combine(config.Output, "discovery-events.jsonl"));
            Write(new { kind = "parent_identity", config.InputSha256, config.Identity, independentPidBootAuthentication = false });
            collector = Collect(collectionStop.Token);
            await Phase("initial_four_metrics_zero", () => WaitUntil(() => AllPlayers(0, _started, requireAdvances: true), _bounds.AdmissionSeconds, cancel));
            foreach (var metric in _metrics.Values) metric.ZeroBefore = true;
            // Metrics are checked before any account is created; no background product startup is allowed.
            foreach (var zone in config.Identity.Zones.OrderBy(z => z.Id)) _clients.Add(new(config, auth, _clients.Count, zone));
            long admissionStart = Stopwatch.GetTimestamp();
            await Phase("four_auth", async () =>
            {
                authentication = Task.WhenAll(_clients.Select(c => c.Authenticate(authStop.Token)));
                await WaitUntil(() => authentication.IsCompleted, _bounds.AdmissionSeconds, cancel);
                await authentication; ThrowFailures();
            });
            DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
            foreach (var client in _clients) client.Connect();
            await Phase("four_alive_framed_owners_scene_metrics_one", () => WaitUntil(() => _clients.All(c => c.Ready) && AllPlayers(1, connectedAt, true),
                Math.Max(.01, _bounds.AdmissionSeconds - Stopwatch.GetElapsedTime(admissionStart).TotalSeconds), cancel));
            foreach (var metric in _metrics.Values) metric.OneReady = true;
            manifest = _clients.Select(c =>
            {
                var account = c.Result(); var zone = config.Identity.Zones.Single(z => z.Id == account.ZoneId);
                if (!DiscoveryConfiguration.CanonicalBoot(account.BootLifecycleId)) throw new ToolFailure("InvalidFrozenBoot");
                return new ZoneTarget(zone.Id, zone.Name, zone.MetricsUri, zone.ProcessId, zone.ProcessStartUtc, zone.BuildSha256,
                    account.BootLifecycleId!, zone.ZoneManagerId, zone.RuntimeGeneration);
            }).ToArray();
            Configuration.ValidateZones(manifest);
            ready = true; Write(new { kind = "boot_evidence_frozen", atUtc = DateTimeOffset.UtcNow, accounts = _clients.Select(c => c.Result()) });
        }
        catch (ToolFailure error) { failure = error.Code; }
        catch (OperationCanceledException) { failure = "Canceled"; }
        catch { failure = "DiscoveryExecutionFailed"; }
        finally
        {
            authStop.Cancel();
            if (authentication != null) { try { await authentication; } catch { failure ??= "AuthTaskFailed"; } }
            disconnectedAt = DateTimeOffset.UtcNow;
            foreach (var client in _clients) { try { client.Disconnect(); } catch { cleanupFailure ??= "ClientDisconnectFailed"; } }
            // Cleanup has its own bounded window even when the caller canceled the main phase.
            try
            {
                if (collector != null)
                {
                    await Phase("disconnect_four_metrics_zero", () => WaitUntil(() => _clients.All(c => c.Disconnected) && AllPlayers(0, disconnectedAt, true),
                        _bounds.CleanupSeconds, CancellationToken.None, cleanupMode: true));
                    cleanup = cleanupFailure == null;
                    foreach (var metric in _metrics.Values) metric.ZeroAfter = cleanup;
                }
            }
            catch (ToolFailure error) { cleanupFailure ??= error.Code; }
            catch { cleanupFailure ??= "CleanupObservationFailed"; }
        }
        try
        {
            failure ??= _metricFailure;
            failure ??= _clients.FirstOrDefault(c => c.Failure != null) is { } failed ? "Account" + failed.Account + ":" + failed.Failure : null;
            if (!cleanup) failure ??= "CleanupUnconfirmed";
            if (ready && failure == null)
            {
                cancel.ThrowIfCancellationRequested();
                DateTimeOffset zeroAt = DateTimeOffset.UtcNow;
                _phase = "AwaitingParentIdentityRecheck";
                await File.WriteAllTextAsync(Path.Combine(config.Output, "awaiting-parent-identity.json"), JsonSerializer.Serialize(new { phase = _phase, atUtc = zeroAt,
                    config.InputSha256, cleanupConfirmed = true, independentPidBootAuthentication = false }, Configuration.JsonOptions), cancel);
                Write(new { kind = "parent_recheck_requested", atUtc = zeroAt });
                await Phase("AwaitingParentIdentityRecheck", () => WaitUntil(() => File.Exists(config.PostIdentityPath), _bounds.PostSeconds, cancel, expectedOccupancy: 0));
                (post, postHash) = DiscoveryConfiguration.ReadIdentity(config.PostIdentityPath);
                DiscoveryConfiguration.ValidatePost(config.Identity, post, zeroAt, DateTimeOffset.UtcNow);
                Pump(); ThrowFailures(); EnsurePlayers(0);
                Write(new { kind = "parent_identity_rechecked", atUtc = DateTimeOffset.UtcNow, inputSha256 = postHash, identity = post, independentPidBootAuthentication = false });
                cancel.ThrowIfCancellationRequested();
                if (manifest == null || manifest.Length != 4) throw new ToolFailure("IncompleteManifest");
                manifestJson = JsonSerializer.Serialize(manifest, Configuration.JsonOptions);
                manifestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifestJson)));
            }
        }
        catch (ToolFailure error) { failure ??= error.Code; }
        catch (OperationCanceledException) { failure ??= "Canceled"; }
        catch { failure ??= "PostIdentityOrManifestOutputFailed"; }
        finally
        {
            collectionStop.Cancel();
            if (collector != null) { try { await collector; } catch (OperationCanceledException) { } catch { failure ??= "MetricsCollectorFailed"; } }
            DrainSamples(); failure ??= _metricFailure;
            foreach (var client in _clients) { try { client.Dispose(); } catch { failure ??= "ClientCleanupFailed"; } }
            if (_events != null) { await _events.FlushAsync(); _events.Dispose(); }
        }
        // No manifest has been published yet: final drain and report output must succeed first.
        if (failure != null || cancel.IsCancellationRequested) { failure ??= "Canceled"; manifestHash = null; manifestJson = null; }
        DiscoveryReport BuildReport() => new(failure == null && manifestHash != null && cleanup ? "boot_discovery_complete" : "boot_discovery_incomplete",
            failure, cleanupFailure, cleanup, _started, DateTimeOffset.UtcNow, config.InputSha256, postHash, config.Identity, post,
            _clients.Select(c => c.Result()).ToArray(), _phases.ToArray(),
            _clients.SelectMany(c => c.AuthSamples.Select(a => (object)new { c.Account, a.Operation, a.Milliseconds, a.Success })).ToArray(),
            _metrics.Select(p => (object)new { zoneId = p.Key, p.Value.Samples, p.Value.Advances, p.Value.Resets, p.Value.ZeroBefore, p.Value.OneReady, p.Value.ZeroAfter,
                lastSampleUtc = p.Value.Latest?.AtUtc, lastTicks = p.Value.Latest?.Values?.GetValueOrDefault("zoneserver_ticks_total") }).ToArray(), manifestHash,
            "current authenticated Gateway control binding corroborated by same-binding framed Zone scene/owner", false, true, false, false,
            ["independent PID/build/generation/Boot authentication", "Gateway UDP cryptographic server identity", "internal old-placement retirement receipt",
             "eight owners/pure 1800-second window", "movement/boundary/commands/combat/death/recovery/DB readback", "formal performance SLO"]);
        var report = BuildReport();
        await File.WriteAllTextAsync(Path.Combine(config.Output, "discovery-report.json"), JsonSerializer.Serialize(report, Configuration.JsonOptions));
        if (report.Status == "boot_discovery_complete" && manifestJson != null)
        {
            // A successful report precedes the one atomic publication. No executable regular-run manifest is left by failures.
            string staging = Path.Combine(config.Output, "boot-manifest.staging"), destination = Path.Combine(config.Output, "manifest.json");
            try { await File.WriteAllTextAsync(staging, manifestJson, cancel); cancel.ThrowIfCancellationRequested(); File.Move(staging, destination, overwrite: false); }
            catch (OperationCanceledException) { failure = "Canceled"; manifestHash = null; }
            catch { failure = "ManifestPublicationFailed"; manifestHash = null; }
            finally { if (File.Exists(staging)) File.Delete(staging); }
            if (failure != null)
            {
                report = BuildReport();
                await File.WriteAllTextAsync(Path.Combine(config.Output, "discovery-report.json"), JsonSerializer.Serialize(report, Configuration.JsonOptions));
            }
        }
        return report;
    }
    private async Task Phase(string name, Func<Task> action)
    { _phase = name; long started = Stopwatch.GetTimestamp(); bool done = false; try { await action(); done = true; } finally { _phases.Add(new(name, Stopwatch.GetElapsedTime(started).TotalSeconds, done)); } }
    private async Task WaitUntil(Func<bool> predicate, double seconds, CancellationToken cancel, bool cleanupMode = false, int? expectedOccupancy = null)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            cancel.ThrowIfCancellationRequested(); Pump();
            if (!cleanupMode) ThrowFailures();
            // Invalid metrics cannot establish cleanup, even when the original failure was a client failure.
            if (_metricFailure != null) throw new ToolFailure(_metricFailure);
            if (expectedOccupancy.HasValue) EnsurePlayers(expectedOccupancy.Value);
            if (predicate()) return;
            if (Stopwatch.GetElapsedTime(started).TotalSeconds >= seconds) throw new ToolFailure("PhaseTimeout:" + _phase);
            await Task.Delay(5, cancel);
        }
    }
    private void Pump()
    {
        foreach (var client in _clients) client.Poll(); DrainSamples();
        var now = DateTimeOffset.UtcNow;
        foreach (var metric in _metrics.Values)
            if (metric.Latest == null ? (now - _started).TotalSeconds > _bounds.MetricGapSeconds : (now - metric.Latest.AtUtc).TotalSeconds > _bounds.MetricGapSeconds) _metricFailure ??= "MetricsObservationGap";
        long stamp = Stopwatch.GetTimestamp(); if (stamp < _heartbeat) return;
        _heartbeat = stamp + Stopwatch.Frequency * 5;
        Write(new { kind = "heartbeat", atUtc = now, phase = _phase, readyOwners = _clients.Count(c => c.Ready) });
        Console.WriteLine(JsonSerializer.Serialize(new { phase = _phase, readyOwners = _clients.Count(c => c.Ready), requestedOwners = 4 })); _events?.Flush();
    }
    private void ThrowFailures()
    { if (_metricFailure != null) throw new ToolFailure(_metricFailure); if (_clients.FirstOrDefault(c => c.Failure != null) is { } failed) throw new ToolFailure("Account" + failed.Account + ":" + failed.Failure); }
    private bool AllPlayers(int expected, DateTimeOffset after, bool requireAdvances) => _metricFailure == null && _metrics.Values.All(m => m.Latest is { Valid: true, Values: { } values } sample &&
        sample.StartedUtc >= after && (DateTimeOffset.UtcNow - sample.AtUtc).TotalSeconds <= _bounds.MetricGapSeconds && values["zoneserver_active_players"] == expected && (!requireAdvances || m.Advances > 0));
    private void EnsurePlayers(int expected)
    { if (_metrics.Values.Any(m => m.Latest?.Values == null || m.Latest.Values["zoneserver_active_players"] != expected)) throw new ToolFailure("UnexpectedDiscoveryOccupancy"); }
    private void DrainSamples()
    {
        while (_samples.Reader.TryRead(out var sample))
        {
            var entry = _metrics[sample.ZoneId]; entry.Samples++;
            if (!sample.Valid || sample.Values == null) _metricFailure ??= sample.Failure ?? "MissingDiscoveryMetrics";
            else
            {
                double players = sample.Values["zoneserver_active_players"];
                if (players != Math.Truncate(players) || players is < 0 or > 1) _metricFailure ??= "UnexpectedDiscoveryOccupancy";
                if (_phase is "initial_four_metrics_zero" or "AwaitingParentIdentityRecheck" && players != 0) _metricFailure ??= "UnexpectedDiscoveryOccupancy";
                if (entry.Latest is { Valid: true, Values: { } previous })
                {
                    foreach ((string key, double old) in previous.Where(v => v.Key.Split('{')[0].EndsWith("_total")))
                        if (!sample.Values.TryGetValue(key, out double current)) _metricFailure ??= "MetricsCounterSeriesMissing";
                        else if (current < old) { entry.Resets++; _metricFailure ??= "MetricsCounterReset"; }
                    if (sample.Values["zoneserver_ticks_total"] > previous["zoneserver_ticks_total"]) entry.Advances++;
                    else _metricFailure ??= "ZoneTicksStalled";
                }
            }
            entry.Latest = sample; Write(new { kind = "zone_metrics", phase = _phase, sample });
        }
    }
    private void Write(object value) => _events?.WriteLine(JsonSerializer.Serialize(value));
    private async Task Collect(CancellationToken stop)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
        while (!stop.IsCancellationRequested)
        {
            await Task.WhenAll(config.Identity.Zones.Select(async zone =>
            {
                long started = Stopwatch.GetTimestamp(); DateTimeOffset utc = DateTimeOffset.UtcNow;
                try
                {
                    using var requestStop = CancellationTokenSource.CreateLinkedTokenSource(stop); requestStop.CancelAfter(TimeSpan.FromSeconds(3));
                    using var response = await http.GetAsync(zone.MetricsUri, HttpCompletionOption.ResponseHeadersRead, requestStop.Token);
                    if (!response.IsSuccessStatusCode) throw new ToolFailure("MetricsHttpFailure");
                    await using var stream = await response.Content.ReadAsStreamAsync(requestStop.Token); using var bytes = new MemoryStream(); var buffer = new byte[8192];
                    int count; while ((count = await stream.ReadAsync(buffer, requestStop.Token)) != 0) { if (bytes.Length + count > 1024 * 1024) throw new ToolFailure("MetricsBodyTooLarge"); bytes.Write(buffer, 0, count); }
                    string raw = Encoding.UTF8.GetString(bytes.ToArray());
                    await _samples.Writer.WriteAsync(new(DateTimeOffset.UtcNow, zone.Id, true, null, raw, Metrics.Parse(raw), Stopwatch.GetElapsedTime(started).TotalMilliseconds, utc), stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception error)
                {
                    string code = error is ToolFailure refused ? refused.Code : error is OperationCanceledException ? "MetricsTimeout" : "MetricsRequestFailed";
                    try { await _samples.Writer.WriteAsync(new(DateTimeOffset.UtcNow, zone.Id, false, code, null, null, Stopwatch.GetElapsedTime(started).TotalMilliseconds, utc), stop); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }));
            try { await Task.Delay(TimeSpan.FromSeconds(_bounds.MetricCadenceSeconds), stop); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        }
    }
}
