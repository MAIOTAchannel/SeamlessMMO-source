using System.Collections.Concurrent;
using System.Text.Json;
using LiteNetLib;
using Seamless.Gameplay;
using Seamless.Progression;
using Seamless.ZoneTransfer;

namespace GatewayServer;

/// <summary>
/// Compiled client-protocol gate for remote progression. 5E raises CurrentClientProgressProtocol only when
/// every client command packet carries the canonical epoch and sequence fields.
/// 2026-09-16: promoted to 2 (docs/gate2-readiness-inventory_20260916.md — all progress-mutating client
/// requests carry the v2 metadata).
/// </summary>
internal enum GatewayProgressStartupPath
{
    Reject,
    Remote,
}

internal static class RemoteProgressProtocolCapability
{
    internal const int CurrentClientProgressProtocol = 2;
    internal const int RequiredClientProgressProtocol = 2;

    internal static bool IsAvailable => IsAvailableFor(CurrentClientProgressProtocol);
    internal static bool IsAvailableFor(int clientProgressProtocol) => clientProgressProtocol >= RequiredClientProgressProtocol;
    internal static bool MustRejectStartup(GatewayProgressMode mode) => MustRejectStartup(mode, CurrentClientProgressProtocol);

    // This overload is intentionally internal-only: production Main always uses the compiled constant above.
    // It makes the exact startup branch testable without an environment escape hatch.
    internal static bool MustRejectStartup(GatewayProgressMode mode, int clientProgressProtocol)
        => mode == GatewayProgressMode.Remote && !IsAvailableFor(clientProgressProtocol);

    // Main calls this exact branch selector. Tests may provide protocol 2 without changing the compiled value.
    internal static GatewayProgressStartupPath SelectStartupPath(GatewayProgressMode mode, int clientProgressProtocol)
    {
        if (MustRejectStartup(mode, clientProgressProtocol)) return GatewayProgressStartupPath.Reject;
        return mode switch
        {
            GatewayProgressMode.Remote => GatewayProgressStartupPath.Remote,
            _ => GatewayProgressStartupPath.Reject
        };
    }
}

/// <summary>
/// The executable Main and tests share this narrow construction boundary. The protocol argument is supplied by
/// Main's compiled constant; callers cannot turn remote on through an environment variable.
/// </summary>
internal static class RemoteGatewayStartup
{
    internal static bool TryCreateLifecycle(
        GatewayProgressMode mode,
        int clientProgressProtocol,
        Func<RemoteGatewayLifecycle> createRemoteLifecycle,
        out RemoteGatewayLifecycle? lifecycle)
    {
        lifecycle = null;
        if (RemoteProgressProtocolCapability.SelectStartupPath(mode, clientProgressProtocol) != GatewayProgressStartupPath.Remote)
            return false;
        lifecycle = createRemoteLifecycle?.Invoke() ?? throw new ArgumentNullException(nameof(createRemoteLifecycle));
        return true;
    }
}

/// <summary>Immutable remote admission identity. It deliberately contains neither a peer nor an auth token.</summary>
internal sealed record RemoteAdmissionAttempt(
    string UserId,
    string AuthSessionId,
    string SessionId,
    string ConsumerClaimId,
    string GatewayInstanceId,
    long OwnershipFencingToken,
    int CatalogVersion,
    string CatalogFingerprint,
    long AttemptId)
{
    internal RemoteProgressAdmissionRequest Request => new(
        UserId, AuthSessionId, ConsumerClaimId, GatewayInstanceId, OwnershipFencingToken,
        CatalogVersion, CatalogFingerprint);
}

/// <summary>
/// A completion has two identities when an uncertain request is replayed. <see cref="Attempt"/> is the
/// local operation which owns the pending session, while <see cref="TransmittedAttempt"/> is the request
/// which the coordinator actually sent and whose LastAdmissionKey must be retired.  Treating these as one
/// made a known response to an old replay leave the coordinator permanently occupied by the old owner fence.
/// </summary>
internal sealed record RemoteAdmissionCompletion(
    RemoteAdmissionAttempt Attempt,
    RemoteAdmissionAttempt TransmittedAttempt,
    RemoteProgressAdmissionResult Result,
    RemoteGatewayAdmissionBridge.CompletionPermit Permit) : IDisposable
{
    internal RemoteAdmissionKey RetirementKey => RemoteAdmissionKey.From(TransmittedAttempt.Request);
    public void Dispose() => Permit.DisposeAdmissionCallback(Attempt, TransmittedAttempt, Result);
}

/// <summary>
/// Work that must be accepted by the Gateway main loop before the coordinator may acknowledge an invalidation.
/// The background task waits on this completion rather than touching game state or a NetPeer.
/// </summary>
internal sealed class RemoteRefreshApply
{
    private readonly TaskCompletionSource<bool> _staged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly PlayerSnapshot _snapshot;
    private int _stageCompleted;
    private RemoteProgressCoordinator.RefreshCommitLease? _commit;

    internal RemoteRefreshApply(RemoteProgressConsumer consumer, PlayerSnapshot snapshot, long requiredRevision,
        RemoteRefreshTarget? target = null, IRemoteRefreshContext? context = null)
    {
        Consumer = consumer;
        _snapshot = Clone(snapshot);
        RequiredRevision = requiredRevision;
        Target = target;
        Context = context;
    }

    internal RemoteProgressConsumer Consumer { get; }
    internal long RequiredRevision { get; }
    internal PlayerSnapshot Snapshot => Clone(_snapshot);
    internal RemoteRefreshTarget? Target { get; }
    internal IRemoteRefreshContext? Context { get; }
    internal object? StagedArtifact { get; private set; }
    internal object? SourceIdentity { get; private set; }
    internal long SourceRevision { get; private set; }
    internal long BaselineBatchSequence { get; private set; }
    internal Task<bool> WaitForStageAsync(CancellationToken cancellationToken) => _staged.Task.WaitAsync(cancellationToken);

    /// <summary>Accepts exactly one immutable main-loop stage. The worker may Ack only after this succeeds.</summary>
    internal bool TryStage(object artifact, object sourceIdentity, long sourceRevision, long baselineBatchSequence)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(sourceIdentity);
        if (Interlocked.CompareExchange(ref _stageCompleted, 1, 0) != 0) return false;
        StagedArtifact = artifact;
        SourceIdentity = sourceIdentity;
        SourceRevision = sourceRevision;
        BaselineBatchSequence = baselineBatchSequence;
        _staged.TrySetResult(true);
        return true;
    }

    internal void Complete(bool staged)
    {
        if (Interlocked.CompareExchange(ref _stageCompleted, 1, 0) == 0)
            _staged.TrySetResult(staged);
    }

    internal bool TryAttachCommit(RemoteProgressCoordinator.RefreshCommitLease commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        return Interlocked.CompareExchange(ref _commit, commit, null) is null;
    }

    internal bool TryCommit() => Interlocked.Exchange(ref _commit, null)?.TryCommit(_snapshot) == true;
    internal void Dispose() => Interlocked.Exchange(ref _commit, null)?.Dispose();

    private static PlayerSnapshot Clone(PlayerSnapshot snapshot) => JsonSerializer.Deserialize<PlayerSnapshot>(JsonSerializer.Serialize(snapshot))!;
}

/// <summary>Immutable main-loop identity captured before a refresh worker starts.</summary>
internal sealed record RemoteRefreshTarget(
    GatewaySession Session,
    NetPeer Peer,
    long AttemptGeneration,
    long OwnershipFencingToken,
    RemoteProgressConsumer Consumer);

internal interface IRemoteRefreshContext : IDisposable
{
    bool IsCurrent { get; }
    bool FailTargetWhenCompletionFails { get; }
    void OnTargetLost();
    bool TryCompleteAfterProjection(GatewaySession session);
}

/// <summary>Authorizes one recovery-only refresh target which is deliberately absent from the ordinary session index.</summary>
internal interface IRemoteUnindexedRecoveryRefreshContext : IRemoteRefreshContext
{
    bool MatchesRecoveryTarget(GatewaySession session, RemoteProgressConsumer consumer);
}

internal sealed record RemoteRefreshCompletion(RemoteProgressConsumer Consumer, string Outcome,
    RemoteGatewayAdmissionBridge.CompletionPermit? Permit = null, RemoteRefreshTarget? Target = null,
    IDisposable? Reservation = null, RemoteRefreshApply? Apply = null, IRemoteRefreshContext? Context = null) : IDisposable
{
    public void Dispose() { Apply?.Dispose(); Permit?.Dispose(); Reservation?.Dispose(); Context?.Dispose(); }
}

