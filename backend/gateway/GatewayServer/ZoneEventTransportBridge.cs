using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Progression;

namespace GatewayServer;

internal interface IZoneEventProgressTransport { Task<ProgressServerEventResponse> ExecuteAsync(byte[] savedBytes, string trustedZoneId, CancellationToken ct); }
internal interface IZoneEventLeaseValidator { Task<bool> ValidateAsync(ZoneOutboxLeaseProof proof, CancellationToken ct); }
internal sealed class ProgressEventTransportAdapter(ProgressEventClient client) : IZoneEventProgressTransport
{ public Task<ProgressServerEventResponse> ExecuteAsync(byte[] bytes, string zoneId, CancellationToken ct) => client.ExecuteAsync(bytes, zoneId, ct); }
internal sealed class ZoneEventLeaseValidatorAdapter(ZoneOutboxLeaseValidationClient client) : IZoneEventLeaseValidator
{ public Task<bool> ValidateAsync(ZoneOutboxLeaseProof proof, CancellationToken ct) => client.ValidateAsync(proof, ct); }

/// <summary>Injected, immutable-at-admission authority. Peer is intentionally held by reference.</summary>
internal sealed record ZoneEventTransportAuthority(object RegisteredPeer, object RegisteredZone, string ZoneReference, long ConnectionAttempt,
    string CurrentZoneId, long RegistryGeneration, bool RecoveryCapability, long HostGeneration);
internal interface IZoneEventTransportAuthority { bool IsCurrent(ZoneEventTransportAuthority authority); }

internal sealed record ZoneEventTransportRequest(string AttemptId, ZoneEventTransportAuthority Authority,
    ZoneOutboxLeaseProof Lease, byte[] SavedBytes);
internal sealed record ZoneOutboxTerminalAck(string AttemptId, long RuntimeGeneration, long FencingToken,
    string PlacementId, string EventId, long EventSequence, string EventKind, string SavedBytesSha256,
    bool Recorded, string Outcome);
internal sealed record ZoneEventTransportSource(string AttemptId, ZoneEventTransportAuthority Authority,
    ZoneOutboxLeaseProof Lease, ProgressServerEventEnvelope Envelope, byte[] SavedBytes, string SavedBytesSha256);
internal enum ZoneEventTransportAdmission { Started, Duplicate, Busy, Rejected }

/// <summary>Moves frozen Zone journal bytes through lease validation and Progress without touching UDP or MainTick.</summary>
internal sealed class ZoneEventTransportBridge : IDisposable
{
    private const int Running = 16, Waiting = 32;
    private readonly IZoneEventTransportAuthority _authority;
    private readonly IZoneEventLeaseValidator _leases;
    private readonly IZoneEventProgressTransport _progress;
    private readonly SemaphoreSlim _slots = new(Running, Running);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pendingByPlacement = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<ZoneEventTransportCompletion> _completions = new();
    private int _reserved;
    private int _disposed;

    private sealed record Pending(string PlacementId, byte[] Bytes, string Hash, ZoneEventTransportRequest Request, ProgressServerEventEnvelope Envelope);
    internal int OutstandingCompletionPermits => Volatile.Read(ref _reserved);

    internal ZoneEventTransportBridge(IZoneEventTransportAuthority authority, IZoneEventLeaseValidator leases, IZoneEventProgressTransport progress)
    { _authority = authority ?? throw new ArgumentNullException(nameof(authority)); _leases = leases ?? throw new ArgumentNullException(nameof(leases)); _progress = progress ?? throw new ArgumentNullException(nameof(progress)); }

    internal ZoneEventTransportAdmission TryBegin(ZoneEventTransportRequest request)
    {
        if (Volatile.Read(ref _disposed) != 0 || !TryFreeze(request, out Pending? pending)) return ZoneEventTransportAdmission.Rejected;
        Pending frozen = pending!;
        if (!_authority.IsCurrent(frozen.Request.Authority)) return ZoneEventTransportAdmission.Rejected;
        lock (_gate)
        {
            if (_pendingByPlacement.TryGetValue(frozen.PlacementId, out Pending? current))
                return current.Hash == frozen.Hash && SameRequest(current.Request, frozen.Request) ? ZoneEventTransportAdmission.Duplicate : ZoneEventTransportAdmission.Busy;
            if (_reserved >= Running + Waiting) return ZoneEventTransportAdmission.Busy;
            _pendingByPlacement.Add(frozen.PlacementId, frozen); _reserved++;
        }
        _ = RunAsync(frozen);
        return ZoneEventTransportAdmission.Started;
    }

