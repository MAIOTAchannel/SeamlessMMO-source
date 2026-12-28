using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace StarterTown.RemoteLoad;

internal sealed record PhaseResult(string Phase, double Seconds, bool Completed);
internal sealed record GeneratorSample(DateTimeOffset AtUtc, double CpuCoreEquivalent, long PrivateBytes, long WorkingSetBytes, long ManagedHeapBytes);
internal sealed record Report(string Status, string? Failure, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc,
    int RequestedConnections, int RequestedObservationSeconds, int InputHz, int SaveEverySeconds,
    double PureObservationSeconds, int MinimumReadyOwners, PhaseResult[] Phases, ZoneTarget[] Manifest,
    ZoneObservation[] ZoneObservations, BotResult[] Accounts, object[] AuthSamples, CommandResult[] Commands,
    bool PerformancePassClaimed, bool Stage6Complete, string[] Unmeasured);

internal sealed class Runner(Configuration config, IAuthentication auth)
{
    private readonly List<RemoteBot> _bots = [];
    private readonly ObservationState _observations = new();
    private readonly List<PhaseResult> _phases = [];
    private readonly Channel<MetricSample> _samples = Channel.CreateBounded<MetricSample>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private bool _window;
    private long _windowStart;
    private DateTimeOffset _windowStartedUtc;
    private double _pureSeconds;
    private int _minimumReady = 8;
    private long _nextHeartbeat;
    private string _phase = "preparation";
    private StreamWriter? _timeSeries;
    private TimeSpan _lastCpu;
    private long _lastGeneratorAt;
    private readonly Process _process = Process.GetCurrentProcess();

