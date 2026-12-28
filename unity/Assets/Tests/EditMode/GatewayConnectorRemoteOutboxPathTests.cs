using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine.TestTools;
using NetworkPackets.Combat;
using NetworkPackets.Entity;
using Seamless.ZoneProgress;
using UnityEngine;

/// <summary>Production Server/NetPeer loopback: Result2 must arrive before the buffered owner spawn.</summary>
public sealed class GatewayConnectorRemoteOutboxPathTests
{
    private const string Zone = "00000000-0000-0000-0000-000000000013";
    private string _directory; private GameObject _object; private Server _server; private GatewayConnector _connector; private ZonePlacementOutboxRuntime _runtime; private ZoneOutboxRuntimeHost _host; private NetManager _gateway; private DateTime _retryNow;

    [SetUp]
    public void SetUp()
    {
        LogAssert.ignoreFailingMessages = true;
        _directory = Path.Combine(Path.GetTempPath(), "gateway-v2-loopback-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_directory);
        _object = new GameObject("GatewayConnectorRemoteOutboxPathTests"); _server = _object.AddComponent<Server>(); _connector = _object.AddComponent<GatewayConnector>();
        Invoke(_server, "Awake"); _server.NetManager.Stop(); Assert.That(_server.NetManager.Start(0), Is.True); Invoke(_connector, "Awake"); Invoke(_connector, "Start");
        var registrar = _object.AddComponent<ZoneManagerRegistrar>(); SetAutoProperty(registrar, "ZoneId", Zone); SetAutoProperty(registrar, "ZoneGeneration", 7L);
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 4, 4, 4096); _host = new ZoneOutboxRuntimeHost(_runtime, new ZoneOutboxLifecycleRegistry(4));
        _host.AttachGatherPermits(new ZoneGatherPermitRegistry(_host, 4)); _host.AttachNormalClose(new ZoneNormalCloseCoordinator(_host, 4)); _host.AttachSourceRetirement(new ZoneSourceRetirementCoordinator(_host, 4));
        GatewayZoneEventTransportAdapter transport = new GatewayZoneEventTransportAdapter(_server, _ => true); ZoneOutboxEventSender sender = new ZoneOutboxEventSender(_host, transport, 4);
        SetField(_connector, "zoneOutboxMaximumActivePlacements", 4); SetField(_connector, "_registrar", registrar); SetField(_connector, "_outboxRuntimeHost", _host); SetField(_connector, "_outboxAdmission", new ZoneOutboxAdmissionCoordinator(_host, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536), 4)); SetField(_connector, "_outboxEventTransport", transport); SetField(_connector, "_outboxEventSender", sender);
        _retryNow = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc); GatewayConnector.GatherPermitControlRetryUtcNowForTests = () => _retryNow;
        _server.AddPacketHandler(_connector);
        NetworkEntitySpawner.EditorInstantiateOverride = (_, position, _, _, _, _) => { var player = new GameObject("LoopbackPlayer"); player.transform.position = position; return Task.FromResult(player); };
    }

    [TearDown]
    public void TearDown()
    {
        NetworkEntitySpawner.EditorInstantiateOverride = null; GatewayConnector.EditorBeforeAdmissionOwnerFlush = null; GatewayConnector.InitialAdmissionCleanupRetryUtcNowForTests = null; GatewayConnector.GatherPermitControlRetryUtcNowForTests = null; _gateway?.Stop();
        if (_host != null) { _host.Dispose(); Pump(() => _host.ShutdownCompleted); } else if (_runtime != null) { _runtime.RequestShutdown(); Pump(() => _runtime.ShutdownReady); _runtime.CompleteShutdown(); }
        if (_object != null) UnityEngine.Object.DestroyImmediate(_object); if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        LogAssert.ignoreFailingMessages = false;
    }

    [Test]
    public void LoopbackReadyIsObservedBeforeExactlyOneOwnerSpawn()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor(); var order = new List<string>(); int ownerSpawns = 0;
        processor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((packet, _) => { if (packet.Outcome == "Ready") order.Add("Ready"); });
        processor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((_, __) => { }); processor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((_, __) => { });
        processor.SubscribeReusable<TargetedPacket, NetPeer>((packet, _) =>
        {
            var reader = new NetDataReader(packet.Payload);
            var payload = new NetPacketProcessor();
            payload.SubscribeReusable<SpawnEntityPacket>(spawn =>
            {
                if (spawn.IsOwner) { ownerSpawns++; order.Add("OwnerSpawn"); }
            });
            payload.SubscribeReusable<EntityHealthPacket>(_ => { });
            payload.ReadAllPackets(reader);
        });
        listener.NetworkReceiveEvent += (peer, reader, _, _) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor);
        ClientJoin2Packet join = Join();
        var writer = new NetDataWriter(); processor.Write(writer, join); peer.Send(writer, NetworkManagerBase.ControlChannel, DeliveryMethod.ReliableOrdered);
        Pump(() => InitialReadyAccepted(join.SessionId));
        Pump(() => order.Count == 1);
        Assert.That(order, Is.EqualTo(new[] { "Ready" }));
        Send(peer, processor, Committed(join));
        Pump(() => order.Count >= 2);
        Assert.That(order[0], Is.EqualTo("Ready")); Assert.That(order[1], Is.EqualTo("OwnerSpawn")); Assert.That(ownerSpawns, Is.EqualTo(1));
    }

    [Test]
    public void LoopbackWrongCancelKeepsConnectorPendingUntilLegalReadySpawnsOwner()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        listener.NetworkReceiveEvent += (_, reader, _, _) => reader.Recycle();
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, new NetPacketProcessor());
        ClientJoin2Packet join = Join(); ZoneInitialAdmissionCancel2Packet wrong = Cancel(join); wrong.ConsumerClaimId = "00000000-0000-0000-0000-000000000099";
        var processor = new NetPacketProcessor(); var writer = new NetDataWriter(); processor.Write(writer, join); peer.Send(writer, NetworkManagerBase.ControlChannel, DeliveryMethod.ReliableOrdered);
        writer.Reset(); processor.Write(writer, wrong); peer.Send(writer, NetworkManagerBase.ControlChannel, DeliveryMethod.ReliableOrdered);
        Pump(() => PendingCount() == 1);
        ActivateInitial(peer, processor, join);
        Assert.That(PendingCount(), Is.EqualTo(0));
    }

    [Test]
    public void LoopbackJoin2RequiresAuthenticatedGatewayHello()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        listener.NetworkReceiveEvent += (_, reader, _, _) => reader.Recycle();
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Send(peer, new NetPacketProcessor(), Join());
        PumpUntilIdle();
        Assert.That(PendingCount(), Is.EqualTo(0));
        Assert.That(SessionEntityCount(), Is.EqualTo(0));
    }

    [Test]
    public void LoopbackCancelBeforeCommitCreatesNoPlayerAndRetainsDurableRecoveryAuthority()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor(); int ready = 0; int spawn = 0;
        processor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((packet, _) => { if (packet.Outcome == "Ready") ready++; });
        processor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((_, __) => { }); processor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((_, __) => { });
        processor.SubscribeReusable<TargetedPacket, NetPeer>((_, _) => spawn++);
        listener.NetworkReceiveEvent += (peer, reader, _, _) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor);
        var late = new TaskCompletionSource<GameObject>(); GameObject created = null;
        NetworkEntitySpawner.EditorInstantiateOverride = (_, position, _, _, _, _) => late.Task;
        ClientJoin2Packet join = Join(); Send(peer, processor, join);
        Pump(() => PendingCount() == 1);
        Assert.That(SessionEntityCount(), Is.EqualTo(0));
        Send(peer, processor, Cancel(join));
        Pump(() => PendingCount() == 0);
        created = new GameObject("LateCancelledPlayer"); late.SetResult(created);
        PumpUntilIdle();
        Assert.That(ready, Is.LessThanOrEqualTo(1)); Assert.That(spawn, Is.EqualTo(0));
        Assert.That(SessionEntityCount(), Is.EqualTo(0)); Assert.That(BufferCount(), Is.EqualTo(0));
        Assert.That(NetworkEntityManager.GetEntityId(created), Is.EqualTo(-1));
        Assert.That(OutboxPendingCount(), Is.EqualTo(1));
    }

    [Test]
    public void AuthorizedCancelRetainsRecoveryAndNeverPublishesLegacyEmptyCleanupProof()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor(); int ready = 0, proofs = 0;
        processor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((packet, _) => { if (packet.Outcome == "Ready") ready++; });
        processor.SubscribeReusable<ZoneInitialAdmissionCleanupProof2Packet, NetPeer>((_, __) => proofs++);
        listener.NetworkReceiveEvent += (peer, reader, _, _) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected); Authenticate(peer, processor, ignoreCleanupPackets: false);
        ClientJoin2Packet join = Join(); Send(peer, processor, join); Pump(() => InitialReadyAccepted(join.SessionId));
        Pump(() => ready == 1);
        Send(peer, processor, Cancel(join)); Pump(() => PendingCount() == 0);
        PumpUntilIdle();
        Assert.That(proofs, Is.EqualTo(0));
        Assert.That(_connector.CleanupProofRetryCountForTests, Is.EqualTo(0));
        Assert.That(OutboxPendingCount(), Is.EqualTo(1), "durable Ready authority remains recovery-owned after cancellation");
        Assert.That(SessionEntityCount(), Is.EqualTo(0));
    }

    [Test]
    public void CleanupControlQueueGateRejectsSaturatedAndDisconnectedPeerBeforeEnqueue()
    {
        Assert.That(GatewayConnector.CanQueueInitialAdmissionCleanupControl(ConnectionState.Connected, 63), Is.True);
        Assert.That(GatewayConnector.CanQueueInitialAdmissionCleanupControl(ConnectionState.Connected, 64), Is.False);
        Assert.That(GatewayConnector.CanQueueInitialAdmissionCleanupControl(ConnectionState.Disconnected, 0), Is.False);
    }

    [Test]
    public void AuthorizedCancelDoesNotExposeCleanupProofToAnotherAuthenticatedGateway()
    {
        NetManager secondGateway = null;
        try
        {
            var firstListener = new EventBasedNetListener(); _gateway = new NetManager(firstListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
            var firstProcessor = new NetPacketProcessor(); int firstProofs = 0;
            firstProcessor.SubscribeReusable<ZoneRegister4Packet>(_ => { });
            firstProcessor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((_, __) => { });
            firstProcessor.SubscribeReusable<ZoneInitialAdmissionCleanupProof2Packet, NetPeer>((_, __) => firstProofs++);
            firstListener.NetworkReceiveEvent += (peer, reader, _, _) => { firstProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };

            var secondListener = new EventBasedNetListener(); secondGateway = new NetManager(secondListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
            var secondProcessor = new NetPacketProcessor(); int secondProofs = 0;
            secondProcessor.SubscribeReusable<ZoneRegister4Packet>(_ => { });
            secondProcessor.SubscribeReusable<ZoneInitialAdmissionCleanupProof2Packet, NetPeer>((_, __) => secondProofs++);
            secondListener.NetworkReceiveEvent += (peer, reader, _, _) => { secondProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };

            Assert.That(_gateway.Start(0), Is.True); Assert.That(secondGateway.Start(0), Is.True);
            NetPeer firstPeer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
            NetPeer secondPeer = secondGateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
            PumpGateways(() => firstPeer.ConnectionState == ConnectionState.Connected && secondPeer.ConnectionState == ConnectionState.Connected, "both Gateway peers must connect", _gateway, secondGateway);
            Send(firstPeer, firstProcessor, new GatewayHelloPacket { ServerSecret = NetworkEndpointConfig.DevServerSecret });
            Send(secondPeer, secondProcessor, new GatewayHelloPacket { ServerSecret = NetworkEndpointConfig.DevServerSecret });
            PumpGateways(() => GatewayPeerCount() == 2, "both Gateway peers must authenticate", _gateway, secondGateway);

            ClientJoin2Packet join = Join(); Send(firstPeer, firstProcessor, join); PumpGateways(() => PendingCount() == 1, "authenticated Join2 must start", _gateway, secondGateway);
            Send(firstPeer, firstProcessor, Cancel(join));
            PumpGateways(() => PendingCount() == 0, "cancel removes only the connector transport entry", _gateway, secondGateway);
            PumpGatewaysUntilIdle(_gateway, secondGateway);
            Assert.That(firstProofs, Is.EqualTo(0)); Assert.That(secondProofs, Is.EqualTo(0));
            Assert.That(OutboxPendingCount(), Is.EqualTo(1)); Assert.That(SessionEntityCount(), Is.EqualTo(0));
        }
        finally
        {
            secondGateway?.Stop();
        }
    }

    [Test]
    public void LoopbackOwnerFlushFailureAfterReadyCleansLocalStateAndDisconnectsGateway()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor(); int ready = 0; int spawn = 0;
        processor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((packet, _) => { if (packet.Outcome == "Ready") ready++; });
        processor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((_, __) => { }); processor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((_, __) => { });
        processor.SubscribeReusable<TargetedPacket, NetPeer>((_, _) => spawn++);
        listener.NetworkReceiveEvent += (peer, reader, _, _) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor);
        GatewayConnector.EditorBeforeAdmissionOwnerFlush = (_, _) => throw new InvalidOperationException("injected owner flush failure");
        ClientJoin2Packet join = Join();
        Send(peer, processor, join);
        Pump(() => InitialReadyAccepted(join.SessionId));
        Send(peer, processor, Committed(join));
        Pump(() => peer.ConnectionState == ConnectionState.Disconnected);
        // The injected hook executes immediately after the Ready write and before owner flush;
        // disconnect delivery may race the peer's receipt of that already-written control frame.
        Assert.That(ready, Is.LessThanOrEqualTo(1)); Assert.That(spawn, Is.EqualTo(0));
        Assert.That(PendingCount(), Is.EqualTo(0)); Assert.That(SessionEntityCount(), Is.EqualTo(0)); Assert.That(BufferCount(), Is.EqualTo(0));
        Assert.That(PendingGameplayActivationCount(), Is.EqualTo(1), "failed local activation retains its bounded durable-Active obligation");
        Assert.That(_host.Lifecycle.Count, Is.EqualTo(1));
    }

    [Test]
    public void LoopbackSecondJoinStaysInvisibleToActiveObserverUntilReady()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor(); var ready = new HashSet<string>(); var ownerSpawns = new Dictionary<string, int>(); var observerSpawns = new Dictionary<string, int>(); var health = new Dictionary<string, int>(); int observerEntityId = -1;
        processor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((packet, _) => { if (packet.Outcome == "Ready") ready.Add(packet.SessionId); });
        processor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((_, __) => { }); processor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((_, __) => { });
        processor.SubscribeReusable<TargetedPacket, NetPeer>((packet, _) =>
        {
            var payload = new NetPacketProcessor();
            payload.SubscribeReusable<SpawnEntityPacket>(spawn =>
            {
                Dictionary<string, int> destination = spawn.IsOwner ? ownerSpawns : observerSpawns;
                destination[packet.SessionId] = destination.TryGetValue(packet.SessionId, out int count) ? count + 1 : 1;
                if (spawn.IsOwner && packet.SessionId == Id(11)) observerEntityId = spawn.EntityId;
            });
            payload.SubscribeReusable<EntityHealthPacket>(_ => health[packet.SessionId] = health.TryGetValue(packet.SessionId, out int count) ? count + 1 : 1);
            payload.ReadAllPackets(new NetDataReader(packet.Payload));
        });
        listener.NetworkReceiveEvent += (peer, reader, _, _) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected); Authenticate(peer, processor);

        ClientJoin2Packet observer = Join(11); Send(peer, processor, observer);
        ActivateInitial(peer, processor, observer);
        Pump(() => ready.Contains(observer.SessionId) && Count(ownerSpawns, observer.SessionId) == 1);
        Assert.That(observerEntityId, Is.GreaterThanOrEqualTo(0));
        Send(peer, processor, new PlayerInterestSettingsPacket { EntityId = observerEntityId, VisibilityDistance = 50f, MaxOtherPlayers = 8 });
        PumpUntilIdle();
        ownerSpawns.Clear(); observerSpawns.Clear(); health.Clear();

        var staged = new TaskCompletionSource<GameObject>(); bool instantiateStarted = false;
        NetworkEntitySpawner.EditorInstantiateOverride = (_, _, _, _, _, _) => { instantiateStarted = true; return staged.Task; };
        ClientJoin2Packet owner = Join(21); Send(peer, processor, owner);
        Pump(() => InitialReadyAccepted(owner.SessionId));
        Send(peer, processor, Committed(owner));
        Pump(() => instantiateStarted);
        Assert.That(Count(observerSpawns, observer.SessionId), Is.EqualTo(0));
        Assert.That(Count(health, observer.SessionId), Is.EqualTo(0));
        Assert.That(SessionEntityCount(), Is.EqualTo(1));

        staged.SetResult(new GameObject("StagedOwner"));
        Pump(() => ready.Contains(owner.SessionId) && Count(ownerSpawns, owner.SessionId) == 1 && Count(observerSpawns, observer.SessionId) == 1 && Count(health, observer.SessionId) == 1);
    }

    [Test]
    public void LoopbackCanceledDurableReadyBlocksNewerSameSessionWithoutStartingGameplay()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        listener.NetworkReceiveEvent += (_, reader, _, _) => reader.Recycle();
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected); Authenticate(peer, new NetPacketProcessor());

        int requested = 0;
        NetworkEntitySpawner.EditorInstantiateOverride = (_, _, _, _, _, _) => { requested++; return Task.FromResult(new GameObject("UnexpectedPlayer")); };
        ClientJoin2Packet oldJoin = Join(41); ClientJoin2Packet newerJoin = Join(51, oldJoin.SessionId);
        Send(peer, new NetPacketProcessor(), oldJoin); Pump(() => InitialReadyAccepted(oldJoin.SessionId));
        Send(peer, new NetPacketProcessor(), Cancel(oldJoin)); Pump(() => PendingCount() == 0);
        Send(peer, new NetPacketProcessor(), newerJoin); PumpUntilIdle();
        Assert.That(requested, Is.EqualTo(0)); Assert.That(PendingCount(), Is.EqualTo(0)); Assert.That(OutboxPendingCount(), Is.EqualTo(1));
        Assert.That(SessionEntityCount(), Is.EqualTo(0)); Assert.That(BufferCount(), Is.EqualTo(0));
    }

    [Test]
    public void LoopbackOwnerLossDuringPostActiveSpawnRetainsLifecycleAndRejectsLateGameplay()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        listener.NetworkReceiveEvent += (_, reader, _, _) => reader.Recycle();
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected); Authenticate(peer, new NetPacketProcessor());

        var oldInstantiation = new TaskCompletionSource<GameObject>(); int requested = 0;
        NetworkEntitySpawner.EditorInstantiateOverride = (_, _, _, _, _, _) => { requested++; return oldInstantiation.Task; };
        ClientJoin2Packet oldJoin = Join(61); ClientJoin2Packet newerJoin = Join(71, oldJoin.SessionId);
        Send(peer, new NetPacketProcessor(), oldJoin); Pump(() => InitialReadyAccepted(oldJoin.SessionId));
        Send(peer, new NetPacketProcessor(), Committed(oldJoin)); Pump(() => requested == 1);
        Send(peer, new NetPacketProcessor(), Cancel(oldJoin)); Pump(() => PendingCount() == 0);
        Assert.That(OutboxPendingCount(), Is.EqualTo(0)); Assert.That(PendingGameplayActivationCount(), Is.EqualTo(1)); Assert.That(_host.Lifecycle.Count, Is.EqualTo(1));
        Send(peer, new NetPacketProcessor(), newerJoin); PumpUntilIdle();
        oldInstantiation.SetResult(new GameObject("LateOldActive")); PumpUntilIdle();
        Assert.That(requested, Is.EqualTo(1)); Assert.That(SessionEntityExists(newerJoin.SessionId), Is.False);
        Assert.That(PendingCount(), Is.EqualTo(0)); Assert.That(BufferCount(), Is.EqualTo(0));
    }

    [Test]
    public void DurableActiveNormalCloseReadyKeepsCadenceAcrossSamePeerDuplicates()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor(); int readyCount = 0;
        processor.SubscribeReusable<ZoneRegister4Packet>(_ => { });
        processor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((_, __) => { });
        processor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((_, __) => { }); processor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((_, __) => { });
        processor.SubscribeReusable<TargetedPacket, NetPeer>((_, __) => { });
        processor.SubscribeReusable<ZoneNormalCloseReady2Packet, NetPeer>((_, __) => readyCount++);
        listener.NetworkReceiveEvent += (peer, reader, _, _) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected); Authenticate(peer, processor);
        ClientJoin2Packet join = Join(); Send(peer, processor, join); ActivateInitial(peer, processor, join);

        ZoneNormalCloseBegin2Packet begin = NormalBegin(join);
        Assert.That(_runtime.RequestSeal(join.PlacementId), Is.False,
            "normal Close cannot seal the active outbox before durable DrainIntent");
        Send(peer, processor, begin);
        Pump(() => _host.NormalClose.CountForTests == 1,
            "the exact Begin must enter the connector-owned durable close coordinator");
        Pump(() => readyCount == 1, "Ready must follow the durable lifecycle sequence");
        Assert.That(_runtime.IsCurrentNormalCloseLifecycle(ZoneLifecycleAuthorityAdapters.FromJoin(join),
            begin.RetirementId, ZoneLifecycleAuthorityPhase.LifecycleIntent), Is.True);
        Assert.That(_runtime.GetState(join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.CloseEligible));

        object retry = NormalRetry(join.PlacementId);
        DateTime firstDeadline = (DateTime)GetField(retry, "NextSendUtc");
        int firstExponent = (int)GetField(retry, "RetryExponent");
        Assert.That(firstDeadline, Is.EqualTo(_retryNow.AddMilliseconds(100)));
        Assert.That(firstExponent, Is.EqualTo(1));

        for (int i = 0; i < 5; i++) Send(peer, processor, begin);
        PumpUntilIdle();
        retry = NormalRetry(join.PlacementId);
        Assert.That(readyCount, Is.EqualTo(1), "same-peer Begin duplicates must not amplify Ready sends");
        Assert.That(GetField(retry, "NextSendUtc"), Is.EqualTo(firstDeadline));
        Assert.That(GetField(retry, "RetryExponent"), Is.EqualTo(firstExponent));

        _retryNow = firstDeadline.AddTicks(-1);
        Invoke(_connector, "DrainRemoteOutboxAdmission"); PumpUntilIdle();
        Assert.That(readyCount, Is.EqualTo(1));
        _retryNow = firstDeadline;
        Invoke(_connector, "DrainRemoteOutboxAdmission");
        Pump(() => readyCount == 2, "Ready must retry at its exact 100ms deadline");
        retry = NormalRetry(join.PlacementId);
        Assert.That(GetField(retry, "NextSendUtc"), Is.EqualTo(_retryNow.AddMilliseconds(200)));
        Assert.That(GetField(retry, "RetryExponent"), Is.EqualTo(2));

        for (int i = 0; i < 8; i++)
        {
            _retryNow = (DateTime)GetField(retry, "NextSendUtc");
            Invoke(_connector, "DrainRemoteOutboxAdmission");
            Pump(() => readyCount == i + 3);
            retry = NormalRetry(join.PlacementId);
        }
        Assert.That((int)GetField(retry, "RetryExponent"), Is.EqualTo(5));
        Assert.That((DateTime)GetField(retry, "NextSendUtc"), Is.EqualTo(_retryNow.AddSeconds(2)),
            "normal-close retry must cap at two seconds");
        Assert.That(_host.Lifecycle.Count, Is.EqualTo(1));
        Assert.That(SessionEntityExists(join.SessionId), Is.True);
    }

    [Test]
    public void LiveFormerSessionOwnerCannotRebindReadyOrSubmitInitialCloseAfterExactOwnerReplay()
    {
        NetManager replacementGateway = null;
        try
        {
            var firstListener = new EventBasedNetListener();
            _gateway = new NetManager(firstListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
            var firstProcessor = new NetPacketProcessor(); int firstReady = 0, firstMarker = 0, firstApplied = 0; var firstReceipts = new List<ZoneSourceRetireReceipt2Packet>();
            firstProcessor.SubscribeReusable<ZoneRegister4Packet>(_ => { });
            firstProcessor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((_, __) => { });
            firstProcessor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((_, __) => { }); firstProcessor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((_, __) => { });
            firstProcessor.SubscribeReusable<TargetedPacket, NetPeer>((_, __) => { });
            firstProcessor.SubscribeReusable<ZoneNormalCloseReady2Packet, NetPeer>((_, __) => firstReady++);
            firstProcessor.SubscribeReusable<ZoneSourceRetireReceipt2Packet, NetPeer>((packet, _) => firstReceipts.Add(CopySourceReceipt(packet)));
            firstProcessor.SubscribeReusable<ZoneNormalRetirementApplied2Packet, NetPeer>((_, __) => firstApplied++);
            firstProcessor.SubscribeReusable<ZoneTransferRequestPacket, NetPeer>((_, __) => firstMarker++);
            firstListener.NetworkReceiveEvent += (peer, reader, _, _) => { firstProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
            Assert.That(_gateway.Start(0), Is.True);
            NetPeer firstPeer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
            Pump(() => firstPeer.ConnectionState == ConnectionState.Connected); Authenticate(firstPeer, firstProcessor);
            ClientJoin2Packet join = Join(); Send(firstPeer, firstProcessor, join); ActivateInitial(firstPeer, firstProcessor, join);
            NetPeer firstServerPeer = SessionGateway(join.SessionId);
            ZoneNormalCloseBegin2Packet begin = NormalBegin(join); ZoneSourceRetire2Packet close = NormalCloseSource(join, 0);

            var replacementListener = new EventBasedNetListener();
            replacementGateway = new NetManager(replacementListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
            var replacementProcessor = new NetPacketProcessor(); int replacementReady = 0, replacementMarker = 0; var replacementReceipts = new List<ZoneSourceRetireReceipt2Packet>();
            var replacementApplied = new List<ZoneNormalRetirementApplied2Packet>();
            replacementProcessor.SubscribeReusable<ZoneRegister4Packet>(_ => { });
            replacementProcessor.SubscribeReusable<ZoneInitialAdmissionCleanupProof2Packet>(_ => { });
            replacementProcessor.SubscribeReusable<ZoneInitialAdmissionCleanupAckReceipt2Packet>(_ => { });
            replacementProcessor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((_, __) => { });
            replacementProcessor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((_, __) => { }); replacementProcessor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((_, __) => { });
            replacementProcessor.SubscribeReusable<TargetedPacket, NetPeer>((_, __) => { });
            replacementProcessor.SubscribeReusable<ZoneNormalCloseReady2Packet, NetPeer>((_, __) => replacementReady++);
            replacementProcessor.SubscribeReusable<ZoneSourceRetireReceipt2Packet, NetPeer>((packet, _) => replacementReceipts.Add(CopySourceReceipt(packet)));
            replacementProcessor.SubscribeReusable<ZoneNormalRetirementApplied2Packet, NetPeer>((packet, _) => replacementApplied.Add(CopyNormalApplied(packet)));
            replacementProcessor.SubscribeReusable<ZoneTransferRequestPacket, NetPeer>((_, __) => replacementMarker++);
            replacementListener.NetworkReceiveEvent += (peer, reader, _, _) => { replacementProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
            Assert.That(replacementGateway.Start(0), Is.True);
            NetPeer replacementPeer = replacementGateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
            PumpGateways(() => replacementPeer.ConnectionState == ConnectionState.Connected, "replacement Gateway must connect while the former owner remains connected", _gateway, replacementGateway);
            Send(replacementPeer, replacementProcessor, new GatewayHelloPacket { ServerSecret = NetworkEndpointConfig.DevServerSecret });
            PumpGateways(() => GatewayPeerCount() == 2, "both old and replacement Gateway peers must remain authenticated", _gateway, replacementGateway);
            Send(replacementPeer, replacementProcessor, Committed(join));
            PumpGateways(() => SessionGateway(join.SessionId)?.Port == replacementGateway.LocalPort, "exact Committed replay must move the current session owner", _gateway, replacementGateway);

            NetPeer replacementServerPeer = SessionGateway(join.SessionId);
            _server.SendControlPacket(firstServerPeer, new ZoneTransferRequestPacket { SessionId = join.SessionId, TargetZoneName = "old-owner-marker" });
            _server.SendControlPacket(replacementServerPeer, new ZoneTransferRequestPacket { SessionId = join.SessionId, TargetZoneName = "current-owner-marker" });
            PumpGateways(() => firstMarker == 1 && replacementMarker == 1, "both peers must drain through a marker after reauthentication", _gateway, replacementGateway);
            Assert.That(firstReady, Is.EqualTo(0)); Assert.That(replacementReady, Is.EqualTo(0));

            Invoke(_connector, "OnZoneNormalCloseBegin2", begin, firstServerPeer);
            Invoke(_connector, "OnZoneSourceRetire2", close, firstServerPeer);
            Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(0), "the former owner cannot consume the initial Ready/Close transition");
            Assert.That(_host.NormalClose.CountForTests, Is.EqualTo(0)); Assert.That(firstReceipts, Is.Empty);

            Send(replacementPeer, replacementProcessor, begin);
            PumpGateways(() => replacementReady == 1,
                "only the exact current owner may begin the durable close and receive Ready", _gateway, replacementGateway);
            Assert.That(_runtime.IsCurrentNormalCloseLifecycle(ZoneLifecycleAuthorityAdapters.FromJoin(join),
                begin.RetirementId, ZoneLifecycleAuthorityPhase.LifecycleIntent), Is.True);
            Assert.That(_host.NormalClose.AllowsSourceRetirement(close), Is.True,
                "the rebound Ready exposes only its exact source-retirement tuple to P3b");

            ZoneSourceRetire2Packet wrong = NormalCloseSource(join, 1);
            Assert.That(_host.NormalClose.AllowsSourceRetirement(wrong), Is.False);
            Send(replacementPeer, replacementProcessor, wrong);
            PumpGatewaysUntilIdle(_gateway, replacementGateway);
            Assert.That(replacementReceipts, Is.Empty, "a wrong final sequence cannot consume Ready");
            Assert.That(_host.NormalClose.CountForTests, Is.EqualTo(1));

            Send(replacementPeer, replacementProcessor, close);
            PumpGateways(() => replacementReceipts.Count == 1,
                "only the current owner may submit the exact Ready/Close tuple", _gateway, replacementGateway);
            Assert.That(_host.NormalClose.CountForTests, Is.EqualTo(0));
            Assert.That(_host.Lifecycle.Count, Is.EqualTo(0), "physical local leave removes the gameplay lifecycle entry");
            Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1),
                "the durable retirement obligation remains until the exact Applied receipt");

            int confirmedReceipts = 0;
            PumpGateways(() =>
            {
                while (confirmedReceipts < replacementReceipts.Count)
                    Send(replacementPeer, replacementProcessor, SourceConfirm(replacementReceipts[confirmedReceipts++]));
                DateTime nextReceiptRetry = _connector.SourceRetireNextSendUtcForTests(close.PlacementId);
                if (replacementApplied.Count == 0 && nextReceiptRetry > _retryNow) _retryNow = nextReceiptRetry;
                return replacementApplied.Count == 1;
            }, "the current owner must answer each retried Receipt until durable Confirm publishes Applied", _gateway, replacementGateway);
            Assert.That(firstApplied, Is.EqualTo(0), "the former owner cannot receive the rebound Applied obligation");
            Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1));
            Send(replacementPeer, replacementProcessor, NormalAppliedReceipt(replacementApplied[0]));
            PumpGateways(() => _host.SourceRetirement.ObligationCountForTests == 0,
                "only the exact current Applied receipt may release the durable retirement obligation", _gateway, replacementGateway);
        }
        finally
        {
            replacementGateway?.Stop();
        }
    }

    [Test]
    public void DurableActiveClosePublishesReadyAndExposesOnlyExactSourceTupleWhileStandaloneSwitchStaysFenced()
    {
        var listener = new EventBasedNetListener(); _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor(); int readyCount = 0; var sourceReceipts = new List<ZoneSourceRetireReceipt2Packet>();
        var normalApplied = new List<ZoneNormalRetirementApplied2Packet>();
        processor.SubscribeReusable<ZoneRegister4Packet>(_ => { }); processor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((_, __) => { }); processor.SubscribeReusable<TargetedPacket, NetPeer>((_, __) => { });
        processor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((_, __) => { }); processor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((_, __) => { }); processor.SubscribeReusable<ZoneNormalCloseReady2Packet, NetPeer>((_, __) => readyCount++); processor.SubscribeReusable<ZoneSourceRetireReceipt2Packet, NetPeer>((packet, _) => sourceReceipts.Add(CopySourceReceipt(packet)));
        processor.SubscribeReusable<ZoneNormalRetirementApplied2Packet, NetPeer>((packet, _) => normalApplied.Add(CopyNormalApplied(packet)));
        listener.NetworkReceiveEvent += (peer, reader, _, _) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_gateway.Start(0), Is.True); NetPeer peer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected); Authenticate(peer, processor);
        ClientJoin2Packet join = Join(); Send(peer, processor, join); ActivateInitial(peer, processor, join);
        Assert.That(_runtime.RequestSeal(join.PlacementId), Is.False, "P2 Active cannot seal without a durable P3 DrainIntent");

        ZoneSourceRetire2Packet close = NormalCloseSource(join, 0); Send(peer, processor, close); PumpUntilIdle();
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(0), "Close without durable Begin/Ready cannot reserve retirement"); Assert.That(sourceReceipts, Is.Empty); Assert.That(_host.Lifecycle.Count, Is.EqualTo(1)); Assert.That(_runtime.GetState(join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Active));
        ZoneSourceRetire2Packet standaloneSwitch = NormalCloseSource(join, 0); standaloneSwitch.RetirementReason = "Switch"; Send(peer, processor, standaloneSwitch);
        PumpUntilIdle();
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(0), "Switch requires an exact dedicated transfer drain Ready");
        Assert.That(sourceReceipts, Is.Empty);

        ZoneNormalCloseBegin2Packet begin = NormalBegin(join);
        Send(peer, processor, begin);
        Pump(() => readyCount == 1, "durable LifecycleIntent must publish one CloseReady");
        Assert.That(_runtime.IsCurrentNormalCloseLifecycle(ZoneLifecycleAuthorityAdapters.FromJoin(join),
            begin.RetirementId, ZoneLifecycleAuthorityPhase.LifecycleIntent), Is.True);
        Assert.That(_runtime.GetState(join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.CloseEligible));

        ZoneSourceRetire2Packet wrongRetirement = NormalCloseSource(join, 0);
        wrongRetirement.RetirementId = Id(702);
        Assert.That(_host.NormalClose.AllowsSourceRetirement(wrongRetirement), Is.False);
        Send(peer, processor, wrongRetirement);
        ZoneSourceRetire2Packet wrongFinal = NormalCloseSource(join, 1);
        Assert.That(_host.NormalClose.AllowsSourceRetirement(wrongFinal), Is.False);
        Send(peer, processor, wrongFinal);
        PumpUntilIdle();
        Assert.That(sourceReceipts, Is.Empty);
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(0));
        Assert.That(_host.NormalClose.CountForTests, Is.EqualTo(1),
            "conflicting source tuples cannot consume the retained Ready");

        Assert.That(_host.NormalClose.AllowsSourceRetirement(close), Is.True,
            "only the exact Ready/Close tuple may cross into the later P3b retirement slice");
        Send(peer, processor, close);
        Pump(() => sourceReceipts.Count == 1, "the exact Ready/Close tuple must enter source retirement");
        ZoneSourceRetireReceipt2Packet stable = sourceReceipts[0];
        Assert.That(stable.RetirementId, Is.EqualTo(begin.RetirementId));
        Assert.That(stable.FinalEventSequence, Is.EqualTo(0));
        Assert.That(_host.NormalClose.CountForTests, Is.EqualTo(0));
        int beforeReplay = sourceReceipts.Count;
        Send(peer, processor, close);
        _retryNow = _retryNow.AddMilliseconds(100);
        Pump(() => sourceReceipts.Count > beforeReplay, "an exact replay must retain the stable source-retirement receipt");
        Assert.That(sourceReceipts[sourceReceipts.Count - 1].ReceiptId, Is.EqualTo(stable.ReceiptId));
        Assert.That(normalApplied, Is.Empty);
    }

    [Test]
    public void RecoveryReleaseRequiresTheExactlyBoundGatewayPeerUntilAnExactClaimRebindsIt()
    {
        NetManager replacementGateway = null;
        try
        {
            var firstListener = new EventBasedNetListener();
            _gateway = new NetManager(firstListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
            var firstProcessor = new NetPacketProcessor();
            var firstOffers = new List<ZoneGatherPermitRecoveryOffer2>();
            var firstReceipts = new List<ZoneGatherPermitReleaseReceipt2Packet>();
            firstProcessor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((_, __) => { });
            firstProcessor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((_, __) => { }); firstProcessor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((_, __) => { });
            firstProcessor.SubscribeReusable<TargetedPacket, NetPeer>((_, __) => { });
            firstProcessor.SubscribeReusable<ZoneGatherPermitGrant2Packet, NetPeer>((_, __) => { });
            firstProcessor.SubscribeReusable<ZoneGatherPermitRecoveryOffer2, NetPeer>((packet, _) => firstOffers.Add(CopyRecoveryOffer(packet)));
            firstProcessor.SubscribeReusable<ZoneGatherPermitReleaseReceipt2Packet, NetPeer>((packet, _) => firstReceipts.Add(CopyReleaseReceipt(packet)));
            firstListener.NetworkReceiveEvent += (peer, reader, _, _) => { firstProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
            Assert.That(_gateway.Start(0), Is.True);
            NetPeer firstPeer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
            Pump(() => firstPeer.ConnectionState == ConnectionState.Connected); Authenticate(firstPeer, firstProcessor);
            ClientJoin2Packet join = Join(); Send(firstPeer, firstProcessor, join); ActivateInitial(firstPeer, firstProcessor, join);

            var secondListener = new EventBasedNetListener();
            replacementGateway = new NetManager(secondListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
            var secondProcessor = new NetPacketProcessor();
            var secondOffers = new List<ZoneGatherPermitRecoveryOffer2>();
            var secondReceipts = new List<ZoneGatherPermitReleaseReceipt2Packet>();
            secondProcessor.SubscribeReusable<ZoneRegister4Packet>(_ => { });
            secondProcessor.SubscribeReusable<ZoneInitialAdmissionCleanupProof2Packet>(_ => { });
            secondProcessor.SubscribeReusable<ZoneInitialAdmissionCleanupAckReceipt2Packet>(_ => { });
            secondProcessor.SubscribeReusable<ZoneGatherPermitRecoveryOffer2, NetPeer>((packet, _) => secondOffers.Add(CopyRecoveryOffer(packet)));
            secondProcessor.SubscribeReusable<ZoneGatherPermitReleaseReceipt2Packet, NetPeer>((packet, _) => secondReceipts.Add(CopyReleaseReceipt(packet)));
            secondListener.NetworkReceiveEvent += (peer, reader, _, _) => { secondProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
            Assert.That(replacementGateway.Start(0), Is.True);
            NetPeer secondPeer = replacementGateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
            PumpGateways(() => secondPeer.ConnectionState == ConnectionState.Connected, "replacement Gateway must connect", _gateway, replacementGateway);
            Send(secondPeer, secondProcessor, new GatewayHelloPacket { ServerSecret = NetworkEndpointConfig.DevServerSecret });
            PumpGateways(() => GatewayPeerCount() == 2, "both Gateway peers must authenticate", _gateway, replacementGateway);

            ZoneGatherPermitRequest2Packet request = GatherRequest(join);
            Send(firstPeer, firstProcessor, request);
            PumpGateways(() => _host.GatherPermits.ActiveCountForTests == 1, "the live permit must be reserved", _gateway, replacementGateway);
            _host.RequestGatherPermitRecoveryOffers();
            PumpGateways(() => firstOffers.Count >= 1 && secondOffers.Count >= 1, "the retained permit offer must reach both authenticated peers", _gateway, replacementGateway);
            ZoneGatherPermitRecoveryClaim2 claim = RecoveryClaim(firstOffers[0]);
            Send(firstPeer, firstProcessor, claim); PumpGateways(() => RecoveryPeerCount() == 1, "the first exact Claim must bind one peer", _gateway, replacementGateway);
            NetPeer firstBoundRecoveryPeer = RecoveryBoundPeer(request.PermitId);
            Assert.That(firstBoundRecoveryPeer, Is.Not.Null);

            ZoneGatherPermitRelease2Packet release = GatherRelease(request);
            Send(secondPeer, secondProcessor, claim);
            PumpGatewaysUntilIdle(_gateway, replacementGateway);
            Assert.That(RecoveryBoundPeer(request.PermitId), Is.SameAs(firstBoundRecoveryPeer),
                "a foreign exact Claim must not steal a live current recovery binding");
            Send(secondPeer, secondProcessor, release); PumpGatewaysUntilIdle(_gateway, replacementGateway);
            Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(1), "foreign Release must have no effect");
            Assert.That(firstReceipts, Is.Empty); Assert.That(secondReceipts, Is.Empty);

            int offersBeforeDisconnect=secondOffers.Count;
            firstPeer.Disconnect();
            PumpGateways(() => RecoveryPeerIsUnbound(request.PermitId)&&secondOffers.Count>offersBeforeDisconnect,
                "disconnect must unbind the old claim and refresh its proof for the current Gateway", _gateway, replacementGateway);
            ZoneGatherPermitRecoveryClaim2 reboundClaim=RecoveryClaim(secondOffers[secondOffers.Count-1]);
            Send(secondPeer, secondProcessor, reboundClaim);
            Send(secondPeer, secondProcessor, release);
            PumpGateways(() => secondReceipts.Count == 1, "an exact Claim may explicitly rebind before Release", _gateway, replacementGateway);
            Assert.That(firstReceipts, Is.Empty); Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(0));
            NetPeer reboundRecoveryPeer = RecoveryBoundPeer(request.PermitId);
            Assert.That(reboundRecoveryPeer, Is.Not.Null.And.Not.SameAs(firstBoundRecoveryPeer));

            NetPeer replayPeer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
                NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
            PumpGateways(() => replayPeer.ConnectionState == ConnectionState.Connected,
                "the tombstone replay peer must connect", _gateway, replacementGateway);
            Authenticate(replayPeer, firstProcessor);
            Send(replayPeer, firstProcessor, reboundClaim);
            PumpGatewaysUntilIdle(_gateway, replacementGateway);
            Assert.That(RecoveryBoundPeer(request.PermitId), Is.SameAs(reboundRecoveryPeer),
                "a tombstone Claim replay must not steal the live recovery binding");
            Send(replayPeer, firstProcessor, release); PumpGatewaysUntilIdle(_gateway, replacementGateway);
            Assert.That(firstReceipts, Is.Empty);
        }
        finally { replacementGateway?.Stop(); }
    }


    private void Pump(Func<bool> done, string message = null)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (!done() && DateTime.UtcNow < deadline) { _gateway?.PollEvents(); _server.NetManager.PollEvents(); _host?.DrainCompletions(); Invoke(_connector, "DrainRemoteOutboxAdmission"); Thread.Sleep(5); }
        Assert.That(done(), Is.True, message ?? "loopback admission did not reach its expected production packet observation");
    }
    private void PumpUntilIdle()
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(250);
        while (DateTime.UtcNow < deadline) { _gateway?.PollEvents(); _server.NetManager.PollEvents(); _host?.DrainCompletions(); Invoke(_connector, "DrainRemoteOutboxAdmission"); Thread.Sleep(5); }
    }
    private void PumpGateways(Func<bool> done, string message, params NetManager[] gateways)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (!done() && DateTime.UtcNow < deadline)
        {
            foreach (NetManager gateway in gateways) gateway?.PollEvents();
            _server.NetManager.PollEvents(); _host?.DrainCompletions(); Invoke(_connector, "DrainRemoteOutboxAdmission"); Thread.Sleep(5);
        }
        Assert.That(done(), Is.True, message);
    }
    private void PumpGatewaysUntilIdle(params NetManager[] gateways)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(250);
        while (DateTime.UtcNow < deadline)
        {
            foreach (NetManager gateway in gateways) gateway?.PollEvents();
            _server.NetManager.PollEvents(); _host?.DrainCompletions(); Invoke(_connector, "DrainRemoteOutboxAdmission"); Thread.Sleep(5);
        }
    }
    private void Authenticate(NetPeer peer, NetPacketProcessor processor, bool ignoreCleanupPackets = true)
    {
        processor.SubscribeReusable<ZoneRegister4Packet>(_ => { });
        if (ignoreCleanupPackets)
        {
            processor.SubscribeReusable<ZoneInitialAdmissionCleanupProof2Packet>(_ => { });
            processor.SubscribeReusable<ZoneInitialAdmissionCleanupAckReceipt2Packet>(_ => { });
        }
        Send(peer, processor, new GatewayHelloPacket { ServerSecret = NetworkEndpointConfig.DevServerSecret });
        Pump(() => GatewayPeerCount() == 1);
    }
    private static void Send<T>(NetPeer peer, NetPacketProcessor processor, T packet) where T : class, new()
    {
        var writer = new NetDataWriter(); processor.Write(writer, packet); peer.Send(writer, NetworkManagerBase.ControlChannel, DeliveryMethod.ReliableOrdered);
    }
    private static ClientJoin2Packet Join(int first = 11, string sessionId = null) => new ClientJoin2Packet { ProtocolVersion = 2, SessionId = sessionId ?? Id(first), UserId = "user" + first, AuthSessionId = Id(first + 1), SessionEpoch = 2, ConsumerEpoch = 3, ConsumerClaimId = Id(first + 3), GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7, PlacementId = Id(first + 4), ZoneId = Zone, ZoneName = "forest", ZoneGeneration = 7, AdmissionAttemptId = Id(first + 5), AdmissionPurpose = "Initial", TransferId = string.Empty };
    private static string Id(int value) => "00000000-0000-0000-0000-" + value.ToString("D12");
    private static int Count(Dictionary<string, int> values, string key) => values.TryGetValue(key, out int count) ? count : 0;
    private static ZoneInitialAdmissionCancel2Packet Cancel(ClientJoin2Packet p) => new ZoneInitialAdmissionCancel2Packet { SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private static ZoneInitialAdmissionCleanupAck2Packet CleanupAck(ClientJoin2Packet p) => new ZoneInitialAdmissionCleanupAck2Packet { ReceiptId = Id(91), SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private int PendingCount() => ((System.Collections.IDictionary)_connector.GetType().GetField("_pendingRemoteInitialJoins", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector)).Count;
    private bool InitialReadyAccepted(string sessionId)
    {
        var pending = (System.Collections.IDictionary)_connector.GetType().GetField("_pendingRemoteInitialJoins", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        object value = pending[sessionId];
        return value != null && (bool)value.GetType().GetField("ReadyQueueAccepted", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(value);
    }
    private void ActivateInitial(NetPeer peer, NetPacketProcessor processor, ClientJoin2Packet join)
    {
        Pump(() => InitialReadyAccepted(join.SessionId), "the durable Ready must enter the current Gateway control queue");
        Send(peer, processor, Committed(join));
        Pump(() => SessionEntityExists(join.SessionId) && PendingCount() == 0,
            "the exact database commit must activate gameplay after both lifecycle flushes");
    }
    private int BufferCount() => ((System.Collections.IDictionary)_connector.GetType().GetField("_preReadyAdmissionPayloads", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector)).Count;
    private int SessionEntityCount() => ((System.Collections.IDictionary)_connector.GetType().GetField("_sessionEntities", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector)).Count;
    private int GatewayPeerCount() => (int)_connector.GetType().GetField("_gatewayPeers", BindingFlags.Instance | BindingFlags.NonPublic).FieldType.GetProperty("Count").GetValue(_connector.GetType().GetField("_gatewayPeers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector));
    private int RecoveryPeerCount() => ((System.Collections.IDictionary)_connector.GetType().GetField("_gatherPermitRecoveryPeers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector)).Count;
    private bool RecoveryPeerIsUnbound(string permitId)
    {
        var peers=(System.Collections.IDictionary)_connector.GetType().GetField("_gatherPermitRecoveryPeers",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(_connector);
        object recovery=peers[permitId];
        return recovery!=null&&recovery.GetType().GetField("Peer",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(recovery)==null;
    }
    private NetPeer RecoveryBoundPeer(string permitId)
    {
        var peers=(System.Collections.IDictionary)_connector.GetType().GetField("_gatherPermitRecoveryPeers",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(_connector);
        object recovery=peers[permitId];
        return recovery==null?null:(NetPeer)recovery.GetType().GetField("Peer",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(recovery);
    }
    private bool SessionEntityExists(string id) => ((System.Collections.IDictionary)_connector.GetType().GetField("_sessionEntities", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector)).Contains(id);
    private int SessionEntityId(string id) => (int)((System.Collections.IDictionary)_connector.GetType().GetField("_sessionEntities", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector))[id];
    private NetPeer SessionGateway(string id) => (NetPeer)((System.Collections.IDictionary)_connector.GetType().GetField("_sessionGateways", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector))[id];
    private int OutboxPendingCount()
    {
        object coordinator = _connector.GetType().GetField("_outboxAdmission", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        return ((System.Collections.IDictionary)coordinator.GetType().GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(coordinator)).Count;
    }
    private int PendingGameplayActivationCount()
    {
        object coordinator = _connector.GetType().GetField("_outboxAdmission", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        return ((System.Collections.IDictionary)coordinator.GetType().GetField("_gameplayActivationPending", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(coordinator)).Count;
    }
    private object NormalRetry(string placementId) => ((System.Collections.IDictionary)_connector.GetType().GetField("_normalCloseControlRetryByPlacement", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector))[placementId].GetType().GetProperty("Value").GetValue(((System.Collections.IDictionary)_connector.GetType().GetField("_normalCloseControlRetryByPlacement", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector))[placementId]);
    private static object GetField(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    private static ZoneNormalCloseBegin2Packet NormalBegin(ClientJoin2Packet p) => new ZoneNormalCloseBegin2Packet { ProtocolVersion = 2, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId, RetirementId = Id(701) };
    private static ZoneAdmissionCommitted2Packet Committed(ClientJoin2Packet p) => new ZoneAdmissionCommitted2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private static ZoneGatherPermitRequest2Packet GatherRequest(ClientJoin2Packet p) => new ZoneGatherPermitRequest2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=Id(901), CommandEpoch=5, Sequence=1, Operation="Gather", CommandInputHash=new string('A',64), FrozenRequestByteCount=64 };
    private static ZoneGatherPermitRelease2Packet GatherRelease(ZoneGatherPermitRequest2Packet p) => new ZoneGatherPermitRelease2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount };
    private static ZoneGatherPermitRecoveryClaim2 RecoveryClaim(ZoneGatherPermitRecoveryOffer2 p) => new ZoneGatherPermitRecoveryClaim2 { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount, LeaseHolderId=p.LeaseHolderId, LeaseRequestId=p.LeaseRequestId, LeaseMode=p.LeaseMode, LeaseRuntimeGeneration=p.LeaseRuntimeGeneration, LeaseFencingToken=p.LeaseFencingToken, LeaseExpiresUnixMilliseconds=p.LeaseExpiresUnixMilliseconds, CurrentConsumerEpoch=p.ConsumerEpoch+1, CurrentConsumerClaimId=Id(902), CurrentGatewayInstanceId="recovery-gateway", CurrentRoutingOwnerFencingToken=p.RoutingOwnerFencingToken+1 };
    private static ZoneGatherPermitRecoveryOffer2 CopyRecoveryOffer(ZoneGatherPermitRecoveryOffer2 p) => new ZoneGatherPermitRecoveryOffer2 { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount, LeaseHolderId=p.LeaseHolderId, LeaseRequestId=p.LeaseRequestId, LeaseMode=p.LeaseMode, LeaseRuntimeGeneration=p.LeaseRuntimeGeneration, LeaseFencingToken=p.LeaseFencingToken, LeaseExpiresUnixMilliseconds=p.LeaseExpiresUnixMilliseconds };
    private static ZoneGatherPermitReleaseReceipt2Packet CopyReleaseReceipt(ZoneGatherPermitReleaseReceipt2Packet p) => new ZoneGatherPermitReleaseReceipt2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount };
    private static ZoneSourceRetire2Packet NormalCloseSource(ClientJoin2Packet p, long finalSequence) => new ZoneSourceRetire2Packet { ProtocolVersion = 2, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId, RetirementId = Id(701), RetirementReason = "Close", FinalEventSequence = finalSequence };
    private static ZoneSourceRetireReceipt2Packet CopySourceReceipt(ZoneSourceRetireReceipt2Packet p) => new ZoneSourceRetireReceipt2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, ReceiptId=p.ReceiptId };
    private static ZoneSourceRetireConfirm2Packet SourceConfirm(ZoneSourceRetireReceipt2Packet p) => new ZoneSourceRetireConfirm2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, ReceiptId=p.ReceiptId };
    private static ZoneNormalRetirementApplied2Packet CopyNormalApplied(ZoneNormalRetirementApplied2Packet p) => new ZoneNormalRetirementApplied2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, SourceRetireReceiptId=p.SourceRetireReceiptId, AppliedId=p.AppliedId };
    private static ZoneNormalRetirementAppliedReceipt2Packet NormalAppliedReceipt(ZoneNormalRetirementApplied2Packet p) => new ZoneNormalRetirementAppliedReceipt2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, SourceRetireReceiptId=p.SourceRetireReceiptId, AppliedId=p.AppliedId };
    private static void Invoke(object target, string name) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, null);
    private static void Invoke(object target, string name, object argument) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, new[] { argument });
    private static void Invoke(object target, string name, object first, object second) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, new[] { first, second });
    private static void SetField(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
    private static void SetAutoProperty(object target, string name, object value) => target.GetType().GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
    private sealed class Provider : IZoneOutboxOwnershipLeaseProvider { public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { return new Lease(identity, mode); } }
    private sealed class Lease : IZoneOutboxAuthoritativeLease { public Lease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { Identity = identity; Mode = mode; } public ZoneOutboxIdentity Identity { get; private set; } public ZoneOutboxOwnershipMode Mode { get; private set; } public long FencingToken { get { return 1; } } public bool IsCurrent { get { return true; } } public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof) { proof = new ZoneOutboxLeaseProof(Identity, Mode, FencingToken, new string('a',32), new string('b',32), DateTime.UtcNow.AddMinutes(1)); return true; } public void Dispose() { } }
}
