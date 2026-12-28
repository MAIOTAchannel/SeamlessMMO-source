using System;
using System.Collections.Generic;
using Seamless.ZoneTransfer;

namespace Seamless.ZoneProgress
{
    public sealed class ZoneOutboxAdmissionConfiguration
    {
        public const string LeaseAddressEnvironmentVariable = "ZONE_OUTBOX_LEASE_ADDRESS";
        public const string ActiveCredentialEnvironmentVariable = "ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL";
        public const string RecoveryCredentialEnvironmentVariable = "ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL";
        public ZoneOutboxAdmissionConfiguration(string storageRoot, string leaseAddress, string activeCredential, string recoveryCredential, int maximumActivePlacements, ZoneOutboxLimits limits)
        { if (string.IsNullOrWhiteSpace(storageRoot) || string.IsNullOrWhiteSpace(leaseAddress) || string.IsNullOrWhiteSpace(activeCredential) || string.IsNullOrWhiteSpace(recoveryCredential) || maximumActivePlacements <= 0 || limits == null) throw new ArgumentException("Zone outbox admission configuration is incomplete."); StorageRoot = storageRoot; LeaseAddress = leaseAddress; ActiveCredential = activeCredential; RecoveryCredential = recoveryCredential; MaximumActivePlacements = maximumActivePlacements; Limits = limits; }
        public string StorageRoot { get; private set; } public string LeaseAddress { get; private set; } public string ActiveCredential { get; private set; } public string RecoveryCredential { get; private set; } public int MaximumActivePlacements { get; private set; } public ZoneOutboxLimits Limits { get; private set; }
    }

    /// <summary>Explicit evidence for R1's final-sequence-zero close. No evidence is produced for unknown storage or an existing journal.</summary>
    public sealed class ZoneInitialAdmissionCleanupProof
    {
        public ClientJoin2Packet Join { get; internal set; }
        public bool CreateNewSucceeded { get; internal set; }
        public bool EventPathNeverOpened { get; internal set; }
        public bool LocalSealCloseSucceeded { get; internal set; }
        public bool StorageUnknown { get; internal set; }
        public bool ExistingJournal { get; internal set; }
        public bool CleanupUnknown { get; internal set; }
    }

    /// <summary>
    /// Opaque, immutable capability for exactly one Ready-published Transfer admission. It is
    /// intentionally not an Active placement and exposes no activation operation.
    /// </summary>
    public sealed class PreparedTransferAdmissionSnapshot
    {
        private readonly ZoneTransferAdmissionTuple _destination;
        private readonly Func<bool> _isCurrent;
        internal PreparedTransferAdmissionSnapshot(ZoneTransferAdmissionTuple destination, Func<bool> isCurrent) { _destination = destination; _isCurrent = isCurrent; }
        public ZoneTransferAdmissionTuple Destination => _destination.Copy();
        internal bool IsCurrentExact(ZoneTransferAdmissionTuple destination) => _isCurrent() && _destination.Equals(destination);
    }

    /// <summary>One exact admission whose lifecycle authority reached durable Active.</summary>
    internal sealed class ZoneAdmissionActivationReady
    {
        internal ZoneAdmissionActivationReady(ClientJoin2Packet join, ZoneAdmissionCommittedReceipt2Packet receipt)
        { Join = join; Receipt = receipt; }
        internal ClientJoin2Packet Join { get; }
        internal ZoneAdmissionCommittedReceipt2Packet Receipt { get; }
        internal bool Abandoned { get; set; }
    }

