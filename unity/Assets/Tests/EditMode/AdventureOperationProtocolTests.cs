using LiteNetLib.Utils;
using NUnit.Framework;

[TestFixture]
public sealed class AdventureOperationProtocolTests
{
    [Test]
    public void InteractionRequest_RoundTrips_AllFencingFields()
    {
        var packet = new AdventureInteractionRequestPacket
        {
            NodeId = "village.craft",
            InteractionKind = 3,
            InteractionExecutionId = "0123456789abcdef0123456789abcdef",
            AdventureOperationPermit = "permit",
            OperationSequence = 7,
            SessionId = "session",
            ZoneInstanceId = "zone-instance",
            TransferGeneration = 2,
        };
        AdventureInteractionRequestPacket received = RoundTrip(packet);
        Assert.That(received.NodeId, Is.EqualTo(packet.NodeId));
        Assert.That(received.InteractionKind, Is.EqualTo(packet.InteractionKind));
        Assert.That(received.InteractionExecutionId, Is.EqualTo(packet.InteractionExecutionId));
        Assert.That(received.AdventureOperationPermit, Is.EqualTo(packet.AdventureOperationPermit));
        Assert.That(received.OperationSequence, Is.EqualTo(packet.OperationSequence));
        Assert.That(received.SessionId, Is.EqualTo(packet.SessionId));
        Assert.That(received.ZoneInstanceId, Is.EqualTo(packet.ZoneInstanceId));
        Assert.That(received.TransferGeneration, Is.EqualTo(packet.TransferGeneration));
    }

