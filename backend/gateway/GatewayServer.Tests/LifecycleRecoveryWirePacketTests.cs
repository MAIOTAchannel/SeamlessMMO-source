using LiteNetLib;
using LiteNetLib.Utils;
using Seamless.LifecycleRecovery;
using Seamless.ZoneProgress;

namespace GatewayServer.Tests;

public sealed class LifecycleRecoveryWirePacketTests
{
    private static readonly int RecordLimit = ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes;
    private static readonly string Record = Convert.ToBase64String(new byte[RecordLimit]);

    [Fact]
    public void FourZoneRequestsHaveKindSeparatedCanonicalDigestsForEveryField()
    {
        LifecycleRecoveryWireBody[] requests =
        {
            Prepared(new ZoneLifecycleRecoveryBootstrapHello2Packet(), true),
            Bound(new ZoneLifecycleRecoveryOffer2Packet(), true),
            ClaimRecoveryOffer(), Checkpoint(),
        };
        LifecycleRecoveryWirePacketKind[] kinds =
        {
            LifecycleRecoveryWirePacketKind.BootstrapHello,
            LifecycleRecoveryWirePacketKind.RecoveryOffer,
            LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer,
            LifecycleRecoveryWirePacketKind.CheckpointRequest,
        };
        for (int i = 0; i < requests.Length; i++)
        {
            Assert.True(LifecycleRecoveryWireRequestDigest.TryCompute(requests[i], kinds[i], RecordLimit, out string expected));
            LifecycleRecoveryWireBody clone = (LifecycleRecoveryWireBody)RoundTripDynamic(requests[i]);
            Assert.True(LifecycleRecoveryWireRequestDigest.TryCompute(clone, kinds[i], RecordLimit, out string cloned));
            Assert.Equal(expected, cloned);
            Assert.False(LifecycleRecoveryWireRequestDigest.TryCompute(clone, kinds[(i + 1) % kinds.Length], RecordLimit, out _));

            foreach (System.Reflection.PropertyInfo property in clone.GetType().GetProperties()
                         .Where(static property => property.CanRead && property.CanWrite))
            {
                LifecycleRecoveryWireBody mutation = (LifecycleRecoveryWireBody)RoundTripDynamic(requests[i]);
                object? old = property.GetValue(mutation);
                property.SetValue(mutation, property.PropertyType == typeof(string) ? ((string?)old ?? string.Empty) + "x" :
                    property.PropertyType == typeof(long) ? checked((long)old! + 1) :
                    property.PropertyType == typeof(int) ? checked((int)old! + 1) :
                    property.PropertyType == typeof(bool) ? !(bool)old! : throw new InvalidOperationException(property.Name));
                bool valid = LifecycleRecoveryWireRequestDigest.TryCompute(mutation, kinds[i], RecordLimit, out string changed);
                Assert.True(!valid || changed != expected, $"{kinds[i]}.{property.Name} did not affect its digest.");
            }
        }

        Assert.True(LifecycleRecoveryWireRequestDigest.TryCompute(requests[0], kinds[0], RecordLimit, out string vector));
        // This vector shifted because ZoneLifecycleAuthorityRecord's C2()/Identity() now encode ZoneId as an opaque
        // canonical string via Text (length-prefixed UTF-8, up to 36 bytes), not Guid (16 raw bytes with no format
        // tag). ZoneManager issues zone ids in "N" format; Guid()'s fixed-size round trip always decodes back to "D"
        // regardless of what was written, which broke two things for an "N" zone id: (1) a decoded record's C2.ZoneId
        // would disagree with its own OriginalLease/Outbox Identity.ZoneId (ValidateRecord: "C2, lease and outbox
        // identity differ"), and (2) after a ZoneServer restart, a persisted "N" zone id reloaded from disk would no
        // longer plain-string-equal the live "N" registration in ZoneLifecycleRecoveryDiscovery's
        // `c2.ZoneId != zoneId` lineage check. Text preserves the original string exactly, so neither happens.
        Assert.Equal("a4d45c03bcf31b76876ec8c5f7b714860ece3798e31f6ec7a8b75dc604674bf3", vector);
        ZoneLifecycleRecoveryBootstrapHello2Packet over = Assert.IsType<ZoneLifecycleRecoveryBootstrapHello2Packet>(requests[0]);
        over.CurrentAuthorityBase64 = Convert.ToBase64String(new byte[RecordLimit + 1]);
        Assert.False(LifecycleRecoveryWireRequestDigest.TryCompute(over, kinds[0], RecordLimit, out string rejected));
        Assert.Empty(rejected);
    }

    [Fact]
    public void TenPacketKindsHaveStrictOuterShapesAndConcreteRoundTrips()
    {
        ZoneLifecycleRecoveryBootstrapHello2Packet hello = Prepared(new ZoneLifecycleRecoveryBootstrapHello2Packet(), false);
        ZoneLifecycleRecoveryOwnerBindingReply2Packet initialReply = Echo(new ZoneLifecycleRecoveryOwnerBindingReply2Packet(), false);
        initialReply.BindingKind = (int)LifecycleRecoveryOwnerBindingKind.InitialHello;
        initialReply.RequestSha256 = Hash('1');
        initialReply.OwnerBindingRevision = 1;
        Owner(initialReply);
        ZoneLifecycleRecoveryOwnerBindingReply2Packet rebindReply = Echo(new ZoneLifecycleRecoveryOwnerBindingReply2Packet(), true);
        rebindReply.BindingKind = (int)LifecycleRecoveryOwnerBindingKind.PreClaimRebind;
        rebindReply.RequestSha256 = Hash('2');
        rebindReply.RecoveryId = Id(20);
        rebindReply.OwnerBindingRevision = 2;
        rebindReply.HasCurrentOrdinaryConsumer = true;
        rebindReply.CurrentConsumerSessionEpoch = 4;
        rebindReply.CurrentConsumerAuthSessionId = Id(21);
        rebindReply.CurrentConsumerEpoch = 5;
        rebindReply.CurrentConsumerClaimId = Id(22);
        rebindReply.CurrentConsumerGatewayInstanceId = Gateway();
        rebindReply.CurrentConsumerRoutingOwnerFencingToken = 6;
        Owner(rebindReply);
        ZoneLifecycleRecoveryOwnerBindingReply2Packet claimedRebindReply = Echo(
            new ZoneLifecycleRecoveryOwnerBindingReply2Packet(), true);
        claimedRebindReply.BindingKind = (int)LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind;
        claimedRebindReply.RequestSha256 = Hash('7');
        claimedRebindReply.RecoveryId = Id(20);
        claimedRebindReply.OwnerBindingRevision = 1;
        Owner(claimedRebindReply);
        ZoneLifecycleRecoveryOffer2Packet offer = Bound(new ZoneLifecycleRecoveryOffer2Packet(), false);
        ZoneLifecycleClaimRecoveryOffer2Packet claimOffer = ClaimRecoveryOffer();
        ZoneLifecycleRecoveryCheckpointRequest2Packet checkpoint = Claim(Bound(new ZoneLifecycleRecoveryCheckpointRequest2Packet(), true));
        checkpoint.ClaimSidecarGeneration = checkpoint.PreviousAuthorityGeneration;
        checkpoint.ClaimSidecarSha256 = checkpoint.PreviousAuthoritySha256;
        ZoneLifecycleRecoveryCreateClaimAck2Packet createAck = Ack(new ZoneLifecycleRecoveryCreateClaimAck2Packet(), '3');
        ZoneLifecycleRecoveryTakeoverClaimAck2Packet takeoverAck = Ack(new ZoneLifecycleRecoveryTakeoverClaimAck2Packet(), '4');
        takeoverAck.OwnerBindingRevision = 2;
        takeoverAck.RequestOwnerBindingRevision = 1;
        takeoverAck.PreviousRecoveryEpoch = 1;
        takeoverAck.PreviousClaimVersion = 1;
        takeoverAck.PreviousSidecarGeneration = 10;
        takeoverAck.PreviousSidecarSha256 = Hash('c');
        takeoverAck.ClaimRecoveryEpoch = 2;
        takeoverAck.ClaimVersion = 2;
        ZoneLifecycleRecoveryCheckpointAck2Packet checkpointAck = Ack(new ZoneLifecycleRecoveryCheckpointAck2Packet(), '5');
        PreviousCheckpoint(checkpointAck);
        ZoneLifecycleRecoveryLocatedClaimAck2Packet locatedAck = LocatedAck();
        ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet locatedKnownAck = LocatedKnownAck();

        Assert.True(Valid(RoundTrip(hello)));
        Assert.True(Valid(RoundTrip(initialReply)));
        Assert.True(Valid(RoundTrip(rebindReply)));
        Assert.True(Valid(RoundTrip(claimedRebindReply)));
        Assert.True(Valid(RoundTrip(offer)));
        Assert.True(Valid(RoundTrip(claimOffer)));
        Assert.True(Valid(RoundTrip(checkpoint)));
        Assert.True(Valid(RoundTrip(createAck)));
        Assert.True(Valid(RoundTrip(takeoverAck)));
        Assert.True(Valid(RoundTrip(checkpointAck)));
        Assert.True(Valid(RoundTrip(locatedAck)));
        Assert.True(Valid(RoundTrip(locatedKnownAck)));

        initialReply.RecoveryId = Id(23);
        Assert.False(Valid(initialReply));
        rebindReply.HasCurrentOrdinaryConsumer = false;
        Assert.False(Valid(rebindReply));
        claimedRebindReply.HasCurrentOrdinaryConsumer = true;
        Assert.False(Valid(claimedRebindReply));
        checkpoint.HasPreviousAuthority = false;
        Assert.False(Valid(checkpoint));
        takeoverAck.RequestSha256 = new string('A', 64);
        Assert.False(Valid(takeoverAck));
    }