/// <summary>
/// Owns the remote-admission worker boundary and its immutable snapshot cache. Networking code starts work with
/// strings and fencing values only; the main loop later validates the same tuple before it installs a completion.
/// </summary>
internal sealed class RemoteGatewayAdmissionBridge : IDisposable
{
    internal static void TraceRefreshCompletion(RemoteRefreshCompletion completion, string phase)
    {
        if (!StarterTownGameplayCatalog.IsEnabled() ||
            !string.Equals(Environment.GetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS"), "true", StringComparison.OrdinalIgnoreCase)) return;
        string session = Guid.TryParseExact(completion.Consumer.AuthSessionId, "D", out Guid parsed) &&
            parsed != Guid.Empty && parsed.ToString("D") == completion.Consumer.AuthSessionId
            ? completion.Consumer.AuthSessionId : "<invalid>";
        string kind = completion.Reservation switch
        {
            RemoteProgressCoordinator.GatherProjectionRefreshLease gather => gather.DiagnosticKind,
            RemoteProgressCoordinator.EventProjectionRefreshLease => "Event",
            RemoteProgressCoordinator.RecoveredGatherProjectionRefreshLease => "Recovery",
            RemoteProgressCoordinator.RefreshReservationLease => "Poll",
            _ => "Other"
        };
        string outcome = completion.Outcome switch
        {
            "Ok" or "Busy" or "Unavailable" or "Canceled" or "ConsumerSuperseded" or "SessionExpired" or "CatalogMismatch" => completion.Outcome,
            _ => "Other"
        };
        Console.WriteLine($"[ST-REFRESH-COMPLETION] session={session} kind={kind} phase={phase} outcome={outcome}");
    }

    internal static void TraceRefreshApply(RemoteRefreshApply apply, string phase)
    {
        if (!StarterTownGameplayCatalog.IsEnabled() ||
            !string.Equals(Environment.GetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS"), "true", StringComparison.OrdinalIgnoreCase)) return;
        string session = Canonical(apply.Consumer.AuthSessionId) ? apply.Consumer.AuthSessionId : "<invalid>";
        Console.WriteLine($"[ST-REFRESH-APPLY] session={session} phase={phase}");
    }

    private readonly int _maximumTrackedUsers;
    internal const int MaximumMainLoopCompletions = 32;

    private readonly RemoteProgressCoordinator _coordinator;
    private readonly string _gatewayInstanceId;
    private readonly object _gate = new();
    private sealed class AuthEntry
    {
        internal required string UserId;
        internal required string StableClaim;
        internal RemoteProgressConsumer? ActiveConsumer;
        internal RemoteAdmissionAttempt? FrozenUnknownRequest;
        internal RemoteAdmissionAttemptState State;
        internal long Generation;
        internal long ActiveAttemptId;
        // Worker and main-loop callback lifetimes are independent. In particular, a completed old worker must
        // never make a newer attempt eligible for removal while its callback is still outstanding.
        internal int WorkerLeaseCount;
        internal int CallbackLeaseCount;
        internal Dictionary<long, TaskCompletionSource> WorkerCompletionByAttemptId { get; } = [];
    }
    private readonly Dictionary<string, AuthEntry> _authEntries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemotePlayerCache> _cacheByUser = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<RemoteAdmissionCompletion> _admissionCompletions = new();
    private readonly ConcurrentQueue<RemoteRefreshApply> _refreshApplies = new();
    private readonly ConcurrentQueue<RemoteRefreshCompletion> _refreshCompletions = new();
    private int _inFlight;
    private int _disposed;

    internal int OutstandingCompletionPermits => Volatile.Read(ref _inFlight);
    internal int QueuedAdmissionCompletions => _admissionCompletions.Count;
    internal int QueuedRefreshApplies => _refreshApplies.Count;

    /// <summary>Counts work from worker start through the main-loop callback that consumes its result.</summary>
    internal sealed class CompletionPermit : IDisposable
    {
        private RemoteGatewayAdmissionBridge? _owner;

        internal CompletionPermit(RemoteGatewayAdmissionBridge owner) => _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseCompletionSlot();
        internal void DisposeAdmissionCallback(RemoteAdmissionAttempt attempt, RemoteAdmissionAttempt transmittedAttempt, RemoteProgressAdmissionResult result)
        {
            RemoteGatewayAdmissionBridge? owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            owner.CompleteAdmissionCallback(attempt, transmittedAttempt, result);
            owner.ReleaseCompletionSlot();
        }
    }

    private sealed record RemotePlayerCache(RemoteProgressConsumer Consumer, PlayerSnapshot Snapshot);

    internal RemoteGatewayAdmissionBridge(RemoteProgressCoordinator coordinator, string gatewayInstanceId, int maximumTrackedUsers = 32768)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        if (string.IsNullOrWhiteSpace(gatewayInstanceId) || gatewayInstanceId.Length > 128)
            throw new ArgumentException("A canonical gateway instance id is required.", nameof(gatewayInstanceId));
        _gatewayInstanceId = gatewayInstanceId;
        if (maximumTrackedUsers is < 1 or > 32768) throw new ArgumentOutOfRangeException(nameof(maximumTrackedUsers));
        _maximumTrackedUsers = maximumTrackedUsers;
    }

    /// <summary>
    /// Reuses a connection attempt claim for one stable signed-v3 auth session. A later reconnect therefore retries
    /// an Unknown Register with the exact claim; this method never repairs it with a new claim.
    /// </summary>
    internal bool TryCreateAdmissionAttempt(
        RemoteProgressAuthMetadata auth,
        long ownershipFencingToken,
        int catalogVersion,
        string catalogFingerprint,
        out RemoteAdmissionAttempt? attempt)
    {
        attempt = null;
        if (!Canonical(auth.AuthSessionId) || string.IsNullOrWhiteSpace(auth.UserId) || ownershipFencingToken <= 0 ||
            catalogVersion <= 0 || string.IsNullOrWhiteSpace(catalogFingerprint))
            return false;

        lock (_gate)
        {
            if (!_authEntries.TryGetValue(auth.AuthSessionId, out AuthEntry? entry))
            {
                if (_authEntries.Count >= _maximumTrackedUsers) return false;
                entry = new AuthEntry
                {
                    UserId = auth.UserId,
                    StableClaim = Guid.NewGuid().ToString("D"),
                    State = RemoteAdmissionAttemptState.QueuedKnownNoCommit
                };
                _authEntries.Add(auth.AuthSessionId, entry);
            }
            if (entry.UserId != auth.UserId) return false;

            // This object identifies this local send only. A prior uncertain request stays frozen separately and is
            // replayed by the worker before this generation can transfer the consumer to a newer owner fence.
            long attemptId = checked(++entry.Generation);
            attempt = new RemoteAdmissionAttempt(auth.UserId, auth.AuthSessionId, auth.AuthSessionId, entry.StableClaim, _gatewayInstanceId,
                ownershipFencingToken, catalogVersion, catalogFingerprint, attemptId);
            return true;
        }
    }

    internal void ForgetTerminal(string authSessionId, RemoteProgressConsumer? consumer = null)
    {
        lock (_gate)
        {
            if (!_authEntries.TryGetValue(authSessionId, out AuthEntry? entry) || entry.FrozenUnknownRequest is not null)
                return;
            if (consumer is RemoteProgressConsumer expected && entry.ActiveConsumer != expected)
                return;
            _authEntries.Remove(authSessionId);
            if (consumer is RemoteProgressConsumer retired) _coordinator.RetireConsumer(retired);
            if (consumer is RemoteProgressConsumer current && _cacheByUser.TryGetValue(current.UserId, out RemotePlayerCache? cache) && cache.Consumer == current)
                _cacheByUser.Remove(current.UserId);
        }
    }

    /// <summary>Starts a bounded worker request. No NetPeer is captured by the asynchronous closure.</summary>
    internal bool TryBeginAdmission(RemoteAdmissionAttempt attempt, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsCurrentClaim(attempt) || !TryReserveCompletionSlot(out CompletionPermit? permit)) return false;
        Task? priorWorkers;
        RemoteAdmissionAttempt? frozenReplay;
        lock (_gate)
        {
            if (!_authEntries.TryGetValue(attempt.AuthSessionId, out AuthEntry? entry) || entry.StableClaim != attempt.ConsumerClaimId)
            {
                permit.Dispose();
                return false;
            }
            if (entry.WorkerCompletionByAttemptId.ContainsKey(attempt.AttemptId))
            {
                permit.Dispose();
                return false;
            }
            priorWorkers = entry.WorkerCompletionByAttemptId.Count == 0
                ? null
                : Task.WhenAll(entry.WorkerCompletionByAttemptId.Values.Select(completion => completion.Task));
            entry.WorkerCompletionByAttemptId.Add(attempt.AttemptId, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            entry.ActiveAttemptId = attempt.AttemptId;
            entry.WorkerLeaseCount++;
            entry.CallbackLeaseCount++;
            frozenReplay = entry.FrozenUnknownRequest;
        }
        // Choose the path from the same locked snapshot as frozenReplay. A prior worker that finishes after the lock
        // may freeze its Unknown request, so only the after-prior path re-reads the replay it must send first.
        _ = priorWorkers is null
            ? CollectAdmissionAsync(attempt, frozenReplay, permit, cancellationToken)
            : CollectAdmissionAfterPriorAsync(attempt, permit, priorWorkers, cancellationToken);
        return true;
    }

    /// <summary>
    /// Releases only the exact attempt that failed before a worker or completion permit existed.  This is a
    /// compare-and-remove operation: an in-flight/unknown request, or a newer same-auth generation, remains
    /// fenced by its original tuple.
    /// </summary>
    internal void AbandonUnstartedAdmission(RemoteAdmissionAttempt attempt)
    {
        lock (_gate)
        {
            if (_authEntries.TryGetValue(attempt.AuthSessionId, out AuthEntry? entry) &&
                entry.StableClaim == attempt.ConsumerClaimId && entry.Generation == attempt.AttemptId &&
                entry.ActiveAttemptId == 0 && entry.ActiveConsumer is null && entry.FrozenUnknownRequest is null &&
                entry.WorkerLeaseCount == 0 && entry.CallbackLeaseCount == 0 &&
                entry.WorkerCompletionByAttemptId.Count == 0)
                _authEntries.Remove(attempt.AuthSessionId);
        }
    }

    internal bool TryDequeueAdmission(out RemoteAdmissionCompletion? completion)
        => _admissionCompletions.TryDequeue(out completion);

    /// <summary>
    /// Main-loop-only cache installation. It checks the entire consumer tuple before any presence, zone query, or
    /// session packet is allowed to run in the caller.
    /// </summary>
    internal bool TryInstallAdmission(RemoteAdmissionCompletion completion, out RemoteProgressConsumer consumer)
    {
        consumer = default;
        if (completion is null || !completion.Result.IsAdmitted || completion.Result.Consumer is not RemoteProgressConsumer candidate ||
            completion.Result.Snapshot is not PlayerSnapshot snapshot || !Matches(completion.Attempt, candidate) ||
            !CompleteSnapshot(snapshot, completion.Attempt.UserId, completion.Attempt.CatalogVersion, completion.Attempt.CatalogFingerprint))
            return false;

        lock (_gate)
        {
            if (!IsCurrentAttempt(completion.Attempt)) return false;
            if (_cacheByUser.TryGetValue(candidate.UserId, out RemotePlayerCache? prior) &&
                prior.Snapshot.ProgressRevision > snapshot.ProgressRevision)
                return false;
            _cacheByUser[candidate.UserId] = new RemotePlayerCache(candidate, Clone(snapshot));
            if (_authEntries.TryGetValue(completion.Attempt.AuthSessionId, out AuthEntry? entry) &&
                entry.StableClaim == candidate.ConsumerClaimId && entry.ActiveAttemptId == completion.Attempt.AttemptId)
                entry.ActiveConsumer = candidate;
            consumer = candidate;
            return true;
        }
    }

    internal bool TryGetSnapshot(RemoteProgressConsumer consumer, out PlayerSnapshot? snapshot)
    {
        lock (_gate)
        {
            if (_cacheByUser.TryGetValue(consumer.UserId, out RemotePlayerCache? cache) && cache.Consumer == consumer)
            {
                snapshot = Clone(cache.Snapshot);
                return true;
            }
        }
        snapshot = null;
        return false;
    }

    /// <summary>Advances the bridge cache only after a normal command's complete client batch was published.</summary>
    internal bool TryAdvanceCommandCache(RemoteProgressConsumer consumer, PlayerSnapshot snapshot)
    {
        lock (_gate)
        {
            if (!_cacheByUser.TryGetValue(consumer.UserId, out RemotePlayerCache? current) || current.Consumer != consumer ||
                !CompleteSnapshot(snapshot, consumer.UserId, current.Snapshot.CatalogVersion, current.Snapshot.CatalogFingerprint) ||
                snapshot.ProgressRevision < current.Snapshot.ProgressRevision ||
                snapshot.ProgressRevision == current.Snapshot.ProgressRevision && JsonSerializer.Serialize(snapshot) != JsonSerializer.Serialize(current.Snapshot))
                return false;
            _cacheByUser[consumer.UserId] = new RemotePlayerCache(consumer, Clone(snapshot));
            return true;
        }
    }

    internal bool HasGatherFence(RemoteProgressConsumer consumer) => _coordinator.HasGatherFence(consumer);
    internal bool TryReserveRecoveredGatherProjectionRefresh(RemoteProgressConsumer consumer,Func<bool> sourceIsCurrent,
        out RemoteProgressCoordinator.RecoveredGatherProjectionRefreshLease? lease)=>
        _coordinator.TryReserveRecoveredGatherProjectionRefresh(consumer,sourceIsCurrent,out lease);

    /// <summary>Starts a read/query/apply/ack cycle. Ack stays behind the main-loop cache installation.</summary>
    internal bool TryBeginRefresh(RemoteProgressConsumer consumer, long requiredRevision, CancellationToken cancellationToken)
        => TryBeginRefresh(consumer, requiredRevision, cancellationToken, null);

    internal bool TryBeginRefresh(RemoteRefreshTarget target, long requiredRevision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        return TryBeginRefresh(target.Consumer, requiredRevision, cancellationToken, target);
    }

    private bool TryBeginRefresh(RemoteProgressConsumer consumer, long requiredRevision, CancellationToken cancellationToken,
        RemoteRefreshTarget? target)
    {
        RemoteProgressCoordinator.RefreshReservationLease? refreshLease = null;
        if (Volatile.Read(ref _disposed) != 0 || requiredRevision < 0 || !HasCurrentConsumer(consumer) || !_coordinator.TryReserveRefresh(consumer, out refreshLease) || !TryReserveCompletionSlot(out CompletionPermit? permit))
        {
            refreshLease?.Dispose();
            return false;
        }
        _ = CollectRefreshAsync(consumer, requiredRevision, permit, refreshLease!, cancellationToken, target);
        return true;
    }

    internal bool TryBeginGatherRefresh(RemoteRefreshTarget target, long requiredRevision,
        RemoteProgressCoordinator.GatherProjectionRefreshLease reservation, IRemoteRefreshContext context, CancellationToken cancellationToken)
        => TryBeginAuthorizedRefresh(target, requiredRevision, reservation, context, cancellationToken);

    internal bool TryBeginEventRefresh(RemoteRefreshTarget target, long requiredRevision, IRemoteRefreshContext context,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || requiredRevision < 0 || !context.IsCurrent || !HasCurrentConsumer(target.Consumer) ||
            !_coordinator.TryReserveEventProjectionRefresh(target.Consumer, () => context.IsCurrent, out RemoteProgressCoordinator.EventProjectionRefreshLease? reservation) || reservation is null)
            return false;
        return TryBeginAuthorizedRefresh(target, requiredRevision, reservation, context, cancellationToken);
    }

    internal bool TryBeginRecoveredGatherRefresh(RemoteRefreshTarget target,long requiredRevision,
        RemoteProgressCoordinator.RecoveredGatherProjectionRefreshLease reservation,IRemoteRefreshContext context,CancellationToken cancellationToken)=>
        TryBeginAuthorizedRefresh(target,requiredRevision,reservation,context,cancellationToken);

    private bool TryBeginAuthorizedRefresh(RemoteRefreshTarget target, long requiredRevision, IDisposable reservation,
        IRemoteRefreshContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(context);
        if (Volatile.Read(ref _disposed) != 0 || requiredRevision < 0 || !context.IsCurrent || !HasCurrentConsumer(target.Consumer) || !TryReserveCompletionSlot(out CompletionPermit? permit))
        {
            reservation.Dispose();
            return false;
        }
        _ = CollectRefreshAsync(target.Consumer, requiredRevision, permit, reservation, cancellationToken, target, context);
        return true;
    }

    internal bool TryDequeueRefreshApply(out RemoteRefreshApply? apply)
    {
        bool dequeued = _refreshApplies.TryDequeue(out apply);
        if (dequeued) TraceRefreshApply(apply!, "Dequeue");
        return dequeued;
    }
    internal bool TryDequeueRefreshCompletion(out RemoteRefreshCompletion? completion) => _refreshCompletions.TryDequeue(out completion);

    /// <summary>Stages a refresh on the main loop without emitting packets or changing either cache.</summary>
    internal bool TryStageRefresh(RemoteRefreshApply apply, object sourceIdentity, long sourceRevision, long baselineBatchSequence,
        Func<PlayerSnapshot, object?> stage, Func<bool>? stillCurrent = null)
    {
        if (apply is null || sourceIdentity is null || stage is null) return false;
        lock (_gate)
        {
            if (!_cacheByUser.TryGetValue(apply.Consumer.UserId, out RemotePlayerCache? cache) || cache.Consumer != apply.Consumer ||
                !CompleteSnapshot(apply.Snapshot, apply.Consumer.UserId, cache.Snapshot.CatalogVersion, cache.Snapshot.CatalogFingerprint) ||
                apply.Snapshot.ProgressRevision < cache.Snapshot.ProgressRevision || sourceRevision != cache.Snapshot.ProgressRevision)
            {
                apply.Complete(false);
                return false;
            }
        }
        try
        {
            if (stillCurrent is not null && !stillCurrent()) { apply.Complete(false); return false; }
            object? artifact = stage(apply.Snapshot);
            if (artifact is bool accepted && !accepted) artifact = null;
            if (artifact is null || (stillCurrent is not null && !stillCurrent()) ||
                !apply.TryStage(artifact, sourceIdentity, sourceRevision, baselineBatchSequence))
            {
                apply.Complete(false);
                return false;
            }
            return true;
        }
        catch
        {
            apply.Complete(false);
            return false;
        }
    }

    /// <summary>Compatibility staging helper for direct bridge tests. It deliberately does not install the cache.</summary>
    internal bool TryInstallRefresh(RemoteRefreshApply apply, Func<PlayerSnapshot, bool>? project = null, Func<bool>? stillCurrent = null)
    {
        if (apply is null) return false;
        PlayerSnapshot? source;
        lock (_gate)
            source = _cacheByUser.TryGetValue(apply.Consumer.UserId, out RemotePlayerCache? cache) && cache.Consumer == apply.Consumer
                ? cache.Snapshot : null;
        return source is not null && TryStageRefresh(apply, source, source.ProgressRevision, 0,
            snapshot => project is null || project(snapshot) ? new object() : null, stillCurrent);
    }

    /// <summary>Publishes a staged artifact and advances the bridge cache only after every send succeeded.</summary>
    internal bool TryFinalizeRefresh(RemoteRefreshApply apply, Func<PlayerSnapshot, object, bool> publish,
        Func<bool>? stillCurrent = null)
    {
        if (apply is null || apply.StagedArtifact is null || publish is null) return false;
        lock (_gate)
        {
            if (!_cacheByUser.TryGetValue(apply.Consumer.UserId, out RemotePlayerCache? cache) || cache.Consumer != apply.Consumer ||
                cache.Snapshot.ProgressRevision != apply.SourceRevision || (stillCurrent is not null && !stillCurrent()))
                return false;
        }
        try
        {
            if ((stillCurrent is not null && !stillCurrent()) || !publish(apply.Snapshot, apply.StagedArtifact) ||
                (stillCurrent is not null && !stillCurrent()))
                return false;
            lock (_gate)
            {
                if (!_cacheByUser.TryGetValue(apply.Consumer.UserId, out RemotePlayerCache? current) || current.Consumer != apply.Consumer ||
                    current.Snapshot.ProgressRevision != apply.SourceRevision || (stillCurrent is not null && !stillCurrent()) || !apply.TryCommit())
                    return false;
                _cacheByUser[apply.Consumer.UserId] = new RemotePlayerCache(apply.Consumer, Clone(apply.Snapshot));
                return true;
            }
        }
        catch { return false; }
    }

    private async Task CollectAdmissionAfterPriorAsync(RemoteAdmissionAttempt attempt, CompletionPermit permit, Task priorWorkers, CancellationToken cancellationToken)
    {
        try
        {
            await priorWorkers.ConfigureAwait(false);
            RemoteAdmissionAttempt? replay;
            lock (_gate)
                replay = _authEntries.TryGetValue(attempt.AuthSessionId, out AuthEntry? entry) &&
                         entry.StableClaim == attempt.ConsumerClaimId
                    ? entry.FrozenUnknownRequest
                    : null;
            await CollectAdmissionAsync(attempt, replay, permit, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RecordCompletion(attempt, attempt, RemoteAdmissionAttemptState.QueuedKnownNoCommit);
            ForgetClaimIfCurrent(attempt);
            EnqueueAdmissionCompletion(new RemoteAdmissionCompletion(attempt, attempt,
                new RemoteProgressAdmissionResult("Canceled", AttemptState: RemoteAdmissionAttemptState.QueuedKnownNoCommit), permit));
            ReleaseAdmissionWorkerLease(attempt);
        }
        catch
        {
            RecordCompletion(attempt, attempt, RemoteAdmissionAttemptState.TerminalUnknown);
            EnqueueAdmissionCompletion(new RemoteAdmissionCompletion(attempt, attempt,
                new RemoteProgressAdmissionResult("Unavailable", AttemptState: RemoteAdmissionAttemptState.TerminalUnknown), permit));
            ReleaseAdmissionWorkerLease(attempt);
        }
    }

    private async Task CollectAdmissionAsync(RemoteAdmissionAttempt attempt, RemoteAdmissionAttempt? replay, CompletionPermit permit, CancellationToken cancellationToken)
    {
        try
        {
            RemoteProgressAdmissionResult result;
            if (replay is RemoteAdmissionAttempt frozen)
            {
                result = await _coordinator.AdmitAsync(frozen.Request, cancellationToken,
                    () => MarkAttemptState(attempt, RemoteAdmissionAttemptState.TransportStarted)).ConfigureAwait(false);
                if (result.IsAdmitted && !SameRequest(frozen, attempt))
                {
                    result = await _coordinator.AdmitAsync(attempt.Request, cancellationToken,
                        () => MarkAttemptState(attempt, RemoteAdmissionAttemptState.TransportStarted)).ConfigureAwait(false);
                }
                else if (!SameRequest(frozen, attempt))
                {
                    // The frozen replay is the unresolved transmission. Its result is authoritative until it is
                    // known; do not send a newer owner fence in parallel with it.
                    RecordCompletion(attempt, frozen, result.AttemptState);
                    EnqueueAdmissionCompletion(new RemoteAdmissionCompletion(attempt, frozen, result, permit));
                    return;
                }
            }
            else
            {
                result = await _coordinator.AdmitAsync(attempt.Request, cancellationToken,
                    () => MarkAttemptState(attempt, RemoteAdmissionAttemptState.TransportStarted)).ConfigureAwait(false);
            }
            RecordCompletion(attempt, attempt, result.AttemptState);
            if (result.AttemptState == RemoteAdmissionAttemptState.QueuedKnownNoCommit ||
                (result.AttemptState == RemoteAdmissionAttemptState.TerminalKnown && !result.IsAdmitted))
                ForgetClaimIfCurrent(attempt);
            EnqueueAdmissionCompletion(new RemoteAdmissionCompletion(attempt, attempt, result, permit));
        }
        catch
        {
            RecordCompletion(attempt, attempt, RemoteAdmissionAttemptState.TerminalUnknown);
            EnqueueAdmissionCompletion(new RemoteAdmissionCompletion(attempt, attempt,
                new RemoteProgressAdmissionResult("Unavailable", AttemptState: RemoteAdmissionAttemptState.TerminalUnknown), permit));
        }
        finally
        {
            ReleaseAdmissionWorkerLease(attempt);
        }
    }

    private async Task CollectRefreshAsync(RemoteProgressConsumer consumer, long requiredRevision, CompletionPermit permit, IDisposable refreshLease,
        CancellationToken cancellationToken, RemoteRefreshTarget? target, IRemoteRefreshContext? context = null)
    {
        bool handedOff = false;
        RemoteRefreshApply? apply = null;
        try
        {
            Task<string> Refresh(Func<PlayerSnapshot, CancellationToken, Task<object?>> stage) => refreshLease switch
            {
                RemoteProgressCoordinator.GatherProjectionRefreshLease gather => _coordinator.RefreshStagedAsync(consumer, requiredRevision, stage, gather, cancellationToken),
                RemoteProgressCoordinator.EventProjectionRefreshLease zoneEvent => _coordinator.RefreshStagedAsync(consumer, requiredRevision, stage, zoneEvent, cancellationToken),
                RemoteProgressCoordinator.RecoveredGatherProjectionRefreshLease recoveredGather => _coordinator.RefreshStagedAsync(consumer,requiredRevision,stage,recoveredGather,cancellationToken),
                RemoteProgressCoordinator.RefreshReservationLease => _coordinator.RefreshStagedAsync(consumer, requiredRevision, stage, cancellationToken),
                _ => Task.FromResult("Busy")
            };
            string outcome = await Refresh(async (snapshot, ct) =>
            {
                apply = new RemoteRefreshApply(consumer, snapshot, requiredRevision, target, context);
                EnqueueRefreshApply(apply);
                return await apply.WaitForStageAsync(ct).ConfigureAwait(false) ? apply : null;
            }).ConfigureAwait(false);
            if (outcome == "Ok" && apply is not null && !_coordinator.TryAttachRefreshCommit(apply)) outcome = "Unavailable";
            // The same permit spans stage, Ack, and the final publish callback. It is released only when that
            // main-loop completion is disposed, so both queued stages and queued finals remain bounded.
            EnqueueRefreshCompletion(new RemoteRefreshCompletion(consumer, outcome, permit, target, refreshLease, apply, context));
            handedOff = true;
        }
        catch
        {
            EnqueueRefreshCompletion(new RemoteRefreshCompletion(consumer, "Unavailable", permit, target, refreshLease, apply, context));
            handedOff = true;
        }
        finally { if (!handedOff) refreshLease.Dispose(); }
    }

    private bool HasCurrentConsumer(RemoteProgressConsumer consumer)
    {
        lock (_gate) return _cacheByUser.TryGetValue(consumer.UserId, out RemotePlayerCache? cache) && cache.Consumer == consumer;
    }

    private void MarkAttemptState(RemoteAdmissionAttempt attempt, RemoteAdmissionAttemptState state)
    {
        lock (_gate)
        {
            if (_authEntries.TryGetValue(attempt.AuthSessionId, out AuthEntry? entry) &&
                entry.StableClaim == attempt.ConsumerClaimId && entry.ActiveAttemptId == attempt.AttemptId)
                entry.State = state;
        }
    }

    private void RecordCompletion(RemoteAdmissionAttempt operation, RemoteAdmissionAttempt transmitted, RemoteAdmissionAttemptState state)
    {
        lock (_gate)
        {
            if (!_authEntries.TryGetValue(operation.AuthSessionId, out AuthEntry? entry) ||
                entry.StableClaim != operation.ConsumerClaimId)
                return;

            if (state == RemoteAdmissionAttemptState.TerminalUnknown)
                entry.FrozenUnknownRequest = transmitted;
            if (entry.ActiveAttemptId != operation.AttemptId) return;

            entry.State = state;
            if (state == RemoteAdmissionAttemptState.TerminalKnown)
                entry.FrozenUnknownRequest = null;
        }
    }

    private void ForgetClaimIfCurrent(RemoteAdmissionAttempt attempt)
    {
        lock (_gate)
            if (_authEntries.TryGetValue(attempt.AuthSessionId, out AuthEntry? entry) &&
                entry.StableClaim == attempt.ConsumerClaimId && entry.ActiveAttemptId == attempt.AttemptId &&
                entry.FrozenUnknownRequest is null && entry.WorkerCompletionByAttemptId.Count == 0)
                _authEntries.Remove(attempt.AuthSessionId);
    }

    private bool IsCurrentClaim(RemoteAdmissionAttempt attempt)
    {
        lock (_gate) return attempt.GatewayInstanceId == _gatewayInstanceId && attempt.SessionId == attempt.AuthSessionId &&
            _authEntries.TryGetValue(attempt.AuthSessionId, out AuthEntry? entry) && entry.StableClaim == attempt.ConsumerClaimId;
    }

    private bool IsCurrentAttempt(RemoteAdmissionAttempt attempt)
    {
        lock (_gate) return IsCurrentClaim(attempt) &&
            _authEntries.TryGetValue(attempt.AuthSessionId, out AuthEntry? entry) && entry.ActiveAttemptId == attempt.AttemptId;
    }

    private static bool SameRequest(RemoteAdmissionAttempt left, RemoteAdmissionAttempt right) =>
        left.UserId == right.UserId && left.AuthSessionId == right.AuthSessionId &&
        left.ConsumerClaimId == right.ConsumerClaimId && left.GatewayInstanceId == right.GatewayInstanceId &&
        left.OwnershipFencingToken == right.OwnershipFencingToken && left.CatalogVersion == right.CatalogVersion &&
        left.CatalogFingerprint == right.CatalogFingerprint;

    private bool TryReserveCompletionSlot(out CompletionPermit permit)
    {
        while (true)
        {
            int current = Volatile.Read(ref _inFlight);
            if (Volatile.Read(ref _disposed) != 0 || current >= MaximumMainLoopCompletions) { permit = null!; return false; }
            if (Interlocked.CompareExchange(ref _inFlight, current + 1, current) == current)
            {
                permit = new CompletionPermit(this);
                return true;
            }
        }
    }

    private void ReleaseCompletionSlot() => Interlocked.Decrement(ref _inFlight);

    private void EnqueueAdmissionCompletion(RemoteAdmissionCompletion completion)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _admissionCompletions.Enqueue(completion);
                return;
            }
        }
        completion.Dispose();
    }