    [Test]
    public void ClientState_AllowsOnlyOneInFlightAndRetriesTheSameSequence()
    {
        var state = new AdventureOperationClientState();
        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "permit", AdventurePermitEpoch = 1,
            SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 0,
        });
        Assert.That(state.TryBegin("node", 1, "session", "zone", 0, out AdventureInteractionRequestPacket first), Is.True);
        Assert.That(state.TryBegin("node", 1, "session", "zone", 0, out _), Is.False);
        Assert.That(state.TryGetRetry(out AdventureInteractionRequestPacket retry), Is.True);
        Assert.That(retry, Is.SameAs(first));
        state.Complete(new AdventureOperationResultPacket { InteractionExecutionId = first.InteractionExecutionId, OperationSequence = first.OperationSequence, SequenceConsumed = true });
        Assert.That(state.TryBegin("", 4, "session", "zone", 0, out AdventureInteractionRequestPacket second), Is.True);
        Assert.That(second.OperationSequence, Is.EqualTo(first.OperationSequence + 1));
    }

    [Test]
    public void ClientState_HoldsSameInFlightAcrossRetryableResult_AndBuildsRefresh()
    {
        var state = new AdventureOperationClientState();
        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "permit", SessionId = "session", ZoneInstanceId = "zone",
            TransferGeneration = 2, ExpiresAtUnixMilliseconds = 1_000_000,
        });
        Assert.That(state.TryBegin("node", 1, "session", "zone", 2, out AdventureInteractionRequestPacket request), Is.True);
        state.Complete(new AdventureOperationResultPacket
        {
            InteractionExecutionId = request.InteractionExecutionId, OperationSequence = request.OperationSequence,
            Succeeded = false, ResultCode = "NotReady", SequenceConsumed = false, Retryable = true,
        });
        Assert.That(state.TryGetRetry(out AdventureInteractionRequestPacket retry), Is.True);
        Assert.That(retry.InteractionExecutionId, Is.EqualTo(request.InteractionExecutionId));
        Assert.That(state.ShouldRefresh(1_000_000 - 60_000), Is.False, "操作応答待ち中には refresh しない。");
        state.Complete(new AdventureOperationResultPacket
        {
            InteractionExecutionId = request.InteractionExecutionId, OperationSequence = request.OperationSequence,
            SequenceConsumed = true,
        });
        Assert.That(state.ShouldRefresh(1_000_000 - 60_000), Is.True);
        Assert.That(state.TryCreateRefreshRequest(out AdventureOperationPermitRefreshRequestPacket refresh), Is.True);
        Assert.That(refresh.AdventureOperationPermit, Is.EqualTo("permit"));
        Assert.That(refresh.SessionId, Is.EqualTo("session"));
    }

    [Test]
    public void ClientState_EquipmentUsesTheSameFencedSequenceAndUnblocksOnZoneRejection()
    {
        var state = new AdventureOperationClientState();
        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "permit", AdventurePermitEpoch = 3,
            SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 2,
        });

        Assert.That(state.TryBeginEquip(4, out EquipmentEquipRequestPacket equip), Is.True);
        Assert.That(equip.AdventureOperationPermit, Is.EqualTo("permit"));
        Assert.That(equip.OperationSequence, Is.EqualTo(1));
        Assert.That(equip.InteractionExecutionId, Is.Not.Empty);
        Assert.That(state.TryBeginUnequip(2, out _), Is.False);

        state.Complete(new AdventureOperationResultPacket
        {
            InteractionExecutionId = equip.InteractionExecutionId, OperationSequence = equip.OperationSequence,
            Succeeded = false, ResultCode = "OutOfRange", SequenceConsumed = true,
        });
        Assert.That(state.TryBeginUnequip(2, out EquipmentUnequipRequestPacket unequip), Is.True);
        Assert.That(unequip.OperationSequence, Is.EqualTo(2));
    }

    [Test]
    public void ClientState_EquipmentUiCanRetryOnlyTheSameInFlightSlot()
    {
        var state = new AdventureOperationClientState();
        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "permit", AdventurePermitEpoch = 3,
            SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 2,
        });

        Assert.That(state.CanBeginEquip("session", "zone", 2), Is.True);
        Assert.That(state.CanRetryEquip(4), Is.False);
        Assert.That(state.TryBeginEquip(4, out EquipmentEquipRequestPacket equip), Is.True);
        Assert.That(state.CanBeginEquip("session", "zone", 2), Is.False);
        Assert.That(state.CanRetryEquip(4), Is.True);
        Assert.That(state.CanRetryEquip(5), Is.False);

        state.Complete(new AdventureOperationResultPacket
        {
            InteractionExecutionId = equip.InteractionExecutionId, OperationSequence = equip.OperationSequence,
            Succeeded = false, ResultCode = "NotReady", SequenceConsumed = false,
        });
        Assert.That(state.CanRetryEquip(4), Is.True, "未消費の NotReady は同じ UI 操作だけ再送できる。");
    }

    [Test]
    public void ClientState_CraftTerminalThenEquipStartsTheNextSequence()
    {
        var state = new AdventureOperationClientState();
        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "permit", AdventurePermitEpoch = 3,
            SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 2,
        });

        Assert.That(state.TryBegin("trail_village_crafting_station", 2, "session", "zone", 2,
            out AdventureInteractionRequestPacket craft), Is.True);
        state.Complete(new AdventureOperationResultPacket
        {
            InteractionExecutionId = craft.InteractionExecutionId,
            OperationSequence = craft.OperationSequence,
            Succeeded = true,
            ResultCode = "Crafted",
            SequenceConsumed = true,
        });

        Assert.That(state.TryBeginEquip(4, out EquipmentEquipRequestPacket equip), Is.True);
        Assert.That(equip.OperationSequence, Is.EqualTo(craft.OperationSequence + 1));
        Assert.That(state.PermitEpoch, Is.EqualTo(3));
    }

    [Test]
    public void ClientState_NormalAdventureNormal_OnlyAdventureCreatesEquipmentOperation()
    {
        var state = new AdventureOperationClientState();

        state.ApplyPermit(new AdventureOperationPermitPacket { IsAdventureMode = false });
        Assert.That(state.IsAdventureMode, Is.False);
        Assert.That(state.TryBeginEquip(1, out _), Is.False);
        Assert.That(state.TryBeginEquip(2, out _), Is.False, "通常 Zone の複数装備は in-flight を生成しない。");
        Assert.That(state.HasInFlight, Is.False);

        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "adventure", AdventurePermitEpoch = 8,
            SessionId = "session", ZoneInstanceId = "trail", TransferGeneration = 5,
        });
        Assert.That(state.TryBeginEquip(3, out EquipmentEquipRequestPacket atomic), Is.True);
        Assert.That(atomic.OperationSequence, Is.EqualTo(1));
        Assert.That(state.HasInFlight, Is.True);

        state.ApplyPermit(new AdventureOperationPermitPacket { IsAdventureMode = false });
        Assert.That(state.IsAdventureMode, Is.False);
        Assert.That(state.HasInFlight, Is.False, "通常 Zone 転送は古い atomic operation を明示的に破棄する。");
        Assert.That(state.TryBeginUnequip(1, out _), Is.False);
    }

    [Test]
    public void AdventurePermit_RoundTrips_IsAdventureMode()
    {
        var packet = new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "permit", AdventurePermitEpoch = 3,
            SessionId = "session", ZoneId = 2, ZoneInstanceId = "zone", TransferGeneration = 4,
        };

        AdventureOperationPermitPacket received = RoundTrip(packet);
        Assert.That(received.IsAdventureMode, Is.True);
        Assert.That(received.AdventureOperationPermit, Is.EqualTo(packet.AdventureOperationPermit));
        Assert.That(received.TransferGeneration, Is.EqualTo(packet.TransferGeneration));
    }

    [Test]
    public void ClientState_SameBindingRefresh_PreservesNextSequenceAndInFlight()
    {
        var state = new AdventureOperationClientState();
        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "initial", AdventurePermitEpoch = 7, SessionId = "session",
            ZoneInstanceId = "zone-a", TransferGeneration = 3, ExpiresAtUnixMilliseconds = 10_000,
        });
        Assert.That(state.TryBegin("node", 1, "session", "zone-a", 3, out AdventureInteractionRequestPacket first), Is.True);
        state.Complete(new AdventureOperationResultPacket
        {
            InteractionExecutionId = first.InteractionExecutionId, OperationSequence = first.OperationSequence,
            SequenceConsumed = true,
        });

        Assert.That(state.TryBegin("node", 1, "session", "zone-a", 3, out AdventureInteractionRequestPacket second), Is.True);
        Assert.That(second.OperationSequence, Is.EqualTo(2));
        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "refreshed", AdventurePermitEpoch = 7, SessionId = "session",
            ZoneInstanceId = "zone-a", TransferGeneration = 3, ExpiresAtUnixMilliseconds = 20_000,
        });

        Assert.That(state.TryGetRetry(out AdventureInteractionRequestPacket retry), Is.True);
        Assert.That(retry.OperationSequence, Is.EqualTo(2));
        state.Complete(new AdventureOperationResultPacket
        {
            InteractionExecutionId = second.InteractionExecutionId, OperationSequence = second.OperationSequence,
            SequenceConsumed = true,
        });
        Assert.That(state.TryBegin("node", 1, "session", "zone-a", 3, out AdventureInteractionRequestPacket third), Is.True);
        Assert.That(third.OperationSequence, Is.EqualTo(3));
    }

    [Test]
    public void ClientState_NewSessionWithCoincidingEpoch_StartsANewOperationSeries()
    {
        // remote の permit epoch は Gateway プロセス内カウンタなので、別 Gateway へ再接続した session が
        // 偶然同じ epoch / zone instance / transfer generation を受け取り得る。binding は SessionId を含むため
        // 旧 session の sequence 列と in-flight を引き継がず、新しい操作列（sequence 1）から始める。
        var state = new AdventureOperationClientState();
        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "gateway-a", AdventurePermitEpoch = 3, SessionId = "session-a",
            ZoneInstanceId = "zone-a", TransferGeneration = 0, ExpiresAtUnixMilliseconds = 10_000,
        });
        Assert.That(state.TryBegin("node", 1, "session-a", "zone-a", 0, out AdventureInteractionRequestPacket first), Is.True);
        state.Complete(new AdventureOperationResultPacket
        {
            InteractionExecutionId = first.InteractionExecutionId, OperationSequence = first.OperationSequence, SequenceConsumed = true,
        });
        Assert.That(state.TryBegin("node", 1, "session-a", "zone-a", 0, out AdventureInteractionRequestPacket inFlight), Is.True);
        Assert.That(inFlight.OperationSequence, Is.EqualTo(2));

        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "gateway-b", AdventurePermitEpoch = 3, SessionId = "session-b",
            ZoneInstanceId = "zone-a", TransferGeneration = 0, ExpiresAtUnixMilliseconds = 20_000,
        });
        Assert.That(state.HasInFlight, Is.False);
        Assert.That(state.TryGetRetry(out _), Is.False);
        Assert.That(state.NextOperationSequence, Is.EqualTo(1));
        Assert.That(state.TryBegin("node", 1, "session-b", "zone-a", 0, out AdventureInteractionRequestPacket fresh), Is.True);
        Assert.That(fresh.OperationSequence, Is.EqualTo(1));
        Assert.That(fresh.AdventureOperationPermit, Is.EqualTo("gateway-b"));
        Assert.That(fresh.SessionId, Is.EqualTo("session-b"));
    }

    [Test]
    public void ClientState_RefreshUsesOnePendingRequestAndBackoffAndNeverRunsDuringInteraction()
    {
        var state = new AdventureOperationClientState();
        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "permit", AdventurePermitEpoch = 2, SessionId = "session",
            ZoneInstanceId = "zone", TransferGeneration = 1, ExpiresAtUnixMilliseconds = 10_000,
        });

        Assert.That(state.ShouldRefresh(9_000), Is.True);
        Assert.That(state.TryCreateRefreshRequest(9_000, out _), Is.True);
        Assert.That(state.ShouldRefresh(9_001), Is.False);
        Assert.That(state.TryCreateRefreshRequest(9_001, out _), Is.False);
        Assert.That(state.ShouldRefresh(14_000), Is.False, "timeout後もbackoff完了まで毎frame送らない。");
        Assert.That(state.ShouldRefresh(15_000), Is.True);

        Assert.That(state.TryBegin("node", 1, "session", "zone", 1, out _), Is.True);
        Assert.That(state.ShouldRefresh(30_000), Is.False);
        Assert.That(state.TryCreateRefreshRequest(30_000, out _), Is.False);
    }

    [Test]
    public void ClientState_RefreshPendingBlocksNewOperation_AndSameBindingPermitUpdatesRetryToken()
    {
        var state = new AdventureOperationClientState();
        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "old", AdventurePermitEpoch = 4, SessionId = "session",
            ZoneInstanceId = "zone", TransferGeneration = 1, ExpiresAtUnixMilliseconds = 10_000,
        });
        Assert.That(state.TryCreateRefreshRequest(9_000, out _), Is.True);
        Assert.That(state.TryBegin("node", 1, "session", "zone", 1, out _), Is.False);

        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "old", AdventurePermitEpoch = 4, SessionId = "session",
            ZoneInstanceId = "zone", TransferGeneration = 1, ExpiresAtUnixMilliseconds = 10_000,
        });
        Assert.That(state.TryBegin("node", 1, "session", "zone", 1, out AdventureInteractionRequestPacket request), Is.True);
        state.Complete(new AdventureOperationResultPacket
        {
            InteractionExecutionId = request.InteractionExecutionId, OperationSequence = request.OperationSequence,
            ResultCode = "Expired", SequenceConsumed = false,
        });
        Assert.That(state.ShouldRefresh(9_001), Is.True);
        Assert.That(state.TryCreateRefreshRequest(9_001, out _), Is.True);

        state.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = true, AdventureOperationPermit = "renewed", AdventurePermitEpoch = 4, SessionId = "session",
            ZoneInstanceId = "zone", TransferGeneration = 1, ExpiresAtUnixMilliseconds = 20_000,
        });
        Assert.That(state.TryGetRetry(out AdventureInteractionRequestPacket retry), Is.True);
        Assert.That(retry.OperationSequence, Is.EqualTo(request.OperationSequence));
        Assert.That(retry.InteractionExecutionId, Is.EqualTo(request.InteractionExecutionId));
        Assert.That(retry.AdventureOperationPermit, Is.EqualTo("renewed"));
    }

    [Test]
    public void PermitRefreshRequest_RoundTrips_CurrentBindingFields()
    {
        var packet = new AdventureOperationPermitRefreshRequestPacket
        {
            AdventureOperationPermit = "permit", SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 9,
        };
        AdventureOperationPermitRefreshRequestPacket received = RoundTrip(packet);
        Assert.That(received.AdventureOperationPermit, Is.EqualTo(packet.AdventureOperationPermit));
        Assert.That(received.SessionId, Is.EqualTo(packet.SessionId));
        Assert.That(received.ZoneInstanceId, Is.EqualTo(packet.ZoneInstanceId));
        Assert.That(received.TransferGeneration, Is.EqualTo(packet.TransferGeneration));
    }

    [Test]
    public void ZoneRequestAndResult_RoundTrip_VerifiedFields()
    {
        var request = new AdventureZoneInteractionRequestPacket
        {
            NodeId = "grass.ore", InteractionKind = 2,
            InteractionExecutionId = "0123456789abcdef0123456789abcdef", AdventureOperationPermit = "permit",
            OperationSequence = 9, SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 5, UserId = "user",
        };
        AdventureZoneInteractionRequestPacket receivedRequest = RoundTrip(request);
        Assert.That(receivedRequest.UserId, Is.EqualTo(request.UserId));
        Assert.That(receivedRequest.TransferGeneration, Is.EqualTo(request.TransferGeneration));
        Assert.That(receivedRequest.AdventureOperationPermit, Is.EqualTo(request.AdventureOperationPermit));

        AdventureZoneInteractionResultPacket receivedResult = RoundTrip(new AdventureZoneInteractionResultPacket
        {
            NodeId = request.NodeId, InteractionKind = request.InteractionKind,
            InteractionExecutionId = request.InteractionExecutionId, AdventureOperationPermit = request.AdventureOperationPermit,
            OperationSequence = request.OperationSequence, SessionId = request.SessionId, ZoneInstanceId = request.ZoneInstanceId,
            TransferGeneration = request.TransferGeneration, UserId = request.UserId, Verified = true, ResultCode = "Verified",
        });
        Assert.That(receivedResult.Verified, Is.True);
        Assert.That(receivedResult.ResultCode, Is.EqualTo("Verified"));
        Assert.That(receivedResult.OperationSequence, Is.EqualTo(request.OperationSequence));
        Assert.That(receivedResult.UserId, Is.EqualTo(request.UserId));
    }

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        T received = null;
        processor.SubscribeReusable<T>(value => received = value);
        processor.ReadAllPackets(reader);
        return received;
    }
}
