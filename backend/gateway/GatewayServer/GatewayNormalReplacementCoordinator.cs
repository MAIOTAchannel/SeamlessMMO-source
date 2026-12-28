using System.Diagnostics;

namespace GatewayServer;

internal sealed record GatewayNormalReplacementOptions(int MaximumActivePlacementsPerZone, int MaximumRegisteredZones)
{
    internal int MaximumReplacements => checked(MaximumActivePlacementsPerZone * MaximumRegisteredZones);
    internal void Validate()
    {
        if (MaximumActivePlacementsPerZone <= 0 || MaximumRegisteredZones <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaximumActivePlacementsPerZone));
        _ = checked(MaximumActivePlacementsPerZone * MaximumRegisteredZones);
    }
}

/// <summary>Current authenticated transport for one exact Zone registration.</summary>
internal sealed record GatewayNormalReplacementZoneAuthority(
    string ZoneManagerId, string ZoneName, long ZoneGeneration, object Peer);

/// <summary>Authenticated client identity kept outside the live session directory until handoff.</summary>
internal sealed record GatewayNormalReplacementIncoming(
    string SessionId, string UserId, string AuthSessionId, string DesiredZoneName, object Peer);

/// <summary>Packet-independent immutable input for the 6B NormalClose Begin adapter.</summary>
internal sealed record GatewayNormalCloseBegin(
    GatewayZoneEventRuntime.ActiveAdmissionSnapshot Source, string RetirementId);

/// <summary>Packet-independent validated output from the 6B NormalClose Ready adapter.</summary>
internal sealed record GatewayNormalCloseReady(
    GatewayZoneEventRuntime.ActiveAdmissionSnapshot Source, string RetirementId, long FinalEventSequence);

internal interface IGatewayNormalReplacementControlSink
{
    bool IsSourceOwnerBound(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source, GatewayNormalReplacementZoneAuthority authority);
    bool TrySendCloseBegin(GatewayNormalCloseBegin begin, GatewayNormalReplacementZoneAuthority authority);
    bool TrySendSourceRetire(ZoneSourceRetire2Packet request, GatewayNormalReplacementZoneAuthority authority);
    bool TrySendSourceRetireConfirm(ZoneSourceRetireConfirm2Packet confirm, GatewayNormalReplacementZoneAuthority authority);
}

/// <summary>
/// Host-owned atomic boundary. A successful call moves a retained Gather candidate to the returned opaque proof,
/// retires the exact active source and placement bridge, and reference-CAS detaches only the frozen old session.
/// </summary>
internal interface IGatewayNormalReplacementLocalRuntime
{
    bool TryRetireSource(
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
        object sourceSessionReference,
        RemoteZonePlacementAttempt closeAttempt,
        ZoneSourceRetireReceipt2Packet receipt,
        GatewayGatherPermitCoordinator.ReplacementDrainLease drain,
        out object? retiredGatherCandidateProof);
    bool IsConfirmedRetirementCurrent(
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
        ZoneSourceRetireReceipt2Packet receipt,
        object retiredSourceProof);

    bool TryCompleteDisconnect(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
        ZoneSourceRetireReceipt2Packet receipt, object retiredSourceProof,
        GatewayGatherPermitCoordinator.ReplacementDrainLease drain) => false;
}

internal enum GatewayNormalRetirementPurpose { Replacement, Disconnect }

internal enum GatewayNormalReplacementBeginResult { Started, Coalesced, Rejected }

internal static class GatewayNormalReplacementCursor
{
    internal static (long CommandEpoch,long NextSequence) AfterRetiredGather(
        long currentCommandEpoch,long currentNextSequence,long recordedCommandEpoch,long recordedNextSequence) =>
        currentCommandEpoch==recordedCommandEpoch && recordedNextSequence>currentNextSequence
            ? (currentCommandEpoch,recordedNextSequence)
            : (currentCommandEpoch,currentNextSequence);
}

internal enum GatewayNormalReplacementPhase
{
    Draining,
    AwaitingCloseReady,
    ClosingPlacement,
    AwaitingSourceReceipt,
    AwaitingSourceRetireConfirmQueue,
    AwaitingDisconnectApplied,
    AwaitingSuccessor,
    SuccessorInFlight,
    RecoveryRequired,
}

internal sealed record GatewayNormalReplacementDiagnostic(
    GatewayNormalReplacementPhase Phase,
    bool DrainReady,
    bool SameAuthentication,
    bool StagedConsumerReady,
    bool SourceOwnerBound);

/// <summary>
/// Bounded same-process ledger for normal source replacement. It owns immutable source/peer/close/receipt proof;
/// live Gateway sessions are merely targets and may disconnect without erasing the old source authority.
/// </summary>
internal sealed class GatewayNormalReplacementCoordinator : IDisposable
{
    private readonly GatewayGatherPermitCoordinator _gather;
    private readonly RemoteZonePlacementAdmissionBridge _placements;
    private readonly IGatewayNormalReplacementControlSink _control;
    private readonly IGatewayNormalReplacementLocalRuntime _local;
    private readonly GatewayNormalReplacementOptions _options;
    private readonly Func<long> _timestamp;
    private readonly object _gate = new();
    private readonly Dictionary<string, State> _byUser = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _activeByZone = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConfirmedClose> _confirmedByRetirement = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _confirmedOrder = new();
    private readonly Dictionary<string, AppliedAcknowledgment> _appliedAcknowledgmentsByRetirement = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _appliedAcknowledgmentOrder = new();
    private int _roundRobinCursor;
    private int _confirmedRoundRobinCursor;
    private bool _confirmedFirst;
    private int _disposed;

    private sealed class ConfirmedClose
    {
        internal required GatewayZoneEventRuntime.ActiveAdmissionSnapshot Source;
        internal required GatewayNormalReplacementZoneAuthority Authority;
        internal required ZoneSourceRetireReceipt2Packet Receipt;
        internal required object RetiredSourceProof;
        internal required LinkedListNode<string> OrderNode;
        internal bool ConfirmPending;
        internal long NextControlTimestamp;
        internal int RetryExponent;
    }

    private sealed class AppliedAcknowledgment
    {
        internal required GatewayNormalReplacementZoneAuthority Authority;
        internal required ZoneSourceRetireReceipt2Packet Receipt;
        internal required string AppliedId;
        internal required LinkedListNode<string> OrderNode;
    }