    private void EnqueueRefreshApply(RemoteRefreshApply apply)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _refreshApplies.Enqueue(apply);
                TraceRefreshApply(apply, "Enqueue");
                return;
            }
        }
        apply.Complete(false);
    }

    private void EnqueueRefreshCompletion(RemoteRefreshCompletion completion)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _refreshCompletions.Enqueue(completion);
                TraceRefreshCompletion(completion, "Enqueue");
                return;
            }
        }
        completion.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var admissions = new List<RemoteAdmissionCompletion>();
        var applies = new List<RemoteRefreshApply>();
        var refreshes = new List<RemoteRefreshCompletion>();
        lock (_gate)
        {
            while (_admissionCompletions.TryDequeue(out RemoteAdmissionCompletion? admission)) admissions.Add(admission);
            while (_refreshApplies.TryDequeue(out RemoteRefreshApply? apply)) applies.Add(apply);
            while (_refreshCompletions.TryDequeue(out RemoteRefreshCompletion? refresh)) refreshes.Add(refresh);
        }
        foreach (RemoteAdmissionCompletion admission in admissions) admission.Dispose();
        foreach (RemoteRefreshApply apply in applies) apply.Complete(false);
        foreach (RemoteRefreshCompletion refresh in refreshes) refresh.Dispose();
    }

    private void ReleaseAdmissionWorkerLease(RemoteAdmissionAttempt attempt)
    {
        lock (_gate)
            if (_authEntries.TryGetValue(attempt.AuthSessionId, out AuthEntry? entry) &&
                entry.StableClaim == attempt.ConsumerClaimId)
            {
                if (entry.WorkerLeaseCount > 0) entry.WorkerLeaseCount--;
                if (entry.WorkerCompletionByAttemptId.Remove(attempt.AttemptId, out TaskCompletionSource? completion))
                    completion.TrySetResult();
            }
    }

    private void CompleteAdmissionCallback(RemoteAdmissionAttempt attempt, RemoteAdmissionAttempt transmittedAttempt, RemoteProgressAdmissionResult result)
    {
        bool transferred = false;
        lock (_gate)
        {
            if (_authEntries.TryGetValue(attempt.AuthSessionId, out AuthEntry? entry) &&
                entry.StableClaim == attempt.ConsumerClaimId)
            {
                if (entry.CallbackLeaseCount > 0) entry.CallbackLeaseCount--;
                transferred = result.Consumer is RemoteProgressConsumer candidate &&
                    entry.ActiveAttemptId == attempt.AttemptId && entry.ActiveConsumer == candidate;
                if (entry.ActiveAttemptId == attempt.AttemptId && entry.WorkerLeaseCount == 0 &&
                    entry.CallbackLeaseCount == 0 && entry.WorkerCompletionByAttemptId.Count == 0 &&
                    entry.FrozenUnknownRequest is null && entry.ActiveConsumer is null &&
                    entry.State is RemoteAdmissionAttemptState.QueuedKnownNoCommit or RemoteAdmissionAttemptState.TerminalKnown)
                    _authEntries.Remove(attempt.AuthSessionId);
            }
        }

        // Completion disposal owns non-installed definite admissions. Full-tuple retirement means an old
        // completion cannot reclaim a newer generation's coordinator state.
        if (!transferred && result.AttemptState == RemoteAdmissionAttemptState.TerminalKnown)
            _coordinator.RetireKnownAdmission(RemoteAdmissionKey.From(transmittedAttempt.Request), result.Consumer);
    }
    private static bool Matches(RemoteAdmissionAttempt attempt, RemoteProgressConsumer consumer) =>
        consumer.UserId == attempt.UserId && consumer.AuthSessionId == attempt.AuthSessionId &&
        consumer.ConsumerClaimId == attempt.ConsumerClaimId && consumer.GatewayInstanceId == attempt.GatewayInstanceId &&
        consumer.RoutingOwnerFencingToken == attempt.OwnershipFencingToken && consumer.SessionEpoch > 0 && consumer.ConsumerEpoch > 0;

    private static bool CompleteSnapshot(PlayerSnapshot snapshot, string userId, int catalogVersion, string fingerprint) =>
        snapshot.UserId == userId && snapshot.ProgressRevision >= 0 && snapshot.CatalogVersion == catalogVersion &&
        snapshot.CatalogFingerprint == fingerprint && snapshot.Status is not null && snapshot.Inventory is not null &&
        snapshot.Equipment is not null && snapshot.DiscoveredItems is not null && snapshot.Quests is not null &&
        snapshot.LearnedSkillIds is not null && snapshot.SkillLoadout is not null && snapshot.EnemyKills is not null;

    private static bool Canonical(string value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static PlayerSnapshot Clone(PlayerSnapshot snapshot) => JsonSerializer.Deserialize<PlayerSnapshot>(JsonSerializer.Serialize(snapshot))!;
}

