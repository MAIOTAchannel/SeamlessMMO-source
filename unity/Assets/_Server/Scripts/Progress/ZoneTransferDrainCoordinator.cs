using System;
using System.Collections.Generic;
using Seamless.ZoneTransfer;

namespace Seamless.ZoneProgress
{
    internal sealed class ZoneTransferDrainCoordinator : IDisposable
    {
        private enum Phase { DrainIntentDeferred, DrainIntentPending, DrainIntentDurable, RuntimeFenced, DrainingPending, DrainingDurable, DrainReadyPending, DrainReadyDurable, LifecycleIntentPending, LifecycleIntentDurable, Ready, RecoveryRequired }
        private sealed class Entry
        {
            internal ZoneTransferOrchestrationIdentity Identity; internal ZoneLifecycleFullC2 OriginalC2;
            internal ZoneLifecycleSignedHandoff SignedHandoff; internal ZoneOutboxTrustedConnectionContext Trusted;
            internal string RetirementId, HandoffPayloadBase64, HandoffMac; internal ZoneTransferSkillHandoffPayload Handoff;
            internal Phase State; internal Phase? DurableCompletion; internal bool SealRequested, ResultQueued;
            internal long FinalEventSequence; internal ZoneTransferDrainReady2Packet Ready;
            internal ZoneTransferDrainAbortAck2Packet AbortAck; internal ZoneTransferRetirementApplied2Packet Applied;
        }

        private readonly object _gate = new object(); private readonly ZoneOutboxRuntimeHost _host; private readonly byte[] _key;
        private readonly int _maximumEntries; private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly Queue<object> _results = new(); private bool _disposed;

        internal ZoneTransferDrainCoordinator(ZoneOutboxRuntimeHost host, byte[] key, int maximumEntries)
        { if (host == null || key == null || key.Length != 32 || maximumEntries <= 0) throw new ArgumentException("Transfer drain configuration is incomplete."); _host = host; _key = (byte[])key.Clone(); _maximumEntries = maximumEntries; host.AttachTransferDrain(this); }
        internal int Count { get { lock (_gate) return _entries.Count; } }

        internal bool TryBegin(ZoneTransferDrainBegin2Packet packet, ZoneOutboxTrustedConnectionContext trusted)
        {
            if (trusted == null || !trusted.IsCurrentAuthenticated() || !ZoneTransferOrchestrationCanonical.TryReadDrainBeginEvidence(packet, _key, out ZoneTransferOrchestrationIdentity identity, out ZoneTransferSkillHandoffPayload handoff)) return false;
            ZoneLifecycleFullC2 original; ZoneLifecycleSignedHandoff signed;
            try { original = ZoneLifecycleAuthorityAdapters.FromTuple(identity.Source); signed = new ZoneLifecycleSignedHandoff(handoff.CanonicalBytes(), packet.HandoffMac); }
            catch (ArgumentException) { return false; }
            if (!signed.Source.Equals(original) || signed.TransferId != identity.TransferId || signed.HandoffId != identity.HandoffId || signed.PayloadHash != identity.HandoffPayloadHash) return false;
            lock (_gate)
            {
                if (_disposed || !_host.TryGetActiveLifecycleBySession(identity.Source.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle) || !Same(lifecycle, identity.Source)) return false;
                if (_entries.TryGetValue(identity.TransferId, out Entry old))
                {
                    if (!SameBegin(old, identity, packet, handoff) || !Rebind(old, trusted)) return false;
                    QueueRetainedResult(old); return true;
                }
                if (_entries.Count >= _maximumEntries) return false;
                var entry = new Entry { Identity = identity.Copy(), OriginalC2 = original, SignedHandoff = signed.Copy(), Trusted = trusted, RetirementId = packet.RetirementId, HandoffPayloadBase64 = packet.HandoffPayloadBase64, HandoffMac = packet.HandoffMac, Handoff = handoff.Copy() };
                ZoneNormalCloseStartResult start = _host.Runtime.TryStartTransferDrain(entry.OriginalC2, entry.RetirementId, entry.SignedHandoff, c => OnPersisted(entry, Phase.DrainIntentDurable, c));
                if (start == ZoneNormalCloseStartResult.Rejected) return false;
                entry.State = start == ZoneNormalCloseStartResult.Deferred ? Phase.DrainIntentDeferred : Phase.DrainIntentPending;
                _entries.Add(identity.TransferId, entry); return true;
            }
        }