    internal sealed class State
    {
        internal required Guid Token;
        internal required GatewayZoneEventRuntime.ActiveAdmissionSnapshot Source;
        internal required GatewayNormalReplacementZoneAuthority Authority;
        internal GatewayNormalReplacementIncoming? Incoming;
        internal GatewayNormalRetirementPurpose Purpose;
        internal required object SourceSessionReference;
        internal required string RetirementId;
        internal required bool SameAuthentication;
        internal required GatewayGatherPermitCoordinator.ReplacementDrainLease Drain;
        internal GatewayNormalReplacementPhase Phase;
        internal RemoteProgressConsumer? StagedConsumer;
        internal long FinalEventSequence = -1;
        internal RemoteZonePlacementAttempt? CloseAttempt;
        internal ZoneSourceRetireReceipt2Packet? Receipt;
        internal object? RetiredGatherCandidateProof;
        internal bool ConfirmRequeuePending;
        internal bool RetirementApplied;
        internal string? AppliedId;
        internal long NextControlTimestamp;
        internal int RetryExponent;
        /// <summary>Backoff exponent for retrying a placement close that came back Busy, Unavailable or Canceled.</summary>
        internal int CloseRetryExponent;
        internal Guid? SuccessorClaim;
    }

    internal sealed class SuccessorLease : IDisposable
    {
        private GatewayNormalReplacementCoordinator? _owner;
        private readonly Guid _stateToken;
        private readonly Guid _claimToken;
        internal SuccessorLease(GatewayNormalReplacementCoordinator owner, State state, Guid claimToken)
        {
            _owner = owner; _stateToken = state.Token; _claimToken = claimToken;
            UserId = state.Source.UserId; Incoming = state.Incoming!; Consumer = state.StagedConsumer!.Value;
            Source = state.Source; RetirementId = state.RetirementId; FinalEventSequence = state.FinalEventSequence;
            RetiredGatherCandidateProof = state.RetiredGatherCandidateProof;
        }
        internal string UserId { get; }
        internal GatewayNormalReplacementIncoming Incoming { get; }
        internal RemoteProgressConsumer Consumer { get; }
        internal GatewayZoneEventRuntime.ActiveAdmissionSnapshot Source { get; }
        internal string RetirementId { get; }
        internal long FinalEventSequence { get; }
        internal object? RetiredGatherCandidateProof { get; }
        internal bool Complete()
        {
            GatewayNormalReplacementCoordinator? owner=Volatile.Read(ref _owner);
            if (owner is null || !owner.CompleteSuccessor(UserId,_stateToken,_claimToken)) return false;
            Interlocked.CompareExchange(ref _owner,null,owner);
            return true;
        }
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.AbortSuccessor(UserId, _stateToken, _claimToken);
    }

    internal GatewayNormalReplacementCoordinator(
        GatewayGatherPermitCoordinator gather,
        RemoteZonePlacementAdmissionBridge placements,
        IGatewayNormalReplacementControlSink control,
        IGatewayNormalReplacementLocalRuntime local,
        GatewayNormalReplacementOptions options,
        Func<long>? timestamp = null)
    {
        _gather = gather ?? throw new ArgumentNullException(nameof(gather));
        _placements = placements ?? throw new ArgumentNullException(nameof(placements));
        _control = control ?? throw new ArgumentNullException(nameof(control));
        _local = local ?? throw new ArgumentNullException(nameof(local));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    }

    internal int ActiveCount { get { lock (_gate) return _byUser.Count; } }
    internal int ConfirmedCount { get { lock (_gate) return _confirmedByRetirement.Count; } }
    internal int AppliedAcknowledgmentCount { get { lock (_gate) return _appliedAcknowledgmentsByRetirement.Count; } }
    internal int MaximumRetirements => _options.MaximumReplacements;
    /// <summary>診断ログ用。1 ゾーンあたりの上限と、そのゾーンで進行中の件数（打ち切られて残っているものを含む）。読み取りだけ。</summary>
    internal int MaximumRetirementsPerZone => _options.MaximumActivePlacementsPerZone;
    internal int ActiveCountInZone(string zoneId) { lock (_gate) return _activeByZone.GetValueOrDefault(zoneId); }
    internal bool HasActiveReplacement(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return false;
        lock (_gate) return _byUser.ContainsKey(userId);
    }

    internal bool HasRetirement(string retirementId)
    {
        if (string.IsNullOrWhiteSpace(retirementId)) return false;
        lock (_gate) return _appliedAcknowledgmentsByRetirement.ContainsKey(retirementId) ||
            _confirmedByRetirement.ContainsKey(retirementId) || _byUser.Values.Any(value => value.RetirementId == retirementId);
    }

    internal GatewayNormalReplacementBeginResult TryBegin(
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
        GatewayNormalReplacementZoneAuthority authority,
        GatewayNormalReplacementIncoming incoming,
        object sourceSessionReference,
        out string retirementId)
        => TryBeginCore(source, authority, incoming, sourceSessionReference, GatewayNormalRetirementPurpose.Replacement, out retirementId);

    internal GatewayNormalReplacementBeginResult TryBeginDisconnect(
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot source, GatewayNormalReplacementZoneAuthority authority,
        object sourceSessionReference, out string retirementId)
        => TryBeginCore(source, authority, null, sourceSessionReference, GatewayNormalRetirementPurpose.Disconnect, out retirementId);

    private GatewayNormalReplacementBeginResult TryBeginCore(
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot source, GatewayNormalReplacementZoneAuthority authority,
        GatewayNormalReplacementIncoming? incoming, object sourceSessionReference,
        GatewayNormalRetirementPurpose purpose, out string retirementId)
    {
        retirementId = string.Empty;
        if (Volatile.Read(ref _disposed) != 0 || !ValidSource(source) || !ValidAuthority(source, authority) ||
            purpose == GatewayNormalRetirementPurpose.Replacement && !ValidIncoming(source, incoming!) || sourceSessionReference is null)
            return GatewayNormalReplacementBeginResult.Rejected;
        lock (_gate)
        {
            if (_byUser.TryGetValue(source.UserId, out State? existing))
            {
                if (existing.Purpose == purpose && SameSource(existing.Source, source) && SameAuthority(existing.Authority, authority) &&
                    existing.Incoming == incoming && ReferenceEquals(existing.SourceSessionReference, sourceSessionReference))
                { retirementId = existing.RetirementId; return GatewayNormalReplacementBeginResult.Coalesced; }
                return GatewayNormalReplacementBeginResult.Rejected;
            }
            if (_byUser.Count + _confirmedByRetirement.Count >= _options.MaximumReplacements ||
                _activeByZone.GetValueOrDefault(source.ZoneId) >= _options.MaximumActivePlacementsPerZone)
                return GatewayNormalReplacementBeginResult.Rejected;
            RemoteProgressConsumer sourceConsumer = Consumer(source);
            if (!_gather.TryBeginReplacementDrain(sourceConsumer, out GatewayGatherPermitCoordinator.ReplacementDrainLease? drain) || drain is null)
                return GatewayNormalReplacementBeginResult.Rejected;
            string id = Guid.NewGuid().ToString("D");
            var state = new State
            {
                Token = Guid.NewGuid(), Source = source, Authority = authority, Incoming = incoming,
                SourceSessionReference = sourceSessionReference,
                RetirementId = id, Purpose = purpose,
                SameAuthentication = purpose == GatewayNormalRetirementPurpose.Replacement && source.AuthSessionId == incoming!.AuthSessionId,
                Drain = drain, Phase = GatewayNormalReplacementPhase.Draining, NextControlTimestamp = _timestamp(),
            };
            _byUser.Add(source.UserId, state);
            _activeByZone[source.ZoneId] = _activeByZone.GetValueOrDefault(source.ZoneId) + 1;
            retirementId = id;
            return GatewayNormalReplacementBeginResult.Started;
        }
    }