/// <summary>
/// Main-loop integration for remote admission. It owns only main-thread GatewaySession references; worker requests
/// remain in <see cref="RemoteGatewayAdmissionBridge"/> and carry immutable strings and fences.
/// </summary>
internal sealed class RemoteGatewayLifecycle
{
    private const int MaximumPendingAdmissions = 32;

    private sealed record Pending(RemoteAdmissionAttempt Attempt, GatewaySession Session, long Generation, CancellationTokenSource Cancellation);

    private readonly GatewayComposition _composition;
    private readonly RemoteGatewayAdmissionBridge _bridge;
    private readonly TimeSpan _ownershipLease;
    private readonly ISessionOwnershipStore _owners;
    private readonly IPlayerPresenceStore _presence;
    private readonly ISessionDirectory _sessions;
    private readonly List<Pending> _pending = [];
    private readonly HashSet<RemoteProgressConsumer> _refreshing = [];
    private long _nextAttemptGeneration;

    internal RemoteGatewayLifecycle(GatewayComposition composition, RemoteGatewayAdmissionBridge bridge,
        ISessionOwnershipStore? owners = null, IPlayerPresenceStore? presence = null, ISessionDirectory? sessions = null,
        TimeSpan? ownershipLease = null)
    {
        _composition = composition ?? throw new ArgumentNullException(nameof(composition));
        _ownershipLease = ownershipLease ?? GatewaySessionLease.AdmissionLease(GatewaySessionLease.DefaultDuration);
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _owners = owners ?? composition.SessionOwners;
        _presence = presence ?? composition.PlayerPresence;
        _sessions = sessions ?? composition.Sessions;
    }

