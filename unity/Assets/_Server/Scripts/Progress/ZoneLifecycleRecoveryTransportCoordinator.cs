using System;
using System.Collections.Generic;
using Seamless.LifecycleRecovery;

namespace Seamless.ZoneProgress
{
    /// <summary>Why ordinary admission is currently closed, or Open once every cold obligation is owned.</summary>
    internal enum ZoneLifecycleRecoveryAdmissionBarrier
    {
        /// <summary>The Registrar has no valid stable lineage id, name and positive generation yet.</summary>
        AwaitingLineage,
        /// <summary>A complete bounded scan has not yet produced a decision.</summary>
        Discovering,
        /// <summary>Every candidate is decoded, but at least one is not yet a runtime-owned obligation.</summary>
        Preparing,
        /// <summary>Every candidate is a Prepared or terminal-cleanup obligation and no non-foreign diagnostic remains.</summary>
        Open,
        /// <summary>A valid same-name sidecar belongs to another lineage or a future generation.</summary>
        LineageUnavailable,
        /// <summary>A non-foreign diagnostic (corrupt, truncated, missing outbox, conflict) is retained for an operator.</summary>
        Retained,
        /// <summary>The scan itself failed (unsafe root, I/O failure, capacity); it is retried on the bounded cadence.</summary>
        Unavailable,
    }

    internal enum ZoneLifecycleRecoveryTransportIngress { Accepted, Duplicate, Ignored, Invalid }

    internal sealed class ZoneLifecycleRecoveryTransportOptions
    {
        internal ZoneLifecycleRecoveryTransportOptions(ZoneOutboxStorageLocator storage, ZoneOutboxLimits limits,
            int maximumPlacements, long maximumDiscoveryReadBytes, Func<string, bool> isReparsePoint = null,
            TimeSpan? retryDelay = null, TimeSpan? resendDelay = null, TimeSpan? proofRefreshLead = null)
        {
            Storage = storage ?? throw new ArgumentNullException(nameof(storage));
            Limits = limits ?? throw new ArgumentNullException(nameof(limits));
            if (maximumPlacements <= 0) throw new ArgumentOutOfRangeException(nameof(maximumPlacements));
            if (maximumDiscoveryReadBytes < ZoneLifecycleAuthoritySidecar.FileBytes)
                throw new ArgumentOutOfRangeException(nameof(maximumDiscoveryReadBytes));
            MaximumPlacements = maximumPlacements;
            MaximumDiscoveryReadBytes = maximumDiscoveryReadBytes;
            IsReparsePoint = isReparsePoint;
            RetryDelay = Positive(retryDelay ?? TimeSpan.FromSeconds(5), nameof(retryDelay));
            ResendDelay = Positive(resendDelay ?? TimeSpan.FromSeconds(2), nameof(resendDelay));
            ProofRefreshLead = Positive(proofRefreshLead ?? TimeSpan.FromSeconds(20), nameof(proofRefreshLead));
            if (ProofRefreshLead <= ZoneLifecycleAuthorityHandle.RecoveryBootstrapMinimumLeaseRemaining)
                throw new ArgumentOutOfRangeException(nameof(proofRefreshLead),
                    "The refresh lead must exceed the minimum remaining lease the runtime requires.");
        }

        internal ZoneOutboxStorageLocator Storage { get; }
        internal ZoneOutboxLimits Limits { get; }
        internal int MaximumPlacements { get; }
        internal long MaximumDiscoveryReadBytes { get; }
        internal Func<string, bool> IsReparsePoint { get; }
        internal TimeSpan RetryDelay { get; }
        internal TimeSpan ResendDelay { get; }
        internal TimeSpan ProofRefreshLead { get; }

        private static TimeSpan Positive(TimeSpan value, string name)
        {
            if (value <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(name);
            return value;
        }
    }

    /// <summary>
    /// Main-loop-only Zone side of lifecycle recovery transport. It gates ordinary admission behind the
    /// cold obligations found by <see cref="ZoneLifecycleRecoveryDiscovery"/>, turns every candidate into a
    /// runtime-owned Prepared obligation, and drives the Hello/Offer/Claim/Checkpoint exchange with the
    /// current registered Gateway peer. It never mutates a sidecar or outbox itself: every durable effect
    /// goes through the runtime's worker boundaries, and every reply is rechecked against the retained
    /// exact request before it is handed to the runtime as a typed acknowledgement.
    /// </summary>
    internal sealed class ZoneLifecycleRecoveryTransportCoordinator : IDisposable
    {
        private sealed class Obligation
        {
            internal Obligation(ZoneLifecycleRecoveryDiscoveryCandidate candidate) { Candidate = candidate; }
            internal ZoneLifecycleRecoveryDiscoveryCandidate Candidate { get; }
            internal string PlacementId => Candidate.Current.OriginalC2.PlacementId;
            internal bool PrepareInFlight;
            internal DateTime NextPrepareUtc = DateTime.MinValue;
            internal ZoneLifecycleRecoveryBootstrapPrepared Prepared;
            internal ZoneLifecycleAuthorityHandle Authority;
            internal ZoneLifecycleRecoveryRegistrationIssuer.Capability Capability;
            internal object CapabilityPeer;
            /// <summary>The capability whose result the runtime last accepted; a newer one requires a rebind request.</summary>
            internal ZoneLifecycleRecoveryRegistrationIssuer.Capability AcceptedCapability;
            internal RetainedRequest Request;
            /// <summary>The bootstrap attempt every request of this obligation carries; commands are matched by it.</summary>
            internal string AttemptId;
            /// <summary>The one receipt identifier this obligation writes at ReceiptReady; fixed before the first attempt.</summary>
            internal string ReceiptId;
            /// <summary>The oldest unacknowledged saved event of a Draining placement, read once and offered until acknowledged.</summary>
            internal ZoneProgressEvent PendingEvent;
            internal byte[] PendingEventBytes;
            internal LifecycleRecoveryRecoveredEventOfferBody EventOffer;
            internal string EventOfferSha256;
            internal DateTime NextEventOfferUtc;
            internal bool WorkerInFlight;
            internal bool RefreshInFlight;
            internal DateTime NextRequestUtc = DateTime.MinValue;
        }

        private sealed class RetainedRequest
        {
            internal RetainedRequest(ZoneLifecycleRecoveryRequestSnapshot snapshot, LifecycleRecoveryWireBody packet,
                LifecycleRecoveryWirePacketKind wireKind, ZoneLifecycleRecoveryRegistrationIssuer.Capability capability)
            { Snapshot = snapshot; Packet = packet; WireKind = wireKind; Capability = capability; }
            internal ZoneLifecycleRecoveryRequestSnapshot Snapshot { get; }
            internal LifecycleRecoveryWireBody Packet { get; }
            internal LifecycleRecoveryWirePacketKind WireKind { get; }
            internal ZoneLifecycleRecoveryRegistrationIssuer.Capability Capability { get; }
            internal DateTime NextSendUtc = DateTime.MinValue;
        }

        private readonly ZonePlacementOutboxRuntime _runtime;
        private readonly ZoneLifecycleRecoveryTransportOptions _options;
        private readonly Func<DateTime> _utcNow;
        private readonly Dictionary<string, Obligation> _obligations = new Dictionary<string, Obligation>(StringComparer.Ordinal);
        private readonly List<Obligation> _ordered = new List<Obligation>();
        private readonly Queue<KeyValuePair<object, LifecycleRecoveryWireBody>> _outbound = new Queue<KeyValuePair<object, LifecycleRecoveryWireBody>>();
        private readonly List<ZoneLifecycleRecoveryDiscoveryDiagnostic> _retainedDiagnostics = new List<ZoneLifecycleRecoveryDiscoveryDiagnostic>();
        private string _zoneId, _zoneName;
        private long _zoneGeneration;
        private string _discoveredZoneId, _discoveredZoneName;
        private bool _discovered;
        private ZoneLifecycleRecoveryDiscoveryStatus _discoveryStatus;
        private DateTime _nextDiscoveryUtc = DateTime.MinValue;
        private object _peer;
        private readonly List<object> _eligiblePeers = new List<object>();
        private bool _disposed;

        internal ZoneLifecycleRecoveryTransportCoordinator(ZonePlacementOutboxRuntime runtime,
            ZoneLifecycleRecoveryTransportOptions options, Func<DateTime> utcNow = null)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        internal ZoneLifecycleRecoveryAdmissionBarrier Barrier { get; private set; } = ZoneLifecycleRecoveryAdmissionBarrier.AwaitingLineage;
        internal bool OrdinaryAdmissionOpen => Barrier == ZoneLifecycleRecoveryAdmissionBarrier.Open;
        internal int ObligationCount => _ordered.Count;
        internal int RetainedDiagnosticCount => _retainedDiagnostics.Count;
        /// <summary>Bounded diagnostic detail for operational logs; never used to make an admission decision.</summary>
        internal string RetainedDiagnosticSummary
        {
            get
            {
                if (_retainedDiagnostics.Count == 0) return "none";
                string value = string.Empty;
                for (int i = 0; i < _retainedDiagnostics.Count; i++)
                {
                    ZoneLifecycleRecoveryDiscoveryDiagnostic diagnostic = _retainedDiagnostics[i];
                    if (i != 0) value += ";";
                    value += diagnostic.Kind + ":" + diagnostic.FileName;
                }
                return value;
            }
        }
        internal object CurrentPeer => _peer;
        /// <summary>True while no prepare, enter, apply or proof refresh is waiting on the storage worker.</summary>
        internal bool Quiescent
        {
            get
            {
                foreach (Obligation obligation in _ordered)
                    if (obligation.PrepareInFlight || obligation.WorkerInFlight || obligation.RefreshInFlight) return false;
                return true;
            }
        }
        /// <summary>Test-only diagnostic hook; production leaves it null.</summary>
        internal Action<string> TraceForTests;

