extern alias gatewayapp;

using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Net;
using System.Net.Http;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Backend.Shared;
using GatewayServer;
using LiteNetLib;
using LiteNetLib.Utils;
using Seamless.Progression;
using StackExchange.Redis;
using Production = gatewayapp::GatewayServer;
using ContractGuildMember = Seamless.Progression.GuildMemberSnapshot;

namespace GatewayServer.Tests;

/// <summary>Discovery-time opt-in keeps an ordinary Gateway test run from starting Unity.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NativeGatewayGuildPairFactAttribute : FactAttribute
{
    public NativeGatewayGuildPairFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_GUILD_PAIR_RUN"), "1", StringComparison.Ordinal))
            Skip = "Set SEAMLESS_NATIVE_GUILD_PAIR_RUN=1 and select this native Unity pair test to run it.";
        else if (!DockerAvailability.IsAvailable)
            Skip = "Native Unity pair test requires an available Docker daemon.";
    }
}

internal interface INativeGuildPairProcess : IDisposable
{
    int ProcessId { get; }
    DateTime StartTimeUtc { get; }
    bool HasExited { get; }
    int ExitCode { get; }
    void KillOwnedProcessTree();
    Task WaitForExitAsync(TimeSpan timeout);
    Exception? VerifyAllStopped(INativeGuildPairProcessProbe probe);
}

internal interface INativeGuildPairProcessProbe
{
    NativeGuildPairProbeResult Probe(int processId, DateTime startTimeUtc);
}

internal enum NativeGuildPairProbeResult { NotRunningOrReused, SameProcessRunning }

internal interface INativeGuildPairMonotonicClock { TimeSpan Elapsed { get; } }

internal sealed class StopwatchMonotonicClock : INativeGuildPairMonotonicClock
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    public TimeSpan Elapsed => _stopwatch.Elapsed;
}

internal sealed class NativeGuildPairDeadline(INativeGuildPairMonotonicClock clock, TimeSpan total)
{
    // Capture the monotonic origin when the Unity root is attached, immediately after Process.Start.
    // Host/bootstrap work preceding the child launch must not consume its twelve-minute budget.
    private readonly TimeSpan _startedAt = clock.Elapsed;
    internal TimeSpan Remaining
    {
        get
        {
            TimeSpan elapsed = clock.Elapsed - _startedAt;
            return elapsed >= total ? TimeSpan.Zero : total - elapsed;
        }
    }
    internal TimeSpan Cap(TimeSpan limit) => Remaining < limit ? Remaining : limit;
}

internal sealed class OwnedUnityProcessAdapter(Process process) : INativeGuildPairProcess
{
    public int ProcessId { get; } = process.Id;
    public DateTime StartTimeUtc { get; } = process.StartTime.ToUniversalTime();
    public bool HasExited => process.HasExited;
    public int ExitCode => process.ExitCode;
    public void KillOwnedProcessTree()
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
    }
    public async Task WaitForExitAsync(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || process.HasExited) return;
        using var cancellation = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }
    public Exception? VerifyAllStopped(INativeGuildPairProcessProbe probe)
        => probe.Probe(ProcessId, StartTimeUtc) == NativeGuildPairProbeResult.SameProcessRunning
            ? new InvalidOperationException("The owned native Unity process is still running after cleanup.")
            : null;
    public void Dispose() => process.Dispose();
}

internal interface INativeUnityOwnedHandle : IDisposable
{
    NativeProcessIdentity Identity { get; }
    string Path { get; }
    bool HasExited { get; }
    int ExitCode { get; }
    void KillTree();
    Task WaitForExitAsync(CancellationToken cancellationToken);
}

internal interface INativeUnityProcessOps
{
    IEnumerable<int> EnumerateDirectChildPids(int parentProcessId);
    bool TryOpenExact(int processId, string expectedPath, out INativeUnityOwnedHandle handle);
}

internal sealed class WindowsNativeUnityOwnedHandle : INativeUnityOwnedHandle
{
    private readonly Process _process;

    internal WindowsNativeUnityOwnedHandle(Process process, string path)
    {
        _process = process;
        Identity = new NativeProcessIdentity(process.Id, process.StartTime.ToUniversalTime());
        Path = path;
    }

    public NativeProcessIdentity Identity { get; }
    public string Path { get; }
    public bool HasExited => _process.HasExited;
    public int ExitCode => _process.ExitCode;
    public void KillTree() => _process.Kill(entireProcessTree: true);
    public Task WaitForExitAsync(CancellationToken cancellationToken) => _process.WaitForExitAsync(cancellationToken);
    public void Dispose() => _process.Dispose();
}

internal sealed class WindowsNativeUnityProcessOps : INativeUnityProcessOps
{
    private const uint ProcessSnapshot = 0x00000002;
    private static readonly IntPtr InvalidHandle = new(-1);

    public IEnumerable<int> EnumerateDirectChildPids(int parentProcessId)
    {
        IntPtr snapshot = CreateToolhelp32Snapshot(ProcessSnapshot, 0);
        if (snapshot == InvalidHandle) yield break;
        try
        {
            PROCESSENTRY32 entry = new() { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (!Process32First(snapshot, ref entry)) yield break;
            do
            {
                if (entry.th32ParentProcessID == (uint)parentProcessId)
                    yield return (int)entry.th32ProcessID;
            }
            while (Process32Next(snapshot, ref entry));
        }
        finally { CloseHandle(snapshot); }
    }

    public bool TryOpenExact(int processId, string expectedPath, out INativeUnityOwnedHandle handle)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(processId);
            string actualPath = process.MainModule?.FileName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(actualPath) ||
                !string.Equals(Normalize(actualPath), expectedPath, StringComparison.OrdinalIgnoreCase))
            {
                Process rejected = process;
                process = null;
                rejected.Dispose();
                handle = null!;
                return false;
            }
            handle = new WindowsNativeUnityOwnedHandle(process, Normalize(actualPath));
            process = null;
            return true;
        }
        catch (ArgumentException) { handle = null!; return false; }
        catch (InvalidOperationException) { handle = null!; return false; }
        catch (System.ComponentModel.Win32Exception) { handle = null!; return false; }
        finally { process?.Dispose(); }
    }

    private static string Normalize(string path) => System.IO.Path.GetFullPath(path);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        internal uint dwSize, cntUsage, th32ProcessID;
        internal IntPtr th32DefaultHeapID;
        internal uint th32ModuleID, cntThreads, th32ParentProcessID;
        internal int pcPriClassBase;
        internal uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>
/// Unity may replace the short-lived executable launched by Process.Start with one direct Editor child.
/// This adapter adopts only that uniquely provable child and keeps the existing cleanup contract unchanged.
/// </summary>
internal sealed class OwnedUnityEditorProcessAdapter : INativeGuildPairProcess
{
    private readonly INativeUnityOwnedHandle _launcher;
    private readonly NativeProcessIdentity _launcherIdentity;
    private readonly string _launcherPath;
    private readonly string _editorPath;
    private readonly NativeUnityCandidateLedger _candidateLedger;
    private readonly INativeUnityProcessOps _processOps;
    private readonly Dictionary<NativeProcessIdentity, INativeUnityOwnedHandle> _candidateHandles = [];
    private NativeProcessIdentity _activeIdentity;
    private INativeUnityOwnedHandle? _editor;
    private bool _disposed;

    internal OwnedUnityEditorProcessAdapter(Process launcher, string editorPath, IEnumerable<NativeProcessIdentity> baseline)
        : this(CreateLauncherHandle(launcher), editorPath, baseline, new WindowsNativeUnityProcessOps())
    {
    }

    internal OwnedUnityEditorProcessAdapter(
        INativeUnityOwnedHandle launcher,
        string editorPath,
        IEnumerable<NativeProcessIdentity> baseline,
        INativeUnityProcessOps processOps)
    {
        _launcher = launcher;
        _launcherIdentity = launcher.Identity;
        _launcherPath = Normalize(launcher.Path);
        _editorPath = Normalize(editorPath);
        _processOps = processOps;
        _candidateLedger = new NativeUnityCandidateLedger(baseline);
        _activeIdentity = _launcherIdentity;
    }

    public int ProcessId => _activeIdentity.ProcessId;
    public DateTime StartTimeUtc => _activeIdentity.StartTimeUtc;
    public bool HasExited => Active.HasExited;
    public int ExitCode => Active.ExitCode;

    internal static IReadOnlyList<NativeProcessIdentity> Snapshot(string editorPath)
    {
        string expected = Normalize(editorPath);
        var result = new List<NativeProcessIdentity>();
        foreach (Process process in Process.GetProcessesByName("Unity"))
        {
            using (process)
            {
                if (TryCapture(process, expected, out NativeProcessIdentity identity)) result.Add(identity);
            }
        }
        return result;
    }

    internal async Task ResolveAsync(TimeSpan timeout)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (timer.Elapsed < timeout)
        {
            _ = DirectEditorChildren();
            if (_candidateLedger.Count == 1)
            {
                NativeProcessIdentity candidate = _candidateLedger.Single;
                if (TryAcquireCandidate(candidate, out INativeUnityOwnedHandle editor))
                {
                    _activeIdentity = candidate;
                    _editor = editor;
                    return;
                }
            }
            if (_candidateLedger.Count > 1)
                throw new InvalidOperationException("The Unity launcher produced more than one eligible direct Editor child.");
            await Task.Delay(20).ConfigureAwait(false);
        }