    /// <summary>Begins ownership then Register. Presence, session indexing, and zone selection stay untouched here.</summary>
    internal bool TryBeginHello(GatewaySession session, RemoteProgressAuthMetadata auth, int catalogVersion, string catalogFingerprint)
    {
        if (session is null || session.SessionId != auth.AuthSessionId || session.UserId != auth.UserId ||
            session.OwnershipFencingToken != 0 || _pending.Count >= MaximumPendingAdmissions)
            return false;

        DateTime now = DateTime.UtcNow;
        SessionOwnership ownership;
        try { if (!_owners.TryAcquire(session.SessionId, _composition.Identity.Id, -1, now, _ownershipLease, out ownership)) return false; }
        catch { return false; }
        session.OwnershipFencingToken = ownership.FencingToken;
        if (!_bridge.TryCreateAdmissionAttempt(auth, ownership.FencingToken, catalogVersion, catalogFingerprint, out RemoteAdmissionAttempt? attempt))
        {
            Release(session);
            return false;
        }

        var cancellation = new CancellationTokenSource();
        if (!_bridge.TryBeginAdmission(attempt!, cancellation.Token))
        {
            cancellation.Dispose();
            _bridge.AbandonUnstartedAdmission(attempt!);
            Release(session);
            return false;
        }
        long generation = checked(++_nextAttemptGeneration);
        session.RemoteAttemptGeneration = generation;
        _pending.Add(new Pending(attempt!, session, generation, cancellation));
        return true;
    }

