using System;
using System.Linq;
using LiteNetLib.Utils;
using NetworkPackets.Entity;
using NetworkPackets.Movement;
using NUnit.Framework;
using Google.Protobuf;
using Zone.ZoneManager.V1;

/// <summary>
/// パケット定義のフィールド追加や順序変更による往復変換の退行を検出するテスト。
/// </summary>
[TestFixture]
public class PacketRoundTripTests
{
    [Test]
    public void ZoneRegistrationVersions_PreservePublishedLayoutsAndV4RoundTripsCoordinateFrame()
    {
        AssertLayout(typeof(ZoneRegisterPacket), "ServerSecret", "ZoneName", "ZoneId", "ZoneManagerId", "BootLifecycleId", "IsAdventureMode");
        AssertLayout(typeof(ZoneRegister2Packet), "ProtocolVersion", "ServerSecret", "ZoneName", "ZoneId", "ZoneManagerId", "ZoneGeneration");
        AssertLayout(typeof(ZoneRegister3Packet), "ProtocolVersion", "ServerSecret", "ZoneName", "ZoneId", "ZoneManagerId", "ZoneGeneration", "BootLifecycleId", "IsAdventureMode");
        AssertLayout(typeof(ZoneRegister4Packet), "ProtocolVersion", "ServerSecret", "ZoneName", "ZoneId", "ZoneManagerId", "ZoneGeneration", "BootLifecycleId", "IsAdventureMode", "CoordinateProtocolVersion", "OriginX", "OriginY", "OriginZ");

        var sent = new ZoneRegister4Packet
        {
            ServerSecret = "secret", ZoneName = "forest", ZoneId = 7, ZoneManagerId = Id(1),
            ZoneGeneration = 9, BootLifecycleId = Id(2), IsAdventureMode = true,
            CoordinateProtocolVersion = 1, OriginX = 100.5d, OriginY = -20.25d, OriginZ = 300.75d,
        };
        ZoneRegister4Packet received = RoundTrip(sent);
        Assert.That(received.ProtocolVersion, Is.EqualTo(4));
        Assert.That((received.ServerSecret, received.ZoneName, received.ZoneId, received.ZoneManagerId, received.ZoneGeneration,
            received.BootLifecycleId, received.IsAdventureMode, received.CoordinateProtocolVersion,
            received.OriginX, received.OriginY, received.OriginZ),
            Is.EqualTo((sent.ServerSecret, sent.ZoneName, sent.ZoneId, sent.ZoneManagerId, sent.ZoneGeneration,
                sent.BootLifecycleId, sent.IsAdventureMode, sent.CoordinateProtocolVersion,
                sent.OriginX, sent.OriginY, sent.OriginZ)));
    }