        /// <summary>Called every main-loop tick with the Registrar's current lineage; empty values mean no lineage.</summary>
        internal void UpdateRegistration(string zoneId, string zoneName, long zoneGeneration)
        {
            if (_disposed) return;
            bool valid = zoneId != null && CanonicalZoneManagerId(zoneId) && !string.IsNullOrWhiteSpace(zoneName) && zoneGeneration > 0;
            _zoneId = valid ? zoneId : null;
            _zoneName = valid ? zoneName : null;
            _zoneGeneration = valid ? zoneGeneration : 0;
        }

        // ZoneManager が発番する zone id は "N" 形式。Gateway 側(RemoteZonePlacementAdmissionBridge.CanonicalZoneManagerId)と
        // 同じ契約で、D("D")/N("N")どちらの正準表記も受ける。
        private static bool CanonicalZoneManagerId(string value) =>
            (Guid.TryParseExact(value, "D", out Guid d) && d != Guid.Empty && d.ToString("D") == value) ||
            (Guid.TryParseExact(value, "N", out Guid n) && n != Guid.Empty && n.ToString("N") == value);

        /// <summary>
        /// The Host accepted the frozen registration on this peer. The first accepted peer carries recovery
        /// transport; later accepted peers wait so a second Gateway never flaps the capability, and take over
        /// only when the current peer is unbound.
        /// </summary>
        internal void BindPeer(object peer)
        {
            if (_disposed || peer == null) return;
            if (!_eligiblePeers.Contains(peer)) _eligiblePeers.Add(peer);
            if (_peer == null) SelectPeer(peer);
        }

        /// <summary>The peer disconnected or its registration is no longer current; old drafts, packets and replies have no effect.</summary>
        internal void UnbindPeer(object peer)
        {
            if (_disposed || peer == null) return;
            _eligiblePeers.Remove(peer);
            if (!ReferenceEquals(_peer, peer)) return;
            RevokeCapabilities();
            _peer = null;
            if (_eligiblePeers.Count != 0) SelectPeer(_eligiblePeers[0]);
        }

        private void SelectPeer(object peer)
        {
            _peer = peer;
            foreach (Obligation obligation in _ordered) IssueCapability(obligation);
        }

        internal bool TryDequeueOutbound(out object peer, out LifecycleRecoveryWireBody packet)
        {
            peer = null; packet = null;
            while (_outbound.Count != 0)
            {
                KeyValuePair<object, LifecycleRecoveryWireBody> next = _outbound.Dequeue();
                if (!ReferenceEquals(next.Key, _peer)) continue;
                peer = next.Key; packet = next.Value; return true;
            }
            return false;
        }

        internal void DrainMainLoop()
        {
            if (_disposed) return;
            DateTime now = _utcNow();
            if (_zoneId == null)
            {
                Barrier = ZoneLifecycleRecoveryAdmissionBarrier.AwaitingLineage;
                return;
            }
            if (_discovered && (_discoveredZoneId != _zoneId || _discoveredZoneName != _zoneName))
            {
                // The stable lineage id or name changed under us. Retained obligations keep their leases and files;
                // the barrier fails closed until an operator restores or migrates the lineage.
                Barrier = ZoneLifecycleRecoveryAdmissionBarrier.LineageUnavailable;
                return;
            }
            // A retained diagnostic (an unreadable or torn file, a sharing violation with a process still exiting)
            // is re-examined on the retry cadence instead of closing admission forever on one observation.
            if (!_discovered || ((_discoveryStatus != ZoneLifecycleRecoveryDiscoveryStatus.Complete || _retainedDiagnostics.Count != 0) && now >= _nextDiscoveryUtc))
                Discover(now);
            foreach (Obligation obligation in _ordered)
            {
                DrivePrepare(obligation, now);
                DriveRequest(obligation, now);
            }
            Barrier = ComputeBarrier();
        }

