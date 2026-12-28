using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace Seamless.ZoneProgress
{
    public interface IZoneOutboxOwnershipLeaseProvider { IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode); }
    /// <summary>Optional test seam; production lease providers do not need to implement it.</summary>
    public interface IZoneOutboxRuntimeWriteFaultProvider { IZoneOutboxWriteFaultInjector GetWriteFaultInjector(ZoneOutboxIdentity identity, ZonePlacementOpenMode mode); }
    internal interface IZoneLifecycleAuthorityRuntimeWriteFaultProvider { IZoneLifecycleAuthorityWriteFaultInjector GetLifecycleWriteFaultInjector(ZoneOutboxIdentity identity, ZonePlacementOpenMode mode); }
    /// <summary>Optional test seam; production providers use the outbox default UUID source.</summary>
    internal interface IZoneOutboxRuntimeUuidSourceProvider { IZoneOutboxUuidSource GetUuidSource(ZoneOutboxIdentity identity, ZonePlacementOpenMode mode); }
    public enum ZonePlacementOutboxState { Opening, Active, SealRequested, Draining, CloseEligible, Faulted, ShutdownReady, Closed }
    public enum ZonePlacementOpenMode { CreateNew, OpenExisting }
    public enum ZonePlacementOutboxReservationTicketState { Reserved, Committed, Canceled, ShutdownFaulted }
    internal enum ZoneOperationPermitTicketState { Reserved, ReleasePending, Released, Faulted }
    internal enum ZoneNormalCloseStartResult { Rejected, Deferred, PersistPending }
    public enum ZonePlacementOutboxCompletionKind { OpenSucceeded, LifecycleAuthorityPersisted, DurableEnqueued, PersistedButFenced, ReadOldestPending, TransportProofRefreshed, TransportProofRefreshUnavailable, TerminalAcknowledged, Sealed, CloseEligible, SourceRetired, ReservationCanceled, OperationPermitReleased, Faulted, ShutdownReady, WorkerStopped, LifecycleRecoveryBootstrapOfferRefreshed, LifecycleRecoveryBootstrapOfferRefreshUnavailable, LifecycleRecoveryClaimAcknowledged, LifecycleRecoveryClaimRejected, LifecycleRecoveryBootstrapPrepared, LifecycleRecoveryBootstrapEntered, LifecycleRecoveryBootstrapEnterRejected, LifecycleRecoveryTypedClaimApplied, LifecycleRecoveryTypedClaimRejected, LifecycleRecoveryProofRefreshed, LifecycleRecoveryProofRefreshUnavailable, LifecycleRecoveryCompleted }

    internal enum ZoneLifecycleRecoveryBootstrapPreparedKind { Recoverable, TerminalCleanup }

    /// <summary>Opaque storage-only recovery capability. Only its issuing runtime and placement may enter it.</summary>
    internal sealed class ZoneLifecycleRecoveryBootstrapPrepared
    {
        internal ZoneLifecycleRecoveryBootstrapPrepared(ZonePlacementOutboxRuntime owner, Placement placement,
            ZoneLifecycleAuthorityHandle authority, ZoneLifecycleRecoveryBootstrapPreparedKind kind)
        {
            Owner = owner ?? throw new ArgumentNullException(nameof(owner));
            Placement = placement ?? throw new ArgumentNullException(nameof(placement));
            Authority = authority ?? throw new ArgumentNullException(nameof(authority));
            Kind = kind;
        }

        internal ZonePlacementOutboxRuntime Owner { get; }
        internal Placement Placement { get; }
        internal ZoneLifecycleAuthorityHandle Authority { get; }
        internal ZoneLifecycleRecoveryBootstrapPreparedKind Kind { get; }
        internal bool EnterAccepted { get; set; }
    }

    public sealed class ZonePlacementOutboxCompletion
    {
        internal ZonePlacementOutboxCompletion(string id, ZonePlacementOutboxCompletionKind kind, ZoneProgressEvent value, byte[] bytes, ZoneOutboxLeaseProof proof, Exception error, Ticket ticket, Action<ZonePlacementOutboxCompletion> callback, ZoneLifecycleAuthorityHandle authority = null, ZoneLifecycleMetadataRetirementOwnership retirementOwnership = null, ZoneLifecycleRecoveryBootstrapPrepared recoveryBootstrapPrepared = null)
        { PlacementId = id; Kind = kind; Event = value; _bytes = Copy(bytes); LeaseProof = proof; Error = error; Ticket = ticket; Callback = callback; Authority = authority; _retirementOwnership = retirementOwnership; RecoveryBootstrapPrepared = recoveryBootstrapPrepared; }
        public string PlacementId { get; private set; }
        public ZonePlacementOutboxCompletionKind Kind { get; private set; }
        public ZoneProgressEvent Event { get; private set; }
        public byte[] TransportBytes { get { return Copy(_bytes); } }
        public Exception Error { get; private set; }
        public ZoneOutboxLeaseProof LeaseProof { get; private set; }
        internal Ticket Ticket { get; private set; }
        internal Action<ZonePlacementOutboxCompletion> Callback { get; private set; }
        internal ZoneLifecycleAuthorityHandle Authority { get; private set; }
        internal ZoneLifecycleRecoveryBootstrapPrepared RecoveryBootstrapPrepared { get; private set; }
        private ZoneLifecycleMetadataRetirementOwnership _retirementOwnership;
        internal ZoneLifecycleMetadataRetirementOwnership TakeLifecycleRetirementOwnership()
        {
            ZoneLifecycleMetadataRetirementOwnership result = _retirementOwnership; _retirementOwnership = null; return result;
        }
        internal void DisposeUnclaimedLifecycleRetirementOwnership()
        { _retirementOwnership?.Dispose(); _retirementOwnership = null; }
        private byte[] _bytes;
        internal void ReplaceWithFailure(ZonePlacementOutboxCompletionKind kind, Exception error)
        {
            Kind = kind; Event = null; _bytes = null; LeaseProof = null; Error = error; Authority = null; RecoveryBootstrapPrepared = null;
        }
        private static byte[] Copy(byte[] value) { if (value == null) return null; byte[] result = new byte[value.Length]; Buffer.BlockCopy(value, 0, result, 0, value.Length); return result; }
    }

    internal enum TicketState { Queued, Running, CompletionQueued, Delivering, Drained }
    internal sealed class Ticket
    {
        internal Ticket(string runtimeId, long ordinal, Placement placement, string operation, long bytes, bool control, Action<ZonePlacementOutboxCompletion> callback)
        { RuntimeId = runtimeId; Ordinal = ordinal; Placement = placement; Operation = operation; Bytes = bytes; Control = control; Callback = callback; State = TicketState.Queued; }
        internal readonly string RuntimeId; internal readonly long Ordinal; internal readonly Placement Placement; internal readonly string Operation; internal readonly long Bytes; internal readonly bool Control; internal Action<ZonePlacementOutboxCompletion> Callback;
        internal TicketState State;
        internal ZonePlacementOutboxCompletion Completion;
        internal ZoneOutboxReservation OutboxReservation; internal ZoneOutboxOperationPermitReservation OperationPermitReservation; internal ZoneProgressPersistenceWorker.Reservation WorkerReservation; internal DateTime ReservedUtc; internal ZonePlacementOutboxReservationTicket ReservationTicket; internal ZoneOperationPermitTicket OperationPermitTicket; internal bool ReservationUseStarted;
    }
    /// <summary>Opaque one-shot gameplay admission. Only its issuing runtime may commit or cancel it.</summary>
    public sealed class ZonePlacementOutboxReservationTicket
    {
        internal ZonePlacementOutboxReservationTicket(ZonePlacementOutboxRuntime owner, Ticket ticket) { Owner = owner; Ticket = ticket; State = ZonePlacementOutboxReservationTicketState.Reserved; }
        internal readonly ZonePlacementOutboxRuntime Owner; internal readonly Ticket Ticket;
        public ZonePlacementOutboxReservationTicketState State { get; internal set; }
    }
    /// <summary>Opaque one-shot Gather capacity ticket. It can only be released by its issuing runtime.</summary>
    internal sealed class ZoneOperationPermitTicket
    {
        internal ZoneOperationPermitTicket(ZonePlacementOutboxRuntime owner, Ticket ticket) { Owner = owner; Ticket = ticket; State = ZoneOperationPermitTicketState.Reserved; }
        internal ZonePlacementOutboxRuntime Owner { get; }
        internal Ticket Ticket { get; }
        internal ZoneOperationPermitTicketState State { get; set; }
    }
    /// <summary>Opaque exact close-eligible source-retirement handle. It is issued only for the sealed final sequence.</summary>
    internal sealed class ZonePlacementSourceRetireTicket
    {
        internal ZonePlacementSourceRetireTicket(ZonePlacementOutboxRuntime owner, Placement placement, long finalEventSequence)
        { Owner = owner; Placement = placement; FinalEventSequence = finalEventSequence; }
        internal ZonePlacementOutboxRuntime Owner { get; }
        internal Placement Placement { get; }
        internal long FinalEventSequence { get; }
        internal bool Started { get; set; }
    }

    internal sealed class Placement
    {
        internal Placement(ZoneOutboxIdentity identity, ZoneOutboxLimits limits, string path, ZonePlacementOpenMode open, ZoneOutboxOwnershipMode mode)
        { Identity = identity; Limits = limits; Path = path; OpenMode = open; LeaseMode = mode; State = ZonePlacementOutboxState.Opening; }
        internal readonly ZoneOutboxIdentity Identity; internal readonly ZoneOutboxLimits Limits; internal readonly string Path; internal readonly ZonePlacementOpenMode OpenMode; internal readonly ZoneOutboxOwnershipMode LeaseMode;
        internal ZonePlacementOutboxState State; internal IZoneOutboxOwnershipLease Lease; internal ZoneDurableOutbox Outbox; internal bool CleanupQueued; internal ZonePlacementSourceRetireTicket SourceRetirement;
        internal ZoneLifecycleAuthorizedOpenRequest LifecycleAuthorizedOpen;
        internal ZoneLifecycleRecoveryOpenRequest LifecycleRecoveryOpen;
        internal ZoneLifecycleRecoveryBootstrapOpenRequest LifecycleRecoveryBootstrapOpen;
        internal ZoneLifecycleRecoveryBootstrapPrepareRequest LifecycleRecoveryBootstrapPrepare;
        internal ZoneLifecycleRecoveryBootstrapPrepared RecoveryBootstrapPrepared;
        internal ZoneLifecycleAuthorityHandle LifecycleAuthority;
        // This is the logical normal-close admission fence.  It deliberately survives while the
        // Active C2/lifecycle, lease and sender keep draining; 6A SourceRetirement is the later
        // physical fence and owns disposal.
        internal bool NormalCloseDrain;
        internal bool TransferDrain;
        internal ZoneOutboxIdentity LeaseIdentity; internal ZoneOutboxOwnershipMode LeaseModeSnapshot; internal long FencingToken;
    }

    /// <summary>Main-loop façade: it never performs disk I/O or waits. Every accepted operation owns one ticket until its callback returns.</summary>
    public sealed class ZonePlacementOutboxRuntime : ZoneProgressPersistenceWorker.IClient
    {
        private readonly object _gate = new object();
        private sealed class NormalCloseLeaseMaintenance
        {
            internal Placement Placement;
            internal IZoneOutboxAuthoritativeLease Lease;
            internal ZoneLifecycleFullC2 OriginalC2;
            internal string RetirementId;
            internal ZoneOutboxTrustedConnectionContext Trusted;
            internal ZoneLifecycleMetadataRetirementOwnership Detached;
            internal ZoneLifecycleAuthorityRecord Observed;
            internal ZoneOutboxLeaseProof LastProof;
            internal long Revision, NextAttempt;
            internal bool Busy, Unavailable;
        }
        private readonly Dictionary<string, NormalCloseLeaseMaintenance> _normalCloseLeases = new Dictionary<string, NormalCloseLeaseMaintenance>(StringComparer.Ordinal);
        private static readonly TimeSpan NormalCloseLeaseMinimumRemaining = TimeSpan.FromSeconds(11);
        private static readonly long NormalCloseLeaseCadenceTicks = 5L * Stopwatch.Frequency;

        private bool RegisterNormalCloseLease(Placement placement, ZoneLifecycleAuthorityRecord current,
            ZoneLifecycleFullC2 originalC2, string retirementId, ZoneOutboxTrustedConnectionContext trusted)
        {
            // Caller holds _gate, after CurrentNormalCloseAuthority and LeaseMatches succeeded.
            if (!(placement.Lease is IZoneOutboxAuthoritativeLease lease)) return true;
            if (placement.LeaseMode != ZoneOutboxOwnershipMode.Active || current.RecoveryAction != ZoneLifecycleRecoveryAction.None ||
                current.Correlations.RecoveryId.Length != 0 || !trusted.IsCurrentAuthenticated()) return false;
            if (_normalCloseLeases.TryGetValue(placement.Identity.PlacementId, out NormalCloseLeaseMaintenance existing))
                return ReferenceEquals(existing.Placement, placement) && ReferenceEquals(existing.Lease, lease) &&
                    existing.OriginalC2.Equals(originalC2) && existing.RetirementId == retirementId && ReferenceEquals(existing.Trusted, trusted);
            if (_normalCloseLeases.Count >= _maxActivePlacements) return false;
            _normalCloseLeases.Add(placement.Identity.PlacementId, new NormalCloseLeaseMaintenance
            { Placement = placement, Lease = lease, OriginalC2 = originalC2, RetirementId = retirementId,
              Trusted = trusted, Observed = current, Revision = 1, NextAttempt = _monotonicTicks() + NormalCloseLeaseCadenceTicks });
            return true;
        }

        internal void RebindNormalCloseLease(ZoneLifecycleFullC2 originalC2, string retirementId,
            ZoneOutboxTrustedConnectionContext trusted)
        {
            if (originalC2 == null || trusted == null || !trusted.IsCurrentAuthenticated()) return;
            lock (_gate)
            {
                if (!_normalCloseLeases.TryGetValue(originalC2.PlacementId, out NormalCloseLeaseMaintenance maintenance) ||
                    !maintenance.OriginalC2.Equals(originalC2) || maintenance.RetirementId != retirementId ||
                    ReferenceEquals(maintenance.Trusted, trusted)) return;
                if (maintenance.Trusted != null && maintenance.Trusted.IsCurrentAuthenticated()) return;
                maintenance.Trusted = trusted; maintenance.Revision++;
            }
        }

        internal void CancelNormalCloseLease(ZoneLifecycleFullC2 originalC2, string retirementId)
        {
            if (originalC2 == null) return;
            lock (_gate)
            {
                if (_normalCloseLeases.TryGetValue(originalC2.PlacementId, out NormalCloseLeaseMaintenance maintenance) &&
                    maintenance.OriginalC2.Equals(originalC2) && maintenance.RetirementId == retirementId)
                { maintenance.Unavailable = true; maintenance.Revision++; _normalCloseLeases.Remove(originalC2.PlacementId); }
            }
        }

        // This is called only by the runtime main-loop drain. Peer predicates never run on HTTP/worker threads.
        private void PumpNormalCloseLeases()
        {
            lock (_gate)
            {
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting) return;
                foreach (NormalCloseLeaseMaintenance maintenance in new List<NormalCloseLeaseMaintenance>(_normalCloseLeases.Values))
                {
                    if (!maintenance.Trusted.IsCurrentAuthenticated()) { maintenance.Revision++; continue; }
                    if (maintenance.Unavailable || maintenance.Busy || _monotonicTicks() < maintenance.NextAttempt) continue;
                    if (!CurrentNormalCloseMaintenance(maintenance))
                    { maintenance.Unavailable = true; maintenance.Revision++; ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.CurrentAuthorityLost); continue; }
                    if (_heldControlJobs >= _maxControlJobs) continue;
                    long revision = maintenance.Revision;
                    Ticket ticket = RegisterTicket(maintenance.Placement, "NormalCloseLeaseRefresh", 0, true,
                        completion => CompleteNormalCloseLeaseRefresh(maintenance, revision, completion));
                    maintenance.Busy = true;
                    if (!_worker.TryEnqueue(_runtimeId, maintenance.OriginalC2.PlacementId,
                        () => RefreshNormalCloseLeaseWorker(ticket, maintenance, revision)))
                    { maintenance.Busy = false; RollbackTicket(ticket); }
                }
            }
        }

        private bool CurrentNormalCloseMaintenance(NormalCloseLeaseMaintenance maintenance)
        {
            if (!_normalCloseLeases.TryGetValue(maintenance.OriginalC2.PlacementId, out NormalCloseLeaseMaintenance registered) ||
                !ReferenceEquals(registered, maintenance) || maintenance.Unavailable || maintenance.Lease.Mode != ZoneOutboxOwnershipMode.Active || !maintenance.Lease.IsCurrent ||
                maintenance.Lease.FencingToken != maintenance.Placement.FencingToken ||
                !SameIdentity(maintenance.Lease.Identity, maintenance.Placement.LeaseIdentity)) return false;
            ZoneLifecycleAuthorityRecord current;
            if (maintenance.Detached == null)
            {
                if (!_placements.TryGetValue(maintenance.OriginalC2.PlacementId, out Placement placement) ||
                    !ReferenceEquals(placement, maintenance.Placement) || !ReferenceEquals(placement.Lease, maintenance.Lease) ||
                    placement.LifecycleAuthority == null || placement.TransferDrain || RecoveryBootstrapBlocksEffects(placement) ||
                    placement.State is ZonePlacementOutboxState.Faulted or ZonePlacementOutboxState.Closed) return false;
                current = placement.LifecycleAuthority.Current;
            }
            else
            {
                if (!maintenance.Detached.TryGetRuntimePlacement(this, out Placement placement) ||
                    !ReferenceEquals(placement, maintenance.Placement)) return false;
                current = maintenance.Detached.Current;
            }
            if (current.Role != ZoneLifecycleAuthorityRole.Main || !current.OriginalC2.Equals(maintenance.OriginalC2) ||
                current.RecoveryAction != ZoneLifecycleRecoveryAction.None || current.Correlations.RecoveryId.Length != 0 ||
                current.Correlations.HasTransfer || current.Handoff != null || current.Generation < maintenance.Observed.Generation ||
                !current.OriginalLease.Identity.Equals(current.OriginalC2.PlacementIdentity()) || current.OriginalLease.Mode != ZoneLifecycleLeaseMode.Active || current.OriginalLease.FencingToken != maintenance.Placement.FencingToken)
                return false;
            bool beforeIntent = current.Phase == ZoneLifecycleAuthorityPhase.Active && current.OperationIntent == ZoneLifecycleOperationIntent.None &&
                current.Correlations.RetirementId.Length == 0 && maintenance.Detached == null;
            bool closeIntent = current.OperationIntent == ZoneLifecycleOperationIntent.Close && current.Correlations.RetirementId == maintenance.RetirementId &&
                current.Phase is ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining or ZoneLifecycleAuthorityPhase.DrainReady or
                    ZoneLifecycleAuthorityPhase.LifecycleIntent or ZoneLifecycleAuthorityPhase.LifecycleRecorded or ZoneLifecycleAuthorityPhase.RetirementAccepted or
                    ZoneLifecycleAuthorityPhase.ReceiptReady or ZoneLifecycleAuthorityPhase.Confirmed;
            if (!beforeIntent && !closeIntent) return false;
            maintenance.Observed = current;
            return true;
        }

        private void RefreshNormalCloseLeaseWorker(Ticket ticket, NormalCloseLeaseMaintenance maintenance, long revision)
        {
            Start(ticket);
            ZoneOutboxLeaseProof proof = null;
            try
            {
                bool current;
                lock (_gate) current = !_shutdownRequested && maintenance.Revision == revision && !maintenance.Unavailable && CurrentNormalCloseMaintenance(maintenance);
                if (current)
                {
                    if (maintenance.Detached != null)
                        current = maintenance.Detached.TryRefreshLeaseFromPersistenceWorker(this, maintenance.Placement, maintenance.Lease,
                            NormalCloseLeaseMinimumRemaining, out proof);
                    else current = maintenance.Lease.TryRefreshAndCapture(NormalCloseLeaseMinimumRemaining, out proof);
                }
                lock (_gate)
                {
                    current = current && maintenance.Revision == revision && !_shutdownRequested && CurrentNormalCloseMaintenance(maintenance) &&
                        proof != null && proof.Mode == ZoneOutboxOwnershipMode.Active && proof.FencingToken == maintenance.Placement.FencingToken &&
                        SameIdentity(proof.Identity, maintenance.Placement.Identity) && (maintenance.LastProof == null || proof.HolderId == maintenance.LastProof.HolderId && proof.RequestId == maintenance.LastProof.RequestId) && proof.ExpiresUtc - DateTime.UtcNow >= NormalCloseLeaseMinimumRemaining;
                }
                QueueCompletion(ticket, current ? ZonePlacementOutboxCompletionKind.TransportProofRefreshed : ZonePlacementOutboxCompletionKind.TransportProofRefreshUnavailable,
                    null, null, current ? proof : null, current ? null : new InvalidOperationException("Exact normal-close lease refresh unavailable."));
            }
            catch (Exception error) { QueueCompletion(ticket, ZonePlacementOutboxCompletionKind.TransportProofRefreshUnavailable, null, null, error); }
        }

        private void CompleteNormalCloseLeaseRefresh(NormalCloseLeaseMaintenance maintenance, long revision, ZonePlacementOutboxCompletion completion)
        {
            lock (_gate)
            {
                maintenance.Busy = false;
                maintenance.NextAttempt = _monotonicTicks() + NormalCloseLeaseCadenceTicks;
                if (maintenance.Revision != revision) return;
                if (_shutdownRequested || !maintenance.Trusted.IsCurrentAuthenticated() ||
                    completion.Kind != ZonePlacementOutboxCompletionKind.TransportProofRefreshed || completion.LeaseProof == null ||
                    completion.LeaseProof.ExpiresUtc - DateTime.UtcNow < NormalCloseLeaseMinimumRemaining || !CurrentNormalCloseMaintenance(maintenance))
                { maintenance.Unavailable = true; maintenance.Revision++; ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.CurrentAuthorityLost); }
                else maintenance.LastProof = completion.LeaseProof;
            }
        }

        private readonly IZoneOutboxOwnershipLeaseProvider _leases;
        private readonly ZoneProgressPersistenceWorker _worker;
        private readonly bool _ownsWorker;
        private readonly Func<string, string, bool> _admissionProbe;
        private readonly Func<long> _monotonicTicks;
        private readonly string _runtimeId = Guid.NewGuid().ToString("N");
        private readonly int _maxActivePlacements, _maxDataJobs, _maxControlJobs;
        private readonly long _maxDataBytes;
        private readonly Dictionary<string, Placement> _placements = new Dictionary<string, Placement>(StringComparer.Ordinal);
        private readonly Dictionary<long, Ticket> _tickets = new Dictionary<long, Ticket>();
        private Queue<ZonePlacementOutboxCompletion> _completions = new Queue<ZonePlacementOutboxCompletion>();
        private long _ordinal, _shutdownFence, _shutdownRequestedTimestamp; private bool _hasShutdownTimestamp;
        private int _heldDataJobs, _heldControlJobs;
        private long _heldDataBytes;
        private bool _admitting = true, _shutdownRequested, _cleanupStarted, _shutdownReady, _unregistered, _expectedWorkerStop;