    [Test]
    public void GatherPermitPackets_RoundTripExactFrozenTupleAndDeclaredOrder()
    {
        ZoneGatherPermitRequest2Packet request = new ZoneGatherPermitRequest2Packet
        {
            SessionId = "session", UserId = "alice", AuthSessionId = Id(1), SessionEpoch = 2, ConsumerEpoch = 3, ConsumerClaimId = Id(4), GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 5,
            PlacementId = Id(6), ZoneId = Id(7), ZoneName = "forest", ZoneGeneration = 8, AdmissionAttemptId = Id(9), AdmissionPurpose = "Initial", TransferId = string.Empty,
            PermitId = Id(10), CommandEpoch = 11, Sequence = 12, Operation = "Gather", CommandInputHash = new string('A', 64), FrozenRequestByteCount = 32768
        };
        ZoneGatherPermitRequest2Packet received = RoundTrip(request);
        Assert.That(ZoneGatherPermitPacketValidation.IsValid(received), Is.True);
        Assert.That((received.PermitId, received.CommandEpoch, received.Sequence, received.Operation, received.CommandInputHash, received.FrozenRequestByteCount), Is.EqualTo((request.PermitId, request.CommandEpoch, request.Sequence, request.Operation, request.CommandInputHash, request.FrozenRequestByteCount)));
        string[] layout = { "ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "PermitId", "CommandEpoch", "Sequence", "Operation", "CommandInputHash", "FrozenRequestByteCount" };
        Assert.That(typeof(ZoneGatherPermitRequest2Packet).GetProperties().Select(property => property.Name).ToArray(), Is.EqualTo(layout.Concat(new[] { "NodeId", "TransferGeneration" }).ToArray()));
        Assert.That(typeof(ZoneGatherPermitGrant2Packet).GetProperties().Select(property => property.Name).ToArray(), Is.EqualTo(layout));
        Assert.That(typeof(ZoneGatherPermitRelease2Packet).GetProperties().Select(property => property.Name).ToArray(), Is.EqualTo(layout));
        Assert.That(typeof(ZoneGatherPermitReleaseReceipt2Packet).GetProperties().Select(property => property.Name).ToArray(), Is.EqualTo(layout));
        received.CommandInputHash = new string('a', 64); Assert.That(ZoneGatherPermitPacketValidation.IsValid(received), Is.False);
        received.CommandInputHash = new string('A', 64); received.FrozenRequestByteCount = 0; Assert.That(ZoneGatherPermitPacketValidation.IsValid(received), Is.False);
        received.FrozenRequestByteCount = 1; received.Sequence = long.MaxValue; Assert.That(ZoneGatherPermitPacketValidation.IsValid(received), Is.False);
    }

    [Test]
    public void GatherRecoveryClaim_AcceptsTheExistingCanonicalGatewayTextBoundary()
    {
        ZoneGatherPermitRecoveryClaim2 claim = new ZoneGatherPermitRecoveryClaim2
        {
            SessionId = "session", UserId = "alice", AuthSessionId = Id(1), SessionEpoch = 2, ConsumerEpoch = 3,
            ConsumerClaimId = Id(4), GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 5,
            PlacementId = Id(6), ZoneId = Id(7), ZoneName = "forest", ZoneGeneration = 8,
            AdmissionAttemptId = Id(9), AdmissionPurpose = "Initial", TransferId = string.Empty,
            PermitId = Id(10), CommandEpoch = 11, Sequence = 12, Operation = "Gather",
            CommandInputHash = new string('A', 64), FrozenRequestByteCount = 1,
            LeaseHolderId = Id(11).Replace("-", string.Empty), LeaseRequestId = Id(12).Replace("-", string.Empty),
            LeaseMode = "Active", LeaseRuntimeGeneration = 8, LeaseFencingToken = 14,
            LeaseExpiresUnixMilliseconds = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
            CurrentConsumerEpoch = 15, CurrentConsumerClaimId = Id(16),
            CurrentGatewayInstanceId = new string('\u754c', 128), CurrentRoutingOwnerFencingToken = 17,
        };

        ZoneGatherPermitRecoveryClaim2 received = RoundTrip(claim);
        Assert.That(ZoneGatherPermitRecoveryPacketValidation.IsValid(received), Is.True);

        received.CurrentGatewayInstanceId = new string('x', 129);
        Assert.That(ZoneGatherPermitRecoveryPacketValidation.IsValid(received), Is.False);
        received.CurrentGatewayInstanceId = "\ud800";
        Assert.That(ZoneGatherPermitRecoveryPacketValidation.IsValid(received), Is.False);
        received.CurrentGatewayInstanceId = "gateway";
        received.LeaseRuntimeGeneration = received.ZoneGeneration + 1;
        Assert.That(ZoneGatherPermitRecoveryPacketValidation.IsValid(received), Is.False);
        received.LeaseRuntimeGeneration = received.ZoneGeneration;
        received.LeaseExpiresUnixMilliseconds = long.MaxValue;
        Assert.DoesNotThrow(() => Assert.That(ZoneGatherPermitRecoveryPacketValidation.IsValid(received), Is.False));
    }

    [Test]
    public void NormalClosePackets_RoundTripFullC2AndRequireCanonicalRetirementAndNonnegativeFinalSequence()
    {
        ZoneAdmissionCommitted2Packet c = Committed();
        ZoneNormalCloseBegin2Packet begin = new ZoneNormalCloseBegin2Packet { SessionId=c.SessionId, UserId=c.UserId, AuthSessionId=c.AuthSessionId, SessionEpoch=c.SessionEpoch, ConsumerEpoch=c.ConsumerEpoch, ConsumerClaimId=c.ConsumerClaimId, GatewayInstanceId=c.GatewayInstanceId, RoutingOwnerFencingToken=c.RoutingOwnerFencingToken, PlacementId=c.PlacementId, ZoneId=c.ZoneId, ZoneName=c.ZoneName, ZoneGeneration=c.ZoneGeneration, AdmissionAttemptId=c.AdmissionAttemptId, AdmissionPurpose=c.AdmissionPurpose, TransferId=c.TransferId, RetirementId="00000000-0000-0000-0000-0000000000ab" };
        ZoneNormalCloseBegin2Packet received = RoundTrip(begin); Assert.That(ZoneNormalClosePacketValidation.IsValid(received), Is.True);
        ZoneNormalCloseReady2Packet ready = RoundTrip(new ZoneNormalCloseReady2Packet { ProtocolVersion=begin.ProtocolVersion, SessionId=begin.SessionId, UserId=begin.UserId, AuthSessionId=begin.AuthSessionId, SessionEpoch=begin.SessionEpoch, ConsumerEpoch=begin.ConsumerEpoch, ConsumerClaimId=begin.ConsumerClaimId, GatewayInstanceId=begin.GatewayInstanceId, RoutingOwnerFencingToken=begin.RoutingOwnerFencingToken, PlacementId=begin.PlacementId, ZoneId=begin.ZoneId, ZoneName=begin.ZoneName, ZoneGeneration=begin.ZoneGeneration, AdmissionAttemptId=begin.AdmissionAttemptId, AdmissionPurpose=begin.AdmissionPurpose, TransferId=begin.TransferId, RetirementId=begin.RetirementId, FinalEventSequence=0 });
        Assert.That(ZoneNormalClosePacketValidation.IsValid(ready), Is.True);
        AssertLayout(typeof(ZoneNormalCloseBegin2Packet), "ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "RetirementId");
        AssertLayout(typeof(ZoneNormalCloseReady2Packet), "ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId", "RetirementId", "FinalEventSequence");
        received.RetirementId = received.RetirementId.ToUpperInvariant(); Assert.That(ZoneNormalClosePacketValidation.IsValid(received), Is.False);
        ready.FinalEventSequence = -1; Assert.That(ZoneNormalClosePacketValidation.IsValid(ready), Is.False);
    }

    [Test]
    public void NormalRetirementAppliedPackets_RoundTripExactFullC2AndMirrorLayout()
    {
        ZoneAdmissionCommitted2Packet c=Committed();
        var applied=new ZoneNormalRetirementApplied2Packet
        {
            ProtocolVersion=c.ProtocolVersion,SessionId=c.SessionId,UserId=c.UserId,AuthSessionId=c.AuthSessionId,
            SessionEpoch=c.SessionEpoch,ConsumerEpoch=c.ConsumerEpoch,ConsumerClaimId=c.ConsumerClaimId,
            GatewayInstanceId=c.GatewayInstanceId,RoutingOwnerFencingToken=c.RoutingOwnerFencingToken,
            PlacementId=c.PlacementId,ZoneId=c.ZoneId,ZoneName=c.ZoneName,ZoneGeneration=c.ZoneGeneration,
            AdmissionAttemptId=c.AdmissionAttemptId,AdmissionPurpose=c.AdmissionPurpose,TransferId=c.TransferId,
            RetirementId=Id(20),RetirementReason="Close",FinalEventSequence=21,SourceRetireReceiptId=Id(22),AppliedId="aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
        };
        ZoneNormalRetirementApplied2Packet received=RoundTrip(applied);
        Assert.That(ZoneSourceRetirePacketValidation.IsValid(received),Is.True);
        var receipt=new ZoneNormalRetirementAppliedReceipt2Packet
        {
            ProtocolVersion=received.ProtocolVersion,SessionId=received.SessionId,UserId=received.UserId,AuthSessionId=received.AuthSessionId,
            SessionEpoch=received.SessionEpoch,ConsumerEpoch=received.ConsumerEpoch,ConsumerClaimId=received.ConsumerClaimId,
            GatewayInstanceId=received.GatewayInstanceId,RoutingOwnerFencingToken=received.RoutingOwnerFencingToken,
            PlacementId=received.PlacementId,ZoneId=received.ZoneId,ZoneName=received.ZoneName,ZoneGeneration=received.ZoneGeneration,
            AdmissionAttemptId=received.AdmissionAttemptId,AdmissionPurpose=received.AdmissionPurpose,TransferId=received.TransferId,
            RetirementId=received.RetirementId,RetirementReason=received.RetirementReason,FinalEventSequence=received.FinalEventSequence,
            SourceRetireReceiptId=received.SourceRetireReceiptId,AppliedId=received.AppliedId,
        };
        ZoneNormalRetirementAppliedReceipt2Packet receivedReceipt=RoundTrip(receipt);
        Assert.That(ZoneSourceRetirePacketValidation.IsValid(receivedReceipt),Is.True);
        string[] layout={"ProtocolVersion","SessionId","UserId","AuthSessionId","SessionEpoch","ConsumerEpoch","ConsumerClaimId","GatewayInstanceId","RoutingOwnerFencingToken","PlacementId","ZoneId","ZoneName","ZoneGeneration","AdmissionAttemptId","AdmissionPurpose","TransferId","RetirementId","RetirementReason","FinalEventSequence","SourceRetireReceiptId","AppliedId"};
        Assert.That(typeof(ZoneNormalRetirementApplied2Packet).GetProperties().Select(property=>property.Name).ToArray(),Is.EqualTo(layout));
        Assert.That(typeof(ZoneNormalRetirementAppliedReceipt2Packet).GetProperties().Select(property=>property.Name).ToArray(),Is.EqualTo(layout));
        receivedReceipt.AppliedId="AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA";
        Assert.That(ZoneSourceRetirePacketValidation.IsValid(receivedReceipt),Is.False);
    }

    [Test]
    public void ZoneManagerHeartbeat_RoundTripsGenerationAndMonotonicSnapshot()
    {
        var request = new UpdateStatusRequest
        {
            PlayerCount = 3,
            ZoneGeneration = 42,
            SnapshotSequence = 7,
        };
        request.ActiveSessionIds.Add(new[] { "session-a", "session-b", "session-c" });

        UpdateStatusRequest received = UpdateStatusRequest.Parser.ParseFrom(request.ToByteArray());

        Assert.AreEqual(42, received.ZoneGeneration);
        Assert.AreEqual(7, received.SnapshotSequence);
        Assert.AreEqual(3, received.PlayerCount);
        CollectionAssert.AreEqual(request.ActiveSessionIds, received.ActiveSessionIds);
    }

    [Test]
    public void SessionHelloPacket_RoundTrips_InitialZoneName()
    {
        var packet = new SessionHelloPacket
        {
            AuthToken = "token",
            UserId = "player",
            InitialZoneId = 1,
            InitialZoneName = "HauntedVillage",
        };

        SessionHelloPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.AuthToken, received.AuthToken);
        Assert.AreEqual(packet.UserId, received.UserId);
        Assert.AreEqual(packet.InitialZoneId, received.InitialZoneId);
        Assert.AreEqual(packet.InitialZoneName, received.InitialZoneName);
    }

    /// <summary>
    /// 入力方向とジャンプ状態が LiteNetLib の書き込み・読み戻しで欠落しないことを確認します。
    /// </summary>
    [Test]
    public void MoveInputPacket_RoundTrips_AllFields()
    {
        var packet = new MoveInputPacket
        {
            EntityId  = 42,
            InputX    = 0.25f,
            InputY    = -0.75f,
            IsJumping = true,
            IsSprinting = true,
        };

        MoveInputPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EntityId, received.EntityId);
        Assert.AreEqual(packet.InputX, received.InputX, 0.0001f);
        Assert.AreEqual(packet.InputY, received.InputY, 0.0001f);
        Assert.AreEqual(packet.IsJumping, received.IsJumping);
        Assert.AreEqual(packet.IsSprinting, received.IsSprinting);
    }

