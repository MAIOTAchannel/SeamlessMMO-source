using System;
using System.IO;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using Seamless.ZoneProgress;

public sealed class ZoneOutboxRuntimeHostLifecycleTests
{
    private const string Zone = "00000000-0000-0000-0000-000000000013";
    private string _directory; private ZonePlacementOutboxRuntime _runtime; private ZoneOutboxRuntimeHost _host; private Provider _provider;
    [SetUp] public void SetUp() { _directory = Path.Combine(Path.GetTempPath(), "zone-lifecycle-v2-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_directory); }
    [TearDown] public void TearDown()
    {
        if (_host != null) { _host.Dispose(); DrainHostShutdown(); }
        else if (_runtime != null) { _runtime.RequestShutdown(); DrainRuntime(() => _runtime.ShutdownReady); _runtime.CompleteShutdown(); }
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Test]
    public void CommitAfterExactReadyAdoptsCopiedLifecycleAndOnlyThenEnablesEvents()
    {
        bool authenticated = true; ZoneOutboxTrustedConnectionContext trusted = Trusted(() => authenticated); ZoneOutboxTrustedConnectionContext stale = Trusted(() => false); ZoneOutboxAdmissionCoordinator coordinator = Create(2, 2);
        ClientJoin2Packet join = Join(); ZoneInitialAdmissionResult2Packet ready = OpenReady(coordinator, join);
        Assert.That(coordinator.CanAcceptLifecycleEvent(join), Is.False, "Ready alone cannot enable the future sender boundary");
        Assert.That(coordinator.TryCommitActive(Committed(join), null, out _), Is.False, "unknown source context cannot produce effects");
        Assert.That(coordinator.TryCommitActive(Committed(join), stale, out _), Is.False, "a past or unknown connection cannot produce effects");
        Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out ZoneAdmissionCommittedReceipt2Packet receipt), Is.True);
        Assert.That(receipt, Is.Null); Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(0), "CommitIntent cannot publish Active");
        ZoneAdmissionActivationReady activation = WaitActivation(coordinator); Assert.That(coordinator.TryCompleteGameplayActivation(activation.Join, out receipt), Is.True);
        Assert.That(receipt.AdmissionAttemptId, Is.EqualTo(join.AdmissionAttemptId)); Assert.That(receipt.ConsumerClaimId, Is.EqualTo(join.ConsumerClaimId)); Assert.That(receipt.ProtocolVersion, Is.EqualTo(2));
        Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(1)); Assert.That(coordinator.PendingAdmissionCount, Is.EqualTo(0)); Assert.That(coordinator.CanAcceptLifecycleEvent(join), Is.True);
        ClientJoin2Packet mutated = Copy(join); join.ConsumerClaimId = Id(98); join.GatewayInstanceId = "changed";
        Assert.That(coordinator.CanAcceptLifecycleEvent(join), Is.False); Assert.That(coordinator.CanAcceptLifecycleEvent(mutated), Is.True, "registry must retain copied authority, not mutable packet input");
        Assert.That(coordinator.TryGetActiveLifecycleSnapshot(Committed(mutated), out ClientJoin2Packet snapshot), Is.True); snapshot.ConsumerClaimId = Id(96);
        Assert.That(coordinator.CanAcceptLifecycleEvent(mutated), Is.True, "returned lifecycle snapshot cannot mutate stored authority");
        Assert.That(coordinator.TryCommitActive(Committed(mutated), trusted, out ZoneAdmissionCommittedReceipt2Packet duplicate), Is.True);
        Assert.That(duplicate.AdmissionAttemptId, Is.EqualTo(receipt.AdmissionAttemptId)); Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(1));
        authenticated = false; Assert.That(coordinator.TryCommitActive(Committed(mutated), trusted, out _), Is.False, "duplicate still requires the currently authenticated Gateway");
    }

    [Test]
    public void ActiveCommitRejectsEarlyWrongTupleAndCancelRaceWithoutEventOrReceipt()
    {
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true); ZoneOutboxAdmissionCoordinator coordinator = Create(1, 1); ClientJoin2Packet join = Join();
        Assert.That(coordinator.TryBeginInitialJoin(join, Zone, 7), Is.True);
        Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out _), Is.False, "opening admission cannot commit"); Assert.That(coordinator.CanAcceptLifecycleEvent(join), Is.False);
        ZoneInitialAdmissionResult2Packet ready = WaitReady(coordinator); ZoneAdmissionCommitted2Packet wrong = Committed(join); wrong.ConsumerClaimId = Id(97);
        Assert.That(coordinator.TryCommitActive(wrong, trusted, out _), Is.False); Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(0));
        coordinator.Cancel(Cancel(join)); Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out _), Is.False, "cancel wins over an uncommitted Ready"); Assert.That(coordinator.CanAcceptLifecycleEvent(join), Is.False); Assert.That(ready.Outcome, Is.EqualTo("Ready"));
    }

    [Test]
    public void ActivationCarriesTheAdmissionsFullJoinNotTheLifecycleTuple()
    {
        // The connector matches the activation against the join it froze, spawn and vitals included; the lifecycle
        // registry keeps only the admission tuple, so the activation must come from the admission's own join.
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true); ZoneOutboxAdmissionCoordinator coordinator = Create(2, 2);
        ClientJoin2Packet join = Join(); join.SpawnX = 3.5f; join.SpawnY = -1f; join.SpawnZ = 12f; join.VelocityX = 0.25f; join.CurrentHealth = 100; join.MaxHealth = 120; join.Attack = 9;
        OpenReady(coordinator, join);
        Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out ZoneAdmissionCommittedReceipt2Packet receipt), Is.True); Assert.That(receipt, Is.Null);
        ZoneAdmissionActivationReady activation = WaitActivation(coordinator);
        Assert.That(activation.Join.AdmissionAttemptId, Is.EqualTo(join.AdmissionAttemptId));
        Assert.That(activation.Join.SpawnX, Is.EqualTo(3.5f)); Assert.That(activation.Join.SpawnY, Is.EqualTo(-1f)); Assert.That(activation.Join.SpawnZ, Is.EqualTo(12f));
        Assert.That(activation.Join.VelocityX, Is.EqualTo(0.25f));
        Assert.That(activation.Join.CurrentHealth, Is.EqualTo(100)); Assert.That(activation.Join.MaxHealth, Is.EqualTo(120)); Assert.That(activation.Join.Attack, Is.EqualTo(9));
        Assert.That(coordinator.TryCompleteGameplayActivation(activation.Join, out receipt), Is.True); Assert.That(receipt, Is.Not.Null);
    }

    [Test]
    public void ActiveSessionLookupReturnsOneDefensiveFullSnapshotOnly()
    {
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true); ZoneOutboxAdmissionCoordinator coordinator = Create(2, 2);
        ClientJoin2Packet join = Join(); OpenReady(coordinator, join); CommitActive(coordinator, join, trusted);
        Assert.That(_host.TryGetActiveLifecycleBySession(join.SessionId, out ZoneOutboxLifecycleSnapshot snapshot), Is.True);
        Assert.That(snapshot.ProtocolVersion, Is.EqualTo(join.ProtocolVersion)); Assert.That(snapshot.UserId, Is.EqualTo(join.UserId)); Assert.That(snapshot.PlacementId, Is.EqualTo(join.PlacementId));
        Assert.That(snapshot.AdmissionPurpose, Is.EqualTo("Initial")); Assert.That(snapshot.TransferId, Is.Empty);
        Assert.That(_host.TryGetActiveLifecycleBySession(Id(99), out _), Is.False);
        _host.Dispose(); Assert.That(_host.TryGetActiveLifecycleBySession(join.SessionId, out _), Is.False);
    }

    [Test]
    public void ActiveSessionLookupRejectsAmbiguityAndNeverLeaksMutableAuthority()
    {
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 2, 2, 8192);
        ZoneOutboxLifecycleRegistry registry = new ZoneOutboxLifecycleRegistry(2); _host = new ZoneOutboxRuntimeHost(_runtime, registry);
        ClientJoin2Packet first = Join(); ClientJoin2Packet second = Join(40); second.SessionId = first.SessionId;
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true);
        Assert.That(registry.TryAdoptActive(first, Identity(first), new ZoneOutboxLifecycleSenderState(), trusted, out _), Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
        Assert.That(registry.TryAdoptActive(second, Identity(second), new ZoneOutboxLifecycleSenderState(), trusted, out _), Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
        Assert.That(_host.TryGetActiveLifecycleBySession(first.SessionId, out _), Is.False, "ambiguous session must never select an authority");
        foreach (PropertyInfo property in typeof(ZoneOutboxLifecycleSnapshot).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            Assert.That(property.CanWrite, Is.False, "returned snapshot must be immutable");
        Assert.That(typeof(EntityHealthDamageAdmission).IsPublic, Is.False, "admission handle must remain assembly-internal");
        Assert.That(typeof(EntityHealth).GetProperty("DamageAdmission", BindingFlags.Instance | BindingFlags.Public), Is.Null, "no public admission mutator may bypass the server seam");
    }

    [Test]
    public void ExactLookupThenHostCloseRejectsReservationWithoutAnEvent()
    {
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true); ZoneOutboxAdmissionCoordinator coordinator = Create(1, 1);
        ClientJoin2Packet join = Join(); OpenReady(coordinator, join); CommitActive(coordinator, join, trusted);
        Assert.That(_host.TryGetActiveLifecycleBySession(join.SessionId, out ZoneOutboxLifecycleSnapshot snapshot), Is.True);
        _host.Dispose();
        Assert.That(_runtime.TryReserveEvent(snapshot.PlacementId, ZoneEventDraft.EnemyKilled("close-race"), DateTime.UtcNow, out _), Is.False);
    }

    [Test]
    public void TransferPurposeWaitsForAnExactSignedHandoffBeforeReadyOrInitialCommit()
    {
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true); ZoneOutboxAdmissionCoordinator coordinator = Create(1, 1);
        ClientJoin2Packet transfer = Join(); transfer.AdmissionPurpose = "Transfer"; transfer.TransferId = "00000000-0000-0000-0000-0000000000ab";
        Assert.That(coordinator.TryBeginInitialJoin(transfer, Zone, 7), Is.True);
        for (int i=0;i<5;i++) { _host.DrainCompletions(); Thread.Sleep(2); }
        Assert.That(coordinator.TryDequeueResult(out _), Is.False, "Transfer Join alone cannot create an outbox or publish Ready");
        ZoneAdmissionCommitted2Packet wrongPurpose = Committed(transfer); wrongPurpose.AdmissionPurpose = "Initial"; wrongPurpose.TransferId = string.Empty;
        ZoneAdmissionCommitted2Packet wrongId = Committed(transfer); wrongId.TransferId = Id(99);
        Assert.That(coordinator.TryCommitActive(wrongPurpose, trusted, out _), Is.False); Assert.That(coordinator.TryCommitActive(wrongId, trusted, out _), Is.False);
        Assert.That(coordinator.TryCommitActive(Committed(transfer), trusted, out _), Is.False, "Transfer activation belongs to the exact recorded-Switch 7B path");
        Assert.That(coordinator.MarkInitialAdmissionEventPathOpened(transfer), Is.False);
        Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(0)); Assert.That(coordinator.PendingAdmissionCount, Is.EqualTo(1));
        Assert.That(coordinator.CanAcceptLifecycleEvent(transfer), Is.False); Assert.That(_runtime.GetState(transfer.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
    }

    [Test]
    public void FullRegistryRetainsActivePendingAndDoesNotCreateReceiptOrSecondTrack()
    {
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true); ZoneOutboxAdmissionCoordinator coordinator = Create(2, 1);
        ClientJoin2Packet first = Join(); OpenReady(coordinator, first); CommitActive(coordinator, first, trusted);
        ClientJoin2Packet second = Join(20); OpenReady(coordinator, second);
        Assert.That(coordinator.TryCommitActive(Committed(second), trusted, out ZoneAdmissionCommittedReceipt2Packet receipt), Is.True);
        Assert.That(receipt, Is.Null); for(int i=0;i<8;i++){_host.DrainCompletions();Thread.Sleep(2);}
        Assert.That(coordinator.TryDequeueActivation(out _), Is.False); Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(1)); Assert.That(coordinator.PendingAdmissionCount, Is.EqualTo(1)); Assert.That(coordinator.CanAcceptLifecycleEvent(second), Is.False);
        ClientJoin2Packet sameSession = Join(40); sameSession.SessionId = first.SessionId;
        Assert.That(coordinator.TryBeginInitialJoin(sameSession, Zone, 7), Is.False, "active lifecycle retains its slot and session until E2b retirement");
    }

    [Test]
    public void AbandonedDurableActivationRetainsBoundedAuthorityAndNeverAcknowledgesAReplay()
    {
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true);
        ZoneOutboxAdmissionCoordinator coordinator = Create(1, 1);
        ClientJoin2Packet join = Join();
        OpenReady(coordinator, join);
        Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out ZoneAdmissionCommittedReceipt2Packet receipt), Is.True);
        Assert.That(receipt, Is.Null);
        ZoneAdmissionActivationReady activation = WaitActivation(coordinator);

        Assert.That(coordinator.TryAbandonGameplayActivation(activation.Join), Is.True);
        Assert.That(coordinator.PendingGameplayActivationCount, Is.EqualTo(1), "the unresolved durable Active obligation remains A-bounded");
        Assert.That(coordinator.TryCompleteGameplayActivation(activation.Join, out receipt), Is.False);
        Assert.That(receipt, Is.Null);
        Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out receipt), Is.False, "an exact replay cannot turn a failed local activation into a success receipt");
        Assert.That(receipt, Is.Null);
        Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(1));
        Assert.That(coordinator.CanAcceptLifecycleEvent(join), Is.True, "durable lifecycle authority remains available to recovery");
        Assert.That(coordinator.TryBeginInitialJoin(Join(60), Zone, 7), Is.False, "the retained obligation consumes the only admission slot");
    }

    [TestCase(2, TestName = "OwnerLossAtCommitIntentCompletionKeepsRecoveryWithoutActiveOrGameplay")]
    [TestCase(3, TestName = "OwnerLossAtActiveCompletionKeepsRecoveryWithoutActiveOrGameplay")]
    public void OwnerLossAtLifecycleFlushBoundaryKeepsRecoveryWithoutActiveOrGameplay(int boundaryThreeOccurrence)
    {
        bool authenticated = true;
        var blocker = new BlockingBoundaryThree(boundaryThreeOccurrence);
        ZoneOutboxAdmissionCoordinator coordinator = Create(1, 1, blocker);
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => authenticated);
        ClientJoin2Packet join = Join();
        OpenReady(coordinator, join);
        Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out _), Is.True);

        WaitForBlockedFlush(blocker);
        authenticated = false;
        blocker.Release.Set();
        DrainWithoutActivation(coordinator);

        Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(0));
        Assert.That(coordinator.PendingAdmissionCount, Is.EqualTo(1), "the exact durable authority remains recovery-owned");
        Assert.That(coordinator.PendingGameplayActivationCount, Is.EqualTo(0));
        Assert.That(coordinator.CanAcceptLifecycleEvent(join), Is.False);
        Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out _), Is.False);
    }

    [Test]
    public void PreC2InitialDisconnectCannotRetainOrRebindTheOpenAdmission()
    {
        bool oldCurrent = true;
        ZoneOutboxAdmissionCoordinator coordinator = Create(1, 1);
        ZoneOutboxTrustedConnectionContext oldTrusted = Trusted(() => oldCurrent);
        ClientJoin2Packet join = Join();
        OpenReady(coordinator, join);

        Assert.That(coordinator.TryDetachCommittedInitialForReconnect(join, oldTrusted), Is.False,
            "only an already accepted exact C2 may survive a physical Gateway replacement");
        oldCurrent = false;
        Assert.That(coordinator.TryRebindCommittedInitial(Committed(join), Trusted(() => true)), Is.False);
        coordinator.Cancel(Cancel(join));
        Assert.That(coordinator.TryCommitActive(Committed(join), oldTrusted, out _), Is.False);
    }

    [TestCase(2, TestName = "ExactInitialC2ReconnectAtCommitIntentPersistsOnceAndPublishesOneActivation")]
    [TestCase(3, TestName = "ExactInitialC2ReconnectAfterDurableActiveRepublishesOneActivation")]
    public void ExactCommittedInitialReconnectPausesAFlushAndAcceptsOnlyFreshExactCurrentAuthority(int boundaryThreeOccurrence)
    {
        bool oldCurrent = true;
        var blocker = new BlockingBoundaryThree(boundaryThreeOccurrence);
        ZoneOutboxAdmissionCoordinator coordinator = Create(1, 1, blocker);
        ZoneOutboxTrustedConnectionContext oldTrusted = Trusted(() => oldCurrent);
        ZoneOutboxTrustedConnectionContext freshTrusted = Trusted(() => true);
        ClientJoin2Packet join = Join();
        OpenReady(coordinator, join);
        ZoneAdmissionCommitted2Packet exact = Committed(join);
        Assert.That(coordinator.TryCommitActive(exact, oldTrusted, out _), Is.True);

        WaitForBlockedFlush(blocker);
        Assert.That(coordinator.TryDetachCommittedInitialForReconnect(join, oldTrusted), Is.True);
        oldCurrent = false;
        blocker.Release.Set();
        DrainWithoutActivation(coordinator);

        ZoneAdmissionCommitted2Packet changed = Committed(join);
        changed.ConsumerClaimId = Id(97);
        Assert.That(coordinator.TryRebindCommittedInitial(changed, freshTrusted), Is.False, "a changed exact-C2 tuple cannot adopt the retained slot");
        Assert.That(coordinator.TryRebindCommittedInitial(exact, oldTrusted), Is.False, "the disconnected old peer cannot replay into the retained slot");
        Assert.That(coordinator.TryRebindCommittedInitial(exact, freshTrusted), Is.True);

        ZoneAdmissionActivationReady activation = WaitActivation(coordinator);
        Assert.That(activation.Join.AdmissionAttemptId, Is.EqualTo(join.AdmissionAttemptId));
        Assert.That(coordinator.TryDequeueActivation(out _), Is.False, "rebind must republish the existing activation at most once");
        Assert.That(coordinator.TryCompleteGameplayActivation(activation.Join, out ZoneAdmissionCommittedReceipt2Packet receipt), Is.True);
        Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(1));
        Assert.That(coordinator.TryRebindCommittedInitial(exact, freshTrusted), Is.False, "gameplay activation completes the reconnect-only pending slot");
    }

    [TestCase(2, TestName = "CommitIntentPersistFaultRetainsRecoveryAndNeverPublishesGameplay")]
    [TestCase(3, TestName = "ActivePersistFaultRetainsRecoveryAndNeverPublishesGameplay")]
    public void LifecyclePersistFaultRetainsRecoveryAndNeverPublishesGameplay(int boundaryThreeOccurrence)
    {
        var fault = new ThrowingBoundaryThree(boundaryThreeOccurrence);
        ZoneOutboxAdmissionCoordinator coordinator = Create(1, 1, fault);
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true);
        ClientJoin2Packet join = Join();
        OpenReady(coordinator, join);
        Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out _), Is.True);
        DrainWithoutActivation(coordinator);

        Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(0));
        Assert.That(coordinator.PendingAdmissionCount, Is.EqualTo(1));
        Assert.That(coordinator.PendingGameplayActivationCount, Is.EqualTo(0));
        Assert.That(coordinator.CanAcceptLifecycleEvent(join), Is.False);
        Assert.That(coordinator.TryBeginInitialJoin(Join(60), Zone, 7), Is.False, "faulted durable authority retains the only A slot");
    }

    [Test]
    public void SharedHostOwnsTheOnlyRuntimeDrainAndDisposeReclaimsLifecycleWithoutRecovery()
    {
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true); ZoneOutboxAdmissionCoordinator coordinator = Create(1, 1); ClientJoin2Packet join = Join(); Assert.That(coordinator.TryBeginInitialJoin(join, Zone, 7), Is.True);
        Assert.That(coordinator.DrainCompletions(), Is.EqualTo(0), "shared coordinator must never drain the runtime itself");
        ZoneInitialAdmissionResult2Packet ready = null; DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (ready == null && DateTime.UtcNow < deadline) { _host.DrainCompletions(); coordinator.TryDequeueResult(out ready); Thread.Sleep(5); }
        Assert.That(ready, Is.Not.Null); Assert.That(coordinator.TryMarkReadyPublished(ready), Is.True); Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out _), Is.True);
        Assert.That(coordinator.RecoveryLifecycleEnabled, Is.False); Assert.That(_host.RecoveryEnabled, Is.False);
        Assert.That(typeof(ZoneOutboxRuntimeHost).GetProperty("Lifecycle", BindingFlags.Instance | BindingFlags.Public), Is.Null, "host exposes no public registry mutator");
        Assert.That(typeof(ZoneOutboxLifecycleRegistry).GetMethod("TryAdoptActive", BindingFlags.Instance | BindingFlags.Public), Is.Null, "registry adoption is coordinator-only");
        Assert.That(typeof(ZoneOutboxTrustedConnectionContext).GetConstructors(BindingFlags.Instance | BindingFlags.Public).Length, Is.EqualTo(0), "trusted context is adapter-only");
        coordinator.Dispose(); Assert.That(_runtime.ShutdownReady, Is.False, "coordinator cannot shut down host-owned runtime");
        _host.Dispose(); DrainHostShutdown(); Assert.That(_host.ShutdownCompleted, Is.True); Assert.That(coordinator.ActiveLifecycleCount, Is.EqualTo(0));
    }

    private ZoneOutboxAdmissionCoordinator Create(int runtimeCapacity, int lifecycleCapacity, IZoneLifecycleAuthorityWriteFaultInjector lifecycleFaults = null)
    {
        _provider = new Provider { LifecycleFaults = lifecycleFaults };
        _runtime = new ZonePlacementOutboxRuntime(_provider, runtimeCapacity, runtimeCapacity, 8192); _host = new ZoneOutboxRuntimeHost(_runtime, new ZoneOutboxLifecycleRegistry(lifecycleCapacity));
        return new ZoneOutboxAdmissionCoordinator(_host, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 8192, TimeSpan.FromMinutes(5), 65536), runtimeCapacity);
    }
    private ZoneInitialAdmissionResult2Packet OpenReady(ZoneOutboxAdmissionCoordinator coordinator, ClientJoin2Packet join) { Assert.That(coordinator.TryBeginInitialJoin(join, Zone, 7), Is.True); ZoneInitialAdmissionResult2Packet ready = WaitReady(coordinator); Assert.That(coordinator.TryMarkReadyPublished(ready), Is.True); return ready; }
    private ZoneInitialAdmissionResult2Packet WaitReady(ZoneOutboxAdmissionCoordinator coordinator)
    {
        ZoneInitialAdmissionResult2Packet ready = null; DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (ready == null && DateTime.UtcNow < deadline) { _host.DrainCompletions(); coordinator.TryDequeueResult(out ready); Thread.Sleep(5); }
        Assert.That(ready, Is.Not.Null); Assert.That(ready.Outcome, Is.EqualTo("Ready")); return ready;
    }
    private ZoneAdmissionActivationReady WaitActivation(ZoneOutboxAdmissionCoordinator coordinator)
    {
        ZoneAdmissionActivationReady activation = null; DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (activation == null && DateTime.UtcNow < deadline) { _host.DrainCompletions(); coordinator.TryDequeueActivation(out activation); Thread.Sleep(5); }
        Assert.That(activation, Is.Not.Null); return activation;
    }
    private ZoneAdmissionCommittedReceipt2Packet CommitActive(ZoneOutboxAdmissionCoordinator coordinator, ClientJoin2Packet join, ZoneOutboxTrustedConnectionContext trusted)
    {
        Assert.That(coordinator.TryCommitActive(Committed(join), trusted, out ZoneAdmissionCommittedReceipt2Packet receipt), Is.True); Assert.That(receipt, Is.Null);
        ZoneAdmissionActivationReady activation = WaitActivation(coordinator); Assert.That(activation.Join.AdmissionAttemptId, Is.EqualTo(join.AdmissionAttemptId));
        Assert.That(coordinator.TryCompleteGameplayActivation(activation.Join, out receipt), Is.True); return receipt;
    }
    private void AssertNoPendingPlacementEvent(string placementId)
    {
        var reads = new System.Collections.Generic.List<ZonePlacementOutboxCompletion>(); Assert.That(_runtime.TryReadOldestPending(placementId, reads.Add), Is.True);
        DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (reads.Count == 0 && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(5); }
        Assert.That(reads, Has.Count.EqualTo(1)); Assert.That(reads[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.ReadOldestPending)); Assert.That(reads[0].Event, Is.Null); Assert.That(reads[0].TransportBytes, Is.Null);
    }
    private void WaitForBlockedFlush(BlockingBoundaryThree blocker)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!blocker.Entered.IsSet && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(5); }
        Assert.That(blocker.Entered.IsSet, Is.True, "lifecycle persistence did not reach the selected durable boundary");
    }
    private void DrainWithoutActivation(ZoneOutboxAdmissionCoordinator coordinator)
    {
        for (int i = 0; i < 80; i++) { _host.DrainCompletions(); Thread.Sleep(2); }
        Assert.That(coordinator.TryDequeueActivation(out _), Is.False);
    }
    private static ZoneOutboxIdentity Identity(ClientJoin2Packet packet) => new ZoneOutboxIdentity(packet.ZoneId, packet.ZoneGeneration, packet.UserId, packet.SessionEpoch, packet.PlacementId);
    private static ClientJoin2Packet Join(int offset = 0) => new ClientJoin2Packet { ProtocolVersion = 2, SessionId = Id(11 + offset), UserId = "alice", AuthSessionId = Id(12 + offset), SessionEpoch = 2, ConsumerEpoch = 3, ConsumerClaimId = Id(14 + offset), GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7, PlacementId = Id(15 + offset), ZoneId = Zone, ZoneName = "forest", ZoneGeneration = 7, AdmissionAttemptId = Id(16 + offset), AdmissionPurpose = "Initial", TransferId = string.Empty };
    private static ZoneAdmissionCommitted2Packet Committed(ClientJoin2Packet p) => new ZoneAdmissionCommitted2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private static ZoneInitialAdmissionCancel2Packet Cancel(ClientJoin2Packet p) => new ZoneInitialAdmissionCancel2Packet { SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private static ClientJoin2Packet Copy(ClientJoin2Packet p) => new ClientJoin2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private static string Id(int value) => "00000000-0000-0000-0000-" + value.ToString("D12");
    private static ZoneOutboxTrustedConnectionContext Trusted(Func<bool> current)
    {
        object connection = new object(); ConstructorInfo constructor = typeof(ZoneOutboxTrustedConnectionContext).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(object), typeof(Func<object, ClientJoin2Packet, bool>) }, null);
        return (ZoneOutboxTrustedConnectionContext)constructor.Invoke(new object[] { connection, new Func<object, ClientJoin2Packet, bool>((identity, join) => current()) });
    }
    private void DrainHost(ZoneOutboxAdmissionCoordinator coordinator, Func<bool> done) { DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!done() && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(5); } _host.DrainCompletions(); Assert.That(done(), Is.True); }
    private void DrainRuntime(Func<bool> done) { DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!done() && DateTime.UtcNow < deadline) { _runtime.DrainCompletions(); Thread.Sleep(5); } _runtime.DrainCompletions(); }
    private void DrainHostShutdown() { DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!_host.ShutdownCompleted && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(5); } Assert.That(_host.ShutdownCompleted, Is.True, "host must drain and complete its own runtime shutdown"); }
    private sealed class Provider : IZoneOutboxOwnershipLeaseProvider, IZoneLifecycleAuthorityRuntimeWriteFaultProvider
    {
        internal IZoneLifecycleAuthorityWriteFaultInjector LifecycleFaults;
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { return new Lease(identity, mode); }
        public IZoneLifecycleAuthorityWriteFaultInjector GetLifecycleWriteFaultInjector(ZoneOutboxIdentity identity, ZonePlacementOpenMode mode) => LifecycleFaults;
    }
    private sealed class Lease : IZoneOutboxOwnershipLease { public Lease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { Identity = identity; Mode = mode; } public ZoneOutboxIdentity Identity { get; private set; } public ZoneOutboxOwnershipMode Mode { get; private set; } public long FencingToken { get { return 1; } } public bool IsCurrent { get { return true; } } public void Dispose() { } }
    private sealed class BlockingBoundaryThree : IZoneLifecycleAuthorityWriteFaultInjector
    {
        private readonly int _target; private int _seen;
        internal BlockingBoundaryThree(int target) { _target = target; }
        internal ManualResetEventSlim Entered { get; } = new ManualResetEventSlim(false);
        internal ManualResetEventSlim Release { get; } = new ManualResetEventSlim(false);
        public void AfterFlush(int boundary)
        {
            if (boundary != 3 || Interlocked.Increment(ref _seen) != _target) return;
            Entered.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("test did not release lifecycle flush");
        }
    }
    private sealed class ThrowingBoundaryThree : IZoneLifecycleAuthorityWriteFaultInjector
    {
        private readonly int _target; private int _seen;
        internal ThrowingBoundaryThree(int target) { _target = target; }
        public void AfterFlush(int boundary)
        {
            if (boundary == 3 && Interlocked.Increment(ref _seen) == _target) throw new IOException("injected lifecycle persistence failure");
        }
    }
}