        internal bool TryAbort(ZoneTransferDrainAbort2Packet packet, ZoneOutboxTrustedConnectionContext trusted, out ZoneTransferDrainAbortAck2Packet acknowledgement)
        {
            acknowledgement = null;
            if (trusted == null || !trusted.IsCurrentAuthenticated() || !ZoneTransferOrchestrationCanonical.Verify(packet, _key) || !ZoneTransferOrchestrationCanonical.TryReadIdentity(packet, out ZoneTransferOrchestrationIdentity identity)) return false;
            lock (_gate)
            {
                if (_disposed || !_entries.TryGetValue(identity.TransferId, out Entry entry) || !entry.Identity.Equals(identity) || !Rebind(entry, trusted)) return false;
                if (entry.AbortAck != null) { acknowledgement = Copy(entry.AbortAck); QueueRetainedResult(entry); return true; }
                if (entry.State != Phase.DrainIntentDeferred || !_host.Runtime.CanAbortTransferDrainBeforePersistence(entry.OriginalC2)) return false;
                var ack = new ZoneTransferDrainAbortAck2Packet { Outcome = "Aborted", AbortReceiptId = Guid.NewGuid().ToString("D") };
                ZoneTransferOrchestrationCanonical.Populate(ack, entry.Identity); ack.Mac = ZoneTransferOrchestrationCanonical.Sign(ack, _key);
                entry.AbortAck = Copy(ack); acknowledgement = Copy(ack); QueueRetainedResult(entry); return true;
            }
        }

        internal void DrainMainLoop()
        {
            lock (_gate)
            {
                if (_disposed) return;
                foreach (Entry entry in _entries.Values)
                {
                    if (entry.AbortAck != null || entry.State == Phase.RecoveryRequired || !IsCurrent(entry)) continue;
                    if (entry.DurableCompletion.HasValue)
                    {
                        Phase durable = entry.DurableCompletion.Value;
                        if (!_host.Runtime.IsCurrentTransferDrainLifecycle(entry.OriginalC2, entry.RetirementId, entry.SignedHandoff, AuthorityPhase(durable))) { entry.DurableCompletion = null; entry.State = Phase.RecoveryRequired; continue; }
                        entry.DurableCompletion = null; entry.State = durable;
                    }
                    if (entry.State == Phase.DrainIntentDeferred)
                    {
                        ZoneNormalCloseStartResult start = _host.Runtime.TryStartTransferDrain(entry.OriginalC2, entry.RetirementId, entry.SignedHandoff, c => OnPersisted(entry, Phase.DrainIntentDurable, c));
                        if (start == ZoneNormalCloseStartResult.PersistPending) entry.State = Phase.DrainIntentPending; else if (start == ZoneNormalCloseStartResult.Rejected) entry.State = Phase.RecoveryRequired; continue;
                    }
                    if (entry.State == Phase.DrainIntentDurable) { if (_host.Runtime.TryBeginTransferDrain(entry.OriginalC2, entry.RetirementId, entry.SignedHandoff)) entry.State = Phase.RuntimeFenced; continue; }
                    if (entry.State == Phase.RuntimeFenced)
                    {
                        if (_host.Runtime.TryAdvanceTransferDrainLifecycle(entry.OriginalC2, entry.RetirementId, entry.SignedHandoff, ZoneLifecycleAuthorityPhase.DrainIntent, ZoneLifecycleAuthorityPhase.Draining, c => OnPersisted(entry, Phase.DrainingDurable, c))) entry.State = Phase.DrainingPending;
                        continue;
                    }
                    if (entry.State == Phase.DrainReadyDurable)
                    {
                        if (_host.Runtime.TryAdvanceTransferDrainLifecycle(entry.OriginalC2, entry.RetirementId, entry.SignedHandoff, ZoneLifecycleAuthorityPhase.DrainReady, ZoneLifecycleAuthorityPhase.LifecycleIntent, c => OnPersisted(entry, Phase.LifecycleIntentDurable, c))) entry.State = Phase.LifecycleIntentPending;
                        continue;
                    }
                    if (entry.State == Phase.LifecycleIntentDurable)
                    {
                        if (_host.Runtime.TryGetTransferDrainStatus(entry.OriginalC2, entry.RetirementId, entry.SignedHandoff, out bool outstanding, out bool eligible, out long final) && !outstanding && eligible && final == entry.FinalEventSequence) MarkReady(entry);
                        continue;
                    }
                    if (entry.State != Phase.DrainingDurable) continue;
                    if (!_host.Runtime.TryGetTransferDrainStatus(entry.OriginalC2, entry.RetirementId, entry.SignedHandoff, out bool productionOutstanding, out bool closeEligible, out long finalSequence)) continue;
                    if (!entry.SealRequested && !productionOutstanding) { if (_host.Runtime.RequestSeal(entry.OriginalC2.PlacementId)) entry.SealRequested = true; continue; }
                    if (!entry.SealRequested || !closeEligible || finalSequence < 0) continue;
                    entry.FinalEventSequence = finalSequence;
                    if (_host.Runtime.TryAdvanceTransferDrainLifecycle(entry.OriginalC2, entry.RetirementId, entry.SignedHandoff, ZoneLifecycleAuthorityPhase.Draining, ZoneLifecycleAuthorityPhase.DrainReady, c => OnPersisted(entry, Phase.DrainReadyDurable, c))) entry.State = Phase.DrainReadyPending;
                }
            }
        }