    [Fact]
    public void AuthorityLimitIsCallerDerivedAndOverLimitStopsBeforeSemanticDecode()
    {
        Assert.Equal(((RecordLimit + 2) / 3) * 4,
            LifecycleRecoveryWireShape.MaximumAuthorityBase64Characters(RecordLimit));
        ZoneLifecycleRecoveryBootstrapHello2Packet maximum = Prepared(new ZoneLifecycleRecoveryBootstrapHello2Packet(), true);
        int semanticDecodeCalls = 0;
        Assert.True(Valid(maximum));
        if (Valid(maximum)) semanticDecodeCalls++;
        Assert.Equal(1, semanticDecodeCalls);

        semanticDecodeCalls = 0;
        maximum.CurrentAuthorityBase64 = Convert.ToBase64String(new byte[RecordLimit + 1]);
        if (Valid(maximum)) semanticDecodeCalls++;
        Assert.Equal(0, semanticDecodeCalls);
        Assert.False(LifecycleRecoveryWireShape.CanonicalBase64("AAAA\n", RecordLimit));
        Assert.False(LifecycleRecoveryWireShape.CanonicalBase64("AAA=AAAA", RecordLimit));
        Assert.False(LifecycleRecoveryWireShape.CanonicalBase64("AAB=", RecordLimit));

        int maximumWire = LifecycleRecoveryWireShape.MaximumSerializedBytes(
            LifecycleRecoveryWirePacketKind.BootstrapHello, RecordLimit);
        Assert.True(LifecycleRecoveryWireShape.IsWithinSerializedLimit(
            LifecycleRecoveryWirePacketKind.BootstrapHello, RecordLimit, maximumWire));
        Assert.False(LifecycleRecoveryWireShape.IsWithinSerializedLimit(
            LifecycleRecoveryWirePacketKind.BootstrapHello, RecordLimit, checked(maximumWire + 1)));
    }

    [Fact]
    public void PreparedAndOwnerEvidenceRejectEveryInvalidOuterBoundary()
    {
        ZoneLifecycleRecoveryOffer2Packet baseline = Bound(new ZoneLifecycleRecoveryOffer2Packet(), true);
        Action<ZoneLifecycleRecoveryOffer2Packet>[] mutations =
        {
            p => p.ProtocolVersion = 1, p => p.BootstrapAttemptId = "AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA",
            p => p.ProofRevision = 0, p => p.OwnerBindingRevision = 0,
            p => p.OriginalAuthorityKey = string.Empty, p => p.OriginalAuthoritySha256 = new string('A', 64),
            p => p.ZoneId = string.Empty, p => p.ZoneName = new string('界', 43), p => p.ZoneGeneration = 0,
            p => p.RecoveryLeaseHolderId = new string('A', 32), p => p.RecoveryLeaseRequestId = string.Empty,
            p => p.RecoveryLeaseZoneId = Id(90), p => p.RecoveryLeaseRuntimeGeneration++,
            p => p.RecoveryLeaseUserId = "\ud800", p => p.RecoveryLeaseSessionEpoch = 0,
            p => p.RecoveryLeasePlacementId = Id(91), p => p.RecoveryLeaseMode = "Active",
            p => p.RecoveryLeaseFencingToken = 0, p => p.RecoveryLeaseExpiresUnixMilliseconds = 0,
            p => p.CurrentAuthorityGeneration = 0, p => p.CurrentAuthoritySha256 = new string('A', 64),
            p => p.CurrentAuthorityBase64 = Convert.ToBase64String(new byte[RecordLimit + 1]),
            p => p.PreviousAuthorityGeneration = p.CurrentAuthorityGeneration,
            p => p.PreviousAuthoritySha256 = string.Empty, p => p.PreviousAuthorityBase64 = string.Empty,
            p => p.OutboxZoneId = Id(92), p => p.OutboxRuntimeGeneration++, p => p.OutboxUserId = "different",
            p => p.OutboxSessionEpoch++, p => p.OutboxPlacementId = Id(93), p => p.OutboxSealState = 0,
            p => p.OutboxLastIssuedSequence = -1, p => p.OutboxLastAcknowledgedSequence = 1,
            p => p.OutboxFinalSequence = 0, p => p.RecoveryId = string.Empty,
            p => p.GatewayInstanceId = new string('界', 129), p => p.RoutingOwnerFencingToken = 0,
            p => p.ZoneRegistrationReference = string.Empty, p => p.ZoneConnectionAttempt = 0,
            p => p.GatewayHostGeneration = 0,
        };
        foreach (Action<ZoneLifecycleRecoveryOffer2Packet> mutate in mutations)
        {
            ZoneLifecycleRecoveryOffer2Packet changed = RoundTrip(baseline);
            mutate(changed);
            Assert.False(Valid(changed));
        }
    }

