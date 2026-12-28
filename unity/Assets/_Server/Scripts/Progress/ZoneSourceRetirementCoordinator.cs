using System;
using System.Collections.Generic;

namespace Seamless.ZoneProgress
{
    /// <summary>Opaque, one-shot ownership of the existing player/session leave step.</summary>
    internal sealed class ZoneSourceRetireLocalLeaveClaim
    {
        internal ZoneSourceRetire2Packet Request { get; }
        internal bool RequiresLocalLeave { get; }
        internal ZoneSourceRetireLocalLeaveClaim(ZoneSourceRetire2Packet request, bool requiresLocalLeave = true)
        { Request = request; RequiresLocalLeave = requiresLocalLeave; }
    }

    /// <summary>Bounded source-retirement obligation. A transport delivery never settles this ledger.</summary>
    internal sealed class ZoneSourceRetirementCoordinator : IDisposable
    {
        private sealed class Obligation
        {
            internal ZoneSourceRetire2Packet Request;
            internal ZoneSourceRetireReceipt2Packet Receipt;
            internal ZoneLifecycleFullC2 OriginalC2;
            internal ZoneOutboxTrustedConnectionContext Trusted;
            internal LifecycleStage LifecycleStage;
            internal ZoneLifecycleAuthorityPhase? PersistCompletion;
            internal bool PersistSucceeded;
            internal ZoneLifecycleMetadataRetirementOwnership MetadataOwnership;
            internal bool Recovery;
            internal bool PhysicallyRetired;
            internal bool LifecycleRetired;
            internal bool SenderRetired;
            internal bool PermitsRetired;
            internal bool CleanupComplete;
            internal bool LeaveQueued;
            internal ZoneSourceRetireLocalLeaveClaim LeaveClaim;
            internal bool LocalLeaveComplete;
            internal bool ReceiptReady;
            internal bool ReceiptDeliveryQueued;
            internal bool ConfirmRequested;
            internal ZoneOutboxTrustedConnectionContext ConfirmTrusted;
            internal ZoneNormalRetirementApplied2Packet NormalApplied;
            internal ZoneOutboxTrustedConnectionContext NormalAppliedTrusted;
        }
        private enum LifecycleStage
        {
            Legacy,
            LifecycleRecordedDeferred,
            LifecycleRecordedPending,
            LifecycleRecordedDurable,
            RetirementAcceptedDeferred,
            RetirementAcceptedPending,
            RetirementAcceptedDurable,
            PhysicalPending,
            PhysicalDurable,
            ReceiptReadyDeferred,
            ReceiptReadyPending,
            ReceiptReadyDurable,
            ConfirmedDeferred,
            ConfirmedPending,
            ConfirmedDurable,
            RecoveryRequired
        }
        private sealed class Confirmed
        {
            internal ZoneSourceRetire2Packet Request;
            internal ZoneSourceRetireReceipt2Packet Receipt;
            internal ZoneOutboxTrustedConnectionContext Trusted;
        }
        private readonly object _gate = new object();
        private readonly ZoneOutboxRuntimeHost _host;
        private readonly int _maximumObligations;
        // Internal test seams let the state machine prove that a rejected foreign cleanup keeps
        // the admission index occupied.  Production leaves both delegates null.
        internal Func<ZoneSourceRetire2Packet, bool> RetireSenderForTests;
        internal Func<ZoneSourceRetire2Packet, bool> RetirePermitsForTests;
        private readonly Dictionary<string, Obligation> _byPlacement = new Dictionary<string, Obligation>(StringComparer.Ordinal);
        private readonly Queue<Obligation> _readyForLeave = new Queue<Obligation>();
        private readonly Dictionary<string, Confirmed> _confirmed = new Dictionary<string, Confirmed>(StringComparer.Ordinal);
        private readonly Queue<string> _confirmedOrder = new Queue<string>();
        private bool _disposed;

        internal ZoneSourceRetirementCoordinator(ZoneOutboxRuntimeHost host, int maximumObligations)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            if (maximumObligations <= 0) throw new ArgumentOutOfRangeException(nameof(maximumObligations));
            _maximumObligations = maximumObligations;
        }

        internal bool TryRequest(ZoneSourceRetire2Packet packet, ZoneOutboxTrustedConnectionContext trusted, out ZoneSourceRetireReceipt2Packet receipt)
            => TryRequest(packet, trusted, out receipt, out _);