    internal bool TryDequeue(out ZoneEventTransportCompletion? completion) => _completions.TryDequeue(out completion);

    private async Task RunAsync(Pending pending)
    {
        ZoneOutboxTerminalAck? ack = null; ProgressServerEventResponse? terminalResponse = null; bool acquired = false;
        try
        {
            if (!_authority.IsCurrent(pending.Request.Authority)) return;
            using CancellationTokenSource queue = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            queue.CancelAfter(TimeSpan.FromSeconds(1));
            await _slots.WaitAsync(queue.Token).ConfigureAwait(false); acquired = true;
            using CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            operation.CancelAfter(TimeSpan.FromSeconds(3));
            if (!_authority.IsCurrent(pending.Request.Authority) || !await _leases.ValidateAsync(pending.Request.Lease, operation.Token).ConfigureAwait(false)) return;
            // Validation can wait while the Zone reconnects. Recheck the complete frozen tuple immediately before POST.
            if (!_authority.IsCurrent(pending.Request.Authority)) return;
            ProgressServerEventResponse response = await _progress.ExecuteAsync(pending.Bytes, pending.Request.Authority.CurrentZoneId, operation.Token).ConfigureAwait(false);
            // A late authority loss can follow a committed POST. Preserve Unknown by emitting no terminal ACK.
            if (_authority.IsCurrent(pending.Request.Authority) && IsTerminalEcho(response, pending) && ProgressEventClient.IsAckEligible(response, pending.Envelope))
            {
                terminalResponse = Clone(response);
                ack = new(pending.Request.AttemptId, pending.Request.Lease.RuntimeGeneration, pending.Request.Lease.FencingToken, pending.Envelope.PlacementId,
                    pending.Envelope.EventId, pending.Envelope.EventSequence, pending.Envelope.EventKind, pending.Hash, true, response.Outcome);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            if (acquired) _slots.Release();
            Enqueue(pending, ack, terminalResponse);
        }
    }

    private void Enqueue(Pending pending, ZoneOutboxTerminalAck? ack, ProgressServerEventResponse? response)
    {
        lock (_gate)
            if (Volatile.Read(ref _disposed) == 0)
            {
                var source = new ZoneEventTransportSource(pending.Request.AttemptId, pending.Request.Authority, pending.Request.Lease,
                    Clone(pending.Envelope), pending.Bytes.ToArray(), pending.Hash);
                _completions.Enqueue(new ZoneEventTransportCompletion(ack, response, source, () => _authority.IsCurrent(pending.Request.Authority), () => Release(pending)));
                return;
            }
        Release(pending);
    }
    private void Release(Pending pending)
    {
        lock (_gate)
        {
            if (_pendingByPlacement.TryGetValue(pending.PlacementId, out Pending? current) && ReferenceEquals(current, pending)) _pendingByPlacement.Remove(pending.PlacementId);
            if (_reserved > 0) _reserved--;
        }
    }
    private static bool TryFreeze(ZoneEventTransportRequest request, out Pending? pending)
    {
        pending = null;
        if (request is null || request.Authority is null || request.Lease is null || request.SavedBytes is null || request.SavedBytes.Length is < ZoneProgressEventDecoder.MinSavedBytes or > ZoneProgressEventDecoder.MaxSavedBytes ||
            !Guid.TryParseExact(request.AttemptId, "D", out Guid attempt) || attempt == Guid.Empty || attempt.ToString("D") != request.AttemptId) return false;
        byte[] bytes = request.SavedBytes.ToArray();
        if (!ZoneProgressEventDecoder.TryDecode(bytes, out ProgressServerEventEnvelope envelope) || !ValidAuthorityAndLease(request.Authority, request.Lease, envelope)) return false;
        string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        ZoneEventTransportAuthority authority = request.Authority with { ZoneReference = request.Authority.ZoneReference ?? string.Empty, CurrentZoneId = request.Authority.CurrentZoneId ?? string.Empty };
        ZoneOutboxLeaseProof lease = request.Lease with { HolderId = request.Lease.HolderId, RequestId = request.Lease.RequestId, ZoneId = request.Lease.ZoneId, UserId = request.Lease.UserId, PlacementId = request.Lease.PlacementId };
        pending = new(envelope.PlacementId, bytes, hash, new(request.AttemptId, authority, lease, bytes), envelope); return true;
    }
    private static bool ValidAuthorityAndLease(ZoneEventTransportAuthority a, ZoneOutboxLeaseProof l, ProgressServerEventEnvelope e)
    {
        if (a.RegisteredPeer is null || string.IsNullOrWhiteSpace(a.ZoneReference) || a.ConnectionAttempt <= 0 || a.RegistryGeneration <= 0 ||
            !string.Equals(a.CurrentZoneId, e.ZoneId, StringComparison.Ordinal) || !string.Equals(l.ZoneId, e.ZoneId, StringComparison.Ordinal) ||
            !string.Equals(l.UserId, e.UserId, StringComparison.Ordinal) || l.SessionEpoch != e.SessionEpoch || !string.Equals(l.PlacementId, e.PlacementId, StringComparison.Ordinal) || l.ExpiresUnixMilliseconds <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) return false;
        if (l.Mode == "Active") return l.RuntimeGeneration == a.RegistryGeneration;
        return l.Mode == "Recovery" && a.RecoveryCapability && l.RuntimeGeneration < a.RegistryGeneration;
    }
    private static bool IsTerminalEcho(ProgressServerEventResponse response, Pending pending) => response is not null && response.Recorded && response.EventId == pending.Envelope.EventId &&
        (pending.Envelope.EventKind == "EnemyKilled" ? response.Outcome is "Ok" or "UnknownEnemy" or "LimitReached" or "PlacementNotRegistered" or "PlacementMismatch" or "PlacementInactive" : response.Outcome is "Ok" or "NoChange" or "LimitReached" or "PlacementNotRegistered" or "PlacementMismatch" or "PlacementInactive");
    private static bool SameRequest(ZoneEventTransportRequest left, ZoneEventTransportRequest right) => left.AttemptId == right.AttemptId && left.Authority == right.Authority && left.Lease == right.Lease;
    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        lock (_gate)
            while (_completions.TryDequeue(out ZoneEventTransportCompletion? completion)) completion.Dispose();
        _shutdown.Dispose();
    }
}