        private void Discover(DateTime now)
        {
            ZoneLifecycleRecoveryDiscoveryResult result;
            try
            {
                var discovery = new ZoneLifecycleRecoveryDiscovery(_options.Storage.StorageRoot, _options.Storage,
                    _options.MaximumPlacements, _options.MaximumDiscoveryReadBytes, _options.IsReparsePoint);
                result = discovery.Discover(_zoneId, _zoneName, _zoneGeneration);
            }
            catch (Exception exception) when (exception is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
            {
                result = null;
            }
            _discovered = true;
            _discoveredZoneId = _zoneId; _discoveredZoneName = _zoneName;
            _nextDiscoveryUtc = now + _options.RetryDelay;
            _discoveryStatus = result?.Status ?? ZoneLifecycleRecoveryDiscoveryStatus.UnsafeRoot;
            TraceForTests?.Invoke("discover-" + _discoveryStatus + ":" + (result == null ? "none" : result.Candidates.Length + "/" + result.Diagnostics.Length));
            if (result == null) return;
            _retainedDiagnostics.Clear();
            foreach (ZoneLifecycleRecoveryDiscoveryDiagnostic diagnostic in result.Diagnostics)
            {
                if (diagnostic.Kind == ZoneLifecycleRecoveryDiscoveryDiagnosticKind.ForeignZone) continue;
                _retainedDiagnostics.Add(diagnostic);
                TraceForTests?.Invoke("discover-diagnostic-" + diagnostic.Kind + ":" + diagnostic.FileName);
            }
            if (result.Status != ZoneLifecycleRecoveryDiscoveryStatus.Complete) return;
            foreach (ZoneLifecycleRecoveryDiscoveryCandidate candidate in result.Candidates)
            {
                string placementId = candidate.Current.OriginalC2.PlacementId;
                if (_obligations.ContainsKey(placementId)) continue;
                var obligation = new Obligation(candidate);
                _obligations.Add(placementId, obligation);
                _ordered.Add(obligation);
            }
        }

        private ZoneLifecycleRecoveryAdmissionBarrier ComputeBarrier()
        {
            switch (_discoveryStatus)
            {
                case ZoneLifecycleRecoveryDiscoveryStatus.LineageUnavailable:
                    return ZoneLifecycleRecoveryAdmissionBarrier.LineageUnavailable;
                case ZoneLifecycleRecoveryDiscoveryStatus.Ambiguous:
                    return ZoneLifecycleRecoveryAdmissionBarrier.Retained;
                case ZoneLifecycleRecoveryDiscoveryStatus.Complete:
                    break;
                default:
                    return ZoneLifecycleRecoveryAdmissionBarrier.Unavailable;
            }
            if (_retainedDiagnostics.Count != 0) return ZoneLifecycleRecoveryAdmissionBarrier.Retained;
            foreach (Obligation obligation in _ordered)
                if (obligation.Prepared == null) return ZoneLifecycleRecoveryAdmissionBarrier.Preparing;
            return ZoneLifecycleRecoveryAdmissionBarrier.Open;
        }

        private void DrivePrepare(Obligation obligation, DateTime now)
        {
            if (obligation.Prepared != null || obligation.PrepareInFlight || now < obligation.NextPrepareUtc) return;
            ZoneLifecycleFullC2 c2 = obligation.Candidate.Current.OriginalC2;
            bool accepted;
            try
            {
                var request = new ZoneLifecycleRecoveryBootstrapPrepareRequest(c2, _options.Storage.StorageRoot,
                    _options.MaximumPlacements, ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(_options.MaximumPlacements), _utcNow);
                accepted = _runtime.TryPrepareRecoveryBootstrap(request, _options.Limits, obligation.Candidate.OutboxPath,
                    completion => OnPrepared(obligation, completion));
            }
            catch (ArgumentException) { accepted = false; }
            if (accepted) obligation.PrepareInFlight = true;
            else { TraceForTests?.Invoke("prepare-rejected"); obligation.NextPrepareUtc = now + _options.RetryDelay; }
        }

        private void OnPrepared(Obligation obligation, ZonePlacementOutboxCompletion completion)
        {
            obligation.PrepareInFlight = false;
            if (_disposed) return;
            TraceForTests?.Invoke("prepare-" + completion.Kind + (completion.Error == null ? string.Empty : ":" + completion.Error.GetType().Name + ":" + completion.Error.Message));
            if (completion.Kind == ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapPrepared &&
                completion.RecoveryBootstrapPrepared != null)
            {
                obligation.Prepared = completion.RecoveryBootstrapPrepared;
                obligation.Authority = completion.RecoveryBootstrapPrepared.Authority;
                if (_peer != null) IssueCapability(obligation);
                return;
            }
            // A fault keeps the file and evidence retained and the barrier closed; the bounded cadence retries.
            obligation.NextPrepareUtc = _utcNow() + _options.RetryDelay;
        }

        private void IssueCapability(Obligation obligation)
        {
            if (obligation.Prepared == null || obligation.Prepared.Kind != ZoneLifecycleRecoveryBootstrapPreparedKind.Recoverable ||
                ReferenceEquals(obligation.CapabilityPeer, _peer) && obligation.Capability != null) return;
            if (!_runtime.TryGetRecoveryRegistrationIssuer(obligation.PlacementId, out ZoneLifecycleRecoveryRegistrationIssuer issuer)) return;
            obligation.Capability = issuer.Replace();
            obligation.CapabilityPeer = _peer;
            obligation.Request = null;
            obligation.NextRequestUtc = DateTime.MinValue;
        }

        private void RevokeCapabilities()
        {
            foreach (Obligation obligation in _ordered)
            {
                if (obligation.Capability != null &&
                    _runtime.TryGetRecoveryRegistrationIssuer(obligation.PlacementId, out ZoneLifecycleRecoveryRegistrationIssuer issuer))
                    issuer.Revoke(obligation.Capability);
                obligation.Capability = null;
                obligation.CapabilityPeer = null;
                obligation.Request = null;
                obligation.EventOffer = null;
                obligation.EventOfferSha256 = null;
            }
            _outbound.Clear();
        }

        private void DriveRequest(Obligation obligation, DateTime now)
        {
            if (obligation.Prepared == null || obligation.Prepared.Kind != ZoneLifecycleRecoveryBootstrapPreparedKind.Recoverable ||
                obligation.Authority == null || obligation.Capability == null || _peer == null ||
                obligation.WorkerInFlight || obligation.RefreshInFlight || now < obligation.NextRequestUtc) return;
            if (_runtime.GetState(obligation.PlacementId) != ZonePlacementOutboxState.Draining) return;

            ZoneLifecycleRecoveryRequestKind? kind = SelectRequestKind(obligation);
            if (kind == null) { obligation.Request = null; DriveRecoveredProgression(obligation, now); return; }

            ZoneLifecycleRecoveryRequestDraft draft;
            bool captured = kind == ZoneLifecycleRecoveryRequestKind.BootstrapHello
                ? _runtime.TryCaptureRecoveryBootstrapHelloDraft(obligation.PlacementId, out draft)
                : _runtime.TryCaptureRecoveryRequestDraft(obligation.PlacementId, kind.Value, obligation.Capability, out draft);
            if (!captured)
            {
                TraceForTests?.Invoke("capture-failed " + kind);
                obligation.Request = null;
                obligation.NextRequestUtc = now + _options.ResendDelay;
                return;
            }

            if (TryRefreshExpiringProof(obligation, draft, now)) return;

            RetainedRequest retained = obligation.Request;
            if (retained == null || !retained.Snapshot.Draft.EqualsExact(draft) || !ReferenceEquals(retained.Capability, obligation.Capability))
            {
                retained = Bind(obligation, draft);
                obligation.Request = retained;
                if (retained == null) { TraceForTests?.Invoke("bind-failed " + kind); obligation.NextRequestUtc = now + _options.ResendDelay; return; }
            }
            if (now >= retained.NextSendUtc)
            {
                _outbound.Enqueue(new KeyValuePair<object, LifecycleRecoveryWireBody>(_peer, retained.Packet));
                retained.NextSendUtc = now + _options.ResendDelay;
                TraceForTests?.Invoke("send-" + retained.WireKind);
            }
        }

        /// <summary>
        /// A claimed placement whose last generation is checkpointed drives exactly one recovered step:
        /// DrainIntent to Draining, an empty Draining outbox to sealed, sealed Draining to DrainReady, and
        /// DrainReady to LifecycleIntent; after the Gateway's recorded result, LifecycleRecorded to
        /// RetirementAccepted, RetirementAccepted to ReceiptReady with the obligation's fixed receipt identifier,
        /// and ReceiptReady to Confirmed. Each write leaves the runtime checkpoint-pending, so the ordinary
        /// CheckpointRequest path acknowledges it before the next step and the Gateway checkpoint of ReceiptReady
        /// is what authorizes Confirmed. A Draining outbox with unacknowledged events waits for recovered event
        /// replay; LifecycleIntent waits for the Gateway result; Confirmed waits for the Gateway's completion.
        /// The recovered retirement has no player to leave and hands nothing off: the placement stays in this
        /// runtime until completion releases it.
        /// </summary>
        private void DriveRecoveredProgression(Obligation obligation, DateTime now)
        {
            ZoneLifecycleAuthorityHandle authority = obligation.Authority;
            if (authority.RecoveryClaim == null || authority.RecoveryClaimPending || authority.RecoveryCheckpointPending) return;
            ZoneLifecycleAuthorityRecord current = authority.Current;
            if (current.Role != ZoneLifecycleAuthorityRole.Main ||
                current.OperationIntent is not (ZoneLifecycleOperationIntent.Close or ZoneLifecycleOperationIntent.Switch or ZoneLifecycleOperationIntent.CancelPrepared)) return;
            string placementId = obligation.PlacementId;
            bool started;
            // A Gather permit whose verdict this Zone never learned is not drained past: GrantIntent and Granted wait
            // for the Gateway's recovered Gather result, ReleaseIntent releases on its own, Released drains.
            if (current.PermitPhase is ZoneLifecyclePermitPhase.GrantIntent or ZoneLifecyclePermitPhase.Granted)
            { TraceForTests?.Invoke("recovered-hold-permit"); return; }
            if (current.PermitPhase == ZoneLifecyclePermitPhase.ReleaseIntent)
            {
                started = current.LatestPermit != null && _runtime.TryAdvanceRecoveredPermit(placementId, ZoneLifecyclePermitPhase.ReleaseIntent,
                    ZoneLifecyclePermitPhase.Released, current.LatestPermit.PermitId, completion => OnRecoveredStep(obligation, completion));
                if (started) obligation.WorkerInFlight = true;
                else obligation.NextRequestUtc = now + _options.RetryDelay;
                return;
            }
            switch (current.Phase)
            {
                case ZoneLifecycleAuthorityPhase.LifecycleRecorded:
                    started = _runtime.TryAdvanceRecoveredLifecycle(placementId, ZoneLifecycleAuthorityPhase.LifecycleRecorded,
                        ZoneLifecycleAuthorityPhase.RetirementAccepted, completion => OnRecoveredStep(obligation, completion));
                    break;
                case ZoneLifecycleAuthorityPhase.RetirementAccepted:
                    obligation.ReceiptId ??= Guid.NewGuid().ToString("D");
                    started = _runtime.TryAdvanceRecoveredLifecycle(placementId, ZoneLifecycleAuthorityPhase.RetirementAccepted,
                        ZoneLifecycleAuthorityPhase.ReceiptReady, completion => OnRecoveredStep(obligation, completion), obligation.ReceiptId);
                    break;
                case ZoneLifecycleAuthorityPhase.ReceiptReady:
                    started = _runtime.TryAdvanceRecoveredLifecycle(placementId, ZoneLifecycleAuthorityPhase.ReceiptReady,
                        ZoneLifecycleAuthorityPhase.Confirmed, completion => OnRecoveredStep(obligation, completion));
                    break;
                case ZoneLifecycleAuthorityPhase.DrainIntent:
                    started = _runtime.TryAdvanceRecoveredLifecycle(placementId, ZoneLifecycleAuthorityPhase.DrainIntent,
                        ZoneLifecycleAuthorityPhase.Draining, completion => OnRecoveredStep(obligation, completion));
                    break;
                case ZoneLifecycleAuthorityPhase.Draining:
                {
                    if (!_runtime.TryCaptureRecoveredOutboxSnapshot(placementId, out ZoneLifecycleOutboxSnapshot outbox)) return;
                    bool drained = outbox.LastIssuedSequence == outbox.LastAcknowledgedSequence;
                    if (outbox.SealState != ZoneLifecycleOutboxSealState.Sealed)
                    {
                        if (!drained) { TraceForTests?.Invoke("recovered-hold-unacknowledged"); DriveRecoveredEventReplay(obligation, now); return; }
                        started = _runtime.TryRecoveredSeal(placementId, completion => OnRecoveredStep(obligation, completion));
                    }
                    else if (drained && outbox.FinalSequence == outbox.LastAcknowledgedSequence)
                        started = _runtime.TryAdvanceRecoveredLifecycle(placementId, ZoneLifecycleAuthorityPhase.Draining,
                            ZoneLifecycleAuthorityPhase.DrainReady, completion => OnRecoveredStep(obligation, completion));
                    else { TraceForTests?.Invoke("recovered-hold-unacknowledged"); DriveRecoveredEventReplay(obligation, now); return; }
                    break;
                }
                case ZoneLifecycleAuthorityPhase.DrainReady:
                    started = _runtime.TryAdvanceRecoveredLifecycle(placementId, ZoneLifecycleAuthorityPhase.DrainReady,
                        ZoneLifecycleAuthorityPhase.LifecycleIntent, completion => OnRecoveredStep(obligation, completion));
                    break;
                default:
                    return;
            }
            if (started) obligation.WorkerInFlight = true;
            else obligation.NextRequestUtc = now + _options.RetryDelay;
        }

        /// <summary>
        /// Recovered event replay for a Draining hold: the oldest unacknowledged saved event is read once from the
        /// journal, offered to the current peer with the exact current claim on the resend cadence, and
        /// acknowledged in the outbox only from the Gateway's validated terminal outcome for those exact bytes.
        /// </summary>
        private void DriveRecoveredEventReplay(Obligation obligation, DateTime now)
        {
            if (_peer == null || obligation.Capability == null) return;
            string placementId = obligation.PlacementId;
            if (obligation.PendingEvent == null)
            {
                if (_runtime.TryReadRecoveredPending(placementId, completion => OnRecoveredPendingRead(obligation, completion)))
                    obligation.WorkerInFlight = true;
                else obligation.NextRequestUtc = now + _options.RetryDelay;
                return;
            }
            if (obligation.EventOffer == null)
            {
                if (!_runtime.TryCaptureRecoveredEventOfferDraft(placementId, obligation.Capability, out ZoneLifecycleRecoveryRequestDraft draft) ||
                    !(ZoneLifecycleRecoveryWirePackets.BuildRequest(draft) is LifecycleRecoveryRecoveredEventOfferBody offer))
                { obligation.NextRequestUtc = now + _options.RetryDelay; return; }
                offer.EventId = obligation.PendingEvent.EventId;
                offer.EventSequence = obligation.PendingEvent.EventSequence;
                offer.SavedEventBytes = obligation.PendingEventBytes;
                if (!LifecycleRecoveryWireRequestDigest.TryCompute(offer, LifecycleRecoveryWirePacketKind.RecoveredEventOffer,
                        ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest))
                { TraceForTests?.Invoke("recovered-event-offer-invalid"); obligation.NextRequestUtc = now + _options.RetryDelay; return; }
                obligation.EventOffer = offer; obligation.EventOfferSha256 = digest; obligation.NextEventOfferUtc = DateTime.MinValue;
            }
            if (now >= obligation.NextEventOfferUtc)
            {
                _outbound.Enqueue(new KeyValuePair<object, LifecycleRecoveryWireBody>(_peer, obligation.EventOffer));
                obligation.NextEventOfferUtc = now + _options.ResendDelay;
            }
        }

        private void OnRecoveredPendingRead(Obligation obligation, ZonePlacementOutboxCompletion completion)
        {
            obligation.WorkerInFlight = false;
            if (completion.Kind == ZonePlacementOutboxCompletionKind.ReadOldestPending && completion.Event != null && completion.TransportBytes != null)
            {
                obligation.PendingEvent = completion.Event;
                obligation.PendingEventBytes = completion.TransportBytes;
                obligation.EventOffer = null;
                TraceForTests?.Invoke("recovered-event-read " + completion.Event.EventSequence);
                return;
            }
            obligation.NextRequestUtc = _utcNow() + _options.RetryDelay;
        }

        /// <summary>
        /// Gateway acknowledgement of one offered recovered event. It is accepted only from the current peer, for
        /// the exact offered request digest, claim, registration and checkpointed record, and only when it names the
        /// offered event and saved bytes with a recorded terminal outcome; the outbox then acknowledges that event.
        /// </summary>
        internal ZoneLifecycleRecoveryTransportIngress OnRecoveredEventAck(object peer, LifecycleRecoveryRecoveredEventAckBody packet)
        {
            if (_disposed || packet == null) return ZoneLifecycleRecoveryTransportIngress.Ignored;
            if (peer == null || !ReferenceEquals(peer, _peer) || string.IsNullOrEmpty(packet.BootstrapAttemptId))
                return ZoneLifecycleRecoveryTransportIngress.Ignored;
            Obligation obligation = null;
            foreach (Obligation candidate in _ordered)
                if (candidate.AttemptId == packet.BootstrapAttemptId) { obligation = candidate; break; }
            if (obligation == null || obligation.Capability == null || obligation.Authority == null) return ZoneLifecycleRecoveryTransportIngress.Ignored;
            if (!LifecycleRecoveryWireShape.TryValidate(packet, LifecycleRecoveryWirePacketKind.RecoveredEventAck, ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes))
                return ZoneLifecycleRecoveryTransportIngress.Invalid;
            if (obligation.EventOffer == null || obligation.PendingEvent == null) return ZoneLifecycleRecoveryTransportIngress.Ignored;
            if (obligation.WorkerInFlight || obligation.RefreshInFlight) return ZoneLifecycleRecoveryTransportIngress.Duplicate;
            ZoneLifecycleAuthorityHandle authority = obligation.Authority;
            ZoneLifecycleRecoveryClaimAcknowledgement claim = authority.RecoveryClaim;
            if (claim == null || authority.RecoveryClaimPending || authority.RecoveryCheckpointPending || authority.RecoveryBootstrapTerminal)
                return ZoneLifecycleRecoveryTransportIngress.Invalid;
            ZoneLifecycleRecoveryRegistrationEcho echo;
            ZoneLifecycleRecoveryClaimAcknowledgement packetClaim;
            try
            {
                echo = new ZoneLifecycleRecoveryRegistrationEcho(packet.GatewayInstanceId, packet.RoutingOwnerFencingToken,
                    packet.ZoneRegistrationReference, packet.ZoneConnectionAttempt, packet.GatewayHostGeneration);
                packetClaim = new ZoneLifecycleRecoveryClaimAcknowledgement(packet.ClaimUserId, packet.ClaimRecoveryId,
                    packet.ClaimOriginalAuthorityKey, packet.ClaimOriginalAuthoritySha256, packet.ClaimGatewayInstanceId,
                    packet.ClaimRoutingOwnerFencingToken, packet.ClaimRecoveryEpoch, packet.ClaimVersion,
                    packet.ClaimSidecarGeneration, packet.ClaimSidecarSha256, packet.ClaimMainPhase, packet.ClaimPermitPhase,
                    packet.ClaimRecoveryRole, packet.ClaimOperationIntent, packet.ClaimRecoveryAction,
                    packet.ClaimCorrelationId, packet.ClaimAuthority);
            }
            catch (Exception exception) when (exception is ArgumentException or ArgumentOutOfRangeException)
            { return ZoneLifecycleRecoveryTransportIngress.Invalid; }
            ZoneLifecycleAuthorityCheckpointProof checkpoint = authority.CaptureCheckpointProof();
            ZoneProgressEvent pending = obligation.PendingEvent;
            if (packet.RequestSha256 != obligation.EventOfferSha256 || !claim.EqualsExact(packetClaim) ||
                !authority.RecoveryRegistrationIssuer.IsCurrentBound(obligation.Capability, echo) ||
                packet.CurrentAuthorityGeneration != checkpoint.CurrentGeneration ||
                packet.CurrentAuthoritySha256 != checkpoint.CurrentSha256 ||
                packet.EventId != pending.EventId || packet.EventSequence != pending.EventSequence ||
                packet.EventKind != pending.EventKind.ToString() || !packet.Recorded ||
                packet.SavedBytesSha256 != ZoneLifecycleRecoveryWirePackets.LowerSha256(obligation.PendingEventBytes))
                return ZoneLifecycleRecoveryTransportIngress.Invalid;
            ZoneOutboxTerminalAck acknowledgement;
            try { acknowledgement = ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(pending, true, packet.Outcome, packet.EventId); }
            catch (ArgumentException) { return ZoneLifecycleRecoveryTransportIngress.Invalid; }
            if (!_runtime.TryAcknowledgeRecoveredEvent(obligation.PlacementId, acknowledgement, completion => OnRecoveredEventAcknowledged(obligation, completion)))
                return ZoneLifecycleRecoveryTransportIngress.Invalid;
            obligation.WorkerInFlight = true;
            return ZoneLifecycleRecoveryTransportIngress.Accepted;
        }

        private void OnRecoveredEventAcknowledged(Obligation obligation, ZonePlacementOutboxCompletion completion)
        {
            obligation.WorkerInFlight = false;
            TraceForTests?.Invoke("recovered-event-" + completion.Kind);
            if (completion.Kind != ZonePlacementOutboxCompletionKind.TerminalAcknowledged)
            { obligation.NextRequestUtc = _utcNow() + _options.RetryDelay; return; }
            obligation.PendingEvent = null; obligation.PendingEventBytes = null;
            obligation.EventOffer = null; obligation.EventOfferSha256 = null;
            obligation.NextRequestUtc = DateTime.MinValue;
        }

        private void OnRecoveredCompleted(Obligation obligation, ZonePlacementOutboxCompletion completion)
        {
            obligation.WorkerInFlight = false;
            obligation.Request = null;
            TraceForTests?.Invoke("recovered-" + completion.Kind);
            if (completion.Kind != ZonePlacementOutboxCompletionKind.LifecycleRecoveryCompleted)
            {
                // A failed release keeps the retained placement; the Gateway's bounded resend may authorize a retry.
                obligation.NextRequestUtc = _utcNow() + _options.RetryDelay;
                return;
            }
            // The placement, its files and its registration issuer are gone; the obligation has nothing left to say.
            obligation.Capability = null;
            obligation.CapabilityPeer = null;
            _ordered.Remove(obligation);
        }

        private void OnRecoveredStep(Obligation obligation, ZonePlacementOutboxCompletion completion)
        {
            obligation.WorkerInFlight = false;
            obligation.Request = null;
            TraceForTests?.Invoke("recovered-" + completion.Kind);
            if (completion.Kind is not (ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted or ZonePlacementOutboxCompletionKind.Sealed))
                obligation.NextRequestUtc = _utcNow() + _options.RetryDelay;
        }

        private ZoneLifecycleRecoveryRequestKind? SelectRequestKind(Obligation obligation)
        {
            ZoneLifecycleAuthorityHandle authority = obligation.Authority;
            if (authority.RecoveryBootstrapTerminal) return null;
            if (authority.RecoveryBootstrapPrepared) return ZoneLifecycleRecoveryRequestKind.BootstrapHello;
            if (authority.RecoveryClaimPending) return ZoneLifecycleRecoveryRequestKind.RecoveryOffer;
            if (authority.RecoveryClaim == null) return null;
            if (authority.RecoveryCheckpointPending) return ZoneLifecycleRecoveryRequestKind.CheckpointRequest;
            // A claimed placement only speaks again when its transport authority was replaced.
            return ReferenceEquals(obligation.AcceptedCapability, obligation.Capability) ? (ZoneLifecycleRecoveryRequestKind?)null
                : ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer;
        }

        private bool TryRefreshExpiringProof(Obligation obligation, ZoneLifecycleRecoveryRequestDraft draft, DateTime now)
        {
            if (draft.RecoveryLease.ExpiresUtc - now > _options.ProofRefreshLead) return false;
            if (!_runtime.TryCaptureRecoveryProofRefresh(obligation.PlacementId, out ZoneLifecycleRecoveryProofRefreshCapability refresh))
                return false;
            if (!_runtime.TryRefreshRecoveryProof(refresh, completion => OnProofRefreshed(obligation, completion)))
            {
                TraceForTests?.Invoke("refresh-enqueue-failed");
                obligation.NextRequestUtc = now + _options.ResendDelay;
                return true;
            }
            obligation.RefreshInFlight = true;
            obligation.Request = null;
            return true;
        }

        private void OnProofRefreshed(Obligation obligation, ZonePlacementOutboxCompletion completion)
        {
            obligation.RefreshInFlight = false;
            TraceForTests?.Invoke("refresh-" + completion.Kind);
            if (completion.Kind != ZonePlacementOutboxCompletionKind.LifecycleRecoveryProofRefreshed)
                obligation.NextRequestUtc = _utcNow() + _options.RetryDelay;
        }

        private RetainedRequest Bind(Obligation obligation, ZoneLifecycleRecoveryRequestDraft draft)
        {
            LifecycleRecoveryWireBody packet = ZoneLifecycleRecoveryWirePackets.BuildRequest(draft);
            if (packet == null) return null;
            LifecycleRecoveryWirePacketKind wireKind = ZoneLifecycleRecoveryWirePackets.WireKind(draft.Kind);
            if (!LifecycleRecoveryWireRequestDigest.TryCompute(packet, wireKind,
                    ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest) ||
                !_runtime.TryBindRecoveryRequest(obligation.PlacementId, draft, digest, out ZoneLifecycleRecoveryRequestSnapshot snapshot))
                return null;
            obligation.AttemptId = snapshot.BootstrapAttemptId;
            return new RetainedRequest(snapshot, packet, wireKind, obligation.Capability);
        }

        /// <summary>
        /// Gateway-initiated lifecycle command for a claimed placement. It is accepted only from the current peer,
        /// for the exact retained claim and current accepted registration, against the current checkpointed
        /// record, and only when the acknowledged phase admits that command. A Close begin writes the recovery
        /// DrainIntent with the Gateway's stable RetirementId; a recorded result writes LifecycleRecorded.
        /// </summary>
        internal ZoneLifecycleRecoveryTransportIngress OnLifecycleCommand(object peer, LifecycleRecoveryLifecycleCommandBody packet,
            LifecycleRecoveryWirePacketKind wireKind)
        {
            if (_disposed || packet == null) return ZoneLifecycleRecoveryTransportIngress.Ignored;
            if (wireKind is not (LifecycleRecoveryWirePacketKind.RecoveryCloseBegin or LifecycleRecoveryWirePacketKind.LifecycleResultAck or
                    LifecycleRecoveryWirePacketKind.RecoveredGatherResult))
                return ZoneLifecycleRecoveryTransportIngress.Invalid;
            if (peer == null || !ReferenceEquals(peer, _peer) || string.IsNullOrEmpty(packet.BootstrapAttemptId))
                return ZoneLifecycleRecoveryTransportIngress.Ignored;
            Obligation obligation = null;
            foreach (Obligation candidate in _ordered)
                if (candidate.AttemptId == packet.BootstrapAttemptId) { obligation = candidate; break; }
            if (obligation == null || obligation.Capability == null || obligation.Authority == null) return ZoneLifecycleRecoveryTransportIngress.Ignored;
            if (!LifecycleRecoveryWireShape.TryValidate(packet, wireKind, ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes))
                return ZoneLifecycleRecoveryTransportIngress.Invalid;

            ZoneLifecycleAuthorityHandle authority = obligation.Authority;
            ZoneLifecycleRecoveryClaimAcknowledgement claim = authority.RecoveryClaim;
            if (claim == null || authority.RecoveryClaimPending || authority.RecoveryBootstrapTerminal) return ZoneLifecycleRecoveryTransportIngress.Invalid;
            if (authority.RecoveryCheckpointPending || obligation.WorkerInFlight || obligation.RefreshInFlight)
                return ZoneLifecycleRecoveryTransportIngress.Duplicate;
            ZoneLifecycleRecoveryRegistrationEcho echo;
            ZoneLifecycleRecoveryClaimAcknowledgement packetClaim;
            try
            {
                echo = new ZoneLifecycleRecoveryRegistrationEcho(packet.GatewayInstanceId, packet.RoutingOwnerFencingToken,
                    packet.ZoneRegistrationReference, packet.ZoneConnectionAttempt, packet.GatewayHostGeneration);
                packetClaim = new ZoneLifecycleRecoveryClaimAcknowledgement(packet.ClaimUserId, packet.ClaimRecoveryId,
                    packet.ClaimOriginalAuthorityKey, packet.ClaimOriginalAuthoritySha256, packet.ClaimGatewayInstanceId,
                    packet.ClaimRoutingOwnerFencingToken, packet.ClaimRecoveryEpoch, packet.ClaimVersion,
                    packet.ClaimSidecarGeneration, packet.ClaimSidecarSha256, packet.ClaimMainPhase, packet.ClaimPermitPhase,
                    packet.ClaimRecoveryRole, packet.ClaimOperationIntent, packet.ClaimRecoveryAction,
                    packet.ClaimCorrelationId, packet.ClaimAuthority);
            }
            catch (Exception exception) when (exception is ArgumentException or ArgumentOutOfRangeException)
            { return ZoneLifecycleRecoveryTransportIngress.Invalid; }
            ZoneLifecycleAuthorityCheckpointProof checkpoint = authority.CaptureCheckpointProof();
            if (!claim.EqualsExact(packetClaim) ||
                !authority.RecoveryRegistrationIssuer.IsCurrentBound(obligation.Capability, echo) ||
                packet.CurrentAuthorityGeneration != checkpoint.CurrentGeneration ||
                packet.CurrentAuthoritySha256 != checkpoint.CurrentSha256)
                return ZoneLifecycleRecoveryTransportIngress.Invalid;

            ZoneLifecycleAuthorityRecord current = authority.Current;
            string placementId = obligation.PlacementId;
            bool started;
            if (wireKind == LifecycleRecoveryWirePacketKind.RecoveredGatherResult)
            {
                // The Gateway's authorized verdict for the exact permit this drain holds releases that permit.
                if (packet is not LifecycleRecoveryRecoveredGatherResultBody gather || current.LatestPermit == null ||
                    current.Phase is not (ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining) ||
                    gather.PermitId != current.LatestPermit.PermitId || gather.CommandEpoch != current.LatestPermit.CommandEpoch ||
                    gather.Sequence != current.LatestPermit.Sequence || gather.CommandInputHash != current.LatestPermit.CommandInputHash)
                    return ZoneLifecycleRecoveryTransportIngress.Invalid;
                if (current.PermitPhase is ZoneLifecyclePermitPhase.ReleaseIntent or ZoneLifecyclePermitPhase.Released)
                    return ZoneLifecycleRecoveryTransportIngress.Duplicate;
                if (current.PermitPhase is not (ZoneLifecyclePermitPhase.GrantIntent or ZoneLifecyclePermitPhase.Granted))
                    return ZoneLifecycleRecoveryTransportIngress.Invalid;
                TraceForTests?.Invoke("recovered-gather-" + gather.SourceState);
                started = _runtime.TryAdvanceRecoveredPermit(placementId, current.PermitPhase, ZoneLifecyclePermitPhase.ReleaseIntent,
                    gather.PermitId, completion => OnRecoveredStep(obligation, completion));
            }
            else if (wireKind == LifecycleRecoveryWirePacketKind.RecoveryCloseBegin)
            {
                if (current.Phase != ZoneLifecycleAuthorityPhase.Active || current.OperationIntent != ZoneLifecycleOperationIntent.None)
                    return current.Phase == ZoneLifecycleAuthorityPhase.DrainIntent && current.Correlations.RetirementId == packet.RetirementId
                        ? ZoneLifecycleRecoveryTransportIngress.Duplicate : ZoneLifecycleRecoveryTransportIngress.Invalid;
                started = _runtime.TryBeginRecoveredClose(placementId, packet.RetirementId, completion => OnRecoveredStep(obligation, completion));
            }
            else if (packet.Classification == LifecycleRecoveryWireShape.CompletedClassification)
            {
                // The Gateway recorded completion against this exact Confirmed checkpoint: release the placement.
                if (current.Phase != ZoneLifecycleAuthorityPhase.Confirmed || current.Correlations.RecoveryId.Length == 0 ||
                    current.Receipt == null || packet.RetirementId != current.Correlations.RetirementId)
                    return ZoneLifecycleRecoveryTransportIngress.Invalid;
                started = _runtime.TryCompleteRecovered(placementId, completion => OnRecoveredCompleted(obligation, completion));
            }
            else
            {
                if (current.Phase != ZoneLifecycleAuthorityPhase.LifecycleIntent)
                    return current.Phase == ZoneLifecycleAuthorityPhase.LifecycleRecorded
                        ? ZoneLifecycleRecoveryTransportIngress.Duplicate : ZoneLifecycleRecoveryTransportIngress.Invalid;
                bool matchesIntent = packet.Classification == LifecycleRecoveryWireShape.RecordedCloseClassification && current.OperationIntent == ZoneLifecycleOperationIntent.Close ||
                    packet.Classification == LifecycleRecoveryWireShape.RecordedSwitchClassification && current.OperationIntent == ZoneLifecycleOperationIntent.Switch ||
                    packet.Classification == LifecycleRecoveryWireShape.RecordedPreparedCancelClassification && current.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared;
                if (!matchesIntent || current.OperationIntent == ZoneLifecycleOperationIntent.Close &&
                    packet.SourceFinalSequence >= 0 && packet.SourceFinalSequence != current.Outbox.FinalSequence)
                    return ZoneLifecycleRecoveryTransportIngress.Invalid;
                started = _runtime.TryAdvanceRecoveredLifecycle(placementId, ZoneLifecycleAuthorityPhase.LifecycleIntent,
                    ZoneLifecycleAuthorityPhase.LifecycleRecorded, completion => OnRecoveredStep(obligation, completion));
            }
            if (!started) return ZoneLifecycleRecoveryTransportIngress.Invalid;
            obligation.WorkerInFlight = true;
            return ZoneLifecycleRecoveryTransportIngress.Accepted;
        }

        internal ZoneLifecycleRecoveryTransportIngress OnOwnerBindingReply(object peer, ZoneLifecycleRecoveryOwnerBindingReply2Packet packet)
        {
            if (_disposed || packet == null) return ZoneLifecycleRecoveryTransportIngress.Ignored;
            if (!TryLocate(peer, packet, out Obligation obligation, out RetainedRequest retained))
            { TraceForTests?.Invoke("owner-reply-ignored:locate"); return ZoneLifecycleRecoveryTransportIngress.Ignored; }
            if (!LifecycleRecoveryWireShape.TryValidate(packet, LifecycleRecoveryWirePacketKind.OwnerBindingReply,
                    ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes))
            { TraceForTests?.Invoke("owner-reply-invalid:shape"); return ZoneLifecycleRecoveryTransportIngress.Invalid; }
            if (packet.RequestSha256 != retained.Snapshot.RequestSha256)
            { TraceForTests?.Invoke("owner-reply-invalid:digest"); return ZoneLifecycleRecoveryTransportIngress.Invalid; }
            if (!ZoneLifecycleRecoveryWirePackets.EchoMatches(packet, retained.Snapshot))
            { TraceForTests?.Invoke("owner-reply-invalid:echo"); return ZoneLifecycleRecoveryTransportIngress.Invalid; }
            if (!Enum.IsDefined(typeof(LifecycleRecoveryOwnerBindingKind), packet.BindingKind))
            { TraceForTests?.Invoke("owner-reply-invalid:kind"); return ZoneLifecycleRecoveryTransportIngress.Invalid; }
            if (obligation.WorkerInFlight) return ZoneLifecycleRecoveryTransportIngress.Duplicate;

            var kind = (LifecycleRecoveryOwnerBindingKind)packet.BindingKind;
            ZoneLifecycleRecoveryRegistrationEcho echo;
            try
            {
                echo = new ZoneLifecycleRecoveryRegistrationEcho(packet.GatewayInstanceId, packet.RoutingOwnerFencingToken,
                    packet.ZoneRegistrationReference, packet.ZoneConnectionAttempt, packet.GatewayHostGeneration);
            }
            catch (ArgumentException) { return ZoneLifecycleRecoveryTransportIngress.Invalid; }

            switch (kind)
            {
                case LifecycleRecoveryOwnerBindingKind.InitialHello:
                {
                    if (retained.Snapshot.Kind != ZoneLifecycleRecoveryRequestKind.BootstrapHello || packet.OwnerBindingRevision != 1)
                        return ZoneLifecycleRecoveryTransportIngress.Invalid;
                    ZoneLifecycleRecoveryInitialOwnerBinding binding;
                    try
                    {
                        var owner = new ZoneLifecycleRecoveryBootstrapOwnerBinding(obligation.Candidate.Current.OriginalC2,
                            packet.GatewayInstanceId, packet.RoutingOwnerFencingToken);
                        binding = new ZoneLifecycleRecoveryInitialOwnerBinding(retained.Snapshot, owner, obligation.Capability, echo, 1);
                    }
                    catch (ArgumentException e) { TraceForTests?.Invoke("owner-reply-invalid:binding " + e.Message); return ZoneLifecycleRecoveryTransportIngress.Invalid; }
                    if (!_runtime.TryEnterRecoveryBootstrap(obligation.Prepared, binding, completion => OnEntered(obligation, completion)))
                    {
                        TraceForTests?.Invoke("owner-reply-enter-refused:" + obligation.Authority.RecoveryBootstrapEnterAttempted);
                        return obligation.Authority.RecoveryBootstrapEnterAttempted
                            ? ZoneLifecycleRecoveryTransportIngress.Duplicate : ZoneLifecycleRecoveryTransportIngress.Invalid;
                    }
                    obligation.WorkerInFlight = true;
                    return ZoneLifecycleRecoveryTransportIngress.Accepted;
                }
                case LifecycleRecoveryOwnerBindingKind.RecoveryCompleted:
                {
                    // The database already completed this recovery: the offered Confirmed record is the completed
                    // one (the echo pins its generation and digest), so release the placement without a claim.
                    ZoneLifecycleAuthorityHandle authority = obligation.Authority;
                    ZoneLifecycleAuthorityRecord current = authority.Current;
                    if (retained.Snapshot.Kind != ZoneLifecycleRecoveryRequestKind.RecoveryOffer ||
                        current.Phase != ZoneLifecycleAuthorityPhase.Confirmed || current.Correlations.RecoveryId != packet.RecoveryId ||
                        current.Receipt == null || !authority.RecoveryClaimPending ||
                        obligation.Capability == null || !authority.RecoveryRegistrationIssuer.IsCurrentBound(obligation.Capability, echo))
                        return ZoneLifecycleRecoveryTransportIngress.Invalid;
                    TraceForTests?.Invoke("recovery-completed-notice");
                    if (!_runtime.TryCompleteRecovered(obligation.PlacementId, completion => OnRecoveredCompleted(obligation, completion), claimPendingAllowed: true))
                        return ZoneLifecycleRecoveryTransportIngress.Invalid;
                    obligation.WorkerInFlight = true;
                    return ZoneLifecycleRecoveryTransportIngress.Accepted;
                }
                case LifecycleRecoveryOwnerBindingKind.PreClaimRebind:
                    if (retained.Snapshot.Kind != ZoneLifecycleRecoveryRequestKind.RecoveryOffer)
                        return ZoneLifecycleRecoveryTransportIngress.Invalid;
                    return Apply(obligation, retained, ZoneLifecycleRecoveryClaimAckKind.PreClaimRebind, echo,
                        packet.OwnerBindingRevision, 0, 0, 0, string.Empty, null);
                case LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind:
                {
                    if (retained.Snapshot.Kind != ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer ||
                        retained.Snapshot.PreviousClaim == null)
                        return ZoneLifecycleRecoveryTransportIngress.Invalid;
                    ZoneLifecycleRecoveryClaimAcknowledgement previous = retained.Snapshot.PreviousClaim;
                    return Apply(obligation, retained, ZoneLifecycleRecoveryClaimAckKind.ClaimedSameOwnerRebind, echo,
                        packet.OwnerBindingRevision, previous.RecoveryEpoch, previous.ClaimVersion,
                        previous.SidecarGeneration, previous.SidecarSha256, previous);
                }
                default:
                    return ZoneLifecycleRecoveryTransportIngress.Invalid;
            }
        }

        internal ZoneLifecycleRecoveryTransportIngress OnClaimAck(object peer, LifecycleRecoveryClaimAckBody packet,
            LifecycleRecoveryWirePacketKind wireKind)
        {
            if (_disposed || packet == null) return ZoneLifecycleRecoveryTransportIngress.Ignored;
            if (!ZoneLifecycleRecoveryWirePackets.TryAckKind(wireKind, out ZoneLifecycleRecoveryClaimAckKind ackKind))
                return ZoneLifecycleRecoveryTransportIngress.Invalid;
            if (!TryLocate(peer, packet, out Obligation obligation, out RetainedRequest retained))
                return ZoneLifecycleRecoveryTransportIngress.Ignored;
            if (!LifecycleRecoveryWireShape.TryValidate(packet, wireKind, ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes) ||
                packet.RequestSha256 != retained.Snapshot.RequestSha256 ||
                packet.RequestOwnerBindingRevision != retained.Snapshot.OwnerBindingRevision ||
                !ZoneLifecycleRecoveryWirePackets.LeaseAndAuthorityEchoMatch(packet, retained.Snapshot))
                return ZoneLifecycleRecoveryTransportIngress.Invalid;
            if (obligation.WorkerInFlight) return ZoneLifecycleRecoveryTransportIngress.Duplicate;

            ZoneLifecycleRecoveryRegistrationEcho echo;
            ZoneLifecycleRecoveryClaimAcknowledgement claim;
            try
            {
                echo = new ZoneLifecycleRecoveryRegistrationEcho(packet.GatewayInstanceId, packet.RoutingOwnerFencingToken,
                    packet.ZoneRegistrationReference, packet.ZoneConnectionAttempt, packet.GatewayHostGeneration);
                claim = new ZoneLifecycleRecoveryClaimAcknowledgement(packet.ClaimUserId, packet.ClaimRecoveryId,
                    packet.ClaimOriginalAuthorityKey, packet.ClaimOriginalAuthoritySha256, packet.ClaimGatewayInstanceId,
                    packet.ClaimRoutingOwnerFencingToken, packet.ClaimRecoveryEpoch, packet.ClaimVersion,
                    packet.ClaimSidecarGeneration, packet.ClaimSidecarSha256, packet.ClaimMainPhase, packet.ClaimPermitPhase,
                    packet.ClaimRecoveryRole, packet.ClaimOperationIntent, packet.ClaimRecoveryAction,
                    packet.ClaimCorrelationId, packet.ClaimAuthority);
            }
            catch (Exception exception) when (exception is ArgumentException or ArgumentOutOfRangeException)
            { return ZoneLifecycleRecoveryTransportIngress.Invalid; }
            return Apply(obligation, retained, ackKind, echo, packet.OwnerBindingRevision, packet.PreviousRecoveryEpoch,
                packet.PreviousClaimVersion, packet.PreviousSidecarGeneration, packet.PreviousSidecarSha256, claim);
        }

        private ZoneLifecycleRecoveryTransportIngress Apply(Obligation obligation, RetainedRequest retained,
            ZoneLifecycleRecoveryClaimAckKind kind, ZoneLifecycleRecoveryRegistrationEcho echo, long ownerBindingRevision,
            long previousRecoveryEpoch, long previousClaimVersion, long previousSidecarGeneration,
            string previousSidecarSha256, ZoneLifecycleRecoveryClaimAcknowledgement claim)
        {
            ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement;
            try
            {
                acknowledgement = new ZoneLifecycleRecoveryVerifiedClaimAck(kind, retained.Snapshot, obligation.Capability,
                    echo, ownerBindingRevision, previousRecoveryEpoch, previousClaimVersion, previousSidecarGeneration,
                    previousSidecarSha256, claim);
            }
            catch (ArgumentException) { return ZoneLifecycleRecoveryTransportIngress.Invalid; }
            if (!_runtime.TryApplyRecoveryClaimAck(obligation.PlacementId, acknowledgement,
                    completion => OnApplied(obligation, completion)))
                return ZoneLifecycleRecoveryTransportIngress.Invalid;
            obligation.WorkerInFlight = true;
            return ZoneLifecycleRecoveryTransportIngress.Accepted;
        }

        private void OnEntered(Obligation obligation, ZonePlacementOutboxCompletion completion)
        {
            obligation.WorkerInFlight = false;
            obligation.Request = null;
            TraceForTests?.Invoke("enter-" + completion.Kind + (completion.Error == null ? string.Empty : " " + completion.Error.Message));
            if (completion.Kind == ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEntered)
                obligation.AcceptedCapability = obligation.Capability;
            else obligation.NextRequestUtc = _utcNow() + _options.RetryDelay;
        }

        private void OnApplied(Obligation obligation, ZonePlacementOutboxCompletion completion)
        {
            obligation.WorkerInFlight = false;
            obligation.Request = null;
            TraceForTests?.Invoke("apply-" + completion.Kind + (completion.Error == null ? string.Empty : " " + completion.Error.Message));
            if (completion.Kind == ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied)
                obligation.AcceptedCapability = obligation.Capability;
            else obligation.NextRequestUtc = _utcNow() + _options.RetryDelay;
        }

        private bool TryLocate(object peer, LifecycleRecoveryWireBody packet, out Obligation obligation, out RetainedRequest retained)
        {
            obligation = null; retained = null;
            if (peer == null || !ReferenceEquals(peer, _peer) || string.IsNullOrEmpty(packet.BootstrapAttemptId)) return false;
            foreach (Obligation candidate in _ordered)
            {
                RetainedRequest request = candidate.Request;
                if (request == null || request.Snapshot.BootstrapAttemptId != packet.BootstrapAttemptId) continue;
                if (candidate.Capability == null || !ReferenceEquals(request.Capability, candidate.Capability)) return false;
                obligation = candidate; retained = request; return true;
            }
            return false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _outbound.Clear();
        }
    }