        internal bool TryDequeue(out object packet)
        {
            lock (_gate)
            {
                packet = null;
                while (_results.Count != 0)
                {
                    object candidate = _results.Dequeue();
                    if (candidate is not ZoneTransferOrchestrationPacket control || !ZoneTransferOrchestrationCanonical.TryReadIdentity(control, out ZoneTransferOrchestrationIdentity identity) || !_entries.TryGetValue(identity.TransferId, out Entry entry)) continue;
                    entry.ResultQueued = false;
                    if (!IsCurrent(entry) || !MatchesRetainedResult(entry, candidate)) continue;
                    packet = candidate; return true;
                }
                return false;
            }
        }

        internal bool TryAuthorizeControl(object packet, ZoneOutboxTrustedConnectionContext trusted)
        {
            lock (_gate)
            {
                if (_disposed || packet is not ZoneTransferOrchestrationPacket control || trusted == null || !trusted.IsCurrentAuthenticated() || !ZoneTransferOrchestrationCanonical.TryReadIdentity(control, out ZoneTransferOrchestrationIdentity identity) || !_entries.TryGetValue(identity.TransferId, out Entry entry)) return false;
                return ReferenceEquals(entry.Trusted, trusted) && entry.Identity.Equals(identity) && MatchesRetainedResult(entry, packet);
            }
        }

        internal bool CompleteAbortAck(ZoneTransferDrainAbortAck2Packet packet)
        { lock (_gate) return packet != null && _entries.TryGetValue(packet.TransferId, out Entry entry) && entry.AbortAck != null && Same(entry.AbortAck, packet) && _entries.Remove(packet.TransferId); }
        internal bool AllowsSwitchRetirement(ZoneSourceRetire2Packet packet) => TryResolveSwitchRetirement(packet, out _);
        internal bool TryResolveSwitchRetirement(ZoneSourceRetire2Packet packet, out string transferId)
        { lock (_gate) return TryResolveSwitchRetirementNoLock(packet, out transferId); }

        internal bool TryApplyRetirement(ZoneSourceRetireConfirm2Packet packet, ZoneOutboxTrustedConnectionContext trusted, out ZoneTransferRetirementApplied2Packet applied)
        {
            applied = null; if (packet == null || trusted == null || !trusted.IsCurrentAuthenticated() || !ZoneSourceRetirePacketValidation.IsValid(packet)) return false;
            var request = RetireRequest(packet);
            lock (_gate)
            {
                if (_disposed || !TryResolveSwitchRetirementNoLock(request, out string transferId) || !_entries.TryGetValue(transferId, out Entry entry) || !Rebind(entry, trusted)) return false;
                if (entry.Applied != null)
                { if (entry.Applied.RetirementId != packet.RetirementId || entry.Applied.SourceRetireReceiptId != packet.ReceiptId || entry.Applied.FinalEventSequence != packet.FinalEventSequence) return false; applied = Copy(entry.Applied); return true; }
                var value = new ZoneTransferRetirementApplied2Packet { FinalEventSequence = packet.FinalEventSequence, RetirementId = packet.RetirementId, SourceRetireReceiptId = packet.ReceiptId, AppliedId = Guid.NewGuid().ToString("D") };
                ZoneTransferOrchestrationCanonical.Populate(value, entry.Identity); value.Mac = ZoneTransferOrchestrationCanonical.Sign(value, _key);
                entry.Applied = Copy(value); applied = Copy(value); return true;
            }
        }

