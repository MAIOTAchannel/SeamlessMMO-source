using System.Diagnostics;
using Seamless.Gameplay;
using Seamless.Progression;

namespace GatewayServer;

/// <summary>Only the immutable HTTP boundary needed by the permit state machine.</summary>
internal interface IGatewayGatherPermitProgressTransport
{
    bool TryPrepareFrozen(NormalProgressCommandEnvelope request, out FrozenNormalProgressRequest? frozen);
    Task<NormalProgressResponse> ExecuteFrozenAsync(FrozenNormalProgressRequest frozen, CancellationToken cancellationToken);
    Task<NormalProgressRecordedQueryResponse> ReplayRecordedAsync(NormalProgressRecordedQueryRequest request, CancellationToken cancellationToken);
}

internal sealed class GatewayGatherPermitProgressTransport(NormalProgressClient client) : IGatewayGatherPermitProgressTransport
{
    public bool TryPrepareFrozen(NormalProgressCommandEnvelope request, out FrozenNormalProgressRequest? frozen) => client.TryPrepareFrozen(request, out frozen);
    public Task<NormalProgressResponse> ExecuteFrozenAsync(FrozenNormalProgressRequest frozen, CancellationToken cancellationToken) => client.ExecuteFrozenAsync(frozen, cancellationToken);
    public Task<NormalProgressRecordedQueryResponse> ReplayRecordedAsync(NormalProgressRecordedQueryRequest request, CancellationToken cancellationToken) => client.ReplayRecordedAsync(request, cancellationToken);
}

/// <summary>The Gateway host supplies only current-peer checked control sends; this state owns no peer history.</summary>
internal interface IGatewayGatherPermitControlSink
{
    bool TrySendRequest(ZoneGatherPermitRequest2Packet packet, GatewayZoneEventRuntime.ActiveAdmissionSnapshot current);
    bool TrySendRelease(ZoneGatherPermitRelease2Packet packet, GatewayZoneEventRuntime.ActiveAdmissionSnapshot current);
}

internal sealed record GatewayGatherPermitCoordinatorOptions(int MaximumActivePlacements, int MaximumRegisteredZones)
{
    internal int MaximumPermits => checked(MaximumActivePlacements * MaximumRegisteredZones);
    internal void Validate()
    {
        if (MaximumActivePlacements <= 0 || MaximumRegisteredZones <= 0) throw new ArgumentOutOfRangeException(nameof(MaximumActivePlacements));
        _ = checked(MaximumActivePlacements * MaximumRegisteredZones);
    }
}

internal enum GatewayGatherPermitBeginResult { Started, Coalesced, Rejected, RefreshBusy }
internal enum GatewayGatherPermitPhase { AwaitingGrant, Executing, AwaitingRetry, AwaitingReleaseReceipt, CandidatePendingProjection, RetiredCandidatePendingProjection, ProjectionInFlight }

/// <summary>
/// Bounded Gather gate.  It cannot publish snapshots, terminals, cache mutations, or client packets; Step 5
/// must claim a retained candidate and release the matching coordinator token after its own ACK boundary.
/// </summary>
internal sealed class GatewayGatherPermitCoordinator : IDisposable
{
    internal const int MaximumReliableControlQueue = 64;
    private readonly IGatewayGatherPermitProgressTransport _progress;
    private readonly IGatewayGatherPermitControlSink _control;
    private readonly RemoteProgressCoordinator _normalCoordinator;
    private readonly GatewayGatherPermitCoordinatorOptions _options;
    private readonly Func<long> _timestamp;
    private readonly object _gate = new();
    private readonly Dictionary<string, State> _byUser = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReplacementDrainState> _replacementDrains = new(StringComparer.Ordinal);
    private int _roundRobinCursor;
    private int _disposed;

    private sealed class State
    {
        internal required GatewayZoneEventRuntime.ActiveAdmissionSnapshot Placement;
        internal required RemoteProgressConsumer OriginalConsumer;
        internal required FrozenNormalProgressRequest Frozen;
        internal required NormalProgressCommand Command;
        internal int TransferGeneration;
        internal required string PermitId;
        internal required RemoteProgressCoordinator.GatherFenceLease Fence;
        internal GatewayGatherPermitPhase Phase;
        internal long NextControlTimestamp;
        internal int RetryExponent;
        internal Task<NormalProgressResponse>? Http;
        internal Task<NormalProgressRecordedQueryResponse>? Replay;
        internal RemoteProgressConsumer? ReplayConsumer;
        internal RemoteProgressConsumer? ReplacementConsumer;
        internal bool OwnershipReplayPending;
        internal bool ReleaseAcknowledged;
        internal NormalProgressResponse? Candidate;
        internal string CandidateOutcome = string.Empty;
        internal Guid? ProjectionClaimToken;
        internal RemoteProgressCoordinator.GatherProjectionRefreshLease? ProjectionRefresh;
        internal Guid? RetiredCandidateToken;
        // A retired candidate remains valid only under the drain that retired its source.  A later
        // replacement drain for the same user must never revive this opaque capability.
        internal Guid? RetiredReplacementDrainToken;
    }

    private sealed class ReplacementDrainState
    {
        internal required Guid Token;
        internal required RemoteProgressConsumer Source;
        internal required RemoteProgressCoordinator.ReplacementDrainFenceLease NormalFence;
    }

    /// <summary>Opaque authority for one normal replacement drain.</summary>
    internal sealed class ReplacementDrainLease : IDisposable
    {
        private GatewayGatherPermitCoordinator? _owner;
        private readonly Guid _token;
        internal ReplacementDrainLease(GatewayGatherPermitCoordinator owner, Guid token, RemoteProgressConsumer source)
        { _owner = owner; _token = token; Source = source; }
        internal RemoteProgressConsumer Source { get; }
        internal bool IsDrained => Volatile.Read(ref _owner)?.IsReplacementDrained(this) == true;
        internal bool NotifyReplacementConsumer(RemoteProgressConsumer consumer) =>
            Volatile.Read(ref _owner)?.NotifyReplacementConsumer(this, consumer) == true;
        internal bool Matches(GatewayGatherPermitCoordinator owner, Guid token) => ReferenceEquals(Volatile.Read(ref _owner), owner) && _token == token;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseReplacementDrain(Source.UserId, _token);
    }