internal sealed class ZoneEventTransportCompletion : IDisposable
{
    private Action? _release;
    private readonly Func<bool> _isCurrent;
    private readonly ProgressServerEventResponse? _response;
    private readonly ZoneEventTransportSource _source;
    internal ZoneEventTransportCompletion(ZoneOutboxTerminalAck? ack, ProgressServerEventResponse? response, ZoneEventTransportSource source, Func<bool> isCurrent, Action release)
    { Ack = ack; _response = response is null ? null : Clone(response); _source = CopySource(source); _isCurrent = isCurrent; _release = release; }
    internal ZoneOutboxTerminalAck? Ack { get; }
    internal ZoneEventTransportAuthority Authority => _source.Authority;
    internal ProgressServerEventResponse? Response => _response is null ? null : Clone(_response);
    internal ZoneEventTransportSource Source => CopySource(_source);
    internal bool IsCurrent { get { try { return _isCurrent(); } catch { return false; } } }
    internal void Invoke(Action<ZoneOutboxTerminalAck?> callback)
    {
        Action? release = Interlocked.Exchange(ref _release, null);
        if (release is null) return;
        try { callback(_isCurrent() ? Ack : null); } finally { release(); }
    }
    internal bool TryInvoke(Func<ZoneOutboxTerminalAck?, bool> callback)
    {
        Action? release = Interlocked.Exchange(ref _release, null);
        if (release is null) return false;
        try { return callback(IsCurrent ? Ack : null); } catch { return false; } finally { release(); }
    }
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    private static ZoneEventTransportSource CopySource(ZoneEventTransportSource source) => new(source.AttemptId, source.Authority,
        source.Lease with { }, Clone(source.Envelope), source.SavedBytes.ToArray(), source.SavedBytesSha256);
}
