using System.Collections.Concurrent;
using Seamless.Progression;

namespace GatewayServer;

/// <summary>Production boundary for the canonical placement HTTP operations.</summary>
internal interface IRemoteZonePlacementTransport
{
    Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest request, CancellationToken cancellationToken);
    Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest request, CancellationToken cancellationToken);
    Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest request, CancellationToken cancellationToken);
    Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest request, CancellationToken cancellationToken);
    Task<ZonePlacementResponse> OrphanCloseAsync(OrphanPlacementCloseRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ZonePlacementResponse { Outcome = "Unavailable", PlacementId = request?.PlacementId ?? string.Empty });
    Task<ZonePlacementResponse> SwitchAsync(ZonePlacementSwitchRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ZonePlacementResponse { Outcome = "Unavailable", PlacementId = request?.Destination?.PlacementId ?? string.Empty });
}

/// <summary>Uses the bounded production HTTP client; tests may supply a deterministic transport.</summary>
internal sealed class NormalZonePlacementTransport(NormalProgressClient client) : IRemoteZonePlacementTransport
{
    private readonly NormalProgressClient _client = client ?? throw new ArgumentNullException(nameof(client));
    public Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest request, CancellationToken cancellationToken) => _client.PreparePlacementAsync(request, cancellationToken);
    public Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest request, CancellationToken cancellationToken) => _client.ActivatePlacementAsync(request, cancellationToken);
    public Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest request, CancellationToken cancellationToken) => _client.CancelPreparedPlacementAsync(request, cancellationToken);
    public Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest request, CancellationToken cancellationToken) => _client.ClosePlacementAsync(request, cancellationToken);
    public Task<ZonePlacementResponse> OrphanCloseAsync(OrphanPlacementCloseRequest request, CancellationToken cancellationToken) => _client.OrphanClosePlacementAsync(request, cancellationToken);
    public Task<ZonePlacementResponse> SwitchAsync(ZonePlacementSwitchRequest request, CancellationToken cancellationToken) => _client.SwitchPlacementAsync(request, cancellationToken);
}

internal enum RemoteZonePlacementOperation { Prepare, Activate, CancelPrepared, CloseZeroEvents, CloseNormal }
internal enum RemoteZonePlacementState { PreparePending, ActivatePending, AwaitZoneReady, Active, CancelPreparedPending, CloseZeroEventPending, CloseNormalPending, CloseSucceededAwaitReceipt, RecoveryRequired }

/// <summary>One frozen placement identity. Consumer is the credential for this one HTTP operation only.</summary>
internal sealed record RemoteZonePlacementAttempt(RemoteProgressConsumer Consumer, string ZoneManagerId, long ZoneGeneration,
    string ZoneName, string PlacementId, long AttemptGeneration, bool PrepareOnly, RemoteZonePlacementOperation Operation,
    long FinalEventSequence = -1)
{
    internal ZonePlacementRequest Request => new()
    {
        ProtocolVersion = 2, UserId = Consumer.UserId, SessionEpoch = Consumer.SessionEpoch, AuthSessionId = Consumer.AuthSessionId,
        ConsumerEpoch = Consumer.ConsumerEpoch, ConsumerClaimId = Consumer.ConsumerClaimId, GatewayInstanceId = Consumer.GatewayInstanceId,
        RoutingOwnerFencingToken = Consumer.RoutingOwnerFencingToken, PlacementId = PlacementId, ZoneId = ZoneManagerId, ZoneName = ZoneName,
    };
    internal PreparedPlacementCancelRequest CancelRequest => new()
    {
        ProtocolVersion = 2, UserId = Consumer.UserId, SessionEpoch = Consumer.SessionEpoch, AuthSessionId = Consumer.AuthSessionId,
        ConsumerEpoch = Consumer.ConsumerEpoch, ConsumerClaimId = Consumer.ConsumerClaimId, GatewayInstanceId = Consumer.GatewayInstanceId,
        RoutingOwnerFencingToken = Consumer.RoutingOwnerFencingToken, PlacementId = PlacementId, ZoneId = ZoneManagerId,
    };
}