    /// <summary>Opaque, one-shot projection claim. Disposing it aborts back to Pending without releasing capacity or the Gather fence.</summary>
    internal sealed class CandidateLease : IDisposable
    {
        private GatewayGatherPermitCoordinator? _owner;
        private readonly Guid _claimToken;
        private readonly string _userId;
        private readonly NormalProgressCommand _command;
        private readonly NormalProgressResponse? _response;
        private readonly ZoneAdmissionCommitted2Packet _placement;
        internal CandidateLease(GatewayGatherPermitCoordinator owner, Guid claimToken, string permitId, RemoteProgressConsumer originalConsumer,
            RemoteProgressConsumer currentConsumer, GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement, NormalProgressCommand command, string commandInputHash,
            string outcome, NormalProgressResponse? response, bool retiredSource = false, Guid? retiredCandidateToken = null,
            Guid? retiredReplacementDrainToken = null)
        {
            _owner = owner; _claimToken = claimToken; _userId = currentConsumer.UserId; PermitId = permitId; OriginalConsumer = originalConsumer; CurrentConsumer = currentConsumer;
            _placement = placement.CopyCommit(); _command = RemoteProgressCommandValidation.Freeze(command); CommandInputHash = commandInputHash; Outcome = outcome; _response = FreezeResponse(response);
            RetiredSource = retiredSource; RetiredCandidateToken = retiredCandidateToken; RetiredReplacementDrainToken = retiredReplacementDrainToken;
        }

        internal string PermitId { get; }
        internal RemoteProgressConsumer OriginalConsumer { get; }
        internal RemoteProgressConsumer CurrentConsumer { get; }
        internal ZoneAdmissionCommitted2Packet Placement => CopyPlacement(_placement);
        internal NormalProgressCommand Command => RemoteProgressCommandValidation.Freeze(_command);
        internal string CommandInputHash { get; }
        internal string Outcome { get; }
        internal NormalProgressResponse? Response => FreezeResponse(_response);
        internal bool RetiredSource { get; }
        internal Guid? RetiredCandidateToken { get; }
        internal Guid? RetiredReplacementDrainToken { get; }
        internal bool Complete() => _owner?.CompleteCandidate(this) == true;
        internal bool Abort() => _owner?.AbortCandidate(_userId, _claimToken) == true;
        public void Dispose() { GatewayGatherPermitCoordinator? owner = Interlocked.Exchange(ref _owner, null); owner?.AbortCandidate(_userId, _claimToken); }
        internal bool Matches(GatewayGatherPermitCoordinator owner, Guid token) => ReferenceEquals(_owner, owner) && _claimToken == token;
    }

    internal GatewayGatherPermitCoordinator(IGatewayGatherPermitProgressTransport progress, IGatewayGatherPermitControlSink control,
        RemoteProgressCoordinator normalCoordinator, GatewayGatherPermitCoordinatorOptions options, Func<long>? timestamp = null)
    {
        _progress = progress ?? throw new ArgumentNullException(nameof(progress)); _control = control ?? throw new ArgumentNullException(nameof(control));
        _normalCoordinator = normalCoordinator ?? throw new ArgumentNullException(nameof(normalCoordinator)); _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate(); _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    }

    internal int ActiveCount { get { lock (_gate) return _byUser.Count; } }
    internal bool TryRetireDisconnectedConsumer(RemoteProgressConsumer source) => _normalCoordinator.RetireConsumer(source);

    private static void TraceStarterTownGatherBegin(GatewayZoneEventRuntime.ActiveAdmissionSnapshot? placement,
        NormalProgressCommand? command, string outcome)
    {
        if (!StarterTownGameplayCatalog.IsEnabled() ||
            !string.Equals(Environment.GetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS"), "true", StringComparison.OrdinalIgnoreCase))
            return;
        string safeNode = (command?.GatherNodeId ?? string.Empty).Replace('\r', '_').Replace('\n', '_');
        if (safeNode.Length > 96) safeNode = safeNode[..96];
        Console.WriteLine($"[ST-GATHER-FLOW] session={placement?.SessionId} epoch={command?.CommandEpoch} seq={command?.Sequence} node={safeNode} stage=begin outcome={outcome}");
    }

    internal GatewayGatherPermitBeginResult TryBegin(GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement, NormalProgressCommand command, int transferGeneration = 0)
    {
        if (Volatile.Read(ref _disposed) != 0 || !ValidPlacement(placement) || !RemoteProgressCommandValidation.IsValid(command) || command.Operation != "Gather" || transferGeneration < 0)
        { TraceStarterTownGatherBegin(placement, command, "invalid-entry"); return GatewayGatherPermitBeginResult.Rejected; }
        NormalProgressCommand commandCopy = RemoteProgressCommandValidation.Freeze(command);
        var consumer = new RemoteProgressConsumer(placement.UserId, placement.AuthSessionId, placement.SessionEpoch, placement.ConsumerEpoch,
            placement.ConsumerClaimId, placement.GatewayInstanceId, placement.RoutingOwnerFencingToken);
        var envelope = new NormalProgressCommandEnvelope { ProtocolVersion = 2, UserId = consumer.UserId, SessionEpoch = consumer.SessionEpoch,
            AuthSessionId = consumer.AuthSessionId, ConsumerEpoch = consumer.ConsumerEpoch, ConsumerClaimId = consumer.ConsumerClaimId,
            GatewayInstanceId = consumer.GatewayInstanceId, RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken, Command = commandCopy };
        if (!_progress.TryPrepareFrozen(envelope, out FrozenNormalProgressRequest? frozen) || frozen is null ||
            frozen.BodyLength is < ZoneGatherPermitPacketValidation.MinFrozenRequestByteCount or > ZoneGatherPermitPacketValidation.MaxFrozenRequestByteCount)
        { TraceStarterTownGatherBegin(placement, command, "freeze-rejected"); return GatewayGatherPermitBeginResult.Rejected; }

        lock (_gate)
        {
            if (_replacementDrains.ContainsKey(consumer.UserId))
            { TraceStarterTownGatherBegin(placement, command, "replacement-drain"); return GatewayGatherPermitBeginResult.Rejected; }
            if (_byUser.TryGetValue(consumer.UserId, out State? present))
            {
                bool same = SameCommand(present, consumer, commandCopy, frozen.CommandInputHash) && present.TransferGeneration == transferGeneration;
                TraceStarterTownGatherBegin(placement, command, same ? "coalesced" : "existing-conflict");
                return same ? GatewayGatherPermitBeginResult.Coalesced : GatewayGatherPermitBeginResult.Rejected;
            }
            if (_byUser.Count >= _options.MaximumPermits || _byUser.Values.Count(x => x.Placement.ZoneId == placement.ZoneId) >= _options.MaximumActivePlacements)
            { TraceStarterTownGatherBegin(placement, command, "capacity"); return GatewayGatherPermitBeginResult.Rejected; }
        }
        var fenceIdentity = new RemoteProgressGatherFence(consumer, commandCopy.CommandEpoch, commandCopy.Sequence, frozen.CommandInputHash);
        if (!_normalCoordinator.TryAcquireGatherFence(fenceIdentity, out RemoteProgressCoordinator.GatherFenceLease? fence, out bool refreshBusy) || fence is null)
        { TraceStarterTownGatherBegin(placement, command, refreshBusy ? "refresh-busy" : "fence-rejected"); return refreshBusy ? GatewayGatherPermitBeginResult.RefreshBusy : GatewayGatherPermitBeginResult.Rejected; }
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _byUser.ContainsKey(consumer.UserId) || _byUser.Count >= _options.MaximumPermits ||
                _byUser.Values.Count(x => x.Placement.ZoneId == placement.ZoneId) >= _options.MaximumActivePlacements)
            { fence.Dispose(); TraceStarterTownGatherBegin(placement, command, "state-race-or-capacity"); return GatewayGatherPermitBeginResult.Rejected; }
            _byUser.Add(consumer.UserId, new State { Placement = placement, OriginalConsumer = consumer, Frozen = frozen, Command = commandCopy,
                PermitId = Guid.NewGuid().ToString("D"), Fence = fence, TransferGeneration = transferGeneration, Phase = GatewayGatherPermitPhase.AwaitingGrant, NextControlTimestamp = _timestamp() });
        }
        TraceStarterTownGatherBegin(placement, command, "started");
        return GatewayGatherPermitBeginResult.Started;
    }