    /// <summary>Completes bounded worker results on the main loop. Success ordering is cache, presence, index, then zone callback.</summary>
    internal void DrainAdmissions(Func<GatewaySession, PlayerSnapshot, bool> project, Action<GatewaySession> beginZoneJoin,
        Action<GatewaySession, string> reject)
    {
        while (_bridge.TryDequeueAdmission(out RemoteAdmissionCompletion? completion))
        {
            try
            {
                Pending? pending = _pending.FirstOrDefault(x => ReferenceEquals(x.Attempt, completion!.Attempt));
                if (pending is null || pending.Generation != pending.Session.RemoteAttemptGeneration) continue;
                _pending.Remove(pending);
                pending.Cancellation.Dispose();

                GatewaySession session = pending.Session;
                try
                {
                    var ownerLookup = _owners.Lookup(session.SessionId, _composition.Identity.Id, DateTime.UtcNow);
                    var rs = completion!.Result;
                    Console.WriteLine($"[DBG-ADMIT] user={session.UserId} outcome={rs.Outcome} admitted={rs.IsAdmitted} owner={ownerLookup.Status} ownerTok={ownerLookup.Ownership.FencingToken} sessTok={session.OwnershipFencingToken} attemptCat={completion.Attempt.CatalogVersion}/{completion.Attempt.CatalogFingerprint} snapCat={(rs.Snapshot as PlayerSnapshot)?.CatalogVersion}/{(rs.Snapshot as PlayerSnapshot)?.CatalogFingerprint} snapUser={(rs.Snapshot as PlayerSnapshot)?.UserId} snapNull={rs.Snapshot is null}");
                    if (ownerLookup is not { Status: SessionOwnershipStatus.OwnedBySelf, Ownership.FencingToken: var token } ||
                        token != session.OwnershipFencingToken || !_bridge.TryInstallAdmission(completion!, out RemoteProgressConsumer consumer))
                    {
                        Console.WriteLine("[DBG-ADMIT] branch=owner/install");
                        ForgetIfTerminal(completion!.Result.Outcome, session);
                        Release(session);
                        reject(session, "ProgressUnavailable");
                        continue;
                    }

                    if (!_bridge.TryGetSnapshot(consumer, out PlayerSnapshot? snapshot) || snapshot is null)
                    {
                        Console.WriteLine("[DBG-ADMIT] branch=snapshot");
                        ForgetIfTerminal(completion!.Result.Outcome, session);
                        Release(session);
                        reject(session, "ProgressUnavailable");
                        continue;
                    }

                    // The admission is externally visible only after its complete state bundle has committed.
                    // Do not put the snapshot in either session-facing state or presence routing before then.
                    bool projected;
                    try { projected = project(session, snapshot); }
                    catch (Exception pex) { Console.WriteLine($"[DBG-ADMIT] project threw {pex.GetType().Name}: {pex.Message}"); projected = false; }
                    if (!projected)
                    {
                        Console.WriteLine("[DBG-ADMIT] branch=project");
                        ForgetIfTerminal(completion!.Result.Outcome, session, consumer);
                        Release(session);
                        reject(session, "ProgressUnavailable");
                        continue;
                    }

                    session.RemoteProgressConsumer = consumer;
                    session.RemoteRecoveryPlacementHint = completion!.Result.RecoveryPlacementHint;
                    session.RemoteProgressSnapshot = snapshot;
                    session.RemoteCommandEpoch = completion!.Result.CommandEpoch;
                    session.RemoteNextSequence = completion.Result.NextSequence;
                    PlayerPresence presence = new(
                        session.UserId, session.SessionId, _composition.Identity.Id, session.OwnershipFencingToken,
                        string.Empty, string.Empty, 0, 0, 0, 0, CharacterClass.Adventurer, DateTime.UtcNow + _ownershipLease);
                    if (!_presence.TryUpsert(presence, DateTime.UtcNow, _ownershipLease))
                    {
                        ForgetIfTerminal(completion!.Result.Outcome, session);
                        Release(session);
                        reject(session, "UserAlreadyConnected");
                        continue;
                    }

                    _sessions.Register(session);
                    beginZoneJoin(session);
                }
                catch (Exception cex)
                {
                    Console.WriteLine($"[DBG-ADMIT] branch=catch {cex.GetType().Name}: {cex.Message}\n{cex.StackTrace}");
                    ForgetIfTerminal(completion!.Result.Outcome, session);
                    Release(session);
                    reject(session, "ProgressUnavailable");
                }
            }
            finally
            {
                completion!.Dispose();
            }
        }
    }

    // Unit callers which exercise ownership and bridge retirement without a client projection retain the
    // historical convenience overload. The production path always supplies its fail-closed projection.
    internal void DrainAdmissions(Action<GatewaySession> beginZoneJoin, Action<GatewaySession, string> reject) =>
        DrainAdmissions((_, _) => true, beginZoneJoin, reject);

    /// <summary>
    /// C2 initial admission variant. It installs only the immutable remote consumer/cache, then starts zone
    /// selection. Projection, presence, indexing, linking, and Client acceptance remain prohibited until the
    /// Zone outbox ready tuple has returned through the Gateway main loop.
    /// </summary>
    internal void DrainAdmissionsForOutbox(Action<GatewaySession> beginZoneJoin, Action<GatewaySession, string> reject)
    {
        while (_bridge.TryDequeueAdmission(out RemoteAdmissionCompletion? completion))
        {
            try
            {
                Pending? pending = _pending.FirstOrDefault(x => ReferenceEquals(x.Attempt, completion!.Attempt));
                if (pending is null || pending.Generation != pending.Session.RemoteAttemptGeneration) continue;
                _pending.Remove(pending); pending.Cancellation.Dispose();
                GatewaySession session = pending.Session;
                try
                {
                    var ownerLookup = _owners.Lookup(session.SessionId, _composition.Identity.Id, DateTime.UtcNow);
                    var rs = completion!.Result;
                    var snap = rs.Snapshot as PlayerSnapshot;
                    Console.WriteLine($"[DBG-ADMIT-OUTBOX] user={session.UserId} outcome={rs.Outcome} admitted={rs.IsAdmitted} owner={ownerLookup.Status} ownerTok={ownerLookup.Ownership.FencingToken} sessTok={session.OwnershipFencingToken} attemptCat={completion.Attempt.CatalogVersion}/{completion.Attempt.CatalogFingerprint} snapCat={snap?.CatalogVersion}/{snap?.CatalogFingerprint} snapUser={snap?.UserId} snapNull={snap is null} consumerNull={rs.Consumer is null}");
                    bool ownerOk = ownerLookup is { Status: SessionOwnershipStatus.OwnedBySelf, Ownership.FencingToken: var token0 } && token0 == session.OwnershipFencingToken;
                    RemoteProgressConsumer consumer = default;
                    bool installOk = ownerOk && _bridge.TryInstallAdmission(completion!, out consumer);
                    PlayerSnapshot? snapshot = null;
                    bool snapOk = installOk && _bridge.TryGetSnapshot(consumer, out snapshot) && snapshot is not null;
                    Console.WriteLine($"[DBG-ADMIT-OUTBOX] ownerOk={ownerOk} installOk={installOk} snapOk={snapOk}");
                    if (!snapOk)
                    {
                        ForgetIfTerminal(completion!.Result.Outcome, session); Release(session); reject(session, AdmissionFailureReason(completion.Result.Outcome)); continue;
                    }
                    session.RemoteProgressConsumer = consumer;
                    session.RemoteRecoveryPlacementHint = completion!.Result.RecoveryPlacementHint;
                    session.RemoteProgressSnapshot = snapshot;
                    session.RemoteCommandEpoch = completion!.Result.CommandEpoch;
                    session.RemoteNextSequence = completion.Result.NextSequence;
                    beginZoneJoin(session);
                }
                catch (Exception cex)
                {
                    Console.WriteLine($"[DBG-ADMIT-OUTBOX] catch {cex.GetType().Name}: {cex.Message}\n{cex.StackTrace}");
                    ForgetIfTerminal(completion!.Result.Outcome, session); Release(session); reject(session, AdmissionFailureReason(completion.Result.Outcome));
                }
            }
            finally { completion!.Dispose(); }
        }
    }