    /// <summary>Main-loop v2 initial-admission state. It creates only new journals and never opens the event path before Ready.</summary>
    public sealed class ZoneOutboxAdmissionCoordinator : IDisposable
    {
        private enum State { AwaitingTransferHandoff, Opening, ReadyAuthorized, TransferReadyPending, ReadyPublished, CommitIntentPending, CommitIntentPersisting, ActivePending, ActivePersisting, ActivePersistedPendingRebind, Active, CancelRequested, Sealing, Closing, RecoveryRequired }
        private sealed class Pending
        {
            internal ClientJoin2Packet Join; internal ZoneOutboxIdentity Identity; internal DateTime StartedUtc; internal State State;
            internal bool CreateNewSucceeded; internal bool EventPathOpened; internal ZoneLifecycleAuthorityHandle Authority;
            internal ZoneOutboxTrustedConnectionContext TrustedConnection; internal ZoneOutboxTrustedConnectionContext DetachedTrustedConnection; internal bool ReconnectPending; internal bool LifecyclePersistQueued; internal ZoneAdmissionCommitted2Packet Committed;
        }
        private sealed class CompletedReceipt { internal ClientJoin2Packet Join; internal string ReceiptId; }
        private readonly ZonePlacementOutboxRuntime _runtime; private readonly ZoneOutboxRuntimeHost _host; private readonly ZoneOutboxLifecycleRegistry _lifecycle; private readonly bool _ownsRuntime;
        private readonly ZoneOutboxStorageLocator _storage; private readonly ZoneOutboxLimits _limits; private readonly int _maximumPending;
        private readonly Dictionary<string, Pending> _pending = new Dictionary<string, Pending>(StringComparer.Ordinal);
        private readonly Queue<ZoneInitialAdmissionResult2Packet> _results = new Queue<ZoneInitialAdmissionResult2Packet>();
        private readonly Dictionary<string, ZoneInitialAdmissionCleanupProof> _cleanupProofs = new Dictionary<string, ZoneInitialAdmissionCleanupProof>(StringComparer.Ordinal);
        private readonly Queue<string> _cleanupProofOrder = new Queue<string>();
        private readonly Dictionary<string, CompletedReceipt> _completedReceipts = new Dictionary<string, CompletedReceipt>(StringComparer.Ordinal);
        private readonly Queue<string> _completedReceiptOrder = new Queue<string>();
        // Runtime callbacks retain their control permit until they return. Defer Seal so cancellation from OpenSucceeded never consumes that same permit.
        private readonly Queue<Pending> _sealsAwaitingPermit = new Queue<Pending>();
        private readonly Queue<Pending> _closesAwaitingPermit = new Queue<Pending>();
        private readonly Queue<Pending> _lifecyclePersistsAwaitingPermit = new Queue<Pending>();
        private readonly Queue<ZoneAdmissionActivationReady> _activations = new Queue<ZoneAdmissionActivationReady>();
        private readonly Dictionary<string, ZoneAdmissionActivationReady> _gameplayActivationPending = new Dictionary<string, ZoneAdmissionActivationReady>(StringComparer.Ordinal);
        private readonly Func<DateTime> _utcNow;
        private bool _disposed;
        public ZoneOutboxAdmissionCoordinator(ZonePlacementOutboxRuntime runtime, ZoneOutboxStorageLocator storage, ZoneOutboxLimits limits, int maximumPending, Func<DateTime> utcNow = null)
        { if (runtime == null || storage == null || limits == null || maximumPending <= 0) throw new ArgumentException("A bounded runtime, storage and limits are required."); _runtime = runtime; _storage = storage; _limits = limits; _maximumPending = maximumPending; _ownsRuntime = true; _utcNow = utcNow ?? (() => DateTime.UtcNow); }
        public ZoneOutboxAdmissionCoordinator(ZoneOutboxRuntimeHost host, ZoneOutboxStorageLocator storage, ZoneOutboxLimits limits, int maximumPending, Func<DateTime> utcNow = null)
        {
            if (host == null || storage == null || limits == null || maximumPending <= 0) throw new ArgumentException("A shared host, storage and limits are required.");
            _host = host; _runtime = host.Runtime; _lifecycle = host.Lifecycle; _storage = storage; _limits = limits; _maximumPending = maximumPending; _utcNow = utcNow ?? (() => DateTime.UtcNow);
            host.AttachCoordinator(BeforeHostDrain, AfterHostDrain);
        }
        public static ZoneOutboxAdmissionCoordinator CreateProduction(ZoneOutboxAdmissionConfiguration c)
        { if (c == null) throw new ArgumentNullException(nameof(c)); var storage = new ZoneOutboxStorageLocator(c.StorageRoot); storage.Probe(); var leases = new ZoneOutboxLeaseClient(c.LeaseAddress, c.ActiveCredential, c.RecoveryCredential, TimeSpan.FromSeconds(3)); return new ZoneOutboxAdmissionCoordinator(new ZonePlacementOutboxRuntime(leases, c.MaximumActivePlacements, c.MaximumActivePlacements, c.Limits.MaxPendingPayloadBytes), storage, c.Limits, c.MaximumActivePlacements); }

        public bool TryBeginInitialJoin(ClientJoin2Packet packet, string registeredZoneId, long registeredGeneration)
        {
            if (_disposed || !Valid(packet, registeredZoneId, registeredGeneration) ||
                _pending.Count + _cleanupProofs.Count + _gameplayActivationPending.Count >= _maximumPending ||
                _pending.ContainsKey(packet.AdmissionAttemptId) || HasSession(packet.SessionId)) return false;
            ZoneOutboxIdentity identity; try { identity = new ZoneOutboxIdentity(registeredZoneId, registeredGeneration, packet.UserId, packet.SessionEpoch, packet.PlacementId); } catch { return false; }
            var pending = new Pending { Join = Copy(packet), Identity = identity, StartedUtc = _utcNow(), State = packet.AdmissionPurpose == "Transfer" ? State.AwaitingTransferHandoff : State.Opening }; _pending.Add(packet.AdmissionAttemptId, pending);
            if (packet.AdmissionPurpose == "Transfer") return true;
            if (!TryOpenAuthorized(pending, ZoneLifecycleAuthorityRole.Main, null)) { _pending.Remove(packet.AdmissionAttemptId); return false; }
            return true;
        }

        internal bool TryAuthorizePreparedTransfer(ZoneTransferAdmissionTuple destination, ZoneLifecycleSignedHandoff handoff,
            ZoneOutboxTrustedConnectionContext trustedConnection)
        {
            if (_disposed || destination == null || handoff == null || trustedConnection == null ||
                !_pending.TryGetValue(destination.AdmissionAttemptId, out Pending pending) || pending.State != State.AwaitingTransferHandoff ||
                !Matches(pending.Join, destination) || !handoff.Destination.Equals(ZoneLifecycleAuthorityAdapters.FromTuple(destination)) ||
                !trustedConnection.IsCurrentAuthenticated(pending.Join)) return false;
            pending.TrustedConnection = trustedConnection; pending.State = State.Opening;
            if (TryOpenAuthorized(pending, ZoneLifecycleAuthorityRole.TransferPrepared, handoff)) return true;
            pending.State = State.AwaitingTransferHandoff; pending.TrustedConnection = null; return false;
        }