    internal void OnGrant(ZoneGatherPermitGrant2Packet packet, object peer)
    {
        if (!ZoneGatherPermitPacketValidation.IsValid(packet) || peer is null) return;
        lock (_gate)
        {
            if (!_byUser.TryGetValue(packet.UserId, out State? state) || state.Phase != GatewayGatherPermitPhase.AwaitingGrant || state.Http is not null ||
                !Matches(state, packet)) return;
            if (!_normalCoordinator.HasGatherFence(new RemoteProgressGatherFence(state.OriginalConsumer, state.Command.CommandEpoch, state.Command.Sequence, state.Frozen.CommandInputHash))) return;
            state.Phase = GatewayGatherPermitPhase.Executing;
            state.Http = _progress.ExecuteFrozenAsync(state.Frozen, CancellationToken.None);
        }
    }

    internal void OnReleaseReceipt(ZoneGatherPermitReleaseReceipt2Packet packet, object peer)
    {
        if (!ZoneGatherPermitPacketValidation.IsValid(packet) || peer is null) return;
        lock (_gate)
            if (_byUser.TryGetValue(packet.UserId, out State? state) && state.Phase == GatewayGatherPermitPhase.AwaitingReleaseReceipt &&
                Matches(state, packet))
            {
                state.ReleaseAcknowledged = true;
                state.Phase = GatewayGatherPermitPhase.CandidatePendingProjection;
            }
    }

    /// <summary>Rebinds only transport for the unchanged C2; a newer consumer invokes readonly recorded lookup.</summary>
    internal void NotifyCurrentAuthority(GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement)
    {
        lock (_gate)
        {
            if (!_byUser.TryGetValue(placement.UserId, out State? state)) return;
            var current = new RemoteProgressConsumer(placement.UserId, placement.AuthSessionId, placement.SessionEpoch, placement.ConsumerEpoch,
                placement.ConsumerClaimId, placement.GatewayInstanceId, placement.RoutingOwnerFencingToken);
            if (state.Phase is GatewayGatherPermitPhase.CandidatePendingProjection or GatewayGatherPermitPhase.ProjectionInFlight)
            {
                RemoteProgressConsumer candidateConsumer = CandidateConsumer(state);
                if (current.UserId != candidateConsumer.UserId || current.ConsumerEpoch <= candidateConsumer.ConsumerEpoch) return;
                state.ReplacementConsumer = current;
                ReturnProjectionToPending(state);
                if (!state.OwnershipReplayPending && state.Http is null) StartReplay(state, current);
                return;
            }
            if (state.Phase == GatewayGatherPermitPhase.AwaitingReleaseReceipt)
            {
                RemoteProgressConsumer releaseOwner = state.ReplacementConsumer ?? state.OriginalConsumer;
                if (current.UserId != releaseOwner.UserId || current.ConsumerEpoch <= releaseOwner.ConsumerEpoch) return;
                state.ReplacementConsumer = current;
                if (!state.OwnershipReplayPending && state.Http is null) StartReplay(state, current);
                return;
            }
            if (current == state.OriginalConsumer && SamePlacement(state.Placement, placement))
            {
                // The C2 scalar tuple remains frozen; only a current peer for that same exact C2 may receive retry control.
                if (!ReferenceEquals(state.Placement.ZonePeer, placement.ZonePeer))
                { state.Placement = placement; state.NextControlTimestamp = _timestamp(); state.RetryExponent = 0; }
                return;
            }
            if (current.UserId != state.OriginalConsumer.UserId || current.ConsumerEpoch <= state.OriginalConsumer.ConsumerEpoch) return;
            if (state.ReplacementConsumer is RemoteProgressConsumer known && current.ConsumerEpoch <= known.ConsumerEpoch) return;
            state.ReplacementConsumer = current; // one bounded slot always tracks the strictly newest owner.
            if (!state.OwnershipReplayPending && state.Http is null) StartReplay(state, current);
        }
    }