    /// <summary>
    /// 座標と速度の各軸が LiteNetLib の往復変換で許容誤差内に保たれることを確認します。
    /// </summary>
    [Test]
    public void MoveUpdatePacket_RoundTrips_AllFields()
    {
        var packet = new MoveUpdatePacket
        {
            EntityId  = 43,
            SnapshotSequence = uint.MaxValue,
            PositionX = 1.5f,
            PositionY = 2.5f,
            PositionZ = -3.5f,
            velocityX = 0.1f,
            velocityY = -0.2f,
            velocityZ = 0.3f
        };

        MoveUpdatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EntityId, received.EntityId);
        Assert.AreEqual(packet.SnapshotSequence, received.SnapshotSequence);
        Assert.AreEqual(packet.PositionX, received.PositionX, 0.0001f);
        Assert.AreEqual(packet.PositionY, received.PositionY, 0.0001f);
        Assert.AreEqual(packet.PositionZ, received.PositionZ, 0.0001f);
        Assert.AreEqual(packet.velocityX, received.velocityX, 0.0001f);
        Assert.AreEqual(packet.velocityY, received.velocityY, 0.0001f);
        Assert.AreEqual(packet.velocityZ, received.velocityZ, 0.0001f);
    }

    [TestCase(11u, 10u, true)]
    [TestCase(10u, 10u, false)]
    [TestCase(9u, 10u, false)]
    [TestCase(0u, uint.MaxValue, true)]
    [TestCase(uint.MaxValue, 0u, false)]
    [TestCase(0x80000000u, 0u, false)]
    public void MovementSnapshotSequence_UsesWrapAwareHalfRangeComparison(
        uint candidate,
        uint latest,
        bool expected)
    {
        Assert.AreEqual(expected, ClientMovementSystem.IsNewerSnapshotSequence(candidate, latest));
    }

    [Test]
    public void MovementSnapshotSequenceState_AllowsANewEntityToReuseADespawnedId()
    {
        var state = new MovementSnapshotSequenceState();

        Assert.IsTrue(state.TryAccept(43, 100u));
        Assert.IsFalse(state.TryAccept(43, 1u));

        state.Remove(43);

        Assert.IsTrue(state.TryAccept(43, 1u));
    }

    [Test]
    public void TargetedMovementSnapshotPacket_RoundTrips_AllFields()
    {
        var packet = new TargetedMovementSnapshotPacket
        {
            SessionId = "session",
            TransferSequence = 7,
            Payload = new byte[] { 1, 2, 3 },
        };

        TargetedMovementSnapshotPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.SessionId, received.SessionId);
        Assert.AreEqual(packet.TransferSequence, received.TransferSequence);
        CollectionAssert.AreEqual(packet.Payload, received.Payload);
    }

    [Test]
    public void EntityGhostPackets_RoundTrip_StreamIdentityAndSequence()
    {
        var update = new EntityGhostUpdatePacket
        {
            SourceZoneId = 2,
            SourceZoneManagerId = "manager-a",
            SourceZoneGeneration = 3,
            StreamGeneration = 4,
            StreamSequence = 5,
            EntityId = 42,
            SnapshotSequence = 6,
            SessionId = "session",
            EntityType = "Entity/Player",
            X = 1,
            Y = 2,
            Z = 3,
            VelocityX = 4,
            VelocityY = 5,
            VelocityZ = 6,
        };
        EntityGhostUpdatePacket receivedUpdate = RoundTrip(update);

        Assert.AreEqual(update.SourceZoneManagerId, receivedUpdate.SourceZoneManagerId);
        Assert.AreEqual(update.SourceZoneGeneration, receivedUpdate.SourceZoneGeneration);
        Assert.AreEqual(update.StreamGeneration, receivedUpdate.StreamGeneration);
        Assert.AreEqual(update.StreamSequence, receivedUpdate.StreamSequence);
        Assert.AreEqual(update.SnapshotSequence, receivedUpdate.SnapshotSequence);

        var remove = new EntityGhostRemovePacket
        {
            SourceZoneId = 2,
            SourceZoneManagerId = "manager-a",
            SourceZoneGeneration = 3,
            StreamGeneration = 4,
            StreamSequence = 7,
            EntityId = 42,
        };
        EntityGhostRemovePacket receivedRemove = RoundTrip(remove);

        Assert.AreEqual(remove.SourceZoneId, receivedRemove.SourceZoneId);
        Assert.AreEqual(remove.SourceZoneManagerId, receivedRemove.SourceZoneManagerId);
        Assert.AreEqual(remove.SourceZoneGeneration, receivedRemove.SourceZoneGeneration);
        Assert.AreEqual(remove.StreamGeneration, receivedRemove.StreamGeneration);
        Assert.AreEqual(remove.StreamSequence, receivedRemove.StreamSequence);
        Assert.AreEqual(remove.EntityId, receivedRemove.EntityId);
    }

    /// <summary>
    /// エンティティ種別、初期座標、所有フラグがスポーン通知の往復変換で保持されることを確認します。
    /// </summary>
    [Test]
    public void SpawnEntityPacket_RoundTrips_AllFields()
    {
        var packet = new SpawnEntityPacket
        {
            EntityId   = 44,
            EntityType = "Player",
            X          = 10.25f,
            Y          = -2.5f,
            Z          = 3.75f,
            IsOwner    = true
        };

        SpawnEntityPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EntityId, received.EntityId);
        Assert.AreEqual(packet.EntityType, received.EntityType);
        Assert.AreEqual(packet.X, received.X, 0.0001f);
        Assert.AreEqual(packet.Y, received.Y, 0.0001f);
        Assert.AreEqual(packet.Z, received.Z, 0.0001f);
        Assert.AreEqual(packet.IsOwner, received.IsOwner);
    }

    /// <summary>
    /// 破棄対象 ID がデスポーン通知のシリアライズ前後で変化しないことを確認します。
    /// </summary>
    [Test]
    public void DespawnEntityPacket_RoundTrips_AllFields()
    {
        var packet = new DespawnEntityPacket { EntityId = 45 };

        DespawnEntityPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EntityId, received.EntityId);
    }

    [Test]
    public void PlayerInterestSettingsPacket_RoundTrips_AllFields()
    {
        var packet = new PlayerInterestSettingsPacket
        {
            EntityId = 46,
            VisibilityDistance = 250f,
            MaxOtherPlayers = 24,
        };

        PlayerInterestSettingsPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EntityId, received.EntityId);
        Assert.AreEqual(packet.VisibilityDistance, received.VisibilityDistance, 0.0001f);
        Assert.AreEqual(packet.MaxOtherPlayers, received.MaxOtherPlayers);
    }

    [Test]
    public void NpcTransferPacket_RoundTrips_AllFields()
    {
        var packet = new NpcTransferPacket
        {
            TargetZoneName = "Zone_East",
            EntityType = "Entity/Arrow",
            SpawnX = 12.5f,
            SpawnY = -1.25f,
            SpawnZ = 4.75f,
            VelocityX = 0.5f,
            VelocityY = -0.75f,
            VelocityZ = 15f,
            RemainingLifetimeSec = 1.5f,
        };

        NpcTransferPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.TargetZoneName, received.TargetZoneName);
        Assert.AreEqual(packet.EntityType, received.EntityType);
        Assert.AreEqual(packet.SpawnX, received.SpawnX, 0.0001f);
        Assert.AreEqual(packet.SpawnY, received.SpawnY, 0.0001f);
        Assert.AreEqual(packet.SpawnZ, received.SpawnZ, 0.0001f);
        Assert.AreEqual(packet.VelocityX, received.VelocityX, 0.0001f);
        Assert.AreEqual(packet.VelocityY, received.VelocityY, 0.0001f);
        Assert.AreEqual(packet.VelocityZ, received.VelocityZ, 0.0001f);
        Assert.AreEqual(packet.RemainingLifetimeSec, received.RemainingLifetimeSec, 0.0001f);
    }

    [Test]
    public void E2aCommittedPackets_RoundTripExactVitalFreeC2TupleAndMirrorLayout()
    {
        ZoneAdmissionCommitted2Packet committed = Committed();
        ZoneAdmissionCommitted2Packet received = RoundTrip(committed);
        Assert.IsTrue(ZoneEventTransportPacketValidation.IsValid(received));
        Assert.AreEqual(committed.SessionId, received.SessionId); Assert.AreEqual(committed.UserId, received.UserId);
        Assert.AreEqual(committed.AuthSessionId, received.AuthSessionId); Assert.AreEqual(committed.SessionEpoch, received.SessionEpoch);
        Assert.AreEqual(committed.ConsumerEpoch, received.ConsumerEpoch); Assert.AreEqual(committed.ConsumerClaimId, received.ConsumerClaimId);
        Assert.AreEqual(committed.GatewayInstanceId, received.GatewayInstanceId); Assert.AreEqual(committed.RoutingOwnerFencingToken, received.RoutingOwnerFencingToken);
        Assert.AreEqual(committed.PlacementId, received.PlacementId); Assert.AreEqual(committed.ZoneId, received.ZoneId);
        Assert.AreEqual(committed.ZoneName, received.ZoneName); Assert.AreEqual(committed.ZoneGeneration, received.ZoneGeneration); Assert.AreEqual(committed.AdmissionAttemptId, received.AdmissionAttemptId); Assert.AreEqual(committed.AdmissionPurpose, received.AdmissionPurpose); Assert.AreEqual(committed.TransferId, received.TransferId);
        ZoneAdmissionCommittedReceipt2Packet receipt = RoundTrip(new ZoneAdmissionCommittedReceipt2Packet { SessionId = committed.SessionId, UserId = committed.UserId, AuthSessionId = committed.AuthSessionId, SessionEpoch = committed.SessionEpoch, ConsumerEpoch = committed.ConsumerEpoch, ConsumerClaimId = committed.ConsumerClaimId, GatewayInstanceId = committed.GatewayInstanceId, RoutingOwnerFencingToken = committed.RoutingOwnerFencingToken, PlacementId = committed.PlacementId, ZoneId = committed.ZoneId, ZoneName = committed.ZoneName, ZoneGeneration = committed.ZoneGeneration, AdmissionAttemptId = committed.AdmissionAttemptId, AdmissionPurpose = committed.AdmissionPurpose, TransferId = committed.TransferId });
        Assert.IsTrue(ZoneEventTransportPacketValidation.IsValid(receipt));
        Assert.AreEqual(committed.ProtocolVersion, receipt.ProtocolVersion);
        Assert.AreEqual(committed.SessionId, receipt.SessionId); Assert.AreEqual(committed.UserId, receipt.UserId);
        Assert.AreEqual(committed.AuthSessionId, receipt.AuthSessionId); Assert.AreEqual(committed.SessionEpoch, receipt.SessionEpoch);
        Assert.AreEqual(committed.ConsumerEpoch, receipt.ConsumerEpoch); Assert.AreEqual(committed.ConsumerClaimId, receipt.ConsumerClaimId);
        Assert.AreEqual(committed.GatewayInstanceId, receipt.GatewayInstanceId); Assert.AreEqual(committed.RoutingOwnerFencingToken, receipt.RoutingOwnerFencingToken);
        Assert.AreEqual(committed.PlacementId, receipt.PlacementId); Assert.AreEqual(committed.ZoneId, receipt.ZoneId);
        Assert.AreEqual(committed.ZoneName, receipt.ZoneName); Assert.AreEqual(committed.ZoneGeneration, receipt.ZoneGeneration); Assert.AreEqual(committed.AdmissionAttemptId, receipt.AdmissionAttemptId); Assert.AreEqual(committed.AdmissionPurpose, receipt.AdmissionPurpose); Assert.AreEqual(committed.TransferId, receipt.TransferId);
        AssertLayout(typeof(ZoneAdmissionCommitted2Packet), "ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId");
        AssertLayout(typeof(ZoneAdmissionCommittedReceipt2Packet), "ProtocolVersion", "SessionId", "UserId", "AuthSessionId", "SessionEpoch", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken", "PlacementId", "ZoneId", "ZoneName", "ZoneGeneration", "AdmissionAttemptId", "AdmissionPurpose", "TransferId");
    }

    [Test]
    public void E2aEventRequest_EnforcesRawBoundsCanonicalPayloadAndMirroredLayout()
    {
        ZoneProgressEventRequest2Packet request = Request(new byte[] { 0x5a });
        Assert.IsTrue(ZoneEventTransportPacketValidation.IsValid(request)); Assert.IsTrue(ZoneEventTransportPacketValidation.HasValidSavedBytesLength(request.SavedBytes));
        request.SavedBytes = new byte[ZoneEventTransportPacketValidation.MaxSavedBytes];
        Assert.IsTrue(ZoneEventTransportPacketValidation.IsValid(request));
        request.SavedBytes = new byte[ZoneEventTransportPacketValidation.MaxSavedBytes + 1];
        Assert.IsFalse(ZoneEventTransportPacketValidation.IsValid(request));
        request.SavedBytes = new byte[0];
        Assert.IsFalse(ZoneEventTransportPacketValidation.IsValid(request));
        byte[] valid = EventBytes();
        Assert.IsTrue(IsCanonicalEventBytes(valid));
        Assert.IsFalse(IsCanonicalEventBytes(valid.Concat(new byte[] { 0 }).ToArray()));
        Assert.IsFalse(IsCanonicalEventBytes(valid.Take(valid.Length - 1).ToArray()));
        AssertLayout(typeof(ZoneProgressEventRequest2Packet), "ProtocolVersion", "AttemptId", "HolderId", "RequestId", "ZoneId", "RuntimeGeneration", "UserId", "SessionEpoch", "PlacementId", "Mode", "FencingToken", "ExpiresUnixMilliseconds", "SavedBytes");
    }

    [Test]
    public void E2aTerminal_UsesExistingKindSpecificOutcomesAndRecordedAcknowledgementRule()
    {
        ZoneProgressEventTerminal2Packet received = RoundTrip(Terminal());
        Assert.IsTrue(ZoneEventTransportPacketValidation.IsValid(received)); Assert.IsFalse(ZoneEventTransportPacketValidation.IsAcknowledgable(received));
        received.Recorded = true;
        Assert.IsTrue(ZoneEventTransportPacketValidation.IsAcknowledgable(received));
        received.Outcome = "NoChange";
        Assert.IsFalse(ZoneEventTransportPacketValidation.IsValid(received));
        received.EventKind = "ZoneVisited";
        Assert.IsTrue(ZoneEventTransportPacketValidation.IsValid(received));
        AssertLayout(typeof(ZoneProgressEventTerminal2Packet), "ProtocolVersion", "AttemptId", "RuntimeGeneration", "FencingToken", "PlacementId", "EventId", "EventSequence", "EventKind", "SavedBytesSha256", "Recorded", "Outcome");
    }

    /// <summary>
    /// 実運用と同じ NetPacketProcessor を介して 1 パケットを書き戻し、購読側が受け取った値を返します。
    /// </summary>
    /// <typeparam name="T">使用する型。</typeparam>
    /// <param name="packet">処理対象のパケット。</param>
    /// <returns>処理結果。</returns>
    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer    = new NetDataWriter();

        processor.Write(writer, packet);

        var reader   = new NetDataReader(writer.Data, 0, writer.Length);
        T   received = null;

        processor.SubscribeReusable<T>(h => { received = h; });
        processor.ReadAllPackets(reader);

        Assert.IsNotNull(received);
        return received;
    }

    private static ZoneAdmissionCommitted2Packet Committed()
    {
        return new ZoneAdmissionCommitted2Packet { SessionId = "session", UserId = "alice", AuthSessionId = Id(1), SessionEpoch = 2147483648L, ConsumerEpoch = 2147483649L, ConsumerClaimId = Id(2), GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 2147483650L, PlacementId = Id(3), ZoneId = Id(4), ZoneName = "forest", ZoneGeneration = 2147483651L, AdmissionAttemptId = Id(5), AdmissionPurpose = "Initial", TransferId = string.Empty };
    }
    private static ZoneProgressEventRequest2Packet Request(byte[] bytes)
    {
        return new ZoneProgressEventRequest2Packet { AttemptId = Id(6), HolderId = Id(7).Replace("-", string.Empty), RequestId = Id(8).Replace("-", string.Empty), ZoneId = "zone-a", RuntimeGeneration = 2147483648L, UserId = "alice", SessionEpoch = 2147483649L, PlacementId = Id(9), Mode = "Active", FencingToken = 2147483650L, ExpiresUnixMilliseconds = 2147483651L, SavedBytes = bytes };
    }
    private static ZoneProgressEventTerminal2Packet Terminal()
    {
        return new ZoneProgressEventTerminal2Packet { AttemptId = Id(6), RuntimeGeneration = 2147483648L, FencingToken = 2147483650L, PlacementId = Id(9), EventId = Id(10), EventSequence = 2147483652L, EventKind = "EnemyKilled", SavedBytesSha256 = new string('a', 64), Recorded = false, Outcome = "Ok" };
    }
    private static byte[] EventBytes()
    {
        return Hex("5A5045560100000002010000002431313131313131312D313131312D313131312D313131312D31313131313131313131313100000005616C69636500000000000000050000002432323232323232322D323232322D323232322D323232322D3232323232323232323232320000000000000007000000067A6F6E652D610000000000000004776F6C66");
    }
    private static byte[] Hex(string text) { byte[] bytes = new byte[text.Length / 2]; for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(text.Substring(i * 2, 2), 16); return bytes; }
    private static bool IsCanonicalEventBytes(byte[] bytes) { try { Seamless.ZoneProgress.ZoneProgressEventCodec.Decode(bytes); return true; } catch (Exception) { return false; } }
    private static string Id(int value) { return "00000000-0000-0000-0000-" + value.ToString("D12", System.Globalization.CultureInfo.InvariantCulture); }
    private static void AssertLayout(Type type, params string[] expected) { CollectionAssert.AreEqual(expected, type.GetProperties().Select(property => property.Name).ToArray()); }
}