        if (!_launcher.HasExited)
            return;
        throw new InvalidOperationException("The Unity launcher did not produce one owned direct Editor process before the shared deadline.");
    }

    public Exception? VerifyAllStopped(INativeGuildPairProcessProbe probe)
    {
        var stillRunning = new List<NativeProcessIdentity>();
        var failures = new List<Exception>();
        ProbeIdentity(_launcherIdentity);
        foreach (NativeProcessIdentity editor in _candidateLedger.Identities)
        {
            ProbeIdentity(editor);
        }
        if (stillRunning.Count > 0)
            failures.Add(new InvalidOperationException("An owned Unity launcher or Editor process remained after cleanup."));
        return failures.Count switch { 0 => null, 1 => failures[0], _ => new AggregateException(failures) };

        void ProbeIdentity(NativeProcessIdentity identity)
        {
            try
            {
                if (probe.Probe(identity.ProcessId, identity.StartTimeUtc) == NativeGuildPairProbeResult.SameProcessRunning)
                    stillRunning.Add(identity);
            }
            catch (Exception exception) { failures.Add(exception); }
        }
    }

    public void KillOwnedProcessTree()
    {
        var failures = new List<Exception>();
        foreach (NativeProcessIdentity identity in _candidateLedger.Identities)
            if (KillIdentityIfSame(identity, _editorPath) is Exception failure) failures.Add(failure);
        if (KillIdentityIfSame(_launcherIdentity, _launcherPath) is Exception launcherFailure) failures.Add(launcherFailure);
        if (failures.Count == 1) throw failures[0];
        if (failures.Count > 1) throw new AggregateException(failures);
    }

    public async Task WaitForExitAsync(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero) return;
        using var cancellation = new CancellationTokenSource(timeout);
        var waits = _candidateLedger.Identities.Select(identity => WaitIdentityAsync(identity, _editorPath, cancellation.Token)).ToList();
        waits.Add(WaitIdentityAsync(_launcherIdentity, _launcherPath, cancellation.Token));
        Exception?[] failures = await Task.WhenAll(waits).ConfigureAwait(false);
        Exception[] actualFailures = failures.OfType<Exception>().ToArray();
        if (actualFailures.Length == 1) throw actualFailures[0];
        if (actualFailures.Length > 1) throw new AggregateException(actualFailures);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var failures = new List<Exception>();
        foreach (INativeUnityOwnedHandle process in _candidateHandles.Values)
        {
            try { process.Dispose(); }
            catch (Exception exception) { failures.Add(exception); }
        }
        try { _launcher.Dispose(); }
        catch (Exception exception) { failures.Add(exception); }
        if (failures.Count == 1) throw failures[0];
        if (failures.Count > 1) throw new AggregateException(failures);
    }

    private INativeUnityOwnedHandle Active => _editor ?? _launcher;

    private IReadOnlyList<NativeProcessIdentity> DirectEditorChildren()
    {
        var children = new List<NativeProcessIdentity>();
        foreach (int processId in _processOps.EnumerateDirectChildPids(_launcherIdentity.ProcessId))
        {
            INativeUnityOwnedHandle? discovered = null;
            try
            {
                if (_processOps.TryOpenExact(processId, _editorPath, out discovered) &&
                    discovered.Identity.StartTimeUtc > _launcherIdentity.StartTimeUtc)
                {
                    NativeProcessIdentity child = discovered.Identity;
                    bool remembered = _candidateLedger.Remember(child);
                    INativeUnityOwnedHandle discoveryHandle = discovered;
                    discovered = null;
                    discoveryHandle.Dispose();
                    if (!_candidateLedger.Contains(child)) continue;
                    if (remembered || !_candidateHandles.ContainsKey(child)) TryAcquireCandidate(child, out _);
                    children.Add(child);
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            finally { discovered?.Dispose(); }
        }
        return children;
    }

    private bool TryAcquireCandidate(NativeProcessIdentity identity, out INativeUnityOwnedHandle process)
    {
        if (_candidateHandles.TryGetValue(identity, out process!)) return true;
        process = null!;
        INativeUnityOwnedHandle? candidate = null;
        try
        {
            if (!_processOps.TryOpenExact(identity.ProcessId, _editorPath, out candidate) || candidate.Identity != identity)
            {
                INativeUnityOwnedHandle? rejected = candidate;
                candidate = null;
                rejected?.Dispose();
                return false;
            }
            _candidateHandles[identity] = candidate;
            process = candidate;
            candidate = null;
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
        finally { candidate?.Dispose(); }
    }

    private static bool TryCapture(Process process, string expectedPath, out NativeProcessIdentity identity)
    {
        try
        {
            string actualPath = process.MainModule?.FileName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(actualPath) || !string.Equals(Normalize(actualPath), expectedPath, StringComparison.OrdinalIgnoreCase))
            {
                identity = default;
                return false;
            }
            identity = new NativeProcessIdentity(process.Id, process.StartTime.ToUniversalTime());
            return true;
        }
        catch (InvalidOperationException) { identity = default; return false; }
        catch (System.ComponentModel.Win32Exception) { identity = default; return false; }
    }

    private Exception? KillIdentityIfSame(NativeProcessIdentity identity, string expectedPath)
    {
        INativeUnityOwnedHandle? process = null;
        try
        {
            if (_processOps.TryOpenExact(identity.ProcessId, expectedPath, out process) &&
                process.Identity == identity && !process.HasExited)
                process.KillTree();
            return null;
        }
        catch (Exception exception) { return exception; }
        finally { process?.Dispose(); }
    }

    private async Task<Exception?> WaitIdentityAsync(NativeProcessIdentity identity, string expectedPath, CancellationToken cancellationToken)
    {
        INativeUnityOwnedHandle? process = null;
        try
        {
            if (!_processOps.TryOpenExact(identity.ProcessId, expectedPath, out process) || process.Identity != identity || process.HasExited)
                return null;
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception exception) { return exception; }
        finally { process?.Dispose(); }
    }

    private static string Normalize(string path) => Path.GetFullPath(path);

    internal static INativeUnityOwnedHandle CreateLauncherHandle(Process launcher)
    {
        string path;
        try { path = launcher.MainModule?.FileName ?? string.Empty; }
        catch (InvalidOperationException) { path = string.Empty; }
        catch (System.ComponentModel.Win32Exception) { path = string.Empty; }
        if (string.IsNullOrWhiteSpace(path)) path = launcher.StartInfo.FileName;
        return new WindowsNativeUnityOwnedHandle(launcher, Normalize(path));
    }
}

internal static class NativeUnityProcessAttachment
{
    private static readonly TimeSpan DetachedCleanupTimeout = TimeSpan.FromSeconds(2);

    internal static async Task<(OwnedUnityEditorProcessAdapter Process, NativeGuildPairDeadline Deadline)> StartAndAttachAsync(
        ProcessStartInfo start,
        string editorPath,
        IEnumerable<NativeProcessIdentity> baseline,
        NativeGuildPairCleanup cleanup,
        TimeSpan totalTimeout)
    {
        Process? rawLauncher = Process.Start(start) ?? throw new InvalidOperationException("Unity did not return a launcher process handle.");
        try
        {
            INativeUnityOwnedHandle launcher = OwnedUnityEditorProcessAdapter.CreateLauncherHandle(rawLauncher);
            rawLauncher = null;
            (INativeGuildPairProcess owned, NativeGuildPairDeadline deadline) = await AttachOwnedAsync(
                launcher,
                handle => new OwnedUnityEditorProcessAdapter(handle, editorPath, baseline, new WindowsNativeUnityProcessOps()),
                process => cleanup.AttachProcess(process, totalTimeout),
                new WindowsProcessProbe()).ConfigureAwait(false);
            return ((OwnedUnityEditorProcessAdapter)owned, deadline);
        }
        catch (Exception failure) when (rawLauncher is not null)
        {
            Exception? cleanupFailure = await CleanupRawProcessAsync(rawLauncher).ConfigureAwait(false);
            Rethrow(failure, cleanupFailure);
            throw new UnreachableException();
        }
    }

    internal static async Task<(INativeGuildPairProcess Process, NativeGuildPairDeadline Deadline)> AttachOwnedAsync(
        INativeUnityOwnedHandle launcher,
        Func<INativeUnityOwnedHandle, INativeGuildPairProcess> createOwner,
        Func<INativeGuildPairProcess, NativeGuildPairDeadline> attach,
        INativeGuildPairProcessProbe probe)
    {
        INativeGuildPairProcess? owned = null;
        try
        {
            owned = createOwner(launcher);
            return (owned, attach(owned));
        }
        catch (Exception failure)
        {
            Exception? cleanupFailure = owned is null
                ? await CleanupHandleAsync(launcher).ConfigureAwait(false)
                : await CleanupOwnedProcessAsync(owned, probe).ConfigureAwait(false);
            Rethrow(failure, cleanupFailure);
            throw new UnreachableException();
        }
    }

    private static async Task<Exception?> CleanupRawProcessAsync(Process process)
    {
        var failures = new List<Exception>();
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception exception) { failures.Add(exception); }
        try
        {
            if (!process.HasExited)
            {
                using var cancellation = new CancellationTokenSource(DetachedCleanupTimeout);
                try { await process.WaitForExitAsync(cancellation.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
        }
        catch (Exception exception) { failures.Add(exception); }
        try
        {
            if (!process.HasExited)
                failures.Add(new InvalidOperationException("The detached Unity launcher remained running after cleanup."));
        }
        catch (Exception exception) { failures.Add(exception); }
        try { process.Dispose(); }
        catch (Exception exception) { failures.Add(exception); }
        return Collapse(failures);
    }

    private static async Task<Exception?> CleanupHandleAsync(INativeUnityOwnedHandle launcher)
    {
        var failures = new List<Exception>();
        try { if (!launcher.HasExited) launcher.KillTree(); }
        catch (Exception exception) { failures.Add(exception); }
        try
        {
            using var cancellation = new CancellationTokenSource(DetachedCleanupTimeout);
            try { await launcher.WaitForExitAsync(cancellation.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        catch (Exception exception) { failures.Add(exception); }
        try
        {
            if (!launcher.HasExited)
                failures.Add(new InvalidOperationException("The detached Unity launcher handle remained running after cleanup."));
        }
        catch (Exception exception) { failures.Add(exception); }
        try { launcher.Dispose(); }
        catch (Exception exception) { failures.Add(exception); }
        return Collapse(failures);
    }

    private static async Task<Exception?> CleanupOwnedProcessAsync(INativeGuildPairProcess process, INativeGuildPairProcessProbe probe)
    {
        var failures = new List<Exception>();
        try { process.KillOwnedProcessTree(); }
        catch (Exception exception) { failures.Add(exception); }
        try { await process.WaitForExitAsync(DetachedCleanupTimeout).ConfigureAwait(false); }
        catch (Exception exception) { failures.Add(exception); }
        try { process.Dispose(); }
        catch (Exception exception) { failures.Add(exception); }
        try
        {
            Exception? ownershipFailure = process.VerifyAllStopped(probe);
            if (ownershipFailure is not null) failures.Add(ownershipFailure);
        }
        catch (Exception exception) { failures.Add(exception); }
        return Collapse(failures);
    }

    private static Exception? Collapse(List<Exception> failures)
        => failures.Count switch { 0 => null, 1 => failures[0], _ => new AggregateException(failures) };

    private static void Rethrow(Exception failure, Exception? cleanupFailure)
    {
        if (cleanupFailure is null) ExceptionDispatchInfo.Capture(failure).Throw();
        throw new AggregateException(failure, cleanupFailure);
    }
}

internal readonly record struct NativeProcessIdentity(int ProcessId, DateTime StartTimeUtc);

/// <summary>Pure ownership ledger: process discovery is allowed to fail after an identity is recorded.</summary>
internal sealed class NativeUnityCandidateLedger(IEnumerable<NativeProcessIdentity> baseline)
{
    private readonly HashSet<NativeProcessIdentity> _baseline = new(baseline);
    private readonly HashSet<NativeProcessIdentity> _identities = [];
    internal int Count => _identities.Count;
    internal IReadOnlyCollection<NativeProcessIdentity> Identities => _identities;
    internal NativeProcessIdentity Single => _identities.Single();
    internal bool Contains(NativeProcessIdentity identity) => _identities.Contains(identity);
    internal bool Remember(NativeProcessIdentity identity) => !_baseline.Contains(identity) && _identities.Add(identity);
}

internal sealed class WindowsProcessProbe : INativeGuildPairProcessProbe
{
    public NativeGuildPairProbeResult Probe(int processId, DateTime startTimeUtc)
    {
        try
        {
            using Process current = Process.GetProcessById(processId);
            return current.StartTime.ToUniversalTime() == startTimeUtc
                ? NativeGuildPairProbeResult.SameProcessRunning
                : NativeGuildPairProbeResult.NotRunningOrReused;
        }
        catch (ArgumentException) { return NativeGuildPairProbeResult.NotRunningOrReused; }
        catch (InvalidOperationException) { return NativeGuildPairProbeResult.NotRunningOrReused; }
    }
}

internal sealed class NativeGuildPairCleanup(INativeGuildPairMonotonicClock clock, Action hostDispose, Action zoneStop, INativeGuildPairProcessProbe probe)
{
    private static readonly TimeSpan ForcedExitWaitLimit = TimeSpan.FromSeconds(2);
    private INativeGuildPairProcess? _process;
    private NativeGuildPairDeadline? _deadline;
    private bool _cleanupStarted;
    private Exception? _cleanupFailure;

    internal NativeGuildPairDeadline AttachProcess(INativeGuildPairProcess process, TimeSpan totalTimeout)
    {
        if (_process is not null) throw new InvalidOperationException("The owned Unity process is already attached.");
        _process = process;
        _deadline = new NativeGuildPairDeadline(clock, totalTimeout);
        return _deadline;
    }

    internal Task WaitForNormalExitAsync(TimeSpan limit)
        => _process is null || _deadline is null ? Task.CompletedTask : _process.WaitForExitAsync(_deadline.Cap(limit));

    internal async Task<Exception?> CleanupAsync()
    {
        if (_cleanupStarted) return _cleanupFailure;
        _cleanupStarted = true;
        var failures = new List<Exception>();
        if (_process is not null)
        {
            Run(_process.KillOwnedProcessTree, failures);
            if (_deadline is not null)
            {
                TimeSpan wait = _deadline.Cap(ForcedExitWaitLimit);
                if (wait > TimeSpan.Zero) await RunAsync(() => _process.WaitForExitAsync(wait), failures);
            }
            Run(_process.Dispose, failures);
        }
        Run(hostDispose, failures);
        Run(zoneStop, failures);
        if (_process is not null)
        {
            Exception? ownershipFailure = Run(
                () => _process.VerifyAllStopped(probe), failures,
                defaultValue: new InvalidOperationException("Owned Unity process verification failed."));
            if (ownershipFailure is not null) failures.Add(ownershipFailure);
        }
        _cleanupFailure = failures.Count == 0 ? null : new AggregateException(failures);
        return _cleanupFailure;
    }

    internal static void Rethrow(ExceptionDispatchInfo? bodyFailure, Exception? cleanupFailure)
    {
        if (bodyFailure is null)
        {
            if (cleanupFailure is not null) ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            return;
        }
        if (cleanupFailure is null)
        {
            bodyFailure.Throw();
            return;
        }
        var failures = new List<Exception> { bodyFailure.SourceException };
        if (cleanupFailure is AggregateException aggregate) failures.AddRange(aggregate.InnerExceptions);
        else failures.Add(cleanupFailure);
        throw new AggregateException(failures);
    }

    private static void Run(Action action, List<Exception> failures)
    {
        try { action(); }
        catch (Exception exception) { failures.Add(exception); }
    }

    private static T Run<T>(Func<T> action, List<Exception> failures, T defaultValue)
    {
        try { return action(); }
        catch (Exception exception) { failures.Add(exception); return defaultValue; }
    }

    private static async Task RunAsync(Func<Task> action, List<Exception> failures)
    {
        try { await action(); }
        catch (Exception exception) { failures.Add(exception); }
    }
}

/// <summary>
/// Keeps the production Gateway tick alive while Unity's native EditMode runner drives the real UDP client.
/// The selected Unity test owns client assertions; this fixture owns Redis, zone admission and HTTP idempotency.
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class NativeUnityGatewayGuildPairTests(RedisContainerFixture redis)
{
    private const string ZoneManagerId = "00000000-0000-0000-0000-000000000701";
    private const string UnityVariable = "SEAMLESS_NATIVE_GUILD_UNITY_EDITOR";
    private const string UnityProjectVariable = "SEAMLESS_NATIVE_GUILD_UNITY_PROJECT";
    private const string UnityFilter = "NativeGatewayGuildPairTests.ProductionGateway_CreateReconnectsWithFrozenPayloadAndCommitsCanonicalSnapshot";
    private static readonly TimeSpan NativeTotalTimeout = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan UnityGracefulExitTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan UnityForcedExitTimeout = TimeSpan.FromSeconds(2);

    [NativeGatewayGuildPairFact]
    public async Task ProductionGateway_AndNativeUnity_CommitOneRecordedCreateAfterReconnect()
    {
        string unityEditor = Environment.GetEnvironmentVariable(UnityVariable) ?? string.Empty;
        string unityProject = Environment.GetEnvironmentVariable(UnityProjectVariable) ?? string.Empty;
        Assert.True(File.Exists(unityEditor), "The explicit native Unity editor path is unavailable.");
        Assert.True(Directory.Exists(unityProject), "The explicit native Unity project path is unavailable.");

        string authSecret = "native-auth-" + Guid.NewGuid().ToString("N");
        string connectionKey = "native-key-" + Guid.NewGuid().ToString("N");
        string authSessionId = Guid.NewGuid().ToString("D");
        string userId = "native-guild-user";
        string prefix = "native-guild-pair-" + Guid.NewGuid().ToString("N");
        string token = AuthTokenCodec.IssueV3(userId, "Native Guild", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
        var api = new NativeGuildProgressHandler();
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        var expectedCommits = new Dictionary<string, gatewayapp::ZoneAdmissionCommitted2Packet>(StringComparer.Ordinal);
        var committed = new List<gatewayapp::ZoneAdmissionCommitted2Packet>();
        var normalCloseByRetirement = new Dictionary<string, gatewayapp::ZoneNormalCloseBegin2Packet>(StringComparer.Ordinal);
        var normalReceiptByRetirement = new Dictionary<string, gatewayapp::ZoneSourceRetireReceipt2Packet>(StringComparer.Ordinal);
        var normalAppliedByRetirement = new Dictionary<string, gatewayapp::ZoneNormalRetirementApplied2Packet>(StringComparer.Ordinal);
        var normalAppliedReceipts = new List<gatewayapp::ZoneNormalRetirementAppliedReceipt2Packet>();
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => SendZoneRegistration(zoneProcessor, peer));
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            Assert.Equal("Initial", packet.AdmissionPurpose);
            Assert.Equal(string.Empty, packet.TransferId);
            expectedCommits[packet.AdmissionAttemptId] = CommitFromJoin(packet);
            SendZoneReady(zoneProcessor, peer, packet);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneAdmissionCommitted2Packet, NetPeer>((packet, peer) =>
        {
            Assert.True(expectedCommits.TryGetValue(packet.AdmissionAttemptId, out gatewayapp::ZoneAdmissionCommitted2Packet? expected), "Committed2 must match a preceding ClientJoin2 admission.");
            AssertFullTuple(expected!, packet);
            committed.Add(CopyCommit(packet));
            SendCommittedReceipt(zoneProcessor, peer, packet);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneNormalCloseBegin2Packet, NetPeer>((packet, peer) =>
        {
            Assert.True(expectedCommits.TryGetValue(packet.AdmissionAttemptId, out gatewayapp::ZoneAdmissionCommitted2Packet? source), "Normal close must name the committed source admission.");
            AssertNormalCloseMatchesCommit(source!, packet);
            Assert.True(Guid.TryParseExact(packet.RetirementId, "D", out _));
            if (normalCloseByRetirement.TryGetValue(packet.RetirementId, out gatewayapp::ZoneNormalCloseBegin2Packet? replay))
                AssertSameNormalCloseBegin(replay, packet);
            else normalCloseByRetirement.Add(packet.RetirementId, CopyNormalCloseBegin(packet));
            SendNormalCloseReady(zoneProcessor, peer, packet);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneSourceRetire2Packet, NetPeer>((packet, peer) =>
        {
            Assert.True(normalCloseByRetirement.TryGetValue(packet.RetirementId, out gatewayapp::ZoneNormalCloseBegin2Packet? begin), "Source retire must follow the exact close begin.");
            AssertSourceRetireMatchesClose(begin!, packet);
            if (!normalReceiptByRetirement.TryGetValue(packet.RetirementId, out gatewayapp::ZoneSourceRetireReceipt2Packet? receipt))
            {
                receipt = SourceRetireReceipt(packet, Guid.NewGuid().ToString("D"));
                normalReceiptByRetirement.Add(packet.RetirementId, receipt);
            }
            else AssertSourceRetireMatchesReceipt(packet, receipt);
            SendControl(zoneProcessor, peer, CopySourceRetireReceipt(receipt));
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneSourceRetireConfirm2Packet, NetPeer>((packet, peer) =>
        {
            Assert.True(normalReceiptByRetirement.TryGetValue(packet.RetirementId, out gatewayapp::ZoneSourceRetireReceipt2Packet? receipt), "Source retire confirm must name the recorded receipt.");
            AssertConfirmMatchesReceipt(packet, receipt!);
            if (!normalAppliedByRetirement.TryGetValue(packet.RetirementId, out gatewayapp::ZoneNormalRetirementApplied2Packet? applied))
            {
                applied = NormalRetirementApplied(packet, Guid.NewGuid().ToString("D"));
                normalAppliedByRetirement.Add(packet.RetirementId, applied);
            }
            else AssertConfirmMatchesApplied(packet, applied);
            SendControl(zoneProcessor, peer, CopyNormalRetirementApplied(applied));
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneNormalRetirementAppliedReceipt2Packet, NetPeer>((packet, _) =>
        {
            Assert.True(normalAppliedByRetirement.TryGetValue(packet.RetirementId, out gatewayapp::ZoneNormalRetirementApplied2Packet? applied), "Applied receipt must name the sent Applied obligation.");
            AssertAppliedReceiptMatchesApplied(packet, applied!);
            normalAppliedReceipts.Add(CopyNormalRetirementAppliedReceipt(packet));
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoinPacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };

        Production.GatewayRunHandle? host = null;
        var processProbe = new WindowsProcessProbe();
        NativeGuildPairCleanup cleanup = new(new StopwatchMonotonicClock(), () => host?.Dispose(), zone.Stop, processProbe);
        OwnedUnityEditorProcessAdapter? unityOwner = null;
        bool resultsWritten = false;
        string suffix = Guid.NewGuid().ToString("N");
        const string tempRoot = @"C:\Temp";
        Directory.CreateDirectory(tempRoot);
        string results = Path.Combine(tempRoot, "seamless-native-guild-" + suffix + ".xml");
        string log = Path.Combine(tempRoot, "seamless-native-guild-" + suffix + ".log");
        ExceptionDispatchInfo? bodyFailure = null;
        try
        {
            Assert.True(zone.Start(0));
            using ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(redis.ConnectionString);
            SeedGhostZoneAuthority(topology.GetDatabase(), prefix, ZoneManagerId, "NativeZone", 71, zone.LocalPort);
            Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
                "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET" => "native-progress-secret", "GATEWAY_REALTIME_STORE" => "redis",
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "native-guild-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REDIS_CONNECTION_STRING" => redis.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
            });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "native-guild-gateway" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, redis.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1/"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new SingleZoneManager(zone.LocalPort),
                RemoteGuildFrameShouldFailForTesting: frame => api.CreateRequests > 0 && api.TryConsumeFirstFrameFailure(frame),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            api.Catalog = () => (host.CatalogVersion, host.CatalogFingerprint);

            var start = new ProcessStartInfo(unityEditor)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = unityProject,
            };
            start.ArgumentList.Add("-batchmode");
            start.ArgumentList.Add("-nographics");
            start.ArgumentList.Add("-projectPath"); start.ArgumentList.Add(unityProject);
            start.ArgumentList.Add("-runTests"); start.ArgumentList.Add("-testPlatform"); start.ArgumentList.Add("EditMode");
            start.ArgumentList.Add("-testFilter"); start.ArgumentList.Add(UnityFilter);
            start.ArgumentList.Add("-testResults"); start.ArgumentList.Add(results);
            start.ArgumentList.Add("-logFile"); start.ArgumentList.Add(log);
            start.Environment["SEAMLESS_NATIVE_GUILD_GATEWAY_PORT"] = host.ClientPort.ToString();
            start.Environment["SEAMLESS_NATIVE_GUILD_CONNECTION_KEY"] = connectionKey;
            start.Environment["GATEWAY_CONNECTION_KEY"] = connectionKey;
            start.Environment["SEAMLESS_NATIVE_GUILD_AUTH_TOKEN"] = token;
            start.Environment["SEAMLESS_NATIVE_GUILD_USER_ID"] = userId;
            IReadOnlyList<NativeProcessIdentity> editorBaseline = OwnedUnityEditorProcessAdapter.Snapshot(unityEditor);
            (unityOwner, NativeGuildPairDeadline deadline) = await NativeUnityProcessAttachment.StartAndAttachAsync(
                start, unityEditor, editorBaseline, cleanup, NativeTotalTimeout);
            await unityOwner.ResolveAsync(deadline.Cap(TimeSpan.FromSeconds(8)));
            while (!unityOwner.HasExited && deadline.Remaining > UnityGracefulExitTimeout + UnityForcedExitTimeout)
            {
                zone.PollEvents();
                host.Tick();
                if (File.Exists(results)) { resultsWritten = true; break; }
                await Task.Delay(2);
            }
            if (resultsWritten && !unityOwner.HasExited)
                await cleanup.WaitForNormalExitAsync(UnityGracefulExitTimeout);

            Assert.True(resultsWritten || File.Exists(results), "Unity did not write its selected-test result XML.");
            XDocument xml = XDocument.Load(results);
            Assert.True(api.AdmissionRequests > 0, "Native Unity did not reach the production Gateway HTTP admission boundary.");
            Assert.Null(host.LastRemoteAdmissionOutcome);
            Assert.DoesNotContain(xml.Descendants().Attributes("result"), attribute => string.Equals(attribute.Value, "Failed", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(2, api.PrepareRequests.Count); Assert.Equal(2, api.ActivateRequests.Count); Assert.Empty(api.UnexpectedPaths);
            Assert.Equal(new long[] { 1, 2 }, api.RegisteredConsumerEpochs);
            Assert.Equal(2, api.CreateRequests);
            Assert.Equal(2, committed.Count);
            Assert.Single(normalCloseByRetirement); Assert.Single(normalReceiptByRetirement);
            Assert.Single(normalAppliedByRetirement); Assert.NotEmpty(normalAppliedReceipts);
            Assert.Equal(1, api.MutationCount);
            Assert.Single(api.OperationIds.Distinct(StringComparer.Ordinal));
            Assert.Single(api.Names.Distinct(StringComparer.Ordinal));
            Assert.True(api.RecordedReplayCount >= 1);
            Assert.True(api.OwnSnapshotReads >= 2);
        }
        catch (Exception exception)
        {
            bodyFailure = ExceptionDispatchInfo.Capture(exception);
        }
        Exception? cleanupFailure = await cleanup.CleanupAsync();
        NativeGuildPairCleanup.Rethrow(bodyFailure, cleanupFailure);
        // The selected native run leaves its non-secret XML assertion evidence in C:\Temp; its raw Unity log
        // is never needed for a successful run and is removed only after all cleanup stages have succeeded.
        TryDelete(log);
    }

    private static void SendZoneRegistration(NetPacketProcessor processor, NetPeer peer)
    {
        var writer = new NetDataWriter();
        processor.Write(writer, new gatewayapp::ZoneRegister4Packet { ServerSecret = "test-server-secret", ZoneId = 71, ZoneManagerId = ZoneManagerId, ZoneName = "NativeZone", ZoneGeneration = 1, CoordinateProtocolVersion = 1, BootLifecycleId = Guid.Parse(ZoneManagerId).ToString("N") });
        peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
    }

    private static void SendZoneReady(NetPacketProcessor processor, NetPeer peer, gatewayapp::ClientJoin2Packet join)
    {
        var writer = new NetDataWriter();
        processor.Write(writer, new gatewayapp::ZoneInitialAdmissionResult2Packet
        {
            Outcome = "Ready", SessionId = join.SessionId, UserId = join.UserId, AuthSessionId = join.AuthSessionId,
            SessionEpoch = join.SessionEpoch, ConsumerEpoch = join.ConsumerEpoch, ConsumerClaimId = join.ConsumerClaimId,
            GatewayInstanceId = join.GatewayInstanceId, RoutingOwnerFencingToken = join.RoutingOwnerFencingToken,
            PlacementId = join.PlacementId, ZoneId = join.ZoneId, ZoneName = join.ZoneName, ZoneGeneration = join.ZoneGeneration,
            AdmissionAttemptId = join.AdmissionAttemptId, AdmissionPurpose = join.AdmissionPurpose, TransferId = join.TransferId,
        });
        peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
    }

    private static gatewayapp::ZoneAdmissionCommitted2Packet CommitFromJoin(gatewayapp::ClientJoin2Packet value) => new()
    {
        ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId,
        SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId,
        GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
        PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration,
        AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId,
    };

    private static gatewayapp::ZoneAdmissionCommitted2Packet CopyCommit(gatewayapp::ZoneAdmissionCommitted2Packet value) => new()
    {
        ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId,
        SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId,
        GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
        PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration,
        AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId,
    };

    private static void SendCommittedReceipt(NetPacketProcessor processor, NetPeer peer, gatewayapp::ZoneAdmissionCommitted2Packet value)
    {
        var writer = new NetDataWriter();
        processor.Write(writer, new gatewayapp::ZoneAdmissionCommittedReceipt2Packet
        {
            ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId,
            SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId,
            GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
            PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration,
            AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId,
        });
        peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
    }

    private static void SendNormalCloseReady(NetPacketProcessor processor, NetPeer peer, gatewayapp::ZoneNormalCloseBegin2Packet begin)
    {
        SendControl(processor, peer, new gatewayapp::ZoneNormalCloseReady2Packet
        {
            ProtocolVersion = begin.ProtocolVersion, SessionId = begin.SessionId, UserId = begin.UserId, AuthSessionId = begin.AuthSessionId,
            SessionEpoch = begin.SessionEpoch, ConsumerEpoch = begin.ConsumerEpoch, ConsumerClaimId = begin.ConsumerClaimId,
            GatewayInstanceId = begin.GatewayInstanceId, RoutingOwnerFencingToken = begin.RoutingOwnerFencingToken,
            PlacementId = begin.PlacementId, ZoneId = begin.ZoneId, ZoneName = begin.ZoneName, ZoneGeneration = begin.ZoneGeneration,
            AdmissionAttemptId = begin.AdmissionAttemptId, AdmissionPurpose = begin.AdmissionPurpose, TransferId = begin.TransferId,
            RetirementId = begin.RetirementId, FinalEventSequence = 0, // This fake Zone creates no events, so the drain is empty.
        });
    }

    private static gatewayapp::ZoneNormalCloseBegin2Packet CopyNormalCloseBegin(gatewayapp::ZoneNormalCloseBegin2Packet value) => new()
    {
        ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId,
        SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId,
        GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
        PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration,
        AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId,
        RetirementId = value.RetirementId,
    };

    private static gatewayapp::ZoneSourceRetireReceipt2Packet SourceRetireReceipt(gatewayapp::ZoneSourceRetire2Packet value, string receiptId) => new()
    {
        ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId,
        SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId,
        GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
        PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration,
        AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId,
        RetirementId = value.RetirementId, RetirementReason = value.RetirementReason, FinalEventSequence = value.FinalEventSequence,
        ReceiptId = receiptId,
    };

    private static gatewayapp::ZoneSourceRetireReceipt2Packet CopySourceRetireReceipt(gatewayapp::ZoneSourceRetireReceipt2Packet value) => new()
    {
        ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId,
        SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId,
        GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
        PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration,
        AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId,
        RetirementId = value.RetirementId, RetirementReason = value.RetirementReason, FinalEventSequence = value.FinalEventSequence,
        ReceiptId = value.ReceiptId,
    };

    private static gatewayapp::ZoneNormalRetirementApplied2Packet NormalRetirementApplied(gatewayapp::ZoneSourceRetireConfirm2Packet value, string appliedId) => new()
    {
        ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId,
        SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId,
        GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
        PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration,
        AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId,
        RetirementId = value.RetirementId, RetirementReason = value.RetirementReason, FinalEventSequence = value.FinalEventSequence,
        SourceRetireReceiptId = value.ReceiptId, AppliedId = appliedId,
    };

    private static gatewayapp::ZoneNormalRetirementApplied2Packet CopyNormalRetirementApplied(gatewayapp::ZoneNormalRetirementApplied2Packet value) => new()
    {
        ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId,
        SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId,
        GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
        PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration,
        AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId,
        RetirementId = value.RetirementId, RetirementReason = value.RetirementReason, FinalEventSequence = value.FinalEventSequence,
        SourceRetireReceiptId = value.SourceRetireReceiptId, AppliedId = value.AppliedId,
    };

    private static gatewayapp::ZoneNormalRetirementAppliedReceipt2Packet CopyNormalRetirementAppliedReceipt(gatewayapp::ZoneNormalRetirementAppliedReceipt2Packet value) => new()
    {
        ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId,
        SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId,
        GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
        PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration,
        AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId,
        RetirementId = value.RetirementId, RetirementReason = value.RetirementReason, FinalEventSequence = value.FinalEventSequence,
        SourceRetireReceiptId = value.SourceRetireReceiptId, AppliedId = value.AppliedId,
    };

    private static void SendControl(NetPacketProcessor processor, NetPeer peer, object packet)
    {
        var writer = new NetDataWriter();
        switch (packet)
        {
            case gatewayapp::ZoneNormalCloseReady2Packet ready: processor.Write(writer, ready); break;
            case gatewayapp::ZoneSourceRetireReceipt2Packet receipt: processor.Write(writer, receipt); break;
            case gatewayapp::ZoneNormalRetirementApplied2Packet applied: processor.Write(writer, applied); break;
            default: throw new ArgumentOutOfRangeException(nameof(packet));
        }
        peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
    }

    private static void AssertNormalCloseMatchesCommit(gatewayapp::ZoneAdmissionCommitted2Packet expected, gatewayapp::ZoneNormalCloseBegin2Packet actual)
    {
        Assert.Equal(expected.ProtocolVersion, actual.ProtocolVersion); Assert.Equal(expected.SessionId, actual.SessionId); Assert.Equal(expected.UserId, actual.UserId);
        Assert.Equal(expected.AuthSessionId, actual.AuthSessionId); Assert.Equal(expected.SessionEpoch, actual.SessionEpoch); Assert.Equal(expected.ConsumerEpoch, actual.ConsumerEpoch);
        Assert.Equal(expected.ConsumerClaimId, actual.ConsumerClaimId); Assert.Equal(expected.GatewayInstanceId, actual.GatewayInstanceId); Assert.Equal(expected.RoutingOwnerFencingToken, actual.RoutingOwnerFencingToken);
        Assert.Equal(expected.PlacementId, actual.PlacementId); Assert.Equal(expected.ZoneId, actual.ZoneId); Assert.Equal(expected.ZoneName, actual.ZoneName); Assert.Equal(expected.ZoneGeneration, actual.ZoneGeneration);
        Assert.Equal(expected.AdmissionAttemptId, actual.AdmissionAttemptId); Assert.Equal(expected.AdmissionPurpose, actual.AdmissionPurpose); Assert.Equal(expected.TransferId, actual.TransferId);
        Assert.Equal("Initial", actual.AdmissionPurpose); Assert.Equal(string.Empty, actual.TransferId);
    }

    private static void AssertSameNormalCloseBegin(gatewayapp::ZoneNormalCloseBegin2Packet expected, gatewayapp::ZoneNormalCloseBegin2Packet actual)
    {
        Assert.Equal(expected.ProtocolVersion, actual.ProtocolVersion); Assert.Equal(expected.SessionId, actual.SessionId); Assert.Equal(expected.UserId, actual.UserId); Assert.Equal(expected.AuthSessionId, actual.AuthSessionId);
        Assert.Equal(expected.SessionEpoch, actual.SessionEpoch); Assert.Equal(expected.ConsumerEpoch, actual.ConsumerEpoch); Assert.Equal(expected.ConsumerClaimId, actual.ConsumerClaimId); Assert.Equal(expected.GatewayInstanceId, actual.GatewayInstanceId); Assert.Equal(expected.RoutingOwnerFencingToken, actual.RoutingOwnerFencingToken);
        Assert.Equal(expected.PlacementId, actual.PlacementId); Assert.Equal(expected.ZoneId, actual.ZoneId); Assert.Equal(expected.ZoneName, actual.ZoneName); Assert.Equal(expected.ZoneGeneration, actual.ZoneGeneration); Assert.Equal(expected.AdmissionAttemptId, actual.AdmissionAttemptId); Assert.Equal(expected.AdmissionPurpose, actual.AdmissionPurpose); Assert.Equal(expected.TransferId, actual.TransferId); Assert.Equal(expected.RetirementId, actual.RetirementId);
    }

    private static void AssertSourceRetireMatchesClose(gatewayapp::ZoneNormalCloseBegin2Packet expected, gatewayapp::ZoneSourceRetire2Packet actual)
    {
        Assert.Equal(expected.ProtocolVersion, actual.ProtocolVersion); Assert.Equal(expected.SessionId, actual.SessionId); Assert.Equal(expected.UserId, actual.UserId); Assert.Equal(expected.AuthSessionId, actual.AuthSessionId);
        Assert.Equal(expected.SessionEpoch, actual.SessionEpoch); Assert.Equal(expected.ConsumerEpoch, actual.ConsumerEpoch); Assert.Equal(expected.ConsumerClaimId, actual.ConsumerClaimId); Assert.Equal(expected.GatewayInstanceId, actual.GatewayInstanceId); Assert.Equal(expected.RoutingOwnerFencingToken, actual.RoutingOwnerFencingToken);
        Assert.Equal(expected.PlacementId, actual.PlacementId); Assert.Equal(expected.ZoneId, actual.ZoneId); Assert.Equal(expected.ZoneName, actual.ZoneName); Assert.Equal(expected.ZoneGeneration, actual.ZoneGeneration); Assert.Equal(expected.AdmissionAttemptId, actual.AdmissionAttemptId); Assert.Equal(expected.AdmissionPurpose, actual.AdmissionPurpose); Assert.Equal(expected.TransferId, actual.TransferId); Assert.Equal(expected.RetirementId, actual.RetirementId);
        Assert.Equal("Close", actual.RetirementReason); Assert.Equal(0, actual.FinalEventSequence);
    }

    private static void AssertSourceRetireMatchesReceipt(gatewayapp::ZoneSourceRetire2Packet expected, gatewayapp::ZoneSourceRetireReceipt2Packet actual)
    {
        Assert.Equal(expected.ProtocolVersion, actual.ProtocolVersion); Assert.Equal(expected.SessionId, actual.SessionId); Assert.Equal(expected.UserId, actual.UserId); Assert.Equal(expected.AuthSessionId, actual.AuthSessionId);
        Assert.Equal(expected.SessionEpoch, actual.SessionEpoch); Assert.Equal(expected.ConsumerEpoch, actual.ConsumerEpoch); Assert.Equal(expected.ConsumerClaimId, actual.ConsumerClaimId); Assert.Equal(expected.GatewayInstanceId, actual.GatewayInstanceId); Assert.Equal(expected.RoutingOwnerFencingToken, actual.RoutingOwnerFencingToken);
        Assert.Equal(expected.PlacementId, actual.PlacementId); Assert.Equal(expected.ZoneId, actual.ZoneId); Assert.Equal(expected.ZoneName, actual.ZoneName); Assert.Equal(expected.ZoneGeneration, actual.ZoneGeneration); Assert.Equal(expected.AdmissionAttemptId, actual.AdmissionAttemptId); Assert.Equal(expected.AdmissionPurpose, actual.AdmissionPurpose); Assert.Equal(expected.TransferId, actual.TransferId); Assert.Equal(expected.RetirementId, actual.RetirementId); Assert.Equal(expected.RetirementReason, actual.RetirementReason); Assert.Equal(expected.FinalEventSequence, actual.FinalEventSequence); Assert.True(Guid.TryParseExact(actual.ReceiptId, "D", out _));
    }

    private static void AssertConfirmMatchesReceipt(gatewayapp::ZoneSourceRetireConfirm2Packet actual, gatewayapp::ZoneSourceRetireReceipt2Packet expected)
    {
        Assert.Equal(expected.ProtocolVersion, actual.ProtocolVersion); Assert.Equal(expected.SessionId, actual.SessionId); Assert.Equal(expected.UserId, actual.UserId); Assert.Equal(expected.AuthSessionId, actual.AuthSessionId);
        Assert.Equal(expected.SessionEpoch, actual.SessionEpoch); Assert.Equal(expected.ConsumerEpoch, actual.ConsumerEpoch); Assert.Equal(expected.ConsumerClaimId, actual.ConsumerClaimId); Assert.Equal(expected.GatewayInstanceId, actual.GatewayInstanceId); Assert.Equal(expected.RoutingOwnerFencingToken, actual.RoutingOwnerFencingToken);
        Assert.Equal(expected.PlacementId, actual.PlacementId); Assert.Equal(expected.ZoneId, actual.ZoneId); Assert.Equal(expected.ZoneName, actual.ZoneName); Assert.Equal(expected.ZoneGeneration, actual.ZoneGeneration); Assert.Equal(expected.AdmissionAttemptId, actual.AdmissionAttemptId); Assert.Equal(expected.AdmissionPurpose, actual.AdmissionPurpose); Assert.Equal(expected.TransferId, actual.TransferId); Assert.Equal(expected.RetirementId, actual.RetirementId); Assert.Equal(expected.RetirementReason, actual.RetirementReason); Assert.Equal(expected.FinalEventSequence, actual.FinalEventSequence); Assert.Equal(expected.ReceiptId, actual.ReceiptId);
    }

    private static void AssertConfirmMatchesApplied(gatewayapp::ZoneSourceRetireConfirm2Packet expected, gatewayapp::ZoneNormalRetirementApplied2Packet actual)
    {
        Assert.Equal(expected.ProtocolVersion, actual.ProtocolVersion); Assert.Equal(expected.SessionId, actual.SessionId); Assert.Equal(expected.UserId, actual.UserId); Assert.Equal(expected.AuthSessionId, actual.AuthSessionId);
        Assert.Equal(expected.SessionEpoch, actual.SessionEpoch); Assert.Equal(expected.ConsumerEpoch, actual.ConsumerEpoch); Assert.Equal(expected.ConsumerClaimId, actual.ConsumerClaimId); Assert.Equal(expected.GatewayInstanceId, actual.GatewayInstanceId); Assert.Equal(expected.RoutingOwnerFencingToken, actual.RoutingOwnerFencingToken);
        Assert.Equal(expected.PlacementId, actual.PlacementId); Assert.Equal(expected.ZoneId, actual.ZoneId); Assert.Equal(expected.ZoneName, actual.ZoneName); Assert.Equal(expected.ZoneGeneration, actual.ZoneGeneration); Assert.Equal(expected.AdmissionAttemptId, actual.AdmissionAttemptId); Assert.Equal(expected.AdmissionPurpose, actual.AdmissionPurpose); Assert.Equal(expected.TransferId, actual.TransferId); Assert.Equal(expected.RetirementId, actual.RetirementId); Assert.Equal(expected.RetirementReason, actual.RetirementReason); Assert.Equal(expected.FinalEventSequence, actual.FinalEventSequence); Assert.Equal(expected.ReceiptId, actual.SourceRetireReceiptId); Assert.True(Guid.TryParseExact(actual.AppliedId, "D", out _));
    }

    private static void AssertAppliedReceiptMatchesApplied(gatewayapp::ZoneNormalRetirementAppliedReceipt2Packet actual, gatewayapp::ZoneNormalRetirementApplied2Packet expected)
    {
        Assert.Equal(expected.ProtocolVersion, actual.ProtocolVersion); Assert.Equal(expected.SessionId, actual.SessionId); Assert.Equal(expected.UserId, actual.UserId); Assert.Equal(expected.AuthSessionId, actual.AuthSessionId);
        Assert.Equal(expected.SessionEpoch, actual.SessionEpoch); Assert.Equal(expected.ConsumerEpoch, actual.ConsumerEpoch); Assert.Equal(expected.ConsumerClaimId, actual.ConsumerClaimId); Assert.Equal(expected.GatewayInstanceId, actual.GatewayInstanceId); Assert.Equal(expected.RoutingOwnerFencingToken, actual.RoutingOwnerFencingToken);
        Assert.Equal(expected.PlacementId, actual.PlacementId); Assert.Equal(expected.ZoneId, actual.ZoneId); Assert.Equal(expected.ZoneName, actual.ZoneName); Assert.Equal(expected.ZoneGeneration, actual.ZoneGeneration); Assert.Equal(expected.AdmissionAttemptId, actual.AdmissionAttemptId); Assert.Equal(expected.AdmissionPurpose, actual.AdmissionPurpose); Assert.Equal(expected.TransferId, actual.TransferId); Assert.Equal(expected.RetirementId, actual.RetirementId); Assert.Equal(expected.RetirementReason, actual.RetirementReason); Assert.Equal(expected.FinalEventSequence, actual.FinalEventSequence); Assert.Equal(expected.SourceRetireReceiptId, actual.SourceRetireReceiptId); Assert.Equal(expected.AppliedId, actual.AppliedId);
    }

    private static void AssertFullTuple(gatewayapp::ZoneAdmissionCommitted2Packet expected, gatewayapp::ZoneAdmissionCommitted2Packet actual)
    {
        Assert.Equal(expected.ProtocolVersion, actual.ProtocolVersion); Assert.Equal(expected.SessionId, actual.SessionId); Assert.Equal(expected.UserId, actual.UserId);
        Assert.Equal(expected.AuthSessionId, actual.AuthSessionId); Assert.Equal(expected.SessionEpoch, actual.SessionEpoch); Assert.Equal(expected.ConsumerEpoch, actual.ConsumerEpoch);
        Assert.Equal(expected.ConsumerClaimId, actual.ConsumerClaimId); Assert.Equal(expected.GatewayInstanceId, actual.GatewayInstanceId); Assert.Equal(expected.RoutingOwnerFencingToken, actual.RoutingOwnerFencingToken);
        Assert.Equal(expected.PlacementId, actual.PlacementId); Assert.Equal(expected.ZoneId, actual.ZoneId); Assert.Equal(expected.ZoneName, actual.ZoneName); Assert.Equal(expected.ZoneGeneration, actual.ZoneGeneration);
        Assert.Equal(expected.AdmissionAttemptId, actual.AdmissionAttemptId); Assert.Equal(expected.AdmissionPurpose, actual.AdmissionPurpose); Assert.Equal(expected.TransferId, actual.TransferId);
        Assert.Equal("Initial", actual.AdmissionPurpose); Assert.Equal(string.Empty, actual.TransferId);
    }

    private static void SeedGhostZoneAuthority(IDatabase database, string prefix, string managerId, string zoneName, int zoneId, int port)
    {
        database.HashSet(prefix + ":{zone-registry}:zones", managerId,
            JsonSerializer.Serialize(new { id = managerId, z = zoneId, g = 1, n = zoneName, ip = "127.0.0.1", p = port, e = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds() }));
        database.StreamAdd(prefix + $":{{zone-registry}}:ghost-topology:{zoneId}:bus", "data", "fixture");
    }

    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    private sealed class SingleZoneManager(int port) : Production.IZoneManagerGatewayClient
    {
        public Task<Production.ZoneManager.V1.GetZoneReply> GetZoneAsync(Production.ZoneManager.V1.GetZoneRequest request, Grpc.Core.Metadata headers, DateTime deadline)
            => Task.FromResult(new Production.ZoneManager.V1.GetZoneReply { Found = true, Zone = new Production.ZoneManager.V1.ZoneInfo { ZoneId = ZoneManagerId, ZoneName = "NativeZone", Ip = "127.0.0.1", Port = port } });
        public Task<Production.ZoneManager.V1.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(Production.ZoneManager.V1.RuntimeZoneTopologyRequest request, DateTime deadline)
            => Task.FromResult(new Production.ZoneManager.V1.RuntimeZoneTopologyReply());
        public Task<Production.ZoneManager.V1.ReleaseZoneReply> ReleaseZoneAsync(Production.ZoneManager.V1.ReleaseZoneRequest request, Grpc.Core.Metadata headers)
            => Task.FromResult(new Production.ZoneManager.V1.ReleaseZoneReply());
    }

    private sealed class NativeGuildProgressHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        private string _operationId = string.Empty;
        private string _name = string.Empty;
        private bool _failedFrame;
        internal Func<(int Version, string Fingerprint)>? Catalog { get; set; }
        internal int CreateRequests { get; private set; }
        internal int AdmissionRequests { get; private set; }
        internal int MutationCount { get; private set; }
        internal int RecordedReplayCount { get; private set; }
        internal int OwnSnapshotReads { get; private set; }
        internal List<string> OperationIds { get; } = [];
        internal List<string> Names { get; } = [];
        internal List<ZonePlacementRequest> PrepareRequests { get; } = [];
        internal List<ZonePlacementRequest> ActivateRequests { get; } = [];
        internal List<ZonePlacementCloseRequest> CloseRequests { get; } = [];
        internal List<string> UnexpectedPaths { get; } = [];
        private readonly Dictionary<string, NormalSessionRegistration> _currentSessions = new(StringComparer.Ordinal);
        private readonly Dictionary<NormalSessionRegistrationKey, NormalSessionRegistration> _registrations = [];
        private readonly Dictionary<string, ZonePlacementRequest> _prepared = new(StringComparer.Ordinal);

        internal long[] RegisteredConsumerEpochs
        {
            get { lock (_gate) return _registrations.Values.Select(value => value.ConsumerEpoch).OrderBy(value => value).ToArray(); }
        }

        private readonly record struct NormalSessionRegistrationKey(
            string AuthSessionId, string ConsumerClaimId, string GatewayInstanceId, long RoutingOwnerFencingToken);
        private sealed record NormalSessionRegistration(NormalSessionRequest Request, long ConsumerEpoch);

        internal bool TryConsumeFirstFrameFailure(object frame)
        {
            lock (_gate)
            {
                if (_failedFrame || frame is not gatewayapp::GuildState2BeginPacket) return false;
                _failedFrame = true;
                return true;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/progress/invalidations/read") return Json(new ProgressInvalidationResponse { Outcome = "Ok", Events = [] });
            if (path == "/api/progress/normal/session")
            {
                NormalSessionRequest body = (await JsonSerializer.DeserializeAsync<NormalSessionRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                NormalSessionRegistration? registration;
                lock (_gate)
                {
                    AdmissionRequests++;
                    var key = new NormalSessionRegistrationKey(body.AuthSessionId, body.ConsumerClaimId,
                        body.GatewayInstanceId, body.RoutingOwnerFencingToken);
                    _currentSessions.TryGetValue(body.AuthSessionId, out NormalSessionRegistration? current);
                    if (_registrations.TryGetValue(key, out registration))
                    {
                        // ClaimConsumerAsync is idempotent only while this exact tuple remains current.
                        if (!ReferenceEquals(current, registration)) registration = null;
                    }
                    else if (current is not null && body.RoutingOwnerFencingToken <= current.Request.RoutingOwnerFencingToken)
                    {
                        registration = null;
                    }
                    else
                    {
                        long consumerEpoch = current is null ? 1 : checked(current.ConsumerEpoch + 1);
                        registration = new NormalSessionRegistration(body, consumerEpoch);
                        _currentSessions[body.AuthSessionId] = registration;
                        _registrations.Add(key, registration);
                    }
                }
                if (registration is null) return Json(new NormalSessionResponse { Outcome = "ConsumerSuperseded" });
                (int version, string fingerprint) = Assert.IsType<Func<(int Version, string Fingerprint)>>(Catalog).Invoke();
                return Json(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 1, ConsumerEpoch = registration.ConsumerEpoch, CommandEpoch = 1, NextSequence = 1, CatalogVersion = version, CatalogFingerprint = fingerprint, Player = Snapshot(body.UserId, version, fingerprint) });
            }
            if (path is "/api/progress/placements/prepare" or "/api/progress/placements/activate")
            {
                ZonePlacementRequest placement = (await JsonSerializer.DeserializeAsync<ZonePlacementRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                lock (_gate)
                {
                    AssertPlacementIdentity(placement);
                    if (path.EndsWith("prepare", StringComparison.Ordinal)) { PrepareRequests.Add(placement); _prepared[placement.PlacementId] = placement; }
                    else { Assert.True(_prepared.TryGetValue(placement.PlacementId, out ZonePlacementRequest? prepared)); AssertSamePlacementIdentity(prepared!, placement); ActivateRequests.Add(placement); }
                }
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = placement.PlacementId });
            }
            if (path == "/api/progress/placements/close")
            {
                ZonePlacementCloseRequest close = (await JsonSerializer.DeserializeAsync<ZonePlacementCloseRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                lock (_gate) { Assert.True(close.FinalSequence >= 0); AssertPlacementIdentity(close.Placement); CloseRequests.Add(close); }
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = close.Placement.PlacementId });
            }
            if (path == "/api/guild/own-snapshot")
            {
                lock (_gate)
                {
                    OwnSnapshotReads++;
                    return Json(string.IsNullOrEmpty(_operationId) ? new GuildResponse { Outcome = "InvalidState" } : SnapshotResponse());
                }
            }
            if (path == "/api/guild/create")
            {
                GuildCommandRequest command = (await JsonSerializer.DeserializeAsync<GuildCommandRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                lock (_gate)
                {
                    CreateRequests++; OperationIds.Add(command.OperationId); Names.Add(command.Name);
                    if (string.IsNullOrEmpty(_operationId)) { _operationId = command.OperationId; _name = command.Name; MutationCount++; }
                    else { Assert.Equal(_operationId, command.OperationId); Assert.Equal(_name, command.Name); RecordedReplayCount++; }
                    return Json(CommandResponse(command.UserId));
                }
            }
            lock (_gate) UnexpectedPaths.Add(path); return Json(new GuildResponse { Outcome = "InvalidInput" });
        }

        private void AssertPlacementIdentity(ZonePlacementRequest placement)
        {
            Assert.Equal(2, placement.ProtocolVersion); Assert.Equal("native-guild-user", placement.UserId); Assert.Equal(1, placement.SessionEpoch); Assert.Equal(ZoneManagerId, placement.ZoneId); Assert.Equal("NativeZone", placement.ZoneName); Assert.True(Guid.TryParse(placement.PlacementId, out _));
            var key = new NormalSessionRegistrationKey(placement.AuthSessionId, placement.ConsumerClaimId,
                placement.GatewayInstanceId, placement.RoutingOwnerFencingToken);
            Assert.True(_registrations.TryGetValue(key, out NormalSessionRegistration? registration));
            Assert.True(_currentSessions.TryGetValue(placement.AuthSessionId, out NormalSessionRegistration? current));
            Assert.Same(current, registration);
            NormalSessionRequest session = registration!.Request;
            Assert.Equal(session.UserId, placement.UserId); Assert.Equal(session.AuthSessionId, placement.AuthSessionId);
            Assert.Equal(registration.ConsumerEpoch, placement.ConsumerEpoch); Assert.Equal(session.ConsumerClaimId, placement.ConsumerClaimId);
            Assert.Equal(session.GatewayInstanceId, placement.GatewayInstanceId); Assert.Equal(session.RoutingOwnerFencingToken, placement.RoutingOwnerFencingToken);
        }

        private static void AssertSamePlacementIdentity(ZonePlacementRequest expected, ZonePlacementRequest actual)
        {
            Assert.Equal(expected.ProtocolVersion, actual.ProtocolVersion); Assert.Equal(expected.UserId, actual.UserId); Assert.Equal(expected.SessionEpoch, actual.SessionEpoch); Assert.Equal(expected.AuthSessionId, actual.AuthSessionId); Assert.Equal(expected.ConsumerEpoch, actual.ConsumerEpoch); Assert.Equal(expected.ConsumerClaimId, actual.ConsumerClaimId); Assert.Equal(expected.GatewayInstanceId, actual.GatewayInstanceId); Assert.Equal(expected.RoutingOwnerFencingToken, actual.RoutingOwnerFencingToken); Assert.Equal(expected.PlacementId, actual.PlacementId); Assert.Equal(expected.ZoneId, actual.ZoneId); Assert.Equal(expected.ZoneName, actual.ZoneName);
        }

        private GuildResponse CommandResponse(string userId) => new() { Outcome = "Changed", Recorded = true, OperationId = _operationId, GuildId = "guild-native", GuildName = _name, MasterUserId = userId, Revision = 1, Members = [new ContractGuildMember { UserId = userId, JoinOrder = 1 }] };
        private GuildResponse SnapshotResponse() => new() { Outcome = "Ok", GuildId = "guild-native", GuildName = _name, MasterUserId = "native-guild-user", Revision = 1, Members = [new ContractGuildMember { UserId = "native-guild-user", JoinOrder = 1 }] };
        private static PlayerSnapshot Snapshot(string userId, int version, string fingerprint) => new()
        {
            UserId = userId, ProgressRevision = 0, CatalogVersion = version, CatalogFingerprint = fingerprint, Gold = (long)int.MaxValue + 1,
            Status = new() { Level = 3, Experience = (long)int.MaxValue + 1, UnspentSkillPoints = 3, CharacterClass = 1 },
            Inventory = Enumerable.Range(0, 24).Select(slot => new ProgressInventoryStack { StackId = Guid.NewGuid().ToString("D"), Slot = slot, ItemId = "potion_small", DefinitionVersion = 1, Quantity = (long)int.MaxValue + 1 }).ToArray(),
            Equipment = [new() { EquipmentSlot = 0, StackId = Guid.NewGuid().ToString("D"), ItemId = "sword_basic", DefinitionVersion = 1 }, new() { EquipmentSlot = 1, StackId = Guid.NewGuid().ToString("D"), ItemId = "helmet_basic", DefinitionVersion = 1 }, new() { EquipmentSlot = 2, StackId = Guid.NewGuid().ToString("D"), ItemId = "armor_basic", DefinitionVersion = 1 }],
            DiscoveredItems = [new() { ItemId = "potion_small", DefinitionVersion = 1 }],
            Quests = [new() { QuestId = "q_slime_hunt", Status = 1, ObjectiveCounts = [2] }, new() { QuestId = "q_archer_hunt", Status = 0, ObjectiveCounts = [0] }, new() { QuestId = "q_border_patrol", Status = 2, ObjectiveCounts = [1, 1] }],
            LearnedSkillIds = ["skill_power_strike"], SkillLoadout = ["skill_power_strike", "", "", "", "", ""], EnemyKills = [new() { EnemyId = "enemy01", Count = (long)int.MaxValue + 1 }],
        };
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}

public sealed class NativeUnityGatewayGuildPairCleanupTests
{
    [Fact]
    public async Task KillFailure_StillDisposesHostZoneAndProbesOnce()
    {
        var clock = new FakeClock();
        var process = new FakeProcess(clock) { KillFailure = new System.ComponentModel.Win32Exception("kill") };
        var probe = new FakeProbe(NativeGuildPairProbeResult.NotRunningOrReused);
        int host = 0, zone = 0;
        var cleanup = new NativeGuildPairCleanup(clock, () => host++, () => zone++, probe);
        cleanup.AttachProcess(process, TimeSpan.FromMinutes(12));

        AggregateException failure = Assert.IsType<AggregateException>(await cleanup.CleanupAsync());

        Assert.IsType<System.ComponentModel.Win32Exception>(failure.InnerExceptions[0]);
        Assert.Equal(1, process.KillCalls); Assert.Equal(1, process.DisposeCalls);
        Assert.Equal(1, host); Assert.Equal(1, zone); Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task BodyFailure_AndKillAndHostFailures_AggregateInStageOrder()
    {
        var clock = new FakeClock();
        var process = new FakeProcess(clock) { KillFailure = new InvalidOperationException("kill") };
        var probe = new FakeProbe(NativeGuildPairProbeResult.NotRunningOrReused);
        var cleanup = new NativeGuildPairCleanup(clock, () => throw new InvalidOperationException("host"), () => { }, probe);
        cleanup.AttachProcess(process, TimeSpan.FromMinutes(12));
        Exception? cleanupFailure = await cleanup.CleanupAsync();

        AggregateException aggregate = Assert.Throws<AggregateException>(() =>
            NativeGuildPairCleanup.Rethrow(ExceptionDispatchInfo.Capture(new InvalidOperationException("body")), cleanupFailure));

        Assert.Equal(["body", "kill", "host"], aggregate.InnerExceptions.Select(exception => exception.Message));
        Assert.Equal(1, process.DisposeCalls); Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task TimedOutWait_WithSameRootStillRunning_IsCleanupFailure()
    {
        var clock = new FakeClock();
        var process = new FakeProcess(clock);
        var probe = new FakeProbe(NativeGuildPairProbeResult.SameProcessRunning);
        var cleanup = new NativeGuildPairCleanup(clock, () => { }, () => { }, probe);
        cleanup.AttachProcess(process, TimeSpan.FromMinutes(12));

        AggregateException failure = Assert.IsType<AggregateException>(await cleanup.CleanupAsync());

        Assert.Contains(failure.InnerExceptions, exception => exception.Message.Contains("still running", StringComparison.Ordinal));
        Assert.Equal([TimeSpan.FromSeconds(2)], process.WaitDurations);
        Assert.Equal(1, process.DisposeCalls);
    }

    [Fact]
    public async Task ProbeFailure_IsNotTreatedAsExited()
    {
        var clock = new FakeClock();
        var process = new FakeProcess(clock);
        var probe = new FakeProbe(NativeGuildPairProbeResult.NotRunningOrReused) { Failure = new InvalidOperationException("probe") };
        var cleanup = new NativeGuildPairCleanup(clock, () => { }, () => { }, probe);
        cleanup.AttachProcess(process, TimeSpan.FromMinutes(12));

        AggregateException failure = Assert.IsType<AggregateException>(await cleanup.CleanupAsync());

        Assert.Contains(failure.InnerExceptions, exception => exception.Message == "probe");
        Assert.Equal(1, process.DisposeCalls); Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task ReusedPid_IsHarmlessAndProbeNeverKills()
    {
        var clock = new FakeClock();
        var process = new FakeProcess(clock);
        var probe = new FakeProbe(NativeGuildPairProbeResult.NotRunningOrReused);
        var cleanup = new NativeGuildPairCleanup(clock, () => { }, () => { }, probe);
        cleanup.AttachProcess(process, TimeSpan.FromMinutes(12));

        Assert.Null(await cleanup.CleanupAsync());

        Assert.Equal(1, probe.Calls); Assert.Equal(0, probe.KillCalls); Assert.Equal(1, process.DisposeCalls);
    }

    [Fact]
    public async Task Deadline_ReservesEightPlusTwoMinutesWithoutReentryWait()
    {
        var clock = new FakeClock();
        var process = new FakeProcess(clock);
        var probe = new FakeProbe(NativeGuildPairProbeResult.NotRunningOrReused);
        var cleanup = new NativeGuildPairCleanup(clock, () => { }, () => { }, probe);
        NativeGuildPairDeadline deadline = cleanup.AttachProcess(process, TimeSpan.FromMinutes(12));

        clock.Advance(TimeSpan.FromMinutes(11) + TimeSpan.FromSeconds(50));
        await cleanup.WaitForNormalExitAsync(TimeSpan.FromSeconds(8));
        Assert.Null(await cleanup.CleanupAsync());
        Assert.Null(await cleanup.CleanupAsync());

        Assert.Equal([TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(2)], process.WaitDurations);
        Assert.Equal(TimeSpan.FromMinutes(12), clock.Elapsed);
        Assert.Equal(1, process.DisposeCalls);
        Assert.Equal(TimeSpan.Zero, deadline.Remaining);
    }

    private sealed class FakeClock : INativeGuildPairMonotonicClock
    {
        internal TimeSpan Value { get; set; }
        public TimeSpan Elapsed => Value;
        internal void Advance(TimeSpan amount) => Value += amount;
    }

    private sealed class FakeProcess(FakeClock clock) : INativeGuildPairProcess
    {
        public int ProcessId => 42;
        public DateTime StartTimeUtc { get; } = DateTime.UnixEpoch;
        public bool HasExited { get; set; }
        public int ExitCode => 0;
        internal Exception? KillFailure { get; set; }
        internal int KillCalls { get; private set; }
        internal int DisposeCalls { get; private set; }
        internal List<TimeSpan> WaitDurations { get; } = [];
        public void KillOwnedProcessTree()
        {
            KillCalls++;
            if (KillFailure is not null) throw KillFailure;
        }
        public Task WaitForExitAsync(TimeSpan timeout)
        {
            WaitDurations.Add(timeout);
            clock.Advance(timeout);
            return Task.CompletedTask;
        }
        public Exception? VerifyAllStopped(INativeGuildPairProcessProbe probe)
            => probe.Probe(ProcessId, StartTimeUtc) == NativeGuildPairProbeResult.SameProcessRunning
                ? new InvalidOperationException("The owned native Unity root is still running after cleanup.")
                : null;
        public void Dispose() => DisposeCalls++;
    }

    private sealed class FakeProbe(NativeGuildPairProbeResult result) : INativeGuildPairProcessProbe
    {
        internal int Calls { get; private set; }
        internal int KillCalls { get; private set; }
        internal Exception? Failure { get; set; }
        public NativeGuildPairProbeResult Probe(int _, DateTime __)
        {
            Calls++;
            if (Failure is not null) throw Failure;
            return result;
        }
    }
}

public sealed class NativeUnityCandidateLedgerTests
{
    [Fact]
    public void BaselineIdentity_IsNeverAdopted()
    {
        NativeProcessIdentity prior = new(10, DateTime.UnixEpoch);
        var ledger = new NativeUnityCandidateLedger([prior]);

        Assert.False(ledger.Remember(prior));
        Assert.Equal(0, ledger.Count);
    }

    [Fact]
    public void SingleCandidate_PersistsWhenHandleReacquisitionFails()
    {
        NativeProcessIdentity child = new(11, DateTime.UnixEpoch.AddSeconds(1));
        var ledger = new NativeUnityCandidateLedger([]);

        Assert.True(ledger.Remember(child));
        Assert.Equal(1, ledger.Count);
        Assert.Equal(child, ledger.Single);
        Assert.Contains(child, ledger.Identities);
    }

    [Fact]
    public void MultipleCandidates_AreRetainedForCleanupInsteadOfChoosingOne()
    {
        var ledger = new NativeUnityCandidateLedger([]);
        Assert.True(ledger.Remember(new NativeProcessIdentity(11, DateTime.UnixEpoch.AddSeconds(1))));
        Assert.True(ledger.Remember(new NativeProcessIdentity(12, DateTime.UnixEpoch.AddSeconds(2))));

        Assert.Equal(2, ledger.Count);
    }
}

public sealed class OwnedUnityEditorProcessAdapterTests
{
    private static readonly string LauncherPath = Path.GetFullPath(@"C:\native-launcher\Unity.exe");
    private static readonly string EditorPath = Path.GetFullPath(@"C:\native-editor\Unity.exe");
    private static readonly NativeProcessIdentity LauncherIdentity = new(100, DateTime.UnixEpoch.AddSeconds(10));

    [Fact]
    public async Task ConstructorFailure_CleansLauncherHandleBeforeRethrowing()
    {
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath);

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeUnityProcessAttachment.AttachOwnedAsync(
                launcher,
                _ => throw new InvalidOperationException("constructor"),
                _ => throw new InvalidOperationException("attach"),
                new RecordingProbe()));

        Assert.Equal("constructor", failure.Message);
        Assert.Equal(1, launcher.KillCalls);
        Assert.Equal(1, launcher.WaitCalls);
        Assert.Equal(1, launcher.DisposeCalls);
    }

    [Fact]
    public async Task AttachFailure_CleansCompletedOwnerBeforeRethrowing()
    {
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath);
        var owner = new FakeAttachmentProcess(launcher);

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeUnityProcessAttachment.AttachOwnedAsync(
                launcher,
                _ => owner,
                _ => throw new InvalidOperationException("attach"),
                new HandleStateProbe(launcher)));

        Assert.Equal("attach", failure.Message);
        Assert.Equal(1, launcher.KillCalls);
        Assert.Equal(1, launcher.WaitCalls);
        Assert.Equal(1, launcher.DisposeCalls);
    }

    [Fact]
    public async Task ConstructorFailure_WithLauncherStillRunning_AggregatesCleanupFailure()
    {
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath) { ExitAfterWait = false };

        AggregateException failure = await Assert.ThrowsAsync<AggregateException>(() =>
            NativeUnityProcessAttachment.AttachOwnedAsync(
                launcher,
                _ => throw new InvalidOperationException("constructor"),
                _ => throw new InvalidOperationException("attach"),
                new HandleStateProbe(launcher)));

        Assert.Equal("constructor", failure.InnerExceptions[0].Message);
        Assert.Contains(failure.InnerExceptions, exception => exception.Message.Contains("remained running", StringComparison.Ordinal));
        Assert.Equal(1, launcher.DisposeCalls);
    }

    [Fact]
    public async Task AttachFailure_WithOwnerStillRunning_AggregatesProbeFailure()
    {
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath) { ExitAfterWait = false };
        var owner = new FakeAttachmentProcess(launcher);

        AggregateException failure = await Assert.ThrowsAsync<AggregateException>(() =>
            NativeUnityProcessAttachment.AttachOwnedAsync(
                launcher,
                _ => owner,
                _ => throw new InvalidOperationException("attach"),
                new HandleStateProbe(launcher)));

        Assert.Equal("attach", failure.InnerExceptions[0].Message);
        Assert.Contains(failure.InnerExceptions, exception => exception.Message.Contains("still running", StringComparison.Ordinal));
        Assert.Equal(1, launcher.DisposeCalls);
    }

    [Fact]
    public async Task BaselineAndOlderChildren_AreFilteredAndLauncherRemainsActive()
    {
        NativeProcessIdentity baseline = new(101, LauncherIdentity.StartTimeUtc.AddSeconds(1));
        NativeProcessIdentity older = new(102, LauncherIdentity.StartTimeUtc.AddSeconds(-1));
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath);
        var baselineDiscovery = new FakeOwnedHandle(baseline, EditorPath);
        var olderDiscovery = new FakeOwnedHandle(older, EditorPath);
        var ops = new FakeProcessOps([baseline.ProcessId, older.ProcessId]);
        ops.Enqueue(baseline.ProcessId, baselineDiscovery);
        ops.Enqueue(older.ProcessId, olderDiscovery);
        var adapter = new OwnedUnityEditorProcessAdapter(launcher, EditorPath, [baseline], ops);

        await adapter.ResolveAsync(TimeSpan.FromMilliseconds(30));

        Assert.Equal(LauncherIdentity.ProcessId, adapter.ProcessId);
        Assert.Equal(1, baselineDiscovery.DisposeCalls);
        Assert.Equal(1, olderDiscovery.DisposeCalls);
        adapter.Dispose();
    }

    [Fact]
    public async Task SingleChild_IsAdoptedAfterExactReopen()
    {
        NativeProcessIdentity child = new(101, LauncherIdentity.StartTimeUtc.AddSeconds(1));
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath) { HasExited = true };
        var discovery = new FakeOwnedHandle(child, EditorPath);
        var adopted = new FakeOwnedHandle(child, EditorPath);
        var ops = new FakeProcessOps([child.ProcessId]);
        ops.Enqueue(child.ProcessId, discovery);
        ops.Enqueue(child.ProcessId, adopted);
        var adapter = new OwnedUnityEditorProcessAdapter(launcher, EditorPath, [], ops);

        await adapter.ResolveAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(child.ProcessId, adapter.ProcessId);
        Assert.Equal(1, discovery.DisposeCalls);
        Assert.Equal(0, adopted.DisposeCalls);
        adapter.Dispose();
        Assert.Equal(1, adopted.DisposeCalls);
    }

    [Fact]
    public async Task ReopenFailure_StillRetainsIdentityForCleanup()
    {
        NativeProcessIdentity child = new(101, LauncherIdentity.StartTimeUtc.AddSeconds(1));
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath) { HasExited = true };
        var discovery = new FakeOwnedHandle(child, EditorPath);
        var cleanupHandle = new FakeOwnedHandle(child, EditorPath);
        var ops = new FakeProcessOps([child.ProcessId]);
        ops.Enqueue(child.ProcessId, discovery);
        ops.EnqueueFailure(child.ProcessId);
        var adapter = new OwnedUnityEditorProcessAdapter(launcher, EditorPath, [], ops);

        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ResolveAsync(TimeSpan.FromMilliseconds(30)));
        ops.ChildPids = [];
        ops.Enqueue(child.ProcessId, cleanupHandle);
        ops.EnqueueFailure(LauncherIdentity.ProcessId);
        adapter.KillOwnedProcessTree();

        Assert.Equal(1, cleanupHandle.KillCalls);
        Assert.Equal(1, cleanupHandle.DisposeCalls);
        adapter.Dispose();
    }

    [Fact]
    public async Task MultipleChildren_FailSelectionButAllAreKilledWaitedAndProbed()
    {
        NativeProcessIdentity first = new(101, LauncherIdentity.StartTimeUtc.AddSeconds(1));
        NativeProcessIdentity second = new(102, LauncherIdentity.StartTimeUtc.AddSeconds(2));
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath) { HasExited = true };
        var ops = new FakeProcessOps([first.ProcessId, second.ProcessId]);
        ops.Track(launcher);
        foreach (NativeProcessIdentity identity in new[] { first, second })
        {
            ops.Enqueue(identity.ProcessId, new FakeOwnedHandle(identity, EditorPath));
            ops.Enqueue(identity.ProcessId, new FakeOwnedHandle(identity, EditorPath));
        }
        var adapter = new OwnedUnityEditorProcessAdapter(launcher, EditorPath, [], ops);
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ResolveAsync(TimeSpan.FromSeconds(1)));

        var firstKill = new FakeOwnedHandle(first, EditorPath);
        var secondKill = new FakeOwnedHandle(second, EditorPath);
        var launcherKill = new FakeOwnedHandle(LauncherIdentity, LauncherPath);
        ops.Enqueue(first.ProcessId, firstKill);
        ops.Enqueue(second.ProcessId, secondKill);
        ops.Enqueue(LauncherIdentity.ProcessId, launcherKill);
        adapter.KillOwnedProcessTree();
        var firstWait = new FakeOwnedHandle(first, EditorPath);
        var secondWait = new FakeOwnedHandle(second, EditorPath);
        var launcherWait = new FakeOwnedHandle(LauncherIdentity, LauncherPath);
        ops.Enqueue(first.ProcessId, firstWait);
        ops.Enqueue(second.ProcessId, secondWait);
        ops.Enqueue(LauncherIdentity.ProcessId, launcherWait);
        await adapter.WaitForExitAsync(TimeSpan.FromSeconds(1));
        var probe = new RecordingProbe();

        Assert.Null(adapter.VerifyAllStopped(probe));
        Assert.Equal(1, firstKill.KillCalls);
        Assert.Equal(1, secondKill.KillCalls);
        Assert.Equal(1, launcherKill.KillCalls);
        Assert.Equal(1, firstWait.WaitCalls);
        Assert.Equal(1, secondWait.WaitCalls);
        Assert.Equal(1, launcherWait.WaitCalls);
        Assert.Equal(3, probe.Identities.Count);
        adapter.Dispose();
    }

    [Fact]
    public async Task SharedCleanup_WithExitedLauncherStillCleansEveryDiscoveredChild()
    {
        (OwnedUnityEditorProcessAdapter adapter, FakeProcessOps ops, NativeProcessIdentity first, NativeProcessIdentity second) = await CreateMultipleAdapterAsync();
        var firstKill = new FakeOwnedHandle(first, EditorPath);
        var secondKill = new FakeOwnedHandle(second, EditorPath);
        var launcherKill = new FakeOwnedHandle(LauncherIdentity, LauncherPath);
        var firstWait = new FakeOwnedHandle(first, EditorPath);
        var secondWait = new FakeOwnedHandle(second, EditorPath);
        var launcherWait = new FakeOwnedHandle(LauncherIdentity, LauncherPath);
        ops.Enqueue(first.ProcessId, firstKill);
        ops.Enqueue(second.ProcessId, secondKill);
        ops.Enqueue(LauncherIdentity.ProcessId, launcherKill);
        ops.Enqueue(first.ProcessId, firstWait);
        ops.Enqueue(second.ProcessId, secondWait);
        ops.Enqueue(LauncherIdentity.ProcessId, launcherWait);
        var probe = new RecordingProbe();
        var cleanup = new NativeGuildPairCleanup(new FixedClock(), () => { }, () => { }, probe);
        cleanup.AttachProcess(adapter, TimeSpan.FromMinutes(12));

        Assert.Null(await cleanup.CleanupAsync());

        Assert.Equal(1, firstKill.KillCalls);
        Assert.Equal(1, secondKill.KillCalls);
        Assert.Equal(1, launcherKill.KillCalls);
        Assert.Equal(1, firstWait.WaitCalls);
        Assert.Equal(1, secondWait.WaitCalls);
        Assert.Equal(1, launcherWait.WaitCalls);
        Assert.Equal(3, probe.Identities.Count);
        Assert.All(ops.CreatedHandles, handle => Assert.Equal(1, handle.DisposeCalls));
    }

    [Fact]
    public void LauncherCleanup_UsesItsSavedExecutablePath()
    {
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath);
        var launcherKill = new FakeOwnedHandle(LauncherIdentity, LauncherPath);
        var ops = new FakeProcessOps([]);
        ops.Enqueue(LauncherIdentity.ProcessId, launcherKill);
        var adapter = new OwnedUnityEditorProcessAdapter(launcher, EditorPath, [], ops);

        adapter.KillOwnedProcessTree();

        Assert.Contains((LauncherIdentity.ProcessId, LauncherPath), ops.OpenRequests);
        Assert.DoesNotContain((LauncherIdentity.ProcessId, EditorPath), ops.OpenRequests);
        Assert.Equal(1, launcherKill.KillCalls);
        adapter.Dispose();
    }

    [Fact]
    public async Task PidReuse_IsNeverKilled()
    {
        NativeProcessIdentity child = new(101, LauncherIdentity.StartTimeUtc.AddSeconds(1));
        NativeProcessIdentity reused = new(child.ProcessId, child.StartTimeUtc.AddMinutes(1));
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath) { HasExited = true };
        var ops = new FakeProcessOps([child.ProcessId]);
        ops.Enqueue(child.ProcessId, new FakeOwnedHandle(child, EditorPath));
        ops.Enqueue(child.ProcessId, new FakeOwnedHandle(child, EditorPath));
        var adapter = new OwnedUnityEditorProcessAdapter(launcher, EditorPath, [], ops);
        await adapter.ResolveAsync(TimeSpan.FromSeconds(1));
        var reusedHandle = new FakeOwnedHandle(reused, EditorPath);
        ops.Enqueue(child.ProcessId, reusedHandle);
        ops.EnqueueFailure(LauncherIdentity.ProcessId);

        adapter.KillOwnedProcessTree();

        Assert.Equal(0, reusedHandle.KillCalls);
        Assert.Equal(1, reusedHandle.DisposeCalls);
        adapter.Dispose();
    }

    [Fact]
    public async Task KillFailure_DoesNotSkipRemainingOwnedProcesses()
    {
        (OwnedUnityEditorProcessAdapter adapter, FakeProcessOps ops, NativeProcessIdentity first, NativeProcessIdentity second) = await CreateMultipleAdapterAsync();
        var firstKill = new FakeOwnedHandle(first, EditorPath) { KillFailure = new InvalidOperationException("first kill") };
        var secondKill = new FakeOwnedHandle(second, EditorPath);
        var launcherKill = new FakeOwnedHandle(LauncherIdentity, LauncherPath);
        ops.Enqueue(first.ProcessId, firstKill);
        ops.Enqueue(second.ProcessId, secondKill);
        ops.Enqueue(LauncherIdentity.ProcessId, launcherKill);

        Exception failure = Assert.ThrowsAny<Exception>(adapter.KillOwnedProcessTree);

        Assert.Contains("first kill", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, secondKill.KillCalls);
        Assert.Equal(1, launcherKill.KillCalls);
        Assert.Equal(1, firstKill.DisposeCalls);
        Assert.Equal(1, secondKill.DisposeCalls);
        Assert.Equal(1, launcherKill.DisposeCalls);
        adapter.Dispose();
    }

    [Fact]
    public async Task WaitUsesOneSharedDeadlineAndDisposesEveryHandleExactlyOnce()
    {
        (OwnedUnityEditorProcessAdapter adapter, FakeProcessOps ops, NativeProcessIdentity first, NativeProcessIdentity second) = await CreateMultipleAdapterAsync();
        var firstWait = new FakeOwnedHandle(first, EditorPath) { WaitUntilCancellation = true };
        var secondWait = new FakeOwnedHandle(second, EditorPath) { WaitUntilCancellation = true };
        var launcherWait = new FakeOwnedHandle(LauncherIdentity, LauncherPath) { WaitUntilCancellation = true };
        ops.Enqueue(first.ProcessId, firstWait);
        ops.Enqueue(second.ProcessId, secondWait);
        ops.Enqueue(LauncherIdentity.ProcessId, launcherWait);
        // 3 つの wait が 1 つの絶対期限を共有していれば所要時間は timeout の 1 倍強、直列なら 3 倍になる。
        // 遅い CI runner でも判別できるよう timeout を大きめに取り、境界は 2 倍で判定する。
        TimeSpan timeout = TimeSpan.FromMilliseconds(500);
        Stopwatch elapsed = Stopwatch.StartNew();

        await adapter.WaitForExitAsync(timeout);
        elapsed.Stop();
        adapter.Dispose();
        adapter.Dispose();

        Assert.True(elapsed.Elapsed < timeout * 2, $"All waits must share one absolute timeout (elapsed {elapsed.ElapsedMilliseconds} ms).");
        Assert.Equal(1, firstWait.WaitCalls);
        Assert.Equal(1, secondWait.WaitCalls);
        Assert.Equal(1, launcherWait.WaitCalls);
        Assert.All(ops.CreatedHandles, handle => Assert.Equal(1, handle.DisposeCalls));
    }

    [Fact]
    public async Task ProbeFailure_DoesNotSkipOtherOwnedIdentities()
    {
        (OwnedUnityEditorProcessAdapter adapter, _, _, _) = await CreateMultipleAdapterAsync();
        var probe = new RecordingProbe { ThrowOnCall = 1 };

        Exception failure = Assert.IsType<InvalidOperationException>(adapter.VerifyAllStopped(probe));

        Assert.Equal("probe 1", failure.Message);
        Assert.Equal(3, probe.Identities.Count);
        adapter.Dispose();
    }

    private static async Task<(OwnedUnityEditorProcessAdapter Adapter, FakeProcessOps Ops, NativeProcessIdentity First, NativeProcessIdentity Second)> CreateMultipleAdapterAsync()
    {
        NativeProcessIdentity first = new(101, LauncherIdentity.StartTimeUtc.AddSeconds(1));
        NativeProcessIdentity second = new(102, LauncherIdentity.StartTimeUtc.AddSeconds(2));
        var launcher = new FakeOwnedHandle(LauncherIdentity, LauncherPath) { HasExited = true };
        var ops = new FakeProcessOps([first.ProcessId, second.ProcessId]);
        ops.Track(launcher);
        foreach (NativeProcessIdentity identity in new[] { first, second })
        {
            ops.Enqueue(identity.ProcessId, new FakeOwnedHandle(identity, EditorPath));
            ops.Enqueue(identity.ProcessId, new FakeOwnedHandle(identity, EditorPath));
        }
        var adapter = new OwnedUnityEditorProcessAdapter(launcher, EditorPath, [], ops);
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ResolveAsync(TimeSpan.FromSeconds(1)));
        return (adapter, ops, first, second);
    }

    private sealed class FakeProcessOps(IEnumerable<int> childPids) : INativeUnityProcessOps
    {
        private readonly Dictionary<int, Queue<FakeOwnedHandle?>> _opens = [];
        internal IEnumerable<int> ChildPids { get; set; } = childPids;
        internal List<(int ProcessId, string ExpectedPath)> OpenRequests { get; } = [];
        internal List<FakeOwnedHandle> CreatedHandles { get; } = [];

        internal void Enqueue(int processId, FakeOwnedHandle handle)
        {
            if (!_opens.TryGetValue(processId, out Queue<FakeOwnedHandle?>? queue))
                _opens[processId] = queue = [];
            queue.Enqueue(handle);
            CreatedHandles.Add(handle);
        }

        internal void Track(FakeOwnedHandle handle) => CreatedHandles.Add(handle);

        internal void EnqueueFailure(int processId)
        {
            if (!_opens.TryGetValue(processId, out Queue<FakeOwnedHandle?>? queue))
                _opens[processId] = queue = [];
            queue.Enqueue(null);
        }

        public IEnumerable<int> EnumerateDirectChildPids(int parentProcessId)
        {
            Assert.Equal(LauncherIdentity.ProcessId, parentProcessId);
            return ChildPids;
        }

        public bool TryOpenExact(int processId, string expectedPath, out INativeUnityOwnedHandle handle)
        {
            OpenRequests.Add((processId, expectedPath));
            if (!_opens.TryGetValue(processId, out Queue<FakeOwnedHandle?>? queue) || queue.Count == 0 || queue.Dequeue() is not FakeOwnedHandle opened)
            {
                handle = null!;
                return false;
            }
            handle = opened;
            return true;
        }
    }

    private sealed class FakeOwnedHandle(NativeProcessIdentity identity, string path) : INativeUnityOwnedHandle
    {
        public NativeProcessIdentity Identity { get; } = identity;
        public string Path { get; } = path;
        public bool HasExited { get; set; }
        public int ExitCode { get; set; }
        internal Exception? KillFailure { get; set; }
        internal bool WaitUntilCancellation { get; set; }
        internal bool ExitAfterWait { get; set; } = true;
        internal int KillCalls { get; private set; }
        internal int WaitCalls { get; private set; }
        internal int DisposeCalls { get; private set; }

        public void KillTree()
        {
            KillCalls++;
            if (KillFailure is not null) throw KillFailure;
        }

        public async Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            WaitCalls++;
            if (WaitUntilCancellation) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            else if (ExitAfterWait) HasExited = true;
        }

        public void Dispose() => DisposeCalls++;
    }

    private sealed class RecordingProbe : INativeGuildPairProcessProbe
    {
        internal int ThrowOnCall { get; set; }
        internal List<NativeProcessIdentity> Identities { get; } = [];

        public NativeGuildPairProbeResult Probe(int processId, DateTime startTimeUtc)
        {
            Identities.Add(new NativeProcessIdentity(processId, startTimeUtc));
            if (Identities.Count == ThrowOnCall) throw new InvalidOperationException("probe " + ThrowOnCall);
            return NativeGuildPairProbeResult.NotRunningOrReused;
        }
    }

    private sealed class FakeAttachmentProcess(FakeOwnedHandle handle) : INativeGuildPairProcess
    {
        public int ProcessId => handle.Identity.ProcessId;
        public DateTime StartTimeUtc => handle.Identity.StartTimeUtc;
        public bool HasExited => handle.HasExited;
        public int ExitCode => handle.ExitCode;
        public void KillOwnedProcessTree() => handle.KillTree();
        public Task WaitForExitAsync(TimeSpan timeout) => handle.WaitForExitAsync(CancellationToken.None);
        public Exception? VerifyAllStopped(INativeGuildPairProcessProbe probe)
            => probe.Probe(ProcessId, StartTimeUtc) == NativeGuildPairProbeResult.SameProcessRunning
                ? new InvalidOperationException("The detached owned Unity process is still running after cleanup.")
                : null;
        public void Dispose() => handle.Dispose();
    }

    private sealed class HandleStateProbe(FakeOwnedHandle handle) : INativeGuildPairProcessProbe
    {
        public NativeGuildPairProbeResult Probe(int processId, DateTime startTimeUtc)
        {
            Assert.Equal(handle.Identity, new NativeProcessIdentity(processId, startTimeUtc));
            return handle.HasExited ? NativeGuildPairProbeResult.NotRunningOrReused : NativeGuildPairProbeResult.SameProcessRunning;
        }
    }

    private sealed class FixedClock : INativeGuildPairMonotonicClock
    {
        public TimeSpan Elapsed => TimeSpan.Zero;
    }
}