        private bool TryOpenAuthorized(Pending pending, ZoneLifecycleAuthorityRole role, ZoneLifecycleSignedHandoff handoff)
        {
            try
            {
                var request = new ZoneLifecycleAuthorizedOpenRequest(ZoneLifecycleAuthorityAdapters.FromJoin(pending.Join),
                    _storage.StorageRoot, _maximumPending, ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(_maximumPending), role, handoff);
                return _runtime.TryOpenAuthorized(request, _limits, _storage.GetPath(pending.Identity), c => OnOpen(pending, c));
            }
            catch (ArgumentException) { return false; }
        }
        /// <summary>Standalone coordinators own their runtime drain. Shared-host coordinators only perform their post-drain scheduling.</summary>
        public int DrainCompletions()
        {
            if (!_ownsRuntime) return 0;
            BeforeHostDrain(); int count = _runtime.DrainCompletions(); AfterHostDrain(); if (_disposed) _runtime.CompleteShutdown(); return count;
        }
        public bool TryDequeueResult(out ZoneInitialAdmissionResult2Packet result) { if (_results.Count == 0) { result = null; return false; } result = _results.Dequeue(); return true; }
        internal bool TryDequeueActivation(out ZoneAdmissionActivationReady activation) { if (_activations.Count == 0) { activation = null; return false; } activation = _activations.Dequeue(); return true; }
        internal bool TryCompleteGameplayActivation(ClientJoin2Packet join, out ZoneAdmissionCommittedReceipt2Packet receipt)
        {
            receipt = null;
            if (_disposed || join == null || !_gameplayActivationPending.TryGetValue(join.AdmissionAttemptId, out ZoneAdmissionActivationReady pending) ||
                pending.Abandoned || !SameJoin(pending.Join, join)) return false;
            _gameplayActivationPending.Remove(join.AdmissionAttemptId); receipt = pending.Receipt; return true;
        }
        internal bool TryAbandonGameplayActivation(ClientJoin2Packet join)
        {
            if (_disposed || join == null || !_gameplayActivationPending.TryGetValue(join.AdmissionAttemptId, out ZoneAdmissionActivationReady pending) ||
                !SameJoin(pending.Join, join)) return false;
            if (pending.Abandoned) return true;
            pending.Abandoned = true;
            return true;
        }
        /// <summary>Returns a bounded proof without removing it. A transport send is not acknowledgement.</summary>
        public bool TryDequeueCleanupProof(out ZoneInitialAdmissionCleanupProof proof)
        {
            for (int i = _cleanupProofOrder.Count; i > 0; i--)
            {
                string admissionAttemptId = _cleanupProofOrder.Dequeue();
                if (!_cleanupProofs.TryGetValue(admissionAttemptId, out proof)) continue;
                _cleanupProofOrder.Enqueue(admissionAttemptId);
                return true;
            }
            proof = null;
            return false;
        }
        /// <summary>Events must call this before opening their journal path; such an admission can never prove an empty close.</summary>
        public bool MarkInitialAdmissionEventPathOpened(ClientJoin2Packet packet)
        {
            if (packet == null || packet.AdmissionPurpose != "Initial" || !_pending.TryGetValue(packet.AdmissionAttemptId, out Pending pending) || !SameJoin(pending.Join, packet)) return false;
            pending.EventPathOpened = true;
            return true;
        }
        /// <summary>Removes only a matching proof and returns an idempotent receipt for an authenticated Gateway Ack.</summary>
        public bool TryAcknowledgeCleanupProof(ZoneInitialAdmissionCleanupAck2Packet acknowledgement, out ZoneInitialAdmissionCleanupAckReceipt2Packet receipt)
        {
            receipt = null;
            if (_disposed || !ValidAcknowledgement(acknowledgement)) return false;
            if (_cleanupProofs.TryGetValue(acknowledgement.AdmissionAttemptId, out ZoneInitialAdmissionCleanupProof proof))
            {
                if (!Matches(proof.Join, acknowledgement)) return false;
                _cleanupProofs.Remove(acknowledgement.AdmissionAttemptId);
                RememberReceipt(proof.Join, acknowledgement.ReceiptId);
                receipt = Receipt(proof.Join, acknowledgement.ReceiptId);
                return true;
            }
            if (_completedReceipts.TryGetValue(acknowledgement.AdmissionAttemptId, out CompletedReceipt completed) &&
                completed.ReceiptId == acknowledgement.ReceiptId && Matches(completed.Join, acknowledgement))
            {
                receipt = Receipt(completed.Join, completed.ReceiptId);
                return true;
            }
            // The authenticated Gateway's tombstone, not this bounded duplicate cache, authorizes retirement.
            // Once Zone has removed its proof, a later same-tuple Ack must still be able to recover after cache
            // eviction or reconnect. ReceiptId remains only correlation and cannot authorize a Close by itself.
            receipt = Receipt(acknowledgement);
            return true;
        }
        /// <summary>Allows Ready to cross the wire only while this exact attempt remains open and has not timed out or been canceled.</summary>
        public bool CanPublishReady(ZoneInitialAdmissionResult2Packet result) => result != null && result.Outcome == "Ready" && _pending.TryGetValue(result.AdmissionAttemptId, out Pending p) && p.State == State.ReadyAuthorized && Matches(p.Join, result);
        /// <summary>Retains a Transfer attempt beyond its open watchdog while its bounded Ready retry has not yet reached the control queue.</summary>
        public bool TryRetainTransferReadyPending(ZoneInitialAdmissionResult2Packet result)
        {
            if (!CanPublishReady(result) || _pending[result.AdmissionAttemptId].Join.AdmissionPurpose != "Transfer") return false;
            _pending[result.AdmissionAttemptId].State = State.TransferReadyPending;
            return true;
        }
        /// <summary>Stops the initial eight-second watchdog after the exact Ready result has been committed to the gateway link.</summary>
        public bool TryMarkReadyPublished(ZoneInitialAdmissionResult2Packet result)
        {
            if (result == null || result.Outcome != "Ready" || !_pending.TryGetValue(result.AdmissionAttemptId, out Pending pending) ||
                (pending.State != State.ReadyAuthorized && pending.State != State.TransferReadyPending) || !Matches(pending.Join, result)) return false;
            pending.State = State.ReadyPublished;
            return true;
        }
        /// <summary>
        /// Returns an immutable one-purpose capability only for a Ready-published, uncommitted
        /// Transfer admission on the current authenticated Gateway link. Cancellation, commit,
        /// replacement, disconnect, or any tuple mutation immediately makes it unusable.
        /// </summary>
        public bool TryGetPreparedTransferAdmissionSnapshot(ZoneTransferAdmissionTuple destination, ZoneOutboxTrustedConnectionContext trustedConnection, out PreparedTransferAdmissionSnapshot snapshot)
        {
            snapshot = null;
            if (_disposed || destination == null || trustedConnection == null || !ZoneTransferSkillHandoffPayload.ValidTuple(destination) || destination.AdmissionPurpose != "Transfer" || !trustedConnection.IsCurrentAuthenticated()) return false;
            if (!_pending.TryGetValue(destination.AdmissionAttemptId, out Pending pending) || pending.State != State.ReadyPublished || pending.Join.AdmissionPurpose != "Transfer" || !Matches(pending.Join, destination)) return false;
            ClientJoin2Packet frozen = Copy(pending.Join);
            snapshot = new PreparedTransferAdmissionSnapshot(ToTransferTuple(frozen), () => !_disposed && _pending.TryGetValue(frozen.AdmissionAttemptId, out Pending current) && ReferenceEquals(current, pending) && current.State == State.ReadyPublished && current.Join.AdmissionPurpose == "Transfer" && trustedConnection.IsCurrentAuthenticated(current.Join));
            return true;
        }
        /// <summary>Adopts an already published exact C2 admission into the bounded active lifecycle. No sender is started in E2a-2.</summary>
        public bool TryCommitActive(ZoneAdmissionCommitted2Packet committed, ZoneOutboxTrustedConnectionContext trustedConnection, out ZoneAdmissionCommittedReceipt2Packet receipt)
        {
            receipt = null;
            if (_disposed || _host == null || trustedConnection == null || committed?.AdmissionPurpose != "Initial" || !ZoneEventTransportPacketValidation.IsValid(committed)) return false;
            if (_lifecycle.TryGetActive(committed, out ZoneOutboxLifecycleEntry existing))
            {
                if (_gameplayActivationPending.ContainsKey(committed.AdmissionAttemptId)) return false;
                ZoneOutboxLifecycleAdoption duplicate = _lifecycle.TryAdoptActive(existing.Join, existing.Identity, existing.SenderState, trustedConnection, out ZoneOutboxLifecycleEntry duplicateEntry);
                if (duplicate != ZoneOutboxLifecycleAdoption.DuplicateExact) return false;
                receipt = CommittedReceipt(duplicateEntry.Join); return true;
            }
            if (!_pending.TryGetValue(committed.AdmissionAttemptId, out Pending pending) || !Matches(pending.Join, committed)) return false;
            if (pending.Committed != null) return Matches(pending.Join, committed) && pending.TrustedConnection == trustedConnection && trustedConnection.IsCurrentAuthenticated(pending.Join);
            if (pending.State != State.ReadyPublished || pending.Join.AdmissionPurpose != "Initial" || !trustedConnection.IsCurrentAuthenticated(pending.Join)) return false;
            pending.Committed = Copy(committed); pending.TrustedConnection = trustedConnection; pending.State = State.CommitIntentPending;
            QueueLifecyclePersist(pending); return true;
        }

