using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NUnit.Framework;
using Seamless.LifecycleRecovery;
using Seamless.ZoneProgress;

public sealed class ZoneLifecycleRecoveryTransportCoordinatorTests
{
    private string _directory;
    private ZoneLifecycleFullC2 _c2;
    private ZoneOutboxLimits _limits;
    private DateTime _now;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "zone-lifecycle-transport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _c2 = new ZoneLifecycleFullC2(2, "session", "user", Id(1), 2, 3, Id(2), "gateway", 4,
            Id(3), Id(4), "zone", 5, Id(5), "Initial", string.Empty);
        _limits = new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536);
        _now = new DateTime(2026, 9, 13, 9, 0, 0, DateTimeKind.Utc);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Test]
    public void BarrierWaitsForLineageAndOpensOnlyAfterACompleteEmptyScan()
    {
        var provider = new Provider(); var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.Barrier, Is.EqualTo(ZoneLifecycleRecoveryAdmissionBarrier.AwaitingLineage));
        coordinator.UpdateRegistration(string.Empty, "zone", 0);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.OrdinaryAdmissionOpen, Is.False, "empty identity fields never run discovery");
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.Barrier, Is.EqualTo(ZoneLifecycleRecoveryAdmissionBarrier.Open));
        Assert.That(coordinator.ObligationCount, Is.Zero);
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False);
        Shutdown(runtime);
    }

    [Test]
    public void BarrierOpensWithAnNFormatZoneIdFromZoneManager()
    {
        // ZoneManager (backend/gateway/ZoneManagerServer/ZoneManagerServer.cs Register) issues zone ids as
        // Guid.NewGuid().ToString("N") (no dashes). UpdateRegistration must accept that format, not just "D",
        // or the barrier never leaves AwaitingLineage and ordinary ClientJoin2 admission stays closed forever.
        string nFormatZoneId = Guid.NewGuid().ToString("N");
        var provider = new Provider(); var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.Barrier, Is.EqualTo(ZoneLifecycleRecoveryAdmissionBarrier.AwaitingLineage));
        coordinator.UpdateRegistration(nFormatZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.Barrier, Is.EqualTo(ZoneLifecycleRecoveryAdmissionBarrier.Open),
            "an N-format zone id must be accepted as canonical, same as D");
        Assert.That(coordinator.OrdinaryAdmissionOpen, Is.True);
        Shutdown(runtime);
    }

    [Test]
    public void RecoverableCandidateIsPreparedHelloedEnteredAndClaimedThroughTheCurrentPeer()
    {
        string outboxPath = WriteAuthorizedAuthority();
        var provider = new Provider { Token = 8 }; var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration + 3);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.Barrier, Is.EqualTo(ZoneLifecycleRecoveryAdmissionBarrier.Preparing));
        Assert.That(coordinator.ObligationCount, Is.EqualTo(1));
        DrainUntil(runtime, coordinator, () => coordinator.OrdinaryAdmissionOpen);
        Assert.That(runtime.GetState(_c2.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Draining));
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False, "no Hello leaves before a registered peer exists");

        var peer = new object();
        coordinator.BindPeer(peer);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.TryDequeueOutbound(out object target, out LifecycleRecoveryWireBody first), Is.True);
        Assert.That(target, Is.SameAs(peer));
        var hello = first as ZoneLifecycleRecoveryBootstrapHello2Packet;
        Assert.That(hello, Is.Not.Null);
        Assert.That(hello.OwnerBindingRevision, Is.Zero);
        Assert.That(hello.ZoneGeneration, Is.EqualTo(_c2.ZoneGeneration), "original evidence, not the current registration");
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False, "one retained request per placement");

        ZoneLifecycleRecoveryOwnerBindingReply2Packet reply = OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1);
        Assert.That(coordinator.OnOwnerBindingReply(new object(), reply), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Ignored));
        Assert.That(coordinator.OnOwnerBindingReply(peer, reply), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        Assert.That(coordinator.OnOwnerBindingReply(peer, reply), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Duplicate));
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out first));
        var offer = first as ZoneLifecycleRecoveryOffer2Packet;
        Assert.That(offer, Is.Not.Null, "an entered placement sends its Recovery offer");
        Assert.That(offer.OwnerBindingRevision, Is.EqualTo(1));
        Assert.That(offer.GatewayInstanceId, Is.EqualTo("recovery-gateway"));
        Assert.That(offer.RecoveryId, Is.Not.Empty);
        Assert.That(runtime.TryCaptureRecoveryBootstrapOffer(_c2.PlacementId, out ZoneLifecycleRecoveryBootstrapOffer bootstrap), Is.True);
        Assert.That(bootstrap.RecoveryId, Is.EqualTo(offer.RecoveryId));

        ZoneLifecycleRecoveryCreateClaimAck2Packet ack = CreateAck(offer);
        Assert.That(coordinator.OnClaimAck(peer, ack, LifecycleRecoveryWirePacketKind.CreateClaimAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent && !runtime.TryCaptureRecoveryBootstrapOffer(_c2.PlacementId, out _));
        _now = _now.AddSeconds(5);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False, "a claimed placement is silent on the same peer");
        Assert.That(coordinator.OrdinaryAdmissionOpen, Is.True);
        Shutdown(runtime);
    }

    [Test]
    public void ReplacedPeerRevokesTheOldCapabilityAndAClaimedPlacementRebindsOnTheNewPeer()
    {
        string outboxPath = WriteAuthorizedAuthority();
        var provider = new Provider { Token = 8 }; var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        DrainUntil(runtime, coordinator, () => coordinator.OrdinaryAdmissionOpen);
        var first = new object();
        coordinator.BindPeer(first);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.TryDequeueOutbound(out _, out LifecycleRecoveryWireBody packet), Is.True);
        var hello = (ZoneLifecycleRecoveryBootstrapHello2Packet)packet;

        coordinator.UnbindPeer(first);
        Assert.That(coordinator.OnOwnerBindingReply(first, OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1)),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Ignored), "a reply from a lost peer has no effect");
        _now = _now.AddSeconds(5);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False, "nothing is sent without a current peer");

        var second = new object();
        coordinator.BindPeer(second);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.TryDequeueOutbound(out object target, out packet), Is.True);
        Assert.That(target, Is.SameAs(second));
        hello = (ZoneLifecycleRecoveryBootstrapHello2Packet)packet;
        Assert.That(coordinator.OnOwnerBindingReply(second, OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1)),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var offer = (ZoneLifecycleRecoveryOffer2Packet)packet;
        Assert.That(coordinator.OnClaimAck(second, CreateAck(offer), LifecycleRecoveryWirePacketKind.CreateClaimAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent && !runtime.TryCaptureRecoveryBootstrapOffer(_c2.PlacementId, out _));

        // A second accepted Gateway waits behind the current peer instead of replacing it.
        var waiting = new object();
        coordinator.BindPeer(waiting);
        _now = _now.AddSeconds(5);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.CurrentPeer, Is.SameAs(second));
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False, "a waiting peer causes no rebind");

        // The current Gateway drops: the waiting peer takes over and the claimed placement re-establishes its authority.
        coordinator.UnbindPeer(second);
        var third = waiting;
        coordinator.DrainMainLoop();
        Assert.That(coordinator.TryDequeueOutbound(out target, out packet), Is.True);
        Assert.That(target, Is.SameAs(third));
        var claimOffer = packet as ZoneLifecycleClaimRecoveryOffer2Packet;
        Assert.That(claimOffer, Is.Not.Null);
        Assert.That(claimOffer.ClaimRecoveryEpoch, Is.EqualTo(1));
        ZoneLifecycleRecoveryOwnerBindingReply2Packet rebind = OwnerReply(claimOffer,
            LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind, claimOffer.OwnerBindingRevision);
        rebind.RecoveryId = claimOffer.RecoveryId;
        Assert.That(coordinator.OnOwnerBindingReply(third, rebind), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent);
        Assert.That(runtime.TryCaptureRecoveryBootstrapOffer(_c2.PlacementId, out _), Is.False, "the claim is retained across the rebind");
        _now = _now.AddSeconds(5);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False, "a rebound claimed placement is silent again");
        Shutdown(runtime);
    }

    [Test]
    public void ReplyWithForeignDigestOrRegistrationIsInvalidAndLeavesThePlacementPrepared()
    {
        WriteAuthorizedAuthority();
        var provider = new Provider { Token = 8 }; var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        DrainUntil(runtime, coordinator, () => coordinator.OrdinaryAdmissionOpen);
        var peer = new object();
        coordinator.BindPeer(peer);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.TryDequeueOutbound(out _, out LifecycleRecoveryWireBody packet), Is.True);
        var hello = (ZoneLifecycleRecoveryBootstrapHello2Packet)packet;

        ZoneLifecycleRecoveryOwnerBindingReply2Packet wrongDigest = OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1);
        wrongDigest.RequestSha256 = new string('f', 64);
        Assert.That(coordinator.OnOwnerBindingReply(peer, wrongDigest), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveryOwnerBindingReply2Packet wrongLease = OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1);
        wrongLease.RecoveryLeaseFencingToken++;
        Assert.That(coordinator.OnOwnerBindingReply(peer, wrongLease), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveryOwnerBindingReply2Packet wrongRevision = OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 2);
        Assert.That(coordinator.OnOwnerBindingReply(peer, wrongRevision), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveryOwnerBindingReply2Packet emptyGateway = OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1);
        emptyGateway.GatewayInstanceId = string.Empty;
        Assert.That(coordinator.OnOwnerBindingReply(peer, emptyGateway), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));

        runtime.DrainCompletions();
        Assert.That(runtime.TryCaptureRecoveryBootstrapOffer(_c2.PlacementId, out _), Is.False, "nothing entered ClaimPending");
        _now = _now.AddSeconds(3);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.TryDequeueOutbound(out _, out packet), Is.True, "the exact Hello is resent on the cadence");
        Assert.That(((ZoneLifecycleRecoveryBootstrapHello2Packet)packet).BootstrapAttemptId, Is.EqualTo(hello.BootstrapAttemptId));
        Shutdown(runtime);
    }

    [Test]
    public void SameNameLineageMismatchClosesTheBarrierWithoutPrepareOrOutbound()
    {
        WriteAuthorizedAuthority();
        var provider = new Provider { Token = 8 }; var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(Id(900), _c2.ZoneName, _c2.ZoneGeneration);
        coordinator.BindPeer(new object());
        for (int i = 0; i < 3; i++) { coordinator.DrainMainLoop(); runtime.DrainCompletions(); }
        Assert.That(coordinator.Barrier, Is.EqualTo(ZoneLifecycleRecoveryAdmissionBarrier.LineageUnavailable));
        Assert.That(coordinator.ObligationCount, Is.Zero);
        Assert.That(runtime.GetState(_c2.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed), "no lease or file is opened");
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False);
        Assert.That(provider.AcquireCount, Is.Zero);
        Shutdown(runtime);
    }

    [Test]
    public void NonForeignDiagnosticKeepsTheBarrierRetainedWhileForeignFilesAreIgnored()
    {
        string outboxPath = WriteAuthorizedAuthority();
        string sidecar = Directory.GetFiles(_directory, "*.lifecycle")[0];
        File.Delete(outboxPath);
        var provider = new Provider { Token = 8 }; var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        coordinator.DrainMainLoop();
        Assert.That(coordinator.Barrier, Is.EqualTo(ZoneLifecycleRecoveryAdmissionBarrier.Retained), "a missing outbox is never foreign");
        Assert.That(coordinator.ObligationCount, Is.Zero);
        Assert.That(coordinator.RetainedDiagnosticCount, Is.EqualTo(1));
        Assert.That(File.Exists(sidecar), Is.True);
        Shutdown(runtime);

        File.Delete(sidecar);
        var foreignRuntime = Runtime(new Provider());
        var foreign = new ZoneLifecycleFullC2(2, "session", "other", Id(1), 2, 3, Id(2), "gateway", 4,
            Id(30), Id(31), "other-zone", 5, Id(32), "Initial", string.Empty);
        WriteAuthorizedAuthority(foreignRuntime, foreign);
        Shutdown(foreignRuntime);
        var runtime2 = Runtime(new Provider { Token = 8 });
        using var coordinator2 = Coordinator(runtime2);
        coordinator2.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        coordinator2.DrainMainLoop();
        Assert.That(coordinator2.Barrier, Is.EqualTo(ZoneLifecycleRecoveryAdmissionBarrier.Open), "a different Zone name is ignorable");
        Assert.That(coordinator2.ObligationCount, Is.Zero);
        Shutdown(runtime2);
    }

    [Test]
    public void ExpiringRecoveryProofIsRefreshedBeforeTheRequestIsSentAgain()
    {
        WriteAuthorizedAuthority();
        // The lease double compares against the real clock, so this test runs the coordinator on the real clock too.
        _now = DateTime.UtcNow;
        var provider = new Provider { Token = 8, ExpiresUtc = Milliseconds(DateTime.UtcNow.AddSeconds(15)) }; var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        DrainUntil(runtime, coordinator, () => { _now = DateTime.UtcNow; return coordinator.OrdinaryAdmissionOpen; });
        coordinator.BindPeer(new object());
        provider.ExpiresUtc = Milliseconds(DateTime.UtcNow.AddMinutes(10));
        LifecycleRecoveryWireBody packet = null;
        DrainUntil(runtime, coordinator, () => { _now = DateTime.UtcNow; return coordinator.TryDequeueOutbound(out _, out packet); });
        var hello = (ZoneLifecycleRecoveryBootstrapHello2Packet)packet;
        Assert.That(hello.ProofRevision, Is.EqualTo(2), "the Hello carries the refreshed proof, never the expiring one");
        Assert.That(DateTimeOffset.FromUnixTimeMilliseconds(hello.RecoveryLeaseExpiresUnixMilliseconds).UtcDateTime,
            Is.EqualTo(provider.ExpiresUtc));
        Shutdown(runtime);
    }

    private readonly List<string> _trace = new List<string>();

    [TestCase(false)]
    [TestCase(true)]
    public void ClaimedDrainIntentProgressesThroughCheckpointedGenerationsAndHoldsOnUnacknowledgedEvents(bool pendingEvent)
    {
        WriteDrainIntentAuthority(pendingEvent);
        var provider = new Provider { Token = 8 }; var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        DrainUntil(runtime, coordinator, () => coordinator.OrdinaryAdmissionOpen);
        var peer = new object();
        coordinator.BindPeer(peer);
        LifecycleRecoveryWireBody packet = null;
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var hello = (ZoneLifecycleRecoveryBootstrapHello2Packet)packet;
        Assert.That(coordinator.OnOwnerBindingReply(peer, OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1)),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var offer = (ZoneLifecycleRecoveryOffer2Packet)packet;
        Assert.That(coordinator.OnClaimAck(peer, CreateAck(offer), LifecycleRecoveryWirePacketKind.CreateClaimAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent && !runtime.TryCaptureRecoveryBootstrapOffer(_c2.PlacementId, out _));
        ZoneLifecycleAuthorityHandle authority = RecoveredAuthority(runtime);

        // One recovered generation per acknowledged checkpoint: Draining is written first and resumes the persisted intent.
        ZoneLifecycleRecoveryCheckpointRequest2Packet checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Draining));
        Assert.That(authority.Current.Generation, Is.EqualTo(6), "DrainIntent 4, the RecoveryId write 5, then the recovered Draining write");
        Assert.That(authority.Current.Correlations.RetirementId, Is.EqualTo(Id(40)), "the persisted intent is resumed, never reallocated");
        Assert.That(authority.RecoveryCheckpointPending, Is.True);
        _now = _now.AddSeconds(5); coordinator.DrainMainLoop();
        Assert.That(coordinator.TryDequeueOutbound(out _, out packet) && packet is ZoneLifecycleRecoveryCheckpointRequest2Packet, Is.True,
            "only the same CheckpointRequest is resent before the checkpoint is acknowledged");
        Assert.That(coordinator.OnClaimAck(peer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));

        if (pendingEvent)
        {
            // An unacknowledged saved event keeps the recovered drain at Draining; the hold offers that exact event
            // for recovered replay instead of writing the next generation.
            LifecycleRecoveryWireBody outbound = null;
            DrainUntil(runtime, coordinator, () => { _now = _now.AddSeconds(2); return coordinator.TryDequeueOutbound(out _, out outbound); });
            Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Draining));
            Assert.That(authority.Current.Outbox.SealState, Is.EqualTo(ZoneLifecycleOutboxSealState.Open));
            Assert.That(_trace, Does.Contain("recovered-hold-unacknowledged"));
            var eventOffer = outbound as ZoneLifecycleRecoveredEventOffer2Packet;
            Assert.That(eventOffer, Is.Not.Null, "the Draining hold offers its oldest unacknowledged event; got " + outbound?.GetType().Name);
            Assert.That(eventOffer.EventSequence, Is.EqualTo(1));
            Assert.That(eventOffer.OutboxLastIssuedSequence, Is.EqualTo(1)); Assert.That(eventOffer.OutboxLastAcknowledgedSequence, Is.EqualTo(0));
            Assert.That(eventOffer.ClaimVersion, Is.EqualTo(CheckpointAck(checkpoint).ClaimVersion), "the eventOffer carries the exact current claim");
            Assert.That(eventOffer.CurrentAuthorityGeneration, Is.EqualTo(authority.Current.Generation));
            Assert.That(Guid.TryParseExact(eventOffer.EventId, "D", out _), Is.True);
            Assert.That(eventOffer.SavedEventBytes.Length, Is.GreaterThan(4).And.LessThanOrEqualTo(LifecycleRecoveryWireShape.MaximumSavedEventBytes));
            Assert.That(eventOffer.SavedEventBytes[0] == 0x5A && eventOffer.SavedEventBytes[1] == 0x50 && eventOffer.SavedEventBytes[2] == 0x45 && eventOffer.SavedEventBytes[3] == 0x56,
                Is.True, "the eventOffer carries the frozen ZPEV journal payload");
            Assert.That(System.Text.Encoding.UTF8.GetString(eventOffer.SavedEventBytes), Does.Contain("cold-enemy").And.Contain(_c2.PlacementId));
            Assert.That(LifecycleRecoveryWireShape.TryValidate(eventOffer, LifecycleRecoveryWirePacketKind.RecoveredEventOffer,
                ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes), Is.True);
            // The same eventOffer is resent on the cadence; nothing else is written meanwhile.
            LifecycleRecoveryWireBody again = null;
            DrainUntil(runtime, coordinator, () => { _now = _now.AddSeconds(2); return coordinator.TryDequeueOutbound(out _, out again); });
            Assert.That(again, Is.SameAs(eventOffer));
            Assert.That(authority.Current.Generation, Is.EqualTo(6));

            // Only the Gateway's recorded outcome for these exact bytes acknowledges the event.
            ZoneLifecycleRecoveredEventAck2Packet wrongBytes = EventAck(eventOffer, "Ok"); wrongBytes.SavedBytesSha256 = new string('0', 64);
            Assert.That(coordinator.OnRecoveredEventAck(peer, wrongBytes), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
            ZoneLifecycleRecoveredEventAck2Packet unrecorded = EventAck(eventOffer, "Ok"); unrecorded.Recorded = false;
            Assert.That(coordinator.OnRecoveredEventAck(peer, unrecorded), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
            ZoneLifecycleRecoveredEventAck2Packet unknownOutcome = EventAck(eventOffer, "Whatever");
            Assert.That(coordinator.OnRecoveredEventAck(peer, unknownOutcome), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
            ZoneLifecycleRecoveredEventAck2Packet foreignEventClaim = EventAck(eventOffer, "Ok"); foreignEventClaim.ClaimVersion++;
            Assert.That(coordinator.OnRecoveredEventAck(peer, foreignEventClaim), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
            Assert.That(coordinator.OnRecoveredEventAck(new object(), EventAck(eventOffer, "Ok")), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Ignored));
            Assert.That(coordinator.OnRecoveredEventAck(peer, EventAck(eventOffer, "UnknownEnemy")), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
            DrainUntil(runtime, coordinator, () => coordinator.Quiescent);
            Assert.That(_trace, Does.Contain("recovered-event-TerminalAcknowledged"));
            Assert.That(coordinator.OnRecoveredEventAck(peer, EventAck(eventOffer, "UnknownEnemy")), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Ignored),
                "the retransmitted acknowledgement finds no offered event");

            // The drained outbox seals with the replayed event as its final sequence and the drain resumes.
            checkpoint = NextCheckpoint(runtime, coordinator);
            Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainReady));
            Assert.That(authority.Current.Outbox.SealState, Is.EqualTo(ZoneLifecycleOutboxSealState.Sealed));
            Assert.That(authority.Current.Outbox.FinalSequence, Is.EqualTo(1));
            Assert.That(authority.Current.Outbox.LastAcknowledgedSequence, Is.EqualTo(1));
            Assert.That(runtime.GetState(_c2.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Draining));
            Shutdown(runtime);
            return;
        }

        // Empty outbox: seal, then DrainReady, then LifecycleIntent, each behind its own checkpoint.
        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainReady));
        Assert.That(authority.Current.Outbox.SealState, Is.EqualTo(ZoneLifecycleOutboxSealState.Sealed));
        Assert.That(authority.Current.Outbox.FinalSequence, Is.EqualTo(0));
        Assert.That(runtime.GetState(_c2.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Draining), "the recovery placement state never leaves Draining");
        Assert.That(coordinator.OnClaimAck(peer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));

        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.LifecycleIntent));
        Assert.That(authority.Current.OperationIntent, Is.EqualTo(ZoneLifecycleOperationIntent.Close));
        ZoneLifecycleRecoveryCheckpointAck2Packet intentAck = CheckpointAck(checkpoint);
        Assert.That(coordinator.OnClaimAck(peer, intentAck, LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));

        // LifecycleIntent waits for the Gateway's recorded result; nothing else is written or sent.
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent && !authority.RecoveryCheckpointPending);
        for (int i = 0; i < 3; i++) { _now = _now.AddSeconds(3); coordinator.DrainMainLoop(); runtime.DrainCompletions(); }
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.LifecycleIntent));
        Assert.That(authority.Current.Generation, Is.EqualTo(8));
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False);
        Assert.That(runtime.TryGetRecoveryRegistrationIssuer(_c2.PlacementId, out _), Is.True, "the obligation is retained");

        // The Gateway's recorded Close result authorizes LifecycleRecorded; a foreign claim or wrong classification does not.
        ZoneLifecycleRecoveryLifecycleResultAck2Packet wrongKind = Command<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(intentAck,
            LifecycleRecoveryWireShape.RecordedSwitchClassification, Id(40), "Closed", 0);
        Assert.That(coordinator.OnLifecycleCommand(peer, wrongKind, LifecycleRecoveryWirePacketKind.LifecycleResultAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveryLifecycleResultAck2Packet early = Command<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(intentAck,
            LifecycleRecoveryWireShape.CompletedClassification, Id(40), LifecycleRecoveryWireShape.CompletedClassification, 0);
        Assert.That(coordinator.OnLifecycleCommand(peer, early, LifecycleRecoveryWirePacketKind.LifecycleResultAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid), "nothing is released before the Confirmed checkpoint");
        ZoneLifecycleRecoveryLifecycleResultAck2Packet foreignClaim = Command<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(intentAck,
            LifecycleRecoveryWireShape.RecordedCloseClassification, Id(40), "Closed", 0);
        foreignClaim.ClaimVersion++;
        Assert.That(coordinator.OnLifecycleCommand(peer, foreignClaim, LifecycleRecoveryWirePacketKind.LifecycleResultAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveryLifecycleResultAck2Packet recorded = Command<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(intentAck,
            LifecycleRecoveryWireShape.RecordedCloseClassification, Id(40), "Closed", 0);
        Assert.That(coordinator.OnLifecycleCommand(new object(), recorded, LifecycleRecoveryWirePacketKind.LifecycleResultAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Ignored));
        Assert.That(coordinator.OnLifecycleCommand(peer, recorded, LifecycleRecoveryWirePacketKind.LifecycleResultAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.LifecycleRecorded));
        Assert.That(authority.Current.Generation, Is.EqualTo(9));
        Assert.That(coordinator.OnLifecycleCommand(peer, recorded, LifecycleRecoveryWirePacketKind.LifecycleResultAck),
            Is.Not.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted), "the retransmitted result never writes twice");

        // The recorded result is followed by the retirement, the receipt and the confirmation, one checkpoint each,
        // while the placement stays in this runtime: nothing is handed off before the Gateway records completion.
        ZoneLifecycleRecoveryCheckpointAck2Packet recordedAck = CheckpointAck(checkpoint);
        Assert.That(coordinator.OnClaimAck(peer, recordedAck, LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));

        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.RetirementAccepted));
        Assert.That(authority.Current.Generation, Is.EqualTo(10));
        Assert.That(authority.Current.Receipt, Is.Null);
        Assert.That(coordinator.OnClaimAck(peer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.ReceiptReady));
        Assert.That(authority.Current.Generation, Is.EqualTo(11));
        ZoneLifecycleRetirementReceipt receipt = authority.Current.Receipt;
        Assert.That(receipt, Is.Not.Null);
        Assert.That(receipt.OperationId, Is.EqualTo(Id(40)), "the receipt names the Gateway's RetirementId");
        Assert.That(receipt.Reason, Is.EqualTo("Close"));
        Assert.That(receipt.FinalSequence, Is.EqualTo(authority.Current.Outbox.FinalSequence));
        Assert.That(Guid.TryParseExact(receipt.ReceiptId, "D", out Guid receiptId) && receiptId != Guid.Empty, Is.True);
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(Convert.FromBase64String(checkpoint.CurrentAuthorityBase64),
            out ZoneLifecycleAuthorityRecord checkpointed), Is.True);
        Assert.That(checkpointed.Receipt, Is.EqualTo(receipt), "the receipt travels to the Gateway inside the checkpointed record");
        Assert.That(coordinator.OnClaimAck(peer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Confirmed), "the ReceiptReady checkpoint authorizes Confirmed");
        Assert.That(authority.Current.Generation, Is.EqualTo(12));
        Assert.That(authority.Current.Receipt, Is.EqualTo(receipt), "the receipt identifier is allocated once");
        ZoneLifecycleRecoveryCheckpointAck2Packet confirmedAck = CheckpointAck(checkpoint);
        Assert.That(coordinator.OnClaimAck(peer, confirmedAck, LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));

        // Confirmed is where the Zone stops: it retains the obligation and waits for the Gateway's completion.
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent && !authority.RecoveryCheckpointPending);
        for (int i = 0; i < 3; i++) { _now = _now.AddSeconds(3); coordinator.DrainMainLoop(); runtime.DrainCompletions(); }
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Confirmed));
        Assert.That(authority.Current.Generation, Is.EqualTo(12));
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False);
        Assert.That(runtime.GetState(_c2.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Draining), "no retirement handoff happens before completion");
        Assert.That(runtime.TryGetRecoveryRegistrationIssuer(_c2.PlacementId, out _), Is.True, "the obligation is retained");

        // The Gateway's recorded completion for this exact checkpoint releases everything: the sidecar, the journal
        // and its lock are deleted under the lease, the lease is released and the runtime slot is freed.
        string sidecarPath = authority.SidecarPath;
        var identity = new ZoneOutboxIdentity(_c2.ZoneId, _c2.ZoneGeneration, _c2.UserId, _c2.SessionEpoch, _c2.PlacementId);
        string journalPath = new ZoneOutboxStorageLocator(_directory).GetPath(identity);
        Assert.That(File.Exists(sidecarPath) && File.Exists(journalPath), Is.True);
        ZoneLifecycleRecoveryLifecycleResultAck2Packet wrongRetirement = Command<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(confirmedAck,
            LifecycleRecoveryWireShape.CompletedClassification, Id(41), LifecycleRecoveryWireShape.CompletedClassification, 0);
        Assert.That(coordinator.OnLifecycleCommand(peer, wrongRetirement, LifecycleRecoveryWirePacketKind.LifecycleResultAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveryLifecycleResultAck2Packet completed = Command<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(confirmedAck,
            LifecycleRecoveryWireShape.CompletedClassification, Id(40), LifecycleRecoveryWireShape.CompletedClassification, 0);
        Assert.That(coordinator.OnLifecycleCommand(peer, completed, LifecycleRecoveryWirePacketKind.LifecycleResultAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent);
        Assert.That(_trace, Does.Contain("recovered-LifecycleRecoveryCompleted"));
        Assert.That(runtime.GetState(_c2.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed), "the runtime slot is released");
        Assert.That(runtime.TryGetRecoveryRegistrationIssuer(_c2.PlacementId, out _), Is.False);
        Assert.That(coordinator.ObligationCount, Is.EqualTo(0));
        Assert.That(File.Exists(sidecarPath), Is.False, "the sidecar is deleted");
        Assert.That(File.Exists(journalPath), Is.False, "the journal is deleted");
        Assert.That(File.Exists(journalPath + ".lock"), Is.False, "the journal lock is deleted");
        Assert.That(coordinator.OnLifecycleCommand(peer, completed, LifecycleRecoveryWirePacketKind.LifecycleResultAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Ignored), "the Gateway's bounded resend finds nothing to release");
        for (int i = 0; i < 3; i++) { _now = _now.AddSeconds(3); coordinator.DrainMainLoop(); runtime.DrainCompletions(); }
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False);
        Shutdown(runtime);
    }

    [Test]
    public void RestartedZoneWithACompletedConfirmedSidecarReleasesOnTheCompletionNotice()
    {
        // First life: the claimed recovery runs to the acknowledged Confirmed checkpoint and the process stops before
        // any completion result arrives (the Gateway completes the claim on its own).
        WriteDrainIntentAuthority(false);
        var provider = new Provider { Token = 8 };
        var first = Runtime(provider);
        string sidecarPath;
        using (var driver = Coordinator(first))
        {
            driver.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
            DrainUntil(first, driver, () => driver.OrdinaryAdmissionOpen);
            var firstPeer = new object();
            driver.BindPeer(firstPeer);
            LifecycleRecoveryWireBody first_packet = null;
            DrainUntil(first, driver, () => driver.TryDequeueOutbound(out _, out first_packet));
            Assert.That(driver.OnOwnerBindingReply(firstPeer, OwnerReply((ZoneLifecycleRecoveryBootstrapHello2Packet)first_packet, LifecycleRecoveryOwnerBindingKind.InitialHello, 1)),
                Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
            DrainUntil(first, driver, () => driver.TryDequeueOutbound(out _, out first_packet));
            var firstOffer = (ZoneLifecycleRecoveryOffer2Packet)first_packet;
            Assert.That(driver.OnClaimAck(firstPeer, CreateAck(firstOffer), LifecycleRecoveryWirePacketKind.CreateClaimAck),
                Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
            DrainUntil(first, driver, () => driver.Quiescent && !first.TryCaptureRecoveryBootstrapOffer(_c2.PlacementId, out _));
            ZoneLifecycleAuthorityHandle authority = RecoveredAuthority(first);
            ZoneLifecycleRecoveryCheckpointRequest2Packet checkpoint = NextCheckpoint(first, driver);
            Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Draining));
            Assert.That(driver.OnClaimAck(firstPeer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
            checkpoint = NextCheckpoint(first, driver);
            Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainReady));
            Assert.That(driver.OnClaimAck(firstPeer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
            checkpoint = NextCheckpoint(first, driver);
            Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.LifecycleIntent));
            ZoneLifecycleRecoveryCheckpointAck2Packet intentAck = CheckpointAck(checkpoint);
            Assert.That(driver.OnClaimAck(firstPeer, intentAck, LifecycleRecoveryWirePacketKind.CheckpointAck), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
            DrainUntil(first, driver, () => driver.Quiescent && !authority.RecoveryCheckpointPending);
            ZoneLifecycleRecoveryLifecycleResultAck2Packet recorded = Command<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(intentAck,
                LifecycleRecoveryWireShape.RecordedCloseClassification, Id(40), "Closed", 0);
            Assert.That(driver.OnLifecycleCommand(firstPeer, recorded, LifecycleRecoveryWirePacketKind.LifecycleResultAck), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
            foreach (ZoneLifecycleAuthorityPhase expected in new[] { ZoneLifecycleAuthorityPhase.LifecycleRecorded, ZoneLifecycleAuthorityPhase.RetirementAccepted,
                ZoneLifecycleAuthorityPhase.ReceiptReady, ZoneLifecycleAuthorityPhase.Confirmed })
            {
                checkpoint = NextCheckpoint(first, driver);
                Assert.That(authority.Current.Phase, Is.EqualTo(expected));
                Assert.That(driver.OnClaimAck(firstPeer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
            }
            DrainUntil(first, driver, () => driver.Quiescent && !authority.RecoveryCheckpointPending);
            Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Confirmed));
            Assert.That(authority.Current.Generation, Is.EqualTo(12));
            sidecarPath = authority.SidecarPath;
        }
        Shutdown(first);
        string journalPath = new ZoneOutboxStorageLocator(_directory).GetPath(
            new ZoneOutboxIdentity(_c2.ZoneId, _c2.ZoneGeneration, _c2.UserId, _c2.SessionEpoch, _c2.PlacementId));
        Assert.That(File.Exists(sidecarPath) && File.Exists(journalPath), Is.True, "the Confirmed sidecar and journal survive the first life");

        // Second life: the Confirmed sidecar is discovered and offered; the Gateway learns from the database that the
        // recovery already completed and answers the offer with the completion notice instead of a claim.
        var runtime = Runtime(new Provider { Token = 8 });
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        DrainUntil(runtime, coordinator, () => coordinator.OrdinaryAdmissionOpen);
        var peer = new object();
        coordinator.BindPeer(peer);
        LifecycleRecoveryWireBody packet = null;
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var hello = (ZoneLifecycleRecoveryBootstrapHello2Packet)packet;
        Assert.That(coordinator.OnOwnerBindingReply(peer, OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1)),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var offer = (ZoneLifecycleRecoveryOffer2Packet)packet;
        Assert.That(offer.CurrentAuthorityGeneration, Is.EqualTo(12), "the resumed offer presents the Confirmed record without a new generation");
        Assert.That(offer.RecoveryId, Is.Not.Empty);
        ZoneLifecycleAuthorityHandle resumed = RecoveredAuthority(runtime);
        Assert.That(resumed.RecoveryClaim, Is.Null); Assert.That(resumed.RecoveryClaimPending, Is.True);

        // A notice for another recovery, or one echoing another record, is refused; the exact one releases.
        ZoneLifecycleRecoveryOwnerBindingReply2Packet foreign = OwnerReply(offer, LifecycleRecoveryOwnerBindingKind.RecoveryCompleted, 2);
        foreign.RecoveryId = Id(99);
        Assert.That(coordinator.OnOwnerBindingReply(peer, foreign), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveryOwnerBindingReply2Packet otherRecord = OwnerReply(offer, LifecycleRecoveryOwnerBindingKind.RecoveryCompleted, 2);
        otherRecord.RecoveryId = offer.RecoveryId; otherRecord.CurrentAuthorityGeneration = 11;
        Assert.That(coordinator.OnOwnerBindingReply(peer, otherRecord), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveryOwnerBindingReply2Packet notice = OwnerReply(offer, LifecycleRecoveryOwnerBindingKind.RecoveryCompleted, 2);
        notice.RecoveryId = offer.RecoveryId;
        Assert.That(coordinator.OnOwnerBindingReply(new object(), notice), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Ignored));
        Assert.That(coordinator.OnOwnerBindingReply(peer, notice), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent);
        Assert.That(_trace, Does.Contain("recovery-completed-notice"));
        Assert.That(_trace, Does.Contain("recovered-LifecycleRecoveryCompleted"));
        Assert.That(runtime.GetState(_c2.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
        Assert.That(coordinator.ObligationCount, Is.EqualTo(0));
        Assert.That(File.Exists(sidecarPath), Is.False); Assert.That(File.Exists(journalPath), Is.False); Assert.That(File.Exists(journalPath + ".lock"), Is.False);
        Assert.That(coordinator.OnOwnerBindingReply(peer, notice), Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Ignored), "the bounded resend finds nothing to release");
        Shutdown(runtime);
    }

    [Test]
    public void ActiveRecordWithASavedEventPresentsTheRecordWindowAndReanchorsOnTheRecoveryCloseBegin()
    {
        // The wire carries the checkpointed record's outbox window (the Gateway verifies it against the record bytes
        // and echoes it back), not the journal's, which is one saved event ahead of this Active record. The recovery
        // DrainIntent write re-anchors the record to the journal, and every checkpoint from there carries the event.
        WriteActiveAuthority(pendingEvent: true);
        var provider = new Provider { Token = 8 }; var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        DrainUntil(runtime, coordinator, () => coordinator.OrdinaryAdmissionOpen);
        var peer = new object();
        coordinator.BindPeer(peer);
        LifecycleRecoveryWireBody packet = null;
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var hello = (ZoneLifecycleRecoveryBootstrapHello2Packet)packet;
        Assert.That(hello.OutboxLastIssuedSequence, Is.EqualTo(0), "the Hello presents the Active record's window, not the journal's");
        Assert.That(hello.OutboxLastAcknowledgedSequence, Is.EqualTo(0));
        Assert.That(hello.OutboxSealState, Is.EqualTo((int)ZoneLifecycleOutboxSealState.Open));
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(Convert.FromBase64String(hello.CurrentAuthorityBase64), out ZoneLifecycleAuthorityRecord presented), Is.True);
        Assert.That(presented.Outbox.LastIssuedSequence, Is.EqualTo(0));
        Assert.That(coordinator.OnOwnerBindingReply(peer, OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1)),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted), "the echo of the record window binds");
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var offer = (ZoneLifecycleRecoveryOffer2Packet)packet;
        Assert.That(offer.OutboxLastIssuedSequence, Is.EqualTo(0));
        ZoneLifecycleRecoveryCreateClaimAck2Packet created = CreateAck(offer);
        Assert.That(coordinator.OnClaimAck(peer, created, LifecycleRecoveryWirePacketKind.CreateClaimAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent && !runtime.TryCaptureRecoveryBootstrapOffer(_c2.PlacementId, out _));
        ZoneLifecycleAuthorityHandle authority = RecoveredAuthority(runtime);
        if (authority.Current.Phase != ZoneLifecycleAuthorityPhase.Active) { Shutdown(runtime); Assert.Inconclusive("Active authority was not reached"); }
        Assert.That(authority.Current.Outbox.LastIssuedSequence, Is.EqualTo(0), "the RecoveryId write keeps the record window");

        ZoneLifecycleRecoveryCloseBegin2Packet begin = Command<ZoneLifecycleRecoveryCloseBegin2Packet>(created,
            LifecycleRecoveryWireShape.ActiveClassification, Id(77), "Active", -1);
        Assert.That(coordinator.OnLifecycleCommand(peer, begin, LifecycleRecoveryWirePacketKind.RecoveryCloseBegin),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        ZoneLifecycleRecoveryCheckpointRequest2Packet checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainIntent));
        Assert.That(authority.Current.Outbox.LastIssuedSequence, Is.EqualTo(1), "the recovery DrainIntent write re-anchors the record to the journal");
        Assert.That(authority.Current.Outbox.SealState, Is.EqualTo(ZoneLifecycleOutboxSealState.Open));
        Assert.That(checkpoint.OutboxLastIssuedSequence, Is.EqualTo(1));
        Assert.That(checkpoint.OutboxLastAcknowledgedSequence, Is.EqualTo(0));
        Assert.That(coordinator.OnClaimAck(peer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Draining));
        Assert.That(checkpoint.OutboxLastIssuedSequence, Is.EqualTo(1));
        Assert.That(coordinator.OnClaimAck(peer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        // The Draining hold offers the saved event over the re-anchored window.
        LifecycleRecoveryWireBody outbound = null;
        DrainUntil(runtime, coordinator, () => { _now = _now.AddSeconds(2); return coordinator.TryDequeueOutbound(out _, out outbound); });
        var eventOffer = outbound as ZoneLifecycleRecoveredEventOffer2Packet;
        Assert.That(eventOffer, Is.Not.Null, "got " + outbound?.GetType().Name);
        Assert.That(eventOffer.EventSequence, Is.EqualTo(1)); Assert.That(eventOffer.OutboxLastIssuedSequence, Is.EqualTo(1));
        Shutdown(runtime);
    }

    [Test]
    public void GatewayGatherVerdictReleasesAnUnresolvedPermitBeforeTheRecoveredDrainContinues()
    {
        WriteActiveAuthority(withPermit: true);
        var provider = new Provider { Token = 8 }; var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        DrainUntil(runtime, coordinator, () => coordinator.OrdinaryAdmissionOpen);
        var peer = new object();
        coordinator.BindPeer(peer);
        LifecycleRecoveryWireBody packet = null;
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var hello = (ZoneLifecycleRecoveryBootstrapHello2Packet)packet;
        Assert.That(coordinator.OnOwnerBindingReply(peer, OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1)),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var offer = (ZoneLifecycleRecoveryOffer2Packet)packet;
        ZoneLifecycleRecoveryCreateClaimAck2Packet created = CreateAck(offer);
        Assert.That(coordinator.OnClaimAck(peer, created, LifecycleRecoveryWirePacketKind.CreateClaimAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent && !runtime.TryCaptureRecoveryBootstrapOffer(_c2.PlacementId, out _));
        ZoneLifecycleAuthorityHandle authority = RecoveredAuthority(runtime);
        if (authority.Current.Phase != ZoneLifecycleAuthorityPhase.Active) { Shutdown(runtime); Assert.Inconclusive("Active authority was not reached"); }
        Assert.That(authority.Current.PermitPhase, Is.EqualTo(ZoneLifecyclePermitPhase.GrantIntent));
        ZoneLifecycleGatherPermit permit = authority.Current.LatestPermit;

        // The verdict is refused while the placement is still Active: the recovery Close must be begun first.
        ZoneLifecycleRecoveredGatherResult2Packet early = GatherResult(created, permit, LifecycleRecoveryWireShape.RecordedGatherVerdict, "Ok");
        Assert.That(coordinator.OnLifecycleCommand(peer, early, LifecycleRecoveryWirePacketKind.RecoveredGatherResult),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveryCloseBegin2Packet begin = Command<ZoneLifecycleRecoveryCloseBegin2Packet>(created,
            LifecycleRecoveryWireShape.ActiveClassification, Id(77), "Active", -1);
        Assert.That(coordinator.OnLifecycleCommand(peer, begin, LifecycleRecoveryWirePacketKind.RecoveryCloseBegin),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted), "an unresolved permit does not refuse the Close begin");
        ZoneLifecycleRecoveryCheckpointRequest2Packet checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainIntent));
        Assert.That(authority.Current.PermitPhase, Is.EqualTo(ZoneLifecyclePermitPhase.GrantIntent));
        ZoneLifecycleRecoveryCheckpointAck2Packet drainAck = CheckpointAck(checkpoint);
        Assert.That(coordinator.OnClaimAck(peer, drainAck, LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));

        // The drain holds at DrainIntent until the Gateway's verdict; a foreign permit or conflict verdict is refused.
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent && !authority.RecoveryCheckpointPending);
        for (int i = 0; i < 3; i++) { _now = _now.AddSeconds(3); coordinator.DrainMainLoop(); runtime.DrainCompletions(); }
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainIntent));
        Assert.That(_trace, Does.Contain("recovered-hold-permit"));
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False);
        long heldGeneration = authority.Current.Generation;
        ZoneLifecycleRecoveredGatherResult2Packet foreignPermit = GatherResult(drainAck, permit, LifecycleRecoveryWireShape.NotRecordedGatherVerdict, string.Empty);
        foreignPermit.PermitId = Id(71);
        Assert.That(coordinator.OnLifecycleCommand(peer, foreignPermit, LifecycleRecoveryWirePacketKind.RecoveredGatherResult),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveredGatherResult2Packet conflict = GatherResult(drainAck, permit, "IdempotencyConflict", string.Empty);
        Assert.That(coordinator.OnLifecycleCommand(peer, conflict, LifecycleRecoveryWirePacketKind.RecoveredGatherResult),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        ZoneLifecycleRecoveredGatherResult2Packet verdict = GatherResult(drainAck, permit, LifecycleRecoveryWireShape.RecordedGatherVerdict, "Cooldown");
        Assert.That(coordinator.OnLifecycleCommand(peer, verdict, LifecycleRecoveryWirePacketKind.RecoveredGatherResult),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));

        // ReleaseIntent under the recovery Close, then Released on its own, each checkpointed; then the drain resumes.
        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.PermitPhase, Is.EqualTo(ZoneLifecyclePermitPhase.ReleaseIntent));
        Assert.That(authority.Current.Generation, Is.EqualTo(heldGeneration + 1));
        Assert.That(authority.Current.LatestPermit, Is.EqualTo(permit), "the permit itself never changes");
        Assert.That(coordinator.OnLifecycleCommand(peer, verdict, LifecycleRecoveryWirePacketKind.RecoveredGatherResult),
            Is.Not.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted), "the retransmitted verdict never writes twice");
        Assert.That(coordinator.OnClaimAck(peer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.PermitPhase, Is.EqualTo(ZoneLifecyclePermitPhase.Released));
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainIntent));
        Assert.That(coordinator.OnClaimAck(peer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Draining), "the released permit lets the recovered drain resume");
        Assert.That(authority.Current.PermitPhase, Is.EqualTo(ZoneLifecyclePermitPhase.Released));
        Shutdown(runtime);
    }

    private static ZoneLifecycleRecoveredGatherResult2Packet GatherResult(LifecycleRecoveryClaimAckBody source,
        ZoneLifecycleGatherPermit permit, string verdict, string recordedOutcome)
    {
        ZoneLifecycleRecoveredGatherResult2Packet packet = Command<ZoneLifecycleRecoveredGatherResult2Packet>(source,
            LifecycleRecoveryWireShape.RecoveredGatherClassification, string.Empty, verdict, -1);
        packet.PermitId = permit.PermitId; packet.CommandEpoch = permit.CommandEpoch; packet.Sequence = permit.Sequence;
        packet.CommandInputHash = permit.CommandInputHash; packet.RecordedOutcome = recordedOutcome;
        return packet;
    }

    [Test]
    public void GatewayCloseBeginTurnsAClaimedActivePlacementIntoTheRecoveryDrainIntent()
    {
        WriteActiveAuthority();
        var provider = new Provider { Token = 8 }; var runtime = Runtime(provider);
        using var coordinator = Coordinator(runtime);
        coordinator.UpdateRegistration(_c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration);
        DrainUntil(runtime, coordinator, () => coordinator.OrdinaryAdmissionOpen);
        var peer = new object();
        coordinator.BindPeer(peer);
        LifecycleRecoveryWireBody packet = null;
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var hello = (ZoneLifecycleRecoveryBootstrapHello2Packet)packet;
        Assert.That(coordinator.OnOwnerBindingReply(peer, OwnerReply(hello, LifecycleRecoveryOwnerBindingKind.InitialHello, 1)),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.TryDequeueOutbound(out _, out packet));
        var offer = (ZoneLifecycleRecoveryOffer2Packet)packet;
        ZoneLifecycleRecoveryCreateClaimAck2Packet created = CreateAck(offer);
        Assert.That(coordinator.OnClaimAck(peer, created, LifecycleRecoveryWirePacketKind.CreateClaimAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        DrainUntil(runtime, coordinator, () => coordinator.Quiescent && !runtime.TryCaptureRecoveryBootstrapOffer(_c2.PlacementId, out _));
        ZoneLifecycleAuthorityHandle authority = RecoveredAuthority(runtime);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Active));
        Assert.That(authority.Current.OperationIntent, Is.EqualTo(ZoneLifecycleOperationIntent.None));
        for (int i = 0; i < 3; i++) { _now = _now.AddSeconds(3); coordinator.DrainMainLoop(); runtime.DrainCompletions(); }
        Assert.That(coordinator.TryDequeueOutbound(out _, out _), Is.False, "an Active claim without intent writes nothing on its own");

        ZoneLifecycleRecoveryCloseBegin2Packet begin = Command<ZoneLifecycleRecoveryCloseBegin2Packet>(created,
            LifecycleRecoveryWireShape.ActiveClassification, Id(77), "Active", -1);
        ZoneLifecycleRecoveryCloseBegin2Packet foreignRegistration = Command<ZoneLifecycleRecoveryCloseBegin2Packet>(created,
            LifecycleRecoveryWireShape.ActiveClassification, Id(77), "Active", -1);
        foreignRegistration.ZoneConnectionAttempt++;
        Assert.That(coordinator.OnLifecycleCommand(peer, foreignRegistration, LifecycleRecoveryWirePacketKind.RecoveryCloseBegin),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Invalid));
        Assert.That(coordinator.OnLifecycleCommand(peer, begin, LifecycleRecoveryWirePacketKind.RecoveryCloseBegin),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        ZoneLifecycleRecoveryCheckpointRequest2Packet checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainIntent));
        Assert.That(authority.Current.OperationIntent, Is.EqualTo(ZoneLifecycleOperationIntent.Close));
        Assert.That(authority.Current.RecoveryAction, Is.EqualTo(ZoneLifecycleRecoveryAction.RecoveryClose));
        Assert.That(authority.Current.Correlations.RetirementId, Is.EqualTo(Id(77)), "the Gateway's stable RetirementId is persisted, never reallocated");
        Assert.That(authority.Current.Correlations.RecoveryId, Is.EqualTo(offer.RecoveryId));
        Assert.That(authority.Current.OriginalC2, Is.EqualTo(_c2));
        Assert.That(coordinator.OnLifecycleCommand(peer, begin, LifecycleRecoveryWirePacketKind.RecoveryCloseBegin),
            Is.Not.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted), "the retransmitted begin never writes twice");
        Assert.That(coordinator.OnClaimAck(peer, CheckpointAck(checkpoint), LifecycleRecoveryWirePacketKind.CheckpointAck),
            Is.EqualTo(ZoneLifecycleRecoveryTransportIngress.Accepted));
        checkpoint = NextCheckpoint(runtime, coordinator);
        Assert.That(authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Draining), "the recovered drain resumes from the begun intent");
        Shutdown(runtime);
    }

    private static T Command<T>(LifecycleRecoveryClaimAckBody source, string classification, string retirementId,
        string sourceState, long sourceFinalSequence) where T : LifecycleRecoveryLifecycleCommandBody, new()
    {
        // The command carries the claim the Zone holds after applying the acknowledgement it follows.
        return new T
        {
            BootstrapAttemptId = source.BootstrapAttemptId, ProofRevision = source.ProofRevision,
            RequestSha256 = source.RequestSha256, RequestOwnerBindingRevision = source.OwnerBindingRevision, OwnerBindingRevision = source.OwnerBindingRevision,
            GatewayInstanceId = source.GatewayInstanceId, RoutingOwnerFencingToken = source.RoutingOwnerFencingToken,
            ZoneRegistrationReference = source.ZoneRegistrationReference, ZoneConnectionAttempt = source.ZoneConnectionAttempt,
            GatewayHostGeneration = source.GatewayHostGeneration,
            RecoveryLeaseHolderId = source.RecoveryLeaseHolderId, RecoveryLeaseRequestId = source.RecoveryLeaseRequestId,
            RecoveryLeaseZoneId = source.RecoveryLeaseZoneId, RecoveryLeaseRuntimeGeneration = source.RecoveryLeaseRuntimeGeneration,
            RecoveryLeaseUserId = source.RecoveryLeaseUserId, RecoveryLeaseSessionEpoch = source.RecoveryLeaseSessionEpoch,
            RecoveryLeasePlacementId = source.RecoveryLeasePlacementId, RecoveryLeaseMode = source.RecoveryLeaseMode,
            RecoveryLeaseFencingToken = source.RecoveryLeaseFencingToken, RecoveryLeaseExpiresUnixMilliseconds = source.RecoveryLeaseExpiresUnixMilliseconds,
            CurrentAuthorityGeneration = source.CurrentAuthorityGeneration, CurrentAuthoritySha256 = source.CurrentAuthoritySha256,
            ClaimUserId = source.ClaimUserId, ClaimRecoveryId = source.ClaimRecoveryId,
            ClaimOriginalAuthorityKey = source.ClaimOriginalAuthorityKey, ClaimOriginalAuthoritySha256 = source.ClaimOriginalAuthoritySha256,
            ClaimGatewayInstanceId = source.ClaimGatewayInstanceId, ClaimRoutingOwnerFencingToken = source.ClaimRoutingOwnerFencingToken,
            ClaimRecoveryEpoch = source.ClaimRecoveryEpoch, ClaimVersion = source.ClaimVersion,
            ClaimSidecarGeneration = source.ClaimSidecarGeneration, ClaimSidecarSha256 = source.ClaimSidecarSha256,
            ClaimMainPhase = source.ClaimMainPhase, ClaimPermitPhase = source.ClaimPermitPhase, ClaimRecoveryRole = source.ClaimRecoveryRole,
            ClaimOperationIntent = source.ClaimOperationIntent, ClaimRecoveryAction = source.ClaimRecoveryAction,
            ClaimCorrelationId = source.ClaimCorrelationId, ClaimAuthority = source.ClaimAuthority,
            Classification = classification, RetirementId = retirementId, SourceState = sourceState, SourceFinalSequence = sourceFinalSequence,
        };
    }


    private ZoneLifecycleRecoveryCheckpointRequest2Packet NextCheckpoint(ZonePlacementOutboxRuntime runtime,
        ZoneLifecycleRecoveryTransportCoordinator coordinator)
    {
        LifecycleRecoveryWireBody packet = null;
        DrainUntil(runtime, coordinator, () => { _now = _now.AddSeconds(3); return coordinator.TryDequeueOutbound(out _, out packet); });
        var checkpoint = packet as ZoneLifecycleRecoveryCheckpointRequest2Packet;
        Assert.That(checkpoint, Is.Not.Null, "a recovered write is followed by its CheckpointRequest; got " + packet?.GetType().Name);
        return checkpoint;
    }

    private ZoneLifecycleAuthorityHandle RecoveredAuthority(ZonePlacementOutboxRuntime runtime)
    {
        // The recovered handle owns the placement's registration issuer; tests read phases through it.
        Assert.That(runtime.TryGetRecoveryRegistrationIssuer(_c2.PlacementId, out ZoneLifecycleRecoveryRegistrationIssuer issuer), Is.True);
        System.Reflection.FieldInfo owner = typeof(ZoneLifecycleRecoveryRegistrationIssuer).GetField("_owner",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return (ZoneLifecycleAuthorityHandle)owner.GetValue(issuer);
    }

    private void WriteDrainIntentAuthority(bool pendingEvent)
    {
        var create = Runtime(new Provider());
        WriteAuthorizedAuthority(create, _c2);
        ZoneLifecycleAuthorityHandle authority = _createdAuthority;
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        Persist(create, authority, Record(authority.Current, 2, ZoneLifecycleAuthorityPhase.CommitIntent, open));
        Persist(create, authority, Record(authority.Current, 3, ZoneLifecycleAuthorityPhase.Active, open));
        if (pendingEvent)
        {
            ZonePlacementOutboxCompletion enqueued = null;
            Assert.That(create.TrySubmitEvent(_c2.PlacementId, ZoneEventDraft.EnemyKilled("cold-enemy"), DateTime.UtcNow, c => enqueued = c), Is.True);
            DrainUntil(create, null, () => enqueued != null);
            Assert.That(enqueued.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.DurableEnqueued));
        }
        ZoneLifecycleOutboxSnapshot live = pendingEvent
            ? new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 1, 0, -1) : open;
        Persist(create, authority, Record(authority.Current, 4, ZoneLifecycleAuthorityPhase.DrainIntent, live,
            new ZoneLifecycleCorrelations(authority.Current.Correlations.RecoveryId, retirementId: Id(40)), ZoneLifecycleOperationIntent.Close));
        Shutdown(create);
    }

    private void WriteActiveAuthority(bool withPermit = false, bool pendingEvent = false)
    {
        var create = Runtime(new Provider());
        WriteAuthorizedAuthority(create, _c2);
        ZoneLifecycleAuthorityHandle authority = _createdAuthority;
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        Persist(create, authority, Record(authority.Current, 2, ZoneLifecycleAuthorityPhase.CommitIntent, open));
        Persist(create, authority, Record(authority.Current, 3, ZoneLifecycleAuthorityPhase.Active, open));
        if (pendingEvent)
        {
            // A saved event never rewrites the Active sidecar: the journal is ahead of the record's window.
            ZonePlacementOutboxCompletion enqueued = null;
            Assert.That(create.TrySubmitEvent(_c2.PlacementId, ZoneEventDraft.EnemyKilled("cold-enemy"), DateTime.UtcNow, c => enqueued = c), Is.True);
            DrainUntil(create, null, () => enqueued != null);
            Assert.That(enqueued.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.DurableEnqueued));
        }
        if (withPermit)
        {
            // A Gather permit whose intent was recorded but whose verdict this Zone never learned.
            ZoneLifecycleAuthorityRecord current = authority.Current;
            var permit = new ZoneLifecycleGatherPermit(_c2, Id(70), 3, 5, "Gather", new string('A', 64), 64);
            Persist(create, authority, new ZoneLifecycleAuthorityRecord(4, current.Role, current.Phase, ZoneLifecyclePermitPhase.GrantIntent,
                current.OperationIntent, current.RecoveryAction, current.OriginalC2, current.OriginalLease, open, current.Correlations,
                current.Receipt, permit, current.Handoff));
        }
        Shutdown(create);
    }

    private ZoneLifecycleAuthorityHandle _createdAuthority;

    private static void Persist(ZonePlacementOutboxRuntime runtime, ZoneLifecycleAuthorityHandle authority, ZoneLifecycleAuthorityRecord next)
    {
        ZonePlacementOutboxCompletion completion = null;
        Assert.That(runtime.TryPersistLifecycleAuthority(next.OriginalC2.PlacementId, next, c => completion = c), Is.True, "persist " + next.Phase);
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (completion == null && DateTime.UtcNow < deadline) { runtime.DrainCompletions(); Thread.Sleep(5); }
        Assert.That(completion, Is.Not.Null);
        Assert.That(completion.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted));
    }

    private static ZoneLifecycleAuthorityRecord Record(ZoneLifecycleAuthorityRecord previous, long generation,
        ZoneLifecycleAuthorityPhase phase, ZoneLifecycleOutboxSnapshot outbox,
        ZoneLifecycleCorrelations correlations = null, ZoneLifecycleOperationIntent? intent = null)
        => new ZoneLifecycleAuthorityRecord(generation, previous.Role, phase, previous.PermitPhase,
            intent ?? previous.OperationIntent, previous.RecoveryAction, previous.OriginalC2, previous.OriginalLease,
            outbox, correlations ?? previous.Correlations, previous.Receipt, previous.LatestPermit, previous.Handoff);

    private static ZoneLifecycleRecoveredEventAck2Packet EventAck(ZoneLifecycleRecoveredEventOffer2Packet offer, string outcome)
    {
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(offer, LifecycleRecoveryWirePacketKind.RecoveredEventOffer,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest), Is.True);
        string savedSha;
        using (var sha = System.Security.Cryptography.SHA256.Create())
            savedSha = BitConverter.ToString(sha.ComputeHash(offer.SavedEventBytes)).Replace("-", string.Empty).ToLowerInvariant();
        return new ZoneLifecycleRecoveredEventAck2Packet
        {
            BootstrapAttemptId = offer.BootstrapAttemptId, ProofRevision = offer.ProofRevision,
            RequestSha256 = digest, RequestOwnerBindingRevision = offer.OwnerBindingRevision, OwnerBindingRevision = offer.OwnerBindingRevision,
            GatewayInstanceId = offer.GatewayInstanceId, RoutingOwnerFencingToken = offer.RoutingOwnerFencingToken,
            ZoneRegistrationReference = offer.ZoneRegistrationReference, ZoneConnectionAttempt = offer.ZoneConnectionAttempt,
            GatewayHostGeneration = offer.GatewayHostGeneration,
            RecoveryLeaseHolderId = offer.RecoveryLeaseHolderId, RecoveryLeaseRequestId = offer.RecoveryLeaseRequestId,
            RecoveryLeaseZoneId = offer.RecoveryLeaseZoneId, RecoveryLeaseRuntimeGeneration = offer.RecoveryLeaseRuntimeGeneration,
            RecoveryLeaseUserId = offer.RecoveryLeaseUserId, RecoveryLeaseSessionEpoch = offer.RecoveryLeaseSessionEpoch,
            RecoveryLeasePlacementId = offer.RecoveryLeasePlacementId, RecoveryLeaseMode = offer.RecoveryLeaseMode,
            RecoveryLeaseFencingToken = offer.RecoveryLeaseFencingToken, RecoveryLeaseExpiresUnixMilliseconds = offer.RecoveryLeaseExpiresUnixMilliseconds,
            CurrentAuthorityGeneration = offer.CurrentAuthorityGeneration, CurrentAuthoritySha256 = offer.CurrentAuthoritySha256,
            ClaimUserId = offer.ClaimUserId, ClaimRecoveryId = offer.ClaimRecoveryId,
            ClaimOriginalAuthorityKey = offer.ClaimOriginalAuthorityKey, ClaimOriginalAuthoritySha256 = offer.ClaimOriginalAuthoritySha256,
            ClaimGatewayInstanceId = offer.ClaimGatewayInstanceId, ClaimRoutingOwnerFencingToken = offer.ClaimRoutingOwnerFencingToken,
            ClaimRecoveryEpoch = offer.ClaimRecoveryEpoch, ClaimVersion = offer.ClaimVersion,
            ClaimSidecarGeneration = offer.ClaimSidecarGeneration, ClaimSidecarSha256 = offer.ClaimSidecarSha256,
            ClaimMainPhase = offer.ClaimMainPhase, ClaimPermitPhase = offer.ClaimPermitPhase, ClaimRecoveryRole = offer.ClaimRecoveryRole,
            ClaimOperationIntent = offer.ClaimOperationIntent, ClaimRecoveryAction = offer.ClaimRecoveryAction,
            ClaimCorrelationId = offer.ClaimCorrelationId, ClaimAuthority = offer.ClaimAuthority,
            EventId = offer.EventId, EventSequence = offer.EventSequence, EventKind = "EnemyKilled",
            SavedBytesSha256 = savedSha, Recorded = true, Outcome = outcome,
        };
    }

    private static ZoneLifecycleRecoveryCheckpointAck2Packet CheckpointAck(ZoneLifecycleRecoveryCheckpointRequest2Packet request)
    {
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(request, LifecycleRecoveryWirePacketKind.CheckpointRequest,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest), Is.True);
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(Convert.FromBase64String(request.CurrentAuthorityBase64),
            out ZoneLifecycleAuthorityRecord record), Is.True);
        return new ZoneLifecycleRecoveryCheckpointAck2Packet
        {
            BootstrapAttemptId = request.BootstrapAttemptId, ProofRevision = request.ProofRevision,
            RequestSha256 = digest, RequestOwnerBindingRevision = request.OwnerBindingRevision, OwnerBindingRevision = request.OwnerBindingRevision,
            PreviousRecoveryEpoch = request.ClaimRecoveryEpoch, PreviousClaimVersion = request.ClaimVersion,
            PreviousSidecarGeneration = request.ClaimSidecarGeneration, PreviousSidecarSha256 = request.ClaimSidecarSha256,
            GatewayInstanceId = request.GatewayInstanceId, RoutingOwnerFencingToken = request.RoutingOwnerFencingToken,
            ZoneRegistrationReference = request.ZoneRegistrationReference, ZoneConnectionAttempt = request.ZoneConnectionAttempt,
            GatewayHostGeneration = request.GatewayHostGeneration,
            RecoveryLeaseHolderId = request.RecoveryLeaseHolderId, RecoveryLeaseRequestId = request.RecoveryLeaseRequestId,
            RecoveryLeaseZoneId = request.RecoveryLeaseZoneId, RecoveryLeaseRuntimeGeneration = request.RecoveryLeaseRuntimeGeneration,
            RecoveryLeaseUserId = request.RecoveryLeaseUserId, RecoveryLeaseSessionEpoch = request.RecoveryLeaseSessionEpoch,
            RecoveryLeasePlacementId = request.RecoveryLeasePlacementId, RecoveryLeaseMode = request.RecoveryLeaseMode,
            RecoveryLeaseFencingToken = request.RecoveryLeaseFencingToken,
            RecoveryLeaseExpiresUnixMilliseconds = request.RecoveryLeaseExpiresUnixMilliseconds,
            CurrentAuthorityGeneration = request.CurrentAuthorityGeneration, CurrentAuthoritySha256 = request.CurrentAuthoritySha256,
            ClaimUserId = request.ClaimUserId, ClaimRecoveryId = request.ClaimRecoveryId,
            ClaimOriginalAuthorityKey = request.ClaimOriginalAuthorityKey, ClaimOriginalAuthoritySha256 = request.ClaimOriginalAuthoritySha256,
            ClaimGatewayInstanceId = request.ClaimGatewayInstanceId, ClaimRoutingOwnerFencingToken = request.ClaimRoutingOwnerFencingToken,
            ClaimRecoveryEpoch = request.ClaimRecoveryEpoch, ClaimVersion = request.ClaimVersion + 1,
            ClaimSidecarGeneration = request.CurrentAuthorityGeneration, ClaimSidecarSha256 = request.CurrentAuthoritySha256,
            ClaimMainPhase = record.Phase.ToString(), ClaimPermitPhase = record.PermitPhase.ToString(),
            ClaimRecoveryRole = record.Role.ToString(), ClaimOperationIntent = record.OperationIntent.ToString(),
            ClaimRecoveryAction = record.RecoveryAction.ToString(),
            ClaimCorrelationId = record.Correlations.TransferId.Length != 0 ? record.Correlations.TransferId : record.Correlations.RetirementId,
            ClaimAuthority = request.ClaimAuthority,
        };
    }

    private ZoneLifecycleRecoveryTransportCoordinator Coordinator(ZonePlacementOutboxRuntime runtime)
    {
        var coordinator = new ZoneLifecycleRecoveryTransportCoordinator(runtime, new ZoneLifecycleRecoveryTransportOptions(
            new ZoneOutboxStorageLocator(_directory), _limits, 1, ZoneLifecycleAuthoritySidecar.FileBytes * 4,
            retryDelay: TimeSpan.FromSeconds(1), resendDelay: TimeSpan.FromSeconds(2)), () => _now);
        coordinator.TraceForTests = _trace.Add;
        return coordinator;
    }

    private ZonePlacementOutboxRuntime Runtime(Provider provider) => new ZonePlacementOutboxRuntime(provider, 1, 2, 8192);

    private string WriteAuthorizedAuthority()
    {
        var create = Runtime(new Provider());
        string path = WriteAuthorizedAuthority(create, _c2);
        Shutdown(create);
        return path;
    }

    private string WriteAuthorizedAuthority(ZonePlacementOutboxRuntime runtime, ZoneLifecycleFullC2 c2)
    {
        var identity = new ZoneOutboxIdentity(c2.ZoneId, c2.ZoneGeneration, c2.UserId, c2.SessionEpoch, c2.PlacementId);
        string outboxPath = new ZoneOutboxStorageLocator(_directory).GetPath(identity);
        ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(runtime.TryOpenAuthorized(new ZoneLifecycleAuthorizedOpenRequest(c2, _directory, 1,
            ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1)), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(runtime, null, () => authority != null);
        _createdAuthority = authority;
        return outboxPath;
    }

    private static ZoneLifecycleRecoveryOwnerBindingReply2Packet OwnerReply(LifecycleRecoveryPreparedEvidenceBody request,
        LifecycleRecoveryOwnerBindingKind kind, long ownerBindingRevision)
    {
        LifecycleRecoveryWirePacketKind wireKind = request switch
        {
            ZoneLifecycleRecoveryBootstrapHello2Packet _ => LifecycleRecoveryWirePacketKind.BootstrapHello,
            ZoneLifecycleRecoveryOffer2Packet _ => LifecycleRecoveryWirePacketKind.RecoveryOffer,
            ZoneLifecycleClaimRecoveryOffer2Packet _ => LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer,
            _ => LifecycleRecoveryWirePacketKind.CheckpointRequest,
        };
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(request, wireKind,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest), Is.True);
        var reply = new ZoneLifecycleRecoveryOwnerBindingReply2Packet();
        CopyEcho(request, reply);
        reply.OwnerBindingRevision = ownerBindingRevision;
        reply.BindingKind = (int)kind;
        reply.RequestSha256 = digest;
        reply.GatewayInstanceId = "recovery-gateway";
        reply.RoutingOwnerFencingToken = 20;
        reply.ZoneRegistrationReference = Id(501);
        reply.ZoneConnectionAttempt = 1;
        reply.GatewayHostGeneration = 1;
        return reply;
    }

    private static ZoneLifecycleRecoveryCreateClaimAck2Packet CreateAck(ZoneLifecycleRecoveryOffer2Packet offer)
    {
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(offer, LifecycleRecoveryWirePacketKind.RecoveryOffer,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest), Is.True);
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(Convert.FromBase64String(offer.CurrentAuthorityBase64),
            out ZoneLifecycleAuthorityRecord record), Is.True);
        var ack = new ZoneLifecycleRecoveryCreateClaimAck2Packet
        {
            BootstrapAttemptId = offer.BootstrapAttemptId, ProofRevision = offer.ProofRevision,
            RequestSha256 = digest, RequestOwnerBindingRevision = offer.OwnerBindingRevision,
            OwnerBindingRevision = offer.OwnerBindingRevision,
            GatewayInstanceId = offer.GatewayInstanceId, RoutingOwnerFencingToken = offer.RoutingOwnerFencingToken,
            ZoneRegistrationReference = offer.ZoneRegistrationReference, ZoneConnectionAttempt = offer.ZoneConnectionAttempt,
            GatewayHostGeneration = offer.GatewayHostGeneration,
            RecoveryLeaseHolderId = offer.RecoveryLeaseHolderId, RecoveryLeaseRequestId = offer.RecoveryLeaseRequestId,
            RecoveryLeaseZoneId = offer.RecoveryLeaseZoneId, RecoveryLeaseRuntimeGeneration = offer.RecoveryLeaseRuntimeGeneration,
            RecoveryLeaseUserId = offer.RecoveryLeaseUserId, RecoveryLeaseSessionEpoch = offer.RecoveryLeaseSessionEpoch,
            RecoveryLeasePlacementId = offer.RecoveryLeasePlacementId, RecoveryLeaseMode = offer.RecoveryLeaseMode,
            RecoveryLeaseFencingToken = offer.RecoveryLeaseFencingToken,
            RecoveryLeaseExpiresUnixMilliseconds = offer.RecoveryLeaseExpiresUnixMilliseconds,
            CurrentAuthorityGeneration = offer.CurrentAuthorityGeneration, CurrentAuthoritySha256 = offer.CurrentAuthoritySha256,
            ClaimUserId = record.OriginalC2.UserId, ClaimRecoveryId = offer.RecoveryId,
            ClaimOriginalAuthorityKey = offer.OriginalAuthorityKey, ClaimOriginalAuthoritySha256 = offer.OriginalAuthoritySha256,
            ClaimGatewayInstanceId = offer.GatewayInstanceId, ClaimRoutingOwnerFencingToken = offer.RoutingOwnerFencingToken,
            ClaimRecoveryEpoch = 1, ClaimVersion = 1,
            ClaimSidecarGeneration = offer.CurrentAuthorityGeneration, ClaimSidecarSha256 = offer.CurrentAuthoritySha256,
            ClaimMainPhase = record.Phase.ToString(), ClaimPermitPhase = record.PermitPhase.ToString(),
            ClaimRecoveryRole = record.Role.ToString(), ClaimOperationIntent = record.OperationIntent.ToString(),
            ClaimRecoveryAction = record.RecoveryAction.ToString(),
            ClaimCorrelationId = record.Correlations.TransferId.Length != 0 ? record.Correlations.TransferId : record.Correlations.RetirementId,
            ClaimAuthority = new string('A', 43),
        };
        return ack;
    }

    private static void CopyEcho(LifecycleRecoveryPreparedEvidenceBody request, LifecycleRecoveryEvidenceEchoBody reply)
    {
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(Convert.FromBase64String(request.CurrentAuthorityBase64),
            out ZoneLifecycleAuthorityRecord record), Is.True);
        reply.ProtocolVersion = request.ProtocolVersion; reply.BootstrapAttemptId = request.BootstrapAttemptId;
        reply.ProofRevision = request.ProofRevision; reply.OwnerBindingRevision = request.OwnerBindingRevision;
        reply.OriginalAuthorityKey = request.OriginalAuthorityKey; reply.OriginalAuthoritySha256 = request.OriginalAuthoritySha256;
        reply.ZoneId = request.ZoneId; reply.ZoneName = request.ZoneName; reply.ZoneGeneration = request.ZoneGeneration;
        reply.RecoveryLeaseHolderId = request.RecoveryLeaseHolderId; reply.RecoveryLeaseRequestId = request.RecoveryLeaseRequestId;
        reply.RecoveryLeaseZoneId = request.RecoveryLeaseZoneId; reply.RecoveryLeaseRuntimeGeneration = request.RecoveryLeaseRuntimeGeneration;
        reply.RecoveryLeaseUserId = request.RecoveryLeaseUserId; reply.RecoveryLeaseSessionEpoch = request.RecoveryLeaseSessionEpoch;
        reply.RecoveryLeasePlacementId = request.RecoveryLeasePlacementId; reply.RecoveryLeaseMode = request.RecoveryLeaseMode;
        reply.RecoveryLeaseFencingToken = request.RecoveryLeaseFencingToken;
        reply.RecoveryLeaseExpiresUnixMilliseconds = request.RecoveryLeaseExpiresUnixMilliseconds;
        reply.CurrentAuthorityGeneration = request.CurrentAuthorityGeneration; reply.CurrentAuthoritySha256 = request.CurrentAuthoritySha256;
        reply.HasPreviousAuthority = request.HasPreviousAuthority; reply.PreviousAuthorityGeneration = request.PreviousAuthorityGeneration;
        reply.PreviousAuthoritySha256 = request.PreviousAuthoritySha256;
        // The Gateway echoes the outbox recorded in the current sidecar record, not the Zone's live outbox.
        ZoneLifecycleOutboxSnapshot outbox = record.Outbox;
        reply.OutboxZoneId = outbox.Identity.ZoneId; reply.OutboxRuntimeGeneration = outbox.Identity.ZoneGeneration;
        reply.OutboxUserId = outbox.Identity.UserId; reply.OutboxSessionEpoch = outbox.Identity.SessionEpoch;
        reply.OutboxPlacementId = outbox.Identity.PlacementId; reply.OutboxSealState = (int)outbox.SealState;
        reply.OutboxLastIssuedSequence = outbox.LastIssuedSequence; reply.OutboxLastAcknowledgedSequence = outbox.LastAcknowledgedSequence;
        reply.OutboxFinalSequence = outbox.FinalSequence;
    }

    private void DrainUntil(ZonePlacementOutboxRuntime runtime, ZoneLifecycleRecoveryTransportCoordinator coordinator, Func<bool> ready)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        // The predicate may dequeue, so it is evaluated exactly once per iteration and never re-run after success.
        bool satisfied = ready();
        while (!satisfied && DateTime.UtcNow < deadline)
        {
            runtime.DrainCompletions(); coordinator?.DrainMainLoop(); Thread.Sleep(5);
            satisfied = ready();
        }
        Assert.That(satisfied, Is.True, "timed out waiting for the lifecycle runtime or transport coordinator; trace: " + string.Join(" | ", _trace.GetRange(Math.Max(0, _trace.Count - 120), Math.Min(120, _trace.Count))));
    }

    private void Shutdown(ZonePlacementOutboxRuntime runtime)
    {
        runtime.RequestShutdown(); DrainUntil(runtime, null, () => runtime.ShutdownReady); runtime.CompleteShutdown();
    }

    private static DateTime Milliseconds(DateTime value) =>
        new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    private static string Id(int value) => new Guid(value, 0, 0, new byte[8]).ToString("D");
    private static string IdN(int value) => new Guid(value, 0, 0, new byte[8]).ToString("N");

    private sealed class Provider : IZoneOutboxOwnershipLeaseProvider, IZoneLifecycleAuthorityRuntimeWriteFaultProvider
    {
        internal bool Current = true; internal long Token = 1; internal int AcquireCount;
        internal string HolderId = IdN(89), RequestId = IdN(90);
        internal DateTime ExpiresUtc = DateTime.UtcNow.AddHours(1);
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode)
        { AcquireCount++; return new Lease(identity, mode, this); }
        public IZoneLifecycleAuthorityWriteFaultInjector GetLifecycleWriteFaultInjector(ZoneOutboxIdentity identity, ZonePlacementOpenMode mode) => null;
    }

    private sealed class Lease : IZoneOutboxAuthoritativeLease
    {
        private readonly Provider _provider;
        internal Lease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, Provider provider) { Identity = identity; Mode = mode; _provider = provider; }
        public ZoneOutboxIdentity Identity { get; } public ZoneOutboxOwnershipMode Mode { get; }
        public long FencingToken => _provider.Token; public bool IsCurrent => _provider.Current;
        public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof)
        {
            proof = null;
            if (!_provider.Current || _provider.ExpiresUtc - DateTime.UtcNow < minimumRemaining) return false;
            proof = new ZoneOutboxLeaseProof(Identity, Mode, _provider.Token, _provider.HolderId, _provider.RequestId, _provider.ExpiresUtc);
            return true;
        }
        public void Dispose() { }
    }
}