internal sealed record RemoteZonePlacementCompletion(RemoteZonePlacementAttempt Attempt, string Outcome, bool Prepared, bool Activated)
{
    internal bool IsReady => Attempt.Operation == RemoteZonePlacementOperation.Activate && Outcome == "Ok" && Prepared && Activated;
}

/// <summary>Zone proof required before a final-sequence-zero close is allowed.</summary>
internal sealed record RemoteZonePlacementCleanedZeroEventsProof(bool CreateNewSucceeded, bool EventPathNeverOpened,
    bool LocalSealCloseSucceeded, bool StorageUnknown, bool ExistingJournal, bool CleanupUnknown)
{
    internal bool IsClean => CreateNewSucceeded && EventPathNeverOpened && LocalSealCloseSucceeded && !StorageUnknown && !ExistingJournal && !CleanupUnknown;
}

/// <summary>
/// State-owning placement bridge. User/auth/session/zone/name/generation/prepare-only/UUID never change within one
/// placement entry. The exact transfer activation boundary may atomically replace an idle Active source entry with
/// its exact Active destination entry. A caller that has re-verified the same admission may otherwise refresh only
/// the HTTP consumer credential for the next operation.
/// Worker permits remain held until the host's main-loop completion callback calls ReleaseCompletion.
/// </summary>
internal sealed class RemoteZonePlacementAdmissionBridge : IDisposable
{
    private sealed class Entry
    {
        internal required string UserId;
        internal required string AuthSessionId;
        internal required long SessionEpoch;
        internal required string ZoneManagerId;
        internal required long ZoneGeneration;
        internal required string ZoneName;
        internal required bool PrepareOnly;
        internal required string PlacementId;
        internal required RemoteProgressConsumer CurrentConsumer;
        internal RemoteZonePlacementState State = RemoteZonePlacementState.PreparePending;
        internal long NextGeneration;
        internal long ActiveGeneration;
        internal bool InFlight;
        internal bool CompletionQueued;
        internal bool CleanupConfirmed;
        internal bool PendingCharged = true;
        internal long NormalCloseFinalSequence = -1;
    }

    private readonly IRemoteZonePlacementTransport _transport;
    private readonly int _maximumSessions;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> _retiredProofTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<RemoteZonePlacementCompletion> _completions = new();
    private int _inFlight;
    private int _pendingEntries;
    private int _disposed;

    /// <summary>Owner-bound same-process proof of strict HTTP Close Ok plus the exact Zone receipt.</summary>
    internal sealed class RetiredProof : IDisposable
    {
        private RemoteZonePlacementAdmissionBridge? _owner;
        private readonly Guid _token;
        private RetiredProof(RemoteZonePlacementAdmissionBridge owner, Guid token, RemoteZonePlacementAttempt closeAttempt,
            long finalEventSequence, string receiptId)
        { _owner = owner; _token = token; CloseAttempt = closeAttempt; FinalEventSequence = finalEventSequence; ReceiptId = receiptId; }
        internal static RetiredProof Issue(RemoteZonePlacementAdmissionBridge owner, Guid token,
            RemoteZonePlacementAttempt closeAttempt, long finalEventSequence, string receiptId)
        {
            if (!owner.IsRetiredProofCurrent(closeAttempt.PlacementId, token))
                throw new InvalidOperationException("Placement retirement proof token is not current.");
            return new RetiredProof(owner, token, closeAttempt, finalEventSequence, receiptId);
        }
        internal RemoteZonePlacementAttempt CloseAttempt { get; }
        internal long FinalEventSequence { get; }
        internal string ReceiptId { get; }
        internal bool IsCurrent => Volatile.Read(ref _owner)?.IsRetiredProofCurrent(CloseAttempt.PlacementId, _token) == true;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseRetiredProof(CloseAttempt.PlacementId, _token);
    }