        /// <summary>
        /// Keeps one exact Initial C2 that was accepted but has not yet published gameplay activation while its
        /// Gateway transport is replaced.  This does not retain pre-C2 joins, active sessions, or any mutable tuple.
        /// </summary>
        internal bool TryDetachCommittedInitialForReconnect(ClientJoin2Packet join, ZoneOutboxTrustedConnectionContext trustedConnection)
        {
            if (_disposed || join == null || trustedConnection == null || !_pending.TryGetValue(join.AdmissionAttemptId, out Pending pending) ||
                pending.Join.AdmissionPurpose != "Initial" || pending.Committed == null || !SameJoin(pending.Join, join) ||
                !ReferenceEquals(pending.TrustedConnection, trustedConnection) || pending.ReconnectPending ||
                pending.State is not (State.CommitIntentPending or State.CommitIntentPersisting or State.ActivePending or State.ActivePersisting or State.ActivePersistedPendingRebind)) return false;
            pending.DetachedTrustedConnection = trustedConnection;
            pending.TrustedConnection = null;
            pending.ReconnectPending = true;
            return true;
        }

        /// <summary>
        /// Atomically binds a detached exact Initial C2 to a fresh current Gateway.  The old context must no longer
        /// be current, so a live peer can never be displaced by a replay from a second connection.
        /// </summary>
        internal bool TryRebindCommittedInitial(ZoneAdmissionCommitted2Packet committed, ZoneOutboxTrustedConnectionContext trustedConnection)
        {
            if (_disposed || committed?.AdmissionPurpose != "Initial" || trustedConnection == null || !ZoneEventTransportPacketValidation.IsValid(committed) ||
                !_pending.TryGetValue(committed.AdmissionAttemptId, out Pending pending) || pending.Committed == null ||
                !Matches(pending.Join, committed) || !pending.ReconnectPending || pending.TrustedConnection != null ||
                pending.DetachedTrustedConnection == null || pending.DetachedTrustedConnection.IsCurrentAuthenticated(pending.Join) ||
                !trustedConnection.IsCurrentAuthenticated(pending.Join)) return false;
            if (pending.State is not (State.CommitIntentPending or State.CommitIntentPersisting or State.ActivePending or State.ActivePersisting or State.ActivePersistedPendingRebind)) return false;
            pending.TrustedConnection = trustedConnection;
            pending.DetachedTrustedConnection = null;
            pending.ReconnectPending = false;
            if (pending.State == State.ActivePersistedPendingRebind) return PublishActive(pending);
            if (pending.State is State.CommitIntentPending or State.ActivePending) QueueLifecyclePersist(pending);
            return true;
        }
        public bool TryCommitPreparedTransfer(ZoneTransferAdmissionTuple destination, PreparedTransferAdmissionSnapshot prepared, ZoneOutboxTrustedConnectionContext trustedConnection, out ZoneAdmissionCommitted2Packet committed)
        {
            committed=null;
            if(_disposed||_host==null||destination==null||prepared==null||trustedConnection==null||destination.AdmissionPurpose!="Transfer"||!prepared.IsCurrentExact(destination)||!trustedConnection.IsCurrentAuthenticated())return false;
            if(!_pending.TryGetValue(destination.AdmissionAttemptId,out Pending pending)||!Matches(pending.Join,destination))return false;
            var packet=new ZoneAdmissionCommitted2Packet{ProtocolVersion=destination.ProtocolVersion,SessionId=destination.SessionId,UserId=destination.UserId,AuthSessionId=destination.AuthSessionId,SessionEpoch=destination.SessionEpoch,ConsumerEpoch=destination.ConsumerEpoch,ConsumerClaimId=destination.ConsumerClaimId,GatewayInstanceId=destination.GatewayInstanceId,RoutingOwnerFencingToken=destination.RoutingOwnerFencingToken,PlacementId=destination.PlacementId,ZoneId=destination.ZoneId,ZoneName=destination.ZoneName,ZoneGeneration=destination.ZoneGeneration,AdmissionAttemptId=destination.AdmissionAttemptId,AdmissionPurpose=destination.AdmissionPurpose,TransferId=destination.TransferId};
            if(_lifecycle.TryGetActive(packet,out ZoneOutboxLifecycleEntry existing)){committed=packet;return existing.Join!=null&&Matches(existing.Join,destination);}
            if (pending.Committed != null) { committed = packet; return pending.TrustedConnection == trustedConnection && trustedConnection.IsCurrentAuthenticated(pending.Join); }
            if (pending.State != State.ReadyPublished || pending.Join.AdmissionPurpose != "Transfer" || !trustedConnection.IsCurrentAuthenticated(pending.Join)) return false;
            pending.Committed=packet;pending.TrustedConnection=trustedConnection;pending.State=State.CommitIntentPending;
            _lifecyclePersistsAwaitingPermit.Enqueue(pending);committed=packet;return true;
        }
        /// <summary>Only a lifecycle-owned exact active tuple may reach the future event sender boundary.</summary>
        public bool CanAcceptLifecycleEvent(ClientJoin2Packet packet) => !_disposed && _lifecycle != null && _lifecycle.CanAcceptEvent(packet);
        /// <summary>Read-only defensive snapshot for host diagnostics; it never exposes the registry entry itself.</summary>
        public bool TryGetActiveLifecycleSnapshot(ZoneAdmissionCommitted2Packet committed, out ClientJoin2Packet snapshot)
        {
            snapshot = null;
            if (_disposed || _lifecycle == null || !_lifecycle.TryGetActive(committed, out ZoneOutboxLifecycleEntry entry)) return false;
            snapshot = entry.Join; return true;
        }
        public int ActiveLifecycleCount => _lifecycle == null ? 0 : _lifecycle.Count;
        public int PendingAdmissionCount => _pending.Count;
        internal int ReservedAdmissionCapacityCount => _pending.Count + _cleanupProofs.Count + _gameplayActivationPending.Count;
        internal int PendingGameplayActivationCount => _gameplayActivationPending.Count;
        public bool RecoveryLifecycleEnabled => false;
        public void Cancel(ZoneInitialAdmissionCancel2Packet cancel)
        {
            if (cancel == null || !_pending.TryGetValue(cancel.AdmissionAttemptId, out Pending p) || !Matches(p.Join, cancel)) return;
            if (p.State == State.AwaitingTransferHandoff) { _pending.Remove(p.Join.AdmissionAttemptId); return; }
            p.State = State.RecoveryRequired;
        }
        private void Expire()
        {
            if (_disposed) return; DateTime now = _utcNow();
            foreach (Pending p in new List<Pending>(_pending.Values))
            {
                // An unsigned Transfer Join is still a bounded unresolved admission obligation.
                // Only an exact Cancel may release it; elapsed time cannot silently reclaim A.
                if ((p.State != State.Opening && p.State != State.ReadyAuthorized) || now - p.StartedUtc <= TimeSpan.FromSeconds(8)) continue;
                p.State = State.RecoveryRequired; _results.Enqueue(Result(p.Join, "RecoveryRequired", "AdmissionTimeout"));
            }
        }
        private void BeforeHostDrain() { Expire(); }
        private void AfterHostDrain() { StartDeferredLifecyclePersists(); StartDeferredSeals(); StartDeferredCloses(); }
        private void OnOpen(Pending p, ZonePlacementOutboxCompletion c)
        {
            if (_disposed || c == null || !_pending.TryGetValue(p.Join.AdmissionAttemptId, out Pending current) || !ReferenceEquals(p, current) || c.PlacementId != p.Identity.PlacementId) return;
            if (c.Kind != ZonePlacementOutboxCompletionKind.OpenSucceeded) { p.State = State.RecoveryRequired; _results.Enqueue(Result(p.Join, "RecoveryRequired", "OpenFailed")); return; }
            p.CreateNewSucceeded = true; p.Authority = c.Authority;
            if (p.State != State.Opening || p.TrustedConnection != null && !p.TrustedConnection.IsCurrentAuthenticated(p.Join)) { p.State = State.RecoveryRequired; return; }
            p.State = State.ReadyAuthorized;
            _results.Enqueue(Result(p.Join, "Ready", string.Empty));
        }