#if UNITY_EDITOR
        internal Action EditorBeforeTypedRecoveryBootstrapEnterForTests;
        internal Action EditorBeforeTypedRecoveryClaimApplyForTests;
#endif

        public ZonePlacementOutboxRuntime(IZoneOutboxOwnershipLeaseProvider leases, int maxActivePlacements, int maxQueuedDataJobs, long maxQueuedDataBytes)
            : this(leases, new ZoneProgressPersistenceWorker(checked(maxQueuedDataJobs + checked(2 * maxActivePlacements) + 1)), true, maxActivePlacements, maxQueuedDataJobs, maxQueuedDataBytes) { }
        internal ZonePlacementOutboxRuntime(IZoneOutboxOwnershipLeaseProvider leases, int maxActivePlacements, int maxQueuedDataJobs, long maxQueuedDataBytes, Func<long> monotonicTicks)
            : this(leases, new ZoneProgressPersistenceWorker(checked(maxQueuedDataJobs + checked(2 * maxActivePlacements) + 1)), true, maxActivePlacements, maxQueuedDataJobs, maxQueuedDataBytes, null, monotonicTicks) { }
        public ZonePlacementOutboxRuntime(IZoneOutboxOwnershipLeaseProvider leases, ZoneProgressPersistenceWorker sharedWorker, int maxActivePlacements, int maxQueuedDataJobs, long maxQueuedDataBytes)
            : this(leases, sharedWorker, false, maxActivePlacements, maxQueuedDataJobs, maxQueuedDataBytes) { }
        internal ZonePlacementOutboxRuntime(IZoneOutboxOwnershipLeaseProvider leases, ZoneProgressPersistenceWorker sharedWorker, int maxActivePlacements, int maxQueuedDataJobs, long maxQueuedDataBytes, Func<string, string, bool> admissionProbe, Func<long> monotonicTicks = null)
            : this(leases, sharedWorker, false, maxActivePlacements, maxQueuedDataJobs, maxQueuedDataBytes, admissionProbe, monotonicTicks) { }
        private ZonePlacementOutboxRuntime(IZoneOutboxOwnershipLeaseProvider leases, ZoneProgressPersistenceWorker worker, bool ownsWorker, int active, int dataJobs, long dataBytes, Func<string, string, bool> admissionProbe = null, Func<long> monotonicTicks = null)
        {
            if (leases == null || worker == null) throw new ArgumentNullException(leases == null ? nameof(leases) : nameof(worker));
            if (active <= 0 || dataJobs <= 0 || dataBytes <= 0) throw new ArgumentOutOfRangeException("Runtime limits must be positive.");
            _leases = leases; _worker = worker; _ownsWorker = ownsWorker; _admissionProbe = admissionProbe; _monotonicTicks = monotonicTicks ?? Stopwatch.GetTimestamp; _maxActivePlacements = active; _maxControlJobs = active; _maxDataJobs = dataJobs; _maxDataBytes = dataBytes;
            if (!_worker.Register(this)) throw new InvalidOperationException("Persistence worker is stopped.");
        }

        public int WorkerThreadId { get { return _worker.ThreadId; } }
        public bool ShutdownReady { get { lock (_gate) return _shutdownReady; } }
        public int OutstandingTicketCount { get { lock (_gate) return _tickets.Count; } }
        public long HeldDataBytes { get { lock (_gate) return _heldDataBytes; } }
        internal int WorkerQueuedSlotCount { get { return _worker.QueuedSlotCount; } }
        internal int WorkerReservedSlotCount { get { return _worker.ReservedSlotCount; } }
        public ZonePlacementOutboxState GetState(string id) { lock (_gate) { Placement p; return _placements.TryGetValue(id, out p) ? p.State : ZonePlacementOutboxState.Closed; } }

        public bool TryOpen(ZoneOutboxIdentity identity, ZoneOutboxLimits limits, string path, ZonePlacementOpenMode mode, ZoneOutboxOwnershipMode leaseMode, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (identity == null || limits == null || string.IsNullOrEmpty(path)) throw new ArgumentNullException(identity == null ? nameof(identity) : limits == null ? nameof(limits) : nameof(path));
            if (!Enum.IsDefined(typeof(ZonePlacementOpenMode), mode)) throw new ArgumentOutOfRangeException(nameof(mode));
            Placement p; Ticket ticket;
            lock (_gate)
            {
                if (!_admitting || !_worker.IsAccepting || _placements.ContainsKey(identity.PlacementId) || OccupiedPlacements() >= _maxActivePlacements || _heldControlJobs >= _maxControlJobs) return false;
                p = new Placement(identity, limits, path, mode, leaseMode); _placements.Add(identity.PlacementId, p); ticket = RegisterTicket(p, "Open", 0, true, callback);
                if (!_worker.TryEnqueue(_runtimeId, identity.PlacementId, () => OpenWorker(ticket))) { RollbackOpen(ticket); return false; }
                return true;
            }
        }

        internal bool TryOpenAuthorized(ZoneLifecycleAuthorizedOpenRequest authority, ZoneOutboxLimits limits,
            string outboxPath, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (authority == null) throw new ArgumentNullException(nameof(authority));
            return TryOpenLifecycle(Identity(authority.OriginalC2), limits, outboxPath, ZonePlacementOpenMode.CreateNew,
                ZoneOutboxOwnershipMode.Active, authority, null, null, null, callback);
        }

        internal bool TryOpenRecovery(ZoneLifecycleRecoveryOpenRequest authority, ZoneOutboxLimits limits,
            string outboxPath, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (authority == null) throw new ArgumentNullException(nameof(authority));
            return TryOpenLifecycle(Identity(authority.ExpectedOriginalC2), limits, outboxPath, ZonePlacementOpenMode.OpenExisting,
                ZoneOutboxOwnershipMode.Recovery, null, authority, null, null, callback);
        }

        internal bool TryOpenRecoveryBootstrap(ZoneLifecycleRecoveryBootstrapOpenRequest authority, ZoneOutboxLimits limits,
            string outboxPath, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (authority == null) throw new ArgumentNullException(nameof(authority));
            return TryOpenLifecycle(Identity(authority.ExpectedOriginalC2), limits, outboxPath,
                ZonePlacementOpenMode.OpenExisting, ZoneOutboxOwnershipMode.Recovery, null, null, authority, null, callback);
        }

        internal bool TryPrepareRecoveryBootstrap(ZoneLifecycleRecoveryBootstrapPrepareRequest request,
            ZoneOutboxLimits limits, string outboxPath, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            return TryOpenLifecycle(Identity(request.ExpectedOriginalC2), limits, outboxPath,
                ZonePlacementOpenMode.OpenExisting, ZoneOutboxOwnershipMode.Recovery, null, null, null, request, callback);
        }

        internal bool TryEnterRecoveryBootstrap(ZoneLifecycleRecoveryBootstrapPrepared prepared,
            ZoneLifecycleRecoveryBootstrapOwnerBinding owner,
            Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (prepared == null || owner == null) return false;
            lock (_gate)
            {
                Placement placement = prepared.Placement;
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting || prepared.Owner != this ||
                    prepared.EnterAccepted || prepared.Kind != ZoneLifecycleRecoveryBootstrapPreparedKind.Recoverable ||
                    placement == null || !_placements.TryGetValue(placement.Identity.PlacementId, out Placement current) ||
                    !ReferenceEquals(current, placement) || !ReferenceEquals(placement.RecoveryBootstrapPrepared, prepared) ||
                    !ReferenceEquals(placement.LifecycleAuthority, prepared.Authority) || placement.Outbox == null ||
                    placement.State != ZonePlacementOutboxState.Draining || !LeaseMatches(placement) ||
                    _heldControlJobs >= _maxControlJobs || HasOutstandingTicket(placement) ||
                    !placement.LifecycleAuthority.CanEnterRecoveryClaimPending(owner,
                        placement.Outbox.CaptureLifecycleSnapshot())) return false;
                Ticket ticket = RegisterTicket(placement, "LifecycleRecoveryBootstrapEnter", 0, true, callback);
                prepared.EnterAccepted = true;
                if (_worker.TryEnqueue(_runtimeId, placement.Identity.PlacementId,
                    () => EnterRecoveryBootstrapWorker(ticket, prepared, owner))) return true;
                prepared.EnterAccepted = false;
                RollbackTicket(ticket);
                return false;
            }
        }

        internal bool TryEnterRecoveryBootstrap(ZoneLifecycleRecoveryBootstrapPrepared prepared,
            ZoneLifecycleRecoveryInitialOwnerBinding binding,
            Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (prepared == null || binding == null) return false;
            lock (_gate)
            {
                Placement placement = prepared.Placement;
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting || prepared.Owner != this ||
                    prepared.EnterAccepted || prepared.Kind != ZoneLifecycleRecoveryBootstrapPreparedKind.Recoverable ||
                    placement == null || !_placements.TryGetValue(placement.Identity.PlacementId, out Placement current) ||
                    !ReferenceEquals(current, placement) || !ReferenceEquals(placement.RecoveryBootstrapPrepared, prepared) ||
                    !ReferenceEquals(placement.LifecycleAuthority, prepared.Authority) || placement.Outbox == null ||
                    placement.State != ZonePlacementOutboxState.Draining || !LeaseMatches(placement) ||
                    _heldControlJobs >= _maxControlJobs || HasOutstandingTicket(placement) ||
                    !placement.LifecycleAuthority.CanEnterRecoveryClaimPending(binding,
                        placement.Outbox.CaptureLifecycleSnapshot())) return false;
                Ticket ticket = RegisterTicket(placement, "LifecycleRecoveryBootstrapTypedEnter", 0, true, callback);
                prepared.EnterAccepted = true;
                if (_worker.TryEnqueue(_runtimeId, placement.Identity.PlacementId,
                    () => EnterRecoveryBootstrapWorker(ticket, prepared, binding))) return true;
                prepared.EnterAccepted = false;
                RollbackTicket(ticket);
                return false;
            }
        }

        private bool TryOpenLifecycle(ZoneOutboxIdentity identity, ZoneOutboxLimits limits, string path,
            ZonePlacementOpenMode mode, ZoneOutboxOwnershipMode leaseMode,
            ZoneLifecycleAuthorizedOpenRequest authorized, ZoneLifecycleRecoveryOpenRequest recovery,
            ZoneLifecycleRecoveryBootstrapOpenRequest bootstrap,
            ZoneLifecycleRecoveryBootstrapPrepareRequest bootstrapPrepare,
            Action<ZonePlacementOutboxCompletion> callback)
        {
            if (identity == null || limits == null || string.IsNullOrEmpty(path)) throw new ArgumentNullException(identity == null ? nameof(identity) : limits == null ? nameof(limits) : nameof(path));
            string authorityRoot = authorized != null ? authorized.AuthorityRoot : recovery != null ? recovery.AuthorityRoot :
                bootstrap != null ? bootstrap.AuthorityRoot : bootstrapPrepare.AuthorityRoot;
            string canonicalPath = new ZoneOutboxStorageLocator(authorityRoot).GetPath(identity);
            StringComparison pathComparison = System.IO.Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(System.IO.Path.GetFullPath(path), canonicalPath, pathComparison))
                throw new ArgumentException("Lifecycle authority and outbox must use the same canonical placement path.", nameof(path));
            Placement placement; Ticket ticket;
            lock (_gate)
            {
                if (!_admitting || !_worker.IsAccepting || _placements.ContainsKey(identity.PlacementId) || OccupiedPlacements() >= _maxActivePlacements || _heldControlJobs >= _maxControlJobs) return false;
                placement = new Placement(identity, limits, path, mode, leaseMode)
                { LifecycleAuthorizedOpen = authorized, LifecycleRecoveryOpen = recovery,
                    LifecycleRecoveryBootstrapOpen = bootstrap, LifecycleRecoveryBootstrapPrepare = bootstrapPrepare };
                _placements.Add(identity.PlacementId, placement); ticket = RegisterTicket(placement, "LifecycleOpen", 0, true, callback);
                if (!_worker.TryEnqueue(_runtimeId, identity.PlacementId, () => OpenWorker(ticket))) { RollbackOpen(ticket); return false; }
                return true;
            }
        }

        internal bool TryPersistLifecycleAuthority(string placementId, ZoneLifecycleAuthorityRecord next,
            Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (next == null) throw new ArgumentNullException(nameof(next));
            lock (_gate)
            {
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting || !_placements.TryGetValue(placementId, out Placement placement) ||
                    placement.LifecycleAuthority == null || placement.LifecycleAuthority.RecoveryCheckpointPending ||
                    placement.LifecycleAuthority.RecoveryBootstrapPrepared || placement.LifecycleAuthority.RecoveryClaimPending || placement.LifecycleAuthority.RecoveryBootstrapTerminal || placement.SourceRetirement != null ||
                    placement.State is ZonePlacementOutboxState.Opening or ZonePlacementOutboxState.Faulted or ZonePlacementOutboxState.Closed ||
                    _heldControlJobs >= _maxControlJobs || !ZoneLifecycleAuthorityValidator.IsLegalDescendant(placement.LifecycleAuthority.Current, next)) return false;
                Ticket ticket = RegisterTicket(placement, "LifecyclePersist", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, placementId, () => PersistLifecycleAuthorityWorker(ticket, next))) return true;
                RollbackTicket(ticket); return false;
            }
        }

        /// <summary>
        /// Live outbox snapshot of a claimed recovered placement. The coordinator uses it to decide whether the
        /// recovered drain may seal or must wait for recovered event replay; it confers no mutation authority.
        /// </summary>
        internal bool TryCaptureRecoveredOutboxSnapshot(string placementId, out ZoneLifecycleOutboxSnapshot snapshot)
        {
            snapshot = null;
            lock (_gate)
            {
                if (!_placements.TryGetValue(placementId, out Placement placement) || !RecoveredProgressionAllowed(placement)) return false;
                snapshot = placement.Outbox.CaptureLifecycleSnapshot();
                return true;
            }
        }

        /// <summary>Recovered event offer draft for a claimed placement; see the authority handle for what it requires.</summary>
        internal bool TryCaptureRecoveredEventOfferDraft(string placementId,
            ZoneLifecycleRecoveryRegistrationIssuer.Capability registration, out ZoneLifecycleRecoveryRequestDraft draft)
        {
            draft = null;
            lock (_gate)
            {
                if (!_placements.TryGetValue(placementId, out Placement placement) || !RecoveredProgressionAllowed(placement)) return false;
                return placement.LifecycleAuthority.TryCaptureRecoveredEventOfferDraft(registration,
                    placement.Outbox.CaptureLifecycleSnapshot(), out draft);
            }
        }

        /// <summary>Reads the oldest unacknowledged saved event of a claimed recovered placement (its frozen journal bytes).</summary>
        internal bool TryReadRecoveredPending(string placementId, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            lock (_gate)
            {
                if (!_placements.TryGetValue(placementId, out Placement placement) || !RecoveredProgressionAllowed(placement) ||
                    HasOutstandingTicket(placement)) return false;
            }
            return TryControl(placementId, "RecoveredRead", callback, ReadWorker);
        }

        /// <summary>
        /// Acknowledges the oldest pending event of a claimed recovered placement with the Gateway's validated
        /// terminal outcome. The placement state stays Draining; the coordinator seals once nothing is pending.
        /// </summary>
        internal bool TryAcknowledgeRecoveredEvent(string placementId, ZoneOutboxTerminalAck acknowledgement,
            Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (acknowledgement == null) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(placementId, out Placement placement) || !RecoveredProgressionAllowed(placement) ||
                    HasOutstandingTicket(placement)) return false;
            }
            return TryControl(placementId, "RecoveredAck", callback, t => RecoveredAckWorker(t, acknowledgement));
        }

        /// <summary>
        /// Seals the outbox of a claimed recovered placement whose every issued event is acknowledged. Unlike the
        /// ordinary seal the recovery placement state stays Draining so the typed recovery exchange remains valid.
        /// </summary>
        internal bool TryRecoveredSeal(string placementId, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            lock (_gate)
            {
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting ||
                    !_placements.TryGetValue(placementId, out Placement placement) || !RecoveredProgressionAllowed(placement) ||
                    _heldControlJobs >= _maxControlJobs || HasOutstandingTicket(placement)) return false;
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                ZoneLifecycleOutboxSnapshot outbox = placement.Outbox.CaptureLifecycleSnapshot();
                if (current.Role != ZoneLifecycleAuthorityRole.Main || current.Phase != ZoneLifecycleAuthorityPhase.Draining ||
                    outbox.SealState == ZoneLifecycleOutboxSealState.Sealed ||
                    outbox.LastIssuedSequence != outbox.LastAcknowledgedSequence) return false;
                Ticket ticket = RegisterTicket(placement, "LifecycleRecoveredSeal", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, placementId, () => RecoveredSealWorker(ticket))) return true;
                RollbackTicket(ticket);
                return false;
            }
        }

        /// <summary>
        /// Writes the next recovered generation for a claimed placement whose previous generation is checkpointed:
        /// the drain steps DrainIntent to Draining, Draining to DrainReady and DrainReady to LifecycleIntent, the
        /// Gateway-authorized LifecycleIntent to LifecycleRecorded, and the retirement steps LifecycleRecorded to
        /// RetirementAccepted, RetirementAccepted to ReceiptReady (with the receipt whose identifier the caller fixed)
        /// and ReceiptReady to Confirmed. Unlike the ordinary retirement no metadata, lock or lease handoff happens
        /// and the placement stays Draining in this runtime: the recovery obligation keeps the sidecar and outbox
        /// until the Gateway records completion, and only that bounded release retires them. The write itself goes
        /// through the ordinary recovered persist gate, so the next generation is blocked until its checkpoint.
        /// </summary>
        internal bool TryAdvanceRecoveredLifecycle(string placementId, ZoneLifecycleAuthorityPhase expectedPhase,
            ZoneLifecycleAuthorityPhase nextPhase, Action<ZonePlacementOutboxCompletion> callback = null, string receiptId = null)
        {
            if (!(expectedPhase == ZoneLifecycleAuthorityPhase.DrainIntent && nextPhase == ZoneLifecycleAuthorityPhase.Draining ||
                  expectedPhase == ZoneLifecycleAuthorityPhase.Draining && nextPhase == ZoneLifecycleAuthorityPhase.DrainReady ||
                  expectedPhase == ZoneLifecycleAuthorityPhase.DrainReady && nextPhase == ZoneLifecycleAuthorityPhase.LifecycleIntent ||
                  expectedPhase == ZoneLifecycleAuthorityPhase.LifecycleIntent && nextPhase == ZoneLifecycleAuthorityPhase.LifecycleRecorded ||
                  expectedPhase == ZoneLifecycleAuthorityPhase.LifecycleRecorded && nextPhase == ZoneLifecycleAuthorityPhase.RetirementAccepted ||
                  expectedPhase == ZoneLifecycleAuthorityPhase.RetirementAccepted && nextPhase == ZoneLifecycleAuthorityPhase.ReceiptReady ||
                  expectedPhase == ZoneLifecycleAuthorityPhase.ReceiptReady && nextPhase == ZoneLifecycleAuthorityPhase.Confirmed)) return false;
            bool receiptStep = nextPhase == ZoneLifecycleAuthorityPhase.ReceiptReady;
            if (receiptStep != (receiptId != null)) return false;
            if (receiptStep && (!Guid.TryParseExact(receiptId, "D", out Guid parsedReceipt) || parsedReceipt == Guid.Empty ||
                parsedReceipt.ToString("D") != receiptId)) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(placementId, out Placement placement) || !RecoveredProgressionAllowed(placement) ||
                    HasPendingLifecyclePersist(placement)) return false;
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                ZoneLifecycleOutboxSnapshot outbox = placement.Outbox.CaptureLifecycleSnapshot();
                if (current.Role != ZoneLifecycleAuthorityRole.Main || current.Phase != expectedPhase ||
                    current.Generation == long.MaxValue ||
                    current.OperationIntent is not (ZoneLifecycleOperationIntent.Close or ZoneLifecycleOperationIntent.Switch or ZoneLifecycleOperationIntent.CancelPrepared)) return false;
                bool retirementStep = expectedPhase >= ZoneLifecycleAuthorityPhase.LifecycleRecorded;
                if (current.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared)
                {
                    // A prepared placement never opened its outbox; only the recorded result and its retirement follow.
                    if (!retirementStep && nextPhase != ZoneLifecycleAuthorityPhase.LifecycleRecorded ||
                        current.Outbox.SealState != ZoneLifecycleOutboxSealState.NeverOpened) return false;
                }
                else
                {
                    if (nextPhase != ZoneLifecycleAuthorityPhase.Draining && nextPhase != ZoneLifecycleAuthorityPhase.LifecycleRecorded &&
                        (outbox.SealState != ZoneLifecycleOutboxSealState.Sealed ||
                         outbox.LastIssuedSequence != outbox.LastAcknowledgedSequence ||
                         outbox.FinalSequence != outbox.LastAcknowledgedSequence)) return false;
                    if ((nextPhase == ZoneLifecycleAuthorityPhase.LifecycleIntent || retirementStep) &&
                        (current.Outbox.SealState != ZoneLifecycleOutboxSealState.Sealed || current.Outbox.FinalSequence != outbox.FinalSequence)) return false;
                }
                ZoneLifecycleAuthorityRecord next;
                if (!retirementStep)
                    next = NextNormalCloseRecord(placement, current, nextPhase, current.OperationIntent, current.Correlations);
                else
                {
                    // The recovered retirement carries the checkpointed outbox forward unchanged, like the ordinary one.
                    if (current.Correlations.RecoveryId.Length == 0 || (current.Receipt != null) != (expectedPhase == ZoneLifecycleAuthorityPhase.ReceiptReady)) return false;
                    ZoneLifecycleRetirementReceipt receipt = current.Receipt;
                    if (receiptStep)
                    {
                        try
                        {
                            receipt = current.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared
                                ? new ZoneLifecycleRetirementReceipt(current.Correlations.RecoveryId, "CancelPrepared", 0, receiptId)
                                : new ZoneLifecycleRetirementReceipt(current.Correlations.RetirementId,
                                    current.OperationIntent == ZoneLifecycleOperationIntent.Switch ? "Switch" : "Close",
                                    current.Outbox.FinalSequence, receiptId);
                        }
                        catch (Exception exception) when (exception is ArgumentException or ArgumentOutOfRangeException) { return false; }
                    }
                    next = NextSourceRetirementRecord(current, nextPhase, receipt);
                }
                return TryPersistLifecycleAuthority(placementId, next, callback);
            }
        }

        /// <summary>
        /// Begins the recovery Close of a claimed Active placement that has no intent yet. The Gateway supplies
        /// the one stable RetirementId it allocated after inspecting the database; the persisted claim RecoveryId
        /// is reused and OriginalC2 stays immutable. The write is checkpointed like every recovered generation.
        /// </summary>
        internal bool TryBeginRecoveredClose(string placementId, string retirementId, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (!Guid.TryParseExact(retirementId, "D", out Guid parsed) || parsed == Guid.Empty || parsed.ToString("D") != retirementId) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(placementId, out Placement placement) || !RecoveredProgressionAllowed(placement) ||
                    HasPendingLifecyclePersist(placement)) return false;
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                if (current.Role != ZoneLifecycleAuthorityRole.Main || current.Phase != ZoneLifecycleAuthorityPhase.Active ||
                    current.Generation == long.MaxValue || current.OperationIntent != ZoneLifecycleOperationIntent.None ||
                    current.RecoveryAction is not (ZoneLifecycleRecoveryAction.None or ZoneLifecycleRecoveryAction.RecoveredActiveForDrain) ||
                    current.Correlations.RecoveryId.Length == 0 || current.Correlations.RetirementId.Length != 0 ||
                    current.Correlations.TransferId.Length != 0 || current.Receipt != null || current.Handoff != null) return false;
                var correlations = new ZoneLifecycleCorrelations(current.Correlations.RecoveryId, retirementId);
                var next = new ZoneLifecycleAuthorityRecord(current.Generation + 1, current.Role, ZoneLifecycleAuthorityPhase.DrainIntent,
                    current.PermitPhase, ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose, current.OriginalC2,
                    current.OriginalLease, placement.Outbox.CaptureLifecycleSnapshot(), correlations, current.Receipt,
                    current.LatestPermit, current.Handoff);
                return TryPersistLifecycleAuthority(placementId, next, callback);
            }
        }

        /// <summary>
        /// Releases a claimed recovered placement whose checkpointed Confirmed record the Gateway completed. The
        /// files go first, under the still-current lease so no other actor can open them half-deleted: the closed
        /// sidecar, then the journal and its lock; then the lease is released and the runtime slot freed. Anything
        /// but a Confirmed record with a RecoveryId and receipt, or any failure, leaves the placement retained
        /// (Faulted) with its files, so a later recovery decision still sees it.
        /// </summary>
        internal bool TryCompleteRecovered(string placementId, Action<ZonePlacementOutboxCompletion> callback = null, bool claimPendingAllowed = false)
        {
            lock (_gate)
            {
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting ||
                    !_placements.TryGetValue(placementId, out Placement placement) || !RecoveredReleaseAllowed(placement, claimPendingAllowed) ||
                    _heldControlJobs >= _maxControlJobs || HasOutstandingTicket(placement)) return false;
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                if (current.Role != ZoneLifecycleAuthorityRole.Main || current.Phase != ZoneLifecycleAuthorityPhase.Confirmed ||
                    current.Correlations.RecoveryId.Length == 0 || current.Receipt == null) return false;
                Ticket ticket = RegisterTicket(placement, "LifecycleRecoveryComplete", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, placementId, () => RecoveredCompleteWorker(ticket, claimPendingAllowed))) return true;
                RollbackTicket(ticket);
                return false;
            }
        }

        /// <summary>
        /// Releases the Gather permit of a claimed recovered drain one checkpointed generation at a time: the
        /// Gateway's authorized verdict moves GrantIntent or Granted to ReleaseIntent (the validator admits the
        /// GrantIntent skip only under a recovery Close), and ReleaseIntent moves to Released on its own. The
        /// permit itself never changes; only the exact permit the record holds is released.
        /// </summary>
        internal bool TryAdvanceRecoveredPermit(string placementId, ZoneLifecyclePermitPhase expectedPhase,
            ZoneLifecyclePermitPhase nextPhase, string permitId, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (!(expectedPhase is ZoneLifecyclePermitPhase.GrantIntent or ZoneLifecyclePermitPhase.Granted && nextPhase == ZoneLifecyclePermitPhase.ReleaseIntent ||
                  expectedPhase == ZoneLifecyclePermitPhase.ReleaseIntent && nextPhase == ZoneLifecyclePermitPhase.Released)) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(placementId, out Placement placement) || !RecoveredProgressionAllowed(placement) ||
                    HasPendingLifecyclePersist(placement)) return false;
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                if (current.Role != ZoneLifecycleAuthorityRole.Main || current.Generation == long.MaxValue ||
                    current.Phase is not (ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining) ||
                    current.PermitPhase != expectedPhase || current.LatestPermit == null || current.LatestPermit.PermitId != permitId ||
                    current.Correlations.RecoveryId.Length == 0) return false;
                ZoneLifecycleAuthorityRecord next = NextGatherPermitRecord(placement, current, nextPhase, current.LatestPermit);
                return TryPersistLifecycleAuthority(placementId, next, callback);
            }
        }

        /// <summary>
        /// Release gate: like progression, except that a placement whose recovery offer is still pending may be
        /// released when the Gateway answers that offer with the recorded completion (there is no claim to hold).
        /// </summary>
        private bool RecoveredReleaseAllowed(Placement placement, bool claimPendingAllowed) =>
            claimPendingAllowed
                ? placement != null && placement.State == ZonePlacementOutboxState.Draining && placement.Outbox != null &&
                  placement.LifecycleAuthority != null && placement.SourceRetirement == null && !placement.NormalCloseDrain &&
                  !placement.TransferDrain && placement.RecoveryBootstrapPrepared == null &&
                  (placement.LifecycleAuthority.RecoveryClaimPending ||
                   (placement.LifecycleAuthority.RecoveryClaim != null && !placement.LifecycleAuthority.RecoveryCheckpointPending)) &&
                  !placement.LifecycleAuthority.RecoveryBootstrapPrepared && !placement.LifecycleAuthority.RecoveryBootstrapTerminal &&
                  LeaseMatches(placement)
                : RecoveredProgressionAllowed(placement);

        /// <summary>A claimed recovered placement with no claim, checkpoint, bootstrap or retirement work in flight.</summary>
        private bool RecoveredProgressionAllowed(Placement placement) =>
            placement != null && placement.State == ZonePlacementOutboxState.Draining && placement.Outbox != null &&
            placement.LifecycleAuthority != null && placement.SourceRetirement == null && !placement.NormalCloseDrain &&
            !placement.TransferDrain && placement.RecoveryBootstrapPrepared == null &&
            placement.LifecycleAuthority.RecoveryClaim != null && !placement.LifecycleAuthority.RecoveryClaimPending &&
            !placement.LifecycleAuthority.RecoveryBootstrapPrepared && !placement.LifecycleAuthority.RecoveryBootstrapTerminal &&
            !placement.LifecycleAuthority.RecoveryCheckpointPending && LeaseMatches(placement);

        internal bool TryCaptureRecoveryBootstrapOffer(string placementId, out ZoneLifecycleRecoveryBootstrapOffer offer)
        {
            lock (_gate)
            {
                offer = null;
                return _placements.TryGetValue(placementId, out Placement placement) && placement.LifecycleAuthority != null &&
                    placement.LifecycleAuthority.TryCaptureRecoveryBootstrapOffer(out offer);
            }
        }

        internal bool TryGetRecoveryRegistrationIssuer(string placementId,
            out ZoneLifecycleRecoveryRegistrationIssuer issuer)
        {
            lock (_gate)
            {
                issuer = null;
                if (!_placements.TryGetValue(placementId, out Placement placement) ||
                    placement.State != ZonePlacementOutboxState.Draining) return false;
                // Completion closes the handle on the worker before removing the placement. Capture once and
                // check closure plus issuer under the handle lock so that window cannot expose a disposed handle.
                ZoneLifecycleAuthorityHandle authority = placement.LifecycleAuthority;
                return authority != null && authority.TryGetRecoveryRegistrationIssuer(out issuer);
            }
        }

        internal bool TryCaptureRecoveryBootstrapHelloDraft(string placementId,
            out ZoneLifecycleRecoveryRequestDraft draft)
        {
            lock (_gate)
            {
                draft = null;
                return _placements.TryGetValue(placementId, out Placement placement) &&
                    placement.State == ZonePlacementOutboxState.Draining && placement.Outbox != null &&
                    placement.LifecycleAuthority != null && placement.LifecycleAuthority.TryCaptureRecoveryBootstrapHelloDraft(
                        placement.Outbox.CaptureLifecycleSnapshot(), out draft);
            }
        }

        internal bool TryCaptureRecoveryRequestDraft(string placementId, ZoneLifecycleRecoveryRequestKind kind,
            ZoneLifecycleRecoveryRegistrationIssuer.Capability registration,
            out ZoneLifecycleRecoveryRequestDraft draft)
        {
            lock (_gate)
            {
                draft = null;
                return _placements.TryGetValue(placementId, out Placement placement) &&
                    placement.State == ZonePlacementOutboxState.Draining && placement.Outbox != null &&
                    placement.LifecycleAuthority != null && placement.LifecycleAuthority.TryCaptureRecoveryRequestDraft(
                        kind, registration, placement.Outbox.CaptureLifecycleSnapshot(), out draft);
            }
        }

        internal bool TryBindRecoveryRequest(string placementId, ZoneLifecycleRecoveryRequestDraft draft,
            string requestSha256, out ZoneLifecycleRecoveryRequestSnapshot request)
        {
            lock (_gate)
            {
                request = null;
                return _placements.TryGetValue(placementId, out Placement placement) &&
                    placement.State == ZonePlacementOutboxState.Draining && placement.Outbox != null &&
                    placement.LifecycleAuthority != null && placement.LifecycleAuthority.TryBindRecoveryRequest(
                        draft, requestSha256, placement.Outbox.CaptureLifecycleSnapshot(), out request);
            }
        }

        internal bool TryApplyRecoveryClaimAck(string placementId,
            ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement,
            Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (acknowledgement == null) return false;
            lock (_gate)
            {
                if (_shutdownRequested || !_admitting || !_worker.IsAccepting ||
                    !_placements.TryGetValue(placementId, out Placement placement) ||
                    placement.State != ZonePlacementOutboxState.Draining || placement.Outbox == null ||
                    placement.LifecycleAuthority == null || !ReferenceEquals(acknowledgement.Request.Owner,
                        placement.LifecycleAuthority) || !LeaseMatches(placement) || _heldControlJobs >= _maxControlJobs ||
                    HasOutstandingTicket(placement) || !placement.LifecycleAuthority.CanApplyVerifiedClaimAck(
                        acknowledgement, placement.Outbox.CaptureLifecycleSnapshot(), false)) return false;
                Ticket ticket = RegisterTicket(placement, "LifecycleRecoveryTypedClaimApply", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, placementId,
                    () => ApplyRecoveryClaimAckWorker(ticket, acknowledgement))) return true;
                RollbackTicket(ticket);
                return false;
            }
        }

        internal bool TryAcknowledgeRecoveryClaim(string placementId, ZoneLifecycleRecoveryClaimAcknowledgement claim,
            Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (claim == null) return false;
            lock (_gate)
            {
                if (_shutdownRequested || !_admitting || !_worker.IsAccepting ||
                    !_placements.TryGetValue(placementId, out Placement placement) ||
                    placement.State != ZonePlacementOutboxState.Draining || placement.LifecycleAuthority == null ||
                    placement.RecoveryBootstrapPrepared != null || placement.LifecycleAuthority.RecoveryBootstrapPrepared ||
                    placement.LifecycleAuthority.RecoveryBootstrapTerminal || _heldControlJobs >= _maxControlJobs) return false;
                Ticket ticket = RegisterTicket(placement, "LifecycleRecoveryClaimAcknowledge", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, placementId, () => AcknowledgeRecoveryClaimWorker(ticket, claim))) return true;
                RollbackTicket(ticket); return false;
            }
        }

        internal bool TryRefreshRecoveryBootstrapOffer(string placementId,
            Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (!TryCaptureRecoveryProofRefresh(placementId,
                out ZoneLifecycleRecoveryProofRefreshCapability capability) ||
                capability.State != ZoneLifecycleRecoveryProofRefreshState.ClaimPending) return false;
            return TryRefreshRecoveryProofCore(capability, true, callback);
        }

        internal bool TryCaptureRecoveryProofRefresh(string placementId,
            out ZoneLifecycleRecoveryProofRefreshCapability capability)
        {
            capability = null;
            lock (_gate)
            {
                return !_shutdownRequested && _admitting &&
                    _placements.TryGetValue(placementId, out Placement placement) &&
                    placement.State == ZonePlacementOutboxState.Draining && placement.Outbox != null &&
                    placement.LifecycleAuthority != null && LeaseMatches(placement) &&
                    placement.LifecycleAuthority.TryCaptureRecoveryProofRefresh(
                        placement.Outbox.CaptureLifecycleSnapshot(), out capability);
            }
        }

        internal bool TryRefreshRecoveryProof(ZoneLifecycleRecoveryProofRefreshCapability capability,
            Action<ZonePlacementOutboxCompletion> callback = null) =>
            TryRefreshRecoveryProofCore(capability, false, callback);

        private bool TryRefreshRecoveryProofCore(ZoneLifecycleRecoveryProofRefreshCapability capability,
            bool legacyCompletionKind, Action<ZonePlacementOutboxCompletion> callback)
        {
            if (capability == null) return false;
            lock (_gate)
            {
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting ||
                    !_placements.TryGetValue(capability.PlacementId, out Placement placement) ||
                    placement.State != ZonePlacementOutboxState.Draining || placement.Outbox == null ||
                    placement.LifecycleAuthority == null || !ReferenceEquals(capability.Owner, placement.LifecycleAuthority) ||
                    !LeaseMatches(placement) || _heldControlJobs >= _maxControlJobs ||
                    !placement.LifecycleAuthority.IsCurrentRecoveryProofRefresh(capability,
                        placement.Outbox.CaptureLifecycleSnapshot())) return false;
                Ticket ticket = RegisterTicket(placement, legacyCompletionKind ?
                    "LifecycleRecoveryBootstrapOfferRefresh" : "LifecycleRecoveryProofRefresh", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, capability.PlacementId,
                    () => RefreshRecoveryProofWorker(ticket, capability, legacyCompletionKind))) return true;
                RollbackTicket(ticket);
                return false;
            }
        }

        public bool TrySubmitEvent(string placementId, ZoneEventDraft draft, DateTime utcNow, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (draft == null) throw new ArgumentNullException(nameof(draft));
            ZonePlacementOutboxReservationTicket ticket;
            if (!TryReserveEvent(placementId, draft, utcNow, out ticket)) return false;
            try { return TryCommitReservation(ticket, callback); }
            finally { if (ticket.State == ZonePlacementOutboxReservationTicketState.Reserved) TryCancelReservation(ticket); }
        }

        public bool TryReserveEvent(string placementId, ZoneEventDraft draft, DateTime utcNow, out ZonePlacementOutboxReservationTicket ticket)
        {
            if (draft == null) throw new ArgumentNullException(nameof(draft)); ticket = null;
            lock (_gate)
            {
                Placement p;
                if (!_admitting || !_worker.IsAccepting || !_placements.TryGetValue(placementId, out p) || p.NormalCloseDrain || p.TransferDrain || p.State != ZonePlacementOutboxState.Active || p.Outbox == null || !LifecycleAllowsGameplay(p) || _heldDataJobs >= _maxDataJobs) return false;
                ZonePlacementOutboxReservationTicket reservedTicket = null;
                bool accepted = p.Outbox.TryReserveAndEnqueue(draft, utcNow, reservation =>
                {
                    long bytes = reservation.PayloadBytes;
                    if (bytes > _maxDataBytes - _heldDataBytes) return false;
                    Ticket runtimeTicket = RegisterTicket(p, "Commit", bytes, false, null);
                    try { if (_admissionProbe != null && !_admissionProbe(_runtimeId, placementId)) { RollbackTicket(runtimeTicket); return false; } }
                    catch { RollbackTicket(runtimeTicket); throw; }
                    ZoneProgressPersistenceWorker.Reservation workerReservation;
                    if (!_worker.TryReserve(_runtimeId, placementId, out workerReservation)) { RollbackTicket(runtimeTicket); return false; }
                    try
                    {
                        runtimeTicket.OutboxReservation = reservation; runtimeTicket.WorkerReservation = workerReservation; runtimeTicket.ReservedUtc = utcNow;
                        ZonePlacementOutboxReservationTicket value = new ZonePlacementOutboxReservationTicket(this, runtimeTicket); runtimeTicket.ReservationTicket = value; reservedTicket = value; return true;
                    }
                    catch { _worker.InvalidateReservation(workerReservation); RollbackTicket(runtimeTicket); throw; }
                });
                ticket = reservedTicket; return accepted;
            }
        }

        /// <summary>Reserves shared outbox/worker capacity for a Gather permit without writing a journal record.</summary>
        internal bool TryReserveOperationPermit(string placementId, int frozenRequestByteCount, out ZoneOperationPermitTicket ticket)
        {
            ticket = null;
            lock (_gate)
            {
                Placement p;
                if (!_admitting || !_worker.IsAccepting || _shutdownRequested || !_placements.TryGetValue(placementId, out p) || p.NormalCloseDrain || p.TransferDrain || p.State != ZonePlacementOutboxState.Active || p.Outbox == null || !LifecycleAllowsGameplay(p) || _heldDataJobs >= _maxDataJobs) return false;
                ZoneOutboxOperationPermitReservation reservation;
                if (!p.Outbox.TryReserveOperationPermit(frozenRequestByteCount, out reservation)) return false;
                if (reservation.PayloadBytes > _maxDataBytes - _heldDataBytes) { p.Outbox.CancelOperationPermitReservation(reservation); return false; }
                Ticket runtimeTicket = RegisterTicket(p, "OperationPermitRelease", reservation.PayloadBytes, false, null);
                try
                {
                    if (_admissionProbe != null && !_admissionProbe(_runtimeId, placementId)) { RollbackTicket(runtimeTicket); p.Outbox.CancelOperationPermitReservation(reservation); return false; }
                    ZoneProgressPersistenceWorker.Reservation workerReservation;
                    if (!_worker.TryReserve(_runtimeId, placementId, out workerReservation)) { RollbackTicket(runtimeTicket); p.Outbox.CancelOperationPermitReservation(reservation); return false; }
                    runtimeTicket.OperationPermitReservation = reservation; runtimeTicket.WorkerReservation = workerReservation;
                    ticket = new ZoneOperationPermitTicket(this, runtimeTicket); runtimeTicket.OperationPermitTicket = ticket;
                    return true;
                }
                catch
                {
                    RollbackTicket(runtimeTicket);
                    try { p.Outbox.CancelOperationPermitReservation(reservation); } catch { }
                    throw;
                }
            }
        }

        /// <summary>
        /// Reserves the opaque Gather capacity and accepts its GrantIntent under the same runtime lock.
        /// A rejected lifecycle write is the only path which rolls the unused reservation back.
        /// </summary>
        internal bool TryStartGatherPermit(ZoneLifecycleFullC2 expectedOriginalC2, ZoneLifecycleGatherPermit permit,
            out ZoneOperationPermitTicket ticket, Action<ZonePlacementOutboxCompletion> callback)
        {
            ticket = null;
            if (expectedOriginalC2 == null || permit == null || !expectedOriginalC2.Equals(permit.OriginalC2)) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) ||
                    !CurrentGatherPermitAuthority(placement, expectedOriginalC2, null, null, false) ||
                    HasPendingLifecyclePersist(placement) ||
                    placement.LifecycleAuthority.Current.Generation == long.MaxValue) return false;
                ZoneOperationPermitTicket reserved = null;
                try
                {
                    if (!TryReserveOperationPermit(expectedOriginalC2.PlacementId, permit.FrozenRequestByteCount, out reserved)) return false;
                    ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                    ZoneLifecycleAuthorityRecord next = NextGatherPermitRecord(placement, current,
                        ZoneLifecyclePermitPhase.GrantIntent, permit);
                    if (!TryPersistLifecycleAuthority(expectedOriginalC2.PlacementId, next, callback))
                    {
                        CancelUnusedOperationPermit(reserved);
                        return false;
                    }
                    ticket = reserved;
                    return true;
                }
                catch
                {
                    if (reserved != null) CancelUnusedOperationPermit(reserved);
                    throw;
                }
            }
        }

        internal bool TryAdvanceGatherPermitLifecycle(ZoneLifecycleFullC2 expectedOriginalC2,
            ZoneLifecycleGatherPermit permit, ZoneLifecyclePermitPhase expectedPhase,
            ZoneLifecyclePermitPhase nextPhase, Action<ZonePlacementOutboxCompletion> callback)
        {
            if (expectedOriginalC2 == null || permit == null || !expectedOriginalC2.Equals(permit.OriginalC2) ||
                !(expectedPhase == ZoneLifecyclePermitPhase.GrantIntent && nextPhase == ZoneLifecyclePermitPhase.Granted ||
                  expectedPhase == ZoneLifecyclePermitPhase.Granted && nextPhase == ZoneLifecyclePermitPhase.ReleaseIntent ||
                  expectedPhase == ZoneLifecyclePermitPhase.ReleaseIntent && nextPhase == ZoneLifecyclePermitPhase.Released)) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) ||
                    !CurrentGatherPermitAuthority(placement, expectedOriginalC2, expectedPhase, permit,
                        expectedPhase != ZoneLifecyclePermitPhase.GrantIntent) ||
                    HasPendingLifecyclePersist(placement) ||
                    placement.LifecycleAuthority.Current.Generation == long.MaxValue) return false;
                ZoneLifecycleAuthorityRecord next = NextGatherPermitRecord(placement,
                    placement.LifecycleAuthority.Current, nextPhase, permit);
                return TryPersistLifecycleAuthority(expectedOriginalC2.PlacementId, next, callback);
            }
        }

        internal bool IsCurrentGatherPermitLifecycle(ZoneLifecycleFullC2 expectedOriginalC2,
            ZoneLifecycleGatherPermit permit, ZoneLifecyclePermitPhase expectedPhase)
        {
            if (expectedOriginalC2 == null || permit == null) return false;
            lock (_gate)
            {
                return _placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) &&
                    CurrentGatherPermitAuthority(placement, expectedOriginalC2, expectedPhase, permit,
                        expectedPhase != ZoneLifecyclePermitPhase.GrantIntent);
            }
        }

        internal bool IsCurrentGatherPermitGrantPublication(ZoneLifecycleFullC2 expectedOriginalC2,
            ZoneLifecycleGatherPermit permit)
        {
            if (expectedOriginalC2 == null || permit == null) return false;
            lock (_gate)
            {
                return _placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) &&
                    CurrentGatherPermitAuthority(placement, expectedOriginalC2,
                        ZoneLifecyclePermitPhase.Granted, permit, true);
            }
        }

        /// <summary>Schedules opaque permit capacity release. Success is observed only as OperationPermitReleased on DrainCompletions.</summary>
        internal bool TryReleaseOperationPermit(ZoneOperationPermitTicket ticket, Action<ZonePlacementOutboxCompletion> callback)
        {
            lock (_gate)
            {
                Ticket value;
                if (!TryUseOperationPermit(ticket, out value) || (_shutdownRequested && value.Ordinal > _shutdownFence)) return false;
                value.ReservationUseStarted = true; value.Callback = callback; ticket.State = ZoneOperationPermitTicketState.ReleasePending;
                if (!_worker.TryEnqueueReserved(value.WorkerReservation, () => ReleaseOperationPermitWorker(value))) { ShutdownFaultOperationPermit(value); return false; }
                return true;
            }
        }

        public bool TryCommitReservation(ZonePlacementOutboxReservationTicket ticket, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            lock (_gate)
            {
                Ticket value;
                if (!TryUseReservation(ticket, out value) || (_shutdownRequested && value.Ordinal > _shutdownFence)) return false;
                value.ReservationUseStarted = true;
                value.Callback = callback;
                if (!_worker.TryEnqueueReserved(value.WorkerReservation, () => CommitWorker(value, value.OutboxReservation, value.ReservedUtc))) { ShutdownFaultReservation(value); return false; }
                value.ReservationTicket.State = ZonePlacementOutboxReservationTicketState.Committed; return true;
            }
        }

        public bool TryCancelReservation(ZonePlacementOutboxReservationTicket ticket)
        {
            return TryCancelReservation(ticket, null);
        }

        /// <summary>Internal gameplay seam: cancellation is observed only when its exact completion drains on the main loop.</summary>
        internal bool TryCancelReservation(ZonePlacementOutboxReservationTicket ticket, Action<ZonePlacementOutboxCompletion> callback)
        {
            lock (_gate)
            {
                Ticket value;
                if (!TryUseReservation(ticket, out value) || (_shutdownRequested && value.Ordinal > _shutdownFence)) return false;
                value.ReservationUseStarted = true;
                value.Callback = callback;
                if (!_worker.TryEnqueueReserved(value.WorkerReservation, () => CancelReservationWorker(value))) { ShutdownFaultReservation(value); return false; }
                return true;
            }
        }

        public bool TryReadOldestPending(string id, Action<ZonePlacementOutboxCompletion> callback = null) { return TryControl(id, "Read", callback, ReadWorker); }
        /// <summary>Transport-only read. It is unavailable unless this placement has an authoritative lease capability and returns a frozen proof.</summary>
        public bool TryReadOldestPendingForTransport(string id, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            lock (_gate)
            {
                Placement p;
                if (!_placements.TryGetValue(id, out p) || !(p.Lease is IZoneOutboxAuthoritativeLease) || RecoveryBootstrapBlocksEffects(p)) return false;
            }
            return TryControl(id, "TransportRead", callback, ReadTransportWorker);
        }
        /// <summary>Refreshes only the authoritative transport proof. It never reopens or rereads the durable journal.</summary>
        public bool TryRefreshTransportProof(ZoneOutboxIdentity identity, TimeSpan minimumRemaining, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (identity == null || minimumRemaining != TimeSpan.FromSeconds(11)) return false;
            lock (_gate)
            {
                Placement p;
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting || !_placements.TryGetValue(identity.PlacementId, out p) || p.SourceRetirement != null || RecoveryBootstrapBlocksEffects(p) || !SameIdentity(p.Identity, identity) || p.LeaseMode != ZoneOutboxOwnershipMode.Active || !(p.Lease is IZoneOutboxAuthoritativeLease) || _heldControlJobs >= _maxControlJobs) return false;
                Ticket t = RegisterTicket(p, "RefreshTransportProof", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, identity.PlacementId, () => RefreshTransportProofWorker(t, minimumRemaining))) return true;
                RollbackTicket(t); return false;
            }
        }
        public bool TryAcknowledgeTerminal(string id, ZoneOutboxTerminalAck acknowledgement, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            if (acknowledgement == null) return false;
            return TryControl(id, "Ack", callback, t => AckWorker(t, acknowledgement));
        }
        public bool RequestSeal(string id, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            lock (_gate) { Placement p; if (!_placements.TryGetValue(id, out p) || !_admitting || _shutdownRequested || !_worker.IsAccepting || !LifecycleAllowsSeal(p) || (p.State != ZonePlacementOutboxState.Active && p.State != ZonePlacementOutboxState.SealRequested)) return false; p.State = ZonePlacementOutboxState.SealRequested; }
            return TryControl(id, "Seal", callback, SealWorker);
        }
        public bool RequestClose(string id, Action<ZonePlacementOutboxCompletion> callback = null)
        {
            lock (_gate) { if (_placements.TryGetValue(id, out Placement placement) && placement.LifecycleAuthority != null) return false; }
            return TryControl(id, "Close", callback, CloseWorker);
        }
        /// <summary>Atomically closes only new production admissions. Existing reservations and sender controls remain valid.</summary>
        internal bool TryBeginNormalCloseDrain(string id)
        {
            lock (_gate)
            {
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting || !_placements.TryGetValue(id, out Placement p) || p.SourceRetirement != null || p.TransferDrain || p.State != ZonePlacementOutboxState.Active || p.Outbox == null || !LeaseMatches(p) || !LifecycleAllowsDrain(p, ZoneLifecycleOperationIntent.Close)) return false;
                p.NormalCloseDrain = true;
                return true;
            }
        }
        internal ZoneNormalCloseStartResult TryStartNormalClose(ZoneLifecycleFullC2 expectedOriginalC2,
            string retirementId, Action<ZonePlacementOutboxCompletion> callback)
            => TryStartNormalClose(expectedOriginalC2, retirementId, null, callback);

        internal ZoneNormalCloseStartResult TryStartNormalClose(ZoneLifecycleFullC2 expectedOriginalC2,
            string retirementId, ZoneOutboxTrustedConnectionContext trusted, Action<ZonePlacementOutboxCompletion> callback)
        {
            if (expectedOriginalC2 == null || !Guid.TryParseExact(retirementId, "D", out Guid parsedRetirementId) ||
                parsedRetirementId == Guid.Empty || parsedRetirementId.ToString("D") != retirementId) return ZoneNormalCloseStartResult.Rejected;
            lock (_gate)
            {
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting ||
                    !_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) ||
                    placement.SourceRetirement != null || placement.NormalCloseDrain || placement.TransferDrain ||
                    placement.State != ZonePlacementOutboxState.Active || placement.Outbox == null ||
                    placement.LifecycleAuthority == null || placement.LifecycleAuthority.RecoveryCheckpointPending ||
                    RecoveryBootstrapBlocksEffects(placement) ||
                    !LeaseMatches(placement))
                    return ZoneNormalCloseStartResult.Rejected;
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                if (!CurrentNormalCloseAuthority(placement, current, expectedOriginalC2, retirementId,
                        ZoneLifecycleAuthorityPhase.Active, false) || current.Generation == long.MaxValue)
                    return ZoneNormalCloseStartResult.Rejected;
                // The coordinator has already validated its exact trusted lifecycle tuple. Even a
                // capacity-deferred Begin owns maintenance; no unvalidated placement-id API exists.
                if (trusted != null && !RegisterNormalCloseLease(placement, current, expectedOriginalC2, retirementId, trusted))
                    return ZoneNormalCloseStartResult.Rejected;
                if (current.PermitPhase == ZoneLifecyclePermitPhase.GrantIntent)
                    return ZoneNormalCloseStartResult.Deferred;
                if (HasPendingLifecyclePersist(placement)) return ZoneNormalCloseStartResult.Deferred;
                var correlations = new ZoneLifecycleCorrelations(current.Correlations.RecoveryId, retirementId,
                    current.Correlations.TransferId, current.Correlations.HandoffId, current.Correlations.HandoffPayloadHash);
                ZoneLifecycleAuthorityRecord next = NextNormalCloseRecord(placement, current,
                    ZoneLifecycleAuthorityPhase.DrainIntent, ZoneLifecycleOperationIntent.Close, correlations);
                if (!ZoneLifecycleAuthorityValidator.IsLegalDescendant(current, next))
                    return ZoneNormalCloseStartResult.Rejected;
                if (_heldControlJobs >= _maxControlJobs)
                    return ZoneNormalCloseStartResult.Deferred;
                Ticket ticket = RegisterTicket(placement, "LifecyclePersist", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, expectedOriginalC2.PlacementId,
                    () => PersistLifecycleAuthorityWorker(ticket, next)))
                    return ZoneNormalCloseStartResult.PersistPending;
                RollbackTicket(ticket);
                return _worker.IsAccepting ? ZoneNormalCloseStartResult.Deferred : ZoneNormalCloseStartResult.Rejected;
            }
        }
        internal bool TryAdvanceNormalCloseLifecycle(ZoneLifecycleFullC2 expectedOriginalC2, string retirementId,
            ZoneLifecycleAuthorityPhase expectedPhase, ZoneLifecycleAuthorityPhase nextPhase,
            Action<ZonePlacementOutboxCompletion> callback)
        {
            if (expectedOriginalC2 == null || !(expectedPhase == ZoneLifecycleAuthorityPhase.DrainIntent && nextPhase == ZoneLifecycleAuthorityPhase.Draining ||
                expectedPhase == ZoneLifecycleAuthorityPhase.Draining && nextPhase == ZoneLifecycleAuthorityPhase.DrainReady ||
                expectedPhase == ZoneLifecycleAuthorityPhase.DrainReady && nextPhase == ZoneLifecycleAuthorityPhase.LifecycleIntent)) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) ||
                    !placement.NormalCloseDrain || placement.LifecycleAuthority == null || !LeaseMatches(placement)) return false;
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                if (!CurrentNormalCloseAuthority(placement, current, expectedOriginalC2, retirementId,
                        expectedPhase, true) || current.Generation == long.MaxValue) return false;
                if (HasPendingLifecyclePersist(placement)) return false;
                ZoneLifecycleAuthorityRecord next = NextNormalCloseRecord(placement, current, nextPhase,
                    current.OperationIntent, current.Correlations);
                return TryPersistLifecycleAuthority(expectedOriginalC2.PlacementId, next, callback);
            }
        }
        internal bool IsCurrentNormalCloseLifecycle(ZoneLifecycleFullC2 expectedOriginalC2, string retirementId,
            ZoneLifecycleAuthorityPhase expectedPhase)
        {
            if (expectedOriginalC2 == null || expectedPhase is not (ZoneLifecycleAuthorityPhase.DrainIntent or
                ZoneLifecycleAuthorityPhase.Draining or ZoneLifecycleAuthorityPhase.DrainReady or
                ZoneLifecycleAuthorityPhase.LifecycleIntent)) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) ||
                    placement.LifecycleAuthority == null || placement.LifecycleAuthority.RecoveryCheckpointPending ||
                    RecoveryBootstrapBlocksEffects(placement) ||
                    placement.Outbox == null || placement.State is ZonePlacementOutboxState.Faulted or ZonePlacementOutboxState.Closed ||
                    expectedPhase != ZoneLifecycleAuthorityPhase.DrainIntent && !placement.NormalCloseDrain ||
                    !LeaseMatches(placement)) return false;
                return CurrentNormalCloseAuthority(placement, placement.LifecycleAuthority.Current,
                    expectedOriginalC2, retirementId, expectedPhase, true);
            }
        }
        /// <summary>Reports only production work admitted before CloseDrain; short-lived sender controls are excluded.</summary>
        internal bool TryGetNormalCloseDrainStatus(string id, out bool productionOutstanding, out bool closeEligible, out long finalEventSequence)
        {
            productionOutstanding = false; closeEligible = false; finalEventSequence = 0;
            lock (_gate)
            {
                if (!_placements.TryGetValue(id, out Placement p) || !p.NormalCloseDrain || p.Outbox == null || !LeaseMatches(p)) return false;
                foreach (Ticket ticket in _tickets.Values)
                {
                    if (!ReferenceEquals(ticket.Placement, p) || ticket.State == TicketState.Drained) continue;
                    if (ticket.ReservationTicket != null || ticket.OperationPermitTicket != null && (ticket.OperationPermitTicket.State == ZoneOperationPermitTicketState.Reserved || ticket.OperationPermitTicket.State == ZoneOperationPermitTicketState.ReleasePending)) { productionOutstanding = true; break; }
                }
                closeEligible = p.State == ZonePlacementOutboxState.CloseEligible && p.Outbox.CloseEligible;
                if (closeEligible) finalEventSequence = p.Outbox.FinalEventSequence;
                return true;
            }
        }
        internal ZoneNormalCloseStartResult TryStartTransferDrain(ZoneLifecycleFullC2 expectedOriginalC2,
            string retirementId, ZoneLifecycleSignedHandoff handoff,
            Action<ZonePlacementOutboxCompletion> callback)
        {
            if (expectedOriginalC2 == null || handoff == null ||
                !Guid.TryParseExact(retirementId, "D", out Guid parsedRetirementId) || parsedRetirementId == Guid.Empty ||
                parsedRetirementId.ToString("D") != retirementId || !handoff.Source.Equals(expectedOriginalC2))
                return ZoneNormalCloseStartResult.Rejected;
            lock (_gate)
            {
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting ||
                    !_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) ||
                    placement.SourceRetirement != null || placement.NormalCloseDrain || placement.TransferDrain ||
                    placement.State != ZonePlacementOutboxState.Active || placement.Outbox == null ||
                    placement.LifecycleAuthority == null || placement.LifecycleAuthority.RecoveryCheckpointPending ||
                    RecoveryBootstrapBlocksEffects(placement) ||
                    !LeaseMatches(placement))
                    return ZoneNormalCloseStartResult.Rejected;
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                if (!CurrentTransferSourceAuthority(placement, current, expectedOriginalC2) || current.Generation == long.MaxValue)
                    return ZoneNormalCloseStartResult.Rejected;
                if (current.PermitPhase == ZoneLifecyclePermitPhase.GrantIntent)
                    return ZoneNormalCloseStartResult.Deferred;
                if (HasPendingLifecyclePersist(placement)) return ZoneNormalCloseStartResult.Deferred;
                var correlations = new ZoneLifecycleCorrelations(current.Correlations.RecoveryId, retirementId,
                    handoff.TransferId, handoff.HandoffId, handoff.PayloadHash);
                ZoneLifecycleAuthorityRecord next = NextTransferDrainRecord(placement, current,
                    ZoneLifecycleAuthorityPhase.DrainIntent, ZoneLifecycleOperationIntent.Switch, correlations, handoff);
                if (!ZoneLifecycleAuthorityValidator.IsLegalDescendant(current, next))
                    return ZoneNormalCloseStartResult.Rejected;
                if (_heldControlJobs >= _maxControlJobs)
                    return ZoneNormalCloseStartResult.Deferred;
                Ticket ticket = RegisterTicket(placement, "LifecyclePersist", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, expectedOriginalC2.PlacementId,
                    () => PersistLifecycleAuthorityWorker(ticket, next)))
                    return ZoneNormalCloseStartResult.PersistPending;
                RollbackTicket(ticket);
                return _worker.IsAccepting ? ZoneNormalCloseStartResult.Deferred : ZoneNormalCloseStartResult.Rejected;
            }
        }
        internal bool TryAdvanceTransferDrainLifecycle(ZoneLifecycleFullC2 expectedOriginalC2,
            string retirementId, ZoneLifecycleSignedHandoff handoff,
            ZoneLifecycleAuthorityPhase expectedPhase, ZoneLifecycleAuthorityPhase nextPhase,
            Action<ZonePlacementOutboxCompletion> callback)
        {
            if (expectedOriginalC2 == null || handoff == null ||
                !(expectedPhase == ZoneLifecycleAuthorityPhase.DrainIntent && nextPhase == ZoneLifecycleAuthorityPhase.Draining ||
                  expectedPhase == ZoneLifecycleAuthorityPhase.Draining && nextPhase == ZoneLifecycleAuthorityPhase.DrainReady ||
                  expectedPhase == ZoneLifecycleAuthorityPhase.DrainReady && nextPhase == ZoneLifecycleAuthorityPhase.LifecycleIntent))
                return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) ||
                    !placement.TransferDrain || placement.LifecycleAuthority == null || !LeaseMatches(placement)) return false;
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                if (!CurrentTransferDrainAuthority(placement, current, expectedOriginalC2, retirementId, handoff,
                        expectedPhase) || current.Generation == long.MaxValue || HasPendingLifecyclePersist(placement)) return false;
                if (nextPhase == ZoneLifecycleAuthorityPhase.DrainReady && current.PermitPhase is not
                    (ZoneLifecyclePermitPhase.None or ZoneLifecyclePermitPhase.Released)) return false;
                ZoneLifecycleAuthorityRecord next = NextTransferDrainRecord(placement, current, nextPhase,
                    current.OperationIntent, current.Correlations, current.Handoff);
                return TryPersistLifecycleAuthority(expectedOriginalC2.PlacementId, next, callback);
            }
        }
        internal bool IsCurrentTransferDrainLifecycle(ZoneLifecycleFullC2 expectedOriginalC2,
            string retirementId, ZoneLifecycleSignedHandoff handoff, ZoneLifecycleAuthorityPhase expectedPhase)
        {
            if (expectedOriginalC2 == null || handoff == null || expectedPhase is not
                (ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining or
                 ZoneLifecycleAuthorityPhase.DrainReady or ZoneLifecycleAuthorityPhase.LifecycleIntent)) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) ||
                    placement.LifecycleAuthority == null || placement.LifecycleAuthority.RecoveryCheckpointPending ||
                    RecoveryBootstrapBlocksEffects(placement) ||
                    placement.Outbox == null || placement.State is ZonePlacementOutboxState.Faulted or ZonePlacementOutboxState.Closed ||
                    expectedPhase != ZoneLifecycleAuthorityPhase.DrainIntent && !placement.TransferDrain || !LeaseMatches(placement))
                    return false;
                return CurrentTransferDrainAuthority(placement, placement.LifecycleAuthority.Current,
                    expectedOriginalC2, retirementId, handoff, expectedPhase);
            }
        }
        internal bool CanAbortTransferDrainBeforePersistence(ZoneLifecycleFullC2 expectedOriginalC2)
        {
            if (expectedOriginalC2 == null) return false;
            lock (_gate)
            {
                return _placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) &&
                    placement.LifecycleAuthority != null && !placement.LifecycleAuthority.RecoveryCheckpointPending &&
                    !RecoveryBootstrapBlocksEffects(placement) &&
                    !placement.NormalCloseDrain && !placement.TransferDrain && placement.SourceRetirement == null &&
                    placement.State == ZonePlacementOutboxState.Active && placement.Outbox != null && LeaseMatches(placement) &&
                    CurrentTransferSourceAuthority(placement, placement.LifecycleAuthority.Current, expectedOriginalC2);
            }
        }
        internal bool TryBeginTransferDrain(ZoneLifecycleFullC2 expectedOriginalC2, string retirementId,
            ZoneLifecycleSignedHandoff handoff)
        {
            if (expectedOriginalC2 == null || handoff == null) return false;
            lock (_gate)
            {
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting ||
                    !_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) ||
                    placement.SourceRetirement != null || placement.NormalCloseDrain || placement.TransferDrain ||
                    placement.State != ZonePlacementOutboxState.Active || placement.Outbox == null || !LeaseMatches(placement) ||
                    placement.LifecycleAuthority == null || !CurrentTransferDrainAuthority(placement,
                        placement.LifecycleAuthority.Current, expectedOriginalC2, retirementId, handoff,
                        ZoneLifecycleAuthorityPhase.DrainIntent)) return false;
                placement.TransferDrain = true; return true;
            }
        }
        internal bool TryGetTransferDrainStatus(ZoneLifecycleFullC2 expectedOriginalC2, string retirementId,
            ZoneLifecycleSignedHandoff handoff, out bool productionOutstanding, out bool closeEligible,
            out long finalEventSequence)
        {
            productionOutstanding = false; closeEligible = false; finalEventSequence = 0;
            if (expectedOriginalC2 == null || handoff == null) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement) ||
                    !placement.TransferDrain || placement.Outbox == null || !LeaseMatches(placement) ||
                    placement.LifecycleAuthority == null) return false;
                ZoneLifecycleAuthorityPhase phase = placement.LifecycleAuthority.Current.Phase;
                if (phase is not (ZoneLifecycleAuthorityPhase.Draining or ZoneLifecycleAuthorityPhase.LifecycleIntent) ||
                    !CurrentTransferDrainAuthority(placement, placement.LifecycleAuthority.Current,
                        expectedOriginalC2, retirementId, handoff, phase)) return false;
                foreach (Ticket ticket in _tickets.Values)
                {
                    if (!ReferenceEquals(ticket.Placement, placement) || ticket.State == TicketState.Drained) continue;
                    if (ticket.ReservationTicket != null || ticket.OperationPermitTicket != null &&
                        ticket.OperationPermitTicket.State is ZoneOperationPermitTicketState.Reserved or ZoneOperationPermitTicketState.ReleasePending)
                    { productionOutstanding = true; break; }
                }
                closeEligible = placement.State == ZonePlacementOutboxState.CloseEligible && placement.Outbox.CloseEligible;
                if (closeEligible) finalEventSequence = placement.Outbox.FinalEventSequence;
                return true;
            }
        }
        internal bool TryReserveSourceRetirement(string id, long finalEventSequence, out ZonePlacementSourceRetireTicket ticket)
        {
            ticket = null;
            lock (_gate)
            {
                Placement p;
                if (!_admitting) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.RuntimeNotAdmitting);
                if (_shutdownRequested) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.ShutdownRequested);
                if (!_worker.IsAccepting) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.WorkerUnavailable);
                if (!_placements.TryGetValue(id, out p)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.RuntimePlacementAbsent);
                if (p.SourceRetirement != null) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.RetirementAlreadyReserved);
                if (RecoveryBootstrapBlocksEffects(p)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.RecoveryBlocked);
                if (p.State != ZonePlacementOutboxState.CloseEligible || p.Outbox == null || !p.Outbox.CloseEligible || p.Outbox.FinalEventSequence != finalEventSequence) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.SealOrFinalMismatch);
                if (_heldControlJobs >= _maxControlJobs) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.ControlCapacityBlocked);
                if (HasOutstandingTicket(p)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.OutstandingTicket);
                ticket = new ZonePlacementSourceRetireTicket(this, p, finalEventSequence); p.SourceRetirement = ticket;
                return true;
            }
        }

        internal bool HasLifecycleAuthority(string placementId)
        {
            lock (_gate) return !string.IsNullOrEmpty(placementId) && _placements.TryGetValue(placementId, out Placement placement) &&
                placement.LifecycleAuthority != null;
        }

        internal bool TryAdvanceSourceRetirementLifecycle(ZoneLifecycleFullC2 expectedOriginalC2,
            string retirementId, string reason, long finalEventSequence,
            ZoneLifecycleAuthorityPhase expectedPhase, ZoneLifecycleAuthorityPhase nextPhase,
            Action<ZonePlacementOutboxCompletion> callback)
        {
            if (expectedOriginalC2 == null || !(expectedPhase == ZoneLifecycleAuthorityPhase.LifecycleIntent && nextPhase == ZoneLifecycleAuthorityPhase.LifecycleRecorded ||
                expectedPhase == ZoneLifecycleAuthorityPhase.LifecycleRecorded && nextPhase == ZoneLifecycleAuthorityPhase.RetirementAccepted)) return false;
            lock (_gate)
            {
                if (!_admitting) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.RuntimeNotAdmitting);
                if (_shutdownRequested) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.ShutdownRequested);
                if (!_worker.IsAccepting) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.WorkerUnavailable);
                if (!_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.RuntimePlacementAbsent);
                if (placement.SourceRetirement != null) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.RetirementAlreadyReserved);
                if (placement.LifecycleAuthority == null) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.AuthorityGateRejected);
                if (placement.LifecycleAuthority.RecoveryCheckpointPending || RecoveryBootstrapBlocksEffects(placement)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.RecoveryBlocked);
                if (!LeaseMatches(placement)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.LeaseMismatch);
                if (!CurrentSourceRetirementAuthority(placement, placement.LifecycleAuthority.Current, expectedOriginalC2,
                    retirementId, reason, finalEventSequence, expectedPhase)) return false;
                if (placement.LifecycleAuthority.Current.Generation == long.MaxValue || HasPendingLifecyclePersist(placement)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.PendingPersist);
                if (_heldControlJobs >= _maxControlJobs) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.ControlCapacityBlocked);
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                ZoneLifecycleAuthorityRecord next = NextSourceRetirementRecord(current, nextPhase, null);
                return TryPersistLifecycleAuthority(expectedOriginalC2.PlacementId, next, callback);
            }
        }

        internal bool IsCurrentSourceRetirementLifecycle(ZoneLifecycleFullC2 expectedOriginalC2,
            string retirementId, string reason, long finalEventSequence, ZoneLifecycleAuthorityPhase expectedPhase)
            => TryGetCurrentSourceRetirementLifecycle(expectedOriginalC2, retirementId, reason,
                finalEventSequence, expectedPhase, out _);

        internal bool TryGetCurrentSourceRetirementLifecycle(ZoneLifecycleFullC2 expectedOriginalC2,
            string retirementId, string reason, long finalEventSequence, ZoneLifecycleAuthorityPhase expectedPhase,
            out bool recovery)
        {
            recovery = false;
            if (expectedOriginalC2 == null) return false;
            lock (_gate)
            {
                if (!_placements.TryGetValue(expectedOriginalC2.PlacementId, out Placement placement)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.RuntimePlacementAbsent);
                if (placement.LifecycleAuthority == null) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.AuthorityGateRejected);
                if (RecoveryBootstrapBlocksEffects(placement)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.RecoveryBlocked);
                if (!LeaseMatches(placement)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.LeaseMismatch);
                if (!CurrentSourceRetirementAuthority(placement, placement.LifecycleAuthority.Current,
                    expectedOriginalC2, retirementId, reason, finalEventSequence, expectedPhase)) return false;
                ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
                recovery = current.Correlations.RecoveryId.Length != 0;
                return recovery
                    ? current.RecoveryAction != ZoneLifecycleRecoveryAction.None
                    : current.RecoveryAction == ZoneLifecycleRecoveryAction.None;
            }
        }
        internal bool TryCommitSourceRetirement(ZonePlacementSourceRetireTicket ticket, Action<ZonePlacementOutboxCompletion> callback)
        {
            lock (_gate)
            {
                if (ticket == null || ticket.Owner != this || ticket.Started || ticket.Placement == null || !_placements.TryGetValue(ticket.Placement.Identity.PlacementId, out Placement current) || !ReferenceEquals(current, ticket.Placement) || !ReferenceEquals(current.SourceRetirement, ticket)) return false;
                if (_shutdownRequested || !_admitting || !_worker.IsAccepting || current.LifecycleAuthority != null || current.State != ZonePlacementOutboxState.CloseEligible || current.Outbox == null || !current.Outbox.CloseEligible || current.Outbox.FinalEventSequence != ticket.FinalEventSequence || _heldControlJobs >= _maxControlJobs || HasOutstandingTicket(current))
                {
                    current.SourceRetirement = null;
                    return false;
                }
                ticket.Started = true;
                Ticket operation = RegisterTicket(current, "SourceRetire", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, current.Identity.PlacementId, () => SourceRetireWorker(operation, ticket))) return true;
                RollbackTicket(operation); ticket.Started = false; current.SourceRetirement = null; return false;
            }
        }

        /// <summary>
        /// Retires a lifecycle-authorized outbox while transferring its common lease and metadata
        /// writer to an opaque obligation. The caller must take that obligation from the completion.
        /// </summary>
        internal bool TryCommitLifecycleSourceRetirement(ZonePlacementSourceRetireTicket ticket, Action<ZonePlacementOutboxCompletion> callback)
        {
            lock (_gate)
            {
                if (ticket == null || ticket.Owner != this || ticket.Started || ticket.Placement == null || !_placements.TryGetValue(ticket.Placement.Identity.PlacementId, out Placement current) || !ReferenceEquals(current, ticket.Placement) || !ReferenceEquals(current.SourceRetirement, ticket)) return false;
                ZoneLifecycleAuthorityRecord authority = current.LifecycleAuthority?.Current;
                if (_shutdownRequested || !_admitting || !_worker.IsAccepting || authority == null || current.LifecycleAuthority.RecoveryCheckpointPending || RecoveryBootstrapBlocksEffects(current) ||
                    authority.Phase != ZoneLifecycleAuthorityPhase.RetirementAccepted || authority.Outbox.SealState != ZoneLifecycleOutboxSealState.Sealed ||
                    authority.Outbox.FinalSequence != ticket.FinalEventSequence || current.State != ZonePlacementOutboxState.CloseEligible ||
                    current.Outbox == null || !current.Outbox.CloseEligible || current.Outbox.FinalEventSequence != ticket.FinalEventSequence ||
                    _heldControlJobs >= _maxControlJobs || HasOutstandingTicket(current))
                {
                    current.SourceRetirement = null;
                    return false;
                }
                ticket.Started = true;
                Ticket operation = RegisterTicket(current, "LifecycleSourceRetire", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, current.Identity.PlacementId, () => LifecycleSourceRetireWorker(operation, ticket))) return true;
                RollbackTicket(operation); ticket.Started = false; current.SourceRetirement = null; return false;
            }
        }

        internal bool TryPersistRetiredLifecycleAuthority(ZoneLifecycleMetadataRetirementOwnership ownership,
            ZoneLifecycleFullC2 expectedOriginalC2, string retirementId, string reason, long finalEventSequence,
            ZoneLifecycleRetirementReceipt receipt, ZoneLifecycleAuthorityPhase expectedPhase,
            ZoneLifecycleAuthorityPhase nextPhase, Action<ZonePlacementOutboxCompletion> callback)
        {
            if (ownership == null || expectedOriginalC2 == null ||
                !(expectedPhase == ZoneLifecycleAuthorityPhase.RetirementAccepted && nextPhase == ZoneLifecycleAuthorityPhase.ReceiptReady ||
                  expectedPhase == ZoneLifecycleAuthorityPhase.ReceiptReady && nextPhase == ZoneLifecycleAuthorityPhase.Confirmed) ||
                !ownership.TryGetRuntimePlacement(this, out Placement placement, out bool recoveryCheckpointPending) ||
                recoveryCheckpointPending) return false;
            lock (_gate)
            {
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting || _heldControlJobs >= _maxControlJobs ||
                    HasOutstandingTicket(placement) || !ownership.TryGetRuntimePlacement(this, out Placement currentPlacement,
                        out recoveryCheckpointPending) || recoveryCheckpointPending || !ReferenceEquals(currentPlacement, placement)) return false;
                ZoneLifecycleAuthorityRecord current;
                try { current = ownership.Current; }
                catch { return false; }
                if (!CurrentDetachedRetirementAuthority(current, expectedOriginalC2, retirementId, reason,
                        finalEventSequence, expectedPhase) || current.Generation == long.MaxValue) return false;
                ZoneLifecycleAuthorityRecord next = NextSourceRetirementRecord(current, nextPhase, receipt);
                if (!ZoneLifecycleAuthorityValidator.IsLegalDescendant(current, next)) return false;
                Ticket ticket = RegisterTicket(placement, "RetiredLifecyclePersist", 0, true, callback);
                if (_worker.TryEnqueue(_runtimeId, expectedOriginalC2.PlacementId,
                    () => PersistRetiredLifecycleAuthorityWorker(ticket, ownership, next))) return true;
                RollbackTicket(ticket); return false;
            }
        }

        internal bool IsCurrentRetiredLifecycleAuthority(ZoneLifecycleMetadataRetirementOwnership ownership,
            ZoneLifecycleFullC2 expectedOriginalC2, string retirementId, string reason, long finalEventSequence,
            ZoneLifecycleRetirementReceipt receipt, ZoneLifecycleAuthorityPhase expectedPhase)
        {
            if (ownership == null || expectedOriginalC2 == null || !ownership.TryGetRuntimePlacement(this, out _)) return false;
            try
            {
                ZoneLifecycleAuthorityRecord current = ownership.Current;
                return CurrentDetachedRetirementAuthority(current, expectedOriginalC2, retirementId, reason,
                    finalEventSequence, expectedPhase) &&
                    (expectedPhase is ZoneLifecycleAuthorityPhase.ReceiptReady or ZoneLifecycleAuthorityPhase.Confirmed ?
                        Equals(current.Receipt, receipt) : current.Receipt == null);
            }
            catch { return false; }
        }

        public int DrainCompletions()
        {
            PumpNormalCloseLeases();
            FaultExpiredReservations();
            int result = 0;
            while (true)
            {
                ZonePlacementOutboxCompletion completion;
                lock (_gate)
                {
                    if (_completions.Count == 0) return result;
                    completion = _completions.Dequeue(); ApplyOpenAdmission(completion);
                    if (completion.Ticket != null && completion.Ticket.State == TicketState.CompletionQueued) completion.Ticket.State = TicketState.Delivering;
                }
                if (completion.Kind == ZonePlacementOutboxCompletionKind.OperationPermitReleased)
                    FinalizeOperationPermitRelease(completion);
                try { if (completion.Callback != null) completion.Callback(completion); }
                catch { /* User callbacks cannot retain a permit or block later frame completions. */ }
                finally
                {
                    completion.DisposeUnclaimedLifecycleRetirementOwnership();
                    lock (_gate) { DrainTicket(completion.Ticket); }
                }
                result++;
            }
        }

        public void RequestShutdown(Action<ZonePlacementOutboxCompletion> callback = null)
        {
            bool schedule = false;
            lock (_gate)
            {
                if (_shutdownRequested) return;
                _shutdownRequested = true; _admitting = false; _shutdownFence = _ordinal; _shutdownRequestedTimestamp = _monotonicTicks(); _hasShutdownTimestamp = true; _shutdownCallback = callback; schedule = true;
            }
            if (schedule && _worker.IsAccepting) _worker.TryEnqueue(_runtimeId, "__shutdown", MaybeShutdownReadyWorker);
        }
        private Action<ZonePlacementOutboxCompletion> _shutdownCallback;

        public void CompleteShutdown()
        {
            lock (_gate) { if (!_shutdownReady || _unregistered) return; _unregistered = true; }
            _worker.Unregister(this);
            if (_ownsWorker && _worker.IsStopped) _worker.Dispose();
        }

        private bool TryControl(string id, string operation, Action<ZonePlacementOutboxCompletion> callback, Action<Ticket> workerAction)
        {
            lock (_gate)
            {
                Placement p;
                if (!_admitting || _shutdownRequested || !_worker.IsAccepting || !_placements.TryGetValue(id, out p) || p.SourceRetirement != null || RecoveryBootstrapBlocksEffects(p) || p.State == ZonePlacementOutboxState.Opening || p.State == ZonePlacementOutboxState.Faulted || p.State == ZonePlacementOutboxState.Closed || _heldControlJobs >= _maxControlJobs) return false;
                Ticket t = RegisterTicket(p, operation, 0, true, callback);
                if (!_worker.TryEnqueue(_runtimeId, id, () => workerAction(t))) { RollbackTicket(t); return false; }
                return true;
            }
        }
        private Ticket RegisterTicket(Placement p, string op, long bytes, bool control, Action<ZonePlacementOutboxCompletion> callback)
        {
            Ticket t = new Ticket(_runtimeId, ++_ordinal, p, op, bytes, control, callback); _tickets.Add(t.Ordinal, t);
            if (control) _heldControlJobs++; else { _heldDataJobs++; _heldDataBytes += bytes; }
            return t;
        }
        private void RollbackOpen(Ticket t) { _placements.Remove(t.Placement.Identity.PlacementId); RollbackTicket(t); }
        private void RollbackTicket(Ticket t) { _tickets.Remove(t.Ordinal); if (t.Control) _heldControlJobs--; else { _heldDataJobs--; _heldDataBytes -= t.Bytes; } }
        private bool HasOutstandingTicket(Placement placement)
        {
            foreach (Ticket ticket in _tickets.Values) if (ReferenceEquals(ticket.Placement, placement) && ticket.State != TicketState.Drained) return true;
            return false;
        }
        private bool HasPendingLifecyclePersist(Placement placement)
        {
            foreach (Ticket ticket in _tickets.Values)
                if (ReferenceEquals(ticket.Placement, placement) && ticket.State != TicketState.Drained &&
                    ticket.Operation == "LifecyclePersist") return true;
            return false;
        }

        private void OpenWorker(Ticket t)
        {
            Start(t);
            try
            {
                Placement p = t.Placement; p.Lease = _leases.Acquire(p.Identity, p.LeaseMode); CaptureLeaseSnapshot(p);
                if (!LeaseMatches(p)) throw new InvalidOperationException("Ownership lease is not current.");
                IZoneOutboxWriteFaultInjector faults = (_leases as IZoneOutboxRuntimeWriteFaultProvider) == null ? null : ((IZoneOutboxRuntimeWriteFaultProvider)_leases).GetWriteFaultInjector(p.Identity, p.OpenMode);
                IZoneLifecycleAuthorityWriteFaultInjector lifecycleFaults = (_leases as IZoneLifecycleAuthorityRuntimeWriteFaultProvider) == null ? null : ((IZoneLifecycleAuthorityRuntimeWriteFaultProvider)_leases).GetLifecycleWriteFaultInjector(p.Identity, p.OpenMode);
                IZoneOutboxUuidSource uuidSource = (_leases as IZoneOutboxRuntimeUuidSourceProvider) == null ? null : ((IZoneOutboxRuntimeUuidSourceProvider)_leases).GetUuidSource(p.Identity, p.OpenMode);
                if (p.LifecycleAuthorizedOpen != null)
                    p.LifecycleAuthority = ZoneLifecycleAuthorityHandle.CreateAuthorized(p.LifecycleAuthorizedOpen, p.Lease, lifecycleFaults);
                else if (p.LifecycleRecoveryOpen != null)
                    p.LifecycleAuthority = ZoneLifecycleAuthorityHandle.OpenRecovery(p.LifecycleRecoveryOpen, p.Lease, lifecycleFaults);
                else if (p.LifecycleRecoveryBootstrapOpen != null || p.LifecycleRecoveryBootstrapPrepare != null)
                    p.LifecycleAuthority = ZoneLifecycleAuthorityHandle.OpenRecoveryBootstrap(
                        p.LifecycleRecoveryBootstrapOpen?.Prepare ?? p.LifecycleRecoveryBootstrapPrepare,
                        p.Lease, lifecycleFaults);
                p.Outbox = p.OpenMode == ZonePlacementOpenMode.CreateNew ? ZoneDurableOutbox.CreateNew(p.Path, p.Identity, p.Limits, p.Lease, uuidSource, faults) : ZoneDurableOutbox.OpenExisting(p.Path, p.Identity, p.Limits, p.Lease, uuidSource, faults);
                if (p.LifecycleRecoveryOpen != null || p.LifecycleRecoveryBootstrapOpen != null ||
                    p.LifecycleRecoveryBootstrapPrepare != null)
                    ValidateRecoveredOutbox(p.LifecycleAuthority.Current, p.Outbox.CaptureLifecycleSnapshot());
                if (p.LifecycleRecoveryBootstrapOpen != null || p.LifecycleRecoveryBootstrapPrepare != null)
                {
                    ZoneLifecycleOutboxSnapshot snapshot = p.Outbox.CaptureLifecycleSnapshot();
                    p.LifecycleAuthority.PrepareRecoveryBootstrap(
                        p.LifecycleRecoveryBootstrapOpen?.Prepare ?? p.LifecycleRecoveryBootstrapPrepare, snapshot);
                    if (p.LifecycleRecoveryBootstrapOpen != null && !p.LifecycleAuthority.RecoveryBootstrapTerminal)
                        p.LifecycleAuthority.EnterRecoveryClaimPending(p.LifecycleRecoveryBootstrapOpen.Owner, snapshot);
                    else if (p.LifecycleRecoveryBootstrapPrepare != null)
                    {
                        p.RecoveryBootstrapPrepared = new ZoneLifecycleRecoveryBootstrapPrepared(this, p,
                            p.LifecycleAuthority, p.LifecycleAuthority.RecoveryBootstrapTerminal ?
                                ZoneLifecycleRecoveryBootstrapPreparedKind.TerminalCleanup :
                                ZoneLifecycleRecoveryBootstrapPreparedKind.Recoverable);
                        QueueCompletion(t, ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapPrepared,
                            null, null, null, null, null, null, p.RecoveryBootstrapPrepared);
                        return;
                    }
                }
                QueueCompletion(t, ZonePlacementOutboxCompletionKind.OpenSucceeded, null, null, null, null, p.LifecycleAuthority);
            }
            catch (Exception error) { CleanupPlacementWorker(t.Placement); QueueCompletion(t, ZonePlacementOutboxCompletionKind.Faulted, null, null, error); }
        }
        private void EnterRecoveryBootstrapWorker(Ticket ticket,
            ZoneLifecycleRecoveryBootstrapPrepared prepared,
            ZoneLifecycleRecoveryBootstrapOwnerBinding owner)
        {
            Start(ticket);
            try
            {
                Placement placement = ticket.Placement;
                ZoneLifecycleOutboxSnapshot snapshot;
                lock (_gate)
                {
                    if (prepared == null || owner == null || prepared.Owner != this || !prepared.EnterAccepted ||
                        prepared.Kind != ZoneLifecycleRecoveryBootstrapPreparedKind.Recoverable ||
                        !_placements.TryGetValue(placement.Identity.PlacementId, out Placement current) ||
                        !ReferenceEquals(current, placement) || !ReferenceEquals(placement.RecoveryBootstrapPrepared, prepared) ||
                        !ReferenceEquals(placement.LifecycleAuthority, prepared.Authority) || placement.Outbox == null ||
                        placement.State != ZonePlacementOutboxState.Draining || !LeaseMatches(placement))
                        throw new InvalidOperationException("Prepared recovery bootstrap is no longer current.");
                    snapshot = placement.Outbox.CaptureLifecycleSnapshot();
                }
                if (!placement.LifecycleAuthority.CanEnterRecoveryClaimPending(owner, snapshot))
                    throw new InvalidOperationException("Prepared recovery bootstrap evidence changed before entry.");
                placement.LifecycleAuthority.EnterRecoveryClaimPending(owner, snapshot);
                lock (_gate)
                {
                    if (!ReferenceEquals(placement.RecoveryBootstrapPrepared, prepared))
                        throw new InvalidOperationException("Prepared recovery bootstrap capability changed during entry.");
                    placement.RecoveryBootstrapPrepared = null;
                }
                QueueCompletion(ticket, ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEntered,
                    null, null, null, null, placement.LifecycleAuthority);
            }
            catch (Exception error)
            {
                QueueCompletion(ticket, ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEnterRejected,
                    null, null, null, error, null, null, prepared);
            }
        }

        private void EnterRecoveryBootstrapWorker(Ticket ticket,
            ZoneLifecycleRecoveryBootstrapPrepared prepared,
            ZoneLifecycleRecoveryInitialOwnerBinding binding)
        {
            Start(ticket);
            try
            {
                Placement placement = ticket.Placement;
                ZoneLifecycleOutboxSnapshot snapshot;
                lock (_gate)
                {
                    if (prepared == null || binding == null || prepared.Owner != this || !prepared.EnterAccepted ||
                        prepared.Kind != ZoneLifecycleRecoveryBootstrapPreparedKind.Recoverable ||
                        !_placements.TryGetValue(placement.Identity.PlacementId, out Placement current) ||
                        !ReferenceEquals(current, placement) || !ReferenceEquals(placement.RecoveryBootstrapPrepared, prepared) ||
                        !ReferenceEquals(placement.LifecycleAuthority, prepared.Authority) || placement.Outbox == null ||
                        placement.State != ZonePlacementOutboxState.Draining || !LeaseMatches(placement))
                        throw new InvalidOperationException("Prepared recovery bootstrap is no longer current.");
                    snapshot = placement.Outbox.CaptureLifecycleSnapshot();
                }
                if (!placement.LifecycleAuthority.CanEnterRecoveryClaimPending(binding, snapshot))
                    throw new InvalidOperationException("Typed recovery owner binding changed before entry.");
#if UNITY_EDITOR
                EditorBeforeTypedRecoveryBootstrapEnterForTests?.Invoke();
#endif
                placement.LifecycleAuthority.EnterRecoveryClaimPending(binding, snapshot);
                lock (_gate)
                {
                    if (!ReferenceEquals(placement.RecoveryBootstrapPrepared, prepared))
                        throw new InvalidOperationException("Prepared recovery bootstrap capability changed during entry.");
                    placement.RecoveryBootstrapPrepared = null;
                }
                QueueCompletion(ticket, ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEntered,
                    null, null, null, null, placement.LifecycleAuthority);
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    if (prepared != null && prepared.EnterAccepted && prepared.Authority != null &&
                        !prepared.Authority.RecoveryBootstrapEnterAttempted)
                        prepared.EnterAccepted = false;
                }
                QueueCompletion(ticket, ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEnterRejected,
                    null, null, null, error, null, null, prepared);
            }
        }
        private void PersistLifecycleAuthorityWorker(Ticket ticket, ZoneLifecycleAuthorityRecord next)
        {
            Start(ticket);
            try
            {
                RequireLease(ticket.Placement);
                ticket.Placement.LifecycleAuthority.PersistFromPersistenceWorker(next);
                QueueCompletion(ticket, ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted, null, null, null, null, ticket.Placement.LifecycleAuthority);
            }
            catch (Exception error) { Fault(ticket, error); }
        }
        private void RefreshRecoveryProofWorker(Ticket ticket,
            ZoneLifecycleRecoveryProofRefreshCapability capability, bool legacyCompletionKind)
        {
            Start(ticket);
            try
            {
                Placement placement = ticket.Placement;
                bool refreshed = placement.LifecycleAuthority != null && placement.Outbox != null &&
                    ReferenceEquals(capability.Owner, placement.LifecycleAuthority) &&
                    placement.LifecycleAuthority.TryRefreshRecoveryProof(capability,
                        ZoneLifecycleAuthorityHandle.RecoveryBootstrapMinimumLeaseRemaining,
                        () => placement.Outbox?.CaptureLifecycleSnapshot());
                QueueCompletion(ticket, refreshed ?
                        (legacyCompletionKind ? ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapOfferRefreshed :
                            ZonePlacementOutboxCompletionKind.LifecycleRecoveryProofRefreshed) :
                        (legacyCompletionKind ? ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapOfferRefreshUnavailable :
                            ZonePlacementOutboxCompletionKind.LifecycleRecoveryProofRefreshUnavailable),
                    null, null, refreshed ? null : new InvalidOperationException("Recovery bootstrap lease proof refresh was unavailable."));
            }
            catch (Exception error)
            {
                QueueCompletion(ticket, legacyCompletionKind ?
                        ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapOfferRefreshUnavailable :
                        ZonePlacementOutboxCompletionKind.LifecycleRecoveryProofRefreshUnavailable,
                    null, null, error);
            }
        }
        private void AcknowledgeRecoveryClaimWorker(Ticket ticket, ZoneLifecycleRecoveryClaimAcknowledgement claim)
        {
            Start(ticket);
            try
            {
                bool acknowledged = ticket.Placement.LifecycleAuthority != null &&
                    ticket.Placement.LifecycleAuthority.TryAcknowledgeRecoveryClaimFromWorker(claim);
                QueueCompletion(ticket, acknowledged ? ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimAcknowledged :
                    ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimRejected,
                    null, null, acknowledged ? null : new InvalidOperationException("Recovery claim acknowledgement was rejected."));
            }
            catch (Exception error)
            {
                QueueCompletion(ticket, ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimRejected,
                    null, null, error);
            }
        }

        private void ApplyRecoveryClaimAckWorker(Ticket ticket,
            ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement)
        {
            Start(ticket);
            try
            {
                Placement placement = ticket.Placement;
                ZoneLifecycleOutboxSnapshot snapshot;
                lock (_gate)
                {
                    if (!_placements.TryGetValue(placement.Identity.PlacementId, out Placement current) ||
                        !ReferenceEquals(current, placement) || placement.State != ZonePlacementOutboxState.Draining ||
                        placement.Outbox == null || placement.LifecycleAuthority == null ||
                        !ReferenceEquals(acknowledgement.Request.Owner, placement.LifecycleAuthority) ||
                        !LeaseMatches(placement))
                        throw new InvalidOperationException("Typed recovery acknowledgement is no longer current.");
                    snapshot = placement.Outbox.CaptureLifecycleSnapshot();
                }
                if (!placement.LifecycleAuthority.CanApplyVerifiedClaimAck(acknowledgement, snapshot, true))
                    throw new InvalidOperationException("Typed recovery acknowledgement changed before worker apply.");
#if UNITY_EDITOR
                EditorBeforeTypedRecoveryClaimApplyForTests?.Invoke();
#endif
                lock (_gate)
                {
                    if (!_placements.TryGetValue(placement.Identity.PlacementId, out Placement current) ||
                        !ReferenceEquals(current, placement) || placement.Outbox == null ||
                        placement.LifecycleAuthority == null || !LeaseMatches(placement))
                        throw new InvalidOperationException("Typed recovery acknowledgement was fenced before apply.");
                    snapshot = placement.Outbox.CaptureLifecycleSnapshot();
                }
                bool applied = placement.LifecycleAuthority.TryApplyVerifiedClaimAckFromWorker(acknowledgement, snapshot);
                QueueCompletion(ticket, applied ? ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied :
                    ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimRejected,
                    null, null, applied ? null : new InvalidOperationException("Typed recovery acknowledgement was rejected."));
            }
            catch (Exception error)
            {
                QueueCompletion(ticket, ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimRejected,
                    null, null, error);
            }
        }
        private void CommitWorker(Ticket t, ZoneOutboxReservation reservation, DateTime now)
        {
            Start(t);
            try { RequireLease(t.Placement); ZoneProgressEvent value = t.Placement.Outbox.CommitReserved(reservation, now); QueueCompletion(t, ZonePlacementOutboxCompletionKind.DurableEnqueued, value, null, null); }
            catch (ZoneOutboxPersistedButFencedException persisted) { t.Placement.State = ZonePlacementOutboxState.Faulted; QueueCompletion(t, ZonePlacementOutboxCompletionKind.PersistedButFenced, persisted.Event, persisted.TransportBytes, persisted); ScheduleFaultCleanup(t.Placement); }
            catch (Exception error) { Fault(t, error); }
        }
        private void ReadWorker(Ticket t)
        {
            Start(t);
            try
            {
                RequireLease(t.Placement); ZoneOutboxPendingEvent pending; ZoneOutboxLeaseProof proof = null;
                if (t.Placement.Lease is IZoneOutboxAuthoritativeLease) pending = t.Placement.Outbox.TryReadOldestPendingForTransport(out proof);
                else pending = t.Placement.Outbox.ReadOldestPending();
                QueueCompletion(t, ZonePlacementOutboxCompletionKind.ReadOldestPending, pending == null ? null : pending.Event, pending == null ? null : pending.TransportBytes, proof, null);
            }
            catch (Exception e) { Fault(t, e); }
        }
        private void ReleaseOperationPermitWorker(Ticket t)
        {
            Start(t);
            try
            {
                RequireLease(t.Placement);
                QueueCompletion(t, ZonePlacementOutboxCompletionKind.OperationPermitReleased, null, null, null);
            }
            catch (Exception error)
            {
                if (t.OperationPermitTicket != null) t.OperationPermitTicket.State = ZoneOperationPermitTicketState.Faulted;
                Fault(t, error);
            }
        }

        private void FinalizeOperationPermitRelease(ZonePlacementOutboxCompletion completion)
        {
            Ticket ticket = completion.Ticket;
            try
            {
                if (ticket == null || ticket.OperationPermitTicket == null || ticket.OperationPermitTicket.State != ZoneOperationPermitTicketState.ReleasePending)
                    throw new InvalidOperationException("Operation permit release is no longer current.");
                ticket.Placement.Outbox.CancelOperationPermitReservation(ticket.OperationPermitReservation);
                ticket.OperationPermitTicket.State = ZoneOperationPermitTicketState.Released;
            }
            catch (Exception error)
            {
                if (ticket != null && ticket.OperationPermitTicket != null) ticket.OperationPermitTicket.State = ZoneOperationPermitTicketState.Faulted;
                if (ticket != null)
                {
                    ticket.Placement.State = ZonePlacementOutboxState.Faulted;
                    ScheduleFaultCleanup(ticket.Placement);
                }
                completion.ReplaceWithFailure(ZonePlacementOutboxCompletionKind.Faulted, error);
            }
        }

        private void CancelReservationWorker(Ticket t)
        {
            Start(t);
            try { RequireLease(t.Placement); t.Placement.Outbox.CancelReservation(t.OutboxReservation); t.ReservationTicket.State = ZonePlacementOutboxReservationTicketState.Canceled; QueueCompletion(t, ZonePlacementOutboxCompletionKind.ReservationCanceled, null, null, null); }
            catch (Exception error) { if (t.ReservationTicket != null) t.ReservationTicket.State = ZonePlacementOutboxReservationTicketState.ShutdownFaulted; Fault(t, error); }
        }
        private void ReadTransportWorker(Ticket t)
        {
            Start(t);
            try
            {
                RequireLease(t.Placement);
                if (!(t.Placement.Lease is IZoneOutboxAuthoritativeLease)) throw new InvalidOperationException("Transport reads require an authoritative lease capability.");
                ZoneOutboxPendingEvent pending = t.Placement.Outbox.TryReadOldestPendingForTransport(out ZoneOutboxLeaseProof proof);
                QueueCompletion(t, ZonePlacementOutboxCompletionKind.ReadOldestPending, pending == null ? null : pending.Event, pending == null ? null : pending.TransportBytes, proof, null);
            }
            catch (Exception e) { Fault(t, e); }
        }
        private void RefreshTransportProofWorker(Ticket t, TimeSpan minimumRemaining)
        {
            Start(t);
            if (!LeaseMatches(t.Placement))
            {
                Fault(t, new InvalidOperationException("Ownership lease is not current."));
                return;
            }
            try
            {
                IZoneOutboxAuthoritativeLease authority = t.Placement.Lease as IZoneOutboxAuthoritativeLease;
                if (authority == null || t.Placement.LeaseMode != ZoneOutboxOwnershipMode.Active || !authority.TryRefreshAndCapture(minimumRemaining, out ZoneOutboxLeaseProof proof) || proof == null || proof.Mode != ZoneOutboxOwnershipMode.Active || proof.FencingToken != t.Placement.FencingToken || !SameIdentity(proof.Identity, t.Placement.Identity))
                {
                    QueueCompletion(t, ZonePlacementOutboxCompletionKind.TransportProofRefreshUnavailable, null, null, new InvalidOperationException("Transport proof refresh was rejected by its authority."));
                    return;
                }
                QueueCompletion(t, ZonePlacementOutboxCompletionKind.TransportProofRefreshed, null, null, proof, null);
            }
            catch (Exception e) { QueueCompletion(t, ZonePlacementOutboxCompletionKind.TransportProofRefreshUnavailable, null, null, e); }
        }
        private void AckWorker(Ticket t, ZoneOutboxTerminalAck ack) { Start(t); try { RequireLease(t.Placement); t.Placement.Outbox.AcknowledgeTerminal(ack); QueueCompletion(t, ZonePlacementOutboxCompletionKind.TerminalAcknowledged, null, null, null); if (t.Placement.Outbox.CloseEligible) { t.Placement.State = ZonePlacementOutboxState.CloseEligible; QueueSecondary(t.Placement, ZonePlacementOutboxCompletionKind.CloseEligible, t.Callback); } } catch (Exception e) { Fault(t, e); } }
        private void RecoveredCompleteWorker(Ticket t, bool claimPendingAllowed)
        {
            Start(t);
            Placement placement = t.Placement;
            try
            {
                ZoneLifecycleAuthorityHandle authority = placement.LifecycleAuthority;
                bool offerPending = claimPendingAllowed && authority != null && authority.RecoveryClaimPending;
                if (authority == null || placement.Outbox == null || (authority.RecoveryCheckpointPending && !offerPending) ||
                    (authority.RecoveryClaim == null && !offerPending) ||
                    authority.Current.Phase != ZoneLifecycleAuthorityPhase.Confirmed || authority.Current.Correlations.RecoveryId.Length == 0 ||
                    authority.Current.Receipt == null)
                    throw new InvalidOperationException("Recovery completion is no longer authorized.");
                RequireLease(placement);
                string sidecarPath = authority.SidecarPath, journalPath = placement.Outbox.JournalPath;
                IZoneOutboxOwnershipLease lease = placement.Outbox.DetachLeaseForRecoveryCompletion();
                try
                {
                    authority.CloseAttached();
                    File.Delete(sidecarPath);
                    File.Delete(journalPath);
                    File.Delete(journalPath + ".lock");
                }
                finally { lease.Dispose(); }
                placement.Outbox = null; placement.Lease = null; placement.LifecycleAuthority = null; placement.State = ZonePlacementOutboxState.Closed;
                lock (_gate)
                {
                    if (_placements.TryGetValue(placement.Identity.PlacementId, out Placement current) && ReferenceEquals(current, placement))
                        _placements.Remove(placement.Identity.PlacementId);
                }
                QueueCompletion(t, ZonePlacementOutboxCompletionKind.LifecycleRecoveryCompleted, null, null, null);
            }
            catch (Exception error) { placement.State = ZonePlacementOutboxState.Faulted; QueueCompletion(t, ZonePlacementOutboxCompletionKind.Faulted, null, null, error); }
        }
        private void RecoveredAckWorker(Ticket t, ZoneOutboxTerminalAck ack)
        {
            Start(t);
            try
            {
                RequireLease(t.Placement);
                t.Placement.Outbox.AcknowledgeTerminal(ack);
                QueueCompletion(t, ZonePlacementOutboxCompletionKind.TerminalAcknowledged, null, null, null);
            }
            catch (Exception e) { Fault(t, e); }
        }
        private void RecoveredSealWorker(Ticket t)
        {
            Start(t);
            try
            {
                RequireLease(t.Placement);
                if (!t.Placement.Outbox.IsSealed) t.Placement.Outbox.Seal();
                QueueCompletion(t, ZonePlacementOutboxCompletionKind.Sealed, null, null, null);
            }
            catch (Exception e) { Fault(t, e); }
        }
        private void SealWorker(Ticket t) { Start(t); try { RequireLease(t.Placement); if (!t.Placement.Outbox.IsSealed) t.Placement.Outbox.Seal(); t.Placement.State = ZonePlacementOutboxState.Draining; QueueCompletion(t, ZonePlacementOutboxCompletionKind.Sealed, null, null, null); if (t.Placement.Outbox.CloseEligible) { t.Placement.State = ZonePlacementOutboxState.CloseEligible; QueueSecondary(t.Placement, ZonePlacementOutboxCompletionKind.CloseEligible, t.Callback); } } catch (Exception e) { Fault(t, e); } }
        private void CloseWorker(Ticket t) { Start(t); try { RequireLease(t.Placement); if (!t.Placement.Outbox.CloseEligible) throw new InvalidOperationException("Outbox is not close eligible."); CleanupPlacementWorker(t.Placement); QueueCompletion(t, ZonePlacementOutboxCompletionKind.CloseEligible, null, null, null); } catch (Exception e) { Fault(t, e); } }
        private void SourceRetireWorker(Ticket t, ZonePlacementSourceRetireTicket retire)
        {
            Start(t);
            try
            {
                if (retire == null || !ReferenceEquals(retire.Placement, t.Placement) || !t.Placement.Outbox.CloseEligible || t.Placement.Outbox.FinalEventSequence != retire.FinalEventSequence) throw new InvalidOperationException("Source retirement is no longer close eligible.");
                RequireLease(t.Placement); RetireSourcePlacementWorker(t.Placement); QueueCompletion(t, ZonePlacementOutboxCompletionKind.SourceRetired, null, null, null);
            }
            catch (Exception e) { t.Placement.State = ZonePlacementOutboxState.Faulted; QueueCompletion(t, ZonePlacementOutboxCompletionKind.Faulted, null, null, e); }
        }
        private void Start(Ticket t) { lock (_gate) if (t.State == TicketState.Queued) t.State = TicketState.Running; }
        private void Fault(Ticket t, Exception error) { t.Placement.State = ZonePlacementOutboxState.Faulted; FaultUnusedReservations(t.Placement); QueueCompletion(t, ZonePlacementOutboxCompletionKind.Faulted, null, null, error); ScheduleFaultCleanup(t.Placement); }
        private void QueueSecondary(Placement p, ZonePlacementOutboxCompletionKind kind, Action<ZonePlacementOutboxCompletion> callback) { lock (_gate) _completions.Enqueue(new ZonePlacementOutboxCompletion(p.Identity.PlacementId, kind, null, null, null, null, null, callback)); }
        private void QueueCompletion(Ticket t, ZonePlacementOutboxCompletionKind kind, ZoneProgressEvent value, byte[] bytes, Exception error) { QueueCompletion(t, kind, value, bytes, null, error); }
        private void QueueCompletion(Ticket t, ZonePlacementOutboxCompletionKind kind, ZoneProgressEvent value, byte[] bytes, ZoneOutboxLeaseProof proof, Exception error,
            ZoneLifecycleAuthorityHandle authority = null, ZoneLifecycleMetadataRetirementOwnership retirementOwnership = null,
            ZoneLifecycleRecoveryBootstrapPrepared recoveryBootstrapPrepared = null)
        {
            lock (_gate)
            {
                if (t.State == TicketState.CompletionQueued || t.State == TicketState.Drained) return;
                t.State = TicketState.CompletionQueued; t.Completion = new ZonePlacementOutboxCompletion(t.Placement.Identity.PlacementId, kind, value, bytes, proof, error, t, t.Callback, authority, retirementOwnership, recoveryBootstrapPrepared); _completions.Enqueue(t.Completion);
            }
            MaybeShutdownReadyWorker();
        }
        private void ApplyOpenAdmission(ZonePlacementOutboxCompletion c)
        {
            if ((c.Kind != ZonePlacementOutboxCompletionKind.OpenSucceeded &&
                c.Kind != ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapPrepared) || c.Ticket == null) return;
            Placement p = c.Ticket.Placement;
            if (p.State != ZonePlacementOutboxState.Opening) return;
            if (LeaseMatches(p)) p.State = p.LeaseMode == ZoneOutboxOwnershipMode.Active ? ZonePlacementOutboxState.Active : ZonePlacementOutboxState.Draining;
            else
            {
                p.State = ZonePlacementOutboxState.Faulted;
                c.ReplaceWithFailure(ZonePlacementOutboxCompletionKind.Faulted, new InvalidOperationException("Ownership lease was lost before open admission."));
                ScheduleFaultCleanup(p);
            }
        }
        private void LifecycleSourceRetireWorker(Ticket t, ZonePlacementSourceRetireTicket retire)
        {
            Start(t);
            try
            {
                Placement placement = t.Placement;
                if (retire == null || !ReferenceEquals(retire.Placement, placement) || placement.LifecycleAuthority == null ||
                    placement.LifecycleAuthority.RecoveryCheckpointPending || placement.LifecycleAuthority.Current.Phase != ZoneLifecycleAuthorityPhase.RetirementAccepted ||
                    !placement.Outbox.CloseEligible || placement.Outbox.FinalEventSequence != retire.FinalEventSequence)
                    throw new InvalidOperationException("Lifecycle source retirement is no longer authorized.");
                RequireLease(placement);
                IZoneOutboxOwnershipLease detachedLease = placement.Outbox.DetachLeaseForLifecycleRetirement();
                ZoneLifecycleMetadataRetirementOwnership ownership = placement.LifecycleAuthority.TransferForRetirement(detachedLease);
                ownership.AttachRuntime(this, placement);
                lock (_gate)
                {
                    if (_normalCloseLeases.TryGetValue(placement.Identity.PlacementId, out NormalCloseLeaseMaintenance maintenance) &&
                        ReferenceEquals(maintenance.Placement, placement)) maintenance.Detached = ownership;
                    placement.Outbox = null; placement.Lease = null; placement.LifecycleAuthority = null; placement.State = ZonePlacementOutboxState.Closed;
                    if (_placements.TryGetValue(placement.Identity.PlacementId, out Placement current) && ReferenceEquals(current, placement))
                        _placements.Remove(placement.Identity.PlacementId);
                }
                QueueCompletion(t, ZonePlacementOutboxCompletionKind.SourceRetired, null, null, null, null, null, ownership);
            }
            catch (Exception error) { t.Placement.State = ZonePlacementOutboxState.Faulted; QueueCompletion(t, ZonePlacementOutboxCompletionKind.Faulted, null, null, error); }
        }
        private void PersistRetiredLifecycleAuthorityWorker(Ticket ticket,
            ZoneLifecycleMetadataRetirementOwnership ownership, ZoneLifecycleAuthorityRecord next)
        {
            Start(ticket);
            try
            {
                ownership.PersistFromPersistenceWorker(this, ticket.Placement, next);
                QueueCompletion(ticket, ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted, null, null, null);
            }
            catch (Exception error)
            {
                QueueCompletion(ticket, ZonePlacementOutboxCompletionKind.Faulted, null, null, error);
            }
        }
        private void DrainTicket(Ticket t)
        {
            if (t == null || t.State == TicketState.Drained) return;
            t.State = TicketState.Drained; _tickets.Remove(t.Ordinal);
            if (t.Control) _heldControlJobs--; else { _heldDataJobs--; _heldDataBytes -= t.Bytes; }
            // A permit release owns its outbox reservation until this main-loop finalizer has run.
            // Re-check shutdown only after the callback/finalizer has drained the ticket.
            if (_shutdownRequested && _worker.IsAccepting) _worker.TryEnqueue(_runtimeId, "__shutdown", MaybeShutdownReadyWorker);
        }
        private void RequireLease(Placement p)
        {
            if (!LeaseMatches(p)) throw new InvalidOperationException("Ownership lease is not current.");
            IZoneOutboxAuthoritativeLease authority = p.Lease as IZoneOutboxAuthoritativeLease;
            if (authority != null && (!authority.TryRefreshAndCapture(TimeSpan.FromSeconds(5), out ZoneOutboxLeaseProof proof) || proof == null)) throw new InvalidOperationException("Ownership lease was rejected by its authority.");
        }
        private bool TryUseReservation(ZonePlacementOutboxReservationTicket handle, out Ticket ticket)
        {
            ticket = null;
            if (handle == null || handle.Owner != this || handle.State != ZonePlacementOutboxReservationTicketState.Reserved) return false;
            Ticket value = handle.Ticket;
            if (value == null || value.ReservationUseStarted || value.ReservationTicket != handle || value.OutboxReservation == null || value.WorkerReservation == null || !_tickets.TryGetValue(value.Ordinal, out ticket) || !object.ReferenceEquals(ticket, value)) return false;
            return true;
        }
        private bool TryUseOperationPermit(ZoneOperationPermitTicket handle, out Ticket ticket)
        {
            ticket = null;
            if (handle == null || handle.Owner != this || handle.State != ZoneOperationPermitTicketState.Reserved) return false;
            Ticket value = handle.Ticket;
            if (value == null || value.ReservationUseStarted || value.OperationPermitTicket != handle || value.OperationPermitReservation == null || value.WorkerReservation == null || !_tickets.TryGetValue(value.Ordinal, out ticket) || !object.ReferenceEquals(ticket, value)) return false;
            return true;
        }

        private bool CancelUnusedOperationPermit(ZoneOperationPermitTicket handle)
        {
            if (!TryUseOperationPermit(handle, out Ticket ticket)) return false;
            try
            {
                _worker.InvalidateReservation(ticket.WorkerReservation);
                ticket.Placement.Outbox.CancelOperationPermitReservation(ticket.OperationPermitReservation);
                handle.State = ZoneOperationPermitTicketState.Faulted;
                RollbackTicket(ticket);
                return true;
            }
            catch
            {
                handle.State = ZoneOperationPermitTicketState.Faulted;
                ticket.Placement.State = ZonePlacementOutboxState.Faulted;
                RollbackTicket(ticket);
                ScheduleFaultCleanup(ticket.Placement);
                return false;
            }
        }

        private void ShutdownFaultOperationPermit(Ticket ticket)
        {
            if (ticket == null || ticket.OperationPermitTicket == null) return;
            if (ticket.WorkerReservation != null) _worker.InvalidateReservation(ticket.WorkerReservation);
            ticket.OperationPermitTicket.State = ZoneOperationPermitTicketState.Faulted;
            ticket.Placement.State = ZonePlacementOutboxState.Faulted;
            RollbackTicket(ticket);
            ScheduleFaultCleanup(ticket.Placement);
        }
        private void ShutdownFaultReservation(Ticket ticket)
        {
            if (ticket == null || ticket.ReservationTicket == null || ticket.ReservationTicket.State != ZonePlacementOutboxReservationTicketState.Reserved) return;
            _worker.InvalidateReservation(ticket.WorkerReservation); ticket.ReservationTicket.State = ZonePlacementOutboxReservationTicketState.ShutdownFaulted; RollbackTicket(ticket);
        }
        private void FaultUnusedReservations(Placement placement)
        {
            List<Ticket> unresolved = null;
            lock (_gate)
            {
                foreach (Ticket ticket in _tickets.Values)
                {
                    if (ticket.Placement != placement || ticket.ReservationUseStarted) continue;
                    if (ticket.ReservationTicket != null && ticket.ReservationTicket.State == ZonePlacementOutboxReservationTicketState.Reserved || ticket.OperationPermitTicket != null && ticket.OperationPermitTicket.State == ZoneOperationPermitTicketState.Reserved)
                    { if (unresolved == null) unresolved = new List<Ticket>(); unresolved.Add(ticket); }
                }
                if (unresolved != null) foreach (Ticket ticket in unresolved) { if (ticket.OperationPermitTicket != null) ShutdownFaultOperationPermit(ticket); else ShutdownFaultReservation(ticket); }
            }
        }
        private void FaultExpiredReservations()
        {
            List<Ticket> expired = null;
            lock (_gate)
            {
                if (!_shutdownRequested || !_hasShutdownTimestamp || _monotonicTicks() - _shutdownRequestedTimestamp < 5L * Stopwatch.Frequency) return;
                foreach (Ticket ticket in _tickets.Values) if (!ticket.ReservationUseStarted && (ticket.ReservationTicket != null && ticket.ReservationTicket.State == ZonePlacementOutboxReservationTicketState.Reserved || ticket.OperationPermitTicket != null && ticket.OperationPermitTicket.State == ZoneOperationPermitTicketState.Reserved)) { if (expired == null) expired = new List<Ticket>(); expired.Add(ticket); }
                if (expired != null)
                {
                    foreach (Ticket ticket in expired) { if (ticket.OperationPermitTicket != null) ShutdownFaultOperationPermit(ticket); else ShutdownFaultReservation(ticket); }
                    if (_worker.IsAccepting) _worker.TryEnqueue(_runtimeId, "__shutdown", MaybeShutdownReadyWorker);
                }
            }
        }
        private static void CaptureLeaseSnapshot(Placement p)
        {
            IZoneOutboxOwnershipLease l = p.Lease;
            if (l == null || l.Identity == null) return;
            ZoneOutboxIdentity i = l.Identity;
            p.LeaseIdentity = new ZoneOutboxIdentity(i.ZoneId, i.RuntimeGeneration, i.UserId, i.SessionEpoch, i.PlacementId);
            p.LeaseModeSnapshot = l.Mode; p.FencingToken = l.FencingToken;
        }
        private static bool LeaseMatches(Placement p)
        {
            IZoneOutboxOwnershipLease l = p.Lease; ZoneOutboxIdentity i = l == null ? null : l.Identity;
            ZoneOutboxIdentity snapshot = p.LeaseIdentity;
            return l != null && l.IsCurrent && p.FencingToken > 0 && l.FencingToken == p.FencingToken && l.Mode == p.LeaseMode && l.Mode == p.LeaseModeSnapshot && i != null && snapshot != null && SameIdentity(snapshot, p.Identity) && SameIdentity(i, snapshot);
        }
        private static ZoneOutboxIdentity Identity(ZoneLifecycleFullC2 c2)
        {
            if (c2 == null) throw new ArgumentNullException(nameof(c2));
            return new ZoneOutboxIdentity(c2.ZoneId, c2.ZoneGeneration, c2.UserId, c2.SessionEpoch, c2.PlacementId);
        }
        private static bool LifecycleAllowsGameplay(Placement placement)
        {
            if (RecoveryBootstrapBlocksEffects(placement)) return false;
            ZoneLifecycleAuthorityRecord authority = placement.LifecycleAuthority?.Current;
            return authority == null || authority.Role == ZoneLifecycleAuthorityRole.Main &&
                authority.Phase == ZoneLifecycleAuthorityPhase.Active && authority.RecoveryAction == ZoneLifecycleRecoveryAction.None &&
                authority.Correlations.RecoveryId.Length == 0;
        }
        private static bool LifecycleAllowsSeal(Placement placement)
        {
            if (RecoveryBootstrapBlocksEffects(placement)) return false;
            ZoneLifecycleAuthorityRecord authority = placement.LifecycleAuthority?.Current;
            return authority == null || authority.Role == ZoneLifecycleAuthorityRole.Main &&
                authority.Phase is ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining;
        }
        private static bool LifecycleAllowsDrain(Placement placement, ZoneLifecycleOperationIntent intent)
        {
            if (RecoveryBootstrapBlocksEffects(placement)) return false;
            ZoneLifecycleAuthorityRecord authority = placement.LifecycleAuthority?.Current;
            return authority == null || authority.Role == ZoneLifecycleAuthorityRole.Main &&
                authority.Phase == ZoneLifecycleAuthorityPhase.DrainIntent && authority.OperationIntent == intent;
        }
        private static bool RecoveryBootstrapBlocksEffects(Placement placement) =>
            placement?.LifecycleAuthority != null && (placement.RecoveryBootstrapPrepared != null ||
                placement.LifecycleAuthority.RecoveryBootstrapPrepared ||
                placement.LifecycleAuthority.RecoveryClaimPending || placement.LifecycleAuthority.RecoveryBootstrapTerminal);
        private static bool CurrentNormalCloseAuthority(Placement placement, ZoneLifecycleAuthorityRecord authority,
            ZoneLifecycleFullC2 expectedOriginalC2, string retirementId, ZoneLifecycleAuthorityPhase expectedPhase,
            bool requireRetirement)
        {
            if (placement == null || authority == null || !authority.OriginalC2.Equals(expectedOriginalC2) ||
                authority.Role != ZoneLifecycleAuthorityRole.Main || authority.Phase != expectedPhase ||
                authority.RecoveryAction != ZoneLifecycleRecoveryAction.None ||
                authority.Correlations.RecoveryId.Length != 0 || authority.Receipt != null) return false;
            if (!requireRetirement)
                return authority.OperationIntent == ZoneLifecycleOperationIntent.None &&
                    authority.Correlations.RetirementId.Length == 0 && !authority.Correlations.HasTransfer &&
                    authority.Handoff == null;
            return authority.OperationIntent == ZoneLifecycleOperationIntent.Close &&
                authority.Correlations.RetirementId == retirementId && !authority.Correlations.HasTransfer &&
                authority.Handoff == null;
        }
        private static bool CurrentTransferSourceAuthority(Placement placement, ZoneLifecycleAuthorityRecord authority,
            ZoneLifecycleFullC2 expectedOriginalC2)
        {
            return placement != null && authority != null && authority.OriginalC2.Equals(expectedOriginalC2) &&
                authority.Role == ZoneLifecycleAuthorityRole.Main && authority.Phase == ZoneLifecycleAuthorityPhase.Active &&
                authority.OperationIntent == ZoneLifecycleOperationIntent.None && authority.RecoveryAction == ZoneLifecycleRecoveryAction.None &&
                authority.Correlations.RecoveryId.Length == 0 && authority.Correlations.RetirementId.Length == 0 &&
                !authority.Correlations.HasTransfer && authority.Receipt == null && authority.Handoff == null;
        }
        private static bool CurrentTransferDrainAuthority(Placement placement, ZoneLifecycleAuthorityRecord authority,
            ZoneLifecycleFullC2 expectedOriginalC2, string retirementId, ZoneLifecycleSignedHandoff handoff,
            ZoneLifecycleAuthorityPhase expectedPhase)
        {
            return placement != null && authority != null && handoff != null && authority.OriginalC2.Equals(expectedOriginalC2) &&
                authority.Role == ZoneLifecycleAuthorityRole.Main && authority.Phase == expectedPhase &&
                authority.OperationIntent == ZoneLifecycleOperationIntent.Switch && authority.RecoveryAction == ZoneLifecycleRecoveryAction.None &&
                authority.Correlations.RecoveryId.Length == 0 && authority.Correlations.RetirementId == retirementId &&
                authority.Correlations.TransferId == handoff.TransferId && authority.Correlations.HandoffId == handoff.HandoffId &&
                authority.Correlations.HandoffPayloadHash == handoff.PayloadHash && authority.Receipt == null &&
                authority.Handoff != null && authority.Handoff.Equals(handoff);
        }
        private static bool CurrentSourceRetirementAuthority(Placement placement,
            ZoneLifecycleAuthorityRecord authority, ZoneLifecycleFullC2 expectedOriginalC2,
            string retirementId, string reason, long finalEventSequence,
            ZoneLifecycleAuthorityPhase expectedPhase)
        {
            if (placement == null || authority == null || authority.OriginalC2 == null ||
                !authority.OriginalC2.Equals(expectedOriginalC2) || authority.Role != ZoneLifecycleAuthorityRole.Main ||
                authority.Phase != expectedPhase || authority.Correlations.RetirementId != retirementId ||
                authority.Receipt != null) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.AuthorityGateRejected);
            if (authority.Outbox.SealState != ZoneLifecycleOutboxSealState.Sealed ||
                authority.Outbox.FinalSequence != finalEventSequence || placement.Outbox == null ||
                !placement.Outbox.CloseEligible || placement.Outbox.FinalEventSequence != finalEventSequence) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.SealOrFinalMismatch);
            bool current;
            if (reason == "Close")
                current = placement.NormalCloseDrain && !placement.TransferDrain &&
                    authority.OperationIntent == ZoneLifecycleOperationIntent.Close && !authority.Correlations.HasTransfer &&
                    authority.Handoff == null;
            else current = reason == "Switch" && placement.TransferDrain && !placement.NormalCloseDrain &&
                authority.OperationIntent == ZoneLifecycleOperationIntent.Switch && authority.Correlations.HasTransfer &&
                authority.Handoff != null && authority.Handoff.Source.Equals(expectedOriginalC2);
            if (!current) ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.AuthorityGateRejected);
            return current;
        }
        private static bool CurrentDetachedRetirementAuthority(ZoneLifecycleAuthorityRecord authority,
            ZoneLifecycleFullC2 expectedOriginalC2, string retirementId, string reason,
            long finalEventSequence, ZoneLifecycleAuthorityPhase expectedPhase)
        {
            if (authority == null || !authority.OriginalC2.Equals(expectedOriginalC2) ||
                authority.Role != ZoneLifecycleAuthorityRole.Main || authority.Phase != expectedPhase ||
                authority.Correlations.RetirementId != retirementId ||
                authority.Outbox.SealState != ZoneLifecycleOutboxSealState.Sealed ||
                authority.Outbox.FinalSequence != finalEventSequence) return false;
            if (reason == "Close")
                return authority.OperationIntent == ZoneLifecycleOperationIntent.Close && !authority.Correlations.HasTransfer &&
                    authority.Handoff == null;
            return reason == "Switch" && authority.OperationIntent == ZoneLifecycleOperationIntent.Switch &&
                authority.Correlations.HasTransfer && authority.Handoff != null && authority.Handoff.Source.Equals(expectedOriginalC2);
        }
        private static ZoneLifecycleAuthorityRecord NextSourceRetirementRecord(
            ZoneLifecycleAuthorityRecord current, ZoneLifecycleAuthorityPhase phase,
            ZoneLifecycleRetirementReceipt receipt)
        {
            return new ZoneLifecycleAuthorityRecord(current.Generation + 1, current.Role, phase,
                current.PermitPhase, current.OperationIntent, current.RecoveryAction, current.OriginalC2,
                current.OriginalLease, current.Outbox, current.Correlations, receipt,
                current.LatestPermit, current.Handoff);
        }
        private static ZoneLifecycleAuthorityRecord NextNormalCloseRecord(Placement placement,
            ZoneLifecycleAuthorityRecord current, ZoneLifecycleAuthorityPhase phase,
            ZoneLifecycleOperationIntent intent, ZoneLifecycleCorrelations correlations)
        {
            return new ZoneLifecycleAuthorityRecord(current.Generation + 1, current.Role, phase,
                current.PermitPhase, intent, current.RecoveryAction, current.OriginalC2, current.OriginalLease,
                placement.Outbox.CaptureLifecycleSnapshot(), correlations, current.Receipt,
                current.LatestPermit, current.Handoff);
        }
        private static ZoneLifecycleAuthorityRecord NextTransferDrainRecord(Placement placement,
            ZoneLifecycleAuthorityRecord current, ZoneLifecycleAuthorityPhase phase,
            ZoneLifecycleOperationIntent intent, ZoneLifecycleCorrelations correlations,
            ZoneLifecycleSignedHandoff handoff)
        {
            // The Active -> DrainIntent edge introduces an outgoing switch.  Its validator
            // intentionally requires an unchanged authority snapshot, so a durable gameplay
            // event between the prior Active persist and this begin must not be folded into
            // that edge.  The following DrainIntent -> Draining persist captures the live
            // outbox before draining effects are enabled.
            ZoneLifecycleOutboxSnapshot outbox = phase == ZoneLifecycleAuthorityPhase.DrainIntent
                ? current.Outbox
                : placement.Outbox.CaptureLifecycleSnapshot();
            return new ZoneLifecycleAuthorityRecord(current.Generation + 1, current.Role, phase,
                current.PermitPhase, intent, current.RecoveryAction, current.OriginalC2, current.OriginalLease,
                outbox, correlations, current.Receipt,
                current.LatestPermit, handoff);
        }
        private static bool CurrentGatherPermitAuthority(Placement placement, ZoneLifecycleFullC2 expectedOriginalC2,
            ZoneLifecyclePermitPhase? expectedPhase, ZoneLifecycleGatherPermit expectedPermit, bool allowOrdinaryDrain)
        {
            if (placement == null || placement.LifecycleAuthority == null ||
                placement.LifecycleAuthority.RecoveryCheckpointPending || RecoveryBootstrapBlocksEffects(placement) ||
                placement.State is ZonePlacementOutboxState.Opening or ZonePlacementOutboxState.Faulted or ZonePlacementOutboxState.Closed ||
                placement.Outbox == null || !LeaseMatches(placement)) return false;
            ZoneLifecycleAuthorityRecord current = placement.LifecycleAuthority.Current;
            if (current.Role != ZoneLifecycleAuthorityRole.Main || current.RecoveryAction != ZoneLifecycleRecoveryAction.None ||
                current.Correlations.RecoveryId.Length != 0 || current.Receipt != null ||
                !current.OriginalC2.Equals(expectedOriginalC2)) return false;
            bool cleanActive = current.Phase == ZoneLifecycleAuthorityPhase.Active &&
                current.OperationIntent == ZoneLifecycleOperationIntent.None &&
                current.Correlations.RetirementId.Length == 0 && !current.Correlations.HasTransfer && current.Handoff == null &&
                placement.State == ZonePlacementOutboxState.Active && !placement.NormalCloseDrain && !placement.TransferDrain;
            bool ordinaryCloseDrain = allowOrdinaryDrain &&
                current.Phase is ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining &&
                current.OperationIntent == ZoneLifecycleOperationIntent.Close &&
                current.Correlations.RetirementId.Length != 0 && !current.Correlations.HasTransfer && current.Handoff == null;
            bool ordinaryTransferDrain = allowOrdinaryDrain &&
                current.Phase is ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining &&
                current.OperationIntent == ZoneLifecycleOperationIntent.Switch &&
                current.Correlations.RetirementId.Length != 0 && current.Correlations.HasTransfer && current.Handoff != null &&
                current.Handoff.Source.Equals(current.OriginalC2);
            if (!cleanActive && !ordinaryCloseDrain && !ordinaryTransferDrain) return false;
            if (!expectedPhase.HasValue)
                return current.PermitPhase is ZoneLifecyclePermitPhase.None or ZoneLifecyclePermitPhase.Released;
            return current.PermitPhase == expectedPhase.Value && Equals(current.LatestPermit, expectedPermit);
        }
        private static ZoneLifecycleAuthorityRecord NextGatherPermitRecord(Placement placement,
            ZoneLifecycleAuthorityRecord current, ZoneLifecyclePermitPhase phase, ZoneLifecycleGatherPermit permit)
        {
            return new ZoneLifecycleAuthorityRecord(current.Generation + 1, current.Role, current.Phase,
                phase, current.OperationIntent, current.RecoveryAction, current.OriginalC2, current.OriginalLease,
                placement.Outbox.CaptureLifecycleSnapshot(), current.Correlations, current.Receipt, permit, current.Handoff);
        }
        private static void ValidateRecoveredOutbox(ZoneLifecycleAuthorityRecord authority, ZoneLifecycleOutboxSnapshot actual)
        {
            ZoneLifecycleOutboxSnapshot retained = authority?.Outbox ?? throw new ArgumentNullException(nameof(authority));
            if (actual == null || !retained.Identity.Equals(actual.Identity) || actual.LastIssuedSequence < retained.LastIssuedSequence ||
                actual.LastAcknowledgedSequence < retained.LastAcknowledgedSequence)
                throw new InvalidDataException("Recovered outbox is behind or differs from lifecycle authority.");
            if (retained.SealState == ZoneLifecycleOutboxSealState.NeverOpened)
            {
                if (actual.SealState == ZoneLifecycleOutboxSealState.Sealed || actual.LastIssuedSequence != 0 || actual.LastAcknowledgedSequence != 0)
                    throw new InvalidDataException("Recovered outbox has effects before its unopened lifecycle authority.");
                return;
            }
            if (retained.SealState == ZoneLifecycleOutboxSealState.Sealed)
            {
                if (actual.SealState != ZoneLifecycleOutboxSealState.Sealed || actual.FinalSequence != retained.FinalSequence ||
                    actual.LastIssuedSequence != retained.LastIssuedSequence)
                    throw new InvalidDataException("Recovered sealed outbox differs from lifecycle authority.");
                return;
            }
            if (actual.SealState == ZoneLifecycleOutboxSealState.Sealed &&
                authority.Phase is not (ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining))
                throw new InvalidDataException("Recovered outbox was sealed without a durable drain intent.");
        }
        private static bool SameIdentity(ZoneOutboxIdentity a, ZoneOutboxIdentity b)
        {
            return a != null && b != null && a.ZoneId == b.ZoneId && a.RuntimeGeneration == b.RuntimeGeneration && a.UserId == b.UserId && a.SessionEpoch == b.SessionEpoch && a.PlacementId == b.PlacementId;
        }
        private int OccupiedPlacements() { int count = 0; foreach (Placement p in _placements.Values) if (p.State != ZonePlacementOutboxState.Closed) count++; return count; }
        private void ScheduleFaultCleanup(Placement p)
        {
            lock (_gate)
            {
                if (p.CleanupQueued || !_worker.IsAccepting) return;
                p.CleanupQueued = _worker.TryEnqueue(_runtimeId, p.Identity.PlacementId, () => CleanupPlacementWorker(p));
            }
        }
        private void CleanupPlacementWorker(Placement p)
        {
            try
            {
                try { p.LifecycleAuthority?.CloseAttached(); }
                finally { if (p.Outbox != null) p.Outbox.Dispose(); else if (p.Lease != null) p.Lease.Dispose(); }
            }
            catch { }
            finally
            {
                p.LifecycleAuthority = null; p.Outbox = null; p.Lease = null; p.State = ZonePlacementOutboxState.Closed;
                lock (_gate) { Placement current; if (_placements.TryGetValue(p.Identity.PlacementId, out current) && object.ReferenceEquals(current, p)) _placements.Remove(p.Identity.PlacementId); }
            }
        }
        // Source retirement is stricter than shutdown/fault cleanup: a dispose failure leaves the
        // placement occupied and produces no receipt, so a later recovery decision still sees it.
        private void RetireSourcePlacementWorker(Placement p)
        {
            if (p == null || p.Outbox == null || p.Lease == null) throw new InvalidOperationException("Source placement is not physically open.");
            p.Outbox.Dispose(); p.Outbox = null; p.Lease = null; p.State = ZonePlacementOutboxState.Closed;
            lock (_gate)
            {
                if (_placements.TryGetValue(p.Identity.PlacementId, out Placement current) && ReferenceEquals(current, p)) _placements.Remove(p.Identity.PlacementId);
            }
        }
        private void MaybeShutdownReadyWorker()
        {
            bool cleanup = false;
            lock (_gate)
            {
                if (_shutdownRequested && !_cleanupStarted && AllFencedTicketsCompleted()) { _cleanupStarted = true; cleanup = true; }
            }
            if (!cleanup) return;
            CleanupAllWorker();
            if (_ownsWorker) { lock (_gate) _expectedWorkerStop = true; _worker.RequestStop(); }
            else MarkShutdownReadyWorker();
        }
        private bool AllFencedTicketsCompleted()
        {
            // CompletionQueued can still require main-loop finalization (notably operation permit release).
            foreach (Ticket t in _tickets.Values) if (t.Ordinal <= _shutdownFence && t.State != TicketState.Drained) return false;
            return true;
        }
        private void CleanupAllWorker()
        {
            List<Placement> values; lock (_gate) values = new List<Placement>(_placements.Values);
            foreach (Placement p in values) CleanupPlacementWorker(p);
        }
        private void MarkShutdownReadyWorker()
        {
            Action<ZonePlacementOutboxCompletion> callback;
            lock (_gate)
            {
                if (_shutdownReady) return; _shutdownReady = true; callback = _shutdownCallback;
                _completions.Enqueue(new ZonePlacementOutboxCompletion(string.Empty, ZonePlacementOutboxCompletionKind.ShutdownReady, null, null, null, null, null, callback));
            }
        }
        void ZoneProgressPersistenceWorker.IClient.WorkerFatal(Exception error)
        {
            StopFromWorker(error);
            CleanupAllWorker();
        }
        void ZoneProgressPersistenceWorker.IClient.WorkerStopped()
        {
            bool expected;
            lock (_gate) expected = _expectedWorkerStop;
            if (!expected && _worker.FatalException == null) { StopFromWorker(new InvalidOperationException("The shared persistence worker stopped before this runtime completed shutdown.")); CleanupAllWorker(); }
            MarkShutdownReadyWorker();
        }
        private void StopFromWorker(Exception error)
        {
            lock (_gate)
            {
                _admitting = false; _shutdownRequested = true; _shutdownFence = _ordinal; _cleanupStarted = true;
                foreach (Ticket t in _tickets.Values)
                {
                    if (t.State == TicketState.Drained || t.State == TicketState.Delivering) continue;
                    if (t.ReservationTicket != null && t.ReservationTicket.State == ZonePlacementOutboxReservationTicketState.Reserved)
                    {
                        _worker.InvalidateReservation(t.WorkerReservation); t.ReservationTicket.State = ZonePlacementOutboxReservationTicketState.ShutdownFaulted;
                    }
                    if (t.OperationPermitTicket != null && (t.OperationPermitTicket.State == ZoneOperationPermitTicketState.Reserved || t.OperationPermitTicket.State == ZoneOperationPermitTicketState.ReleasePending))
                    {
                        if (t.OperationPermitTicket.State == ZoneOperationPermitTicketState.Reserved) _worker.InvalidateReservation(t.WorkerReservation);
                        t.OperationPermitTicket.State = ZoneOperationPermitTicketState.Faulted;
                    }
                    if (t.State != TicketState.CompletionQueued)
                    {
                        t.State = TicketState.CompletionQueued; t.Completion = new ZonePlacementOutboxCompletion(t.Placement.Identity.PlacementId, ZonePlacementOutboxCompletionKind.WorkerStopped, null, null, null, error, t, t.Callback); _completions.Enqueue(t.Completion);
                    }
                    else if (t.Completion != null && (t.Completion.Kind != ZonePlacementOutboxCompletionKind.SourceRetired || t.Completion.Error != null))
                        t.Completion.ReplaceWithFailure(ZonePlacementOutboxCompletionKind.WorkerStopped, error);
                }
                if (_completions.Count != 0)
                {
                    Queue<ZonePlacementOutboxCompletion> retained = new Queue<ZonePlacementOutboxCompletion>();
                    while (_completions.Count != 0)
                    {
                        ZonePlacementOutboxCompletion completion = _completions.Dequeue();
                        if (completion.Ticket == null && completion.Kind == ZonePlacementOutboxCompletionKind.CloseEligible) continue;
                        retained.Enqueue(completion);
                    }
                    _completions = retained;
                }
            }
        }
    }
}