    /// <summary>Builds exact request packets from frozen drafts and checks reply echoes against the retained request.</summary>
    internal static class ZoneLifecycleRecoveryWirePackets
    {
        internal static LifecycleRecoveryWirePacketKind WireKind(ZoneLifecycleRecoveryRequestKind kind)
        {
            switch (kind)
            {
                case ZoneLifecycleRecoveryRequestKind.BootstrapHello: return LifecycleRecoveryWirePacketKind.BootstrapHello;
                case ZoneLifecycleRecoveryRequestKind.RecoveryOffer: return LifecycleRecoveryWirePacketKind.RecoveryOffer;
                case ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer: return LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer;
                case ZoneLifecycleRecoveryRequestKind.CheckpointRequest: return LifecycleRecoveryWirePacketKind.CheckpointRequest;
                case ZoneLifecycleRecoveryRequestKind.RecoveredEventOffer: return LifecycleRecoveryWirePacketKind.RecoveredEventOffer;
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }

        internal static bool TryAckKind(LifecycleRecoveryWirePacketKind wireKind, out ZoneLifecycleRecoveryClaimAckKind kind)
        {
            switch (wireKind)
            {
                case LifecycleRecoveryWirePacketKind.CreateClaimAck: kind = ZoneLifecycleRecoveryClaimAckKind.Create; return true;
                case LifecycleRecoveryWirePacketKind.LocatedClaimAck: kind = ZoneLifecycleRecoveryClaimAckKind.Located; return true;
                case LifecycleRecoveryWirePacketKind.TakeoverClaimAck: kind = ZoneLifecycleRecoveryClaimAckKind.Takeover; return true;
                case LifecycleRecoveryWirePacketKind.LocatedKnownClaimAck: kind = ZoneLifecycleRecoveryClaimAckKind.LocatedKnown; return true;
                case LifecycleRecoveryWirePacketKind.CheckpointAck: kind = ZoneLifecycleRecoveryClaimAckKind.Checkpoint; return true;
                default: kind = default; return false;
            }
        }

        /// <summary>Returns null when the frozen draft cannot be rendered as a valid packet; nothing is sent then.</summary>
        internal static string LowerSha256(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes ?? Array.Empty<byte>());
                var chars = new char[hash.Length * 2]; const string hex = "0123456789abcdef";
                for (int i = 0; i < hash.Length; i++) { chars[i * 2] = hex[hash[i] >> 4]; chars[i * 2 + 1] = hex[hash[i] & 15]; }
                return new string(chars);
            }
        }