        internal bool TryRebindApplied(string transferId, ZoneOutboxTrustedConnectionContext trusted)
        { lock (_gate) return !_disposed && trusted != null && trusted.IsCurrentAuthenticated() && _entries.TryGetValue(transferId, out Entry entry) && entry.Applied != null && Rebind(entry, trusted); }
        internal bool CompleteAppliedReceipt(ZoneTransferRetirementAppliedReceipt2Packet packet, ZoneOutboxTrustedConnectionContext trusted)
        {
            lock (_gate)
            {
                if (_disposed || packet == null || trusted == null || !trusted.IsCurrentAuthenticated() || !ZoneTransferOrchestrationCanonical.Verify(packet, _key) || !ZoneTransferOrchestrationCanonical.TryReadIdentity(packet, out ZoneTransferOrchestrationIdentity identity) || !_entries.TryGetValue(identity.TransferId, out Entry entry) || !ReferenceEquals(entry.Trusted, trusted) || entry.Applied == null || !entry.Identity.Equals(identity) || !Same(entry.Applied, packet)) return false;
                return _entries.Remove(identity.TransferId);
            }
        }
        internal bool Complete(string transferId) { lock (_gate) return _entries.Remove(transferId); }
        public void Dispose() { lock (_gate) { _disposed = true; _entries.Clear(); _results.Clear(); } }

        private void OnPersisted(Entry entry, Phase success, ZonePlacementOutboxCompletion completion)
        {
            lock (_gate)
            {
                if (_disposed || !_entries.TryGetValue(entry.Identity.TransferId, out Entry current) || !ReferenceEquals(current, entry)) return;
                if (completion == null || completion.Kind != ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted || completion.Authority == null || !MatchesAuthority(completion.Authority.Current, entry, AuthorityPhase(success))) { entry.DurableCompletion = null; entry.State = Phase.RecoveryRequired; return; }
                entry.DurableCompletion = success;
            }
        }
        private void MarkReady(Entry entry)
        { var ready = new ZoneTransferDrainReady2Packet { FinalEventSequence = entry.FinalEventSequence }; ZoneTransferOrchestrationCanonical.Populate(ready, entry.Identity); ready.Mac = ZoneTransferOrchestrationCanonical.Sign(ready, _key); entry.State = Phase.Ready; entry.Ready = Copy(ready); QueueRetainedResult(entry); }
        private void QueueRetainedResult(Entry entry)
        { object value = entry.AbortAck != null ? Copy(entry.AbortAck) : entry.Ready != null ? Copy(entry.Ready) : null; if (value == null || entry.ResultQueued) return; entry.ResultQueued = true; _results.Enqueue(value); }
        private bool IsCurrent(Entry entry) => entry.Trusted != null && entry.Trusted.IsCurrentAuthenticated() && _host.TryGetActiveLifecycleBySession(entry.Identity.Source.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle) && Same(lifecycle, entry.Identity.Source);
        private static bool Rebind(Entry entry, ZoneOutboxTrustedConnectionContext trusted) { if (ReferenceEquals(entry.Trusted, trusted)) return true; if (entry.Trusted != null && entry.Trusted.IsCurrentAuthenticated()) return false; entry.Trusted = trusted; return true; }
        private static bool SameBegin(Entry entry, ZoneTransferOrchestrationIdentity identity, ZoneTransferDrainBegin2Packet packet, ZoneTransferSkillHandoffPayload handoff) => entry.Identity.Equals(identity) && entry.RetirementId == packet.RetirementId && entry.HandoffPayloadBase64 == packet.HandoffPayloadBase64 && entry.HandoffMac == packet.HandoffMac && entry.Handoff.PayloadHash() == handoff.PayloadHash();
        private static bool MatchesRetainedResult(Entry entry, object packet) => packet is ZoneTransferDrainReady2Packet ready && entry.Ready != null && Same(entry.Ready, ready) || packet is ZoneTransferDrainAbortAck2Packet abort && entry.AbortAck != null && Same(entry.AbortAck, abort) || packet is ZoneTransferRetirementApplied2Packet applied && entry.Applied != null && Same(entry.Applied, applied);