    /// <summary>Owner-bound capability for a candidate whose original placement has been retired.</summary>
    internal sealed class RetiredCandidateProof
    {
        private readonly GatewayGatherPermitCoordinator _owner;
        private readonly Guid _token;
        private readonly string _userId;
        private readonly Guid _replacementDrainToken;
        private RetiredCandidateProof(GatewayGatherPermitCoordinator owner, string userId, Guid token, Guid replacementDrainToken)
        { _owner = owner; _userId = userId; _token = token; _replacementDrainToken = replacementDrainToken; }
        internal static RetiredCandidateProof Issue(GatewayGatherPermitCoordinator owner, string userId, Guid token, Guid replacementDrainToken)
        {
            if (!owner.IsRetiredCandidateProofCurrent(userId, token, replacementDrainToken))
                throw new InvalidOperationException("Gather retirement proof token is not current.");
            return new RetiredCandidateProof(owner, userId, token, replacementDrainToken);
        }
        internal bool IsCurrent => _owner.IsRetiredCandidateProofCurrent(_userId, _token, _replacementDrainToken);
        internal bool Matches(GatewayGatherPermitCoordinator owner, string userId, Guid token, Guid drainToken) =>
            ReferenceEquals(_owner, owner) && _userId == userId && _token == token && _replacementDrainToken == drainToken;
        internal bool TryClaim(RemoteProgressConsumer target, out CandidateLease? candidate) =>
            _owner.TryClaimRetiredCandidate(_userId, _token, _replacementDrainToken, target, out candidate);
    }