    private static string AdmissionFailureReason(string outcome) =>
        string.Equals(outcome, "PlacementDrainRequired", StringComparison.Ordinal)
            ? "RecoveryRequired"
            : "ProgressUnavailable";

    /// <summary>Stages an immutable projection before the worker may Ack. This sends no packet and changes no cache.</summary>
    internal void DrainRefreshes(Func<GatewaySession, PlayerSnapshot, object?> stage)
    {
        while (_bridge.TryDequeueRefreshApply(out RemoteRefreshApply? apply))
        {
            try
            {
                RemoteRefreshTarget? target = apply!.Target;
                if (target is null || !IsCurrentRefreshTarget(target,apply.Context) || apply.Context?.IsCurrent == false || target.Session.RemoteProgressSnapshot is not PlayerSnapshot source)
                {
                    apply.Complete(false);
                    continue;
                }
                GatewaySession session = target.Session;
                _bridge.TryStageRefresh(apply, source, source.ProgressRevision, session.RemoteBatchSequence, snapshot =>
                {
                    if (!IsCurrentRefreshTarget(target,apply.Context) || apply.Context?.IsCurrent == false || !ReferenceEquals(session.RemoteProgressSnapshot, source)) return null;
                    return stage(session, snapshot);
                }, () => IsCurrentRefreshTarget(target,apply.Context) && apply.Context?.IsCurrent != false && ReferenceEquals(session.RemoteProgressSnapshot, source));
            }
            catch { apply!.Complete(false); }
        }
    }

    /// <summary>Starts at most one invalidation cycle for a consumer until its Ack/final callback finishes.</summary>
    internal bool TryBeginRefresh(GatewaySession session)
    {
        if (session.RemoteProgressConsumer is not RemoteProgressConsumer consumer ||
            session.RemoteProgressSnapshot is not PlayerSnapshot snapshot || session.RemoteBatchSequenceExhaustion != RemoteBatchSequenceExhaustionState.None ||
            session.RemoteBatchSequence == long.MaxValue || !_refreshing.Add(consumer))
            return false;
        var target = new RemoteRefreshTarget(session, session.ClientPeer, session.RemoteAttemptGeneration,
            session.OwnershipFencingToken, consumer);
        if (!IsCurrentRefreshTarget(target))
        {
            _refreshing.Remove(consumer);
            return false;
        }
        if (_bridge.TryBeginRefresh(target, snapshot.ProgressRevision, CancellationToken.None)) return true;
        _refreshing.Remove(consumer);
        return false;
    }

    internal bool TryAdvanceCommandCache(GatewaySession session, PlayerSnapshot snapshot) =>
        session.RemoteProgressConsumer is RemoteProgressConsumer consumer && _bridge.TryAdvanceCommandCache(consumer, snapshot);

    internal bool TryBeginGatherRefresh(GatewaySession session, RemoteProgressCoordinator.GatherProjectionRefreshLease reservation,
        IRemoteRefreshContext context, long requiredRevision)
        => TryBeginAuthorizedRefresh(session, context, target => _bridge.TryBeginGatherRefresh(target, requiredRevision, reservation, context, CancellationToken.None));

    internal bool TryBeginEventRefresh(GatewaySession session, IRemoteRefreshContext context, long requiredRevision)
        => TryBeginAuthorizedRefresh(session, context, target => _bridge.TryBeginEventRefresh(target, requiredRevision, context, CancellationToken.None));

    internal bool TryBeginRecoveredGatherRefresh(GatewaySession session,RemoteProgressCoordinator.RecoveredGatherProjectionRefreshLease reservation,
        IRemoteRefreshContext context,long requiredRevision)=>TryBeginAuthorizedRefresh(session,context,
        target=>_bridge.TryBeginRecoveredGatherRefresh(target,requiredRevision,reservation,context,CancellationToken.None));

    private bool TryBeginAuthorizedRefresh(GatewaySession session, IRemoteRefreshContext context, Func<RemoteRefreshTarget, bool> begin)
    {
        if (session.RemoteProgressConsumer is not RemoteProgressConsumer consumer || session.RemoteProgressSnapshot is null ||
            session.RemoteBatchSequenceExhaustion != RemoteBatchSequenceExhaustionState.None || session.RemoteBatchSequence == long.MaxValue ||
            !context.IsCurrent || !_refreshing.Add(consumer)) return false;
        var target = new RemoteRefreshTarget(session, session.ClientPeer, session.RemoteAttemptGeneration,
            session.OwnershipFencingToken, consumer);
        if (!IsCurrentRefreshTarget(target,context) || !begin(target))
        {
            _refreshing.Remove(consumer);
            return false;
        }
        return true;
    }

    internal void DrainRefreshCompletions(Action<GatewaySession, string> failClosed, Action<GatewaySession>? retireExhausted = null)
        => DrainRefreshCompletions(failClosed, (_, _, _) => true, retireExhausted);

    internal void DrainRefreshCompletions(Action<GatewaySession, string> failClosed,
        Func<GatewaySession, PlayerSnapshot, object, bool> publish, Action<GatewaySession>? retireExhausted = null)
    {
        while (_bridge.TryDequeueRefreshCompletion(out RemoteRefreshCompletion? completion))
        {
            try
            {
                RemoteRefreshCompletion currentCompletion = completion!;
                RemoteGatewayAdmissionBridge.TraceRefreshCompletion(currentCompletion, "Dequeue");
                _refreshing.Remove(currentCompletion.Consumer);
                RemoteRefreshTarget? target = currentCompletion.Target;
                if (target is null || target.Consumer != currentCompletion.Consumer || !IsCurrentRefreshTarget(target,currentCompletion.Context))
                {
                    currentCompletion.Context?.OnTargetLost();
                    continue;
                }
                GatewaySession session = target.Session;
                if (currentCompletion.Outcome != "Ok")
                {
                    if (currentCompletion.Context?.FailTargetWhenCompletionFails != false) failClosed(session, currentCompletion.Outcome);
                    continue;
                }
                RemoteRefreshApply? apply = currentCompletion.Apply;
                if (apply is null) continue;
                if (apply.StagedArtifact is null || !IsCurrentRefreshApply(target, apply))
                {
                    failClosed(session, "Unavailable");
                    continue;
                }
                bool published = _bridge.TryFinalizeRefresh(apply, (snapshot, artifact) =>
                {
                    if (!IsCurrentRefreshApply(target, apply)) return false;
                    return publish(session, snapshot, artifact);
                }, () => IsCurrentRefreshTargetAndSource(target, apply));
                if (!published || !IsCurrentRefreshTargetAndSource(target, apply))
                {
                    failClosed(session, "Unavailable");
                    continue;
                }
                session.RemoteProgressSnapshot = apply.Snapshot;
                if (currentCompletion.Context is not null && !currentCompletion.Context.TryCompleteAfterProjection(session))
                {
                    if (currentCompletion.Context.FailTargetWhenCompletionFails) failClosed(session, "Unavailable");
                    continue;
                }
                if (session.RemoteBatchSequenceExhaustion == RemoteBatchSequenceExhaustionState.AwaitingInvalidationAck &&
                    session.OwnershipFencingToken == currentCompletion.Consumer.RoutingOwnerFencingToken)
                    retireExhausted?.Invoke(session);
            }
            finally { completion!.Dispose(); }
        }
    }

    private bool IsCurrentRefreshApply(RemoteRefreshTarget target, RemoteRefreshApply apply)
        => IsCurrentRefreshTargetAndSource(target, apply) && target.Session.RemoteBatchSequence == apply.BaselineBatchSequence;

    private bool IsCurrentRefreshTargetAndSource(RemoteRefreshTarget target, RemoteRefreshApply apply)
        => IsCurrentRefreshTarget(target,apply.Context) && ReferenceEquals(target.Session.RemoteProgressSnapshot, apply.SourceIdentity) &&
           target.Session.RemoteProgressSnapshot?.ProgressRevision == apply.SourceRevision && apply.Target == target &&
           apply.Consumer == target.Consumer && apply.Context?.IsCurrent != false;