        private void StartDeferredLifecyclePersists()
        {
            int count = _lifecyclePersistsAwaitingPermit.Count;
            for (int i = 0; i < count; i++)
            {
                Pending p = _lifecyclePersistsAwaitingPermit.Dequeue();
                p.LifecyclePersistQueued = false;
                if (!Current(p)) continue;
                // A committed Initial C2 may lose its physical peer while this durable transition is in flight.
                // Keep its one bounded slot paused until an exact current peer rebinds it; do not reinterpret the
                // transport loss as a recovery failure or start a second sidecar/open sequence.
                if (p.ReconnectPending && p.TrustedConnection == null) { QueueLifecyclePersist(p); continue; }
                if (p.Authority == null || p.TrustedConnection == null || !p.TrustedConnection.IsCurrentAuthenticated(p.Join)) { p.State = State.RecoveryRequired; continue; }
                ZoneLifecycleAuthorityRecord next;
                if (p.State == State.CommitIntentPending) { next = CommitIntent(p.Authority.Current); p.State = State.CommitIntentPersisting; }
                else if (p.State == State.ActivePending) { next = Active(p.Authority.Current); p.State = State.ActivePersisting; }
                else continue;
                if (!_runtime.TryPersistLifecycleAuthority(p.Identity.PlacementId, next, c => OnLifecyclePersist(p, c)))
                { p.State = p.State == State.CommitIntentPersisting ? State.CommitIntentPending : State.ActivePending; QueueLifecyclePersist(p); }
            }
        }

