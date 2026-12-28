using System.Text;
using Seamless.LifecycleRecovery;
using Seamless.ZoneProgress;

static class LifecycleVectors
{
    private const int RecordLimit = 32;
    private static readonly string Record = Convert.ToBase64String(new byte[RecordLimit]);

    internal static object AllKinds()
    {
        LifecycleRecoveryBodyCase[] cases = {
            new(Prepared(new ZoneLifecycleRecoveryBootstrapHello2Packet(), true)),
            new(OwnerReply()), new(Bound(new ZoneLifecycleRecoveryOffer2Packet(), true)),
            new(ClaimRecoveryOffer()), new(Ack(new ZoneLifecycleRecoveryCreateClaimAck2Packet(), '3')),
            new(TakeoverAck()), new(Checkpoint()), new(CheckpointAck()), new(LocatedAck()), new(LocatedAck(true)),
            new(LocatedKnownAck()), new(CloseBegin()), new(LifecycleResult()),
            new(RecoveredEventOffer()), new(RecoveredEventAck()), new(RecoveredGatherResult())
        };
        var result = new List<object>();
        foreach (var fixture in cases)
        {
            var packet = fixture.Packet;
            if (packet is ZoneLifecycleRecoveredEventOffer2Packet ev) ev.SavedEventBytes = new byte[] { 1, 2, 3 };
            result.Add(Project(packet, "valid", RecordLimit));
            result.Add(Project(packet, "limit", 1));
            packet.ProofRevision = 0;
            result.Add(Project(packet, "proof", RecordLimit));
        }
        return result;
    }

    internal static object OriginalKeys()
    {
        return new[] { "zone", "日本", "🌿", new string('a', 128) }.Select(zone => {
            var tuple = new ZoneLifecycleFullC2(2, "session", "user", AdditionalVectors.Id, 1, 2, AdditionalVectors.Id,
                "gateway", 3, AdditionalVectors.Id, AdditionalVectors.Id, zone, 1, AdditionalVectors.Id, "Initial", "");
            return new { Zone = zone, Key = ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(tuple) };
        });
    }

    internal static object Surrogate(string value)
    {
        var packet = Prepared(new ZoneLifecycleRecoveryBootstrapHello2Packet(), true);
        packet.ZoneName = value;
        const LifecycleRecoveryWirePacketKind kind = LifecycleRecoveryWirePacketKind.BootstrapHello;
        string? key = null;
        string? error = null;
        try {
            var tuple = new ZoneLifecycleFullC2(2, "session", "user", AdditionalVectors.Id, 1, 2, AdditionalVectors.Id,
                "gateway", 3, AdditionalVectors.Id, AdditionalVectors.Id, value, 1, AdditionalVectors.Id, "Initial", "");
            key = ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(tuple);
        } catch (Exception e) { error = e.GetType().Name; }
        bool valid = LifecycleRecoveryWireShape.TryValidate(packet, kind, RecordLimit);
        bool computes = LifecycleRecoveryWireRequestDigest.TryCompute(packet, kind, RecordLimit, out string digest);
        return new { Valid = valid, Computes = computes, Digest = digest, Key = key, Error = error };
    }

    private sealed record LifecycleRecoveryBodyCase(LifecycleRecoveryWireBody Packet);

    private static object Project(LifecycleRecoveryWireBody packet, string label, int maximum)
    {
        var fields = packet.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(packet));
        int wireBytes = 8 + fields.Values.Sum(value => value switch {
            int => 4, long => 8, bool => 1, string s => 2 + Encoding.UTF8.GetByteCount(s), byte[] b => 2 + b.Length,
            _ => throw new InvalidOperationException()
        });
        var kind = Kind(packet);
        bool valid = LifecycleRecoveryWireShape.TryValidate(packet, kind, maximum);
        bool serialized = LifecycleRecoveryWireShape.TryValidateSerialized(packet, kind, maximum, wireBytes);
        bool computes = LifecycleRecoveryWireRequestDigest.TryCompute(packet, kind, maximum, out string digest);
        return new { Label = label, Kind = (int)kind, Maximum = maximum, Fields = fields, WireBytes = wireBytes,
            Valid = valid, Serialized = serialized, Computes = computes, Digest = digest };
    }

    // Fixture shapes from GatewayServer.Tests/LifecycleRecoveryWirePacketTests.cs.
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
    private static string Id(int n) => $"00000000-0000-0000-0000-{n:000000000000}";
    private static string IdN(int n) => $"000000000000000000000000{n:00000000}";
    private static string Hash(char c) => new(char.ToLowerInvariant(c), 64);
    private static string Text128() => new('x', 128);
    private static string Gateway() => new('界', 128);

}