    /// <summary>Same-auth Register may arrive early; different-auth Register is accepted only after Confirm queue acceptance.</summary>
    internal bool NotifyStagedConsumer(string userId, string retirementId, RemoteProgressConsumer consumer)
    {
        lock (_gate)
        {
            if (!Current(userId, retirementId, out State state) || state.Purpose != GatewayNormalRetirementPurpose.Replacement) return false;
            if (consumer.UserId != state.Source.UserId ||
                consumer.AuthSessionId != state.Incoming!.AuthSessionId || consumer.GatewayInstanceId != state.Source.GatewayInstanceId ||
                consumer.RoutingOwnerFencingToken <= 0 || consumer.SessionEpoch <= 0 || consumer.ConsumerEpoch <= 0 ||
                state.SameAuthentication && consumer.SessionEpoch != state.Source.SessionEpoch ||
                !state.SameAuthentication && consumer.SessionEpoch <= state.Source.SessionEpoch ||
                !state.SameAuthentication && state.Phase is not (GatewayNormalReplacementPhase.AwaitingSuccessor or GatewayNormalReplacementPhase.SuccessorInFlight))
                return false;
            if (state.StagedConsumer is RemoteProgressConsumer present)
            {
                if (present == consumer) return true;
                if (consumer.AuthSessionId != present.AuthSessionId || consumer.SessionEpoch != present.SessionEpoch ||
                    consumer.ConsumerEpoch <= present.ConsumerEpoch ||
                    state.SameAuthentication && !state.Drain.NotifyReplacementConsumer(consumer))
                    return false;
                state.StagedConsumer=consumer;
                if (state.Phase==GatewayNormalReplacementPhase.ClosingPlacement && state.CloseAttempt is null)
                    return TryStartPendingClose(state,consumer);
                return true;
            }
            if (state.SameAuthentication && !state.Drain.NotifyReplacementConsumer(consumer))
                return false;
            state.StagedConsumer = consumer;
            return true;
        }
    }

    internal bool TryReauthenticateIncoming(string userId,string authSessionId,string desiredZoneName,object peer,out string retirementId)
    {
        retirementId=string.Empty;
        if(peer is null) return false;
        lock(_gate)
        {
            if(!_byUser.TryGetValue(userId,out State? state) || state.Purpose != GatewayNormalRetirementPurpose.Replacement || state.Incoming!.AuthSessionId!=authSessionId ||
                state.Incoming.DesiredZoneName!=desiredZoneName ||
                state.Phase==GatewayNormalReplacementPhase.RecoveryRequired) return false;
            state.Incoming=state.Incoming with { Peer=peer };
            retirementId=state.RetirementId;
            return true;
        }
    }

    internal void Fail(string userId,string retirementId)
    { lock(_gate) if(Current(userId,retirementId,out State state)) state.Phase=GatewayNormalReplacementPhase.RecoveryRequired; }

    internal bool NotifyAuthority(string userId, string retirementId, GatewayNormalReplacementZoneAuthority authority)
    {
        lock (_gate)
        {
            if (!Current(userId, retirementId, out State state)) return false;
            if (authority.ZoneManagerId != state.Authority.ZoneManagerId || authority.ZoneName != state.Authority.ZoneName ||
                authority.ZoneGeneration != state.Authority.ZoneGeneration)
            {
                state.Phase = GatewayNormalReplacementPhase.RecoveryRequired;
                return false;
            }
            if (!ReferenceEquals(authority.Peer, state.Authority.Peer))
            {
                state.Authority = authority;
                state.NextControlTimestamp = _timestamp(); state.RetryExponent = 0;
            }
            return true;
        }
    }

    internal void NotifyAuthority(GatewayNormalReplacementZoneAuthority authority)
    {
        if (authority is null) return;
        lock (_gate)
        {
            foreach (State state in _byUser.Values.Where(value => value.Authority.ZoneManagerId == authority.ZoneManagerId &&
                         value.Authority.ZoneName == authority.ZoneName).ToArray())
            {
                if (authority.ZoneGeneration != state.Authority.ZoneGeneration)
                { state.Phase = GatewayNormalReplacementPhase.RecoveryRequired; continue; }
                if (!ReferenceEquals(authority.Peer, state.Authority.Peer))
                { state.Authority=authority; state.NextControlTimestamp=_timestamp(); state.RetryExponent=0; }
            }
            foreach (ConfirmedClose confirmed in _confirmedByRetirement.Values.Where(value =>
                         value.Authority.ZoneManagerId == authority.ZoneManagerId && value.Authority.ZoneName == authority.ZoneName &&
                         value.Authority.ZoneGeneration == authority.ZoneGeneration))
            {
                if (!ReferenceEquals(confirmed.Authority.Peer, authority.Peer))
                { confirmed.Authority=authority; confirmed.NextControlTimestamp=_timestamp(); confirmed.RetryExponent=0; }
            }
            foreach (AppliedAcknowledgment acknowledgment in _appliedAcknowledgmentsByRetirement.Values.Where(value =>
                         value.Authority.ZoneManagerId == authority.ZoneManagerId && value.Authority.ZoneName == authority.ZoneName).ToArray())
            {
                if (authority.ZoneGeneration != acknowledgment.Authority.ZoneGeneration)
                {
                    _appliedAcknowledgmentsByRetirement.Remove(acknowledgment.Receipt.RetirementId);
                    _appliedAcknowledgmentOrder.Remove(acknowledgment.OrderNode);
                }
                else if (!ReferenceEquals(acknowledgment.Authority.Peer, authority.Peer)) acknowledgment.Authority=authority;
            }
        }
    }

