using System;
using System.Collections.Generic;

namespace Seamless.ZoneProgress
{
    /// <summary>Owns one runtime and its one completion drain for the Zone. It is intentionally not wired into GatewayConnector yet.</summary>
    public sealed class ZoneOutboxRuntimeHost : IDisposable
    {
        private Action _beforeDrain, _afterDrain;
        private ZoneOutboxEventSender _sender;
        private Dictionary<string, ZoneOutboxLifecycleSnapshot> _shutdownSnapshots;
        private bool _disposed, _shutdownCompleted;
        public ZoneOutboxRuntimeHost(ZonePlacementOutboxRuntime runtime, ZoneOutboxLifecycleRegistry lifecycle)
        { Runtime = runtime ?? throw new ArgumentNullException(nameof(runtime)); Lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle)); }
        internal ZonePlacementOutboxRuntime Runtime { get; private set; }
        internal ZoneOutboxLifecycleRegistry Lifecycle { get; private set; }
        internal ZoneGatherPermitRegistry GatherPermits { get; private set; }
        internal ZoneNormalCloseCoordinator NormalClose { get; private set; }
        internal ZoneSourceRetirementCoordinator SourceRetirement { get; private set; }
        internal ZoneTransferDrainCoordinator TransferDrain { get; private set; }
        internal ZoneLifecycleRecoveryTransportCoordinator LifecycleRecovery { get; private set; }
        public bool RecoveryEnabled { get { return LifecycleRecovery != null; } }
        /// <summary>Ordinary initial/transfer admission stays closed until every cold obligation is runtime-owned.</summary>
        internal bool OrdinaryAdmissionOpen { get { return LifecycleRecovery == null || LifecycleRecovery.OrdinaryAdmissionOpen; } }
        /// <summary>
        /// 診断専用。OrdinaryAdmissionOpen が false のまま長時間経過したときに、
        /// なぜ閉じたままなのかをログへ出すための人間可読な要約（挙動には一切影響しない）。
        /// </summary>
        internal string OrdinaryAdmissionDiagnostics
        {
            get
            {
                if (LifecycleRecovery == null) return "lifecycleRecovery=null (admission always open)";
                return "barrier=" + LifecycleRecovery.Barrier +
                    ", obligations=" + LifecycleRecovery.ObligationCount +
                    ", retainedDiagnostics=" + LifecycleRecovery.RetainedDiagnosticCount +
                    " (" + LifecycleRecovery.RetainedDiagnosticSummary + ")" +
                    ", quiescent=" + LifecycleRecovery.Quiescent;
            }
        }
        public bool ShutdownCompleted { get { return _shutdownCompleted; } }
        internal bool IsShutdownInProgress { get { return _disposed && !_shutdownCompleted; } }
        internal bool TryGetRetainedLifecycleDuringShutdown(string sessionId, out ZoneOutboxLifecycleSnapshot snapshot)
        {
            snapshot = null;
            return IsShutdownInProgress && !string.IsNullOrEmpty(sessionId) && _shutdownSnapshots != null && _shutdownSnapshots.TryGetValue(sessionId, out snapshot);
        }
        internal bool TryGetActiveLifecycleBySession(string sessionId, out ZoneOutboxLifecycleSnapshot snapshot)
        {
            snapshot = null;
            return !_disposed && !Runtime.ShutdownReady && Lifecycle.TryGetActiveBySession(sessionId, out snapshot);
        }
        internal void RequestGatherPermitRecoveryOffers() => GatherPermits?.RequestRecoveryOffers();
        internal bool TryDequeueGatherPermitControl(out object packet)
        {
            packet = null;
            return GatherPermits != null && GatherPermits.TryDequeueOutbound(out packet);
        }
        internal bool TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim claim)
        {
            claim = null;
            return SourceRetirement != null && SourceRetirement.TryClaimLocalRetirement(out claim);
        }
        internal bool TryDequeueNormalCloseReady(out ZoneNormalCloseReady2Packet ready)
        {
            ready = null;
            return NormalClose != null && NormalClose.TryDequeueNewReady(out ready);
        }
        internal bool RetireSourceSender(ZoneSourceRetire2Packet request) => _sender == null || _sender.RetirePlacement(request);
        internal void AttachGatherPermits(ZoneGatherPermitRegistry registry)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            if (GatherPermits != null) throw new InvalidOperationException("A runtime host has one Gather permit registry.");
            GatherPermits = registry;
        }
        internal void AttachSourceRetirement(ZoneSourceRetirementCoordinator coordinator)
        {
            if (coordinator == null) throw new ArgumentNullException(nameof(coordinator));
            if (SourceRetirement != null) throw new InvalidOperationException("A runtime host has one source retirement coordinator.");
            SourceRetirement = coordinator;
        }
        internal void AttachTransferDrain(ZoneTransferDrainCoordinator coordinator)
        {
            if (coordinator == null) throw new ArgumentNullException(nameof(coordinator));
            if (TransferDrain != null) throw new InvalidOperationException("A runtime host has one transfer drain coordinator.");
            TransferDrain = coordinator;
        }
        internal void AttachLifecycleRecovery(ZoneLifecycleRecoveryTransportCoordinator coordinator)
        {
            if (coordinator == null) throw new ArgumentNullException(nameof(coordinator));
            if (LifecycleRecovery != null) throw new InvalidOperationException("A runtime host has one lifecycle recovery transport coordinator.");
            LifecycleRecovery = coordinator;
        }
        internal void AttachNormalClose(ZoneNormalCloseCoordinator coordinator)
        {
            if (coordinator == null) throw new ArgumentNullException(nameof(coordinator));
            if (NormalClose != null) throw new InvalidOperationException("A runtime host has one normal-close coordinator.");
            NormalClose = coordinator;
        }
        internal void AttachCoordinator(Action beforeDrain, Action afterDrain)
        {
            if (beforeDrain == null || afterDrain == null) throw new ArgumentNullException(beforeDrain == null ? nameof(beforeDrain) : nameof(afterDrain));
            if (_beforeDrain != null || _afterDrain != null) throw new InvalidOperationException("A runtime host has one admission coordinator.");
            _beforeDrain = beforeDrain; _afterDrain = afterDrain;
        }
        internal void DetachCoordinator() { _beforeDrain = null; _afterDrain = null; }
        internal void AttachEventSender(ZoneOutboxEventSender sender)
        {
            if (sender == null) throw new ArgumentNullException(nameof(sender));
            if (_sender != null) throw new InvalidOperationException("A runtime host has one event sender.");
            _sender = sender;
        }
        internal void NotifyEventSubmitted(string placementId) => _sender?.NotifyEventSubmitted(placementId);
        public int DrainCompletions()
        {
            if (!_disposed) _beforeDrain?.Invoke();
            int result = Runtime.DrainCompletions();
            if (!_disposed) LifecycleRecovery?.DrainMainLoop();
            GatherPermits?.DrainMainLoop();
            NormalClose?.DrainMainLoop();
            SourceRetirement?.DrainMainLoop();
            TransferDrain?.DrainMainLoop();
            if (!_disposed) _afterDrain?.Invoke();
            _sender?.OnHostDrain();
            if (_disposed && !_shutdownCompleted && Runtime.ShutdownReady) { Runtime.CompleteShutdown(); _shutdownCompleted = true; _shutdownSnapshots?.Clear(); }
            return result;
        }
        private Dictionary<string, ZoneOutboxLifecycleSnapshot> CaptureUniqueActiveSnapshots()
        {
            var result = new Dictionary<string, ZoneOutboxLifecycleSnapshot>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            foreach (ZoneOutboxLifecycleEntry entry in Lifecycle.SnapshotActive())
            {
                var snapshot = new ZoneOutboxLifecycleSnapshot(entry);
                if (string.IsNullOrEmpty(snapshot.SessionId) || ambiguous.Contains(snapshot.SessionId)) continue;
                if (result.ContainsKey(snapshot.SessionId)) { result.Remove(snapshot.SessionId); ambiguous.Add(snapshot.SessionId); }
                else result.Add(snapshot.SessionId, snapshot);
            }
            return result;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _shutdownSnapshots = CaptureUniqueActiveSnapshots();
            _disposed = true; DetachCoordinator(); _sender?.StopNewSends(); LifecycleRecovery?.Dispose(); NormalClose?.Dispose(); TransferDrain?.Dispose(); SourceRetirement?.Dispose(); GatherPermits?.Dispose(); Lifecycle.Dispose(); Runtime.RequestShutdown();
        }
    }
}
