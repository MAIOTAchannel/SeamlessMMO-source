using LiteNetLib.Utils;

namespace GatewayServer.Tests;

public sealed class ProtocolV2WirePacketTests
{
    private const long Boundary = (long)int.MaxValue + 1L;

    [Fact]
    public void NormalRequests_RoundTripV2MetadataAtLongBoundary()
    {
        AssertCommandMetadata(new InventoryUseRequestPacket { SlotIndex = 3, ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new InventoryDiscardRequestPacket { SlotIndex = 3, Count = Boundary, ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new CraftRequestPacket { RecipeId = "recipe", ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new GatherRequestPacket { GatherNodeId = "forest-tree", ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new EquipmentEquipRequestPacket { SlotIndex = 3, ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new EquipmentUnequipRequestPacket { EquipSlot = 1, ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new ShopBuyRequestPacket { ItemId = "potion_small", Count = Boundary, ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new ShopSellRequestPacket { SlotIndex = 3, Count = Boundary, ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new CharacterClassChangeRequestPacket { Class = 2, ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new QuestAcceptRequestPacket { QuestId = "quest", ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new QuestAbandonRequestPacket { QuestId = "quest", ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new QuestClaimRequestPacket { QuestId = "quest", ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new SkillUnlockRequestPacket { SkillId = "skill", ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
        AssertCommandMetadata(new SkillLoadoutAssignRequestPacket { Slot = 1, SkillId = "skill", ProtocolVersion = 2, CommandEpoch = Boundary, Sequence = Boundary + 1, ExpectedProgressRevision = Boundary + 2 });
    }

    [Fact]
    public void SessionTerminalAndLongState_RoundTripBeyondIntMax()
    {
        SessionHello2Packet hello = RoundTrip(new SessionHello2Packet { ProtocolVersion = 2, AuthToken = "token", UserId = "user", InitialZoneId = 4, InitialZoneName = "Zone_Default" });
        Assert.Equal("user", hello.UserId);
        Assert.Equal("Zone_Default", hello.InitialZoneName);

        SessionAcceptedPacket accepted = RoundTrip(new SessionAcceptedPacket { ProtocolVersion = 2, CommandEpoch = Boundary, NextSequence = Boundary + 1, ProgressRevision = Boundary + 2 });
        Assert.Equal(Boundary + 2, accepted.ProgressRevision);

        ProgressTerminalPacket terminal = RoundTrip(new ProgressTerminalPacket { ProtocolVersion = 2, Operation = "Gather", Outcome = "Accepted", Recorded = true, CommandEpoch = Boundary, RequestedSequence = Boundary + 1, NextSequence = Boundary + 2, ProgressRevision = Boundary + 3, Message = "recorded" });
        Assert.Equal(Boundary + 3, terminal.ProgressRevision);
        Assert.Equal(Boundary + 1, terminal.RequestedSequence);

        Assert.Equal(Boundary, RoundTrip(new InventorySlotStatePacket { Count = Boundary }).Count);
        Assert.Equal(Boundary, RoundTrip(new CurrencyStatePacket { Gold = Boundary }).Gold);
        Assert.Equal(Boundary, RoundTrip(new StatusStatePacket { Experience = Boundary, ExperienceToNextLevel = Boundary + 1 }).Experience);
        Assert.Equal(Boundary, RoundTrip(new QuestObjectiveStatePacket { Progress = Boundary, Required = Boundary + 1 }).Progress);
        Assert.Equal(Boundary, RoundTrip(new QuestRewardGrantedPacket { Experience = Boundary, TotalExperience = Boundary + 1 }).Experience);
        Assert.Equal(Boundary, RoundTrip(new GatherResultPacket { GrantedCount = Boundary }).GrantedCount);
        Assert.Equal(Boundary, RoundTrip(new CompendiumEntryStatePacket { KillCount = Boundary }).KillCount);
        Assert.Equal(Boundary, RoundTrip(new ActivityLogPacket { Amount = Boundary }).Amount);
    }

    [Fact]
    public void InitialAdmissionCleanupPackets_RoundTripTheFullOriginAndStableReceipt()
    {
        var proof = new ZoneInitialAdmissionCleanupProof2Packet { SessionId = "session", UserId = "alice", AuthSessionId = "00000000-0000-0000-0000-000000000011", SessionEpoch = Boundary,
            ConsumerEpoch = Boundary + 1, ConsumerClaimId = "00000000-0000-0000-0000-000000000012", GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = Boundary + 2,
            PlacementId = "00000000-0000-0000-0000-000000000013", ZoneId = "00000000-0000-0000-0000-000000000014", ZoneName = "forest", ZoneGeneration = Boundary + 3,
            AdmissionAttemptId = "00000000-0000-0000-0000-000000000015", AdmissionPurpose = "Initial", TransferId = string.Empty, CreateNewSucceeded = true, EventPathNeverOpened = true, LocalSealCloseSucceeded = true };
        ZoneInitialAdmissionCleanupProof2Packet receivedProof = RoundTrip(proof);
        Assert.Equal((proof.AuthSessionId, proof.SessionEpoch, proof.ConsumerEpoch, proof.RoutingOwnerFencingToken, proof.PlacementId, proof.ZoneGeneration, proof.AdmissionAttemptId, proof.AdmissionPurpose, proof.TransferId),
            (receivedProof.AuthSessionId, receivedProof.SessionEpoch, receivedProof.ConsumerEpoch, receivedProof.RoutingOwnerFencingToken, receivedProof.PlacementId, receivedProof.ZoneGeneration, receivedProof.AdmissionAttemptId, receivedProof.AdmissionPurpose, receivedProof.TransferId));
        Assert.True(receivedProof.CreateNewSucceeded && receivedProof.EventPathNeverOpened && receivedProof.LocalSealCloseSucceeded && !receivedProof.StorageUnknown && !receivedProof.ExistingJournal && !receivedProof.CleanupUnknown);

        var ack = new ZoneInitialAdmissionCleanupAck2Packet { ReceiptId = "00000000-0000-0000-0000-000000000016", SessionId = proof.SessionId, UserId = proof.UserId, AuthSessionId = proof.AuthSessionId,
            SessionEpoch = proof.SessionEpoch, ConsumerEpoch = proof.ConsumerEpoch, ConsumerClaimId = proof.ConsumerClaimId, GatewayInstanceId = proof.GatewayInstanceId,
            RoutingOwnerFencingToken = proof.RoutingOwnerFencingToken, PlacementId = proof.PlacementId, ZoneId = proof.ZoneId, ZoneName = proof.ZoneName, ZoneGeneration = proof.ZoneGeneration, AdmissionAttemptId = proof.AdmissionAttemptId, AdmissionPurpose = proof.AdmissionPurpose, TransferId = proof.TransferId };
        ZoneInitialAdmissionCleanupAckReceipt2Packet receipt = RoundTrip(new ZoneInitialAdmissionCleanupAckReceipt2Packet { ReceiptId = ack.ReceiptId, SessionId = ack.SessionId, UserId = ack.UserId, AuthSessionId = ack.AuthSessionId,
            SessionEpoch = ack.SessionEpoch, ConsumerEpoch = ack.ConsumerEpoch, ConsumerClaimId = ack.ConsumerClaimId, GatewayInstanceId = ack.GatewayInstanceId, RoutingOwnerFencingToken = ack.RoutingOwnerFencingToken,
            PlacementId = ack.PlacementId, ZoneId = ack.ZoneId, ZoneName = ack.ZoneName, ZoneGeneration = ack.ZoneGeneration, AdmissionAttemptId = ack.AdmissionAttemptId, AdmissionPurpose = ack.AdmissionPurpose, TransferId = ack.TransferId });
        Assert.Equal((ack.ReceiptId, ack.PlacementId, ack.AdmissionAttemptId, ack.AdmissionPurpose, ack.TransferId, ack.ZoneGeneration), (receipt.ReceiptId, receipt.PlacementId, receipt.AdmissionAttemptId, receipt.AdmissionPurpose, receipt.TransferId, receipt.ZoneGeneration));
    }

    [Fact]
    public void E2aCommittedPackets_RoundTripTheExactVitalFreeC2TupleAndKeepDeclaredLayout()
    {
        ZoneAdmissionCommitted2Packet committed = Committed();
        ZoneAdmissionCommitted2Packet received = RoundTrip(committed);
        Assert.True(ZoneEventTransportPacketValidation.IsValid(received));
        Assert.Equal((committed.SessionId, committed.UserId, committed.AuthSessionId, committed.SessionEpoch, committed.ConsumerEpoch, committed.ConsumerClaimId, committed.GatewayInstanceId, committed.RoutingOwnerFencingToken, committed.PlacementId, committed.ZoneId, committed.ZoneName, committed.ZoneGeneration, committed.AdmissionAttemptId, committed.AdmissionPurpose, committed.TransferId),
            (received.SessionId, received.UserId, received.AuthSessionId, received.SessionEpoch, received.ConsumerEpoch, received.ConsumerClaimId, received.GatewayInstanceId, received.RoutingOwnerFencingToken, received.PlacementId, received.ZoneId, received.ZoneName, received.ZoneGeneration, received.AdmissionAttemptId, received.AdmissionPurpose, received.TransferId));
        ZoneAdmissionCommittedReceipt2Packet receipt = RoundTrip(new ZoneAdmissionCommittedReceipt2Packet { SessionId = committed.SessionId, UserId = committed.UserId, AuthSessionId = committed.AuthSessionId, SessionEpoch = committed.SessionEpoch, ConsumerEpoch = committed.ConsumerEpoch, ConsumerClaimId = committed.ConsumerClaimId, GatewayInstanceId = committed.GatewayInstanceId, RoutingOwnerFencingToken = committed.RoutingOwnerFencingToken, PlacementId = committed.PlacementId, ZoneId = committed.ZoneId, ZoneName = committed.ZoneName, ZoneGeneration = committed.ZoneGeneration, AdmissionAttemptId = committed.AdmissionAttemptId, AdmissionPurpose = committed.AdmissionPurpose, TransferId = committed.TransferId });
        Assert.True(ZoneEventTransportPacketValidation.IsValid(receipt));
        Assert.Equal(committed.ProtocolVersion, receipt.ProtocolVersion);
        Assert.Equal((committed.SessionId, committed.UserId, committed.AuthSessionId, committed.SessionEpoch, committed.ConsumerEpoch, committed.ConsumerClaimId, committed.GatewayInstanceId, committed.RoutingOwnerFencingToken, committed.PlacementId, committed.ZoneId, committed.ZoneName, committed.ZoneGeneration, committed.AdmissionAttemptId, committed.AdmissionPurpose, committed.TransferId),
            (receipt.SessionId, receipt.UserId, receipt.AuthSessionId, receipt.SessionEpoch, receipt.ConsumerEpoch, receipt.ConsumerClaimId, receipt.GatewayInstanceId, receipt.RoutingOwnerFencingToken, receipt.PlacementId, receipt.ZoneId, receipt.ZoneName, receipt.ZoneGeneration, receipt.AdmissionAttemptId, receipt.AdmissionPurpose, receipt.TransferId));
        AssertLayout<ZoneAdmissionCommitted2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId");
        AssertLayout<ZoneAdmissionCommittedReceipt2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId");
        AssertLayout<ClientJoin2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "SpawnX", "SpawnY", "SpawnZ", "VelocityX", "VelocityY", "VelocityZ", "CurrentHealth", "MaxHealth", "Attack", "FlatDefense");
        AssertLayout<ZoneInitialAdmissionResult2Packet>("ProtocolVersion", "Outcome", "Reason", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId");
        AssertLayout<ZoneInitialAdmissionCancel2Packet>("ProtocolVersion", "Reason", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId");
        AssertLayout<ZoneInitialAdmissionCleanupProof2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "CreateNewSucceeded", "EventPathNeverOpened", "LocalSealCloseSucceeded", "StorageUnknown", "ExistingJournal", "CleanupUnknown");
        AssertLayout<ZoneInitialAdmissionCleanupAck2Packet>("ProtocolVersion", "ReceiptId", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId");
        AssertLayout<ZoneInitialAdmissionCleanupAckReceipt2Packet>("ProtocolVersion", "ReceiptId", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId");
    }

    [Fact]
    public void GatherPermitPackets_RoundTripExactFrozenTupleAndRejectNoncanonicalFields()
    {
        ZoneAdmissionCommitted2Packet c = Committed();
        ZoneGatherPermitRequest2Packet request = new() { SessionId=c.SessionId, UserId=c.UserId, AuthSessionId=c.AuthSessionId, SessionEpoch=c.SessionEpoch, ConsumerEpoch=c.ConsumerEpoch, ConsumerClaimId=c.ConsumerClaimId, GatewayInstanceId=c.GatewayInstanceId, RoutingOwnerFencingToken=c.RoutingOwnerFencingToken, PlacementId=c.PlacementId, ZoneId=c.ZoneId, ZoneName=c.ZoneName, ZoneGeneration=c.ZoneGeneration, AdmissionAttemptId=c.AdmissionAttemptId, AdmissionPurpose=c.AdmissionPurpose, TransferId=c.TransferId, PermitId="00000000-0000-0000-0000-0000000000ab", CommandEpoch=Boundary, Sequence=Boundary + 1, Operation="Gather", CommandInputHash=new string('A', 64), FrozenRequestByteCount=32768 };
        ZoneGatherPermitRequest2Packet received = RoundTrip(request);
        Assert.True(ZoneGatherPermitPacketValidation.IsValid(received));
        Assert.Equal((request.PermitId, request.CommandEpoch, request.Sequence, request.Operation, request.CommandInputHash, request.FrozenRequestByteCount), (received.PermitId, received.CommandEpoch, received.Sequence, received.Operation, received.CommandInputHash, received.FrozenRequestByteCount));
        // The host dispatches the two outbound control types with their concrete generic type.  Round-trip each
        // concrete body through NetPacketProcessor so an accidental `object` serialization cannot pass here.
        ZoneGatherPermitRelease2Packet release = RoundTrip(new ZoneGatherPermitRelease2Packet { SessionId=request.SessionId, UserId=request.UserId, AuthSessionId=request.AuthSessionId, SessionEpoch=request.SessionEpoch, ConsumerEpoch=request.ConsumerEpoch, ConsumerClaimId=request.ConsumerClaimId, GatewayInstanceId=request.GatewayInstanceId, RoutingOwnerFencingToken=request.RoutingOwnerFencingToken, PlacementId=request.PlacementId, ZoneId=request.ZoneId, ZoneName=request.ZoneName, ZoneGeneration=request.ZoneGeneration, AdmissionAttemptId=request.AdmissionAttemptId, AdmissionPurpose=request.AdmissionPurpose, TransferId=request.TransferId, PermitId=request.PermitId, CommandEpoch=request.CommandEpoch, Sequence=request.Sequence, Operation=request.Operation, CommandInputHash=request.CommandInputHash, FrozenRequestByteCount=request.FrozenRequestByteCount });
        Assert.True(ZoneGatherPermitPacketValidation.IsValid(release));
        Assert.Equal((request.SessionId, request.ZoneId, request.ZoneGeneration, request.PermitId, request.CommandInputHash, request.FrozenRequestByteCount), (release.SessionId, release.ZoneId, release.ZoneGeneration, release.PermitId, release.CommandInputHash, release.FrozenRequestByteCount));
        ZoneGatherPermitRequest2Packet? deliveredRequest = null; ZoneGatherPermitRelease2Packet? deliveredRelease = null;
        Assert.True(GatewayGatherPermitWireDispatch.Send(request, packet => { deliveredRequest = RoundTrip(packet); return true; }, _ => false));
        Assert.True(GatewayGatherPermitWireDispatch.Send(release, _ => false, packet => { deliveredRelease = RoundTrip(packet); return true; }));
        Assert.NotNull(deliveredRequest); Assert.NotNull(deliveredRelease);
        Assert.Equal((request.ZoneId, request.PermitId, request.CommandInputHash, request.FrozenRequestByteCount), (deliveredRequest!.ZoneId, deliveredRequest.PermitId, deliveredRequest.CommandInputHash, deliveredRequest.FrozenRequestByteCount));
        Assert.Equal((release.ZoneId, release.PermitId, release.CommandInputHash, release.FrozenRequestByteCount), (deliveredRelease!.ZoneId, deliveredRelease.PermitId, deliveredRelease.CommandInputHash, deliveredRelease.FrozenRequestByteCount));
        AssertLayout<ZoneGatherPermitRequest2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "PermitId", "CommandEpoch", "Sequence", "Operation", "CommandInputHash", "FrozenRequestByteCount", "NodeId", "TransferGeneration");
        AssertLayout<ZoneGatherPermitGrant2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "PermitId", "CommandEpoch", "Sequence", "Operation", "CommandInputHash", "FrozenRequestByteCount");
        AssertLayout<ZoneGatherPermitRelease2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "PermitId", "CommandEpoch", "Sequence", "Operation", "CommandInputHash", "FrozenRequestByteCount");
        AssertLayout<ZoneGatherPermitReleaseReceipt2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "PermitId", "CommandEpoch", "Sequence", "Operation", "CommandInputHash", "FrozenRequestByteCount");
        received.CommandInputHash = new string('a', 64); Assert.False(ZoneGatherPermitPacketValidation.IsValid(received));
        received.CommandInputHash = new string('A', 64); received.PermitId = request.PermitId.ToUpperInvariant(); Assert.False(ZoneGatherPermitPacketValidation.IsValid(received));
        received.PermitId = request.PermitId; received.FrozenRequestByteCount = 0; Assert.False(ZoneGatherPermitPacketValidation.IsValid(received));
        received.FrozenRequestByteCount = 1; received.Sequence = long.MaxValue; Assert.False(ZoneGatherPermitPacketValidation.IsValid(received));
    }

    [Fact]
    public void SourceRetirePackets_RoundTripFullTupleAndRequireExactReceiptEcho()
    {
        ZoneAdmissionCommitted2Packet c = Committed();
        ZoneSourceRetire2Packet request = new() { SessionId=c.SessionId, UserId=c.UserId, AuthSessionId=c.AuthSessionId, SessionEpoch=c.SessionEpoch, ConsumerEpoch=c.ConsumerEpoch, ConsumerClaimId=c.ConsumerClaimId, GatewayInstanceId=c.GatewayInstanceId, RoutingOwnerFencingToken=c.RoutingOwnerFencingToken, PlacementId=c.PlacementId, ZoneId=c.ZoneId, ZoneName=c.ZoneName, ZoneGeneration=c.ZoneGeneration, AdmissionAttemptId=c.AdmissionAttemptId, AdmissionPurpose=c.AdmissionPurpose, TransferId=c.TransferId, RetirementId="00000000-0000-0000-0000-0000000000ab", RetirementReason="Switch", FinalEventSequence=0 };
        ZoneSourceRetire2Packet received = RoundTrip(request);
        Assert.True(ZoneSourceRetirePacketValidation.IsValid(received));
        ZoneSourceRetireReceipt2Packet receipt = RoundTrip(new ZoneSourceRetireReceipt2Packet { SessionId=request.SessionId, UserId=request.UserId, AuthSessionId=request.AuthSessionId, SessionEpoch=request.SessionEpoch, ConsumerEpoch=request.ConsumerEpoch, ConsumerClaimId=request.ConsumerClaimId, GatewayInstanceId=request.GatewayInstanceId, RoutingOwnerFencingToken=request.RoutingOwnerFencingToken, PlacementId=request.PlacementId, ZoneId=request.ZoneId, ZoneName=request.ZoneName, ZoneGeneration=request.ZoneGeneration, AdmissionAttemptId=request.AdmissionAttemptId, AdmissionPurpose=request.AdmissionPurpose, TransferId=request.TransferId, RetirementId=request.RetirementId, RetirementReason=request.RetirementReason, FinalEventSequence=request.FinalEventSequence, ReceiptId=Id(92) });
        ZoneSourceRetireConfirm2Packet confirm = RoundTrip(new ZoneSourceRetireConfirm2Packet { SessionId=receipt.SessionId, UserId=receipt.UserId, AuthSessionId=receipt.AuthSessionId, SessionEpoch=receipt.SessionEpoch, ConsumerEpoch=receipt.ConsumerEpoch, ConsumerClaimId=receipt.ConsumerClaimId, GatewayInstanceId=receipt.GatewayInstanceId, RoutingOwnerFencingToken=receipt.RoutingOwnerFencingToken, PlacementId=receipt.PlacementId, ZoneId=receipt.ZoneId, ZoneName=receipt.ZoneName, ZoneGeneration=receipt.ZoneGeneration, AdmissionAttemptId=receipt.AdmissionAttemptId, AdmissionPurpose=receipt.AdmissionPurpose, TransferId=receipt.TransferId, RetirementId=receipt.RetirementId, RetirementReason=receipt.RetirementReason, FinalEventSequence=receipt.FinalEventSequence, ReceiptId=receipt.ReceiptId });
        Assert.True(ZoneSourceRetirePacketValidation.IsValid(receipt)); Assert.True(ZoneSourceRetirePacketValidation.IsValid(confirm));
        AssertLayout<ZoneSourceRetire2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "RetirementId", "RetirementReason", "FinalEventSequence");
        AssertLayout<ZoneSourceRetireReceipt2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "RetirementId", "RetirementReason", "FinalEventSequence", "ReceiptId");
        AssertLayout<ZoneSourceRetireConfirm2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "RetirementId", "RetirementReason", "FinalEventSequence", "ReceiptId");
        received.RetirementId = received.RetirementId.ToUpperInvariant(); Assert.False(ZoneSourceRetirePacketValidation.IsValid(received));
        received.RetirementId = request.RetirementId; received.RetirementReason = "switch"; Assert.False(ZoneSourceRetirePacketValidation.IsValid(received));
        received.RetirementReason = "Close"; Assert.True(ZoneSourceRetirePacketValidation.IsValid(received));
        received.RetirementReason = "Unknown"; Assert.False(ZoneSourceRetirePacketValidation.IsValid(received));
        received.RetirementReason = request.RetirementReason; received.FinalEventSequence = -1; Assert.False(ZoneSourceRetirePacketValidation.IsValid(received));

        confirm.RetirementReason = "Close";
        ZoneNormalRetirementApplied2Packet applied = RoundTrip(new ZoneNormalRetirementApplied2Packet {
            ProtocolVersion=confirm.ProtocolVersion,SessionId=confirm.SessionId,UserId=confirm.UserId,AuthSessionId=confirm.AuthSessionId,
            SessionEpoch=confirm.SessionEpoch,ConsumerEpoch=confirm.ConsumerEpoch,ConsumerClaimId=confirm.ConsumerClaimId,
            GatewayInstanceId=confirm.GatewayInstanceId,RoutingOwnerFencingToken=confirm.RoutingOwnerFencingToken,
            PlacementId=confirm.PlacementId,ZoneId=confirm.ZoneId,ZoneName=confirm.ZoneName,ZoneGeneration=confirm.ZoneGeneration,
            AdmissionAttemptId=confirm.AdmissionAttemptId,AdmissionPurpose=confirm.AdmissionPurpose,TransferId=confirm.TransferId,
            RetirementId=confirm.RetirementId,RetirementReason=confirm.RetirementReason,FinalEventSequence=confirm.FinalEventSequence,
            SourceRetireReceiptId=confirm.ReceiptId,AppliedId=Id(93) });
        ZoneNormalRetirementAppliedReceipt2Packet appliedReceipt = RoundTrip(new ZoneNormalRetirementAppliedReceipt2Packet {
            ProtocolVersion=applied.ProtocolVersion,SessionId=applied.SessionId,UserId=applied.UserId,AuthSessionId=applied.AuthSessionId,
            SessionEpoch=applied.SessionEpoch,ConsumerEpoch=applied.ConsumerEpoch,ConsumerClaimId=applied.ConsumerClaimId,
            GatewayInstanceId=applied.GatewayInstanceId,RoutingOwnerFencingToken=applied.RoutingOwnerFencingToken,
            PlacementId=applied.PlacementId,ZoneId=applied.ZoneId,ZoneName=applied.ZoneName,ZoneGeneration=applied.ZoneGeneration,
            AdmissionAttemptId=applied.AdmissionAttemptId,AdmissionPurpose=applied.AdmissionPurpose,TransferId=applied.TransferId,
            RetirementId=applied.RetirementId,RetirementReason=applied.RetirementReason,FinalEventSequence=applied.FinalEventSequence,
            SourceRetireReceiptId=applied.SourceRetireReceiptId,AppliedId=applied.AppliedId });
        Assert.True(ZoneSourceRetirePacketValidation.IsValid(applied));
        Assert.True(ZoneSourceRetirePacketValidation.IsValid(appliedReceipt));
        AssertLayout<ZoneNormalRetirementApplied2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "RetirementId", "RetirementReason", "FinalEventSequence", "SourceRetireReceiptId", "AppliedId");
        AssertLayout<ZoneNormalRetirementAppliedReceipt2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "RetirementId", "RetirementReason", "FinalEventSequence", "SourceRetireReceiptId", "AppliedId");
        applied.AppliedId="aaaaaaaa-0000-0000-0000-000000000001"; Assert.True(ZoneSourceRetirePacketValidation.IsValid(applied));
        applied.AppliedId=applied.AppliedId.ToUpperInvariant(); Assert.False(ZoneSourceRetirePacketValidation.IsValid(applied));
        applied.AppliedId=Id(93); applied.RetirementReason="Switch"; Assert.False(ZoneSourceRetirePacketValidation.IsValid(applied));
    }

    [Fact]
    public void NormalClosePackets_RoundTripFullC2AndRejectBoundaryViolations()
    {
        ZoneAdmissionCommitted2Packet c = Committed();
        ZoneNormalCloseBegin2Packet begin = new() { SessionId=c.SessionId, UserId=c.UserId, AuthSessionId=c.AuthSessionId, SessionEpoch=c.SessionEpoch, ConsumerEpoch=c.ConsumerEpoch, ConsumerClaimId=c.ConsumerClaimId, GatewayInstanceId=c.GatewayInstanceId, RoutingOwnerFencingToken=c.RoutingOwnerFencingToken, PlacementId=c.PlacementId, ZoneId=c.ZoneId, ZoneName=c.ZoneName, ZoneGeneration=c.ZoneGeneration, AdmissionAttemptId=c.AdmissionAttemptId, AdmissionPurpose=c.AdmissionPurpose, TransferId=c.TransferId, RetirementId="00000000-0000-0000-0000-0000000000ab" };
        ZoneNormalCloseBegin2Packet received = RoundTrip(begin); Assert.True(ZoneNormalClosePacketValidation.IsValid(received));
        ZoneNormalCloseReady2Packet ready = RoundTrip(new ZoneNormalCloseReady2Packet { ProtocolVersion=begin.ProtocolVersion, SessionId=begin.SessionId, UserId=begin.UserId, AuthSessionId=begin.AuthSessionId, SessionEpoch=begin.SessionEpoch, ConsumerEpoch=begin.ConsumerEpoch, ConsumerClaimId=begin.ConsumerClaimId, GatewayInstanceId=begin.GatewayInstanceId, RoutingOwnerFencingToken=begin.RoutingOwnerFencingToken, PlacementId=begin.PlacementId, ZoneId=begin.ZoneId, ZoneName=begin.ZoneName, ZoneGeneration=begin.ZoneGeneration, AdmissionAttemptId=begin.AdmissionAttemptId, AdmissionPurpose=begin.AdmissionPurpose, TransferId=begin.TransferId, RetirementId=begin.RetirementId, FinalEventSequence=0 });
        Assert.True(ZoneNormalClosePacketValidation.IsValid(ready));
        AssertLayout<ZoneNormalCloseBegin2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "RetirementId");
        AssertLayout<ZoneNormalCloseReady2Packet>("ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "RetirementId", "FinalEventSequence");
        received.RetirementId = received.RetirementId.ToUpperInvariant(); Assert.False(ZoneNormalClosePacketValidation.IsValid(received));
        ready.FinalEventSequence = -1; Assert.False(ZoneNormalClosePacketValidation.IsValid(ready));
    }

    [Fact]
    public void C2AdmissionPurpose_RejectsEmptyUnknownCaseAndInvalidTransferIdentity()
    {
        ZoneAdmissionCommitted2Packet packet = Committed();
        Assert.True(ZoneEventTransportPacketValidation.IsValid(packet));
        packet.AdmissionPurpose = string.Empty; Assert.False(ZoneEventTransportPacketValidation.IsValid(packet));
        packet.AdmissionPurpose = "initial"; Assert.False(ZoneEventTransportPacketValidation.IsValid(packet));
        packet.AdmissionPurpose = "Unknown"; Assert.False(ZoneEventTransportPacketValidation.IsValid(packet));
        packet.AdmissionPurpose = "Initial"; packet.TransferId = Id(6); Assert.False(ZoneEventTransportPacketValidation.IsValid(packet));
        packet.AdmissionPurpose = "Transfer"; packet.TransferId = string.Empty; Assert.False(ZoneEventTransportPacketValidation.IsValid(packet));
        packet.TransferId = "00000000-0000-0000-0000-0000000000AB"; Assert.False(ZoneEventTransportPacketValidation.IsValid(packet));
        packet.TransferId = "00000000-0000-0000-0000-0000000000ab"; Assert.True(ZoneEventTransportPacketValidation.IsValid(packet));
    }

    [Fact]
    public void C2ZoneId_AcceptsZoneManagerNFormButKeepsOtherIdsCanonicalD()
    {
        // ZoneManagerServer が発番する zone id は "N" 形式なので、実 ZoneManager 経由の admission tuple を通す。
        ZoneAdmissionCommitted2Packet packet = Committed();
        packet.ZoneId = "000000000000000000000000000000ab"; Assert.True(ZoneEventTransportPacketValidation.IsValid(packet));
        packet.ZoneId = "000000000000000000000000000000AB"; Assert.False(ZoneEventTransportPacketValidation.IsValid(packet));
        packet.ZoneId = "00000000000000000000000000000000"; Assert.False(ZoneEventTransportPacketValidation.IsValid(packet));
        packet = Committed();
        packet.PlacementId = "000000000000000000000000000000ab"; Assert.False(ZoneEventTransportPacketValidation.IsValid(packet));
        packet = Committed();
        packet.AdmissionAttemptId = "000000000000000000000000000000ab"; Assert.False(ZoneEventTransportPacketValidation.IsValid(packet));
    }

    [Fact]
    public void E2aEventRequest_EnforcesRawBoundsCanonicalPayloadAndSerializedCap()
    {
        ZoneProgressEventRequest2Packet request = Request([0x5a]);
        Assert.True(ZoneEventTransportPacketValidation.IsValid(request));
        Assert.True(ZoneEventTransportPacketValidation.HasValidSavedBytesLength(request.SavedBytes));
        request.SavedBytes = new byte[ZoneEventTransportPacketValidation.MaxSavedBytes];
        Assert.True(ZoneEventTransportPacketValidation.IsValid(request));
        request.SavedBytes = new byte[ZoneEventTransportPacketValidation.MaxSavedBytes + 1];
        Assert.False(ZoneEventTransportPacketValidation.IsValid(request));
        request.SavedBytes = [];
        Assert.False(ZoneEventTransportPacketValidation.IsValid(request));

        byte[] valid = EventBytes();
        Assert.True(ZoneProgressEventDecoder.TryDecode(valid, out _));
        Assert.False(ZoneProgressEventDecoder.TryDecode([.. valid, 0], out _));
        Assert.False(ZoneProgressEventDecoder.TryDecode(valid[..^1], out _));
        AssertLayout<ZoneProgressEventRequest2Packet>("ProtocolVersion", "AttemptId", "HolderId", "RequestId", "ZoneId", "RuntimeGeneration", "UserId", "SessionEpoch", "PlacementId", "Mode", "FencingToken", "ExpiresUnixMilliseconds", "SavedBytes");
    }

    [Fact]
    public void E2aTerminal_UsesExistingKindSpecificOutcomesAndRequiresRecordedForAcknowledgement()
    {
        ZoneProgressEventTerminal2Packet terminal = Terminal();
        ZoneProgressEventTerminal2Packet received = RoundTrip(terminal);
        Assert.True(ZoneEventTransportPacketValidation.IsValid(received));
        Assert.False(ZoneEventTransportPacketValidation.IsAcknowledgable(received));
        received.Recorded = true;
        Assert.True(ZoneEventTransportPacketValidation.IsAcknowledgable(received));
        received.Outcome = "NoChange";
        Assert.False(ZoneEventTransportPacketValidation.IsValid(received));
        received.EventKind = "ZoneVisited";
        Assert.True(ZoneEventTransportPacketValidation.IsValid(received));
        AssertLayout<ZoneProgressEventTerminal2Packet>("ProtocolVersion", "AttemptId", "RuntimeGeneration", "FencingToken", "PlacementId", "EventId", "EventSequence", "EventKind", "SavedBytesSha256", "Recorded", "Outcome");
    }

    private static void AssertCommandMetadata<T>(T packet) where T : class, new()
    {
        T received = RoundTrip(packet);
        Assert.Equal(2, Read<int>(received, nameof(InventoryUseRequestPacket.ProtocolVersion)));
        Assert.Equal(Boundary, Read<long>(received, nameof(InventoryUseRequestPacket.CommandEpoch)));
        Assert.Equal(Boundary + 1, Read<long>(received, nameof(InventoryUseRequestPacket.Sequence)));
        Assert.Equal(Boundary + 2, Read<long>(received, nameof(InventoryUseRequestPacket.ExpectedProgressRevision)));
    }

    private static TValue Read<TValue>(object packet, string propertyName)
        => Assert.IsType<TValue>(packet.GetType().GetProperty(propertyName)!.GetValue(packet));

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        T? received = null;
        processor.SubscribeReusable<T>(value => received = value);
        processor.ReadAllPackets(reader);
        return Assert.IsType<T>(received);
    }

    private static ZoneAdmissionCommitted2Packet Committed() => new() { SessionId = "session", UserId = "alice", AuthSessionId = Id(1), SessionEpoch = Boundary, ConsumerEpoch = Boundary + 1, ConsumerClaimId = Id(2), GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = Boundary + 2, PlacementId = Id(3), ZoneId = Id(4), ZoneName = "forest", ZoneGeneration = Boundary + 3, AdmissionAttemptId = Id(5), AdmissionPurpose = "Initial", TransferId = string.Empty };
    private static ZoneProgressEventRequest2Packet Request(byte[] bytes) => new() { AttemptId = Id(6), HolderId = Id(7).Replace("-", string.Empty), RequestId = Id(8).Replace("-", string.Empty), ZoneId = "zone-a", RuntimeGeneration = Boundary, UserId = "alice", SessionEpoch = Boundary + 1, PlacementId = Id(9), Mode = "Active", FencingToken = Boundary + 2, ExpiresUnixMilliseconds = Boundary + 3, SavedBytes = bytes };
    private static ZoneProgressEventTerminal2Packet Terminal() => new() { AttemptId = Id(6), RuntimeGeneration = Boundary, FencingToken = Boundary + 2, PlacementId = Id(9), EventId = Id(10), EventSequence = Boundary + 4, EventKind = "EnemyKilled", SavedBytesSha256 = new string('a', 64), Recorded = false, Outcome = "Ok" };
    private static byte[] EventBytes() => Convert.FromHexString("5A5045560100000002010000002431313131313131312D313131312D313131312D313131312D31313131313131313131313100000005616C69636500000000000000050000002432323232323232322D323232322D323232322D323232322D3232323232323232323232320000000000000007000000067A6F6E652D610000000000000004776F6C66");
    private static string Id(int value) => "00000000-0000-0000-0000-" + value.ToString("D12", System.Globalization.CultureInfo.InvariantCulture);
    private static void AssertLayout<T>(params string[] expected) => Assert.Equal(expected, typeof(T).GetProperties().Select(property => property.Name).ToArray());
}