        internal static LifecycleRecoveryWireBody BuildRequest(ZoneLifecycleRecoveryRequestDraft draft)
        {
            if (draft == null) return null;
            LifecycleRecoveryPreparedEvidenceBody packet;
            switch (draft.Kind)
            {
                case ZoneLifecycleRecoveryRequestKind.BootstrapHello: packet = new ZoneLifecycleRecoveryBootstrapHello2Packet(); break;
                case ZoneLifecycleRecoveryRequestKind.RecoveryOffer: packet = new ZoneLifecycleRecoveryOffer2Packet(); break;
                case ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer: packet = new ZoneLifecycleClaimRecoveryOffer2Packet(); break;
                case ZoneLifecycleRecoveryRequestKind.CheckpointRequest: packet = new ZoneLifecycleRecoveryCheckpointRequest2Packet(); break;
                case ZoneLifecycleRecoveryRequestKind.RecoveredEventOffer: packet = new ZoneLifecycleRecoveredEventOffer2Packet(); break;
                default: return null;
            }
            ZoneLifecycleAuthorityCheckpointProof checkpoint = draft.Checkpoint;
            if (!ZoneLifecycleAuthorityCodec.TryDecode(checkpoint.CurrentBytes, out ZoneLifecycleAuthorityRecord record)) return null;
            ZoneOutboxLeaseProof lease = draft.RecoveryLease;
            // The wire carries the checkpointed record's outbox window, which the Gateway verifies against the record
            // bytes and echoes back. The journal may be ahead of an Active record (saved events never rewrite the
            // sidecar); the recovery DrainIntent write re-anchors the record to the journal before anything is drained.
            ZoneLifecycleOutboxSnapshot outbox = record.Outbox;

            packet.ProtocolVersion = LifecycleRecoveryWireShape.ProtocolVersion;
            packet.BootstrapAttemptId = draft.BootstrapAttemptId;
            packet.ProofRevision = draft.ProofRevision;
            packet.OwnerBindingRevision = draft.OwnerBindingRevision;
            packet.OriginalAuthorityKey = ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2);
            packet.OriginalAuthoritySha256 = ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record.OriginalC2);
            packet.ZoneId = record.OriginalC2.ZoneId;
            packet.ZoneName = record.OriginalC2.ZoneName;
            packet.ZoneGeneration = record.OriginalC2.ZoneGeneration;
            packet.RecoveryLeaseHolderId = lease.HolderId;
            packet.RecoveryLeaseRequestId = lease.RequestId;
            packet.RecoveryLeaseZoneId = lease.Identity.ZoneId;
            packet.RecoveryLeaseRuntimeGeneration = lease.Identity.RuntimeGeneration;
            packet.RecoveryLeaseUserId = lease.Identity.UserId;
            packet.RecoveryLeaseSessionEpoch = lease.Identity.SessionEpoch;
            packet.RecoveryLeasePlacementId = lease.Identity.PlacementId;
            packet.RecoveryLeaseMode = lease.Mode.ToString();
            packet.RecoveryLeaseFencingToken = lease.FencingToken;
            packet.RecoveryLeaseExpiresUnixMilliseconds = new DateTimeOffset(lease.ExpiresUtc).ToUnixTimeMilliseconds();
            packet.CurrentAuthorityGeneration = checkpoint.CurrentGeneration;
            packet.CurrentAuthoritySha256 = checkpoint.CurrentSha256;
            packet.CurrentAuthorityBase64 = Convert.ToBase64String(checkpoint.CurrentBytes);
            packet.HasPreviousAuthority = checkpoint.HasPrevious;
            packet.PreviousAuthorityGeneration = checkpoint.HasPrevious ? checkpoint.PreviousGeneration : 0;
            packet.PreviousAuthoritySha256 = checkpoint.HasPrevious ? checkpoint.PreviousSha256 : string.Empty;
            packet.PreviousAuthorityBase64 = checkpoint.HasPrevious ? Convert.ToBase64String(checkpoint.PreviousBytes) : string.Empty;
            packet.OutboxZoneId = outbox.Identity.ZoneId;
            packet.OutboxRuntimeGeneration = outbox.Identity.ZoneGeneration;
            packet.OutboxUserId = outbox.Identity.UserId;
            packet.OutboxSessionEpoch = outbox.Identity.SessionEpoch;
            packet.OutboxPlacementId = outbox.Identity.PlacementId;
            packet.OutboxSealState = (int)outbox.SealState;
            packet.OutboxLastIssuedSequence = outbox.LastIssuedSequence;
            packet.OutboxLastAcknowledgedSequence = outbox.LastAcknowledgedSequence;
            packet.OutboxFinalSequence = outbox.FinalSequence;

