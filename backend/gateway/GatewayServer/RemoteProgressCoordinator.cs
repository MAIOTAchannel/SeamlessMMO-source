using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Seamless.Gameplay;
using Seamless.Progression;

namespace GatewayServer;

/// <summary>Injectable boundary around the v2 HTTP client. It deliberately carries no raw authentication token.</summary>
internal interface IRemoteProgressTransport
{
    Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken);
    Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken);
    Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken);
    Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken);
    Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken);
}

internal sealed class NormalProgressTransport(NormalProgressClient client) : IRemoteProgressTransport
{
    public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken) => client.RegisterAsync(request, cancellationToken);
    public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken) => client.QueryAsync(request, cancellationToken);
    public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken) => client.ExecuteAsync(request, cancellationToken);
    public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => client.ReadInvalidationsAsync(request, cancellationToken);
    public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => client.AckInvalidationsAsync(request, cancellationToken);
}

internal sealed record RemoteProgressCoordinatorOptions(
    int MaximumTrackedUsers = 32768,
    int MaximumPendingPerUser = 8,
    int MaximumPendingBytesPerUser = 32 * 1024,
    TimeSpan? QueueTimeout = null)
{
    internal TimeSpan EffectiveQueueTimeout => QueueTimeout ?? TimeSpan.FromSeconds(1);
    internal void Validate()
    {
        if (MaximumTrackedUsers is < 1 or > 32768 || MaximumPendingPerUser is < 0 or > 8 || MaximumPendingBytesPerUser is < 1 or > 32 * 1024 || EffectiveQueueTimeout <= TimeSpan.Zero || EffectiveQueueTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(MaximumTrackedUsers));
    }
}

internal readonly record struct RemoteProgressConsumer(string UserId, string AuthSessionId, long SessionEpoch, long ConsumerEpoch, string ConsumerClaimId, string GatewayInstanceId, long RoutingOwnerFencingToken);
internal sealed record RemoteProgressAdmissionRequest(string UserId, string AuthSessionId, string ConsumerClaimId, string GatewayInstanceId, long RoutingOwnerFencingToken, int CatalogVersion, string CatalogFingerprint);
internal readonly record struct RemoteAdmissionKey(string UserId, string AuthSessionId, string ConsumerClaimId, string GatewayInstanceId, long RoutingOwnerFencingToken, int CatalogVersion, string CatalogFingerprint)
{
    internal static RemoteAdmissionKey From(RemoteProgressAdmissionRequest request) => new(
        request.UserId, request.AuthSessionId, request.ConsumerClaimId, request.GatewayInstanceId,
        request.RoutingOwnerFencingToken, request.CatalogVersion, request.CatalogFingerprint);
}
internal enum RemoteAdmissionAttemptState { QueuedKnownNoCommit, TransportStarted, TerminalKnown, TerminalUnknown }

internal sealed record RemoteProgressAdmissionResult(string Outcome, RemoteProgressConsumer? Consumer = null, PlayerSnapshot? Snapshot = null, long CommandEpoch = 0, long NextSequence = 0, RemoteAdmissionAttemptState AttemptState = RemoteAdmissionAttemptState.TerminalKnown, RecoveryPlacementHint? RecoveryPlacementHint = null)
{
    internal bool IsAdmitted => Outcome == "Ok" && Consumer is not null && Snapshot is not null;
}
internal sealed record RemoteProgressCommandRequest(RemoteProgressConsumer Consumer, NormalProgressCommand Command);

/// <summary>Identity retained while a Gather permit may still cause a remote mutation.</summary>
internal readonly record struct RemoteProgressGatherFence(RemoteProgressConsumer Consumer, long CommandEpoch, long Sequence, string CommandInputHash);

/// <summary>
/// Remote admission and consumer fencing substrate. It is intentionally not wired to GatewayServer yet;
/// 5D2 owns main-loop handoff and runtime integration.
/// </summary>
internal sealed class RemoteProgressCoordinator
{
    private static readonly object AppliedRefresh = new();
    private readonly IRemoteProgressTransport _transport;
    private readonly RemoteProgressCoordinatorOptions _options;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _gate = new();
    private readonly Dictionary<string, UserState> _users = new(StringComparer.Ordinal);

    private sealed class UserState
    {
        internal readonly SemaphoreSlim Serial = new(1, 1);
        internal int Waiting;
        internal int PendingBytes;
        internal DateTimeOffset LastTouched;
        internal RemoteProgressConsumer? Consumer;
        internal PlayerSnapshot? Snapshot;
        internal int CatalogVersion;
        internal string CatalogFingerprint = string.Empty;
        internal bool AdmissionStopped;
        internal string? UnknownAdmissionClaim;
        internal string? UnknownCommandKey;
        internal string? UnknownPayload;
        internal bool NormalOperationActive;
        internal int RefreshReservations;
        internal PendingRefreshCommit? PendingRefreshCommit;
        internal ExternalGatherFence? GatherFence;
        internal Guid? ReplacementDrainToken;
        // This is identity and catalog metadata only. Raw authentication material never enters coordinator state.
        internal RemoteAdmissionKey? LastAdmissionKey;
        internal bool LastAdmissionTerminalKnown;
        internal int ActiveLeases;
        internal bool RemoveWhenUnused;
    }

    private sealed class StateLease
    {
        private RemoteProgressCoordinator? _owner;

        internal StateLease(RemoteProgressCoordinator owner, string userId, UserState state)
        {
            _owner = owner;
            UserId = userId;
            State = state;
        }

        internal string UserId { get; }
        internal UserState State { get; }

        internal void MarkRemoveWhenUnused()
        {
            _owner?.MarkRemoveWhenUnused(UserId, State);
        }