        private bool TryResolveSwitchRetirementNoLock(ZoneSourceRetire2Packet packet, out string transferId)
        {
            transferId = null; if (packet == null || packet.RetirementReason != "Switch") return false;
            foreach (Entry entry in _entries.Values)
            {
                if (entry.Ready == null) continue; ZoneTransferAdmissionTuple s = entry.Identity.Source;
                if (packet.SessionId == s.SessionId && packet.UserId == s.UserId && packet.AuthSessionId == s.AuthSessionId && packet.SessionEpoch == s.SessionEpoch && packet.ConsumerEpoch == s.ConsumerEpoch && packet.ConsumerClaimId == s.ConsumerClaimId && packet.GatewayInstanceId == s.GatewayInstanceId && packet.RoutingOwnerFencingToken == s.RoutingOwnerFencingToken && packet.PlacementId == s.PlacementId && packet.ZoneId == s.ZoneId && packet.ZoneName == s.ZoneName && packet.ZoneGeneration == s.ZoneGeneration && packet.AdmissionAttemptId == s.AdmissionAttemptId && packet.AdmissionPurpose == s.AdmissionPurpose && packet.TransferId == s.TransferId && packet.RetirementId == entry.RetirementId && packet.FinalEventSequence == entry.Ready.FinalEventSequence) { transferId = entry.Identity.TransferId; return true; }
            }
            return false;
        }