    [Fact]
    public void ClaimAndAckShapesRejectForeignOrIncompleteFields()
    {
        ZoneLifecycleClaimRecoveryOffer2Packet baseline = ClaimRecoveryOffer();
        Action<ZoneLifecycleClaimRecoveryOffer2Packet>[] mutations =
        {
            p => p.ClaimUserId = "other", p => p.ClaimRecoveryId = Id(80),
            p => p.ClaimOriginalAuthorityKey = string.Empty, p => p.ClaimOriginalAuthoritySha256 = new string('A', 64),
            p => p.ClaimGatewayInstanceId = string.Empty, p => p.ClaimRoutingOwnerFencingToken++,
            p => p.ClaimRecoveryEpoch = 0, p => p.ClaimVersion = 0, p => p.ClaimSidecarGeneration = 0,
            p => p.ClaimSidecarSha256 = new string('A', 64), p => p.ClaimMainPhase = string.Empty,
            p => p.ClaimPermitPhase = string.Empty, p => p.ClaimRecoveryRole = string.Empty,
            p => p.ClaimOperationIntent = string.Empty, p => p.ClaimRecoveryAction = string.Empty,
            p => p.ClaimCorrelationId = "not-a-guid", p => p.ClaimAuthority = new string('A', 44),
        };
        foreach (Action<ZoneLifecycleClaimRecoveryOffer2Packet> mutate in mutations)
        {
            ZoneLifecycleClaimRecoveryOffer2Packet changed = RoundTrip(baseline);
            mutate(changed);
            Assert.False(Valid(changed));
        }
        ZoneLifecycleClaimRecoveryOffer2Packet strictNew = ClaimRecoveryOffer();
        strictNew.GatewayInstanceId = "gateway-new";
        strictNew.RoutingOwnerFencingToken++;
        Assert.False(Valid(strictNew));

        ZoneLifecycleRecoveryCheckpointRequest2Packet sameOwnerCheckpoint = Checkpoint();
        Assert.True(Valid(sameOwnerCheckpoint));
        sameOwnerCheckpoint.GatewayInstanceId = "gateway-new";
        sameOwnerCheckpoint.RoutingOwnerFencingToken++;
        Assert.False(Valid(sameOwnerCheckpoint));

        ZoneLifecycleRecoveryCreateClaimAck2Packet ack = Ack(new ZoneLifecycleRecoveryCreateClaimAck2Packet(), '3');
        ack.ClaimGatewayInstanceId = "other";
        Assert.False(Valid(ack));
        ack = Ack(new ZoneLifecycleRecoveryCreateClaimAck2Packet(), '3');
        ack.ClaimSidecarGeneration++;
        Assert.False(Valid(ack));
        Assert.False(LifecycleRecoveryWireShape.TryValidate(ack,
            LifecycleRecoveryWirePacketKind.TakeoverClaimAck, RecordLimit),
            "a concrete Create packet cannot be accepted through a different semantic packet kind");
    }

    [Fact]
    public void OwnerRepliesBindTheExactDiscriminatorRevisionAndConsumerShape()
    {
        ZoneLifecycleRecoveryOwnerBindingReply2Packet initial = Echo(new ZoneLifecycleRecoveryOwnerBindingReply2Packet(), false);
        initial.BindingKind = (int)LifecycleRecoveryOwnerBindingKind.InitialHello;
        initial.RequestSha256 = Hash('1'); initial.OwnerBindingRevision = 1; Owner(initial);
        Assert.True(Valid(initial));
        foreach (Action<ZoneLifecycleRecoveryOwnerBindingReply2Packet> mutate in new Action<ZoneLifecycleRecoveryOwnerBindingReply2Packet>[]
        {
            p => p.BindingKind = 0, p => p.RequestSha256 = new string('A', 64),
            p => p.OwnerBindingRevision = 2, p => p.RecoveryId = Id(70),
            p => p.HasCurrentOrdinaryConsumer = true, p => p.CurrentConsumerSessionEpoch = 1,
            p => p.CurrentConsumerAuthSessionId = Id(71), p => p.CurrentConsumerEpoch = 1,
            p => p.CurrentConsumerClaimId = Id(72), p => p.CurrentConsumerGatewayInstanceId = Gateway(),
            p => p.CurrentConsumerRoutingOwnerFencingToken = 1,
        })
        {
            ZoneLifecycleRecoveryOwnerBindingReply2Packet changed = RoundTrip(initial); mutate(changed); Assert.False(Valid(changed));
        }

        // A completion notice carries the RecoveryId and no consumer, like a claimed same-owner rebind.
        ZoneLifecycleRecoveryOwnerBindingReply2Packet completed = OwnerReply();
        completed.BindingKind = (int)LifecycleRecoveryOwnerBindingKind.RecoveryCompleted;
        completed.HasCurrentOrdinaryConsumer = false; completed.CurrentConsumerSessionEpoch = 0; completed.CurrentConsumerAuthSessionId = string.Empty;
        completed.CurrentConsumerEpoch = 0; completed.CurrentConsumerClaimId = string.Empty; completed.CurrentConsumerGatewayInstanceId = string.Empty;
        completed.CurrentConsumerRoutingOwnerFencingToken = 0;
        Assert.True(Valid(RoundTrip(completed)));
        completed.RecoveryId = string.Empty; Assert.False(Valid(completed));
        completed.RecoveryId = Id(20); completed.HasCurrentOrdinaryConsumer = true; Assert.False(Valid(completed));

        ZoneLifecycleRecoveryOwnerBindingReply2Packet rebind = OwnerReply();
        foreach (Action<ZoneLifecycleRecoveryOwnerBindingReply2Packet> mutate in new Action<ZoneLifecycleRecoveryOwnerBindingReply2Packet>[]
        {
            p => p.BindingKind = (int)LifecycleRecoveryOwnerBindingKind.InitialHello,
            p => p.OwnerBindingRevision = 1, p => p.RecoveryId = string.Empty,
            p => p.HasCurrentOrdinaryConsumer = false, p => p.CurrentConsumerSessionEpoch = 0,
            p => p.CurrentConsumerAuthSessionId = string.Empty, p => p.CurrentConsumerEpoch = 0,
            p => p.CurrentConsumerClaimId = string.Empty, p => p.CurrentConsumerGatewayInstanceId = string.Empty,
            p => p.CurrentConsumerRoutingOwnerFencingToken = 0,
        })
        {
            ZoneLifecycleRecoveryOwnerBindingReply2Packet changed = RoundTrip(rebind); mutate(changed); Assert.False(Valid(changed));
        }

        ZoneLifecycleRecoveryOwnerBindingReply2Packet claimed = Echo(
            new ZoneLifecycleRecoveryOwnerBindingReply2Packet(), true);
        claimed.BindingKind = (int)LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind;
        claimed.RequestSha256 = Hash('7'); claimed.RecoveryId = Id(20);
        claimed.OwnerBindingRevision = 1; Owner(claimed);
        Assert.True(Valid(claimed));
        foreach (Action<ZoneLifecycleRecoveryOwnerBindingReply2Packet> mutate in
                 new Action<ZoneLifecycleRecoveryOwnerBindingReply2Packet>[]
                 {
                     p => p.BindingKind = (int)LifecycleRecoveryOwnerBindingKind.PreClaimRebind,
                     p => p.OwnerBindingRevision = 0,
                     p => p.RecoveryId = string.Empty,
                     p => p.HasCurrentOrdinaryConsumer = true,
                 })
        {
            ZoneLifecycleRecoveryOwnerBindingReply2Packet changed = RoundTrip(claimed);
            mutate(changed);
            Assert.False(Valid(changed));
        }
    }