            if (packet is LifecycleRecoveryBoundEvidenceBody bound)
            {
                ZoneLifecycleRecoveryRegistrationEcho previous = draft.PreviousRegistration;
                if (previous == null) return null;
                bound.RecoveryId = record.Correlations.RecoveryId;
                bound.GatewayInstanceId = previous.GatewayInstanceId;
                bound.RoutingOwnerFencingToken = previous.RoutingOwnerFencingToken;
                bound.ZoneRegistrationReference = previous.ZoneRegistrationReference;
                bound.ZoneConnectionAttempt = previous.ZoneConnectionAttempt;
                bound.GatewayHostGeneration = previous.GatewayHostGeneration;
            }
            if (packet is LifecycleRecoveryClaimBody claim)
            {
                ZoneLifecycleRecoveryClaimAcknowledgement previous = draft.PreviousClaim;
                if (previous == null) return null;
                claim.ClaimUserId = previous.UserId;
                claim.ClaimRecoveryId = previous.RecoveryId;
                claim.ClaimOriginalAuthorityKey = previous.OriginalAuthorityKey;
                claim.ClaimOriginalAuthoritySha256 = previous.OriginalAuthoritySha256;
                claim.ClaimGatewayInstanceId = previous.GatewayInstanceId;
                claim.ClaimRoutingOwnerFencingToken = previous.RoutingOwnerFencingToken;
                claim.ClaimRecoveryEpoch = previous.RecoveryEpoch;
                claim.ClaimVersion = previous.ClaimVersion;
                claim.ClaimSidecarGeneration = previous.SidecarGeneration;
                claim.ClaimSidecarSha256 = previous.SidecarSha256;
                claim.ClaimMainPhase = previous.MainPhase;
                claim.ClaimPermitPhase = previous.PermitPhase;
                claim.ClaimRecoveryRole = previous.RecoveryRole;
                claim.ClaimOperationIntent = previous.OperationIntent;
                claim.ClaimRecoveryAction = previous.RecoveryAction;
                claim.ClaimCorrelationId = previous.CorrelationId;
                claim.ClaimAuthority = previous.Authority;
            }
            return packet;
        }