        private static bool MatchesAuthority(ZoneLifecycleAuthorityRecord authority, Entry entry, ZoneLifecycleAuthorityPhase phase) => authority != null && authority.OriginalC2.Equals(entry.OriginalC2) && authority.Role == ZoneLifecycleAuthorityRole.Main && authority.Phase == phase && authority.OperationIntent == ZoneLifecycleOperationIntent.Switch && authority.RecoveryAction == ZoneLifecycleRecoveryAction.None && authority.Correlations.RecoveryId.Length == 0 && authority.Correlations.RetirementId == entry.RetirementId && authority.Correlations.TransferId == entry.Identity.TransferId && authority.Correlations.HandoffId == entry.Identity.HandoffId && authority.Correlations.HandoffPayloadHash == entry.Identity.HandoffPayloadHash && authority.Receipt == null && authority.Handoff != null && authority.Handoff.Equals(entry.SignedHandoff) && (phase != ZoneLifecycleAuthorityPhase.LifecycleIntent || authority.Outbox.SealState == ZoneLifecycleOutboxSealState.Sealed && authority.Outbox.FinalSequence == entry.FinalEventSequence);
        private static ZoneLifecycleAuthorityPhase AuthorityPhase(Phase phase) => phase switch { Phase.DrainIntentDurable => ZoneLifecycleAuthorityPhase.DrainIntent, Phase.DrainingDurable => ZoneLifecycleAuthorityPhase.Draining, Phase.DrainReadyDurable => ZoneLifecycleAuthorityPhase.DrainReady, Phase.LifecycleIntentDurable => ZoneLifecycleAuthorityPhase.LifecycleIntent, _ => throw new ArgumentOutOfRangeException(nameof(phase)) };
        private static bool Same(ZoneOutboxLifecycleSnapshot l, ZoneTransferAdmissionTuple t) => l.ProtocolVersion==t.ProtocolVersion&&l.SessionId==t.SessionId&&l.UserId==t.UserId&&l.AuthSessionId==t.AuthSessionId&&l.SessionEpoch==t.SessionEpoch&&l.ConsumerEpoch==t.ConsumerEpoch&&l.ConsumerClaimId==t.ConsumerClaimId&&l.GatewayInstanceId==t.GatewayInstanceId&&l.RoutingOwnerFencingToken==t.RoutingOwnerFencingToken&&l.PlacementId==t.PlacementId&&l.ZoneId==t.ZoneId&&l.ZoneName==t.ZoneName&&l.ZoneGeneration==t.ZoneGeneration&&l.AdmissionAttemptId==t.AdmissionAttemptId&&l.AdmissionPurpose==t.AdmissionPurpose&&l.TransferId==t.TransferId;
        private static ZoneSourceRetire2Packet RetireRequest(ZoneSourceRetireConfirm2Packet p) => new() { ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,RetirementId=p.RetirementId,RetirementReason=p.RetirementReason,FinalEventSequence=p.FinalEventSequence };
        private static ZoneTransferDrainReady2Packet Copy(ZoneTransferDrainReady2Packet p) { var x=new ZoneTransferDrainReady2Packet{FinalEventSequence=p.FinalEventSequence};ZoneTransferOrchestrationCanonical.CopyIdentity(p,x);return x; }
        private static bool Same(ZoneTransferDrainReady2Packet a,ZoneTransferDrainReady2Packet b)=>a!=null&&b!=null&&a.FinalEventSequence==b.FinalEventSequence&&a.Mac==b.Mac&&ZoneTransferOrchestrationCanonical.TryReadIdentity(a,out ZoneTransferOrchestrationIdentity ai)&&ZoneTransferOrchestrationCanonical.TryReadIdentity(b,out ZoneTransferOrchestrationIdentity bi)&&ai.Equals(bi);
        private static ZoneTransferDrainAbortAck2Packet Copy(ZoneTransferDrainAbortAck2Packet p){var x=new ZoneTransferDrainAbortAck2Packet{Outcome=p.Outcome,AbortReceiptId=p.AbortReceiptId};ZoneTransferOrchestrationCanonical.CopyIdentity(p,x);return x;}
        private static bool Same(ZoneTransferDrainAbortAck2Packet a,ZoneTransferDrainAbortAck2Packet b)=>a!=null&&b!=null&&a.TransferId==b.TransferId&&a.HandoffId==b.HandoffId&&a.HandoffPayloadHash==b.HandoffPayloadHash&&a.AbortReceiptId==b.AbortReceiptId&&a.Outcome==b.Outcome&&a.Mac==b.Mac;
        private static ZoneTransferRetirementApplied2Packet Copy(ZoneTransferRetirementApplied2Packet p){var x=new ZoneTransferRetirementApplied2Packet{FinalEventSequence=p.FinalEventSequence,RetirementId=p.RetirementId,SourceRetireReceiptId=p.SourceRetireReceiptId,AppliedId=p.AppliedId};ZoneTransferOrchestrationCanonical.CopyIdentity(p,x);return x;}
        private static bool Same(ZoneTransferRetirementApplied2Packet a,ZoneTransferRetirementApplied2Packet b)=>a!=null&&b!=null&&a.FinalEventSequence==b.FinalEventSequence&&a.RetirementId==b.RetirementId&&a.SourceRetireReceiptId==b.SourceRetireReceiptId&&a.AppliedId==b.AppliedId&&a.Mac==b.Mac&&ZoneTransferOrchestrationCanonical.TryReadIdentity(a,out ZoneTransferOrchestrationIdentity ai)&&ZoneTransferOrchestrationCanonical.TryReadIdentity(b,out ZoneTransferOrchestrationIdentity bi)&&ai.Equals(bi);
        private static bool Same(ZoneTransferRetirementApplied2Packet a,ZoneTransferRetirementAppliedReceipt2Packet b)=>a!=null&&b!=null&&a.FinalEventSequence==b.FinalEventSequence&&a.RetirementId==b.RetirementId&&a.SourceRetireReceiptId==b.SourceRetireReceiptId&&a.AppliedId==b.AppliedId&&ZoneTransferOrchestrationCanonical.TryReadIdentity(a,out ZoneTransferOrchestrationIdentity ai)&&ZoneTransferOrchestrationCanonical.TryReadIdentity(b,out ZoneTransferOrchestrationIdentity bi)&&ai.Equals(bi);
    }
}