    internal RemoteZonePlacementAdmissionBridge(IRemoteZonePlacementTransport transport, int maximumSessions = 32)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        if (maximumSessions is < 1 or > 32768) throw new ArgumentOutOfRangeException(nameof(maximumSessions));
        _maximumSessions = maximumSessions;
    }

    internal int OutstandingOperations => Volatile.Read(ref _inFlight);
    internal int QueuedCompletions => _completions.Count;
    internal int PendingEntries { get { lock (_gate) return _pendingEntries; } }

    internal bool TryCreateAttempt(RemoteProgressConsumer consumer, string zoneManagerId, long zoneGeneration, string zoneName,
        bool prepareOnly, out RemoteZonePlacementAttempt? attempt)
    {
        attempt = null;
        if (Volatile.Read(ref _disposed) != 0 || !ValidConsumer(consumer) || !CanonicalZoneManagerId(zoneManagerId) || zoneGeneration <= 0 || !ValidText(zoneName)) return false;
        lock (_gate)
        {
            bool consumerChanged = false;
            if (!_entries.TryGetValue(consumer.AuthSessionId, out Entry? entry))
            {
                if (_pendingEntries >= _maximumSessions) return false;
                entry = new Entry { UserId = consumer.UserId, AuthSessionId = consumer.AuthSessionId, SessionEpoch = consumer.SessionEpoch,
                    ZoneManagerId = zoneManagerId, ZoneGeneration = zoneGeneration, ZoneName = zoneName, PrepareOnly = prepareOnly,
                    PlacementId = Guid.NewGuid().ToString("D"), CurrentConsumer = consumer };
                _entries.Add(entry.AuthSessionId, entry);
                _pendingEntries++;
            }
            else if (!SameIdentity(entry, consumer, zoneManagerId, zoneGeneration, zoneName, prepareOnly)) return false;
            consumerChanged = !SameConsumer(entry.CurrentConsumer, consumer);

            if (entry.State == RemoteZonePlacementState.Active && consumerChanged)
            {
                // A re-hello that acquired a new ownership fence resumes the existing immutable placement UUID
                // from Prepare.  It does not close or replace the active record, because its event journal may
                // already exist and only the Progress service can authoritatively accept this phase retry.
                if (!TryTransitionState(entry, RemoteZonePlacementState.PreparePending)) return false;
            }
            entry.CurrentConsumer = consumer;
            if (entry.InFlight || entry.CompletionQueued || entry.State is RemoteZonePlacementState.AwaitZoneReady or RemoteZonePlacementState.Active or RemoteZonePlacementState.CloseSucceededAwaitReceipt or RemoteZonePlacementState.RecoveryRequired) return false;
            if (entry.NextGeneration == long.MaxValue) { SetState(entry, RemoteZonePlacementState.RecoveryRequired); return false; }
            RemoteZonePlacementOperation operation = entry.State switch
            {
                RemoteZonePlacementState.PreparePending => RemoteZonePlacementOperation.Prepare,
                RemoteZonePlacementState.ActivatePending => RemoteZonePlacementOperation.Activate,
                RemoteZonePlacementState.CancelPreparedPending => RemoteZonePlacementOperation.CancelPrepared,
                RemoteZonePlacementState.CloseZeroEventPending => RemoteZonePlacementOperation.CloseZeroEvents,
                RemoteZonePlacementState.CloseNormalPending => RemoteZonePlacementOperation.CloseNormal,
                _ => throw new InvalidOperationException("Unreachable placement state."),
            };
            attempt = new RemoteZonePlacementAttempt(entry.CurrentConsumer, entry.ZoneManagerId, entry.ZoneGeneration, entry.ZoneName,
                entry.PlacementId, ++entry.NextGeneration, entry.PrepareOnly, operation,
                operation == RemoteZonePlacementOperation.CloseNormal ? entry.NormalCloseFinalSequence : -1);
            return true;
        }
    }

    internal bool TryMarkZoneReady(RemoteZonePlacementAttempt attempt)
    {
        if (attempt is null) return false;
        lock (_gate)
        {
            if (!CurrentEntry(attempt, out Entry entry) || entry.State != RemoteZonePlacementState.AwaitZoneReady) return false;
            SetState(entry, RemoteZonePlacementState.Active);
            return true;
        }
    }

    /// <summary>
    /// Replaces the bridge's exact active source C2 after the transfer switch has durably activated its
    /// exact destination C2. No in-flight or pending operation may be rewritten across this boundary.
    /// </summary>
    internal bool TryAdoptTransferredActive(RemoteProgressConsumer consumer,
        ZoneAdmissionCommitted2Packet source, ZoneAdmissionCommitted2Packet destination)
    {
        if (Volatile.Read(ref _disposed) != 0 || !ValidConsumer(consumer) || !ZoneEventTransportPacketValidation.IsValid(source) ||
            !ZoneEventTransportPacketValidation.IsValid(destination) || destination.AdmissionPurpose != "Transfer" ||
            !CanonicalGuid(destination.TransferId) || source.PlacementId == destination.PlacementId ||
            source.SessionId != destination.SessionId ||
            !MatchesConsumer(source, consumer) || !MatchesConsumer(destination, consumer))
            return false;
        lock (_gate)
        {
            if (!_entries.TryGetValue(consumer.AuthSessionId, out Entry? entry) ||
                entry.State != RemoteZonePlacementState.Active || entry.InFlight || entry.CompletionQueued || entry.PrepareOnly ||
                !SameConsumer(entry.CurrentConsumer, consumer) || !MatchesEntry(entry, source))
                return false;
            _entries[entry.AuthSessionId] = new Entry
            {
                UserId = destination.UserId,
                AuthSessionId = destination.AuthSessionId,
                SessionEpoch = destination.SessionEpoch,
                ZoneManagerId = destination.ZoneId,
                ZoneGeneration = destination.ZoneGeneration,
                ZoneName = destination.ZoneName,
                PrepareOnly = false,
                PlacementId = destination.PlacementId,
                CurrentConsumer = consumer,
                State = RemoteZonePlacementState.Active,
                PendingCharged = false,
            };
            return true;
        }
    }

    /// <summary>残留 placement の単発 orphan-close。entry/state には触れず、呼び出し側の fencing をそのまま使う。</summary>
    internal Task<ZonePlacementResponse> OrphanClosePlacementAsync(OrphanPlacementCloseRequest request, CancellationToken ct)
        => _transport.OrphanCloseAsync(request, ct);

    /// <summary>Only explicit clean CreateNew/seal proof may schedule Close(finalSequence: 0).</summary>
    internal bool TryBeginCleanedZeroEventsClose(RemoteProgressConsumer consumer, string zoneManagerId, long zoneGeneration,
        string zoneName, RemoteZonePlacementCleanedZeroEventsProof proof, out RemoteZonePlacementAttempt? attempt)
    {
        attempt = null;
        if (proof is null || !ValidConsumer(consumer) || !CanonicalZoneManagerId(zoneManagerId) || zoneGeneration <= 0 || !ValidText(zoneName)) return false;
        lock (_gate)
        {
            if (!_entries.TryGetValue(consumer.AuthSessionId, out Entry? entry) || !SameIdentity(entry, consumer, zoneManagerId, zoneGeneration, zoneName, entry.PrepareOnly)) return false;
            if (entry.InFlight || entry.CompletionQueued || entry.State is not (RemoteZonePlacementState.AwaitZoneReady or RemoteZonePlacementState.Active)) return false;
            if (!proof.IsClean)
            {
                if (!TryTransitionState(entry, RemoteZonePlacementState.RecoveryRequired)) return false;
                entry.CurrentConsumer = consumer;
                return false;
            }
            if (!TryTransitionState(entry, RemoteZonePlacementState.CloseZeroEventPending)) return false;
            entry.CurrentConsumer = consumer;
        }
        return TryCreateAttempt(consumer, zoneManagerId, zoneGeneration, zoneName, false, out attempt);
    }

    /// <summary>Freezes a normal active-placement Close body after the Zone has sealed its final event sequence.</summary>
    internal bool TryBeginNormalClose(RemoteProgressConsumer drainConsumer, string zoneManagerId, long zoneGeneration,
        string zoneName, long finalEventSequence, out RemoteZonePlacementAttempt? attempt)
    {
        attempt = null;
        if (!ValidConsumer(drainConsumer) || !CanonicalZoneManagerId(zoneManagerId) || zoneGeneration <= 0 || !ValidText(zoneName) || finalEventSequence < 0)
            return false;
        lock (_gate)
        {
            if (!_entries.TryGetValue(drainConsumer.AuthSessionId, out Entry? entry) ||
                !SameIdentity(entry, drainConsumer, zoneManagerId, zoneGeneration, zoneName, entry.PrepareOnly) ||
                entry.InFlight || entry.CompletionQueued || entry.State != RemoteZonePlacementState.Active)
                return false;
            if (!TryTransitionState(entry, RemoteZonePlacementState.CloseNormalPending)) return false;
            entry.CurrentConsumer = drainConsumer;
            entry.NormalCloseFinalSequence = finalEventSequence;
        }
        return TryCreateAttempt(drainConsumer, zoneManagerId, zoneGeneration, zoneName, false, out attempt);
    }

    internal bool TryGetState(string authSessionId, out RemoteZonePlacementState state, out string? placementId)
    {
        lock (_gate)
            if (_entries.TryGetValue(authSessionId, out Entry? entry)) { state = entry.State; placementId = entry.PlacementId; return true; }
        state = default; placementId = null; return false;
    }

    /// <summary>Only the Gateway's exact Zone receipt may retire a close that the Progress service already accepted.</summary>
    internal bool TryRetireCleanedZeroEventsClose(RemoteZonePlacementAttempt attempt)
    {
        if (attempt is null) return false;
        lock (_gate)
        {
            if (!CurrentEntry(attempt, out Entry entry) || entry.InFlight || entry.CompletionQueued ||
                entry.State != RemoteZonePlacementState.CloseSucceededAwaitReceipt)
                return false;
            RemoveEntry(entry);
            return true;
        }
    }

    internal bool TryRetireNormalClose(RemoteZonePlacementAttempt attempt, long finalEventSequence, string receiptId,
        out RetiredProof? proof)
    {
        proof = null;
        if (attempt is null || attempt.Operation != RemoteZonePlacementOperation.CloseNormal || finalEventSequence < 0 ||
            !CanonicalGuid(receiptId)) return false;
        lock (_gate)
        {
            if (!CurrentEntry(attempt, out Entry entry) || entry.InFlight || entry.CompletionQueued ||
                entry.State != RemoteZonePlacementState.CloseSucceededAwaitReceipt || entry.NormalCloseFinalSequence != finalEventSequence)
                return false;
            RemoveEntry(entry);
            Guid token = Guid.NewGuid();
            _retiredProofTokens.Add(entry.PlacementId, token);
            proof = RetiredProof.Issue(this, token, attempt, finalEventSequence, receiptId);
            return true;
        }
    }

    private bool IsRetiredProofCurrent(string placementId, Guid token)
    {
        lock (_gate) return Volatile.Read(ref _disposed) == 0 && _retiredProofTokens.TryGetValue(placementId, out Guid current) && current == token;
    }

    private void ReleaseRetiredProof(string placementId, Guid token)
    {
        lock (_gate)
            if (_retiredProofTokens.TryGetValue(placementId, out Guid current) && current == token)
                _retiredProofTokens.Remove(placementId);
    }

    internal bool TryBegin(RemoteZonePlacementAttempt attempt, CancellationToken cancellationToken)
    {
        if (attempt is null || Volatile.Read(ref _disposed) != 0) return false;
        lock (_gate)
        {
            if (!CurrentEntry(attempt, out Entry entry) || entry.InFlight || entry.CompletionQueued ||
                attempt.AttemptGeneration != entry.NextGeneration || !SameConsumer(entry.CurrentConsumer, attempt.Consumer) || !OperationMatches(entry.State, attempt.Operation) ||
                _inFlight >= _maximumSessions) return false;
            entry.InFlight = true; entry.ActiveGeneration = attempt.AttemptGeneration; Interlocked.Increment(ref _inFlight);
        }
        _ = RunAsync(attempt, cancellationToken);
        return true;
    }

    internal bool TryDequeue(out RemoteZonePlacementCompletion? completion) => _completions.TryDequeue(out completion);

    /// <summary>Call from the host callback finally block, after every validation/side-effect path.</summary>
    internal void ReleaseCompletion(RemoteZonePlacementCompletion completion)
    {
        if (completion is null) return;
        bool release = false;
        lock (_gate)
        {
            if (CurrentEntry(completion.Attempt, out Entry entry) && entry.ActiveGeneration == completion.Attempt.AttemptGeneration && entry.CompletionQueued)
            {
                entry.CompletionQueued = false; release = true;
                if (entry.CleanupConfirmed) RemoveEntry(entry);
            }
        }
        if (release) Interlocked.Decrement(ref _inFlight);
    }

    internal bool TryAccept(RemoteZonePlacementCompletion completion)
    {
        if (completion is null || !completion.IsReady) return false;
        lock (_gate)
            return CurrentEntry(completion.Attempt, out Entry entry) && entry.State == RemoteZonePlacementState.AwaitZoneReady &&
                entry.ActiveGeneration == completion.Attempt.AttemptGeneration && entry.CompletionQueued && SameConsumer(entry.CurrentConsumer, completion.Attempt.Consumer);
    }

    /// <summary>AwaitReady, Active and RecoveryRequired records deliberately retain their placement UUID.</summary>
    internal void Forget(RemoteProgressConsumer consumer)
    {
        lock (_gate)
            if (_entries.TryGetValue(consumer.AuthSessionId, out Entry? entry) && SameConsumer(entry.CurrentConsumer, consumer) &&
                !entry.InFlight && !entry.CompletionQueued && entry.CleanupConfirmed) RemoveEntry(entry);
    }

    private async Task RunAsync(RemoteZonePlacementAttempt attempt, CancellationToken cancellationToken)
    {
        string outcome = "Unavailable"; bool prepared = false, activated = false;
        try
        {
            ZonePlacementResponse response = attempt.Operation switch
            {
                RemoteZonePlacementOperation.Prepare => await _transport.PrepareAsync(attempt.Request, cancellationToken).ConfigureAwait(false),
                RemoteZonePlacementOperation.Activate => await _transport.ActivateAsync(attempt.Request, cancellationToken).ConfigureAwait(false),
                RemoteZonePlacementOperation.CancelPrepared => await _transport.CancelPreparedAsync(attempt.CancelRequest, cancellationToken).ConfigureAwait(false),
                RemoteZonePlacementOperation.CloseZeroEvents => await _transport.CloseAsync(new ZonePlacementCloseRequest { Placement = attempt.Request, FinalSequence = 0 }, cancellationToken).ConfigureAwait(false),
                RemoteZonePlacementOperation.CloseNormal => await _transport.CloseAsync(new ZonePlacementCloseRequest { Placement = attempt.Request, FinalSequence = attempt.FinalEventSequence }, cancellationToken).ConfigureAwait(false),
                _ => throw new InvalidOperationException("Unreachable placement operation."),
            };
            if (ValidResponse(response, attempt.PlacementId))
            {
                outcome = response.Outcome;
                prepared = attempt.Operation != RemoteZonePlacementOperation.Prepare || outcome == "Ok";
                activated = attempt.Operation == RemoteZonePlacementOperation.Activate && outcome == "Ok";
            }
        }
        catch (OperationCanceledException) { outcome = "Canceled"; }
        catch { outcome = "Unavailable"; }
        finally
        {
            bool queue = false;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) == 0 && CurrentEntry(attempt, out Entry entry) && entry.ActiveGeneration == attempt.AttemptGeneration && entry.InFlight)
                {
                    entry.InFlight = false; entry.CompletionQueued = true; TransitionAfterOperation(entry, attempt.Operation, outcome); queue = true;
                }
            }
            if (queue) _completions.Enqueue(new RemoteZonePlacementCompletion(attempt, outcome, prepared, activated));
            else Interlocked.Decrement(ref _inFlight);
        }
    }

    private void TransitionAfterOperation(Entry entry, RemoteZonePlacementOperation operation, string outcome)
    {
        bool retryable = outcome is "Busy" or "Unavailable" or "Canceled";
        switch (operation)
        {
            case RemoteZonePlacementOperation.Prepare:
                if (outcome == "Ok") SetState(entry, entry.PrepareOnly ? RemoteZonePlacementState.CancelPreparedPending : RemoteZonePlacementState.ActivatePending);
                else if (!retryable) SetState(entry, RemoteZonePlacementState.RecoveryRequired);
                break;
            case RemoteZonePlacementOperation.Activate:
                if (outcome == "Ok") SetState(entry, RemoteZonePlacementState.AwaitZoneReady);
                else if (!retryable) SetState(entry, RemoteZonePlacementState.CancelPreparedPending);
                break;
            case RemoteZonePlacementOperation.CancelPrepared:
                if (outcome == "Ok") entry.CleanupConfirmed = true;
                // Busy is a definite no-op at the service and may retry this exact cancel. Transport loss or any
                // other cancel response is ambiguous with respect to the prepared row, so recovery must retain it.
                else if (outcome != "Busy") SetState(entry, RemoteZonePlacementState.RecoveryRequired);
                break;
            case RemoteZonePlacementOperation.CloseZeroEvents:
                // The HTTP service has accepted the close, but the Zone has not yet confirmed the matching
                // Ack receipt.  Retiring here would lose the bounded tombstone if that receipt is dropped.
                if (outcome == "Ok") SetState(entry, RemoteZonePlacementState.CloseSucceededAwaitReceipt);
                else if (retryable) SetState(entry, RemoteZonePlacementState.CloseZeroEventPending);
                else SetState(entry, RemoteZonePlacementState.RecoveryRequired);
                break;
            case RemoteZonePlacementOperation.CloseNormal:
                if (outcome == "Ok") SetState(entry, RemoteZonePlacementState.CloseSucceededAwaitReceipt);
                else if (retryable || outcome == "ConsumerSuperseded") SetState(entry, RemoteZonePlacementState.CloseNormalPending);
                else SetState(entry, RemoteZonePlacementState.RecoveryRequired);
                break;
        }
    }

    private bool TryTransitionState(Entry entry, RemoteZonePlacementState state)
    {
        bool pending = IsPending(state);
        if (!entry.PendingCharged && pending)
        {
            if (_pendingEntries >= _maximumSessions) return false;
            _pendingEntries++;
        }
        else if (entry.PendingCharged && !pending)
        {
            if (_pendingEntries <= 0) throw new InvalidOperationException("Placement pending charge underflow.");
            _pendingEntries--;
        }
        entry.PendingCharged = pending;
        entry.State = state;
        return true;
    }

    private void SetState(Entry entry, RemoteZonePlacementState state)
    {
        if (!TryTransitionState(entry, state)) throw new InvalidOperationException("Placement pending capacity was not reserved.");
    }

    private void RemoveEntry(Entry entry)
    {
        if (!_entries.Remove(entry.AuthSessionId) || !entry.PendingCharged) return;
        if (_pendingEntries <= 0) throw new InvalidOperationException("Placement pending charge underflow.");
        _pendingEntries--;
        entry.PendingCharged = false;
    }

    private static bool IsPending(RemoteZonePlacementState state) => state is not (RemoteZonePlacementState.AwaitZoneReady or RemoteZonePlacementState.Active);
    private static bool OperationMatches(RemoteZonePlacementState state, RemoteZonePlacementOperation operation) => (state, operation) switch
    {
        (RemoteZonePlacementState.PreparePending, RemoteZonePlacementOperation.Prepare) => true,
        (RemoteZonePlacementState.ActivatePending, RemoteZonePlacementOperation.Activate) => true,
        (RemoteZonePlacementState.CancelPreparedPending, RemoteZonePlacementOperation.CancelPrepared) => true,
        (RemoteZonePlacementState.CloseZeroEventPending, RemoteZonePlacementOperation.CloseZeroEvents) => true,
        (RemoteZonePlacementState.CloseNormalPending, RemoteZonePlacementOperation.CloseNormal) => true,
        _ => false,
    };

    private static bool SameIdentity(Entry entry, RemoteProgressConsumer consumer, string zoneId, long zoneGeneration, string zoneName, bool prepareOnly) =>
        entry.UserId == consumer.UserId && entry.AuthSessionId == consumer.AuthSessionId && entry.SessionEpoch == consumer.SessionEpoch &&
        entry.ZoneManagerId == zoneId && entry.ZoneGeneration == zoneGeneration && entry.ZoneName == zoneName && entry.PrepareOnly == prepareOnly;
    private static bool MatchesEntry(Entry entry, ZoneAdmissionCommitted2Packet packet) =>
        entry.UserId == packet.UserId && entry.AuthSessionId == packet.AuthSessionId && entry.SessionEpoch == packet.SessionEpoch &&
        entry.PlacementId == packet.PlacementId && entry.ZoneManagerId == packet.ZoneId &&
        entry.ZoneGeneration == packet.ZoneGeneration && entry.ZoneName == packet.ZoneName;
    private static bool MatchesConsumer(ZoneAdmissionCommitted2Packet packet, RemoteProgressConsumer consumer) =>
        packet.UserId == consumer.UserId && packet.AuthSessionId == consumer.AuthSessionId &&
        packet.SessionEpoch == consumer.SessionEpoch && packet.ConsumerEpoch == consumer.ConsumerEpoch &&
        packet.ConsumerClaimId == consumer.ConsumerClaimId && packet.GatewayInstanceId == consumer.GatewayInstanceId &&
        packet.RoutingOwnerFencingToken == consumer.RoutingOwnerFencingToken;
    private bool CurrentEntry(RemoteZonePlacementAttempt attempt, out Entry entry) => _entries.TryGetValue(attempt.Consumer.AuthSessionId, out entry!) &&
        entry.PlacementId == attempt.PlacementId && entry.UserId == attempt.Consumer.UserId && entry.SessionEpoch == attempt.Consumer.SessionEpoch &&
        entry.ZoneManagerId == attempt.ZoneManagerId && entry.ZoneGeneration == attempt.ZoneGeneration && entry.ZoneName == attempt.ZoneName && entry.PrepareOnly == attempt.PrepareOnly;
    private static bool SameConsumer(RemoteProgressConsumer left, RemoteProgressConsumer right) => left == right;
    private static bool ValidResponse(ZonePlacementResponse? response, string placementId) => response is not null && response.PlacementId == placementId && response.Outcome is "Ok" or "InvalidInput" or "Busy" or "Unavailable" or "PlayerNotRegistered" or "SessionExpired" or "ConsumerSuperseded" or "ZoneIdentityMismatch" or "IdempotencyConflict" or "InvalidPlacement" or "ActivePlacementExists" or "FinalSequenceTooLow";
    private static bool ValidConsumer(RemoteProgressConsumer value) => ValidText(value.UserId) && CanonicalGuid(value.AuthSessionId) && value.SessionEpoch > 0 && value.ConsumerEpoch > 0 && CanonicalGuid(value.ConsumerClaimId) && ValidText(value.GatewayInstanceId) && value.RoutingOwnerFencingToken > 0;
    private static bool ValidText(string? value) => !string.IsNullOrWhiteSpace(value) && System.Text.Encoding.UTF8.GetByteCount(value) <= 128;
    private static bool CanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid parsed) && parsed != Guid.Empty && parsed.ToString("D") == value;
    // ZoneManager が発番する zone id は "N" 形式。テストの固定値は "D" なので両方を正準として受ける。
    private static bool CanonicalZoneManagerId(string? value) =>
        CanonicalGuid(value) || (Guid.TryParseExact(value, "N", out Guid parsed) && parsed != Guid.Empty && parsed.ToString("N") == value);
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        int queuedPermits = 0;
        lock (_gate)
        {
            foreach (Entry entry in _entries.Values)
            {
                if (!entry.CompletionQueued) continue;
                entry.CompletionQueued = false;
                queuedPermits++;
            }
            _retiredProofTokens.Clear();
            _entries.Clear();
            _pendingEntries = 0;
        }
        while (queuedPermits-- > 0) Interlocked.Decrement(ref _inFlight);
    }
}