        internal bool TryRequest(ZoneSourceRetire2Packet packet, ZoneOutboxTrustedConnectionContext trusted, out ZoneSourceRetireReceipt2Packet receipt, out bool confirmedReplay)
        {
            receipt = null; confirmedReplay = false;
            if (!ZoneSourceRetirePacketValidation.IsValid(packet)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.PacketInvalid);
            if (trusted == null || !trusted.IsCurrentAuthenticated()) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.TrustedNotAuthenticated);
            lock (_gate)
            {
                if (_disposed) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.CoordinatorDisposed);
                if (_byPlacement.TryGetValue(packet.PlacementId, out Obligation existing))
                {
                    if (!Same(existing.Request, packet) || !TryBindCurrent(existing, trusted)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.ExistingRequestRejected);
                    _host.Runtime.RebindNormalCloseLease(existing.OriginalC2, existing.Request.RetirementId, trusted);
                    if (existing.ReceiptReady) receipt = Copy(existing.Receipt);
                    ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.RequestAcceptedExisting);
                    return true;
                }
                if (_confirmed.TryGetValue(packet.PlacementId, out Confirmed confirmed))
                {
                    if (Same(confirmed.Request, packet) && TryBindCurrent(confirmed, trusted))
                    { receipt = Copy(confirmed.Receipt); confirmedReplay = true; ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.RequestAcceptedConfirmed); return true; }
                }
                if (!_host.TryGetActiveLifecycleBySession(packet.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.ActiveLifecycleAbsent);
                if (!Same(lifecycle, packet)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.ActiveLifecycleTupleMismatch);
                if (_byPlacement.Count >= _maximumObligations) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.CapacityBlocked);
                if (_host.GatherPermits == null || _host.GatherPermits.ActiveCountForPlacement(packet.PlacementId) != 0) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.GatherBlocked);
                var obligation = new Obligation { Request = Copy(packet), Receipt = Receipt(packet), Trusted = trusted };
                if (_host.Runtime.HasLifecycleAuthority(packet.PlacementId))
                {
                    if (!TryC2(packet, out obligation.OriginalC2)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.PacketInvalid);
                    if (!_host.Runtime.TryGetCurrentSourceRetirementLifecycle(
                            obligation.OriginalC2, packet.RetirementId, packet.RetirementReason,
                            packet.FinalEventSequence, ZoneLifecycleAuthorityPhase.LifecycleIntent,
                            out obligation.Recovery)) return false;
                    obligation.LifecycleStage = LifecycleStage.LifecycleRecordedDeferred;
                    _byPlacement.Add(packet.PlacementId, obligation);
                    TryStartAttachedPersist(obligation, ZoneLifecycleAuthorityPhase.LifecycleIntent,
                        ZoneLifecycleAuthorityPhase.LifecycleRecorded, LifecycleStage.LifecycleRecordedPending);
                }
                else
                {
                    if (!_host.Runtime.TryReserveSourceRetirement(packet.PlacementId, packet.FinalEventSequence, out ZonePlacementSourceRetireTicket ticket)) return false;
                    obligation.LifecycleStage = LifecycleStage.Legacy;
                    _byPlacement.Add(packet.PlacementId, obligation);
                    if (!_host.Runtime.TryCommitSourceRetirement(ticket, completion => OnRetirementCompletion(obligation, completion))) { _byPlacement.Remove(packet.PlacementId); return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.PersistRejected); }
                }
                RemoveConfirmedPlacement(packet.PlacementId);
                ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.RequestAcceptedNew);
                return true;
            }
        }

        internal bool TryConfirm(ZoneSourceRetireConfirm2Packet confirm, ZoneOutboxTrustedConnectionContext trusted)
        {
            if (!ZoneSourceRetirePacketValidation.IsValid(confirm) || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            if (confirm.RetirementReason == "Close") return TryApplyNormalRetirement(confirm, trusted, out _);
            lock (_gate)
            {
                if (_disposed) return false;
                if (_byPlacement.TryGetValue(confirm.PlacementId, out Obligation obligation))
                {
                    if (!obligation.ReceiptReady || !Same(obligation.Receipt, confirm) || !IsExactCurrent(obligation, trusted)) return false;
                    if (obligation.LifecycleStage != LifecycleStage.Legacy)
                    {
                        if (obligation.LifecycleStage == LifecycleStage.ReceiptReadyDurable)
                        {
                            obligation.ConfirmRequested = true; obligation.ConfirmTrusted = trusted;
                            obligation.LifecycleStage = LifecycleStage.ConfirmedDeferred;
                            TryStartDetachedPersist(obligation, ZoneLifecycleAuthorityPhase.ReceiptReady,
                                ZoneLifecycleAuthorityPhase.Confirmed, LifecycleStage.ConfirmedPending);
                            return false;
                        }
                        if (obligation.LifecycleStage != LifecycleStage.ConfirmedDurable) return false;
                        if (obligation.Recovery) return false;
                    }
                    _byPlacement.Remove(confirm.PlacementId); RememberConfirmed(obligation); DisposeMetadata(obligation); return true;
                }
                // A confirmed exact duplicate may have recreated only Connector retry state.  An
                // idempotent re-Confirm retires that transport state without changing cache order.
                return _confirmed.TryGetValue(confirm.PlacementId, out Confirmed confirmed) &&
                    Same(confirmed.Receipt, confirm) && TryBindCurrent(confirmed, trusted);
            }
        }

        internal bool TryApplyNormalRetirement(ZoneSourceRetireConfirm2Packet confirm, ZoneOutboxTrustedConnectionContext trusted, out ZoneNormalRetirementApplied2Packet applied)
        {
            applied = null;
            if (!ZoneSourceRetirePacketValidation.IsValid(confirm) || confirm.RetirementReason != "Close" || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            lock (_gate)
            {
                if (_disposed || !_byPlacement.TryGetValue(confirm.PlacementId, out Obligation obligation) ||
                    !obligation.ReceiptReady || !Same(obligation.Receipt, confirm) || !IsExactCurrent(obligation, trusted)) return false;
                if (obligation.LifecycleStage != LifecycleStage.Legacy)
                {
                    if (obligation.LifecycleStage == LifecycleStage.ReceiptReadyDurable)
                    {
                        obligation.ConfirmRequested = true; obligation.ConfirmTrusted = trusted;
                        obligation.LifecycleStage = LifecycleStage.ConfirmedDeferred;
                        TryStartDetachedPersist(obligation, ZoneLifecycleAuthorityPhase.ReceiptReady,
                            ZoneLifecycleAuthorityPhase.Confirmed, LifecycleStage.ConfirmedPending);
                        return false;
                    }
                    if (obligation.LifecycleStage != LifecycleStage.ConfirmedDurable) return false;
                    if (obligation.Recovery) return false;
                }
                if (obligation.NormalApplied == null)
                {
                    obligation.NormalApplied = Applied(confirm);
                    obligation.NormalAppliedTrusted = trusted;
                    DisposeMetadata(obligation);
                }
                else if (!ReferenceEquals(obligation.NormalAppliedTrusted, trusted)) return false;
                applied = Copy(obligation.NormalApplied);
                return true;
            }
        }

        internal bool IsCurrentNormalRetirementAppliedConfirm(ZoneSourceRetireConfirm2Packet confirm, ZoneOutboxTrustedConnectionContext trusted)
        {
            if (!ZoneSourceRetirePacketValidation.IsValid(confirm) || confirm.RetirementReason != "Close" || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            lock (_gate) return !_disposed && _byPlacement.TryGetValue(confirm.PlacementId, out Obligation obligation) &&
                obligation.NormalApplied != null && ReferenceEquals(obligation.NormalAppliedTrusted, trusted) && Same(obligation.Receipt, confirm);
        }

        internal bool TryAuthorizeNormalRetirementApplied(ZoneNormalRetirementApplied2Packet packet, ZoneOutboxTrustedConnectionContext trusted)
        {
            if (!ZoneSourceRetirePacketValidation.IsValid(packet) || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            lock (_gate) return !_disposed && _byPlacement.TryGetValue(packet.PlacementId, out Obligation obligation) &&
                obligation.NormalApplied != null && ReferenceEquals(obligation.NormalAppliedTrusted, trusted) && Same(obligation.NormalApplied, packet);
        }

        internal bool TryRebindNormalRetirementApplied(string placementId, ZoneOutboxTrustedConnectionContext trusted, out bool bindingChanged)
        {
            bindingChanged = false;
            if (string.IsNullOrEmpty(placementId) || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            lock (_gate)
            {
                if (_disposed || !_byPlacement.TryGetValue(placementId, out Obligation obligation) || obligation.NormalApplied == null) return false;
                if (ReferenceEquals(obligation.NormalAppliedTrusted, trusted)) return true;
                if (obligation.NormalAppliedTrusted != null && obligation.NormalAppliedTrusted.IsCurrentAuthenticated()) return false;
                obligation.NormalAppliedTrusted = trusted;
                bindingChanged = true;
                return true;
            }
        }

        internal bool CompleteNormalRetirementAppliedReceipt(ZoneNormalRetirementAppliedReceipt2Packet receipt, ZoneOutboxTrustedConnectionContext trusted)
        {
            if (!ZoneSourceRetirePacketValidation.IsValid(receipt) || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            lock (_gate)
            {
                if (_disposed || !_byPlacement.TryGetValue(receipt.PlacementId, out Obligation obligation) || obligation.NormalApplied == null ||
                    !ReferenceEquals(obligation.NormalAppliedTrusted, trusted) || !Same(obligation.NormalApplied, receipt)) return false;
                _byPlacement.Remove(receipt.PlacementId);
                DisposeMetadata(obligation);
                return true;
            }
        }

        /// <summary>Host drain retries only post-physical exact cleanup; it never starts a second close.</summary>
        internal void DrainMainLoop()
        {
            lock (_gate)
            {
                if (_disposed) return;
                foreach (Obligation obligation in _byPlacement.Values)
                {
                    if (!IsExactCurrent(obligation, obligation.Trusted)) continue;
                    AdvanceLifecycle(obligation);
                    FinalizePhysicalRetirement(obligation);
                }
            }
        }

        /// <summary>
        /// Claims, but does not settle, one local leave.  Receipt readiness is committed only by the
        /// matching Complete call; Abort puts the same obligation back at the bounded queue tail.
        /// </summary>
        internal bool TryClaimLocalRetirement(out ZoneSourceRetireLocalLeaveClaim claim)
        {
            lock (_gate)
            {
                claim = null;
                while (_readyForLeave.Count != 0)
                {
                    Obligation obligation = _readyForLeave.Dequeue();
                    if (obligation == null) continue;
                    bool initialLeave = !obligation.LocalLeaveComplete;
                    bool receiptDelivery = obligation.LocalLeaveComplete && obligation.LifecycleStage == LifecycleStage.ReceiptReadyDurable && !obligation.ReceiptReady;
                    if (_disposed || (!initialLeave && !receiptDelivery) || !obligation.CleanupComplete || obligation.LeaveClaim != null ||
                        !_byPlacement.TryGetValue(obligation.Request.PlacementId, out Obligation current) || !ReferenceEquals(current, obligation)) continue;
                    if (!IsExactCurrent(obligation, obligation.Trusted))
                    {
                        _readyForLeave.Enqueue(obligation);
                        return false;
                    }
                    ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.LeaveClaimIssued);
                    claim = new ZoneSourceRetireLocalLeaveClaim(Copy(obligation.Request), initialLeave);
                    obligation.LeaveClaim = claim; obligation.ReceiptDeliveryQueued = false;
                    return true;
                }
                return false;
            }
        }

        /// <summary>Only the connector's existing player/session leave makes the stable receipt deliverable.</summary>
        internal bool TryCompleteLocalRetirement(ZoneSourceRetireLocalLeaveClaim claim, out ZoneSourceRetireReceipt2Packet receipt)
        {
            receipt = null;
            if (claim == null || claim.Request == null) return false;
            lock (_gate)
            {
                if (_disposed || !_byPlacement.TryGetValue(claim.Request.PlacementId, out Obligation obligation) || !Same(obligation.Request, claim.Request) || !obligation.CleanupComplete || obligation.ReceiptReady || !ReferenceEquals(obligation.LeaveClaim, claim)) return false;
                if (obligation.LifecycleStage == LifecycleStage.Legacy)
                {
                    obligation.LocalLeaveComplete = true; obligation.ReceiptReady = true; receipt = Copy(obligation.Receipt); ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.ReceiptReady); return true;
                }
                if (claim.RequiresLocalLeave != !obligation.LocalLeaveComplete) return false;
                if (claim.RequiresLocalLeave)
                {
                    obligation.LocalLeaveComplete = true; obligation.LeaveClaim = null;
                    obligation.LifecycleStage = LifecycleStage.ReceiptReadyDeferred;
                    return false;
                }
                if (obligation.LifecycleStage != LifecycleStage.ReceiptReadyDurable) return false;
                obligation.ReceiptReady = true; receipt = Copy(obligation.Receipt); ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.ReceiptReady); return true;
            }
        }
        internal bool TryAbortLocalRetirement(ZoneSourceRetireLocalLeaveClaim claim)
        {
            if (claim == null || claim.Request == null) return false;
            lock (_gate)
            {
                if (_disposed || !_byPlacement.TryGetValue(claim.Request.PlacementId, out Obligation obligation) || !Same(obligation.Request, claim.Request) || !obligation.CleanupComplete || !ReferenceEquals(obligation.LeaveClaim, claim) || obligation.ReceiptReady) return false;
                obligation.LeaveClaim = null; _readyForLeave.Enqueue(obligation); return true;
            }
        }

        internal bool CopyDiagnosticStages(int[] counts)
        {
            lock (_gate)
            {
                if (_disposed || counts == null || counts.Length != ZoneSourceRetirementDiagnostics.StageCount) return false;
                Array.Clear(counts, 0, counts.Length);
                foreach (Obligation obligation in _byPlacement.Values) counts[(int)obligation.LifecycleStage]++;
                return true;
            }
        }

        internal int ObligationCountForTests { get { lock (_gate) return _byPlacement.Count; } }
        internal int ConfirmedCountForTests { get { lock (_gate) return _confirmed.Count; } }
        internal int PendingLocalLeaveCountForTests { get { lock (_gate) return _readyForLeave.Count; } }
        internal bool IsConfirmedReceipt(ZoneSourceRetireConfirm2Packet confirm)
        {
            if (confirm == null) return false;
            lock (_gate) return !_disposed && _confirmed.TryGetValue(confirm.PlacementId, out Confirmed confirmed) && Same(confirmed.Receipt, confirm);
        }
        internal bool HasPendingLocalRetirementForSession(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return false;
            lock (_gate)
            {
                if (_disposed) return false;
                foreach (Obligation obligation in _byPlacement.Values)
                    if (!obligation.ReceiptReady && obligation.Request.SessionId == sessionId) return true;
                return false;
            }
        }

        /// <summary>Read-only routing proof for a Close already owned by this 6A ledger.</summary>
        internal bool IsKnownExactRequest(ZoneSourceRetire2Packet packet)
        {
            if (!ZoneSourceRetirePacketValidation.IsValid(packet)) return false;
            lock (_gate)
            {
                if (_disposed) return false;
                return _byPlacement.TryGetValue(packet.PlacementId, out Obligation active) && Same(active.Request, packet) ||
                    _confirmed.TryGetValue(packet.PlacementId, out Confirmed confirmed) && Same(confirmed.Request, packet);
            }
        }

        private void OnRetirementCompletion(Obligation obligation, ZonePlacementOutboxCompletion completion)
        {
            ZoneLifecycleMetadataRetirementOwnership ownership = completion?.TakeLifecycleRetirementOwnership();
            lock (_gate)
            {
                if (_disposed || obligation == null || !_byPlacement.TryGetValue(obligation.Request.PlacementId, out Obligation current) || !ReferenceEquals(current, obligation))
                { ownership?.Dispose(); return; }
                if (completion == null || completion.Kind != ZonePlacementOutboxCompletionKind.SourceRetired || completion.Error != null)
                {
                    ownership?.Dispose();
                    if (obligation.LifecycleStage != LifecycleStage.Legacy)
                        obligation.LifecycleStage = LifecycleStage.RecoveryRequired;
                    return;
                }
                if (obligation.LifecycleStage != LifecycleStage.Legacy)
                {
                    if (ownership == null || obligation.MetadataOwnership != null) { ownership?.Dispose(); obligation.LifecycleStage = LifecycleStage.RecoveryRequired; return; }
                    obligation.MetadataOwnership = ownership; obligation.LifecycleStage = LifecycleStage.PhysicalDurable;
                }
                else ownership?.Dispose();
                obligation.PhysicallyRetired = true;
                ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.PhysicalCompleted);
            }
        }

        private void OnLifecyclePersisted(Obligation obligation, ZoneLifecycleAuthorityPhase target,
            ZonePlacementOutboxCompletion completion)
        {
            lock (_gate)
            {
                if (_disposed || obligation == null || !_byPlacement.TryGetValue(obligation.Request.PlacementId, out Obligation current) ||
                    !ReferenceEquals(current, obligation) || completion == null) return;
                obligation.PersistCompletion = target;
                obligation.PersistSucceeded = completion.Kind == ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted &&
                    completion.Error == null;
                if (!obligation.PersistSucceeded) ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.PersistRejected);
            }
        }

        private void AdvanceLifecycle(Obligation obligation)
        {
            if (obligation == null || obligation.LifecycleStage is LifecycleStage.Legacy or LifecycleStage.RecoveryRequired) return;
            if (obligation.LifecycleStage == LifecycleStage.LifecycleRecordedPending)
            {
                ResolveAttachedPersist(obligation, ZoneLifecycleAuthorityPhase.LifecycleRecorded,
                    LifecycleStage.LifecycleRecordedDurable);
            }
            if (obligation.LifecycleStage == LifecycleStage.LifecycleRecordedDeferred)
                TryStartAttachedPersist(obligation, ZoneLifecycleAuthorityPhase.LifecycleIntent,
                    ZoneLifecycleAuthorityPhase.LifecycleRecorded, LifecycleStage.LifecycleRecordedPending);
            if (obligation.LifecycleStage == LifecycleStage.LifecycleRecordedDurable)
                obligation.LifecycleStage = LifecycleStage.RetirementAcceptedDeferred;
            if (obligation.LifecycleStage == LifecycleStage.RetirementAcceptedPending)
            {
                ResolveAttachedPersist(obligation, ZoneLifecycleAuthorityPhase.RetirementAccepted,
                    LifecycleStage.RetirementAcceptedDurable);
            }
            if (obligation.LifecycleStage == LifecycleStage.RetirementAcceptedDeferred)
                TryStartAttachedPersist(obligation, ZoneLifecycleAuthorityPhase.LifecycleRecorded,
                    ZoneLifecycleAuthorityPhase.RetirementAccepted, LifecycleStage.RetirementAcceptedPending);
            if (obligation.LifecycleStage == LifecycleStage.RetirementAcceptedDurable)
            {
                if (_host.Runtime.TryReserveSourceRetirement(obligation.Request.PlacementId,
                        obligation.Request.FinalEventSequence, out ZonePlacementSourceRetireTicket ticket) &&
                    _host.Runtime.TryCommitLifecycleSourceRetirement(ticket,
                        completion => OnRetirementCompletion(obligation, completion)))
                    obligation.LifecycleStage = LifecycleStage.PhysicalPending;
            }
            if (obligation.LifecycleStage == LifecycleStage.ReceiptReadyPending)
            {
                ResolveDetachedPersist(obligation, ZoneLifecycleAuthorityPhase.ReceiptReady,
                    LifecycleStage.ReceiptReadyDurable);
            }
            if (obligation.LifecycleStage == LifecycleStage.ReceiptReadyDeferred)
                TryStartDetachedPersist(obligation, ZoneLifecycleAuthorityPhase.RetirementAccepted,
                    ZoneLifecycleAuthorityPhase.ReceiptReady, LifecycleStage.ReceiptReadyPending);
            if (obligation.LifecycleStage == LifecycleStage.ReceiptReadyDurable && obligation.LocalLeaveComplete &&
                !obligation.ReceiptReady && !obligation.ReceiptDeliveryQueued && obligation.LeaveClaim == null)
            {
                obligation.ReceiptDeliveryQueued = true; _readyForLeave.Enqueue(obligation);
            }
            if (obligation.LifecycleStage == LifecycleStage.ConfirmedPending)
            {
                ResolveDetachedPersist(obligation, ZoneLifecycleAuthorityPhase.Confirmed,
                    LifecycleStage.ConfirmedDurable);
            }
            if (obligation.LifecycleStage == LifecycleStage.ConfirmedDeferred && obligation.ConfirmRequested &&
                IsExactCurrent(obligation, obligation.ConfirmTrusted))
                TryStartDetachedPersist(obligation, ZoneLifecycleAuthorityPhase.ReceiptReady,
                    ZoneLifecycleAuthorityPhase.Confirmed, LifecycleStage.ConfirmedPending);
        }

        private void ResolveAttachedPersist(Obligation obligation, ZoneLifecycleAuthorityPhase target,
            LifecycleStage durable)
        {
            if (obligation.PersistCompletion != target) return;
            bool succeeded = obligation.PersistSucceeded;
            obligation.PersistCompletion = null; obligation.PersistSucceeded = false;
            if (succeeded && _host.Runtime.IsCurrentSourceRetirementLifecycle(obligation.OriginalC2, obligation.Request.RetirementId,
                    obligation.Request.RetirementReason, obligation.Request.FinalEventSequence, target))
            { obligation.LifecycleStage = durable; return; }
            obligation.LifecycleStage = LifecycleStage.RecoveryRequired;
        }

        private void ResolveDetachedPersist(Obligation obligation, ZoneLifecycleAuthorityPhase target,
            LifecycleStage durable)
        {
            if (obligation.PersistCompletion != target) return;
            bool succeeded = obligation.PersistSucceeded;
            obligation.PersistCompletion = null; obligation.PersistSucceeded = false;
            ZoneLifecycleRetirementReceipt receipt = LifecycleReceipt(obligation);
            if (succeeded && _host.Runtime.IsCurrentRetiredLifecycleAuthority(obligation.MetadataOwnership, obligation.OriginalC2,
                    obligation.Request.RetirementId, obligation.Request.RetirementReason,
                    obligation.Request.FinalEventSequence, receipt, target))
            { obligation.LifecycleStage = durable; return; }
            obligation.LifecycleStage = LifecycleStage.RecoveryRequired;
        }

        private void TryStartAttachedPersist(Obligation obligation, ZoneLifecycleAuthorityPhase previous,
            ZoneLifecycleAuthorityPhase target, LifecycleStage pending)
        {
            obligation.PersistCompletion = null; obligation.PersistSucceeded = false;
            if (_host.Runtime.TryAdvanceSourceRetirementLifecycle(obligation.OriginalC2,
                obligation.Request.RetirementId, obligation.Request.RetirementReason,
                obligation.Request.FinalEventSequence, previous, target,
                completion => OnLifecyclePersisted(obligation, target, completion))) obligation.LifecycleStage = pending;
        }

        private void TryStartDetachedPersist(Obligation obligation, ZoneLifecycleAuthorityPhase previous,
            ZoneLifecycleAuthorityPhase target, LifecycleStage pending)
        {
            ZoneLifecycleRetirementReceipt receipt = LifecycleReceipt(obligation);
            obligation.PersistCompletion = null; obligation.PersistSucceeded = false;
            if (_host.Runtime.TryPersistRetiredLifecycleAuthority(obligation.MetadataOwnership,
                obligation.OriginalC2, obligation.Request.RetirementId, obligation.Request.RetirementReason,
                obligation.Request.FinalEventSequence, receipt, previous, target,
                completion => OnLifecyclePersisted(obligation, target, completion))) obligation.LifecycleStage = pending;
        }

        private void FinalizePhysicalRetirement(Obligation obligation)
        {
            if (obligation == null || !obligation.PhysicallyRetired || obligation.CleanupComplete) return;
            if (!obligation.PermitsRetired)
            {
                bool retired;
                try { retired = RetirePermitsForTests?.Invoke(obligation.Request) ?? (_host.GatherPermits != null && _host.GatherPermits.TryRetirePlacement(obligation.Request)); }
                catch { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.CleanupBlocked); return; }
                if (!retired) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.CleanupBlocked); return; }
                obligation.PermitsRetired = true;
            }
            if (!IsExactCurrent(obligation, obligation.Trusted)) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.CurrentAuthorityLost); return; }
            // Sender state is derived from the active lifecycle at the end of every host drain.
            // Remove or revalidate it only after permit cleanup is stable, immediately before the
            // lifecycle index is returned.
            if (!obligation.SenderRetired)
            {
                bool retired;
                try { retired = RetireSenderForTests?.Invoke(obligation.Request) ?? _host.RetireSourceSender(obligation.Request); }
                catch { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.CleanupBlocked); return; }
                if (!retired) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.CleanupBlocked); return; }
                obligation.SenderRetired = true;
            }
            if (!IsExactCurrent(obligation, obligation.Trusted)) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.CurrentAuthorityLost); return; }
            // The lifecycle is the admission index.  It stays occupied until every foreign
            // sender/permit tombstone has acknowledged the exact frozen tuple.
            if (!obligation.LifecycleRetired)
            {
                bool retired;
                try { retired = _host.Lifecycle.TryRetireActive(obligation.Request); }
                catch { obligation.SenderRetired = false; ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.CleanupBlocked); return; }
                if (!retired) { obligation.SenderRetired = false; ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.CleanupBlocked); return; }
                obligation.LifecycleRetired = true;
            }
            obligation.CleanupComplete = true;
            if (!obligation.LeaveQueued) { obligation.LeaveQueued = true; _readyForLeave.Enqueue(obligation); }
        }

        private void RememberConfirmed(Obligation obligation)
        {
            string placementId = obligation.Request.PlacementId;
            if (_confirmed.ContainsKey(placementId)) return;
            while (_confirmed.Count >= _maximumObligations && _confirmedOrder.Count != 0) _confirmed.Remove(_confirmedOrder.Dequeue());
            _confirmed.Add(placementId, new Confirmed
            {
                Request = Copy(obligation.Request), Receipt = Copy(obligation.Receipt), Trusted = obligation.Trusted
            });
            _confirmedOrder.Enqueue(placementId);
        }
        private void RemoveConfirmedPlacement(string placementId)
        {
            if (!_confirmed.Remove(placementId)) return;
            int count = _confirmedOrder.Count;
            for (int i = 0; i < count; i++) { string value = _confirmedOrder.Dequeue(); if (value != placementId) _confirmedOrder.Enqueue(value); }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return; _disposed = true;
                foreach (Obligation obligation in _byPlacement.Values) DisposeMetadata(obligation);
                _byPlacement.Clear(); _readyForLeave.Clear(); _confirmed.Clear(); _confirmedOrder.Clear();
            }
        }

        private static bool TryBindCurrent(Obligation obligation, ZoneOutboxTrustedConnectionContext trusted)
        {
            if (obligation == null || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            if (ReferenceEquals(obligation.Trusted, trusted)) return true;
            if (obligation.Trusted != null && obligation.Trusted.IsCurrentAuthenticated()) return false;
            obligation.Trusted = trusted;
            if (obligation.ConfirmRequested) obligation.ConfirmTrusted = trusted;
            return true;
        }
        private static bool TryBindCurrent(Confirmed confirmed, ZoneOutboxTrustedConnectionContext trusted)
        {
            if (confirmed == null || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            if (ReferenceEquals(confirmed.Trusted, trusted)) return true;
            if (confirmed.Trusted != null && confirmed.Trusted.IsCurrentAuthenticated()) return false;
            confirmed.Trusted = trusted;
            return true;
        }
        private static bool IsExactCurrent(Obligation obligation, ZoneOutboxTrustedConnectionContext trusted) =>
            obligation != null && trusted != null && ReferenceEquals(obligation.Trusted, trusted) && trusted.IsCurrentAuthenticated();
        private static void DisposeMetadata(Obligation obligation)
        {
            ZoneLifecycleMetadataRetirementOwnership ownership = obligation?.MetadataOwnership;
            if (ownership == null) return;
            obligation.MetadataOwnership = null;
            try { ownership.Dispose(); } catch { }
        }
        private static ZoneLifecycleRetirementReceipt LifecycleReceipt(Obligation obligation) =>
            new ZoneLifecycleRetirementReceipt(obligation.Request.RetirementId,
                obligation.Request.RetirementReason, obligation.Request.FinalEventSequence,
                obligation.Receipt.ReceiptId);
        private static bool TryC2(ZoneSourceRetire2Packet p, out ZoneLifecycleFullC2 value)
        {
            try
            {
                value = new ZoneLifecycleFullC2(p.ProtocolVersion, p.SessionId, p.UserId, p.AuthSessionId,
                    p.SessionEpoch, p.ConsumerEpoch, p.ConsumerClaimId, p.GatewayInstanceId,
                    p.RoutingOwnerFencingToken, p.PlacementId, p.ZoneId, p.ZoneName, p.ZoneGeneration,
                    p.AdmissionAttemptId, p.AdmissionPurpose, p.TransferId);
                return true;
            }
            catch { value = null; return false; }
        }

        private static ZoneSourceRetireReceipt2Packet Receipt(ZoneSourceRetire2Packet p) => new ZoneSourceRetireReceipt2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, ReceiptId=Guid.NewGuid().ToString("D") };
        private static ZoneNormalRetirementApplied2Packet Applied(ZoneSourceRetireConfirm2Packet p) => new ZoneNormalRetirementApplied2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, SourceRetireReceiptId=p.ReceiptId, AppliedId=Guid.NewGuid().ToString("D") };
        private static ZoneSourceRetire2Packet Copy(ZoneSourceRetire2Packet p) => new ZoneSourceRetire2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence };
        private static ZoneSourceRetireReceipt2Packet Copy(ZoneSourceRetireReceipt2Packet p) => new ZoneSourceRetireReceipt2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, ReceiptId=p.ReceiptId };
        private static ZoneNormalRetirementApplied2Packet Copy(ZoneNormalRetirementApplied2Packet p) => new ZoneNormalRetirementApplied2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, SourceRetireReceiptId=p.SourceRetireReceiptId, AppliedId=p.AppliedId };
        private static bool Same(ZoneOutboxLifecycleSnapshot value, ZoneSourceRetire2Packet p) => value != null && value.ProtocolVersion == p.ProtocolVersion && value.SessionId == p.SessionId && value.UserId == p.UserId && value.AuthSessionId == p.AuthSessionId && value.SessionEpoch == p.SessionEpoch && value.ConsumerEpoch == p.ConsumerEpoch && value.ConsumerClaimId == p.ConsumerClaimId && value.GatewayInstanceId == p.GatewayInstanceId && value.RoutingOwnerFencingToken == p.RoutingOwnerFencingToken && value.PlacementId == p.PlacementId && value.ZoneId == p.ZoneId && value.ZoneName == p.ZoneName && value.ZoneGeneration == p.ZoneGeneration && value.AdmissionAttemptId == p.AdmissionAttemptId && value.AdmissionPurpose == p.AdmissionPurpose && value.TransferId == p.TransferId;
        private static bool Same(ZoneSourceRetire2Packet a, ZoneSourceRetire2Packet b) => a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId && a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch && a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId && a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration && a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId && a.RetirementId == b.RetirementId && a.RetirementReason == b.RetirementReason && a.FinalEventSequence == b.FinalEventSequence;
        private static bool Same(ZoneSourceRetireReceipt2Packet receipt, ZoneSourceRetireConfirm2Packet confirm) => receipt.ProtocolVersion == confirm.ProtocolVersion && receipt.SessionId == confirm.SessionId && receipt.UserId == confirm.UserId && receipt.AuthSessionId == confirm.AuthSessionId && receipt.SessionEpoch == confirm.SessionEpoch && receipt.ConsumerEpoch == confirm.ConsumerEpoch && receipt.ConsumerClaimId == confirm.ConsumerClaimId && receipt.GatewayInstanceId == confirm.GatewayInstanceId && receipt.RoutingOwnerFencingToken == confirm.RoutingOwnerFencingToken && receipt.PlacementId == confirm.PlacementId && receipt.ZoneId == confirm.ZoneId && receipt.ZoneName == confirm.ZoneName && receipt.ZoneGeneration == confirm.ZoneGeneration && receipt.AdmissionAttemptId == confirm.AdmissionAttemptId && receipt.AdmissionPurpose == confirm.AdmissionPurpose && receipt.TransferId == confirm.TransferId && receipt.RetirementId == confirm.RetirementId && receipt.RetirementReason == confirm.RetirementReason && receipt.FinalEventSequence == confirm.FinalEventSequence && receipt.ReceiptId == confirm.ReceiptId;
        private static bool Same(ZoneNormalRetirementApplied2Packet a, ZoneNormalRetirementApplied2Packet b) => a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId && a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch && a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId && a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration && a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId && a.RetirementId == b.RetirementId && a.RetirementReason == b.RetirementReason && a.FinalEventSequence == b.FinalEventSequence && a.SourceRetireReceiptId == b.SourceRetireReceiptId && a.AppliedId == b.AppliedId;
        private static bool Same(ZoneNormalRetirementApplied2Packet a, ZoneNormalRetirementAppliedReceipt2Packet b) => a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId && a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch && a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId && a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration && a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId && a.RetirementId == b.RetirementId && a.RetirementReason == b.RetirementReason && a.FinalEventSequence == b.FinalEventSequence && a.SourceRetireReceiptId == b.SourceRetireReceiptId && a.AppliedId == b.AppliedId;
    }
}