        /// <summary>
        /// An owner reply echoes the original evidence, the exact Recovery lease and the current authority of the
        /// request it answers. The outbox echo comes from the current sidecar record rather than the live outbox,
        /// so it is compared with the record decoded from the retained checkpoint.
        /// </summary>
        internal static bool EchoMatches(LifecycleRecoveryEvidenceEchoBody packet, ZoneLifecycleRecoveryRequestSnapshot request)
        {
            if (packet == null || request == null) return false;
            ZoneLifecycleAuthorityCheckpointProof checkpoint = request.Checkpoint;
            if (!ZoneLifecycleAuthorityCodec.TryDecode(checkpoint.CurrentBytes, out ZoneLifecycleAuthorityRecord record)) return false;
            ZoneLifecycleOutboxSnapshot outbox = record.Outbox;
            return packet.ProtocolVersion == LifecycleRecoveryWireShape.ProtocolVersion &&
                packet.BootstrapAttemptId == request.BootstrapAttemptId && packet.ProofRevision == request.ProofRevision &&
                packet.OriginalAuthorityKey == ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2) &&
                packet.OriginalAuthoritySha256 == ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record.OriginalC2) &&
                packet.ZoneId == record.OriginalC2.ZoneId && packet.ZoneName == record.OriginalC2.ZoneName &&
                packet.ZoneGeneration == record.OriginalC2.ZoneGeneration &&
                LeaseMatches(packet.RecoveryLeaseHolderId, packet.RecoveryLeaseRequestId, packet.RecoveryLeaseZoneId,
                    packet.RecoveryLeaseRuntimeGeneration, packet.RecoveryLeaseUserId, packet.RecoveryLeaseSessionEpoch,
                    packet.RecoveryLeasePlacementId, packet.RecoveryLeaseMode, packet.RecoveryLeaseFencingToken,
                    packet.RecoveryLeaseExpiresUnixMilliseconds, request.RecoveryLease) &&
                packet.CurrentAuthorityGeneration == checkpoint.CurrentGeneration &&
                packet.CurrentAuthoritySha256 == checkpoint.CurrentSha256 &&
                packet.HasPreviousAuthority == checkpoint.HasPrevious &&
                (!checkpoint.HasPrevious || packet.PreviousAuthorityGeneration == checkpoint.PreviousGeneration &&
                    packet.PreviousAuthoritySha256 == checkpoint.PreviousSha256) &&
                packet.OutboxZoneId == outbox.Identity.ZoneId && packet.OutboxRuntimeGeneration == outbox.Identity.ZoneGeneration &&
                packet.OutboxUserId == outbox.Identity.UserId && packet.OutboxSessionEpoch == outbox.Identity.SessionEpoch &&
                packet.OutboxPlacementId == outbox.Identity.PlacementId && packet.OutboxSealState == (int)outbox.SealState &&
                packet.OutboxLastIssuedSequence == outbox.LastIssuedSequence &&
                packet.OutboxLastAcknowledgedSequence == outbox.LastAcknowledgedSequence &&
                packet.OutboxFinalSequence == outbox.FinalSequence;
        }

        internal static bool LeaseAndAuthorityEchoMatch(LifecycleRecoveryClaimAckBody packet, ZoneLifecycleRecoveryRequestSnapshot request)
        {
            if (packet == null || request == null) return false;
            ZoneLifecycleAuthorityCheckpointProof checkpoint = request.Checkpoint;
            return packet.ProtocolVersion == LifecycleRecoveryWireShape.ProtocolVersion &&
                packet.BootstrapAttemptId == request.BootstrapAttemptId && packet.ProofRevision == request.ProofRevision &&
                LeaseMatches(packet.RecoveryLeaseHolderId, packet.RecoveryLeaseRequestId, packet.RecoveryLeaseZoneId,
                    packet.RecoveryLeaseRuntimeGeneration, packet.RecoveryLeaseUserId, packet.RecoveryLeaseSessionEpoch,
                    packet.RecoveryLeasePlacementId, packet.RecoveryLeaseMode, packet.RecoveryLeaseFencingToken,
                    packet.RecoveryLeaseExpiresUnixMilliseconds, request.RecoveryLease) &&
                packet.CurrentAuthorityGeneration == checkpoint.CurrentGeneration &&
                packet.CurrentAuthoritySha256 == checkpoint.CurrentSha256;
        }

        private static bool LeaseMatches(string holder, string requestId, string zoneId, long runtimeGeneration, string userId,
            long sessionEpoch, string placementId, string mode, long fencingToken, long expiresUnixMilliseconds,
            ZoneOutboxLeaseProof lease) =>
            holder == lease.HolderId && requestId == lease.RequestId && zoneId == lease.Identity.ZoneId &&
            runtimeGeneration == lease.Identity.RuntimeGeneration && userId == lease.Identity.UserId &&
            sessionEpoch == lease.Identity.SessionEpoch && placementId == lease.Identity.PlacementId &&
            mode == lease.Mode.ToString() && fencingToken == lease.FencingToken &&
            expiresUnixMilliseconds == new DateTimeOffset(lease.ExpiresUtc).ToUnixTimeMilliseconds();
    }
}