    [Fact]
    public void ClaimAcknowledgementsBindRequestOwnerLeaseAndExactVersionAdvance()
    {
        ZoneLifecycleRecoveryCreateClaimAck2Packet create = Ack(new ZoneLifecycleRecoveryCreateClaimAck2Packet(), '3');
        foreach (Action<ZoneLifecycleRecoveryCreateClaimAck2Packet> mutate in new Action<ZoneLifecycleRecoveryCreateClaimAck2Packet>[]
        {
            p => p.RequestOwnerBindingRevision = 0, p => p.PreviousRecoveryEpoch = 1,
            p => p.PreviousClaimVersion = 1, p => p.PreviousSidecarGeneration = 1,
            p => p.PreviousSidecarSha256 = Hash('c'), p => p.ClaimRecoveryEpoch = 2,
            p => p.ClaimVersion = 2, p => p.ClaimUserId = "other",
            p => p.ClaimGatewayInstanceId = "other", p => p.ClaimRoutingOwnerFencingToken++,
            p => p.ClaimSidecarGeneration++, p => p.ClaimSidecarSha256 = Hash('c'),
        })
        {
            ZoneLifecycleRecoveryCreateClaimAck2Packet changed = RoundTrip(create); mutate(changed); Assert.False(Valid(changed));
        }

        ZoneLifecycleRecoveryTakeoverClaimAck2Packet takeover = TakeoverAck();
        Assert.Equal(Serialize(takeover).CopyData(), Serialize(RoundTrip(takeover)).CopyData());
        foreach (Action<ZoneLifecycleRecoveryTakeoverClaimAck2Packet> mutate in new Action<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>[]
        {
            p => p.OwnerBindingRevision = 1, p => p.RequestOwnerBindingRevision = 2,
            p => p.PreviousRecoveryEpoch = 2, p => p.ClaimRecoveryEpoch = 1,
            p => p.PreviousClaimVersion = 2, p => p.ClaimVersion = 1,
            p => p.PreviousSidecarGeneration = 12,
        })
        {
            ZoneLifecycleRecoveryTakeoverClaimAck2Packet changed = RoundTrip(takeover); mutate(changed); Assert.False(Valid(changed));
        }
        ZoneLifecycleRecoveryTakeoverClaimAck2Packet currentReplay = TakeoverAck();
        currentReplay.PreviousSidecarGeneration = currentReplay.CurrentAuthorityGeneration;
        currentReplay.PreviousSidecarSha256 = currentReplay.CurrentAuthoritySha256;
        Assert.True(Valid(currentReplay));

        ZoneLifecycleRecoveryCheckpointAck2Packet checkpoint = CheckpointAck();
        foreach (Action<ZoneLifecycleRecoveryCheckpointAck2Packet> mutate in new Action<ZoneLifecycleRecoveryCheckpointAck2Packet>[]
        {
            p => p.OwnerBindingRevision++, p => p.RequestOwnerBindingRevision--,
            p => p.PreviousRecoveryEpoch--, p => p.ClaimRecoveryEpoch++,
            p => p.PreviousClaimVersion++, p => p.ClaimVersion++,
            p => p.PreviousSidecarGeneration = p.CurrentAuthorityGeneration,
        })
        {
            ZoneLifecycleRecoveryCheckpointAck2Packet changed = RoundTrip(checkpoint); mutate(changed); Assert.False(Valid(changed));
        }

        ZoneLifecycleRecoveryLocatedClaimAck2Packet located = LocatedAck();
        Assert.True(Valid(located));
        ZoneLifecycleRecoveryLocatedClaimAck2Packet rotated = LocatedAck(true);
        Assert.True(Valid(rotated));
        foreach (Action<ZoneLifecycleRecoveryLocatedClaimAck2Packet> mutate in new Action<ZoneLifecycleRecoveryLocatedClaimAck2Packet>[]
        {
            p => p.RequestOwnerBindingRevision = 0,
            p => p.OwnerBindingRevision = p.RequestOwnerBindingRevision + 2,
            p => p.PreviousRecoveryEpoch = 1,
            p => p.PreviousClaimVersion = 1,
            p => p.PreviousSidecarGeneration = 1,
            p => p.PreviousSidecarSha256 = Hash('c'),
            p => p.ClaimSidecarGeneration++,
            p => p.ClaimGatewayInstanceId = PreviousGateway(),
        })
        {
            ZoneLifecycleRecoveryLocatedClaimAck2Packet changed = RoundTrip(located);
            mutate(changed);
            Assert.False(Valid(changed));
        }

        ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet locatedKnown = LocatedKnownAck();
        Assert.True(Valid(locatedKnown));
        foreach (Action<ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet> mutate in
                 new Action<ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>[]
                 {
                     p => p.OwnerBindingRevision = p.RequestOwnerBindingRevision,
                     p => p.OwnerBindingRevision = p.RequestOwnerBindingRevision + 2,
                     p => p.RequestOwnerBindingRevision = long.MaxValue,
                     p => p.PreviousRecoveryEpoch = 0,
                     p => p.PreviousClaimVersion = 0,
                     p => p.ClaimRecoveryEpoch = p.PreviousRecoveryEpoch,
                     p => p.ClaimVersion = p.PreviousClaimVersion,
                     p => { p.ClaimRecoveryEpoch = p.PreviousRecoveryEpoch + 1; p.ClaimVersion = p.PreviousClaimVersion + 1; },
                     p => p.PreviousSidecarGeneration = p.CurrentAuthorityGeneration + 1,
                 })
        {
            ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet changed = RoundTrip(locatedKnown);
            mutate(changed);
            Assert.False(Valid(changed));
        }
        ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet oneSkipped = LocatedKnownAck();
        oneSkipped.ClaimRecoveryEpoch = oneSkipped.PreviousRecoveryEpoch + 1;
        Assert.True(Valid(oneSkipped));
        ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet sameCheckpoint = LocatedKnownAck();
        sameCheckpoint.PreviousSidecarGeneration = sameCheckpoint.CurrentAuthorityGeneration;
        sameCheckpoint.PreviousSidecarSha256 = sameCheckpoint.CurrentAuthoritySha256;
        Assert.True(Valid(sameCheckpoint));
        sameCheckpoint.PreviousSidecarSha256 = Hash('d');
        Assert.False(Valid(sameCheckpoint));
    }

    [Fact]
    public void EveryConcretePacketRejectsEveryOtherKindAndUnknownKind()
    {
        LifecycleRecoveryWireBody[] packets =
        {
            Prepared(new ZoneLifecycleRecoveryBootstrapHello2Packet(), true), OwnerReply(),
            Bound(new ZoneLifecycleRecoveryOffer2Packet(), true), ClaimRecoveryOffer(),
            Ack(new ZoneLifecycleRecoveryCreateClaimAck2Packet(), '3'), TakeoverAck(), Checkpoint(), CheckpointAck(),
            LocatedAck(),
            LocatedKnownAck(),
            CloseBegin(),
            LifecycleResult(),
            RecoveredEventOffer(),
            RecoveredEventAck(),
            RecoveredGatherResult(),
        };
        LifecycleRecoveryWirePacketKind[] kinds = Enum.GetValues<LifecycleRecoveryWirePacketKind>();
        foreach (LifecycleRecoveryWireBody packet in packets)
        {
            LifecycleRecoveryWirePacketKind expected = Kind(packet);
            foreach (LifecycleRecoveryWirePacketKind kind in kinds)
                Assert.Equal(kind == expected, LifecycleRecoveryWireShape.TryValidate(packet, kind, RecordLimit));
            Assert.False(LifecycleRecoveryWireShape.TryValidate(packet, (LifecycleRecoveryWirePacketKind)999, RecordLimit));
        }
    }