        private void OnLifecyclePersist(Pending p, ZonePlacementOutboxCompletion completion)
        {
            if (!Current(p) || completion == null) return;
            if (completion.Kind != ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted || completion.Authority == null)
            { p.State = State.RecoveryRequired; return; }
            p.Authority = completion.Authority;
            if (p.State == State.CommitIntentPersisting) { p.State = State.ActivePending; QueueLifecyclePersist(p); return; }
            if (p.State != State.ActivePersisting) { p.State = State.RecoveryRequired; return; }
            if (p.ReconnectPending && p.TrustedConnection == null) { p.State = State.ActivePersistedPendingRebind; return; }
            PublishActive(p);
        }

        private bool PublishActive(Pending p)
        {
            if (!Current(p) || p.TrustedConnection == null || !p.TrustedConnection.IsCurrentAuthenticated(p.Join)) { if (Current(p)) p.State = State.RecoveryRequired; return false; }
            ZoneOutboxLifecycleSenderState senderState = new ZoneOutboxLifecycleSenderState();
            ZoneOutboxLifecycleAdoption adoption = _lifecycle.TryAdoptActive(p.Join, p.Identity, senderState, p.TrustedConnection, out ZoneOutboxLifecycleEntry entry);
            if (adoption is ZoneOutboxLifecycleAdoption.Full or ZoneOutboxLifecycleAdoption.Rejected) { p.State = State.RecoveryRequired; return false; }
            p.State = State.Active; _pending.Remove(p.Join.AdmissionAttemptId);
            // The lifecycle entry keeps only the admission tuple; the activation carries this admission's full join
            // (spawn, velocity, vitals) so the connector matches and spawns the exact join it froze.
            var ready = new ZoneAdmissionActivationReady(Copy(p.Join), p.Join.AdmissionPurpose == "Initial" ? CommittedReceipt(entry.Join) : null);
            _gameplayActivationPending.Add(p.Join.AdmissionAttemptId, ready); _activations.Enqueue(ready);
            return true;
        }

        private void QueueLifecyclePersist(Pending pending)
        {
            if (pending == null || pending.LifecyclePersistQueued) return;
            pending.LifecyclePersistQueued = true;
            _lifecyclePersistsAwaitingPermit.Enqueue(pending);
        }