        internal void Release()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseLease(UserId, State);
        }
    }

    private sealed class ExternalGatherFence(Guid token, RemoteProgressGatherFence identity)
    {
        internal Guid Token { get; } = token;
        internal RemoteProgressGatherFence Identity { get; } = identity;
    }

    /// <summary>Reference-count-free ownership token.  Only this exact token can clear the user fence.</summary>
    internal sealed class GatherFenceLease : IDisposable
    {
        private RemoteProgressCoordinator? _owner;
        private readonly string _userId;
        private readonly Guid _token;
        internal GatherFenceLease(RemoteProgressCoordinator owner, string userId, Guid token) { _owner = owner; _userId = userId; _token = token; }
        internal bool Matches(RemoteProgressCoordinator owner, string userId, Guid? token) => ReferenceEquals(_owner, owner) && _userId == userId && _token == token;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseGatherFence(_userId, _token);
    }

    /// <summary>
    /// Opaque replacement fence. It blocks new normal work while allowing an admitted Gather and source-bound
    /// event projection to finish their exact cleanup paths.
    /// </summary>
    internal sealed class ReplacementDrainFenceLease : IDisposable
    {
        private RemoteProgressCoordinator? _owner;
        private readonly string _userId;
        private readonly Guid _token;
        internal ReplacementDrainFenceLease(RemoteProgressCoordinator owner, string userId, Guid token)
        { _owner = owner; _userId = userId; _token = token; }
        internal bool Matches(RemoteProgressCoordinator owner, string userId, Guid? token) =>
            ReferenceEquals(Volatile.Read(ref _owner), owner) && _userId == userId && token == _token;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseReplacementDrainFence(_userId, _token);
    }

    internal sealed class RefreshReservationLease : IDisposable
    {
        private RemoteProgressCoordinator? _owner;
        private readonly string _userId;
        private readonly RemoteProgressConsumer _consumer;
        private readonly long _startedTicks;
        internal RefreshReservationLease(RemoteProgressCoordinator owner, string userId, RemoteProgressConsumer consumer, long startedTicks)
        { _owner = owner; _userId = userId; _consumer = consumer; _startedTicks = startedTicks; }
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseRefreshReservation(_userId, _consumer, "Poll", _startedTicks);
    }

    /// <summary>One refresh reservation minted only from an exact in-flight Gather projection claim.</summary>
    internal sealed class GatherProjectionRefreshLease : IDisposable
    {
        private RemoteProgressCoordinator? _owner;
        private readonly string _userId;
        private readonly Guid _fenceToken;
        private readonly Guid? _replacementDrainToken;
        private readonly RemoteProgressConsumer _consumer;
        private readonly string _kind;
        private readonly long _startedTicks;
        private int _consumed;
        internal string DiagnosticKind => _kind;
        internal GatherProjectionRefreshLease(RemoteProgressCoordinator owner, string userId, Guid fenceToken, RemoteProgressConsumer consumer,
            string kind, long startedTicks, Guid? replacementDrainToken = null)
        { _owner = owner; _userId = userId; _fenceToken = fenceToken; _consumer = consumer; _kind = kind; _startedTicks = startedTicks; _replacementDrainToken = replacementDrainToken; }
        private bool Matches(RemoteProgressCoordinator owner, RemoteProgressConsumer? stateConsumer, Guid? fenceToken,
            Guid? replacementDrainToken, RemoteProgressConsumer consumer) =>
            ReferenceEquals(Volatile.Read(ref _owner), owner) && _consumer == consumer && stateConsumer == consumer && fenceToken == _fenceToken &&
            _replacementDrainToken == replacementDrainToken;
        internal bool TryConsume(RemoteProgressCoordinator owner, RemoteProgressConsumer? stateConsumer, Guid? fenceToken,
            Guid? replacementDrainToken, RemoteProgressConsumer consumer, out GatherProjectionRefreshAuthorization? authorization)
        {
            authorization = null;
            if (!Matches(owner, stateConsumer, fenceToken, replacementDrainToken, consumer) || Interlocked.CompareExchange(ref _consumed, 1, 0) != 0)
                return false;
            authorization = new GatherProjectionRefreshAuthorization(this);
            return true;
        }
        internal bool IsAuthorized(RemoteProgressCoordinator owner, RemoteProgressConsumer? stateConsumer, Guid? fenceToken,
            Guid? replacementDrainToken, RemoteProgressConsumer consumer) => Volatile.Read(ref _consumed) != 0 && Matches(owner, stateConsumer, fenceToken, replacementDrainToken, consumer);
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseGatherProjectionRefresh(_userId, _fenceToken, _consumer, _kind, _startedTicks);
    }

    /// <summary>One forced refresh reservation bound to an exact live Zone event source.</summary>
    internal sealed class EventProjectionRefreshLease : IDisposable
    {
        private RemoteProgressCoordinator? _owner;
        private readonly string _userId;
        private readonly RemoteProgressConsumer _consumer;
        private readonly Func<bool> _sourceIsCurrent;
        private readonly long _startedTicks;
        private int _consumed;
        internal EventProjectionRefreshLease(RemoteProgressCoordinator owner, string userId,
            RemoteProgressConsumer consumer, Func<bool> sourceIsCurrent, long startedTicks)
        { _owner = owner; _userId = userId; _consumer = consumer; _sourceIsCurrent = sourceIsCurrent; _startedTicks = startedTicks; }
        private bool Matches(RemoteProgressCoordinator owner, RemoteProgressConsumer? stateConsumer,
            RemoteProgressConsumer consumer) => ReferenceEquals(Volatile.Read(ref _owner), owner) &&
            _consumer == consumer && stateConsumer == consumer && SafeCurrent(_sourceIsCurrent);
        internal bool TryConsume(RemoteProgressCoordinator owner, RemoteProgressConsumer? stateConsumer,
            RemoteProgressConsumer consumer, out EventProjectionRefreshAuthorization? authorization)
        {
            authorization = null;
            if (!Matches(owner, stateConsumer, consumer) || Interlocked.CompareExchange(ref _consumed, 1, 0) != 0)
                return false;
            authorization = new EventProjectionRefreshAuthorization(this);
            return true;
        }
        internal bool IsAuthorized(RemoteProgressCoordinator owner, RemoteProgressConsumer? stateConsumer,
            RemoteProgressConsumer consumer) => Volatile.Read(ref _consumed) != 0 && Matches(owner, stateConsumer, consumer);
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseRefreshReservation(_userId, _consumer, "Event", _startedTicks);
    }

    /// <summary>One forced refresh reservation minted only for an exact retained-permit recovery claim.</summary>
    internal sealed class RecoveredGatherProjectionRefreshLease : IDisposable
    {
        private RemoteProgressCoordinator? _owner;
        private readonly string _userId;
        private readonly RemoteProgressConsumer _consumer;
        private readonly Func<bool> _sourceIsCurrent;
        private readonly long _startedTicks;
        private int _consumed;
        internal RecoveredGatherProjectionRefreshLease(RemoteProgressCoordinator owner, string userId,
            RemoteProgressConsumer consumer, Func<bool> sourceIsCurrent, long startedTicks)
        { _owner=owner; _userId=userId; _consumer=consumer; _sourceIsCurrent=sourceIsCurrent; _startedTicks=startedTicks; }
        private bool Matches(RemoteProgressCoordinator owner, RemoteProgressConsumer? stateConsumer, RemoteProgressConsumer consumer) =>
            ReferenceEquals(Volatile.Read(ref _owner),owner)&&_consumer==consumer&&stateConsumer==consumer&&SafeCurrent(_sourceIsCurrent);
        internal bool TryConsume(RemoteProgressCoordinator owner,RemoteProgressConsumer? stateConsumer,RemoteProgressConsumer consumer,
            out RecoveredGatherProjectionRefreshAuthorization? authorization)
        {
            authorization=null;
            if(!Matches(owner,stateConsumer,consumer)||Interlocked.CompareExchange(ref _consumed,1,0)!=0)return false;
            authorization=new RecoveredGatherProjectionRefreshAuthorization(this);return true;
        }
        internal bool IsAuthorized(RemoteProgressCoordinator owner,RemoteProgressConsumer? stateConsumer,RemoteProgressConsumer consumer)=>
            Volatile.Read(ref _consumed)!=0&&Matches(owner,stateConsumer,consumer);
        public void Dispose()=>Interlocked.Exchange(ref _owner,null)?.ReleaseRefreshReservation(_userId,_consumer,"Recovery",_startedTicks);
    }

    private sealed class PendingRefreshCommit(Guid token, RemoteProgressConsumer consumer, long sourceRevision, PlayerSnapshot snapshot, object stagedApply)
    {
        internal Guid Token { get; } = token;
        internal RemoteProgressConsumer Consumer { get; } = consumer;
        internal long SourceRevision { get; } = sourceRevision;
        internal PlayerSnapshot Snapshot { get; } = Clone(snapshot);
        internal object StagedApply { get; } = stagedApply;
        internal bool Issued { get; set; }
    }

    /// <summary>Opaque one-shot post-publish authority bound to the validated canonical snapshot.</summary>
    internal sealed class RefreshCommitLease : IDisposable
    {
        private RemoteProgressCoordinator? _owner;
        private readonly string _userId;
        private readonly Guid _token;
        internal RefreshCommitLease(RemoteProgressCoordinator owner, string userId, Guid token)
        { _owner = owner; _userId = userId; _token = token; }
        internal bool TryCommit(PlayerSnapshot snapshot) => Interlocked.Exchange(ref _owner, null)?.CommitRefreshSnapshot(_userId, _token, snapshot) == true;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleasePendingRefreshCommit(_userId, _token);
    }

    /// <summary>Run-scoped authorization produced by consuming one opaque Gather projection reservation.</summary>
    internal sealed class GatherProjectionRefreshAuthorization
    {
        private readonly GatherProjectionRefreshLease _lease;
        internal GatherProjectionRefreshAuthorization(GatherProjectionRefreshLease lease) => _lease = lease;
        internal bool Matches(RemoteProgressCoordinator owner, RemoteProgressConsumer? stateConsumer, Guid? fenceToken,
            Guid? replacementDrainToken, RemoteProgressConsumer consumer) => _lease.IsAuthorized(owner, stateConsumer, fenceToken, replacementDrainToken, consumer);
    }

    /// <summary>Run-scoped authorization produced by consuming one source-bound event reservation.</summary>
    internal sealed class EventProjectionRefreshAuthorization
    {
        private readonly EventProjectionRefreshLease _lease;
        internal EventProjectionRefreshAuthorization(EventProjectionRefreshLease lease) => _lease = lease;
        internal bool Matches(RemoteProgressCoordinator owner, RemoteProgressConsumer? stateConsumer,
            RemoteProgressConsumer consumer) => _lease.IsAuthorized(owner, stateConsumer, consumer);
    }

    internal sealed class RecoveredGatherProjectionRefreshAuthorization
    {
        private readonly RecoveredGatherProjectionRefreshLease _lease;
        internal RecoveredGatherProjectionRefreshAuthorization(RecoveredGatherProjectionRefreshLease lease)=>_lease=lease;
        internal bool Matches(RemoteProgressCoordinator owner,RemoteProgressConsumer? stateConsumer,RemoteProgressConsumer consumer)=>
            _lease.IsAuthorized(owner,stateConsumer,consumer);
    }

    internal RemoteProgressCoordinator(IRemoteProgressTransport transport, RemoteProgressCoordinatorOptions? options = null, Func<DateTimeOffset>? utcNow = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options ?? new RemoteProgressCoordinatorOptions(); _options.Validate();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Test-only lifecycle hook, invoked after a user-state lease is acquired and before its lane is entered.</summary>
    internal Func<string, Task>? BeforeEnterAsync { get; set; }

    internal async Task<RemoteProgressAdmissionResult> AdmitAsync(RemoteProgressAdmissionRequest request, CancellationToken cancellationToken, Action? transportStarted = null)
    {
        if (!ValidAdmission(request)) return new("InvalidInput", AttemptState: RemoteAdmissionAttemptState.QueuedKnownNoCommit);
        if (cancellationToken.IsCancellationRequested) return new("Canceled", AttemptState: RemoteAdmissionAttemptState.QueuedKnownNoCommit);
        int bytes = EstimateBytes(request);
        if (bytes > _options.MaximumPendingBytesPerUser) return new("InvalidInput");
        if (!TryAcquireStateLease(request.UserId, out StateLease? lease)) return new("Busy");
        UserState state = lease!.State;
        bool entered = false;
        bool transmissionStarted = false;
        try
        {
            await InvokeBeforeEnterAsync(request.UserId).ConfigureAwait(false);
            if (!await EnterAsync(state, bytes, cancellationToken).ConfigureAwait(false))
            {
                lease.MarkRemoveWhenUnused();
                return new(cancellationToken.IsCancellationRequested ? "Canceled" : "Busy", AttemptState: RemoteAdmissionAttemptState.QueuedKnownNoCommit);
            }
            entered = true;
            if (cancellationToken.IsCancellationRequested) { lease.MarkRemoveWhenUnused(); return new("Canceled", AttemptState: RemoteAdmissionAttemptState.QueuedKnownNoCommit); }
            lock (_gate)
            {
                if (state.AdmissionStopped) return new("ConsumerSuperseded");
                if (state.PendingRefreshCommit is not null)
                    return new("Busy", AttemptState: RemoteAdmissionAttemptState.QueuedKnownNoCommit);
                if (state.UnknownAdmissionClaim is not null && state.UnknownAdmissionClaim != request.ConsumerClaimId) return new("Unknown");
                state.LastAdmissionKey = RemoteAdmissionKey.From(request);
                state.LastAdmissionTerminalKnown = false;
            }
            transmissionStarted = true;
            transportStarted?.Invoke();
            long diagnosticStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            NormalSessionResponse response = await _transport.RegisterAsync(new NormalSessionRequest
            {
                ProtocolVersion = 2, UserId = request.UserId, SessionId = string.Empty, AuthSessionId = request.AuthSessionId,
                ConsumerClaimId = request.ConsumerClaimId, GatewayInstanceId = request.GatewayInstanceId, RoutingOwnerFencingToken = request.RoutingOwnerFencingToken,
            }, cancellationToken).ConfigureAwait(false);
            if (response.Outcome != "Ok")
            {
                if (response.Outcome == "Unavailable")
                {
                    LogUnavailable("AdmissionResponseUnavailable", "Register", diagnosticStarted);
                    lock (_gate) state.UnknownAdmissionClaim = request.ConsumerClaimId;
                    StopOrFail(state, response.Outcome);
                    return new(response.Outcome, AttemptState: RemoteAdmissionAttemptState.TerminalUnknown);
                }
                MarkAdmissionTerminalKnown(state, request);
                return StopOrFail(state, response.Outcome);
            }
            if (response.CatalogVersion != request.CatalogVersion || response.CatalogFingerprint != request.CatalogFingerprint || response.Player is null || !CompleteSnapshot(response.Player, request.UserId, response.CatalogVersion, response.CatalogFingerprint))
            {
                MarkAdmissionTerminalKnown(state, request);
                return StopOrFail(state, "CatalogMismatch");
            }
            var consumer = new RemoteProgressConsumer(request.UserId, request.AuthSessionId, response.SessionEpoch, response.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken);
            lock (_gate)
            {
                state.Consumer = consumer; state.Snapshot = Clone(response.Player); state.CatalogVersion = response.CatalogVersion; state.CatalogFingerprint = response.CatalogFingerprint;
                state.AdmissionStopped = false; state.UnknownAdmissionClaim = null; state.UnknownCommandKey = null; state.UnknownPayload = null;
                state.LastAdmissionKey = RemoteAdmissionKey.From(request); state.LastAdmissionTerminalKnown = true;
                state.RemoveWhenUnused = false; state.LastTouched = _utcNow();
            }
            return new("Ok", consumer, Clone(response.Player), response.CommandEpoch, response.NextSequence, RemoteAdmissionAttemptState.TerminalKnown, Clone(response.RecoveryPlacementHint));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (transmissionStarted) lock (_gate) { state.UnknownAdmissionClaim = request.ConsumerClaimId; state.RemoveWhenUnused = false; }
            else lease.MarkRemoveWhenUnused();
            return new("Canceled", AttemptState: transmissionStarted ? RemoteAdmissionAttemptState.TerminalUnknown : RemoteAdmissionAttemptState.QueuedKnownNoCommit);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            LogUnavailable("AdmissionTransportException", "Register", 0, exception.GetType().Name);
            lock (_gate) { state.UnknownAdmissionClaim = request.ConsumerClaimId; state.RemoveWhenUnused = false; }
            StopOrFail(state, "Unavailable");
            return new("Unavailable", AttemptState: RemoteAdmissionAttemptState.TerminalUnknown);
        }
        finally
        {
            if (entered) Exit(state);
            lease.Release();
        }
    }

    /// <summary>Queues one command without changing its command key or payload. Unknown results fence later different keys.</summary>
    internal async Task<NormalProgressResponse> ExecuteAsync(RemoteProgressCommandRequest request, CancellationToken cancellationToken)
    {
        if (!ValidCommandRequest(request)) return new() { Outcome = "InvalidInput" };
        if (cancellationToken.IsCancellationRequested) return new() { Outcome = "Canceled" };
        RemoteProgressConsumer consumer = request.Consumer;
        NormalProgressCommand command = Clone(request.Command);
        string key = command.CommandEpoch + ":" + command.Sequence;
        string payload = JsonSerializer.Serialize(command);
        int bytes = EstimateBytes(command);
        if (!TryAcquireExistingStateLease(consumer.UserId, out StateLease? lease)) return new() { Outcome = "Busy" };
        UserState state = lease!.State;
        bool entered = false;
        bool transmissionStarted = false;
        bool normalOperation = false;
        try
        {
            await InvokeBeforeEnterAsync(consumer.UserId).ConfigureAwait(false);
            if (!await EnterAsync(state, bytes, cancellationToken).ConfigureAwait(false))
            {
                lease.MarkRemoveWhenUnused();
                return new() { Outcome = cancellationToken.IsCancellationRequested ? "Canceled" : "Busy" };
            }
            entered = true;
            if (cancellationToken.IsCancellationRequested) { lease.MarkRemoveWhenUnused(); return new() { Outcome = "Canceled" }; }
            lock (_gate)
            {
                if (state.AdmissionStopped || state.Consumer is not RemoteProgressConsumer current || current != consumer) return new() { Outcome = "ConsumerSuperseded" };
                if (state.GatherFence is not null || state.PendingRefreshCommit is not null || state.ReplacementDrainToken is not null)
                    return new() { Outcome = "Busy", CommandEpoch = command.CommandEpoch, NextSequence = command.Sequence };
                if (state.UnknownCommandKey is not null && (state.UnknownCommandKey != key || state.UnknownPayload != payload)) return new() { Outcome = "Unknown" };
                state.NormalOperationActive = true;
                normalOperation = true;
            }
            transmissionStarted = true;
            long diagnosticStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            string? diagnosticCause = null;
            NormalProgressResponse response = await _transport.ExecuteAsync(Envelope(consumer, command), cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (state.Consumer != consumer) return new() { Outcome = "ConsumerSuperseded" };
                if (!NormalProgressClient.ValidCommandResponse(response, Envelope(consumer, command)) ||
                    response.Player is not null && !ValidCoordinatorSnapshot(response.Player, consumer.UserId, state.CatalogVersion, state.CatalogFingerprint))
                {
                    diagnosticCause = "CommandResponseInvalid";
                    response = new NormalProgressResponse { Outcome = "Unavailable", CommandEpoch = command.CommandEpoch, NextSequence = command.Sequence };
                }
                else if (response.Player is not null)
                {
                    PlayerSnapshot current = state.Snapshot!;
                    if (response.Player.ProgressRevision > current.ProgressRevision)
                        state.Snapshot = Clone(response.Player);
                    else if (response.Player.ProgressRevision == current.ProgressRevision && !ExactSnapshot(response.Player, current))
                    {
                        diagnosticCause = "CommandSnapshotMismatch";
                        response = new NormalProgressResponse { Outcome = "Unavailable", CommandEpoch = command.CommandEpoch, NextSequence = command.Sequence };
                    }
                }
                if (response.Outcome == "Unavailable") { state.UnknownCommandKey = key; state.UnknownPayload = payload; }
                else if (state.UnknownCommandKey == key && state.UnknownPayload == payload) { state.UnknownCommandKey = null; state.UnknownPayload = null; }
                if (response.Outcome == "ConsumerSuperseded") state.AdmissionStopped = true;
                state.LastTouched = _utcNow();
            }
            // ロックの外で出す。transport が Unavailable を返した場合も出す。Progress は HTTP 200 で Unavailable を返すことがあり
            // （DB の障害、cutover 中）、その応答は transport 側（NormalProgressClient）の検証を通るので、そちらにはログが出ない。
            if (diagnosticCause is null && response.Outcome == "Unavailable") diagnosticCause = "CommandResponseUnavailable";
            if (diagnosticCause is not null) LogUnavailable(diagnosticCause, command.Operation, diagnosticStarted);
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (transmissionStarted) lock (_gate) { state.UnknownCommandKey = key; state.UnknownPayload = payload; state.RemoveWhenUnused = false; state.LastTouched = _utcNow(); }
            else lease.MarkRemoveWhenUnused();
            return new() { Outcome = "Canceled" };
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            // 診断: Unavailable の実原因（接続断・TLS・タイムアウト等）を運用側で判別できるようにする。
            // 秘密情報は含まれない。docs/home-hosting-h3-azure-relay-plan_20261029.md §11 の A4 調査用。
            Console.WriteLine($"[DBG-PROGRESS-SEND-FAILED] {exception.GetType().Name}: {exception.Message}");
            lock (_gate) { state.UnknownCommandKey = key; state.UnknownPayload = payload; state.RemoveWhenUnused = false; state.LastTouched = _utcNow(); }
            return new() { Outcome = "Unavailable" };
        }
        finally
        {
            if (normalOperation) lock (_gate) { state.NormalOperationActive = false; }
            if (entered) Exit(state); lease.Release();
        }
    }

    /// <summary>Reads, queries, applies, then acknowledges. An apply failure intentionally leaves the outbox unacknowledged.</summary>
    internal Task<string> RefreshAsync(RemoteProgressConsumer consumer, long requiredRevision, Func<PlayerSnapshot, CancellationToken, Task<bool>> apply, CancellationToken cancellationToken) =>
        RefreshCoreAsync(consumer, requiredRevision,
            async (snapshot, ct) => await apply(snapshot, ct).ConfigureAwait(false) ? AppliedRefresh : null,
            gatherRefresh: null, eventRefresh: null, cancellationToken, deferCommit: false);

    /// <summary>Bridge-only refresh flow: stage and Ack now, then commit only through the final opaque token.</summary>
    internal Task<string> RefreshStagedAsync(RemoteProgressConsumer consumer, long requiredRevision, Func<PlayerSnapshot, CancellationToken, Task<object?>> stage, CancellationToken cancellationToken) =>
        RefreshCoreAsync(consumer, requiredRevision, stage, gatherRefresh: null, eventRefresh: null, cancellationToken, deferCommit: true);

    internal Task<string> RefreshStagedAsync(RemoteProgressConsumer consumer, long requiredRevision, Func<PlayerSnapshot, CancellationToken, Task<object?>> stage,
        GatherProjectionRefreshLease projectionRefresh, CancellationToken cancellationToken) =>
        RefreshCoreAsync(consumer, requiredRevision, stage, projectionRefresh, eventRefresh: null, cancellationToken, deferCommit: true);

    internal Task<string> RefreshStagedAsync(RemoteProgressConsumer consumer, long requiredRevision, Func<PlayerSnapshot, CancellationToken, Task<object?>> stage,
        EventProjectionRefreshLease projectionRefresh, CancellationToken cancellationToken) =>
        RefreshCoreAsync(consumer, requiredRevision, stage, gatherRefresh: null, projectionRefresh, cancellationToken, deferCommit: true);

    internal Task<string> RefreshStagedAsync(RemoteProgressConsumer consumer,long requiredRevision,Func<PlayerSnapshot,CancellationToken,Task<object?>> stage,
        RecoveredGatherProjectionRefreshLease projectionRefresh,CancellationToken cancellationToken)=>
        RefreshCoreAsync(consumer,requiredRevision,stage,gatherRefresh:null,eventRefresh:null,cancellationToken,deferCommit:true,recoveryRefresh:projectionRefresh);

    /// <summary>Only an exact candidate-derived projection reservation may enter refresh while its Gather fence remains held.</summary>
    internal Task<string> RefreshAsync(RemoteProgressConsumer consumer, long requiredRevision, Func<PlayerSnapshot, CancellationToken, Task<bool>> apply,
        GatherProjectionRefreshLease? projectionRefresh, CancellationToken cancellationToken)
        => RefreshCoreAsync(consumer, requiredRevision,
            async (snapshot, ct) => await apply(snapshot, ct).ConfigureAwait(false) ? AppliedRefresh : null,
            projectionRefresh, eventRefresh: null, cancellationToken, deferCommit: false);

    internal Task<string> RefreshAsync(RemoteProgressConsumer consumer, long requiredRevision, Func<PlayerSnapshot, CancellationToken, Task<bool>> apply,
        EventProjectionRefreshLease projectionRefresh, CancellationToken cancellationToken)
        => RefreshCoreAsync(consumer, requiredRevision,
            async (snapshot, ct) => await apply(snapshot, ct).ConfigureAwait(false) ? AppliedRefresh : null,
            gatherRefresh: null, projectionRefresh, cancellationToken, deferCommit: false);

    private async Task<string> RefreshCoreAsync(RemoteProgressConsumer consumer, long requiredRevision, Func<PlayerSnapshot, CancellationToken, Task<object?>> apply,
        GatherProjectionRefreshLease? gatherRefresh, EventProjectionRefreshLease? eventRefresh, CancellationToken cancellationToken, bool deferCommit,
        RecoveredGatherProjectionRefreshLease? recoveryRefresh = null)
    {
        if (requiredRevision < 0 || apply is null) return "Busy";
        if (cancellationToken.IsCancellationRequested) return "Canceled";
        if (!TryAcquireExistingStateLease(consumer.UserId, out StateLease? lease)) return "Busy";
        UserState state = lease!.State;
        bool entered = false;
        GatherProjectionRefreshAuthorization? gatherAuthorization = null;
        EventProjectionRefreshAuthorization? eventAuthorization = null;
        RecoveredGatherProjectionRefreshAuthorization? recoveryAuthorization = null;
        try
        {
            await InvokeBeforeEnterAsync(consumer.UserId).ConfigureAwait(false);
            if (!await EnterAsync(state, 0, cancellationToken).ConfigureAwait(false))
            {
                lease.MarkRemoveWhenUnused();
                return cancellationToken.IsCancellationRequested ? "Canceled" : "Busy";
            }
            entered = true;
            if (cancellationToken.IsCancellationRequested) { lease.MarkRemoveWhenUnused(); return "Canceled"; }
            long cachedRevision;
            lock (_gate)
            {
                if (state.AdmissionStopped || state.Consumer != consumer) return "ConsumerSuperseded";
                if (state.PendingRefreshCommit is not null) return "Busy";
                if (state.GatherFence is not null)
                {
                    if (eventRefresh is not null || recoveryRefresh is not null || gatherRefresh is null || !gatherRefresh.TryConsume(this, state.Consumer, state.GatherFence.Token,
                            state.ReplacementDrainToken, consumer, out gatherAuthorization))
                        return "Busy";
                }
                else if (gatherRefresh is not null || eventRefresh is not null && !eventRefresh.TryConsume(this,state.Consumer,consumer,out eventAuthorization) ||
                         recoveryRefresh is not null && !recoveryRefresh.TryConsume(this,state.Consumer,consumer,out recoveryAuthorization)) return "Busy";
                if (state.ReplacementDrainToken is not null && eventAuthorization is null && gatherAuthorization is null) return "Busy";
                cachedRevision = state.Snapshot?.ProgressRevision ?? 0;
            }
            long readStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            ProgressInvalidationResponse read = await _transport.ReadInvalidationsAsync(Invalidation(consumer, 0), cancellationToken).ConfigureAwait(false);
            if (read.Outcome == "Unavailable") LogUnavailable("RefreshReadUnavailable", "RefreshRead", readStarted);
            if (RefreshAuthorityOutcome(state,consumer,gatherAuthorization,eventAuthorization,recoveryAuthorization) is string readAuthorityFailure) return readAuthorityFailure;
            if (read.Outcome != "Ok") return StopOnOwnerFailure(state, read.Outcome);
            // A scheduled poll has no external revision to reconcile.  Do not emit a duplicate full client
            // projection when the durable outbox is empty; an explicit caller can still request a newer revision.
            if (gatherAuthorization is null && eventAuthorization is null && recoveryAuthorization is null && read.Events.Length == 0 && requiredRevision <= cachedRevision) return "Ok";
            long acknowledgedRevision = Math.Max(requiredRevision, read.Events.Length == 0 ? 0 : read.Events.Max(e => e.ProgressRevision));
            long target = Math.Max(cachedRevision, acknowledgedRevision);
            long diagnosticStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            PlayerQueryResponse query = await _transport.QueryAsync(Query(consumer), cancellationToken).ConfigureAwait(false);
            if (RefreshAuthorityOutcome(state,consumer,gatherAuthorization,eventAuthorization,recoveryAuthorization) is string queryAuthorityFailure) return queryAuthorityFailure;
            if (query.Outcome != "Ok" || query.Player is null || !ValidCoordinatorSnapshot(query.Player, consumer.UserId, state.CatalogVersion, state.CatalogFingerprint) || query.Player.ProgressRevision < target)
            {
                if (query.Outcome is "Ok" or "Unavailable")
                    LogUnavailable(query.Outcome == "Unavailable" ? "RefreshQueryUnavailable" : query.Player is null ? "RefreshQueryMissingPlayer" :
                        query.Player.ProgressRevision < target ? "RefreshQueryStaleRevision" : "RefreshQuerySnapshotInvalid", "RefreshQuery", diagnosticStarted);
                return StopOrFail(state, query.Outcome == "Ok" ? "Unavailable" : query.Outcome).Outcome;
            }
            PlayerSnapshot validatedSnapshot = Clone(query.Player);
            PlayerSnapshot applySnapshot = Clone(validatedSnapshot);
            object? stagedApply = await apply(applySnapshot, cancellationToken).ConfigureAwait(false);
            if (stagedApply is null) return "ApplyFailed";
            if (RefreshAuthorityOutcome(state,consumer,gatherAuthorization,eventAuthorization,recoveryAuthorization) is string applyAuthorityFailure) return applyAuthorityFailure;
            if (acknowledgedRevision > 0)
            {
                long ackStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                ProgressInvalidationResponse ack = await _transport.AckInvalidationsAsync(Invalidation(consumer, acknowledgedRevision), cancellationToken).ConfigureAwait(false);
                if (ack.Outcome == "Unavailable") LogUnavailable("RefreshAckUnavailable", "RefreshAck", ackStarted);
                if (RefreshAuthorityOutcome(state,consumer,gatherAuthorization,eventAuthorization,recoveryAuthorization) is string ackAuthorityFailure) return ackAuthorityFailure;
                if (ack.Outcome != "Ok") return StopOnOwnerFailure(state, ack.Outcome);
            }
            if (RefreshAuthorityOutcome(state,consumer,gatherAuthorization,eventAuthorization,recoveryAuthorization) is string finalAuthorityFailure) return finalAuthorityFailure;
            if (!deferCommit)
            {
                lock (_gate)
                {
                    if (state.AdmissionStopped || state.Consumer != consumer) return "ConsumerSuperseded";
                    state.Snapshot = Clone(validatedSnapshot);
                    state.LastTouched = _utcNow();
                }
                return "Ok";
            }
            // The bridge-only canonical response stays staged until the Gateway main loop sent every packet.
            // Ack mints exactly one opaque commit authority bound to this validated snapshot.
            lock (_gate)
            {
                if (state.AdmissionStopped || state.Consumer != consumer || state.PendingRefreshCommit is not null) return "Busy";
                state.PendingRefreshCommit = new PendingRefreshCommit(Guid.NewGuid(), consumer, cachedRevision, validatedSnapshot, stagedApply);
                state.LastTouched = _utcNow();
            }
            return "Ok";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return "Canceled"; }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException) { LogUnavailable("RefreshTransportException", "Refresh", 0, exception.GetType().Name); return StopOrFail(state, "Unavailable").Outcome; }
        finally { if (entered) Exit(state); lease.Release(); }
    }

    /// <summary>診断ログの出力先。既定は標準出力。テストは差し替えて行を受け取る。</summary>
    internal Action<string> DiagnosticLog { get; set; } = Console.WriteLine;

    /// <summary>
    /// coordinator が自分で <c>Unavailable</c> に変える経路の原因を 1 行で残す。形は <see cref="NormalProgressClient.FormatUnavailable"/> と同じ。
    /// <paramref name="started"/> が 0 のときは経過時間を測っていない（例外の経路）ので 0 を出す。利用者の識別子と例外のメッセージは出さない。
    /// </summary>
    private void LogUnavailable(string cause, string operation, long started, string? detail = null)
    {
        // 診断の失敗で要求の結果を変えない。
        try
        {
            DiagnosticLog(NormalProgressClient.FormatUnavailable("coordinator", cause, operation,
                started == 0 ? TimeSpan.Zero : System.Diagnostics.Stopwatch.GetElapsedTime(started), detail));
        }
        catch { }
    }

    /// <summary>Attaches the one ACK-minted authority only to the exact staged response held by this completion.</summary>
    internal bool TryAttachRefreshCommit(RemoteRefreshApply apply)
    {
        if (apply is null) return false;
        lock (_gate)
        {
            if (!_users.TryGetValue(apply.Consumer.UserId, out UserState? state) || state.PendingRefreshCommit is not PendingRefreshCommit pending ||
                !ReferenceEquals(pending.StagedApply, apply))
                return false;
            if (pending.Issued) return false;
            if (state.Consumer != apply.Consumer || state.AdmissionStopped || pending.Consumer != apply.Consumer ||
                pending.SourceRevision != apply.SourceRevision || !ExactSnapshot(pending.Snapshot, apply.Snapshot))
            {
                state.PendingRefreshCommit = null;
                state.LastTouched = _utcNow();
                return false;
            }
            var lease = new RefreshCommitLease(this, apply.Consumer.UserId, pending.Token);
            if (!apply.TryAttachCommit(lease))
            {
                state.PendingRefreshCommit = null;
                state.LastTouched = _utcNow();
                lease.Dispose();
                return false;
            }
            pending.Issued = true;
            return true;
        }
    }

    private bool CommitRefreshSnapshot(string userId, Guid token, PlayerSnapshot snapshot)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out UserState? state) || state.PendingRefreshCommit is not PendingRefreshCommit pending ||
                pending.Token != token)
                return false;
            bool valid = pending.Issued && !state.AdmissionStopped && state.Consumer == pending.Consumer && state.Snapshot is not null &&
                state.Snapshot.ProgressRevision == pending.SourceRevision && ExactSnapshot(pending.Snapshot, snapshot);
            state.PendingRefreshCommit = null;
            state.LastTouched = _utcNow();
            if (!valid)
                return false;
            state.Snapshot = Clone(pending.Snapshot);
            return true;
        }
    }

    private void ReleasePendingRefreshCommit(string userId, Guid token)
    {
        lock (_gate)
        {
            if (_users.TryGetValue(userId, out UserState? state) && state.PendingRefreshCommit?.Token == token)
            {
                state.PendingRefreshCommit = null;
                state.LastTouched = _utcNow();
            }
        }
    }

    internal bool RetireConsumer(RemoteProgressConsumer consumer)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(consumer.UserId, out UserState? state) || state.Consumer != consumer ||
                state.UnknownAdmissionClaim is not null || state.UnknownCommandKey is not null || state.GatherFence is not null ||
                state.ReplacementDrainToken is not null) return false;
            state.Consumer = null; state.Snapshot = null; state.CatalogVersion = 0; state.CatalogFingerprint = string.Empty;
            state.AdmissionStopped = false; state.RemoveWhenUnused = true;
            if (state.ActiveLeases == 0 && state.Waiting == 0 && state.Serial.CurrentCount == 1) _users.Remove(consumer.UserId);
            return true;
        }
    }

    /// <summary>
    /// Releases coordinator state for a definite admission that never transferred ownership to a session.
    /// Unknown admission/command outcomes are deliberately never reclaimed here: their exact replay identity must
    /// remain fenced. A consumer, when present, must match the entire tuple before any state is changed.
    /// </summary>
    internal bool RetireKnownAdmission(RemoteAdmissionKey key, RemoteProgressConsumer? consumer = null)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(key.UserId, out UserState? state) ||
                state.UnknownAdmissionClaim is not null || state.UnknownCommandKey is not null || state.GatherFence is not null || state.ReplacementDrainToken is not null ||
                state.LastAdmissionKey != key || !state.LastAdmissionTerminalKnown)
                return false;

            if (consumer is RemoteProgressConsumer expected)
            {
                if (state.Consumer != expected) return false;
            }
            else if (state.Consumer is not null)
            {
                return false;
            }

            state.Consumer = null; state.Snapshot = null; state.CatalogVersion = 0; state.CatalogFingerprint = string.Empty;
            state.AdmissionStopped = false; state.LastAdmissionKey = null; state.LastAdmissionTerminalKnown = false;
            state.RemoveWhenUnused = true; state.LastTouched = _utcNow();
            if (state.ActiveLeases == 0 && state.Waiting == 0 && state.Serial.CurrentCount == 1) _users.Remove(key.UserId);
            return true;
        }
    }

    // Used by the bridge after a cancelled admission completes: retain only a post-send ambiguity.
    internal bool HasUnknownAdmissionClaim(string userId, string claimId)
    {
        lock (_gate) return _users.TryGetValue(userId, out UserState? state) && state.UnknownAdmissionClaim == claimId;
    }

    internal void TrimIdle(DateTimeOffset olderThan)
    {
        lock (_gate)
        {
            foreach ((string user, UserState state) in _users.Where(x => x.Value.LastTouched < olderThan && x.Value.ActiveLeases == 0 && x.Value.Waiting == 0 && stateAvailable(x.Value)).ToArray()) _users.Remove(user);
        }
        static bool stateAvailable(UserState state) => state.Serial.CurrentCount == 1;
    }

    /// <summary>
    /// Atomically reserves the user lane for a permit-controlled Gather before that state becomes visible.
    /// Existing normal work, ambiguity, refresh, admission fences, or another Gather all fail closed.
    /// </summary>
    internal bool TryAcquireGatherFence(RemoteProgressGatherFence fence, out GatherFenceLease? lease)
        => TryAcquireGatherFence(fence, out lease, out _);

    /// <summary>Returns the Refresh classification under the same lock as the failed fence acquisition.</summary>
    internal bool TryAcquireGatherFence(RemoteProgressGatherFence fence, out GatherFenceLease? lease, out bool refreshBusy)
    {
        lease = null;
        refreshBusy = false;
        if (fence.Consumer.SessionEpoch <= 0 || fence.Consumer.ConsumerEpoch <= 0 || fence.CommandEpoch <= 0 || fence.Sequence is <= 0 or long.MaxValue || string.IsNullOrWhiteSpace(fence.CommandInputHash))
        { TraceGatherFenceRejection(fence, "InvalidFence"); return false; }
        lock (_gate)
        {
            bool hasUser = _users.TryGetValue(fence.Consumer.UserId, out UserState? state);
            if (!hasUser || state!.Consumer != fence.Consumer || state.AdmissionStopped ||
                state.UnknownAdmissionClaim is not null || state.UnknownCommandKey is not null || state.GatherFence is not null ||
                state.NormalOperationActive || state.RefreshReservations != 0 || state.PendingRefreshCommit is not null || state.Waiting != 0 || state.Serial.CurrentCount != 1)
            {
                string reason = GatherFenceRejectionReason(hasUser ? state : null, fence.Consumer);
                // Unknown work, changed consumers, admission stops and existing normal/Gather
                // work take precedence. Never re-read the state outside this lock to classify it.
                refreshBusy = reason == "Refresh";
                TraceGatherFenceRejection(fence, reason);
                return false;
            }
            Guid token = Guid.NewGuid();
            state.GatherFence = new ExternalGatherFence(token, fence);
            state.LastTouched = _utcNow();
            lease = new GatherFenceLease(this, fence.Consumer.UserId, token);
            return true;
        }
    }

    private static string GatherFenceRejectionReason(UserState? state, RemoteProgressConsumer consumer)
    {
        if (state is null) return "MissingUser";
        if (state.Consumer != consumer) return "ConsumerMismatch";
        if (state.AdmissionStopped) return "AdmissionStopped";
        if (state.UnknownAdmissionClaim is not null) return "UnknownClaim";
        if (state.UnknownCommandKey is not null) return "UnknownCommand";
        if (state.GatherFence is not null) return "GatherFence";
        if (state.NormalOperationActive) return "NormalActive";
        if (state.RefreshReservations != 0) return "Refresh";
        if (state.PendingRefreshCommit is not null) return "PendingRefresh";
        if (state.Waiting != 0) return "Waiting";
        return state.Serial.CurrentCount != 1 ? "SerialBusy" : "StateChanged";
    }

    private static void TraceGatherFenceRejection(RemoteProgressGatherFence fence, string reason)
    {
        if (!StarterTownGameplayCatalog.IsEnabled() ||
            !string.Equals(Environment.GetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS"), "true", StringComparison.OrdinalIgnoreCase))
            return;
        string safeSession = Canonical(fence.Consumer.AuthSessionId) ? fence.Consumer.AuthSessionId : "<invalid>";
        Console.WriteLine($"[ST-GATHER-FENCE] session={safeSession} epoch={fence.CommandEpoch} seq={fence.Sequence} reason={reason}");
    }

    internal bool HasGatherFence(RemoteProgressGatherFence fence)
    {
        lock (_gate) return _users.TryGetValue(fence.Consumer.UserId, out UserState? state) && state.Consumer == fence.Consumer && state.GatherFence?.Identity == fence;
    }

    /// <summary>Checks the live opaque fence token against the current consumer without exposing that token.</summary>
    internal bool HasGatherFence(GatherFenceLease fence, RemoteProgressConsumer consumer)
    {
        if (fence is null) return false;
        lock (_gate) return _users.TryGetValue(consumer.UserId, out UserState? state) && fence.Matches(this, consumer.UserId, state.GatherFence?.Token) && state.Consumer == consumer;
    }

    internal bool HasGatherFence(RemoteProgressConsumer consumer)
    {
        lock (_gate) return _users.TryGetValue(consumer.UserId, out UserState? state) && state.Consumer == consumer && state.GatherFence is not null;
    }

    /// <summary>
    /// Starts a replacement drain only from an exact current consumer and a quiescent normal lane. An existing
    /// external Gather fence is allowed because its immutable POST/replay/release path must converge.
    /// </summary>
    internal bool TryAcquireReplacementDrainFence(RemoteProgressConsumer source, out ReplacementDrainFenceLease? lease)
    {
        lease = null;
        lock (_gate)
        {
            if (!_users.TryGetValue(source.UserId, out UserState? state) || state.Consumer != source || state.AdmissionStopped ||
                state.ReplacementDrainToken is not null || state.UnknownAdmissionClaim is not null || state.UnknownCommandKey is not null ||
                state.NormalOperationActive || state.RefreshReservations != 0 || state.PendingRefreshCommit is not null ||
                state.Waiting != 0 || state.Serial.CurrentCount != 1)
                return false;
            Guid token = Guid.NewGuid();
            state.ReplacementDrainToken = token;
            state.LastTouched = _utcNow();
            lease = new ReplacementDrainFenceLease(this, source.UserId, token);
            return true;
        }
    }

    internal bool HasReplacementDrainFence(ReplacementDrainFenceLease lease, string userId)
    {
        if (lease is null) return false;
        lock (_gate) return _users.TryGetValue(userId, out UserState? state) && lease.Matches(this, userId, state.ReplacementDrainToken);
    }

    /// <summary>Reserves the refresh lane before a bridge worker exists, closing the fence-acquire race.</summary>
    internal bool TryReserveRefresh(RemoteProgressConsumer consumer, out RefreshReservationLease? lease)
    {
        lease = null;
        lock (_gate)
        {
            if (!_users.TryGetValue(consumer.UserId, out UserState? state) || state.Consumer != consumer || state.AdmissionStopped || state.GatherFence is not null || state.ReplacementDrainToken is not null || state.PendingRefreshCommit is not null) return false;
            state.RefreshReservations++;
            long startedTicks = Stopwatch.GetTimestamp();
            lease = new RefreshReservationLease(this, consumer.UserId, consumer, startedTicks);
            TraceRefreshReservation(consumer, "Poll", "Acquire", state.RefreshReservations, startedTicks);
            return true;
        }
    }

    /// <summary>Reserves the normal refresh lane only for a live projection claim's exact Gather fence and current C2.</summary>
    internal bool TryReserveGatherProjectionRefresh(GatherFenceLease fence, RemoteProgressConsumer consumer, out GatherProjectionRefreshLease? lease)
    {
        lease = null;
        if (fence is null) return false;
        lock (_gate)
        {
            if (!_users.TryGetValue(consumer.UserId, out UserState? state) || state.AdmissionStopped || !fence.Matches(this, consumer.UserId, state.GatherFence?.Token) || state.Consumer != consumer || state.PendingRefreshCommit is not null)
                return false;
            state.RefreshReservations++;
            long startedTicks = Stopwatch.GetTimestamp();
            lease = new GatherProjectionRefreshLease(this, consumer.UserId, state.GatherFence!.Token, consumer, "Gather", startedTicks);
            TraceRefreshReservation(consumer, "Gather", "Acquire", state.RefreshReservations, startedTicks);
            return true;
        }
    }

    /// <summary>Allows only the retired Gather claim bound to the still-live replacement drain to finish its canonical refresh.</summary>
    internal bool TryReserveRetiredGatherProjectionRefresh(GatherFenceLease fence, ReplacementDrainFenceLease drain,
        RemoteProgressConsumer consumer, out GatherProjectionRefreshLease? lease)
    {
        lease = null;
        if (fence is null || drain is null) return false;
        lock (_gate)
        {
            if (!_users.TryGetValue(consumer.UserId, out UserState? state) || state.AdmissionStopped || state.Consumer != consumer ||
                !fence.Matches(this, consumer.UserId, state.GatherFence?.Token) || !drain.Matches(this, consumer.UserId, state.ReplacementDrainToken) ||
                state.PendingRefreshCommit is not null)
                return false;
            state.RefreshReservations++;
            long startedTicks = Stopwatch.GetTimestamp();
            lease = new GatherProjectionRefreshLease(this, consumer.UserId, state.GatherFence!.Token, consumer, "RetiredGather", startedTicks, state.ReplacementDrainToken);
            TraceRefreshReservation(consumer, "RetiredGather", "Acquire", state.RefreshReservations, startedTicks);
            return true;
        }
    }

    internal bool TryReserveEventProjectionRefresh(RemoteProgressConsumer consumer, Func<bool> sourceIsCurrent, out EventProjectionRefreshLease? lease)
    {
        lease = null;
        if (sourceIsCurrent is null || !SafeCurrent(sourceIsCurrent)) return false;
        lock (_gate)
        {
            if (!_users.TryGetValue(consumer.UserId, out UserState? state) || state.Consumer != consumer || state.AdmissionStopped ||
                state.GatherFence is not null || state.PendingRefreshCommit is not null || !SafeCurrent(sourceIsCurrent)) return false;
            state.RefreshReservations++;
            long startedTicks = Stopwatch.GetTimestamp();
            lease = new EventProjectionRefreshLease(this, consumer.UserId, consumer, sourceIsCurrent, startedTicks);
            TraceRefreshReservation(consumer, "Event", "Acquire", state.RefreshReservations, startedTicks);
            return true;
        }
    }

    internal bool TryReserveRecoveredGatherProjectionRefresh(RemoteProgressConsumer consumer,Func<bool> sourceIsCurrent,
        out RecoveredGatherProjectionRefreshLease? lease)
    {
        lease=null;if(sourceIsCurrent is null||!SafeCurrent(sourceIsCurrent))return false;
        lock(_gate)
        {
            if(!_users.TryGetValue(consumer.UserId,out UserState? state)||state.Consumer!=consumer||state.AdmissionStopped||state.GatherFence is not null||
                state.ReplacementDrainToken is not null||state.PendingRefreshCommit is not null||!SafeCurrent(sourceIsCurrent))return false;
            state.RefreshReservations++;
            long startedTicks = Stopwatch.GetTimestamp();
            lease=new RecoveredGatherProjectionRefreshLease(this,consumer.UserId,consumer,sourceIsCurrent,startedTicks);
            TraceRefreshReservation(consumer,"Recovery","Acquire",state.RefreshReservations,startedTicks);
            return true;
        }
    }

    private void ReleaseRefreshReservation(string userId, RemoteProgressConsumer consumer, string kind, long startedTicks)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out UserState? state) || state.RefreshReservations <= 0)
            {
                TraceRefreshReservation(consumer, kind, "ReleaseSkipped", state?.RefreshReservations ?? -1, startedTicks);
                return;
            }
            state.RefreshReservations--; state.LastTouched = _utcNow();
            TraceRefreshReservation(consumer, kind, "Release", state.RefreshReservations, startedTicks);
        }
    }

    private void ReleaseGatherProjectionRefresh(string userId, Guid fenceToken, RemoteProgressConsumer consumer, string kind, long startedTicks)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out UserState? state) || state.GatherFence?.Token != fenceToken || state.RefreshReservations <= 0)
            {
                TraceRefreshReservation(consumer, kind, "ReleaseSkipped", state?.RefreshReservations ?? -1, startedTicks);
                return;
            }
            state.RefreshReservations--; state.LastTouched = _utcNow();
            TraceRefreshReservation(consumer, kind, "Release", state.RefreshReservations, startedTicks);
        }
    }

    private static void TraceRefreshReservation(RemoteProgressConsumer consumer, string kind, string phase, int count, long startedTicks)
    {
        if (!StarterTownGameplayCatalog.IsEnabled() ||
            !string.Equals(Environment.GetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS"), "true", StringComparison.OrdinalIgnoreCase)) return;
        string session = Canonical(consumer.AuthSessionId) ? consumer.AuthSessionId : "<invalid>";
        long ageMs = (long)Stopwatch.GetElapsedTime(startedTicks).TotalMilliseconds;
        Console.WriteLine($"[ST-REFRESH-RESERVATION] session={session} kind={kind} phase={phase} count={count} ageMs={ageMs}");
    }

    private void ReleaseGatherFence(string userId, Guid token)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out UserState? state) || state.GatherFence?.Token != token) return;
            state.GatherFence = null; state.LastTouched = _utcNow();
            if (state.ActiveLeases == 0 && state.Waiting == 0 && state.Serial.CurrentCount == 1 && state.RemoveWhenUnused && IsPristine(state)) _users.Remove(userId);
        }
    }

    private void ReleaseReplacementDrainFence(string userId, Guid token)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out UserState? state) || state.ReplacementDrainToken != token) return;
            state.ReplacementDrainToken = null;
            state.LastTouched = _utcNow();
            if (state.ActiveLeases == 0 && state.Waiting == 0 && state.Serial.CurrentCount == 1 && state.RemoveWhenUnused && IsPristine(state)) _users.Remove(userId);
        }
    }

    private RemoteProgressAdmissionResult StopOrFail(UserState state, string outcome)
    {
        lock (_gate) { if (outcome is "ConsumerSuperseded" or "SessionExpired" or "CatalogMismatch") state.AdmissionStopped = true; state.LastTouched = _utcNow(); }
        return new(outcome);
    }
    private void MarkAdmissionTerminalKnown(UserState state, RemoteProgressAdmissionRequest request)
    {
        lock (_gate)
        {
            state.LastAdmissionKey = RemoteAdmissionKey.From(request);
            state.LastAdmissionTerminalKnown = true;
            // A replay of the exact frozen request reached a definite remote outcome.  The ambiguity fence is
            // now resolved even when that outcome is a rejection such as CatalogMismatch or SessionExpired;
            // keeping it would make RetireKnownAdmission reject the matching retirement forever.
            if (state.UnknownAdmissionClaim == request.ConsumerClaimId)
                state.UnknownAdmissionClaim = null;
        }
    }
    private string StopOnOwnerFailure(UserState state, string outcome) { StopOrFail(state, outcome); return outcome; }
    private string? RefreshAuthorityOutcome(UserState state, RemoteProgressConsumer consumer, GatherProjectionRefreshAuthorization? gatherAuthorization,
        EventProjectionRefreshAuthorization? eventAuthorization,RecoveredGatherProjectionRefreshAuthorization? recoveryAuthorization=null)
    {
        lock (_gate)
        {
            if (state.AdmissionStopped || state.Consumer != consumer) return "ConsumerSuperseded";
            if (state.ReplacementDrainToken is not null && eventAuthorization is null &&
                (gatherAuthorization is null || !gatherAuthorization.Matches(this, state.Consumer, state.GatherFence?.Token, state.ReplacementDrainToken, consumer))) return "Busy";
            if (state.GatherFence is not null)
                return eventAuthorization is null && gatherAuthorization is not null && gatherAuthorization.Matches(this, state.Consumer, state.GatherFence.Token, state.ReplacementDrainToken, consumer) ? null : "Busy";
            if (gatherAuthorization is not null) return "Busy";
            if(eventAuthorization is not null)return eventAuthorization.Matches(this,state.Consumer,consumer)?null:"Busy";
            return recoveryAuthorization is null||recoveryAuthorization.Matches(this,state.Consumer,consumer)?null:"Busy";
        }
    }
    private static bool SafeCurrent(Func<bool> sourceIsCurrent)
    {
        try { return sourceIsCurrent(); }
        catch { return false; }
    }
    private bool TryAcquireStateLease(string user, out StateLease? lease)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(user, out UserState? state))
            {
                if (_users.Count >= _options.MaximumTrackedUsers) { lease = null; return false; }
                state = new UserState { LastTouched = _utcNow() }; _users.Add(user, state);
            }
            state.ActiveLeases++;
            lease = new StateLease(this, user, state);
            return true;
        }
    }
    private bool TryAcquireExistingStateLease(string user, out StateLease? lease)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(user, out UserState? state)) { lease = null; return false; }
            state.ActiveLeases++;
            lease = new StateLease(this, user, state);
            return true;
        }
    }
    private async Task<bool> EnterAsync(UserState state, int bytes, CancellationToken ct)
    {
        lock (_gate) { if (state.Waiting >= _options.MaximumPendingPerUser || state.PendingBytes > _options.MaximumPendingBytesPerUser - bytes) return false; state.Waiting++; state.PendingBytes += bytes; }
        bool acquired = false;
        try { acquired = await state.Serial.WaitAsync(_options.EffectiveQueueTimeout, ct).ConfigureAwait(false); return acquired; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        finally { lock (_gate) { state.Waiting--; state.PendingBytes -= bytes; } }
    }
    private Task InvokeBeforeEnterAsync(string userId) => BeforeEnterAsync?.Invoke(userId) ?? Task.CompletedTask;
    private void MarkRemoveWhenUnused(string user, UserState state)
    {
        lock (_gate)
        {
            if (_users.TryGetValue(user, out UserState? current) && ReferenceEquals(current, state) && IsPristine(state)) state.RemoveWhenUnused = true;
        }
    }
    private void ReleaseLease(string user, UserState state)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(user, out UserState? current) || !ReferenceEquals(current, state)) return;
            if (state.ActiveLeases <= 0) throw new InvalidOperationException("User-state lease was released more than once.");
            state.ActiveLeases--;
            state.LastTouched = _utcNow();
            if (state.ActiveLeases == 0 && state.Waiting == 0 && state.Serial.CurrentCount == 1 && state.RemoveWhenUnused && IsPristine(state)) _users.Remove(user);
        }
    }
    private static bool IsPristine(UserState state) => state.Consumer is null && !state.AdmissionStopped && state.UnknownAdmissionClaim is null && state.UnknownCommandKey is null && state.UnknownPayload is null && state.GatherFence is null && state.ReplacementDrainToken is null && !state.NormalOperationActive && state.RefreshReservations == 0 && state.PendingRefreshCommit is null;
    private static void Exit(UserState state) { state.Serial.Release(); }
    private static bool ValidAdmission(RemoteProgressAdmissionRequest r) => r is not null && ValidUser(r.UserId) && Canonical(r.AuthSessionId) && Canonical(r.ConsumerClaimId) && ValidGateway(r.GatewayInstanceId) && r.RoutingOwnerFencingToken > 0 && r.CatalogVersion > 0 && !string.IsNullOrWhiteSpace(r.CatalogFingerprint);
    private static bool ValidCommandRequest(RemoteProgressCommandRequest r) => r is not null && r.Consumer.SessionEpoch > 0 && r.Consumer.ConsumerEpoch > 0 && r.Command is not null && r.Command.CommandEpoch > 0 && r.Command.Sequence is > 0 and < long.MaxValue;
    private static bool ValidUser(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
    private static bool Canonical(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool ValidGateway(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && Encoding.UTF8.GetByteCount(value) <= 512;
    private static int EstimateBytes(object value) => Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value));
    private static NormalProgressCommandEnvelope Envelope(RemoteProgressConsumer c, NormalProgressCommand command) => new() { ProtocolVersion = 2, UserId = c.UserId, SessionEpoch = c.SessionEpoch, AuthSessionId = c.AuthSessionId, ConsumerEpoch = c.ConsumerEpoch, ConsumerClaimId = c.ConsumerClaimId, GatewayInstanceId = c.GatewayInstanceId, RoutingOwnerFencingToken = c.RoutingOwnerFencingToken, Command = Clone(command) };
    private static PlayerQueryRequest Query(RemoteProgressConsumer c) => new() { ProtocolVersion = 2, UserId = c.UserId, SessionEpoch = c.SessionEpoch, AuthSessionId = c.AuthSessionId, ConsumerEpoch = c.ConsumerEpoch, ConsumerClaimId = c.ConsumerClaimId, GatewayInstanceId = c.GatewayInstanceId, RoutingOwnerFencingToken = c.RoutingOwnerFencingToken };
    private static ProgressInvalidationRequest Invalidation(RemoteProgressConsumer c, long revision) => new() { ProtocolVersion = 2, UserId = c.UserId, SessionEpoch = c.SessionEpoch, AuthSessionId = c.AuthSessionId, ConsumerEpoch = c.ConsumerEpoch, ConsumerClaimId = c.ConsumerClaimId, GatewayInstanceId = c.GatewayInstanceId, RoutingOwnerFencingToken = c.RoutingOwnerFencingToken, AckThroughRevision = revision };
    private static bool CompleteSnapshot(PlayerSnapshot p, string user, int version, string fingerprint) => p.UserId == user && p.ProgressRevision >= 0 && p.CatalogVersion == version && p.CatalogFingerprint == fingerprint && p.Status is not null && p.Inventory is not null && p.Equipment is not null && p.DiscoveredItems is not null && p.Quests is not null && p.LearnedSkillIds is not null && p.SkillLoadout is not null && p.EnemyKills is not null;
    private static bool ValidCoordinatorSnapshot(PlayerSnapshot p, string user, int version, string fingerprint) =>
        CompleteSnapshot(p, user, version, fingerprint) &&
        p.Inventory.All(x => x is not null && x.Slot is >= 0 and < 24 && x.Quantity > 0 && Guid.TryParseExact(x.StackId, "D", out _)) &&
        p.Inventory.Select(x => x.Slot).Distinct().Count() == p.Inventory.Length &&
        p.Equipment.All(x => x is not null && x.EquipmentSlot is >= 0 and < 3 && Guid.TryParseExact(x.StackId, "D", out _)) &&
        p.Equipment.Select(x => x.EquipmentSlot).Distinct().Count() == p.Equipment.Length &&
        p.Quests.All(x => x is not null && !string.IsNullOrWhiteSpace(x.QuestId) && x.ObjectiveCounts is not null && x.ObjectiveCounts.All(count => count >= 0)) &&
        (p.SkillLoadout.Length == 0 || p.SkillLoadout.Length == 6) &&
        p.EnemyKills.All(x => x is not null && !string.IsNullOrWhiteSpace(x.EnemyId) && x.Count >= 0);
    private static bool ExactSnapshot(PlayerSnapshot left, PlayerSnapshot right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
    private static NormalProgressCommand Clone(NormalProgressCommand c) => new() { CommandEpoch = c.CommandEpoch, Sequence = c.Sequence, ExpectedProgressRevision = c.ExpectedProgressRevision, Operation = c.Operation, SlotIndex = c.SlotIndex, Count = c.Count, ItemId = c.ItemId, RecipeId = c.RecipeId, EquipmentSlot = c.EquipmentSlot, QuestId = c.QuestId, SkillId = c.SkillId, LoadoutSlot = c.LoadoutSlot, CharacterClass = c.CharacterClass, GatherNodeId = c.GatherNodeId };
    private static RecoveryPlacementHint? Clone(RecoveryPlacementHint? hint) => hint is null ? null : new RecoveryPlacementHint { State = hint.State, PlacementId = hint.PlacementId, ZoneId = hint.ZoneId, ZoneName = hint.ZoneName, SessionEpoch = hint.SessionEpoch };
    private static PlayerSnapshot Clone(PlayerSnapshot p) => JsonSerializer.Deserialize<PlayerSnapshot>(JsonSerializer.Serialize(p))!;
}