    internal void Tick()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        List<State> ordered;
        lock (_gate)
        {
            ordered = _byUser.Values.ToList();
            if (ordered.Count>0)
            {
                int start = _roundRobinCursor % ordered.Count;
                ordered = ordered.Skip(start).Concat(ordered.Take(start)).ToList();
                _roundRobinCursor = (start + 1) % ordered.Count;
            }
        }
        List<ConfirmedClose> confirmed;
        bool confirmedFirst;
        lock (_gate)
        {
            confirmed = _confirmedOrder.Select(id => _confirmedByRetirement[id]).ToList();
            if (confirmed.Count > 0)
            {
                int start = _confirmedRoundRobinCursor % confirmed.Count;
                confirmed = confirmed.Skip(start).Concat(confirmed.Take(start)).ToList();
                _confirmedRoundRobinCursor = (start + 1) % confirmed.Count;
            }
            confirmedFirst = ordered.Count > 0 && confirmed.Count > 0 && _confirmedFirst;
            if (ordered.Count > 0 && confirmed.Count > 0) _confirmedFirst = !_confirmedFirst;
        }
        if (confirmedFirst)
        {
            foreach (ConfirmedClose close in confirmed) ProcessConfirmed(close);
            foreach (State state in ordered) Process(state);
        }
        else
        {
            foreach (State state in ordered) Process(state);
            foreach (ConfirmedClose close in confirmed) ProcessConfirmed(close);
        }
    }

    private void ProcessConfirmed(ConfirmedClose confirmed)
    {
        lock (_gate)
        {
            if (!_confirmedByRetirement.TryGetValue(confirmed.Receipt.RetirementId, out ConfirmedClose? current) ||
                !ReferenceEquals(current, confirmed) || !confirmed.ConfirmPending || _timestamp() < confirmed.NextControlTimestamp)
                return;
            if (_control.TrySendSourceRetireConfirm(Confirm(confirmed.Receipt), confirmed.Authority))
            { confirmed.ConfirmPending=false; confirmed.RetryExponent=0; }
            else confirmed.NextControlTimestamp=Schedule(confirmed);
        }
    }

    private void Process(State state)
    {
        lock (_gate)
        {
            if (!_byUser.TryGetValue(state.Source.UserId, out State? current) || !ReferenceEquals(current, state) ||
                state.Phase == GatewayNormalReplacementPhase.RecoveryRequired) return;
            if (state.Purpose == GatewayNormalRetirementPurpose.Disconnect && state.RetirementApplied)
            { TryCompleteDisconnect(state); return; }
            if (state.Phase == GatewayNormalReplacementPhase.Draining)
            {
                if (!state.Drain.IsDrained || state.SameAuthentication && state.StagedConsumer is null ||
                    !_control.IsSourceOwnerBound(state.Source,state.Authority)) return;
                state.Phase = GatewayNormalReplacementPhase.AwaitingCloseReady;
                state.NextControlTimestamp = _timestamp(); state.RetryExponent = 0;
            }
            long now = _timestamp();
            if (state.Phase == GatewayNormalReplacementPhase.AwaitingCloseReady && now >= state.NextControlTimestamp)
            {
                if(!_control.IsSourceOwnerBound(state.Source,state.Authority)) return;
                _control.TrySendCloseBegin(new GatewayNormalCloseBegin(state.Source, state.RetirementId), state.Authority);
                state.NextControlTimestamp = Schedule(state);
            }
            else if (state.Phase == GatewayNormalReplacementPhase.AwaitingSourceReceipt && now >= state.NextControlTimestamp)
            {
                if(!_control.IsSourceOwnerBound(state.Source,state.Authority)) return;
                _control.TrySendSourceRetire(SourceRetire(state), state.Authority);
                state.NextControlTimestamp = Schedule(state);
            }
            else if (state.Phase == GatewayNormalReplacementPhase.ClosingPlacement && state.CloseAttempt is not null &&
                     now >= state.NextControlTimestamp)
            {
                if (_placements.TryBegin(state.CloseAttempt, CancellationToken.None))
                { state.NextControlTimestamp=long.MaxValue; state.RetryExponent=0; }
                else state.NextControlTimestamp=Schedule(state);
            }
            else if ((state.Phase == GatewayNormalReplacementPhase.AwaitingSourceRetireConfirmQueue || state.ConfirmRequeuePending) &&
                     now >= state.NextControlTimestamp && state.Receipt is not null)
            {
                if (_control.TrySendSourceRetireConfirm(Confirm(state.Receipt), state.Authority))
                {
                    state.ConfirmRequeuePending = false;
                    if (state.Phase == GatewayNormalReplacementPhase.AwaitingSourceRetireConfirmQueue)
                        state.Phase = state.Purpose == GatewayNormalRetirementPurpose.Disconnect
                            ? GatewayNormalReplacementPhase.AwaitingDisconnectApplied : GatewayNormalReplacementPhase.AwaitingSuccessor;
                    state.RetryExponent = 0;
                }
                else state.NextControlTimestamp = Schedule(state);
            }
        }
    }

    internal bool OnCloseReady(GatewayNormalCloseReady ready, GatewayNormalReplacementZoneAuthority authority)
    {
        if (ready is null || authority is null || ready.FinalEventSequence < 0) return false;
        lock (_gate)
        {
            if (!Current(ready.Source.UserId, ready.RetirementId, out State state) || state.Phase != GatewayNormalReplacementPhase.AwaitingCloseReady ||
                !SameSource(state.Source, ready.Source) || !SameAuthority(state.Authority, authority) ||
                state.SameAuthentication && state.StagedConsumer is null || !_control.IsSourceOwnerBound(state.Source,state.Authority))
                return false;
            RemoteProgressConsumer drainConsumer = state.StagedConsumer ?? Consumer(state.Source);
            if (!_placements.TryBeginNormalClose(drainConsumer, state.Source.ZoneId, state.Source.ZoneGeneration,
                    state.Source.ZoneName, ready.FinalEventSequence, out RemoteZonePlacementAttempt? attempt) || attempt is null)
                return false;
            state.FinalEventSequence = ready.FinalEventSequence;
            state.CloseAttempt = attempt;
            state.Phase = GatewayNormalReplacementPhase.ClosingPlacement;
            state.RetryExponent=0;
            if (_placements.TryBegin(attempt, CancellationToken.None)) state.NextControlTimestamp=long.MaxValue;
            else state.NextControlTimestamp=Schedule(state);
            return true;
        }
    }

    /// <summary>Host routes only CloseNormal completions here and must not release them separately.</summary>
    internal bool TryHandlePlacementCompletion(RemoteZonePlacementCompletion completion)
    {
        if (completion?.Attempt.Operation != RemoteZonePlacementOperation.CloseNormal) return false;
        lock (_gate)
        {
            if (!_byUser.TryGetValue(completion.Attempt.Consumer.UserId, out State? state) ||
                state.Phase != GatewayNormalReplacementPhase.ClosingPlacement || state.CloseAttempt != completion.Attempt)
                return false;
            _placements.ReleaseCompletion(completion);
            if (completion.Outcome == "Ok")
            {
                state.Phase = GatewayNormalReplacementPhase.AwaitingSourceReceipt;
                state.NextControlTimestamp = _timestamp(); state.RetryExponent = 0; state.CloseRetryExponent = 0;
                return true;
            }
            if (completion.Outcome is "Busy" or "Unavailable" or "Canceled")
            {
                RemoteProgressConsumer drainConsumer = state.StagedConsumer ?? Consumer(state.Source);
                if (TryScheduleCloseRetry(state,drainConsumer)) return true;
            }
            if (completion.Outcome=="ConsumerSuperseded" && state.SameAuthentication)
            {
                if (state.StagedConsumer is RemoteProgressConsumer current && current.ConsumerEpoch>completion.Attempt.Consumer.ConsumerEpoch)
                    return TryStartPendingClose(state,current);
                state.CloseAttempt=null;
                return true;
            }
            state.Phase = GatewayNormalReplacementPhase.RecoveryRequired;
            return true;
        }
    }

    /// <summary>
    /// Retry a close that came back Busy, Unavailable or Canceled, after a backoff (100 ms doubling to 2 s).
    /// The retry is not begun here. A failed close completes on the caller's thread when the Progress client is
    /// saturated, so beginning it at once would re-enter the completion drain without yielding; and a retirement
    /// is no longer cut off after 30 seconds, so the retries last as long as Progress is unavailable.
    /// Process begins the attempt when its time comes.
    /// </summary>
    private bool TryScheduleCloseRetry(State state,RemoteProgressConsumer consumer)
    {
        if (!_placements.TryCreateAttempt(consumer,state.Source.ZoneId,state.Source.ZoneGeneration,state.Source.ZoneName,false,
                out RemoteZonePlacementAttempt? retry) || retry is null)
            return false;
        state.CloseAttempt=retry;
        int exponent=Math.Min(state.CloseRetryExponent,5);
        long delay=Math.Min((Stopwatch.Frequency/10L)<<exponent,Stopwatch.Frequency*2L);
        state.CloseRetryExponent=Math.Min(exponent+1,5);
        long now=_timestamp();
        state.NextControlTimestamp=now>long.MaxValue-delay?long.MaxValue:now+delay;
        return true;
    }

    private bool TryStartPendingClose(State state,RemoteProgressConsumer consumer)
    {
        if (!_placements.TryCreateAttempt(consumer,state.Source.ZoneId,state.Source.ZoneGeneration,state.Source.ZoneName,false,
                out RemoteZonePlacementAttempt? retry) || retry is null)
            return false;
        state.CloseAttempt=retry;
        state.RetryExponent=0;
        if (_placements.TryBegin(retry,CancellationToken.None)) state.NextControlTimestamp=long.MaxValue;
        else state.NextControlTimestamp=Schedule(state);
        return true;
    }

    internal bool OnSourceRetireReceipt(ZoneSourceRetireReceipt2Packet receipt, GatewayNormalReplacementZoneAuthority authority)
    {
        if (!ZoneSourceRetirePacketValidation.IsValid(receipt) || authority is null) return false;
        lock (_gate)
        {
            if (!Current(receipt.UserId, receipt.RetirementId, out State state))
                return TryQueueConfirmedReceipt(receipt, authority);
            if (
                state.Phase is not (GatewayNormalReplacementPhase.AwaitingSourceReceipt or GatewayNormalReplacementPhase.AwaitingSourceRetireConfirmQueue or GatewayNormalReplacementPhase.AwaitingDisconnectApplied or GatewayNormalReplacementPhase.AwaitingSuccessor or GatewayNormalReplacementPhase.SuccessorInFlight) ||
                !SameAuthority(state.Authority, authority) || !Matches(SourceRetire(state), receipt) ||
                state.Phase==GatewayNormalReplacementPhase.AwaitingSourceReceipt && !_control.IsSourceOwnerBound(state.Source,state.Authority))
                return false;
            if (state.Receipt is not null)
            {
                if (!SameReceipt(state.Receipt, receipt)) return false;
                if (state.RetirementApplied) return true;
                if (state.Phase == GatewayNormalReplacementPhase.AwaitingSourceRetireConfirmQueue || state.ConfirmRequeuePending)
                    return true;
                state.ConfirmRequeuePending = true;
                state.NextControlTimestamp = _timestamp(); state.RetryExponent = 0;
                return true;
            }
            if (state.CloseAttempt is null || !_local.TryRetireSource(state.Source, state.SourceSessionReference, state.CloseAttempt, receipt, state.Drain,
                    out object? retiredCandidateProof))
                return false;
            state.Receipt = Copy(receipt);
            state.RetiredGatherCandidateProof = retiredCandidateProof;
            state.Phase = GatewayNormalReplacementPhase.AwaitingSourceRetireConfirmQueue;
            state.NextControlTimestamp = _timestamp(); state.RetryExponent = 0;
            return true;
        }
    }

    internal bool NeedsSuccessorRegister(string userId, string retirementId)
    {
        lock (_gate) return Current(userId, retirementId, out State state) &&
            state.Phase is GatewayNormalReplacementPhase.AwaitingSuccessor or GatewayNormalReplacementPhase.SuccessorInFlight &&
            state.StagedConsumer is null;
    }

    internal bool TryClaimSuccessor(string userId, string retirementId, out SuccessorLease? lease)
    {
        lease = null;
        lock (_gate)
        {
            if (!Current(userId, retirementId, out State state) || state.Phase != GatewayNormalReplacementPhase.AwaitingSuccessor ||
                state.StagedConsumer is null || state.SuccessorClaim is not null || state.ConfirmRequeuePending)
                return false;
            Guid claim = Guid.NewGuid(); state.SuccessorClaim = claim; state.Phase = GatewayNormalReplacementPhase.SuccessorInFlight;
            lease = new SuccessorLease(this, state, claim);
            return true;
        }
    }

    internal GatewayNormalReplacementPhase? GetPhase(string userId, string retirementId)
    {
        lock (_gate) return Current(userId, retirementId, out State state) ? state.Phase : null;
    }

    internal GatewayNormalReplacementDiagnostic? GetDiagnostic(string userId, string retirementId)
    {
        lock (_gate)
        {
            if (!Current(userId, retirementId, out State state)) return null;
            return new GatewayNormalReplacementDiagnostic(
                state.Phase,
                state.Drain.IsDrained,
                state.SameAuthentication,
                state.StagedConsumer is not null,
                _control.IsSourceOwnerBound(state.Source, state.Authority));
        }
    }
    private bool CompleteSuccessor(string userId, Guid stateToken, Guid claimToken)
    {
        GatewayGatherPermitCoordinator.ReplacementDrainLease? drain = null;
        lock (_gate)
        {
            if (!_byUser.TryGetValue(userId, out State? state) || state.Token != stateToken || state.SuccessorClaim != claimToken ||
                state.Phase != GatewayNormalReplacementPhase.SuccessorInFlight || state.ConfirmRequeuePending)
                return false;
            if (state.Receipt is null || state.RetiredGatherCandidateProof is null ||
                !_local.IsConfirmedRetirementCurrent(state.Source, state.Receipt, state.RetiredGatherCandidateProof))
                return false;
            _byUser.Remove(userId);
            if (state.RetirementApplied)
            {
                ReleaseZoneCharge(state.Source.ZoneId);
                (state.RetiredGatherCandidateProof as IDisposable)?.Dispose();
            }
            else AddConfirmed(state);
            drain = state.Drain;
        }
        drain.Dispose();
        return true;
    }

    private void AbortSuccessor(string userId, Guid stateToken, Guid claimToken)
    {
        lock (_gate)
            if (_byUser.TryGetValue(userId, out State? state) && state.Token == stateToken && state.SuccessorClaim == claimToken &&
                state.Phase == GatewayNormalReplacementPhase.SuccessorInFlight)
            { state.SuccessorClaim = null; state.Phase = GatewayNormalReplacementPhase.AwaitingSuccessor; }
    }

    private long Schedule(State state)
    {
        int exponent = Math.Min(state.RetryExponent, 5);
        long delay = Math.Min((Stopwatch.Frequency / 10L) << exponent, Stopwatch.Frequency * 2L);
        state.RetryExponent = Math.Min(exponent + 1, 5);
        long now = _timestamp();
        return now > long.MaxValue - delay ? long.MaxValue : now + delay;
    }

    private long Schedule(ConfirmedClose confirmed)
    {
        int exponent=Math.Min(confirmed.RetryExponent,5);
        long delay=Math.Min((Stopwatch.Frequency/10L)<<exponent,Stopwatch.Frequency*2L);
        confirmed.RetryExponent=Math.Min(exponent+1,5);
        long now=_timestamp();
        return now>long.MaxValue-delay?long.MaxValue:now+delay;
    }

    private bool TryQueueConfirmedReceipt(ZoneSourceRetireReceipt2Packet receipt, GatewayNormalReplacementZoneAuthority authority)
    {
        if (!_confirmedByRetirement.TryGetValue(receipt.RetirementId, out ConfirmedClose? confirmed) ||
            !SameReceipt(confirmed.Receipt, receipt) ||
            !SameAuthority(confirmed.Authority,authority) ||
            !_local.IsConfirmedRetirementCurrent(confirmed.Source, receipt, confirmed.RetiredSourceProof))
            return false;
        if (confirmed.ConfirmPending) return true;
        confirmed.Authority=authority;
        confirmed.ConfirmPending=true;
        confirmed.NextControlTimestamp=_timestamp();
        confirmed.RetryExponent=0;
        return true;
    }

    private void AddAppliedAcknowledgment(GatewayNormalReplacementZoneAuthority authority, ZoneSourceRetireReceipt2Packet receipt, string appliedId)
    {
        if (_appliedAcknowledgmentsByRetirement.ContainsKey(receipt.RetirementId))
            throw new InvalidOperationException("Applied acknowledgment must be checked before it is recorded.");
        LinkedListNode<string> node = _appliedAcknowledgmentOrder.AddLast(receipt.RetirementId);
        _appliedAcknowledgmentsByRetirement.Add(receipt.RetirementId, new AppliedAcknowledgment
        {
            Authority = authority, Receipt = Copy(receipt), AppliedId = appliedId, OrderNode = node,
        });
        while (_appliedAcknowledgmentsByRetirement.Count > _options.MaximumReplacements)
        {
            LinkedListNode<string> oldest = _appliedAcknowledgmentOrder.First!;
            _appliedAcknowledgmentOrder.RemoveFirst();
            _appliedAcknowledgmentsByRetirement.Remove(oldest.Value);
        }
    }

    private static bool Matches(AppliedAcknowledgment acknowledgment, ZoneNormalRetirementApplied2Packet applied,
        GatewayNormalReplacementZoneAuthority authority) =>
        SameAuthority(acknowledgment.Authority, authority) && Matches(acknowledgment.Receipt, applied) &&
        acknowledgment.AppliedId == applied.AppliedId;

    private void TouchAppliedAcknowledgment(AppliedAcknowledgment acknowledgment)
    {
        _appliedAcknowledgmentOrder.Remove(acknowledgment.OrderNode);
        _appliedAcknowledgmentOrder.AddLast(acknowledgment.OrderNode);
    }

    private void AddConfirmed(State state)
    {
        string retirementId=state.RetirementId;
        if (_confirmedByRetirement.TryGetValue(retirementId,out ConfirmedClose? existing))
        {
            _confirmedOrder.Remove(existing.OrderNode);
            (existing.RetiredSourceProof as IDisposable)?.Dispose();
            _confirmedByRetirement.Remove(retirementId);
        }
        LinkedListNode<string> node=_confirmedOrder.AddLast(retirementId);
        _confirmedByRetirement.Add(retirementId,new ConfirmedClose { Source=state.Source,Authority=state.Authority,
            Receipt=Copy(state.Receipt!),RetiredSourceProof=state.RetiredGatherCandidateProof!,OrderNode=node,
            NextControlTimestamp=_timestamp() });
    }

    internal bool OnNormalRetirementApplied(ZoneNormalRetirementApplied2Packet applied, GatewayNormalReplacementZoneAuthority authority)
    {
        if (!ZoneSourceRetirePacketValidation.IsValid(applied) || authority is null) return false;
        lock (_gate)
        {
            if (_appliedAcknowledgmentsByRetirement.TryGetValue(applied.RetirementId, out AppliedAcknowledgment? acknowledgment))
            {
                if (!Matches(acknowledgment, applied, authority)) return false;
                TouchAppliedAcknowledgment(acknowledgment);
                return true;
            }
            if (Current(applied.UserId, applied.RetirementId, out State state))
            {
                if (state.Phase is not (GatewayNormalReplacementPhase.AwaitingDisconnectApplied or GatewayNormalReplacementPhase.AwaitingSuccessor or GatewayNormalReplacementPhase.SuccessorInFlight) ||
                    state.Receipt is null || !SameAuthority(state.Authority, authority) || !Matches(state.Receipt, applied) ||
                    state.AppliedId is not null && state.AppliedId != applied.AppliedId) return false;
                state.RetirementApplied = true;
                state.AppliedId = applied.AppliedId;
                state.ConfirmRequeuePending = false;
                AddAppliedAcknowledgment(state.Authority, state.Receipt, applied.AppliedId);
                if (state.Purpose == GatewayNormalRetirementPurpose.Disconnect) TryCompleteDisconnect(state);
                return true;
            }
            if (_confirmedByRetirement.TryGetValue(applied.RetirementId, out ConfirmedClose? confirmed))
            {
                if (!SameAuthority(confirmed.Authority, authority) || !Matches(confirmed.Receipt, applied) ||
                    !_local.IsConfirmedRetirementCurrent(confirmed.Source, confirmed.Receipt, confirmed.RetiredSourceProof)) return false;
                AddAppliedAcknowledgment(confirmed.Authority, confirmed.Receipt, applied.AppliedId);
                _confirmedByRetirement.Remove(applied.RetirementId);
                _confirmedOrder.Remove(confirmed.OrderNode);
                ReleaseZoneCharge(confirmed.Source.ZoneId);
                (confirmed.RetiredSourceProof as IDisposable)?.Dispose();
                return true;
            }
            return false;
        }
    }

    private void ReleaseZoneCharge(string zoneId)
    {
        int zoneCount = _activeByZone.GetValueOrDefault(zoneId);
        if (zoneCount <= 0) throw new InvalidOperationException("Normal replacement zone charge underflow.");
        if (zoneCount == 1) _activeByZone.Remove(zoneId); else _activeByZone[zoneId] = zoneCount - 1;
    }

    private void TryCompleteDisconnect(State state)
    {
        if (!state.RetirementApplied || state.Receipt is null || state.RetiredGatherCandidateProof is null) return;
        // Applied authentication and local completion are separate. Cache hits acknowledge the Zone,
        // while Tick keeps retrying an exact partial local transaction until every fence is released.
        try
        {
            if (!_local.TryCompleteDisconnect(state.Source, state.Receipt, state.RetiredGatherCandidateProof, state.Drain)) return;
        }
        catch { return; }
        _byUser.Remove(state.Source.UserId);
        ReleaseZoneCharge(state.Source.ZoneId);
        (state.RetiredGatherCandidateProof as IDisposable)?.Dispose();
    }

    private bool Current(string userId, string retirementId, out State state) =>
        _byUser.TryGetValue(userId, out state!) && state.RetirementId == retirementId;

    private static RemoteProgressConsumer Consumer(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source) =>
        new(source.UserId, source.AuthSessionId, source.SessionEpoch, source.ConsumerEpoch, source.ConsumerClaimId,
            source.GatewayInstanceId, source.RoutingOwnerFencingToken);

    private static ZoneSourceRetire2Packet SourceRetire(State state) => new()
    {
        SessionId = state.Source.SessionId, UserId = state.Source.UserId, AuthSessionId = state.Source.AuthSessionId,
        SessionEpoch = state.Source.SessionEpoch, ConsumerEpoch = state.Source.ConsumerEpoch,
        ConsumerClaimId = state.Source.ConsumerClaimId, GatewayInstanceId = state.Source.GatewayInstanceId,
        RoutingOwnerFencingToken = state.Source.RoutingOwnerFencingToken, PlacementId = state.Source.PlacementId,
        ZoneId = state.Source.ZoneId, ZoneName = state.Source.ZoneName, ZoneGeneration = state.Source.ZoneGeneration,
        AdmissionAttemptId = state.Source.AdmissionAttemptId, AdmissionPurpose = state.Source.AdmissionPurpose,
        TransferId = state.Source.TransferId, RetirementId = state.RetirementId, RetirementReason = "Close",
        FinalEventSequence = state.FinalEventSequence,
    };

    private static ZoneSourceRetireConfirm2Packet Confirm(ZoneSourceRetireReceipt2Packet receipt) => new()
    {
        SessionId=receipt.SessionId, UserId=receipt.UserId, AuthSessionId=receipt.AuthSessionId, SessionEpoch=receipt.SessionEpoch,
        ConsumerEpoch=receipt.ConsumerEpoch, ConsumerClaimId=receipt.ConsumerClaimId, GatewayInstanceId=receipt.GatewayInstanceId,
        RoutingOwnerFencingToken=receipt.RoutingOwnerFencingToken, PlacementId=receipt.PlacementId, ZoneId=receipt.ZoneId,
        ZoneName=receipt.ZoneName, ZoneGeneration=receipt.ZoneGeneration, AdmissionAttemptId=receipt.AdmissionAttemptId,
        AdmissionPurpose=receipt.AdmissionPurpose, TransferId=receipt.TransferId, RetirementId=receipt.RetirementId,
        RetirementReason=receipt.RetirementReason, FinalEventSequence=receipt.FinalEventSequence, ReceiptId=receipt.ReceiptId,
    };

    private static ZoneSourceRetireReceipt2Packet Copy(ZoneSourceRetireReceipt2Packet receipt) => new()
    {
        SessionId=receipt.SessionId, UserId=receipt.UserId, AuthSessionId=receipt.AuthSessionId, SessionEpoch=receipt.SessionEpoch,
        ConsumerEpoch=receipt.ConsumerEpoch, ConsumerClaimId=receipt.ConsumerClaimId, GatewayInstanceId=receipt.GatewayInstanceId,
        RoutingOwnerFencingToken=receipt.RoutingOwnerFencingToken, PlacementId=receipt.PlacementId, ZoneId=receipt.ZoneId,
        ZoneName=receipt.ZoneName, ZoneGeneration=receipt.ZoneGeneration, AdmissionAttemptId=receipt.AdmissionAttemptId,
        AdmissionPurpose=receipt.AdmissionPurpose, TransferId=receipt.TransferId, RetirementId=receipt.RetirementId,
        RetirementReason=receipt.RetirementReason, FinalEventSequence=receipt.FinalEventSequence, ReceiptId=receipt.ReceiptId,
    };

    private static bool Matches(ZoneSourceRetire2Packet request, ZoneSourceRetireReceipt2Packet receipt) =>
        request.SessionId==receipt.SessionId && request.UserId==receipt.UserId && request.AuthSessionId==receipt.AuthSessionId &&
        request.SessionEpoch==receipt.SessionEpoch && request.ConsumerEpoch==receipt.ConsumerEpoch &&
        request.ConsumerClaimId==receipt.ConsumerClaimId && request.GatewayInstanceId==receipt.GatewayInstanceId &&
        request.RoutingOwnerFencingToken==receipt.RoutingOwnerFencingToken && request.PlacementId==receipt.PlacementId &&
        request.ZoneId==receipt.ZoneId && request.ZoneName==receipt.ZoneName && request.ZoneGeneration==receipt.ZoneGeneration &&
        request.AdmissionAttemptId==receipt.AdmissionAttemptId && request.AdmissionPurpose==receipt.AdmissionPurpose &&
        request.TransferId==receipt.TransferId && request.RetirementId==receipt.RetirementId &&
        request.RetirementReason==receipt.RetirementReason && request.FinalEventSequence==receipt.FinalEventSequence;

    private static bool SameReceipt(ZoneSourceRetireReceipt2Packet left, ZoneSourceRetireReceipt2Packet right) =>
        Matches(new ZoneSourceRetire2Packet
        {
            SessionId=left.SessionId, UserId=left.UserId, AuthSessionId=left.AuthSessionId, SessionEpoch=left.SessionEpoch,
            ConsumerEpoch=left.ConsumerEpoch, ConsumerClaimId=left.ConsumerClaimId, GatewayInstanceId=left.GatewayInstanceId,
            RoutingOwnerFencingToken=left.RoutingOwnerFencingToken, PlacementId=left.PlacementId, ZoneId=left.ZoneId,
            ZoneName=left.ZoneName, ZoneGeneration=left.ZoneGeneration, AdmissionAttemptId=left.AdmissionAttemptId,
            AdmissionPurpose=left.AdmissionPurpose, TransferId=left.TransferId, RetirementId=left.RetirementId,
            RetirementReason=left.RetirementReason, FinalEventSequence=left.FinalEventSequence,
        }, right) && left.ReceiptId == right.ReceiptId;

    private static bool Matches(ZoneSourceRetireReceipt2Packet receipt, ZoneNormalRetirementApplied2Packet applied) =>
        receipt.ProtocolVersion==applied.ProtocolVersion && receipt.SessionId==applied.SessionId && receipt.UserId==applied.UserId &&
        receipt.AuthSessionId==applied.AuthSessionId && receipt.SessionEpoch==applied.SessionEpoch &&
        receipt.ConsumerEpoch==applied.ConsumerEpoch && receipt.ConsumerClaimId==applied.ConsumerClaimId &&
        receipt.GatewayInstanceId==applied.GatewayInstanceId && receipt.RoutingOwnerFencingToken==applied.RoutingOwnerFencingToken &&
        receipt.PlacementId==applied.PlacementId && receipt.ZoneId==applied.ZoneId && receipt.ZoneName==applied.ZoneName &&
        receipt.ZoneGeneration==applied.ZoneGeneration && receipt.AdmissionAttemptId==applied.AdmissionAttemptId &&
        receipt.AdmissionPurpose==applied.AdmissionPurpose && receipt.TransferId==applied.TransferId &&
        receipt.RetirementId==applied.RetirementId && receipt.RetirementReason==applied.RetirementReason &&
        receipt.FinalEventSequence==applied.FinalEventSequence && receipt.ReceiptId==applied.SourceRetireReceiptId;

    private static bool SameSource(GatewayZoneEventRuntime.ActiveAdmissionSnapshot left, GatewayZoneEventRuntime.ActiveAdmissionSnapshot right) =>
        left.CopyCommit().EqualsTuple(right.CopyCommit());

    private static bool SameAuthority(GatewayNormalReplacementZoneAuthority left, GatewayNormalReplacementZoneAuthority right) =>
        left.ZoneManagerId == right.ZoneManagerId && left.ZoneName == right.ZoneName && left.ZoneGeneration == right.ZoneGeneration &&
        ReferenceEquals(left.Peer, right.Peer);

    private static bool ValidAuthority(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source, GatewayNormalReplacementZoneAuthority authority) =>
        authority is not null && authority.ZoneManagerId == source.ZoneId && authority.ZoneName == source.ZoneName &&
        authority.ZoneGeneration == source.ZoneGeneration && ReferenceEquals(authority.Peer, source.ZonePeer);

    private static bool ValidSource(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source) =>
        ZoneEventTransportPacketValidation.IsValid(source.CopyCommit()) && source.ZonePeer is not null;

    private static bool ValidIncoming(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source, GatewayNormalReplacementIncoming incoming) =>
        incoming is not null && incoming.UserId == source.UserId && Text(incoming.SessionId) && CanonicalGuid(incoming.AuthSessionId) &&
        Text(incoming.DesiredZoneName) && incoming.Peer is not null;

    private static bool Text(string? value) => !string.IsNullOrWhiteSpace(value) && System.Text.Encoding.UTF8.GetByteCount(value) <= 128;
    private static bool CanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        List<(GatewayGatherPermitCoordinator.ReplacementDrainLease Drain, IDisposable? Proof)> retained;
        List<IDisposable> confirmed;
        lock (_gate)
        {
            retained = _byUser.Values.Select(value => (value.Drain, value.RetiredGatherCandidateProof as IDisposable)).ToList();
            confirmed=_confirmedByRetirement.Values.Select(value=>value.RetiredSourceProof).OfType<IDisposable>().ToList();
            _byUser.Clear(); _activeByZone.Clear(); _confirmedByRetirement.Clear(); _confirmedOrder.Clear();
            _appliedAcknowledgmentsByRetirement.Clear(); _appliedAcknowledgmentOrder.Clear();
        }
        foreach (var item in retained) { item.Proof?.Dispose(); item.Drain.Dispose(); }
        foreach (IDisposable proof in confirmed) proof.Dispose();
    }
}
