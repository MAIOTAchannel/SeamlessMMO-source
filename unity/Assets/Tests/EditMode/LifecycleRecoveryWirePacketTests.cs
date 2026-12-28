using System;
using LiteNetLib.Utils;
using NUnit.Framework;
using Seamless.LifecycleRecovery;
using Seamless.ZoneProgress;

public sealed class LifecycleRecoveryWirePacketTests
{
    [Test]
    public void MaximumBootstrapHelloRoundTripsTheConcreteUnityPacket()
    {
        int limit = ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes;
        ZoneLifecycleRecoveryBootstrapHello2Packet original = MaximumHello(limit);
        Assert.That(LifecycleRecoveryWireShape.TryValidate(original,
            LifecycleRecoveryWirePacketKind.BootstrapHello, limit), Is.True);

        ZoneLifecycleRecoveryBootstrapHello2Packet received = null;
        var processor = new NetPacketProcessor();
        processor.SubscribeReusable<ZoneLifecycleRecoveryBootstrapHello2Packet>(packet => received = packet);
        var writer = new NetDataWriter(); processor.Write(writer, original);
        Assert.That(writer.Length, Is.EqualTo(LifecycleRecoveryWireShape.MaximumSerializedBytes(
            LifecycleRecoveryWirePacketKind.BootstrapHello, limit)));
        processor.ReadAllPackets(new NetDataReader(writer.Data, 0, writer.Length));

        Assert.That(received, Is.Not.Null);
        Assert.That(LifecycleRecoveryWireShape.TryValidateSerialized(received,
            LifecycleRecoveryWirePacketKind.BootstrapHello, limit, writer.Length), Is.True);
        Assert.That(received.CurrentAuthorityBase64, Is.EqualTo(original.CurrentAuthorityBase64));
        Assert.That(received.PreviousAuthorityBase64, Is.EqualTo(original.PreviousAuthorityBase64));
    }

    [Test]
    public void TenConcretePacketKindsHaveDistinctGlobalWireNames()
    {
        Type[] packets =
        {
            typeof(ZoneLifecycleRecoveryBootstrapHello2Packet), typeof(ZoneLifecycleRecoveryOwnerBindingReply2Packet),
            typeof(ZoneLifecycleRecoveryOffer2Packet), typeof(ZoneLifecycleClaimRecoveryOffer2Packet),
            typeof(ZoneLifecycleRecoveryCreateClaimAck2Packet), typeof(ZoneLifecycleRecoveryTakeoverClaimAck2Packet),
            typeof(ZoneLifecycleRecoveryCheckpointRequest2Packet), typeof(ZoneLifecycleRecoveryCheckpointAck2Packet),
            typeof(ZoneLifecycleRecoveryLocatedClaimAck2Packet),
            typeof(ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet),
        };
        Assert.That(packets, Is.Unique);
        foreach (Type packet in packets) Assert.That(packet.Namespace, Is.Null);
    }

    [Test]
    public void MaximumHelloDigestMatchesTheBackendFixedVector()
    {
        int limit = ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes;
        ZoneLifecycleRecoveryBootstrapHello2Packet packet = MaximumHello(limit);
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(packet,
            LifecycleRecoveryWirePacketKind.BootstrapHello, limit, out string digest), Is.True);
        // This vector shifted because ZoneLifecycleAuthorityRecord's C2()/Identity() now encode ZoneId as an opaque
        // canonical string via Text (length-prefixed UTF-8, up to 36 bytes), not Guid (16 raw bytes with no format
        // tag). ZoneManager issues zone ids in "N" format; Guid()'s fixed-size round trip always decodes back to "D"
        // regardless of what was written, which broke two things for an "N" zone id: (1) a decoded record's C2.ZoneId
        // would disagree with its own OriginalLease/Outbox Identity.ZoneId (ValidateRecord: "C2, lease and outbox
        // identity differ"), and (2) after a ZoneServer restart, a persisted "N" zone id reloaded from disk would no
        // longer plain-string-equal the live "N" registration in ZoneLifecycleRecoveryDiscovery's
        // `c2.ZoneId != zoneId` lineage check. Text preserves the original string exactly, so neither happens. Kept
        // identical to backend/gateway/GatewayServer.Tests/LifecycleRecoveryWirePacketTests.cs's copy of this same fixed
        // vector, since both compile the identical ZoneLifecycleAuthorityRecord.cs (see ProgressDomain.csproj's file link).
        Assert.That(digest, Is.EqualTo("a4d45c03bcf31b76876ec8c5f7b714860ece3798e31f6ec7a8b75dc604674bf3"));

        packet.ProofRevision++;
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(packet,
            LifecycleRecoveryWirePacketKind.BootstrapHello, limit, out string changed), Is.True);
        Assert.That(changed, Is.Not.EqualTo(digest));
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(packet,
            LifecycleRecoveryWirePacketKind.RecoveryOffer, limit, out _), Is.False);
    }

    private static ZoneLifecycleRecoveryBootstrapHello2Packet MaximumHello(int limit)
    {
        string record = Convert.ToBase64String(new byte[limit]);
        return new ZoneLifecycleRecoveryBootstrapHello2Packet
        {
            BootstrapAttemptId = Id(1), ProofRevision = 1, OwnerBindingRevision = 0,
            OriginalAuthorityKey = "lifecycle-recovery-original-v1:" + Hash('a'),
            OriginalAuthoritySha256 = Hash('a'), ZoneId = Id(2), ZoneName = new string('x', 128), ZoneGeneration = 3,
            RecoveryLeaseHolderId = IdN(4), RecoveryLeaseRequestId = IdN(5), RecoveryLeaseZoneId = Id(2),
            RecoveryLeaseRuntimeGeneration = 3, RecoveryLeaseUserId = new string('x', 128),
            RecoveryLeaseSessionEpoch = 6, RecoveryLeasePlacementId = Id(7), RecoveryLeaseMode = "Recovery",
            RecoveryLeaseFencingToken = 8, RecoveryLeaseExpiresUnixMilliseconds = 9,
            CurrentAuthorityGeneration = 11, CurrentAuthoritySha256 = Hash('b'), CurrentAuthorityBase64 = record,
            HasPreviousAuthority = true, PreviousAuthorityGeneration = 10,
            PreviousAuthoritySha256 = Hash('c'), PreviousAuthorityBase64 = record,
            OutboxZoneId = Id(2), OutboxRuntimeGeneration = 3, OutboxUserId = new string('x', 128),
            OutboxSessionEpoch = 6, OutboxPlacementId = Id(7), OutboxSealState = 2,
            OutboxLastIssuedSequence = 0, OutboxLastAcknowledgedSequence = 0, OutboxFinalSequence = -1,
        };
    }

    private static string Id(int n) => $"00000000-0000-0000-0000-{n:000000000000}";
    private static string IdN(int n) => $"000000000000000000000000{n:00000000}";
    private static string Hash(char c) => new string(c, 64);
}
