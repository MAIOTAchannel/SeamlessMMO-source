using System.Collections.Concurrent;
using Seamless.Progression;

namespace GatewayServer;

internal readonly record struct RemoteFriendConsumer(string UserId, string AuthSessionId, long SessionEpoch, long ConsumerEpoch, string ConsumerClaimId, string GatewayInstanceId, long RoutingOwnerFencingToken);
internal sealed record RemoteFriendCompletion(GatewaySession Session, NetPeerIdentity Peer, long Generation, long Ownership, RemoteFriendConsumer Consumer, FriendCommandRequest? Command, FriendResponse Response, FriendResponse? SnapshotResponse, Action Release) : IDisposable
{
    private Action? _release = Release;
    internal bool CanApplyTo(GatewaySession session) => ReferenceEquals(Session, session) && Peer.Matches(session.ClientPeer) && Generation == session.RemoteAttemptGeneration && Ownership > 0 && Ownership == session.OwnershipFencingToken && session.RemoteFriendConsumer is RemoteFriendConsumer current && current == Consumer;
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

/// <summary>Fixed-capacity worker/main-loop handoff for remote friend commands and reads.</summary>
internal sealed class RemoteFriendRuntime : IDisposable
{
    internal const int MaximumMainLoopCompletions = 32;
    private sealed record Pending(GatewaySession Session, NetPeerIdentity Peer, long Generation, long Ownership, RemoteFriendConsumer Consumer, FriendCommandRequest? Command);
    private readonly FriendProgressClient _client;
    private readonly object _gate = new();
    private readonly Dictionary<GatewaySession, Pending> _pending = [];
    private readonly ConcurrentQueue<RemoteFriendCompletion> _completions = new();
    private int _disposed;

    private RemoteFriendRuntime(FriendProgressClient client) => _client = client;
    internal static RemoteFriendRuntime Create(GatewaySecurityOptions security, GatewayComposition composition, HttpMessageHandler? handler = null)
    {
        if (security.ProgressMode != GatewayProgressMode.Remote || security.ProgressServiceAddress is null || string.IsNullOrWhiteSpace(security.ProgressServiceSecret)) throw new InvalidOperationException("Remote friend requires Progress credentials.");
        return new RemoteFriendRuntime(new FriendProgressClient(security.ProgressServiceAddress, security.ProgressServiceSecret, handler is null ? null : new NonOwningHttpMessageHandler(handler)));
    }
    internal bool TryBeginCommand(GatewaySession session, FriendCommandRequest command) => TryBegin(session, command);
    internal bool TryBeginOwnSnapshot(GatewaySession session) => TryBegin(session, null);
    private bool TryBegin(GatewaySession session, FriendCommandRequest? command)
    {
        if (session.RemoteFriendConsumer is not RemoteFriendConsumer consumer || command is not null && (!FriendProgressClient.ValidCommand(command) || !Matches(consumer, command))) return false;
        Pending pending = new(session, new NetPeerIdentity(session.ClientPeer), session.RemoteAttemptGeneration, session.OwnershipFencingToken, consumer, command is null ? null : FriendProgressClient.Clone(command));
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (_pending.TryGetValue(session, out Pending? existing)) return command is null && existing.Command is null || command is not null && existing.Command is not null && Same(existing.Command, command);
            if (_pending.Count >= MaximumMainLoopCompletions) return false;
            _pending.Add(session, pending);
        }
        _ = CollectAsync(pending);
        return true;
    }
    private async Task CollectAsync(Pending pending)
    {
        FriendResponse response;
        FriendResponse? snapshot = null;
        try
        {
            if (pending.Command is null) response = await _client.OwnSnapshotAsync(Read(pending.Consumer), CancellationToken.None).ConfigureAwait(false);
            else
            {
                response = await _client.CommandAsync(pending.Command, CancellationToken.None).ConfigureAwait(false);
                if (response.Recorded) snapshot = await _client.OwnSnapshotAsync(Read(pending.Consumer), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch { response = FriendProgressClient.Fail("Unavailable", pending.Command?.OperationId ?? string.Empty); }
        var completion = new RemoteFriendCompletion(pending.Session, pending.Peer, pending.Generation, pending.Ownership, pending.Consumer, pending.Command, FriendProgressClient.Clone(response), snapshot is null ? null : FriendProgressClient.Clone(snapshot), () => Release(pending));
        lock (_gate) { if (Volatile.Read(ref _disposed) == 0) { _completions.Enqueue(completion); return; } }
        completion.Dispose();
    }
    internal int Drain(Action<RemoteFriendCompletion> apply)
    {
        int drained = 0;
        while (drained < MaximumMainLoopCompletions && _completions.TryDequeue(out RemoteFriendCompletion? completion)) { try { apply(completion); } finally { completion.Dispose(); } drained++; }
        return drained;
    }
    private void Release(Pending pending) { lock (_gate) if (_pending.TryGetValue(pending.Session, out Pending? current) && ReferenceEquals(current, pending)) _pending.Remove(pending.Session); }
    private static FriendReadRequest Read(RemoteFriendConsumer consumer) => new() { ProtocolVersion = 1, UserId = consumer.UserId, SessionEpoch = consumer.SessionEpoch, AuthSessionId = consumer.AuthSessionId, ConsumerEpoch = consumer.ConsumerEpoch, ConsumerClaimId = consumer.ConsumerClaimId, GatewayInstanceId = consumer.GatewayInstanceId, RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken };
    private static bool Matches(RemoteFriendConsumer consumer, FriendCommandRequest command) => consumer.UserId == command.UserId && consumer.AuthSessionId == command.AuthSessionId && consumer.SessionEpoch == command.SessionEpoch && consumer.ConsumerEpoch == command.ConsumerEpoch && consumer.ConsumerClaimId == command.ConsumerClaimId && consumer.GatewayInstanceId == command.GatewayInstanceId && consumer.RoutingOwnerFencingToken == command.RoutingOwnerFencingToken;
    private static bool Same(FriendCommandRequest left, FriendCommandRequest right) => left.OperationId == right.OperationId && left.Operation == right.Operation && left.TargetUserId == right.TargetUserId && left.ExpectedPairRevision == right.ExpectedPairRevision;
    public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) != 0) return; lock (_gate) _pending.Clear(); while (_completions.TryDequeue(out RemoteFriendCompletion? completion)) completion.Dispose(); _client.Dispose(); }
    private sealed class NonOwningHttpMessageHandler(HttpMessageHandler inner) : DelegatingHandler(inner) { protected override void Dispose(bool disposing) { } }
}