    internal async Task<Report> Run(CancellationToken cancel)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        string? failure = null;
        using var collectionStop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Task? collector = null;
        Task? authentication = null;
        Directory.CreateDirectory(config.Output);
        try
        {
            _timeSeries = new StreamWriter(Path.Combine(config.Output, "samples.jsonl"), append: false);
            _lastCpu = _process.TotalProcessorTime; _lastGeneratorAt = Stopwatch.GetTimestamp();
            for (int i = 0; i < 8; i++) _bots.Add(new RemoteBot(config, auth, i));
            collector = Metrics.Collect(config, _samples.Writer, collectionStop.Token);
            await Phase("auth_startup", async () =>
            {
                authentication = Task.WhenAll(_bots.Select(b => b.Authenticate(register: true, collectionStop.Token)));
                await PumpUntil(() => authentication.IsCompleted, 40, cancel);
                await authentication;
            });
            foreach (var bot in _bots) bot.Connect();
            await Phase("admission_and_four_zone_preflight", () => PumpUntil(() => _bots.All(b => b.Ready) && _observations.PreflightReady(DateTimeOffset.UtcNow), 60, cancel));
            foreach (var bot in _bots) bot.StartObservation();
            _windowStartedUtc = DateTimeOffset.UtcNow; _windowStart = Stopwatch.GetTimestamp(); _window = true;
            try
            {
                await Phase("pure_observation", async () =>
                {
                    while (Stopwatch.GetElapsedTime(_windowStart).TotalSeconds < config.DurationSeconds)
                    {
                        cancel.ThrowIfCancellationRequested();
                        Pump(); _minimumReady = Math.Min(_minimumReady, _bots.Count(b => b.Ready));
                        _observations.CheckFresh(DateTimeOffset.UtcNow); ThrowOnFailures();
                        if (_minimumReady != 8) throw new ToolFailure("OwnerCountDropped");
                        await Task.Delay(5, cancel);
                    }
                    // Drain responses already received at the exact end of the pure window.
                    Pump(); _observations.CheckFresh(DateTimeOffset.UtcNow); ThrowOnFailures();
                });
            }
            finally
            {
                _pureSeconds = Stopwatch.GetElapsedTime(_windowStart).TotalSeconds;
                _window = false; foreach (var bot in _bots) bot.EndObservation();
            }
            await Phase("final_command_drain", () => PumpUntil(() => _bots.All(b => !b.HasPending), 25, cancel));
            foreach (var bot in _bots) bot.ValidateObservation();
            _observations.ValidateWindow(); ThrowOnFailures();
            foreach (var bot in _bots) bot.PrepareRelogin();
            await Phase("disconnect_before_relogin", () => PumpUntil(() => _bots.All(b => b.Disconnected), 15, cancel));
            DateTimeOffset retiredAfter = DateTimeOffset.UtcNow;
            await Phase("four_zone_zero_players_before_relogin", () => PumpUntil(() => _observations.AllPlayers(0, retiredAfter), 60, cancel));
            await Phase("fresh_login", async () =>
            {
                authentication = Task.WhenAll(_bots.Select(b => b.Authenticate(register: false, collectionStop.Token)));
                await PumpUntil(() => authentication.IsCompleted, 25, cancel); await authentication;
            });
            foreach (var bot in _bots) bot.Connect();
            await Phase("relogin_snapshot_and_owner", () => PumpUntil(() => _bots.All(b => b.Ready && b.ReloginVerified && b.NewSidVerified), 60, cancel));
            DateTimeOffset ownersAfter = DateTimeOffset.UtcNow;
            await Phase("four_zone_relogin_occupancy", () => PumpUntil(() => _observations.AllPlayers(2, ownersAfter), 30, cancel));
            foreach (var bot in _bots) bot.Disconnect();
            await Phase("normal_disconnect", () => PumpUntil(() => _bots.All(b => b.Disconnected), 15, cancel));
            DateTimeOffset closedAfter = DateTimeOffset.UtcNow;
            await Phase("final_four_zone_zero_players", () => PumpUntil(() => _observations.AllPlayers(0, closedAfter), 60, cancel));
        }
        catch (OperationCanceledException) { failure = "Canceled"; }
        catch (ToolFailure error) { failure = error.Code; }
        catch { failure = "ToolExecutionFailed"; }
        finally
        {
            collectionStop.Cancel();
            if (authentication != null) { try { await authentication; } catch { failure ??= "AuthTaskFailed"; } }
            if (collector != null)
            {
                try { await collector; }
                catch (OperationCanceledException) { }
                catch { failure ??= "MetricsCollectorFailed"; }
            }
            try
            {
                DrainSamples(); failure ??= _observations.Failure;
                if (_timeSeries != null) await _timeSeries.FlushAsync();
            }
            finally
            {
                _timeSeries?.Dispose();
                foreach (var bot in _bots) { try { bot.Dispose(); } catch { failure ??= "ClientCleanupFailed"; } }
                _process.Dispose();
            }
        }
        bool complete = failure == null && _pureSeconds >= config.DurationSeconds && _minimumReady == 8;
        var report = new Report(complete ? "observation_complete" : "observation_incomplete", failure,
            started, DateTimeOffset.UtcNow, 8, config.DurationSeconds, config.InputHz, config.SaveEverySeconds,
            _pureSeconds, _windowStart == 0 ? 0 : _minimumReady, _phases.ToArray(), config.Zones, _observations.Results(),
            _bots.Select(b => b.Result()).ToArray(), _bots.SelectMany(b => b.AuthSamples.Select(a => (object)new { b.Account, a.Operation, a.Milliseconds, a.Success })).ToArray(),
            _bots.SelectMany(b => b.TerminalResults).ToArray(), false, false,
            ["formal latency/resource/recovery SLO", "remote OS/process CPU/private/working set/RAM/disk/temperature/power", "server-confirmed PID/build/generation live identity (manifest is supplied evidence)",
             "five boundary routes and exact old-placement retirement", "gather/combat/AI target arrival/death/rewards", "DB disconnect and durable DB readback", "same-key replay under failure", "Unity rendering/client interpolation/device performance"]);
        await File.WriteAllTextAsync(Path.Combine(config.Output, "report.json"), JsonSerializer.Serialize(report, Configuration.JsonOptions));
        return report;
    }

    private async Task Phase(string phase, Func<Task> work)
    {
        _phase = phase; long started = Stopwatch.GetTimestamp(); bool complete = false;
        try { await work(); complete = true; }
        finally { _phases.Add(new(phase, Stopwatch.GetElapsedTime(started).TotalSeconds, complete)); }
    }

    private async Task PumpUntil(Func<bool> ready, int timeoutSeconds, CancellationToken cancel)
    {
        long started = Stopwatch.GetTimestamp();
        do
        {
            cancel.ThrowIfCancellationRequested(); Pump(); ThrowOnFailures();
            if (ready()) return;
            if (Stopwatch.GetElapsedTime(started).TotalSeconds > timeoutSeconds) throw new ToolFailure("PhaseTimeout:" + _phase);
            await Task.Delay(5, cancel);
        } while (true);
    }

    private void Pump()
    {
        double elapsed = _window ? Stopwatch.GetElapsedTime(_windowStart).TotalSeconds : 0;
        foreach (var bot in _bots) bot.Poll(_window, elapsed);
        DrainSamples();
        long now = Stopwatch.GetTimestamp();
        if (now < _nextHeartbeat) return;
        _nextHeartbeat = now + 5 * Stopwatch.Frequency;
        _process.Refresh(); var cpu = _process.TotalProcessorTime;
        double wall = Stopwatch.GetElapsedTime(_lastGeneratorAt, now).TotalSeconds;
        var generator = new GeneratorSample(DateTimeOffset.UtcNow, wall > 0 ? (cpu - _lastCpu).TotalSeconds / wall : 0,
            _process.PrivateMemorySize64, _process.WorkingSet64, GC.GetTotalMemory(false));
        _lastCpu = cpu; _lastGeneratorAt = now;
        Write(new { kind = "generator", phase = _phase, sample = generator });
        Write(new { kind = "clients", atUtc = DateTimeOffset.UtcNow, phase = _phase, accounts = _bots.Select(b => b.Result()) });
        Console.WriteLine(JsonSerializer.Serialize(new { phase = _phase, readyOwners = _bots.Count(b => b.Ready), observationSeconds = elapsed, pending = _bots.Count(b => b.HasPending) }));
        _timeSeries?.Flush();
    }

    private void DrainSamples()
    {
        while (_samples.Reader.TryRead(out var sample))
        {
            bool insideWindow = _window && sample.StartedUtc >= _windowStartedUtc;
            _observations.Add(sample, insideWindow); Write(new { kind = "zone_metrics", phase = _phase, insideWindow, sample });
        }
    }
    private void Write(object value) => _timeSeries?.WriteLine(JsonSerializer.Serialize(value));
    private void ThrowOnFailures()
    {
        if (_observations.Failure is { } metrics) throw new ToolFailure(metrics);
        if (_bots.FirstOrDefault(b => b.Failure != null) is { } bot) throw new ToolFailure("Account" + bot.Account + ":" + bot.Failure);
    }
}