    /// <summary>
    /// Freezes the normal user lane and returns an opaque drain authority. Existing Gather work keeps running;
    /// a projection claim is returned to pending so the old session cannot publish while replacement proceeds.
    /// </summary>
    internal bool TryBeginReplacementDrain(RemoteProgressConsumer source, out ReplacementDrainLease? lease)
    {
        lease = null;
        if (Volatile.Read(ref _disposed) != 0) return false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _replacementDrains.ContainsKey(source.UserId) ||
                _byUser.TryGetValue(source.UserId, out State? state) && state.OriginalConsumer != source)
                return false;
            if (state?.Phase == GatewayGatherPermitPhase.ProjectionInFlight) ReturnProjectionToPending(state);
            if (!_normalCoordinator.TryAcquireReplacementDrainFence(source,
                    out RemoteProgressCoordinator.ReplacementDrainFenceLease? normalFence) || normalFence is null)
                return false;
            Guid token = Guid.NewGuid();
            _replacementDrains.Add(source.UserId, new ReplacementDrainState { Token = token, Source = source, NormalFence = normalFence });
            lease = new ReplacementDrainLease(this, token, source);
            return true;
        }
    }

    private bool IsReplacementDrained(ReplacementDrainLease lease)
    {
        lock (_gate)
        {
            if (!_replacementDrains.TryGetValue(lease.Source.UserId, out ReplacementDrainState? drain) ||
                !lease.Matches(this, drain.Token) || !_normalCoordinator.HasReplacementDrainFence(drain.NormalFence, lease.Source.UserId))
                return false;
            return !_byUser.TryGetValue(lease.Source.UserId, out State? state) ||
                state.Phase == GatewayGatherPermitPhase.CandidatePendingProjection && !state.OwnershipReplayPending && state.Http is null && state.Replay is null;
        }
    }

    private bool NotifyReplacementConsumer(ReplacementDrainLease lease, RemoteProgressConsumer current)
    {
        lock (_gate)
        {
            if (!_replacementDrains.TryGetValue(lease.Source.UserId, out ReplacementDrainState? drain) || !lease.Matches(this, drain.Token) ||
                current.UserId != drain.Source.UserId || current.AuthSessionId != drain.Source.AuthSessionId || current.ConsumerEpoch <= drain.Source.ConsumerEpoch)
                return false;
            if (!_byUser.TryGetValue(current.UserId, out State? state)) return true;
            RemoteProgressConsumer known = state.ReplacementConsumer ?? state.OriginalConsumer;
            if (current.ConsumerEpoch <= known.ConsumerEpoch) return current == known;
            state.ReplacementConsumer = current;
            if (state.Phase == GatewayGatherPermitPhase.ProjectionInFlight) ReturnProjectionToPending(state);
            // Once the source has been retired, the immutable Gather result is already the candidate.
            // Reauthentication may move its projection target to a newer consumer of the same auth
            // session, but must not restart readonly replay or turn the retired candidate back into a
            // normal source-owned candidate.
            if (state.RetiredCandidateToken is not null) return true;
            if (!state.OwnershipReplayPending && state.Http is null) StartReplay(state, current);
            return true;
        }
    }

    /// <summary>Moves a drained candidate behind an opaque retired-source capability without rewriting its source placement.</summary>
    internal bool TryRetireCandidate(ReplacementDrainLease lease, out RetiredCandidateProof? proof)
    {
        proof = null;
        lock (_gate)
        {
            if (!_replacementDrains.TryGetValue(lease.Source.UserId, out ReplacementDrainState? drain) || !lease.Matches(this, drain.Token) ||
                !_normalCoordinator.HasReplacementDrainFence(drain.NormalFence, lease.Source.UserId)) return false;
            if (!_byUser.TryGetValue(lease.Source.UserId, out State? state)) return true;
            if (state.Phase == GatewayGatherPermitPhase.RetiredCandidatePendingProjection && state.RetiredCandidateToken is Guid existing)
            {
                if (state.RetiredReplacementDrainToken != drain.Token) return false;
                proof = RetiredCandidateProof.Issue(this, lease.Source.UserId, existing, drain.Token); return true;
            }
            if (state.Phase != GatewayGatherPermitPhase.CandidatePendingProjection || state.OwnershipReplayPending || state.Http is not null || state.Replay is not null)
                return false;
            Guid token = Guid.NewGuid(); state.RetiredCandidateToken = token; state.RetiredReplacementDrainToken = drain.Token;
            state.Phase = GatewayGatherPermitPhase.RetiredCandidatePendingProjection;
            proof = RetiredCandidateProof.Issue(this, lease.Source.UserId, token, drain.Token);
            return true;
        }
    }

    private bool IsRetiredCandidateProofCurrent(string userId, Guid token, Guid replacementDrainToken)
    {
        lock (_gate) return _byUser.TryGetValue(userId, out State? state) && state.RetiredCandidateToken == token &&
            state.RetiredReplacementDrainToken == replacementDrainToken && HasRetiredReplacementDrain(state, replacementDrainToken) &&
            state.Phase is GatewayGatherPermitPhase.RetiredCandidatePendingProjection or GatewayGatherPermitPhase.ProjectionInFlight;
    }

    /// <summary>Releases a durable terminal after source Applied, without inventing a successor projection.</summary>
    internal bool TryCompleteDisconnectedCandidate(ReplacementDrainLease lease, RetiredCandidateProof? proof)
    {
        State? state;
        lock (_gate)
        {
            if (!_replacementDrains.TryGetValue(lease.Source.UserId, out ReplacementDrainState? drain) ||
                !lease.Matches(this, drain.Token) || !_normalCoordinator.HasReplacementDrainFence(drain.NormalFence, lease.Source.UserId)) return false;
            if (!_byUser.TryGetValue(lease.Source.UserId, out state)) return proof is null;
            if (proof is null || state.OriginalConsumer != lease.Source || state.RetiredCandidateToken is not Guid token ||
                !proof.Matches(this, lease.Source.UserId, token, drain.Token) || state.RetiredReplacementDrainToken != drain.Token ||
                state.Phase != GatewayGatherPermitPhase.RetiredCandidatePendingProjection || !state.ReleaseAcknowledged ||
                state.OwnershipReplayPending || state.Http is not null || state.Replay is not null ||
                state.ProjectionClaimToken is not null || state.ProjectionRefresh is not null ||
                state.Candidate is null || !(state.Candidate.Recorded || DeterministicReject(state.Candidate))) return false;
            _byUser.Remove(lease.Source.UserId);
        }
        state.Fence.Dispose();
        return true;
    }

    private bool TryClaimRetiredCandidate(string userId, Guid retiredToken, Guid replacementDrainToken, RemoteProgressConsumer target, out CandidateLease? candidate)
    {
        candidate = null;
        lock (_gate)
        {
            if (!_byUser.TryGetValue(userId, out State? state) || state.Phase != GatewayGatherPermitPhase.RetiredCandidatePendingProjection ||
                state.RetiredCandidateToken != retiredToken || state.RetiredReplacementDrainToken != replacementDrainToken ||
                !HasRetiredReplacementDrain(state, replacementDrainToken) || !_normalCoordinator.HasGatherFence(state.Fence, target))
                return false;
            if (CandidateConsumer(state) != target)
            {
                if (target.UserId != state.OriginalConsumer.UserId) return false;
                if (state.ReplacementConsumer is RemoteProgressConsumer known)
                {
                    // A claimed successor may disconnect after Register.  Only a strictly newer
                    // consumer of that exact successor auth/session can become the new projection
                    // target; the original command, hash, placement and response stay frozen.
                    if (target.AuthSessionId != known.AuthSessionId || target.SessionEpoch != known.SessionEpoch ||
                        target.ConsumerEpoch <= known.ConsumerEpoch)
                        return false;
                }
                else if (target.AuthSessionId == state.OriginalConsumer.AuthSessionId ||
                         target.SessionEpoch <= state.OriginalConsumer.SessionEpoch)
                    return false;
                state.ReplacementConsumer = target;
            }
            Guid claim = Guid.NewGuid(); state.ProjectionClaimToken = claim; state.Phase = GatewayGatherPermitPhase.ProjectionInFlight;
            candidate = new CandidateLease(this, claim, state.PermitId, state.OriginalConsumer, target, state.Placement,
                state.Command, state.Frozen.CommandInputHash, state.CandidateOutcome, state.Candidate, retiredSource: true,
                state.RetiredCandidateToken, state.RetiredReplacementDrainToken);
            return true;
        }
    }

    private void ReleaseReplacementDrain(string userId, Guid token)
    {
        RemoteProgressCoordinator.ReplacementDrainFenceLease? normalFence = null;
        lock (_gate)
        {
            if (!_replacementDrains.TryGetValue(userId, out ReplacementDrainState? drain) || drain.Token != token) return;
            _replacementDrains.Remove(userId);
            normalFence = drain.NormalFence;
        }
        normalFence.Dispose();
    }

    internal void Tick()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        List<State> states;
        lock (_gate)
        {
            List<State> ordered = _byUser.Values.ToList();
            if (ordered.Count == 0) return;
            int start = _roundRobinCursor % ordered.Count;
            states = ordered.Skip(start).Concat(ordered.Take(start)).ToList();
            _roundRobinCursor = (start + 1) % ordered.Count;
        }
        foreach (State state in states) Process(state);
    }

    private void Process(State state)
    {
        lock (_gate)
        {
            if (!_byUser.TryGetValue(state.OriginalConsumer.UserId, out State? current) || !ReferenceEquals(current, state)) return;
            if (state.Replay is { IsCompleted: false }) return;
            if (state.Replay is { IsCompleted: true })
            {
                NormalProgressRecordedQueryResponse response;
                try { response = state.Replay.GetAwaiter().GetResult(); } catch { response = new() { Outcome = "Unavailable" }; }
                state.Replay = null;
                if (state.ReplacementConsumer is RemoteProgressConsumer newest && state.ReplayConsumer != newest)
                {
                    state.OwnershipReplayPending = false; StartReplay(state, newest); return;
                }
                if (response.Outcome is "Recorded" or "NotRecorded")
                {
                    state.OwnershipReplayPending = false; state.Candidate = response.RecordedResponse; state.CandidateOutcome = response.Outcome;
                    if (state.ReleaseAcknowledged) state.Phase = GatewayGatherPermitPhase.CandidatePendingProjection;
                    else BeginRelease(state);
                    return;
                }
                state.NextControlTimestamp = Schedule(state); // readonly ambiguity holds the original body and permit.
            }
            if (state.OwnershipReplayPending)
            {
                if (state.Replay is null && state.ReplayConsumer is RemoteProgressConsumer currentOwner && _timestamp() >= state.NextControlTimestamp)
                    state.Replay = _progress.ReplayRecordedAsync(RecordedQuery(currentOwner, state), CancellationToken.None);
                return; // no old control or POST may cross a newer consumer fence.
            }
            if (state.Http is { IsCompleted: true })
            {
                NormalProgressResponse response;
                bool transportException = false;
                try { response = state.Http.GetAwaiter().GetResult(); }
                catch { response = new() { Outcome = "Unavailable" }; transportException = true; }
                if (StarterTownGameplayCatalog.IsEnabled() &&
                    string.Equals(Environment.GetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS"), "true", StringComparison.OrdinalIgnoreCase))
                    Console.WriteLine($"[ST-GATHER-HTTP] transportException={transportException} outcome={response.Outcome} recorded={response.Recorded} epoch={state.Command.CommandEpoch} seq={state.Command.Sequence} next={response.NextSequence}");
                state.Http = null;
                if (response.Recorded || DeterministicReject(response))
                { state.Candidate = response; state.CandidateOutcome = response.Outcome; BeginRelease(state); return; }
                if (state.ReplacementConsumer is RemoteProgressConsumer replacement) { StartReplay(state, replacement); return; }
                state.Phase = GatewayGatherPermitPhase.AwaitingRetry; state.NextControlTimestamp = Schedule(state);
            }
            if ((state.Phase is GatewayGatherPermitPhase.AwaitingGrant or GatewayGatherPermitPhase.Executing or GatewayGatherPermitPhase.AwaitingRetry) && state.ReplacementConsumer is RemoteProgressConsumer pendingReplacement && !state.OwnershipReplayPending && state.Http is null)
            { StartReplay(state, pendingReplacement); return; }
            long now = _timestamp();
            if (now < state.NextControlTimestamp) return;
            if (state.Phase == GatewayGatherPermitPhase.AwaitingGrant)
            {
                if (!_normalCoordinator.HasGatherFence(new RemoteProgressGatherFence(state.OriginalConsumer, state.Command.CommandEpoch, state.Command.Sequence, state.Frozen.CommandInputHash))) return;
                _control.TrySendRequest(Request(state), state.Placement);
                state.NextControlTimestamp = Schedule(state);
            }
            else if (state.Phase == GatewayGatherPermitPhase.AwaitingReleaseReceipt)
            {
                _control.TrySendRelease(Release(state), state.Placement);
                state.NextControlTimestamp = Schedule(state);
            }
            else if (state.Phase == GatewayGatherPermitPhase.AwaitingRetry)
            {
                // A grant authorizes retry of this frozen body; no reserialization and no new consumer are used.
                if (!_normalCoordinator.HasGatherFence(new RemoteProgressGatherFence(state.OriginalConsumer, state.Command.CommandEpoch, state.Command.Sequence, state.Frozen.CommandInputHash))) return;
                state.Phase = GatewayGatherPermitPhase.Executing;
                state.Http = _progress.ExecuteFrozenAsync(state.Frozen, CancellationToken.None);
            }
        }
    }

    private void BeginRelease(State state)
    {
        state.Phase = GatewayGatherPermitPhase.AwaitingReleaseReceipt; state.NextControlTimestamp = _timestamp(); state.RetryExponent = 0;
    }

    private void StartReplay(State state, RemoteProgressConsumer current)
    {
        state.ReplayConsumer = current; state.OwnershipReplayPending = true;
        state.Replay = _progress.ReplayRecordedAsync(RecordedQuery(current, state), CancellationToken.None);
    }

    /// <summary>Claims a pending terminal only for the exact current consumer. A second or stale claimant has no effect.</summary>
    internal bool TryClaimCandidate(RemoteProgressConsumer currentConsumer, out CandidateLease? lease)
    {
        lease = null;
        lock (_gate)
        {
            if (_replacementDrains.ContainsKey(currentConsumer.UserId) || !_byUser.TryGetValue(currentConsumer.UserId, out State? state) || state.Phase != GatewayGatherPermitPhase.CandidatePendingProjection ||
                state.OwnershipReplayPending || CandidateConsumer(state) != currentConsumer || !_normalCoordinator.HasGatherFence(state.Fence, currentConsumer)) return false;
            Guid token = Guid.NewGuid(); state.ProjectionClaimToken = token; state.Phase = GatewayGatherPermitPhase.ProjectionInFlight;
            lease = new CandidateLease(this, token, state.PermitId, state.OriginalConsumer, currentConsumer, state.Placement, state.Command, state.Frozen.CommandInputHash, state.CandidateOutcome, state.Candidate);
            return true;
        }
    }

    /// <summary>Reserves one canonical refresh only from a live opaque projection claim.</summary>
    internal bool TryReserveCanonicalRefresh(CandidateLease candidate, out RemoteProgressCoordinator.GatherProjectionRefreshLease? reservation)
    {
        reservation = null;
        if (candidate is null) return false;
        lock (_gate)
        {
            if (!_byUser.TryGetValue(candidate.CurrentConsumer.UserId, out State? state) || state.Phase != GatewayGatherPermitPhase.ProjectionInFlight ||
                state.ProjectionClaimToken is not Guid token || !candidate.Matches(this, token) || CandidateConsumer(state) != candidate.CurrentConsumer || state.ProjectionRefresh is not null ||
                candidate.RetiredSource && (state.RetiredCandidateToken != candidate.RetiredCandidateToken ||
                    state.RetiredReplacementDrainToken != candidate.RetiredReplacementDrainToken ||
                    candidate.RetiredReplacementDrainToken is not Guid retiredDrainToken || !HasRetiredReplacementDrain(state, retiredDrainToken)))
                return false;
            bool reserved = candidate.RetiredSource
                ? _replacementDrains.TryGetValue(candidate.CurrentConsumer.UserId, out ReplacementDrainState? drain) &&
                  drain.Token == candidate.RetiredReplacementDrainToken &&
                  _normalCoordinator.TryReserveRetiredGatherProjectionRefresh(state.Fence, drain.NormalFence, candidate.CurrentConsumer, out reservation)
                : _normalCoordinator.TryReserveGatherProjectionRefresh(state.Fence, candidate.CurrentConsumer, out reservation);
            if (!reserved || reservation is null) return false;
            state.ProjectionRefresh = reservation;
            return true;
        }
    }

    internal bool IsCurrent(CandidateLease candidate)
    {
        if (candidate is null) return false;
        lock (_gate)
            return _byUser.TryGetValue(candidate.CurrentConsumer.UserId, out State? state) &&
                state.Phase == GatewayGatherPermitPhase.ProjectionInFlight && state.ProjectionClaimToken is Guid token &&
                candidate.Matches(this, token) && CandidateConsumer(state) == candidate.CurrentConsumer &&
                _normalCoordinator.HasGatherFence(state.Fence, candidate.CurrentConsumer) &&
                (!candidate.RetiredSource || candidate.RetiredReplacementDrainToken is Guid retiredDrainToken &&
                    state.RetiredReplacementDrainToken == retiredDrainToken && HasRetiredReplacementDrain(state, retiredDrainToken));
    }

    private bool CompleteCandidate(CandidateLease candidate)
    {
        State? state; RemoteProgressCoordinator.GatherProjectionRefreshLease? reservation;
        lock (_gate)
        {
            if (!_byUser.TryGetValue(candidate.CurrentConsumer.UserId, out state) || state.Phase != GatewayGatherPermitPhase.ProjectionInFlight ||
                state.ProjectionClaimToken is not Guid token || !candidate.Matches(this, token)) return false;
            // Only the exact current claim may relinquish itself after its owner or fence is lost. A foreign,
            // stale, or double-completed lease must never disturb a newer claimant or its reservation.
            if (CandidateConsumer(state) != candidate.CurrentConsumer || !_normalCoordinator.HasGatherFence(state.Fence, candidate.CurrentConsumer) ||
                candidate.RetiredSource && (state.RetiredCandidateToken != candidate.RetiredCandidateToken ||
                    state.RetiredReplacementDrainToken != candidate.RetiredReplacementDrainToken ||
                    candidate.RetiredReplacementDrainToken is not Guid retiredDrainToken || !HasRetiredReplacementDrain(state, retiredDrainToken)))
            { ReturnProjectionToPending(state); return false; }
            reservation = state.ProjectionRefresh; state.ProjectionRefresh = null;
            _byUser.Remove(state.OriginalConsumer.UserId);
        }
        reservation?.Dispose();
        state.Fence.Dispose();
        return true;
    }

    private bool AbortCandidate(string userId, Guid claimToken)
    {
        lock (_gate)
        {
            if (!_byUser.TryGetValue(userId, out State? state) || state.Phase != GatewayGatherPermitPhase.ProjectionInFlight ||
                state.ProjectionClaimToken != claimToken) return false;
            ReturnProjectionToPending(state);
            return true;
        }
    }

    private static RemoteProgressConsumer CandidateConsumer(State state) => state.ReplacementConsumer ?? state.OriginalConsumer;
    private static NormalProgressResponse? FreezeResponse(NormalProgressResponse? response) => response is null ? null : System.Text.Json.JsonSerializer.Deserialize<NormalProgressResponse>(System.Text.Json.JsonSerializer.Serialize(response));
    private static ZoneAdmissionCommitted2Packet CopyPlacement(ZoneAdmissionCommitted2Packet placement) => new()
    {
        SessionId = placement.SessionId, UserId = placement.UserId, AuthSessionId = placement.AuthSessionId, SessionEpoch = placement.SessionEpoch,
        ConsumerEpoch = placement.ConsumerEpoch, ConsumerClaimId = placement.ConsumerClaimId, GatewayInstanceId = placement.GatewayInstanceId,
        RoutingOwnerFencingToken = placement.RoutingOwnerFencingToken, PlacementId = placement.PlacementId, ZoneId = placement.ZoneId,
        ZoneName = placement.ZoneName, ZoneGeneration = placement.ZoneGeneration, AdmissionAttemptId = placement.AdmissionAttemptId,
        AdmissionPurpose = placement.AdmissionPurpose, TransferId = placement.TransferId,
    };
    private static void ReturnProjectionToPending(State state)
    {
        state.ProjectionRefresh?.Dispose(); state.ProjectionRefresh = null; state.ProjectionClaimToken = null;
        if (state.Phase == GatewayGatherPermitPhase.ProjectionInFlight)
            state.Phase = state.RetiredCandidateToken is null ? GatewayGatherPermitPhase.CandidatePendingProjection : GatewayGatherPermitPhase.RetiredCandidatePendingProjection;
    }

    private bool HasRetiredReplacementDrain(State state, Guid drainToken) =>
        _replacementDrains.TryGetValue(state.OriginalConsumer.UserId, out ReplacementDrainState? drain) &&
        drain.Token == drainToken && _normalCoordinator.HasReplacementDrainFence(drain.NormalFence, state.OriginalConsumer.UserId);

    private long Schedule(State state)
    {
        int exponent = Math.Min(state.RetryExponent, 5); long delay = Math.Min((Stopwatch.Frequency / 10L) << exponent, Stopwatch.Frequency * 2L);
        state.RetryExponent = Math.Min(exponent + 1, 5); long now = _timestamp(); return now > long.MaxValue - delay ? long.MaxValue : now + delay;
    }

    private static bool DeterministicReject(NormalProgressResponse response) => response.Outcome is "InvalidInput" or "SequenceOutOfOrder" or "IdempotencyConflict" or "CommandEpochExpired" or "SessionExpired" or "ConsumerSuperseded";
    private static bool SameCommand(State state, RemoteProgressConsumer consumer, NormalProgressCommand command, string hash) => state.OriginalConsumer == consumer && state.Command.CommandEpoch == command.CommandEpoch && state.Command.Sequence == command.Sequence && state.Frozen.CommandInputHash == hash;
    private static bool SamePlacement(GatewayZoneEventRuntime.ActiveAdmissionSnapshot left, GatewayZoneEventRuntime.ActiveAdmissionSnapshot right) => left.CopyCommit().EqualsTuple(right.CopyCommit());
    private static bool ValidPlacement(GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement) => ZoneEventTransportPacketValidation.IsValid(placement.CopyCommit());
    private static NormalProgressRecordedQueryRequest RecordedQuery(RemoteProgressConsumer current, State state) => new()
    {
        ProtocolVersion = 2, UserId = current.UserId, CurrentSessionEpoch = current.SessionEpoch, CurrentAuthSessionId = current.AuthSessionId,
        CurrentConsumerEpoch = current.ConsumerEpoch, CurrentConsumerClaimId = current.ConsumerClaimId, CurrentGatewayInstanceId = current.GatewayInstanceId,
        CurrentRoutingOwnerFencingToken = current.RoutingOwnerFencingToken, OriginalSessionEpoch = state.OriginalConsumer.SessionEpoch,
        OriginalAuthSessionId = state.OriginalConsumer.AuthSessionId, OriginalConsumerEpoch = state.OriginalConsumer.ConsumerEpoch,
        OriginalConsumerClaimId = state.OriginalConsumer.ConsumerClaimId, OriginalGatewayInstanceId = state.OriginalConsumer.GatewayInstanceId,
        OriginalRoutingOwnerFencingToken = state.OriginalConsumer.RoutingOwnerFencingToken, Command = RemoteProgressCommandValidation.Freeze(state.Command),
    };
    private static ZoneGatherPermitRequest2Packet Request(State state) => new()
    {
        SessionId = state.Placement.SessionId, UserId = state.Placement.UserId, AuthSessionId = state.Placement.AuthSessionId, SessionEpoch = state.Placement.SessionEpoch,
        ConsumerEpoch = state.Placement.ConsumerEpoch, ConsumerClaimId = state.Placement.ConsumerClaimId, GatewayInstanceId = state.Placement.GatewayInstanceId,
        RoutingOwnerFencingToken = state.Placement.RoutingOwnerFencingToken, PlacementId = state.Placement.PlacementId, ZoneId = state.Placement.ZoneId,
        ZoneName = state.Placement.ZoneName, ZoneGeneration = state.Placement.ZoneGeneration, AdmissionAttemptId = state.Placement.AdmissionAttemptId,
        AdmissionPurpose = state.Placement.AdmissionPurpose, TransferId = state.Placement.TransferId, PermitId = state.PermitId, CommandEpoch = state.Command.CommandEpoch,
        Sequence = state.Command.Sequence, Operation = "Gather", CommandInputHash = state.Frozen.CommandInputHash, FrozenRequestByteCount = state.Frozen.BodyLength,
        NodeId = state.Command.GatherNodeId, TransferGeneration = state.TransferGeneration,
    };
    private static ZoneGatherPermitRelease2Packet Release(State state) => new()
    {
        SessionId = state.Placement.SessionId, UserId = state.Placement.UserId, AuthSessionId = state.Placement.AuthSessionId, SessionEpoch = state.Placement.SessionEpoch,
        ConsumerEpoch = state.Placement.ConsumerEpoch, ConsumerClaimId = state.Placement.ConsumerClaimId, GatewayInstanceId = state.Placement.GatewayInstanceId,
        RoutingOwnerFencingToken = state.Placement.RoutingOwnerFencingToken, PlacementId = state.Placement.PlacementId, ZoneId = state.Placement.ZoneId,
        ZoneName = state.Placement.ZoneName, ZoneGeneration = state.Placement.ZoneGeneration, AdmissionAttemptId = state.Placement.AdmissionAttemptId,
        AdmissionPurpose = state.Placement.AdmissionPurpose, TransferId = state.Placement.TransferId, PermitId = state.PermitId, CommandEpoch = state.Command.CommandEpoch,
        Sequence = state.Command.Sequence, Operation = "Gather", CommandInputHash = state.Frozen.CommandInputHash, FrozenRequestByteCount = state.Frozen.BodyLength,
    };
    private static bool Matches(State state, ZoneGatherPermitGrant2Packet packet) => MatchesCore(state, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.PermitId, packet.CommandEpoch, packet.Sequence, packet.Operation, packet.CommandInputHash, packet.FrozenRequestByteCount);
    private static bool Matches(State state, ZoneGatherPermitReleaseReceipt2Packet packet) => MatchesCore(state, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.PermitId, packet.CommandEpoch, packet.Sequence, packet.Operation, packet.CommandInputHash, packet.FrozenRequestByteCount);
    private static bool MatchesCore(State s, string sid, string user, string auth, long se, long ce, string claim, string gateway, long token, string placement, string zone, string zoneName, long zoneGeneration, string attempt, string purpose, string transfer, string permit, long epoch, long sequence, string operation, string hash, int body) =>
        s.Placement.SessionId == sid && s.Placement.UserId == user && s.Placement.AuthSessionId == auth && s.Placement.SessionEpoch == se && s.Placement.ConsumerEpoch == ce && s.Placement.ConsumerClaimId == claim && s.Placement.GatewayInstanceId == gateway && s.Placement.RoutingOwnerFencingToken == token && s.Placement.PlacementId == placement && s.Placement.ZoneId == zone && s.Placement.ZoneName == zoneName && s.Placement.ZoneGeneration == zoneGeneration && s.Placement.AdmissionAttemptId == attempt && s.Placement.AdmissionPurpose == purpose && s.Placement.TransferId == transfer && s.PermitId == permit && s.Command.CommandEpoch == epoch && s.Command.Sequence == sequence && operation == "Gather" && s.Frozen.CommandInputHash == hash && s.Frozen.BodyLength == body;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        List<State> states; List<RemoteProgressCoordinator.ReplacementDrainFenceLease> drainFences;
        lock (_gate)
        {
            states = _byUser.Values.ToList();
            drainFences = _replacementDrains.Values.Select(value => value.NormalFence).ToList();
            _byUser.Clear();
            _replacementDrains.Clear();
        }
        // Host shutdown is the only teardown path.  It does not send a speculative release; workers cannot outlive sockets.
        foreach (State state in states) state.Fence.Dispose();
        foreach (RemoteProgressCoordinator.ReplacementDrainFenceLease fence in drainFences) fence.Dispose();
    }
}
