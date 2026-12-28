using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;

public sealed class ZoneTransferSkillHandoffDirectTests
{
    private string _directory;
    private ZonePlacementOutboxRuntime _runtime;
    private ZoneOutboxRuntimeHost _host;
    private Provider _provider;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "handoff-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _provider = new Provider();
        _runtime = new ZonePlacementOutboxRuntime(_provider, 2, 2, 8192);
        _host = new ZoneOutboxRuntimeHost(_runtime, new ZoneOutboxLifecycleRegistry(2));
    }

    [TearDown]
    public void TearDown()
    {
        _host.Dispose();
        Wait(() => _host.ShutdownCompleted);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Test]
    public void PreparedImport_RejectsWrongMacAndRevokesOnCancel_WhileExactDuplicateIsStable()
    {
        bool current = true;
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => current);
        var admission = new ZoneOutboxAdmissionCoordinator(_host, new ZoneOutboxStorageLocator(_directory),
            new ZoneOutboxLimits(8, 8192, TimeSpan.FromMinutes(5), 65536), 2);
        ClientJoin2Packet join = Join();
        Assert.That(admission.TryBeginInitialJoin(join, join.ZoneId, join.ZoneGeneration), Is.True);
        ZoneTransferAdmissionTuple destination = Tuple(join);
        byte[] key = Key();
        var receiver = new ZoneTransferSkillHandoffImportCoordinator(key, 1, Catalog(), () => 100);
        ZoneTransferSkillHandoffPayload payload = Payload(destination);
        ZoneTransferSkillHandoff2Packet packet = Packet(payload, key);
        packet.Mac = new string('0', 64);
        Assert.That(receiver.TryValidateForPreparedOpen(packet, destination, out _), Is.False);
        for(int i=0;i<3;i++)_host.DrainCompletions();
        Assert.That(admission.TryDequeueResult(out _), Is.False, "invalid handoff cannot create the destination journal");
        packet.Mac = ZoneTransferHandoffSecret.Sign(payload, key);
        Assert.That(receiver.TryValidateForPreparedOpen(packet, destination, out ZoneLifecycleSignedHandoff handoff), Is.True);
        Assert.That(admission.TryAuthorizePreparedTransfer(destination, handoff, trusted), Is.True);
        ZoneInitialAdmissionResult2Packet ready = null;
        Wait(() =>
        {
            _host.DrainCompletions();
            return admission.TryDequeueResult(out ready);
        });
        Assert.That(ready, Is.Not.Null);
        Assert.That(admission.TryMarkReadyPublished(ready), Is.True);

        Assert.That(admission.TryGetPreparedTransferAdmissionSnapshot(destination, trusted, out PreparedTransferAdmissionSnapshot snapshot), Is.True);
        packet.Mac = new string('0', 64);
        Assert.That(receiver.TryImport(packet, snapshot, out _), Is.False);
        packet.Mac = ZoneTransferHandoffSecret.Sign(payload, key);
        Assert.That(receiver.TryImport(packet, snapshot, out ZoneTransferSkillHandoffAck2Packet first), Is.True);
        Assert.That(receiver.TryImport(packet, snapshot, out ZoneTransferSkillHandoffAck2Packet duplicate), Is.True);
        Assert.That(duplicate.Acknowledgement, Is.EqualTo(first.Acknowledgement));
        Assert.That(receiver.Count, Is.EqualTo(1));

        Assert.That(admission.TryCommitPreparedTransfer(destination, snapshot, trusted, out ZoneAdmissionCommitted2Packet committed), Is.True);
        Assert.That(committed.TransferId, Is.EqualTo(destination.TransferId)); Assert.That(admission.CanAcceptLifecycleEvent(join), Is.False);
        ZoneAdmissionActivationReady activation = null; Wait(() => { _host.DrainCompletions(); return admission.TryDequeueActivation(out activation); });
        Assert.That(activation.Join.AdmissionPurpose, Is.EqualTo("Transfer")); Assert.That(admission.CanAcceptLifecycleEvent(join), Is.True);
        Assert.That(admission.TryCompleteGameplayActivation(activation.Join, out ZoneAdmissionCommittedReceipt2Packet transferReceipt), Is.True); Assert.That(transferReceipt, Is.Null);

        admission.Cancel(Cancel(join));
        Assert.That(receiver.TryImport(packet, snapshot, out _), Is.False);
        current = false;
        Assert.That(receiver.TryImport(packet, snapshot, out _), Is.False);
    }

    [Test]
    public void RetiredDestination_ReleasesOnlyExactImportAndAllowsMoreVisitsThanCapacity()
    {
        var ledger = new ZoneTransferSkillHandoffImportLedger(1, Catalog());
        ClientJoin2Packet join = Join();
        for (int visit = 0; visit < 6; visit++)
        {
            join.PlacementId = Id(300 + visit * 3);
            join.AdmissionAttemptId = Id(301 + visit * 3);
            join.TransferId = Id(302 + visit * 3);
            ZoneTransferAdmissionTuple destination = Tuple(join);
            var payload = new ZoneTransferSkillHandoffPayload(Id(400 + visit), join.TransferId, Source(destination), destination,
                new[] { new ZoneTransferSkillCooldown("s", 1) });
            string hash = payload.PayloadHash();
            Assert.That(ledger.TryImport(payload, hash, destination.GatewayInstanceId, destination, 100, out string ack), Is.True);
            Assert.That(ledger.TryImport(payload, hash, destination.GatewayInstanceId, destination, 101, out string replay), Is.True);
            Assert.That(replay, Is.EqualTo(ack));
            Assert.That(ledger.Count, Is.EqualTo(1));

            var wrong = new ZoneTransferAdmissionTuple(destination.ProtocolVersion, destination.SessionId, destination.UserId,
                destination.AuthSessionId, destination.SessionEpoch, destination.ConsumerEpoch, destination.ConsumerClaimId,
                destination.GatewayInstanceId, destination.RoutingOwnerFencingToken, destination.PlacementId, destination.ZoneId,
                destination.ZoneName, destination.ZoneGeneration, Id(500 + visit), destination.AdmissionPurpose, destination.TransferId);
            Assert.That(ledger.TryReleaseRetiredDestination(wrong), Is.False);
            Assert.That(ledger.Count, Is.EqualTo(1));
            Assert.That(ledger.TryReleaseRetiredDestination(destination), Is.True);
            Assert.That(ledger.Count, Is.Zero);
            Assert.That(ledger.TryGetForActivation(payload.HandoffId, hash, destination, 102, out _, out _), Is.False);
        }
    }

    [Test]
    public void PreparedImport_FailsClosedWithoutCatalogAuthorityAndRejectsCatalogViolations()
    {
        Assert.Throws<ArgumentException>(() => new ZoneTransferSkillHandoffImportCoordinator(Key(), 1, null, () => 0));
        ZoneTransferSkillHandoffPayload valid = Payload(Tuple(Join()));
        Assert.That(valid.IsValid(Catalog(), out _), Is.True);
        var unknown = new ZoneTransferSkillHandoffPayload(valid.HandoffId, valid.TransferId, valid.Source, valid.Destination,
            new[] { new ZoneTransferSkillCooldown("unknown", 1) });
        Assert.That(unknown.IsValid(Catalog(), out _), Is.False);
        var excessive = new ZoneTransferSkillHandoffPayload(valid.HandoffId, valid.TransferId, valid.Source, valid.Destination,
            new[] { new ZoneTransferSkillCooldown("s", 1001) });
        Assert.That(excessive.IsValid(Catalog(), out _), Is.False);
    }

    [Test]
    public void Payload_RequiresSameGatewayAuthorityAndDistinctPlacements()
    {
        ZoneTransferSkillHandoffPayload valid = Payload(Tuple(Join()));
        Assert.That(valid.IsValid(Catalog(), out _), Is.True);

        ZoneTransferAdmissionTuple wrongGateway = Source(valid.Destination, gatewayInstanceId: "other-gateway");
        Assert.That(new ZoneTransferSkillHandoffPayload(valid.HandoffId, valid.TransferId, wrongGateway, valid.Destination, valid.Cooldowns)
            .IsValid(Catalog(), out string gatewayReason), Is.False);
        Assert.That(gatewayReason, Is.EqualTo("MismatchedBinding"));

        ZoneTransferAdmissionTuple wrongFence = Source(valid.Destination, routingOwnerFencingToken: valid.Destination.RoutingOwnerFencingToken + 1);
        Assert.That(new ZoneTransferSkillHandoffPayload(valid.HandoffId, valid.TransferId, wrongFence, valid.Destination, valid.Cooldowns)
            .IsValid(Catalog(), out string fenceReason), Is.False);
        Assert.That(fenceReason, Is.EqualTo("MismatchedBinding"));

        ZoneTransferAdmissionTuple samePlacement = Source(valid.Destination, placementId: valid.Destination.PlacementId);
        Assert.That(new ZoneTransferSkillHandoffPayload(valid.HandoffId, valid.TransferId, samePlacement, valid.Destination, valid.Cooldowns)
            .IsValid(Catalog(), out string placementReason), Is.False);
        Assert.That(placementReason, Is.EqualTo("SamePlacement"));
    }

    [Test]
    public void TransferCommitPersistsOpenCommitIntentThenActiveKeepsOutboxAndClearsIncomingCorrelation()
    {
        ZoneOutboxTrustedConnectionContext trusted = Trusted(() => true);
        var admission = new ZoneOutboxAdmissionCoordinator(_host, new ZoneOutboxStorageLocator(_directory),
            new ZoneOutboxLimits(8, 8192, TimeSpan.FromMinutes(5), 65536), 2);
        ClientJoin2Packet join = Join();
        ZoneTransferAdmissionTuple destination = Tuple(join);
        ZoneTransferSkillHandoffPayload payload = Payload(destination);
        ZoneTransferSkillHandoff2Packet packet = Packet(payload, Key());
        var receiver = new ZoneTransferSkillHandoffImportCoordinator(Key(), 1, Catalog(), () => 100);

        Assert.That(admission.TryBeginInitialJoin(join, join.ZoneId, join.ZoneGeneration), Is.True);
        Assert.That(receiver.TryValidateForPreparedOpen(packet, destination, out ZoneLifecycleSignedHandoff handoff), Is.True);
        Assert.That(admission.TryAuthorizePreparedTransfer(destination, handoff, trusted), Is.True);
        ZoneInitialAdmissionResult2Packet ready = null;
        Wait(() => admission.TryDequeueResult(out ready));
        Assert.That(admission.TryMarkReadyPublished(ready), Is.True);
        Assert.That(admission.TryGetPreparedTransferAdmissionSnapshot(destination, trusted, out PreparedTransferAdmissionSnapshot snapshot), Is.True);
        Assert.That(admission.TryCommitPreparedTransfer(destination, snapshot, trusted, out _), Is.True);

        _host.DrainCompletions();
        WaitRuntimeOnly(() => CurrentAuthority(join.PlacementId)?.Phase == ZoneLifecycleAuthorityPhase.CommitIntent);
        ZoneLifecycleAuthorityRecord commitIntent = CurrentAuthority(join.PlacementId);
        Assert.That(commitIntent.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.CommitIntent));
        Assert.That(commitIntent.Outbox.SealState, Is.EqualTo(ZoneLifecycleOutboxSealState.Open));
        Assert.That(commitIntent.Outbox.LastIssuedSequence, Is.EqualTo(0));
        Assert.That(commitIntent.Outbox.LastAcknowledgedSequence, Is.EqualTo(0));
        Assert.That(commitIntent.Outbox.FinalSequence, Is.EqualTo(-1));
        Assert.That(commitIntent.Correlations.HasTransfer, Is.True);
        Assert.That(commitIntent.Handoff, Is.Not.Null);

        ZoneAdmissionActivationReady activation = null;
        Wait(() => admission.TryDequeueActivation(out activation));
        ZoneLifecycleAuthorityRecord active = CurrentAuthority(join.PlacementId);
        Assert.That(active.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Active));
        Assert.That(active.Outbox.Identity, Is.EqualTo(commitIntent.Outbox.Identity));
        Assert.That(active.Outbox.SealState, Is.EqualTo(commitIntent.Outbox.SealState));
        Assert.That(active.Outbox.LastIssuedSequence, Is.EqualTo(commitIntent.Outbox.LastIssuedSequence));
        Assert.That(active.Outbox.LastAcknowledgedSequence, Is.EqualTo(commitIntent.Outbox.LastAcknowledgedSequence));
        Assert.That(active.Outbox.FinalSequence, Is.EqualTo(commitIntent.Outbox.FinalSequence), "P0 requires CommitIntent to Active to preserve the exact open outbox snapshot");
        Assert.That(active.Correlations.HasTransfer, Is.False);
        Assert.That(active.Handoff, Is.Null);
        Assert.That(admission.TryCompleteGameplayActivation(activation.Join, out _), Is.True);
    }

    private void Wait(Func<bool> done)
    {
        DateTime end = DateTime.UtcNow.AddSeconds(5);
        bool completed = done();
        while (!completed && DateTime.UtcNow < end) { _host.DrainCompletions(); Thread.Sleep(5); completed = done(); }
        Assert.That(completed, Is.True);
    }

    private ZoneLifecycleAuthorityRecord CurrentAuthority(string placementId)
    {
        var placements = (IDictionary)typeof(ZonePlacementOutboxRuntime).GetField("_placements", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_runtime);
        object placement = placements[placementId];
        if (placement == null) return null;
        var authority = (ZoneLifecycleAuthorityHandle)placement.GetType().GetField("LifecycleAuthority", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetValue(placement);
        return authority?.Current;
    }

    private void WaitRuntimeOnly(Func<bool> done)
    {
        DateTime end = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < end) { _runtime.DrainCompletions(); Thread.Sleep(5); }
        Assert.That(done(), Is.True, "timed out waiting for the isolated runtime completion");
    }

    private static TransferSkillCatalogSnapshot Catalog()
        => new TransferSkillCatalogSnapshot(new[] { new TransferSkillCatalogEntry("s", 1000) }, maximumSkillIdUtf8Bytes: 1);

    private static byte[] Key()
    {
        var key = new byte[32];
        for (int i = 0; i < key.Length; i++) key[i] = (byte)(i + 1);
        return key;
    }

    private static ZoneTransferSkillHandoffPayload Payload(ZoneTransferAdmissionTuple destination)
        => new ZoneTransferSkillHandoffPayload(Id(91), destination.TransferId, Source(destination), destination,
            new[] { new ZoneTransferSkillCooldown("s", 1) });

    private static ZoneTransferSkillHandoff2Packet Packet(ZoneTransferSkillHandoffPayload payload, byte[] key)
        => new ZoneTransferSkillHandoff2Packet { PayloadBase64 = payload.EncodeBase64(), PayloadHash = payload.PayloadHash(), Mac = ZoneTransferHandoffSecret.Sign(payload, key) };

    private static ZoneTransferAdmissionTuple Source(ZoneTransferAdmissionTuple destination, string gatewayInstanceId = null,
        long? routingOwnerFencingToken = null, string placementId = null) => new ZoneTransferAdmissionTuple(
        destination.ProtocolVersion, destination.SessionId, destination.UserId, destination.AuthSessionId, destination.SessionEpoch,
        destination.ConsumerEpoch, destination.ConsumerClaimId, gatewayInstanceId ?? destination.GatewayInstanceId,
        routingOwnerFencingToken ?? destination.RoutingOwnerFencingToken, placementId ?? Id(92), Id(93), "source", 2, Id(94), "Initial", string.Empty);

    private static ZoneTransferAdmissionTuple Tuple(ClientJoin2Packet packet) => new ZoneTransferAdmissionTuple(
        packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch,
        packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId,
        packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId);

    private static ClientJoin2Packet Join() => new ClientJoin2Packet
    {
        SessionId = "s", UserId = "u", AuthSessionId = Id(1), SessionEpoch = 1, ConsumerEpoch = 1,
        ConsumerClaimId = Id(2), GatewayInstanceId = "g", RoutingOwnerFencingToken = 1, PlacementId = Id(3),
        ZoneId = Id(4), ZoneName = "z", ZoneGeneration = 1, AdmissionAttemptId = Id(5), AdmissionPurpose = "Transfer", TransferId = Id(6),
    };

    private static ZoneInitialAdmissionCancel2Packet Cancel(ClientJoin2Packet packet) => new ZoneInitialAdmissionCancel2Packet
    {
        SessionId = packet.SessionId, UserId = packet.UserId, AuthSessionId = packet.AuthSessionId,
        SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId,
        GatewayInstanceId = packet.GatewayInstanceId, RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken,
        PlacementId = packet.PlacementId, ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration,
        AdmissionAttemptId = packet.AdmissionAttemptId, AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId,
    };

    private static string Id(int value) => new Guid(value, 0, 0, new byte[8]).ToString("D");

    private static ZoneOutboxTrustedConnectionContext Trusted(Func<bool> current)
        => (ZoneOutboxTrustedConnectionContext)typeof(ZoneOutboxTrustedConnectionContext)
            .GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(object), typeof(Func<object, ClientJoin2Packet, bool>) }, null)
            .Invoke(new object[] { new object(), new Func<object, ClientJoin2Packet, bool>((_, __) => current()) });

    private sealed class Provider : IZoneOutboxOwnershipLeaseProvider
    {
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) => new Lease(identity, mode);
    }

    private sealed class Lease : IZoneOutboxOwnershipLease
    {
        public Lease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { Identity = identity; Mode = mode; }
        public ZoneOutboxIdentity Identity { get; private set; }
        public ZoneOutboxOwnershipMode Mode { get; private set; }
        public long FencingToken => 1;
        public bool IsCurrent => true;
        public void Dispose() { }
    }
}