    [Fact]
    public void MaximumCurrentAndPreviousShapesTraverseTheActualReliableOrderedQueue()
    {
        var packets = new object[]
        {
            Prepared(new ZoneLifecycleRecoveryBootstrapHello2Packet(), false),
            Prepared(new ZoneLifecycleRecoveryBootstrapHello2Packet(), true),
            OwnerReply(),
            Bound(new ZoneLifecycleRecoveryOffer2Packet(), false),
            Bound(new ZoneLifecycleRecoveryOffer2Packet(), true),
            ClaimRecoveryOffer(),
            Ack(new ZoneLifecycleRecoveryCreateClaimAck2Packet(), '3'),
            TakeoverAck(),
            Checkpoint(),
            CheckpointAck(),
            LocatedAck(),
            LocatedKnownAck(),
            CloseBegin(),
            LifecycleResult(),
            RecoveredEventOffer(),
            RecoveredEventAck(),
            RecoveredGatherResult(),
        };
        var received = new Dictionary<Type, int>();
        var receiver = new NetPacketProcessor();
        receiver.SubscribeReusable<ZoneLifecycleRecoveryBootstrapHello2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryBootstrapHello2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryOwnerBindingReply2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveryOffer2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryOffer2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleClaimRecoveryOffer2Packet>(_ => Count(typeof(ZoneLifecycleClaimRecoveryOffer2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveryCreateClaimAck2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryCreateClaimAck2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryTakeoverClaimAck2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveryCheckpointRequest2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryCheckpointRequest2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveryCheckpointAck2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryCheckpointAck2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveryLocatedClaimAck2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryLocatedClaimAck2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveryCloseBegin2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryCloseBegin2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(_ => Count(typeof(ZoneLifecycleRecoveryLifecycleResultAck2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveredEventOffer2Packet>(_ => Count(typeof(ZoneLifecycleRecoveredEventOffer2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveredEventAck2Packet>(_ => Count(typeof(ZoneLifecycleRecoveredEventAck2Packet)));
        receiver.SubscribeReusable<ZoneLifecycleRecoveredGatherResult2Packet>(_ => Count(typeof(ZoneLifecycleRecoveredGatherResult2Packet)));

        var serverListener = new EventBasedNetListener();
        var clientListener = new EventBasedNetListener();
        var server = new NetManager(serverListener) { ChannelsCount = 3, MtuDiscovery = false, MtuOverride = 0 };
        var client = new NetManager(clientListener) { ChannelsCount = 3, MtuDiscovery = false, MtuOverride = 0 };
        serverListener.ConnectionRequestEvent += request => request.AcceptIfKey("p5-wire-max");
        clientListener.NetworkReceiveEvent += (_, reader, channel, method) =>
        {
            Assert.Equal(1, channel);
            Assert.Equal(DeliveryMethod.ReliableOrdered, method);
            receiver.ReadAllPackets(reader);
        };
        try
        {
            Assert.True(server.Start(0));
            Assert.True(client.Start());
            client.Connect("127.0.0.1", server.LocalPort, "p5-wire-max");
            Assert.True(SpinWait.SpinUntil(() =>
            {
                server.PollEvents(); client.PollEvents();
                return server.ConnectedPeersCount == 1 && client.ConnectedPeersCount == 1;
            }, TimeSpan.FromSeconds(3)));
            NetPeer peer = Assert.IsType<NetPeer>(server.FirstPeer);
            foreach (object packet in packets)
            {
                NetDataWriter writer = Serialize(packet);
                LifecycleRecoveryWirePacketKind kind = Kind(packet);
                int maximum = LifecycleRecoveryWireShape.MaximumSerializedBytes(kind, RecordLimit);
                Assert.InRange(writer.Length, 1, maximum);
                if (packet is not LifecycleRecoveryPreparedEvidenceBody prepared || prepared.HasPreviousAuthority)
                    Assert.Equal(maximum, writer.Length);
                Assert.True(LifecycleRecoveryWireShape.TryValidateSerialized(
                    Assert.IsAssignableFrom<LifecycleRecoveryWireBody>(packet), kind, RecordLimit, writer.Length));
                Assert.InRange(peer.GetPacketsCountInReliableQueue(1, true), 0,
                    LifecycleRecoveryWireShape.ControlQueueLimit - 1);
                peer.Send(writer, 1, DeliveryMethod.ReliableOrdered);
                Type expectedType = packet.GetType();
                int expectedCount = received.GetValueOrDefault(expectedType) + 1;
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    server.PollEvents(); client.PollEvents();
                    return received.GetValueOrDefault(expectedType) >= expectedCount &&
                        peer.GetPacketsCountInReliableQueue(1, true) == 0;
                }, TimeSpan.FromSeconds(8)));
            }
            Assert.Equal(packets.Length, received.Values.Sum());
        }
        finally
        {
            client.Stop(); server.Stop();
        }

        void Count(Type type) => received[type] = received.GetValueOrDefault(type) + 1;
    }

    [Fact]
    public void PacketMirrorsBindEachConcreteKindToTheSameSharedBody()
    {
        string root = FindRepositoryRoot();
        string unity = File.ReadAllText(Path.Combine(root, "unity", "Assets", "_Server", "Scripts", "Packets", "GatewayControlPackets.cs"));
        string backend = File.ReadAllText(Path.Combine(root, "backend", "gateway", "GatewayServer", "GatewayControlPackets.cs"));
        foreach ((string type, string body) in new[]
        {
            (nameof(ZoneLifecycleRecoveryBootstrapHello2Packet), nameof(LifecycleRecoveryPreparedEvidenceBody)),
            (nameof(ZoneLifecycleRecoveryOwnerBindingReply2Packet), nameof(LifecycleRecoveryOwnerReplyBody)),
            (nameof(ZoneLifecycleRecoveryOffer2Packet), nameof(LifecycleRecoveryBoundEvidenceBody)),
            (nameof(ZoneLifecycleClaimRecoveryOffer2Packet), nameof(LifecycleRecoveryClaimBody)),
            (nameof(ZoneLifecycleRecoveryCreateClaimAck2Packet), nameof(LifecycleRecoveryClaimAckBody)),
            (nameof(ZoneLifecycleRecoveryTakeoverClaimAck2Packet), nameof(LifecycleRecoveryClaimAckBody)),
            (nameof(ZoneLifecycleRecoveryCheckpointRequest2Packet), nameof(LifecycleRecoveryClaimBody)),
            (nameof(ZoneLifecycleRecoveryCheckpointAck2Packet), nameof(LifecycleRecoveryClaimAckBody)),
            (nameof(ZoneLifecycleRecoveryLocatedClaimAck2Packet), nameof(LifecycleRecoveryClaimAckBody)),
            (nameof(ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet), nameof(LifecycleRecoveryClaimAckBody)),
            (nameof(ZoneLifecycleRecoveryCloseBegin2Packet), nameof(LifecycleRecoveryLifecycleCommandBody)),
            (nameof(ZoneLifecycleRecoveryLifecycleResultAck2Packet), nameof(LifecycleRecoveryLifecycleCommandBody)),
            (nameof(ZoneLifecycleRecoveredEventOffer2Packet), nameof(LifecycleRecoveryRecoveredEventOfferBody)),
            (nameof(ZoneLifecycleRecoveredEventAck2Packet), nameof(LifecycleRecoveryRecoveredEventAckBody)),
            (nameof(ZoneLifecycleRecoveredGatherResult2Packet), nameof(LifecycleRecoveryRecoveredGatherResultBody)),
        })
        {
            string declaration = $"public sealed class {type} : {body} {{ }}";
            Assert.Contains(declaration, unity, StringComparison.Ordinal);
            Assert.Contains(declaration, backend, StringComparison.Ordinal);
        }
    }

    private static ZoneLifecycleRecoveryOwnerBindingReply2Packet OwnerReply()
    {
        ZoneLifecycleRecoveryOwnerBindingReply2Packet packet = Echo(new ZoneLifecycleRecoveryOwnerBindingReply2Packet(), true);
        packet.BindingKind = (int)LifecycleRecoveryOwnerBindingKind.PreClaimRebind;
        packet.RequestSha256 = Hash('2'); packet.RecoveryId = Id(20); packet.OwnerBindingRevision = 2;
        packet.HasCurrentOrdinaryConsumer = true; packet.CurrentConsumerSessionEpoch = 4;
        packet.CurrentConsumerAuthSessionId = Id(21); packet.CurrentConsumerEpoch = 5;
        packet.CurrentConsumerClaimId = Id(22); packet.CurrentConsumerGatewayInstanceId = Gateway();
        packet.CurrentConsumerRoutingOwnerFencingToken = 6; Owner(packet); return packet;
    }

    private static ZoneLifecycleRecoveryCheckpointRequest2Packet Checkpoint()
    {
        ZoneLifecycleRecoveryCheckpointRequest2Packet packet = Claim(Bound(new ZoneLifecycleRecoveryCheckpointRequest2Packet(), true));
        packet.ClaimSidecarGeneration = packet.PreviousAuthorityGeneration;
        packet.ClaimSidecarSha256 = packet.PreviousAuthoritySha256;
        return packet;
    }

    private static ZoneLifecycleClaimRecoveryOffer2Packet ClaimRecoveryOffer()
    {
        ZoneLifecycleClaimRecoveryOffer2Packet packet = Claim(Bound(new ZoneLifecycleClaimRecoveryOffer2Packet(), true));
        return packet;
    }

    private static ZoneLifecycleRecoveryTakeoverClaimAck2Packet TakeoverAck()
    {
        ZoneLifecycleRecoveryTakeoverClaimAck2Packet packet = Ack(new ZoneLifecycleRecoveryTakeoverClaimAck2Packet(), '4');
        packet.OwnerBindingRevision = 2; packet.RequestOwnerBindingRevision = 1;
        packet.PreviousRecoveryEpoch = 1; packet.PreviousClaimVersion = 1;
        packet.PreviousSidecarGeneration = 10; packet.PreviousSidecarSha256 = Hash('c');
        packet.ClaimRecoveryEpoch = 2; packet.ClaimVersion = 2; return packet;
    }

    [Fact]
    public void LifecycleCommandsBindTheCurrentClaimAndRejectForeignClassificationsOrRetirementIds()
    {
        Assert.True(Valid(CloseBegin()));
        Assert.True(Valid(LifecycleResult()));
        ZoneLifecycleRecoveryLifecycleResultAck2Packet completed = LifecycleResult();
        completed.Classification = LifecycleRecoveryWireShape.CompletedClassification; completed.RetirementId = string.Empty;
        completed.SourceState = string.Empty; completed.SourceFinalSequence = -1;
        Assert.True(Valid(completed), "a completion result carries no retirement or source detail");

        foreach (Action<ZoneLifecycleRecoveryCloseBegin2Packet> mutate in new Action<ZoneLifecycleRecoveryCloseBegin2Packet>[]
        {
            p => p.Classification = LifecycleRecoveryWireShape.RecordedCloseClassification,
            p => p.RetirementId = string.Empty,
            p => p.RetirementId = "00000000-0000-0000-0000-00000000004A",
            p => p.RequestOwnerBindingRevision = p.OwnerBindingRevision + 1,
            p => p.PreviousClaimVersion = 1,
            p => p.ClaimSidecarGeneration = p.CurrentAuthorityGeneration + 1,
            p => p.ClaimVersion = 0,
            p => p.SourceFinalSequence = -2,
            p => p.Classification = string.Empty,
        })
        {
            ZoneLifecycleRecoveryCloseBegin2Packet packet = CloseBegin(); mutate(packet);
            Assert.False(Valid(packet));
        }
        foreach (Action<ZoneLifecycleRecoveryLifecycleResultAck2Packet> mutate in new Action<ZoneLifecycleRecoveryLifecycleResultAck2Packet>[]
        {
            p => p.Classification = LifecycleRecoveryWireShape.ActiveClassification,
            p => p.Classification = "PendingClose",
            p => p.RetirementId = "not-a-guid",
            p => p.PreviousSidecarGeneration = 3,
            p => p.ClaimGatewayInstanceId = "other",
            p => p.SourceState = new string('x', 129),
        })
        {
            ZoneLifecycleRecoveryLifecycleResultAck2Packet packet = LifecycleResult(); mutate(packet);
            Assert.False(Valid(packet));
        }
    }

    [Fact]
    public void RecoveredEventOffersStayInsideTheRecordWindowAndAcksEchoTheCurrentClaim()
    {
        Assert.True(Valid(RecoveredEventOffer()));
        Assert.True(Valid(RecoveredEventAck()));
        Assert.True(LifecycleRecoveryWireRequestDigest.TryCompute(RecoveredEventOffer(),
            LifecycleRecoveryWirePacketKind.RecoveredEventOffer, RecordLimit, out string digest));
        ZoneLifecycleRecoveredEventOffer2Packet otherBytes = RecoveredEventOffer();
        otherBytes.SavedEventBytes = new byte[] { 1, 2, 3 };
        Assert.True(LifecycleRecoveryWireRequestDigest.TryCompute(otherBytes,
            LifecycleRecoveryWirePacketKind.RecoveredEventOffer, RecordLimit, out string otherDigest));
        Assert.NotEqual(digest, otherDigest);
        foreach (Action<ZoneLifecycleRecoveredEventOffer2Packet> mutate in new Action<ZoneLifecycleRecoveredEventOffer2Packet>[]
        {
            p => p.EventId = string.Empty,
            p => p.EventId = "not-a-guid",
            p => p.EventSequence = p.OutboxLastAcknowledgedSequence,
            p => { p.OutboxLastIssuedSequence = 4; p.EventSequence = 5; },
            p => p.OutboxLastAcknowledgedSequence = -1,
            p => p.SavedEventBytes = Array.Empty<byte>(),
            p => p.SavedEventBytes = new byte[LifecycleRecoveryWireShape.MaximumSavedEventBytes + 1],
            p => p.ClaimSidecarGeneration = p.CurrentAuthorityGeneration + 1,
            p => p.HasPreviousAuthority = false,
        })
        {
            ZoneLifecycleRecoveredEventOffer2Packet packet = RecoveredEventOffer(); mutate(packet);
            Assert.False(Valid(packet));
        }
        foreach (Action<ZoneLifecycleRecoveredEventAck2Packet> mutate in new Action<ZoneLifecycleRecoveredEventAck2Packet>[]
        {
            p => p.EventId = string.Empty,
            p => p.EventSequence = 0,
            p => p.EventKind = string.Empty,
            p => p.SavedBytesSha256 = Hash('e').ToUpperInvariant(),
            p => p.Outcome = string.Empty,
            p => p.Outcome = new string('x', 129),
            p => p.PreviousClaimVersion = 1,
            p => p.RequestOwnerBindingRevision = p.OwnerBindingRevision + 1,
            p => p.ClaimSidecarSha256 = Hash('f'),
        })
        {
            ZoneLifecycleRecoveredEventAck2Packet packet = RecoveredEventAck(); mutate(packet);
            Assert.False(Valid(packet));
        }
    }

    [Fact]
    public void RecoveredGatherResultsNameTheExactPermitAndCarryOnlyAVerdict()
    {
        Assert.True(Valid(RecoveredGatherResult()));
        ZoneLifecycleRecoveredGatherResult2Packet notRecorded = RecoveredGatherResult();
        notRecorded.SourceState = LifecycleRecoveryWireShape.NotRecordedGatherVerdict; notRecorded.RecordedOutcome = string.Empty;
        Assert.True(Valid(notRecorded));
        foreach (Action<ZoneLifecycleRecoveredGatherResult2Packet> mutate in new Action<ZoneLifecycleRecoveredGatherResult2Packet>[]
        {
            p => p.Classification = LifecycleRecoveryWireShape.RecordedCloseClassification,
            p => p.RetirementId = Id(40),
            p => p.SourceFinalSequence = 0,
            p => p.SourceState = "IdempotencyConflict",
            p => p.RecordedOutcome = string.Empty,
            p => { p.SourceState = LifecycleRecoveryWireShape.NotRecordedGatherVerdict; },
            p => p.PermitId = "not-a-guid",
            p => p.CommandEpoch = 0,
            p => p.Sequence = long.MaxValue,
            p => p.CommandInputHash = p.CommandInputHash.ToLowerInvariant(),
            p => p.PreviousClaimVersion = 1,
        })
        {
            ZoneLifecycleRecoveredGatherResult2Packet packet = RecoveredGatherResult(); mutate(packet);
            Assert.False(Valid(packet));
        }
    }

    private static ZoneLifecycleRecoveredGatherResult2Packet RecoveredGatherResult()
    {
        ZoneLifecycleRecoveredGatherResult2Packet packet = Ack(new ZoneLifecycleRecoveredGatherResult2Packet(), '9');
        packet.Classification = LifecycleRecoveryWireShape.RecoveredGatherClassification; packet.RetirementId = string.Empty;
        packet.SourceState = LifecycleRecoveryWireShape.NotRecordedGatherVerdict; packet.SourceFinalSequence = -1;
        packet.PermitId = Id(70); packet.CommandEpoch = long.MaxValue; packet.Sequence = long.MaxValue - 1;
        packet.CommandInputHash = new string('A', 64); packet.RecordedOutcome = string.Empty;
        // The maximum shape is a Recorded verdict with the longest outcome text.
        packet.SourceState = LifecycleRecoveryWireShape.RecordedGatherVerdict; packet.RecordedOutcome = Text128();
        return packet;
    }

    private static ZoneLifecycleRecoveredEventOffer2Packet RecoveredEventOffer()
    {
        ZoneLifecycleRecoveredEventOffer2Packet packet = Claim(Bound(new ZoneLifecycleRecoveredEventOffer2Packet(), true));
        packet.OutboxLastAcknowledgedSequence = 0; packet.OutboxLastIssuedSequence = long.MaxValue;
        packet.EventId = Id(50); packet.EventSequence = long.MaxValue;
        packet.SavedEventBytes = new byte[LifecycleRecoveryWireShape.MaximumSavedEventBytes];
        return packet;
    }

    private static ZoneLifecycleRecoveredEventAck2Packet RecoveredEventAck()
    {
        ZoneLifecycleRecoveredEventAck2Packet packet = Ack(new ZoneLifecycleRecoveredEventAck2Packet(), '8');
        packet.EventId = Id(50); packet.EventSequence = long.MaxValue; packet.EventKind = Text128();
        packet.SavedBytesSha256 = Hash('e'); packet.Recorded = true; packet.Outcome = Text128();
        return packet;
    }

    private static ZoneLifecycleRecoveryCloseBegin2Packet CloseBegin()
    {
        ZoneLifecycleRecoveryCloseBegin2Packet packet = Ack(new ZoneLifecycleRecoveryCloseBegin2Packet(), '6');
        packet.Classification = LifecycleRecoveryWireShape.ActiveClassification; packet.RetirementId = Id(40);
        packet.SourceState = Text128(); packet.SourceFinalSequence = -1;
        return packet;
    }

    private static ZoneLifecycleRecoveryLifecycleResultAck2Packet LifecycleResult()
    {
        ZoneLifecycleRecoveryLifecycleResultAck2Packet packet = Ack(new ZoneLifecycleRecoveryLifecycleResultAck2Packet(), '7');
        packet.Classification = LifecycleRecoveryWireShape.RecordedSwitchClassification; packet.RetirementId = Id(40);
        packet.SourceState = Text128(); packet.SourceFinalSequence = long.MaxValue;
        return packet;
    }

    private static ZoneLifecycleRecoveryCheckpointAck2Packet CheckpointAck()
    {
        ZoneLifecycleRecoveryCheckpointAck2Packet packet = Ack(new ZoneLifecycleRecoveryCheckpointAck2Packet(), '5');
        PreviousCheckpoint(packet); return packet;
    }

    private static ZoneLifecycleRecoveryLocatedClaimAck2Packet LocatedAck(bool rotate=false)
    {
        ZoneLifecycleRecoveryLocatedClaimAck2Packet packet = Ack(
            new ZoneLifecycleRecoveryLocatedClaimAck2Packet(), '6');
        if (rotate)
        {
            packet.OwnerBindingRevision++;
            packet.GatewayInstanceId = "gateway-rotated";
            packet.ClaimGatewayInstanceId = packet.GatewayInstanceId;
            packet.RoutingOwnerFencingToken++;
            packet.ClaimRoutingOwnerFencingToken = packet.RoutingOwnerFencingToken;
        }
        return packet;
    }

    private static ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet LocatedKnownAck()
    {
        ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet packet = Ack(
            new ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet(), '7');
        packet.RequestOwnerBindingRevision = 1;
        packet.OwnerBindingRevision = 2;
        packet.PreviousRecoveryEpoch = 1;
        packet.PreviousClaimVersion = 2;
        packet.PreviousSidecarGeneration = 10;
        packet.PreviousSidecarSha256 = Hash('c');
        packet.ClaimRecoveryEpoch = 3;
        packet.ClaimVersion = 4;
        return packet;
    }

    private static void PreviousCheckpoint(LifecycleRecoveryClaimAckBody packet)
    {
        packet.RequestOwnerBindingRevision = packet.OwnerBindingRevision;
        packet.PreviousRecoveryEpoch = packet.ClaimRecoveryEpoch;
        packet.PreviousClaimVersion = packet.ClaimVersion;
        packet.PreviousSidecarGeneration = 10; packet.PreviousSidecarSha256 = Hash('c');
        packet.ClaimVersion++;
    }

    private static T Prepared<T>(T packet, bool previous) where T : LifecycleRecoveryPreparedEvidenceBody
    {
        Echo(packet, previous);
        packet.CurrentAuthorityBase64 = Record;
        packet.PreviousAuthorityBase64 = previous ? Record : string.Empty;
        return packet;
    }

    private static T Echo<T>(T packet, bool previous) where T : LifecycleRecoveryEvidenceEchoBody
    {
        packet.BootstrapAttemptId = Id(1); packet.ProofRevision = 1;
        packet.OriginalAuthorityKey = "lifecycle-recovery-original-v1:" + Hash('a');
        packet.OriginalAuthoritySha256 = Hash('a'); packet.ZoneId = Id(2); packet.ZoneName = Text128(); packet.ZoneGeneration = 3;
        packet.RecoveryLeaseHolderId = IdN(4); packet.RecoveryLeaseRequestId = IdN(5);
        packet.RecoveryLeaseZoneId = packet.ZoneId; packet.RecoveryLeaseRuntimeGeneration = packet.ZoneGeneration;
        packet.RecoveryLeaseUserId = Text128(); packet.RecoveryLeaseSessionEpoch = 6;
        packet.RecoveryLeasePlacementId = Id(7); packet.RecoveryLeaseMode = "Recovery";
        packet.RecoveryLeaseFencingToken = 8; packet.RecoveryLeaseExpiresUnixMilliseconds = 9;
        packet.CurrentAuthorityGeneration = 11; packet.CurrentAuthoritySha256 = Hash('b');
        packet.HasPreviousAuthority = previous; packet.PreviousAuthorityGeneration = previous ? 10 : 0;
        packet.PreviousAuthoritySha256 = previous ? Hash('c') : string.Empty;
        packet.OutboxZoneId = packet.RecoveryLeaseZoneId; packet.OutboxRuntimeGeneration = packet.RecoveryLeaseRuntimeGeneration;
        packet.OutboxUserId = packet.RecoveryLeaseUserId; packet.OutboxSessionEpoch = packet.RecoveryLeaseSessionEpoch;
        packet.OutboxPlacementId = packet.RecoveryLeasePlacementId; packet.OutboxSealState = 2;
        packet.OutboxFinalSequence = -1;
        return packet;
    }

    private static T Bound<T>(T packet, bool previous) where T : LifecycleRecoveryBoundEvidenceBody
    {
        Prepared(packet, previous); packet.OwnerBindingRevision = 1; packet.RecoveryId = Id(20); Owner(packet); return packet;
    }

    private static T Claim<T>(T packet) where T : LifecycleRecoveryClaimBody
    {
        packet.ClaimUserId = packet.RecoveryLeaseUserId; packet.ClaimRecoveryId = packet.RecoveryId;
        packet.ClaimOriginalAuthorityKey = packet.OriginalAuthorityKey;
        packet.ClaimOriginalAuthoritySha256 = packet.OriginalAuthoritySha256;
        packet.ClaimGatewayInstanceId = packet.GatewayInstanceId;
        packet.ClaimRoutingOwnerFencingToken = packet.RoutingOwnerFencingToken;
        packet.ClaimRecoveryEpoch = 1; packet.ClaimVersion = 1;
        packet.ClaimSidecarGeneration = packet.CurrentAuthorityGeneration;
        packet.ClaimSidecarSha256 = packet.CurrentAuthoritySha256;
        packet.ClaimMainPhase = Text128(); packet.ClaimPermitPhase = Text128();
        packet.ClaimRecoveryRole = Text128(); packet.ClaimOperationIntent = Text128();
        packet.ClaimRecoveryAction = Text128(); packet.ClaimCorrelationId = Id(30);
        packet.ClaimAuthority = new string('A', 43); return packet;
    }

    private static T Ack<T>(T packet, char requestHash) where T : LifecycleRecoveryClaimAckBody
    {
        packet.BootstrapAttemptId = Id(1); packet.ProofRevision = 1; packet.OwnerBindingRevision = 1;
        packet.RequestOwnerBindingRevision = 1;
        packet.RequestSha256 = Hash(requestHash); Owner(packet);
        packet.RecoveryLeaseHolderId = IdN(4); packet.RecoveryLeaseRequestId = IdN(5);
        packet.RecoveryLeaseZoneId = Id(2); packet.RecoveryLeaseRuntimeGeneration = 3;
        packet.RecoveryLeaseUserId = Text128(); packet.RecoveryLeaseSessionEpoch = 6;
        packet.RecoveryLeasePlacementId = Id(7); packet.RecoveryLeaseMode = "Recovery";
        packet.RecoveryLeaseFencingToken = 8; packet.RecoveryLeaseExpiresUnixMilliseconds = 9;
        packet.CurrentAuthorityGeneration = 11; packet.CurrentAuthoritySha256 = Hash('b');
        packet.ClaimUserId = packet.RecoveryLeaseUserId; packet.ClaimRecoveryId = Id(20);
        packet.ClaimOriginalAuthorityKey = "lifecycle-recovery-original-v1:" + Hash('a');
        packet.ClaimOriginalAuthoritySha256 = Hash('a'); packet.ClaimGatewayInstanceId = packet.GatewayInstanceId;
        packet.ClaimRoutingOwnerFencingToken = packet.RoutingOwnerFencingToken;
        packet.ClaimRecoveryEpoch = 1; packet.ClaimVersion = 1;
        packet.ClaimSidecarGeneration = packet.CurrentAuthorityGeneration;
        packet.ClaimSidecarSha256 = packet.CurrentAuthoritySha256;
        packet.ClaimMainPhase = Text128(); packet.ClaimPermitPhase = Text128();
        packet.ClaimRecoveryRole = Text128(); packet.ClaimOperationIntent = Text128();
        packet.ClaimRecoveryAction = Text128(); packet.ClaimCorrelationId = Id(30);
        packet.ClaimAuthority = new string('A', 43); return packet;
    }

    private static void Owner(LifecycleRecoveryOwnerReplyBody packet)
    {
        packet.GatewayInstanceId = Gateway(); packet.RoutingOwnerFencingToken = 12;
        packet.ZoneRegistrationReference = Id(13); packet.ZoneConnectionAttempt = 14; packet.GatewayHostGeneration = 15;
    }

    private static void Owner(LifecycleRecoveryBoundEvidenceBody packet)
    {
        packet.GatewayInstanceId = Gateway(); packet.RoutingOwnerFencingToken = 12;
        packet.ZoneRegistrationReference = Id(13); packet.ZoneConnectionAttempt = 14; packet.GatewayHostGeneration = 15;
    }

    private static void Owner(LifecycleRecoveryClaimAckBody packet)
    {
        packet.GatewayInstanceId = Gateway(); packet.RoutingOwnerFencingToken = 12;
        packet.ZoneRegistrationReference = Id(13); packet.ZoneConnectionAttempt = 14; packet.GatewayHostGeneration = 15;
    }

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        T? received = null; var processor = new NetPacketProcessor(); processor.SubscribeReusable<T>(value => received = value);
        NetDataWriter writer = new(); processor.Write(writer, packet); processor.ReadAllPackets(new NetDataReader(writer.Data, 0, writer.Length));
        return Assert.IsType<T>(received);
    }

    private static object RoundTripDynamic(object packet) => packet switch
    {
        ZoneLifecycleRecoveryBootstrapHello2Packet value => RoundTrip(value),
        ZoneLifecycleRecoveryOffer2Packet value => RoundTrip(value),
        ZoneLifecycleClaimRecoveryOffer2Packet value => RoundTrip(value),
        ZoneLifecycleRecoveryCheckpointRequest2Packet value => RoundTrip(value),
        _ => throw new InvalidOperationException(packet.GetType().Name),
    };

    private static NetDataWriter Serialize(object packet)
    {
        var writer = new NetDataWriter(); var processor = new NetPacketProcessor();
        switch (packet)
        {
            case ZoneLifecycleRecoveryBootstrapHello2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveryOwnerBindingReply2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveryOffer2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleClaimRecoveryOffer2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveryCreateClaimAck2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveryTakeoverClaimAck2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveryCheckpointRequest2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveryCheckpointAck2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveryLocatedClaimAck2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveryCloseBegin2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveryLifecycleResultAck2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveredEventOffer2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveredEventAck2Packet p: processor.Write(writer, p); break;
            case ZoneLifecycleRecoveredGatherResult2Packet p: processor.Write(writer, p); break;
            default: throw new ArgumentOutOfRangeException(nameof(packet));
        }
        return writer;
    }

    private static LifecycleRecoveryWirePacketKind Kind(object packet) => packet switch
    {
        ZoneLifecycleRecoveryBootstrapHello2Packet => LifecycleRecoveryWirePacketKind.BootstrapHello,
        ZoneLifecycleRecoveryOwnerBindingReply2Packet => LifecycleRecoveryWirePacketKind.OwnerBindingReply,
        ZoneLifecycleRecoveryOffer2Packet => LifecycleRecoveryWirePacketKind.RecoveryOffer,
        ZoneLifecycleClaimRecoveryOffer2Packet => LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer,
        ZoneLifecycleRecoveryCreateClaimAck2Packet => LifecycleRecoveryWirePacketKind.CreateClaimAck,
        ZoneLifecycleRecoveryTakeoverClaimAck2Packet => LifecycleRecoveryWirePacketKind.TakeoverClaimAck,
        ZoneLifecycleRecoveryCheckpointRequest2Packet => LifecycleRecoveryWirePacketKind.CheckpointRequest,
        ZoneLifecycleRecoveryCheckpointAck2Packet => LifecycleRecoveryWirePacketKind.CheckpointAck,
        ZoneLifecycleRecoveryLocatedClaimAck2Packet => LifecycleRecoveryWirePacketKind.LocatedClaimAck,
        ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet => LifecycleRecoveryWirePacketKind.LocatedKnownClaimAck,
        ZoneLifecycleRecoveryCloseBegin2Packet => LifecycleRecoveryWirePacketKind.RecoveryCloseBegin,
        ZoneLifecycleRecoveryLifecycleResultAck2Packet => LifecycleRecoveryWirePacketKind.LifecycleResultAck,
        ZoneLifecycleRecoveredEventOffer2Packet => LifecycleRecoveryWirePacketKind.RecoveredEventOffer,
        ZoneLifecycleRecoveredEventAck2Packet => LifecycleRecoveryWirePacketKind.RecoveredEventAck,
        ZoneLifecycleRecoveredGatherResult2Packet => LifecycleRecoveryWirePacketKind.RecoveredGatherResult,
        _ => throw new ArgumentOutOfRangeException(nameof(packet)),
    };

    private static bool Valid(LifecycleRecoveryWireBody packet)
        => LifecycleRecoveryWireShape.TryValidate(packet, Kind(packet), RecordLimit);

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "unity")) && Directory.Exists(Path.Combine(directory.FullName, "backend"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new InvalidOperationException("Repository root was not found.");
    }

    private static string Id(int n) => $"00000000-0000-0000-0000-{n:000000000000}";
    private static string IdN(int n) => $"000000000000000000000000{n:00000000}";
    private static string Hash(char c) => new(char.ToLowerInvariant(c), 64);
    private static string Text128() => new('x', 128);
    private static string Gateway() => new('界', 128);
    private static string PreviousGateway() => new('語', 128);
}