    private bool IsCurrentRefreshTarget(RemoteRefreshTarget target)
        => IsCurrentRefreshTarget(target,null);

    private bool IsCurrentRefreshTarget(RemoteRefreshTarget target,IRemoteRefreshContext? context)
        => ReferenceEquals(target.Session.ClientPeer, target.Peer) &&
            target.Session.RemoteAttemptGeneration == target.AttemptGeneration &&
            target.Session.OwnershipFencingToken == target.OwnershipFencingToken &&
            target.Session.RemoteProgressConsumer is RemoteProgressConsumer current && current == target.Consumer &&
            (_sessions.TryGetSession(target.Session.SessionId,out GatewaySession? indexed)&&ReferenceEquals(indexed,target.Session)||
             context is IRemoteUnindexedRecoveryRefreshContext recovery&&recovery.MatchesRecoveryTarget(target.Session,target.Consumer));

    /// <summary>Disconnect keeps the stable claim in the bridge but prevents a late completion from touching this session.</summary>
    internal void CancelPeer(NetPeer peer)
    {
        foreach (Pending pending in _pending.Where(x => ReferenceEquals(x.Session.ClientPeer, peer)).ToArray())
        {
            _pending.Remove(pending);
            pending.Cancellation.Cancel();
            pending.Cancellation.Dispose();
            Release(pending.Session);
        }
    }

    internal void Disconnect(GatewaySession session)
    {
        CancelSession(session);
        _sessions.TryUnregister(session.SessionId, session);
        if (session.RemoteProgressConsumer is RemoteProgressConsumer consumer)
        {
            _refreshing.Remove(consumer);
            _bridge.ForgetTerminal(session.SessionId, consumer);
        }
        Release(session);
    }

    /// <summary>
    /// Stops every admission which is not yet in the session directory.  Host teardown calls this before the
    /// runtime is disposed so Redis ownership is released even when Register is still awaiting HTTP.
    /// </summary>
    internal void Shutdown()
    {
        foreach (Pending pending in _pending.ToArray())
        {
            _pending.Remove(pending);
            pending.Cancellation.Cancel();
            pending.Cancellation.Dispose();
            Release(pending.Session);
        }
    }

    /// <summary>遅延 admission のみを止め、bridge claim と ownership release は呼び出し側の cleanup 順序まで保留する。</summary>
    internal void CancelSession(GatewaySession session)
    {
        foreach (Pending pending in _pending.Where(x => ReferenceEquals(x.Session, session)).ToArray())
        {
            _pending.Remove(pending);
            pending.Cancellation.Cancel();
            pending.Cancellation.Dispose();
        }
    }

    /// <summary>
    /// A signed auth-session is a single local generation even when it reconnects through another UDP peer.
    /// Cancel every older pending generation before the caller acquires the new owner fence.  The bridge keeps an
    /// unknown claim itself, so this only releases the old session ownership and never turns an Unknown request
    /// into a new claim.
    /// </summary>
    internal void CancelAuthSession(string authSessionId, GatewaySession? except = null)
    {
        foreach (Pending pending in _pending.Where(x => x.Session.SessionId == authSessionId && !ReferenceEquals(x.Session, except)).ToArray())
        {
            _pending.Remove(pending);
            pending.Cancellation.Cancel();
            pending.Cancellation.Dispose();
            Release(pending.Session);
        }
    }

    private void ForgetIfTerminal(string outcome, GatewaySession session, RemoteProgressConsumer? consumer = null)
    {
        // A transport ambiguity must retain its exact claim. All definite terminal outcomes can release it.
        if (!string.Equals(outcome, "Unavailable", StringComparison.Ordinal) && !string.Equals(outcome, "Canceled", StringComparison.Ordinal))
            _bridge.ForgetTerminal(session.SessionId, consumer ?? session.RemoteProgressConsumer);
    }

    private void Release(GatewaySession session)
    {
        if (session.OwnershipFencingToken == 0) return;
        try { _presence.TryRemove(session.UserId, session.SessionId, _composition.Identity.Id, session.OwnershipFencingToken); } catch { }
        try { _owners.TryRelease(session.SessionId, _composition.Identity.Id, session.OwnershipFencingToken); } catch { }
        session.OwnershipFencingToken = 0;
        session.RemoteProgressConsumer = null;
        session.RemoteProgressSnapshot = null;
        session.RemoteCommandEpoch = 0;
        session.RemoteNextSequence = 0;
        session.RemoteBatchSequence = 0;
        session.RemoteBatchSequenceExhaustion = RemoteBatchSequenceExhaustionState.None;
    }
}

/// <summary>Composition-owned HTTP client plus the remote coordinator and its main-loop bridge.</summary>
internal sealed class RemoteProgressRuntime : IDisposable
{
    private readonly NormalProgressClient _client;

    private RemoteProgressRuntime(NormalProgressClient client, RemoteGatewayAdmissionBridge admissions, RemoteProgressCommandBridge commands, RemoteZonePlacementAdmissionBridge placements, GatewayTransferPlacementCoordinator transferPlacements, GatewayGatherPermitCoordinator? gatherPermits)
    {
        _client = client;
        Admissions = admissions;
        Commands = commands;
        Placements = placements;
        TransferPlacements = transferPlacements;
        GatherPermits = gatherPermits;
    }

    internal RemoteGatewayAdmissionBridge Admissions { get; }
    internal NormalProgressClient ProgressClient => _client;
    internal RemoteProgressCommandBridge Commands { get; }
    internal RemoteZonePlacementAdmissionBridge Placements { get; }
    internal GatewayTransferPlacementCoordinator TransferPlacements { get; }
    internal GatewayGatherPermitCoordinator? GatherPermits { get; }

    internal static RemoteProgressRuntime Create(
        GatewaySecurityOptions security,
        GatewayComposition composition,
        HttpMessageHandler? handler = null,
        RemoteProgressCoordinatorOptions? coordinatorOptions = null,
        int bridgeMaximumTrackedUsers = 32768, int zoneOutboxMaximumActivePlacements = 0, int gatewayMaximumRegisteredZones = 0,
        IGatewayGatherPermitControlSink? gatherControlSink = null,
        NormalProgressClientTimeouts? clientTimeouts = null)
    {
        if (security is null || composition is null || security.ProgressMode != GatewayProgressMode.Remote ||
            security.ProgressServiceAddress is null || string.IsNullOrWhiteSpace(security.ProgressServiceSecret) ||
            composition.RealtimeStoreKind != RealtimeStoreKind.Redis)
            throw new InvalidOperationException("Remote progress requires validated Redis ownership and Progress credentials.");

        var client = new NormalProgressClient(security.ProgressServiceAddress, security.ProgressServiceSecret, handler,
            queueTimeout: clientTimeouts?.QueueTimeout, requestTimeout: clientTimeouts?.RequestTimeout);
        var coordinator = new RemoteProgressCoordinator(new NormalProgressTransport(client), coordinatorOptions);
        // 実際に使う期限を起動時に出す。環境変数の設定が効いているかを、ログで確かめられるようにする。
        Console.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Gateway progress timeouts: clientQueue={client.QueueTimeout.TotalSeconds:0}s clientRequest={client.RequestTimeout.TotalSeconds:0}s " +
            $"coordinatorQueue={(coordinatorOptions ?? new RemoteProgressCoordinatorOptions()).EffectiveQueueTimeout.TotalSeconds:0}s"));
        GatewayGatherPermitCoordinator? gatherPermits = null;
        if (zoneOutboxMaximumActivePlacements > 0 && gatewayMaximumRegisteredZones > 0 && gatherControlSink is not null)
            gatherPermits = new GatewayGatherPermitCoordinator(new GatewayGatherPermitProgressTransport(client), gatherControlSink, coordinator,
                new GatewayGatherPermitCoordinatorOptions(zoneOutboxMaximumActivePlacements, gatewayMaximumRegisteredZones));
        if (!ZoneTransferHandoffSecret.TryDecode(security.ZoneTransferHandoffSecret, out byte[] handoffKey))
            throw new InvalidOperationException("Remote progress requires the transfer handoff credential.");
        var placementTransport = new NormalZonePlacementTransport(client);
        return new RemoteProgressRuntime(client, new RemoteGatewayAdmissionBridge(coordinator, composition.Identity.Id, bridgeMaximumTrackedUsers), new RemoteProgressCommandBridge(coordinator), new RemoteZonePlacementAdmissionBridge(placementTransport), new GatewayTransferPlacementCoordinator(placementTransport, handoffKey, Math.Max(1, zoneOutboxMaximumActivePlacements), Math.Max(1, gatewayMaximumRegisteredZones)), gatherPermits);
    }

    public void Dispose()
    {
        Commands.Dispose();
        GatherPermits?.Dispose();
        Placements.Dispose();
        TransferPlacements.Dispose();
        Admissions.Dispose();
        _client.Dispose();
    }
}