        private static ZoneLifecycleAuthorityRecord CommitIntent(ZoneLifecycleAuthorityRecord current)
        {
            // CommitIntent is the first point after the database proof where this admission may
            // durably declare its newly-created, still-empty outbox open.  Doing this here leaves
            // the Transfer CommitIntent -> Active correlation clear as one exact P0 transition.
            var openOutbox = new ZoneLifecycleOutboxSnapshot(current.Outbox.Identity,
                ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
            return new ZoneLifecycleAuthorityRecord(checked(current.Generation + 1), ZoneLifecycleAuthorityRole.Main,
                ZoneLifecycleAuthorityPhase.CommitIntent, current.PermitPhase, ZoneLifecycleOperationIntent.None,
                ZoneLifecycleRecoveryAction.None, current.OriginalC2, current.OriginalLease, openOutbox,
                current.Correlations, current.Receipt, current.LatestPermit, current.Handoff);
        }

        private static ZoneLifecycleAuthorityRecord Active(ZoneLifecycleAuthorityRecord current)
        {
            bool incoming = current.Correlations.HasTransfer;
            return new ZoneLifecycleAuthorityRecord(checked(current.Generation + 1), ZoneLifecycleAuthorityRole.Main,
                ZoneLifecycleAuthorityPhase.Active, current.PermitPhase, ZoneLifecycleOperationIntent.None,
                ZoneLifecycleRecoveryAction.None, current.OriginalC2, current.OriginalLease, current.Outbox,
                incoming ? new ZoneLifecycleCorrelations() : current.Correlations, current.Receipt, current.LatestPermit,
                incoming ? null : current.Handoff);
        }
        private void BeginSeal(Pending p)
        {
            if (p.State is State.Sealing or State.Closing or State.RecoveryRequired) return;
            p.State = State.Sealing;
            _sealsAwaitingPermit.Enqueue(p);
        }
        private void StartDeferredSeals()
        {
            while (_sealsAwaitingPermit.Count != 0)
            {
                Pending p = _sealsAwaitingPermit.Dequeue();
                if (!Current(p) || p.State != State.Sealing) continue;
                if (!_runtime.RequestSeal(p.Identity.PlacementId, c => OnSeal(p, c))) Recover(p, "SealUnavailable");
            }
        }
        private void OnSeal(Pending p, ZonePlacementOutboxCompletion c)
        {
            if (!Current(p) || c == null) return;
            if (c.Kind == ZonePlacementOutboxCompletionKind.Faulted) { Recover(p, "SealFailed"); return; }
            if (c.Kind != ZonePlacementOutboxCompletionKind.CloseEligible) return;
            p.State = State.Closing;
            _closesAwaitingPermit.Enqueue(p);
        }
        private void StartDeferredCloses()
        {
            while (_closesAwaitingPermit.Count != 0)
            {
                Pending p = _closesAwaitingPermit.Dequeue();
                if (!Current(p) || p.State != State.Closing) continue;
                if (!_runtime.RequestClose(p.Identity.PlacementId, close => OnClose(p, close))) Recover(p, "CloseUnavailable");
            }
        }
        private void OnClose(Pending p, ZonePlacementOutboxCompletion c)
        {
            if (!Current(p) || c == null) return;
            if (c.Kind != ZonePlacementOutboxCompletionKind.CloseEligible) { Recover(p, "CloseFailed"); return; }
            _pending.Remove(p.Join.AdmissionAttemptId);
            if (!p.CreateNewSucceeded || p.EventPathOpened) return;
            var proof = new ZoneInitialAdmissionCleanupProof { Join = Copy(p.Join), CreateNewSucceeded = true, EventPathNeverOpened = true, LocalSealCloseSucceeded = true };
            _cleanupProofs.Add(p.Join.AdmissionAttemptId, proof);
            _cleanupProofOrder.Enqueue(p.Join.AdmissionAttemptId);
        }
        private void Recover(Pending p, string reason) { if (!Current(p)) return; p.State = State.RecoveryRequired; _results.Enqueue(Result(p.Join, "RecoveryRequired", reason)); }
        private bool Current(Pending p) => !_disposed && _pending.TryGetValue(p.Join.AdmissionAttemptId, out Pending current) && ReferenceEquals(current, p);
        private bool HasSession(string sessionId) { if (_lifecycle != null && _lifecycle.HasSession(sessionId)) return true; foreach (Pending p in _pending.Values) if (p.Join.SessionId == sessionId) return true; return false; }
        private static ZoneInitialAdmissionResult2Packet Result(ClientJoin2Packet p, string outcome, string reason) => new ZoneInitialAdmissionResult2Packet { Outcome = outcome, Reason = reason, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
        private static ZoneAdmissionCommittedReceipt2Packet CommittedReceipt(ClientJoin2Packet p) => new ZoneAdmissionCommittedReceipt2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
        private static ZoneAdmissionCommitted2Packet Copy(ZoneAdmissionCommitted2Packet p) => new ZoneAdmissionCommitted2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
        private static bool Matches(ClientJoin2Packet p, ZoneInitialAdmissionCancel2Packet c) => p.SessionId == c.SessionId && p.UserId == c.UserId && p.AuthSessionId == c.AuthSessionId && p.SessionEpoch == c.SessionEpoch && p.ConsumerEpoch == c.ConsumerEpoch && p.ConsumerClaimId == c.ConsumerClaimId && p.GatewayInstanceId == c.GatewayInstanceId && p.RoutingOwnerFencingToken == c.RoutingOwnerFencingToken && p.PlacementId == c.PlacementId && p.ZoneId == c.ZoneId && p.ZoneName == c.ZoneName && p.ZoneGeneration == c.ZoneGeneration && p.AdmissionAttemptId == c.AdmissionAttemptId && p.AdmissionPurpose == c.AdmissionPurpose && p.TransferId == c.TransferId;
        private static bool Matches(ClientJoin2Packet p, ZoneInitialAdmissionResult2Packet r) => p.SessionId == r.SessionId && p.UserId == r.UserId && p.AuthSessionId == r.AuthSessionId && p.SessionEpoch == r.SessionEpoch && p.ConsumerEpoch == r.ConsumerEpoch && p.ConsumerClaimId == r.ConsumerClaimId && p.GatewayInstanceId == r.GatewayInstanceId && p.RoutingOwnerFencingToken == r.RoutingOwnerFencingToken && p.PlacementId == r.PlacementId && p.ZoneId == r.ZoneId && p.ZoneName == r.ZoneName && p.ZoneGeneration == r.ZoneGeneration && p.AdmissionAttemptId == r.AdmissionAttemptId && p.AdmissionPurpose == r.AdmissionPurpose && p.TransferId == r.TransferId;
        private static bool Matches(ClientJoin2Packet p, ZoneInitialAdmissionCleanupAck2Packet a) => p.SessionId == a.SessionId && p.UserId == a.UserId && p.AuthSessionId == a.AuthSessionId && p.SessionEpoch == a.SessionEpoch && p.ConsumerEpoch == a.ConsumerEpoch && p.ConsumerClaimId == a.ConsumerClaimId && p.GatewayInstanceId == a.GatewayInstanceId && p.RoutingOwnerFencingToken == a.RoutingOwnerFencingToken && p.PlacementId == a.PlacementId && p.ZoneId == a.ZoneId && p.ZoneName == a.ZoneName && p.ZoneGeneration == a.ZoneGeneration && p.AdmissionAttemptId == a.AdmissionAttemptId && p.AdmissionPurpose == a.AdmissionPurpose && p.TransferId == a.TransferId;
        private static bool Matches(ClientJoin2Packet p, ZoneAdmissionCommitted2Packet c) => p.ProtocolVersion == c.ProtocolVersion && p.SessionId == c.SessionId && p.UserId == c.UserId && p.AuthSessionId == c.AuthSessionId && p.SessionEpoch == c.SessionEpoch && p.ConsumerEpoch == c.ConsumerEpoch && p.ConsumerClaimId == c.ConsumerClaimId && p.GatewayInstanceId == c.GatewayInstanceId && p.RoutingOwnerFencingToken == c.RoutingOwnerFencingToken && p.PlacementId == c.PlacementId && p.ZoneId == c.ZoneId && p.ZoneName == c.ZoneName && p.ZoneGeneration == c.ZoneGeneration && p.AdmissionAttemptId == c.AdmissionAttemptId && p.AdmissionPurpose == c.AdmissionPurpose && p.TransferId == c.TransferId;
        private static bool Matches(ClientJoin2Packet p, ZoneTransferAdmissionTuple q) => p.ProtocolVersion == q.ProtocolVersion && p.SessionId == q.SessionId && p.UserId == q.UserId && p.AuthSessionId == q.AuthSessionId && p.SessionEpoch == q.SessionEpoch && p.ConsumerEpoch == q.ConsumerEpoch && p.ConsumerClaimId == q.ConsumerClaimId && p.GatewayInstanceId == q.GatewayInstanceId && p.RoutingOwnerFencingToken == q.RoutingOwnerFencingToken && p.PlacementId == q.PlacementId && p.ZoneId == q.ZoneId && p.ZoneName == q.ZoneName && p.ZoneGeneration == q.ZoneGeneration && p.AdmissionAttemptId == q.AdmissionAttemptId && p.AdmissionPurpose == q.AdmissionPurpose && p.TransferId == q.TransferId;
        private static bool SameJoin(ClientJoin2Packet left, ClientJoin2Packet right) => left.SessionId == right.SessionId && left.UserId == right.UserId && left.AuthSessionId == right.AuthSessionId && left.SessionEpoch == right.SessionEpoch && left.ConsumerEpoch == right.ConsumerEpoch && left.ConsumerClaimId == right.ConsumerClaimId && left.GatewayInstanceId == right.GatewayInstanceId && left.RoutingOwnerFencingToken == right.RoutingOwnerFencingToken && left.PlacementId == right.PlacementId && left.ZoneId == right.ZoneId && left.ZoneName == right.ZoneName && left.ZoneGeneration == right.ZoneGeneration && left.AdmissionAttemptId == right.AdmissionAttemptId && left.AdmissionPurpose == right.AdmissionPurpose && left.TransferId == right.TransferId;
        private static bool Valid(ClientJoin2Packet p, string zone, long gen) => p != null && p.ProtocolVersion == 2 && Text(p.SessionId) && Text(p.UserId) && GuidValue(p.AuthSessionId) && p.SessionEpoch > 0 && p.ConsumerEpoch > 0 && GuidValue(p.ConsumerClaimId) && Text(p.GatewayInstanceId) && p.RoutingOwnerFencingToken > 0 && GuidValue(p.PlacementId) && p.ZoneId == zone && Text(p.ZoneName) && p.ZoneGeneration == gen && GuidValue(p.AdmissionAttemptId) && ZoneEventTransportPacketValidation.HasValidAdmissionPurpose(p.AdmissionPurpose, p.TransferId) && CanonicalZoneManagerId(zone);
        private static bool Text(string v) => !string.IsNullOrWhiteSpace(v) && System.Text.Encoding.UTF8.GetByteCount(v) <= 128;
        private static bool GuidValue(string v) { Guid id; return Guid.TryParseExact(v, "D", out id) && id != Guid.Empty && id.ToString("D") == v; }
        // ZoneManager が発番する zone id は "N" 形式。D/N どちらも正準として受ける（他の GUID は D 固定のまま）。
        private static bool CanonicalZoneManagerId(string v) => GuidValue(v) || (Guid.TryParseExact(v, "N", out Guid id) && id != Guid.Empty && id.ToString("N") == v);
        private static bool ValidAcknowledgement(ZoneInitialAdmissionCleanupAck2Packet a) => a != null && a.ProtocolVersion == 2 && GuidValue(a.ReceiptId) && Text(a.SessionId) && Text(a.UserId) && GuidValue(a.AuthSessionId) && a.SessionEpoch > 0 && a.ConsumerEpoch > 0 && GuidValue(a.ConsumerClaimId) && Text(a.GatewayInstanceId) && a.RoutingOwnerFencingToken > 0 && GuidValue(a.PlacementId) && GuidValue(a.ZoneId) && Text(a.ZoneName) && a.ZoneGeneration > 0 && GuidValue(a.AdmissionAttemptId) && ZoneEventTransportPacketValidation.HasValidAdmissionPurpose(a.AdmissionPurpose, a.TransferId);
        private void RememberReceipt(ClientJoin2Packet join, string receiptId)
        {
            while (_completedReceipts.Count >= _maximumPending && _completedReceiptOrder.Count > 0)
                _completedReceipts.Remove(_completedReceiptOrder.Dequeue());
            _completedReceipts[join.AdmissionAttemptId] = new CompletedReceipt { Join = Copy(join), ReceiptId = receiptId };
            _completedReceiptOrder.Enqueue(join.AdmissionAttemptId);
        }
        private static ZoneInitialAdmissionCleanupAckReceipt2Packet Receipt(ClientJoin2Packet p, string receiptId) => new ZoneInitialAdmissionCleanupAckReceipt2Packet { ReceiptId = receiptId, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
        private static ZoneInitialAdmissionCleanupAckReceipt2Packet Receipt(ZoneInitialAdmissionCleanupAck2Packet a) => new ZoneInitialAdmissionCleanupAckReceipt2Packet { ReceiptId = a.ReceiptId, SessionId = a.SessionId, UserId = a.UserId, AuthSessionId = a.AuthSessionId, SessionEpoch = a.SessionEpoch, ConsumerEpoch = a.ConsumerEpoch, ConsumerClaimId = a.ConsumerClaimId, GatewayInstanceId = a.GatewayInstanceId, RoutingOwnerFencingToken = a.RoutingOwnerFencingToken, PlacementId = a.PlacementId, ZoneId = a.ZoneId, ZoneName = a.ZoneName, ZoneGeneration = a.ZoneGeneration, AdmissionAttemptId = a.AdmissionAttemptId, AdmissionPurpose = a.AdmissionPurpose, TransferId = a.TransferId };
        private static ClientJoin2Packet Copy(ClientJoin2Packet p) => new ClientJoin2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId, SpawnX = p.SpawnX, SpawnY = p.SpawnY, SpawnZ = p.SpawnZ, VelocityX = p.VelocityX, VelocityY = p.VelocityY, VelocityZ = p.VelocityZ, CurrentHealth = p.CurrentHealth, MaxHealth = p.MaxHealth, Attack = p.Attack };
        private static ZoneTransferAdmissionTuple ToTransferTuple(ClientJoin2Packet p) => new ZoneTransferAdmissionTuple(
            p.ProtocolVersion, p.SessionId, p.UserId, p.AuthSessionId, p.SessionEpoch, p.ConsumerEpoch, p.ConsumerClaimId,
            p.GatewayInstanceId, p.RoutingOwnerFencingToken, p.PlacementId, p.ZoneId, p.ZoneName, p.ZoneGeneration,
            p.AdmissionAttemptId, p.AdmissionPurpose, p.TransferId);
        public void Dispose() { if (_disposed) return; _disposed = true; _pending.Clear(); _results.Clear(); _activations.Clear(); _gameplayActivationPending.Clear(); _cleanupProofs.Clear(); _cleanupProofOrder.Clear(); _completedReceipts.Clear(); _completedReceiptOrder.Clear(); _sealsAwaitingPermit.Clear(); _closesAwaitingPermit.Clear(); _lifecyclePersistsAwaitingPermit.Clear(); if (_ownsRuntime) _runtime.RequestShutdown(); else _host.DetachCoordinator(); }
    }
}
