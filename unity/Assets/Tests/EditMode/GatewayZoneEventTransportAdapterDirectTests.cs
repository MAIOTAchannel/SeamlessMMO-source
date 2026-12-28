using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using NUnit.Framework;
using Seamless.Networking;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>Real GatewayConnector/NetPeer coverage for the E2a transport adapter boundary.</summary>
public sealed class GatewayZoneEventTransportAdapterDirectTests
{
    private const string Zone = "00000000-0000-0000-0000-000000000013";
    private string _directory;
    private GameObject _object;
    private Server _server;
    private GatewayConnector _connector;
    private ZonePlacementOutboxRuntime _runtime;
    private ZoneOutboxRuntimeHost _host;
    private BlockingProvider _leases;
    private BoundedEventChannelPolicy _serverEventPolicy;
    private readonly byte[] _transferKey = TransferKey();
    private int _nextTransferSeed = 20000;
    private readonly List<NetManager> _gateways = new List<NetManager>();
    private NetworkEntityAllocatorStateScope _allocatorState;
    private bool _controlQueueSaturationObserved;

    [SetUp]
    public void SetUp()
    {
        LogAssert.ignoreFailingMessages = true;
        _allocatorState = new NetworkEntityAllocatorStateScope();
        _directory = Path.Combine(Path.GetTempPath(), "gateway-e2a-direct-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _object = new GameObject("GatewayZoneEventTransportAdapterDirectTests");
        _server = _object.AddComponent<Server>();
        _connector = _object.AddComponent<GatewayConnector>();
        Invoke(_server, "Awake");
        _server.NetManager.Stop();
        _server.NetManager.ChannelsCount = NetworkManagerBase.ZoneServerChannelCount;
        _server.NetManager.MtuDiscovery = false;
        _server.NetManager.MtuOverride = 0;
        _serverEventPolicy = new BoundedEventChannelPolicy(
            new BoundedEventChannelCapacity(2, 8),
            BoundedEventChannelPolicy.PacketHash<ZoneProgressEventTerminal2Packet>());
        _server.NetManager.ConfigureChannelThreeFragmentPolicy(_serverEventPolicy);
        var eventProcessor = new NetPacketProcessor();
        MethodInfo terminal = typeof(GatewayConnector).GetMethod("OnZoneProgressTerminal2", BindingFlags.Instance | BindingFlags.NonPublic);
        eventProcessor.SubscribeReusable<ZoneProgressEventTerminal2Packet, NetPeer>((packet, peer) => terminal.Invoke(_connector, new object[] { packet, peer }));
        typeof(NetworkManagerBase).GetMethod("ConfigureZoneEventProcessor", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(
            _server,
            new object[]
            {
                eventProcessor,
                BoundedEventChannelPolicy.PacketHash<ZoneProgressEventTerminal2Packet>(),
                BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>(),
            });
        Assert.That(_server.NetManager.Start(0), Is.True);
        Invoke(_connector, "Awake");
        Invoke(_connector, "Start");

        var registrar = _object.AddComponent<ZoneManagerRegistrar>();
        SetAutoProperty(registrar, "ZoneId", Zone);
        SetAutoProperty(registrar, "ZoneGeneration", 7L);
        _leases = new BlockingProvider();
        _runtime = new ZonePlacementOutboxRuntime(_leases, 2, 2, 65536);
        _host = new ZoneOutboxRuntimeHost(_runtime, new ZoneOutboxLifecycleRegistry(2));
        _host.AttachGatherPermits(new ZoneGatherPermitRegistry(_host, 2));
        _host.AttachSourceRetirement(new ZoneSourceRetirementCoordinator(_host, 2));
        SetField(_connector, "zoneOutboxMaximumActivePlacements", 2);
        var coordinator = new ZoneOutboxAdmissionCoordinator(_host, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 32768, TimeSpan.FromMinutes(5), 131072), 2);
        object adapter = CreateAdapter();
        CreateSender(adapter);
        SetField(_connector, "_registrar", registrar);
        SetField(_connector, "_outboxRuntimeHost", _host);
        SetField(_connector, "_outboxAdmission", coordinator);
        SetField(_connector, "_outboxEventTransport", adapter);
        _server.AddPacketHandler(_connector);
        NetworkEntitySpawner.EditorInstantiateOverride = (_, position, _, _, _, _) =>
        {
            var player = new GameObject("E2aDirectPlayer");
            player.transform.position = position;
            return Task.FromResult(player);
        };
    }

    [TearDown]
    public void TearDown()
    {
        NetworkEntitySpawner.EditorInstantiateOverride = null;
        GatewayConnector.GatherPermitControlRetryUtcNowForTests = null;
        GatewayConnector.SourceRetireAfterEntityRemovalForTests = null;
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        _controlQueueSaturationObserved = false;
        SetStaticField(typeof(GatewayConnector), "EditorBeforeOutboxCompositionPublishForTests", null);
        foreach (NetManager gateway in _gateways) gateway.Stop();
        _host?.Dispose();
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (_host != null && !_host.ShutdownCompleted && DateTime.UtcNow < deadline)
        {
            _host.DrainCompletions();
            Thread.Sleep(5);
        }
        if (_object != null) UnityEngine.Object.DestroyImmediate(_object);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        _allocatorState?.Dispose();
        LogAssert.ignoreFailingMessages = false;
    }

    [Test]
    public void AuthenticatedHelloJoinReadyCommitReceiptEventTerminalDurablyAdvancesToNext()
    {
        GatewayClient gateway = Connect();
        ClientJoin2Packet join = Join(11);

        Send(gateway.Peer, gateway.Processor, Committed(join));
        PumpUntilIdle(gateway);
        Assert.That(gateway.Receipts, Is.Empty, "pre-Ready commit cannot produce a receipt");

        Authenticate(gateway);
        Send(gateway.Peer, gateway.Processor, join);
        Pump(() => gateway.Ready.Exists(value => value.AdmissionAttemptId == join.AdmissionAttemptId), gateway);
        ZoneAdmissionCommitted2Packet wrong = Committed(join);
        wrong.ConsumerClaimId = Id(99);
        Send(gateway.Peer, gateway.Processor, wrong);
        PumpUntilIdle(gateway);
        Assert.That(gateway.Receipts, Is.Empty, "a wrong full tuple cannot produce a receipt");

        Send(gateway.Peer, gateway.Processor, Committed(join));
        Pump(() => gateway.Receipts.Count == 1, gateway);
        Assert.That(gateway.Receipts[0].AdmissionAttemptId, Is.EqualTo(join.AdmissionAttemptId));

        ZoneProgressEventRequest2Packet oversized = ValidRequest(join);
        oversized.SavedBytes = new byte[ZoneEventTransportPacketValidation.MaxSavedBytes + 1];
        int queuedBeforeOversize = ServerPeerFor(gateway).GetPacketsCountInReliableQueue(NetworkManagerBase.ZoneEventChannel, true);
        Assert.That(AdapterTryEnqueue(ServerPeerFor(gateway), oversized), Is.False, "oversized saved bytes must be rejected before the channel-3 enqueue");
        Assert.That(ServerPeerFor(gateway).GetPacketsCountInReliableQueue(NetworkManagerBase.ZoneEventChannel, true), Is.EqualTo(queuedBeforeOversize));

        Assert.That(_runtime.TrySubmitEvent(join.PlacementId, ZoneEventDraft.EnemyKilled("slime"), DateTime.UtcNow), Is.True);
        Pump(() => gateway.Events.Count == 1, gateway);
        ZoneProgressEventRequest2Packet first = gateway.Events[0];
        Assert.That(ZoneEventTransportPacketValidation.IsValid(first), Is.True);
        Assert.That(SerializedLength(first), Is.LessThanOrEqualTo(34 * 1024));
        SendEvent(gateway.Peer, gateway.EventProcessor, Terminal(first));
        Pump(() => _runtime.OutstandingTicketCount == 0, gateway);

        Assert.That(_runtime.TrySubmitEvent(join.PlacementId, ZoneEventDraft.EnemyKilled("goblin"), DateTime.UtcNow), Is.True);
        Pump(() => gateway.Events.Count == 2, gateway);
        Assert.That(gateway.Events[1].AttemptId, Is.Not.EqualTo(first.AttemptId), "the next durable record needs a new sender attempt");
    }


    [Test]
    public void GatherPermitControlQueueRetriesFairlyAfterSaturationAndRetiresOnSuccess()
    {
        DateTime now = new DateTime(2031, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        GatewayConnector.GatherPermitControlRetryUtcNowForTests = () => now;
        GatewayClient saturated = Connect(); GatewayClient available = Connect();
        Authenticate(saturated); Authenticate(available);
        ClientJoin2Packet first = Join(211); ClientJoin2Packet second = Join(231);
        Activate(saturated, first); Activate(available, second);
        NetPeer saturatedServerPeer = ServerPeerFor(saturated);
        SaturateControlQueueAtCapacityCheck(saturatedServerPeer, 'B');
        // Exercise the production handler with the real authenticated server-side peer while its
        // reverse reliable queue is full.  The client is deliberately not polled until retry.
        Invoke(_connector, "OnZoneGatherPermitRequest2", PermitRequest(first, 1), saturatedServerPeer);
        PumpConnectorOnlyUntil(() => _connector.GatherPermitControlRetryCountForTests == 1);
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        Assert.That(_connector.GatherPermitControlRetryCountForTests, Is.EqualTo(1));
        Assert.That(saturated.Grants, Is.Empty, "the saturated peer must retain its grant for bounded retry");

        Send(available.Peer, available.Processor, PermitRequest(second, 1));
        Pump(() => available.Grants.Count == 1, available);
        Assert.That(_connector.GatherPermitControlRetryCountForTests, Is.EqualTo(1), "one peer's full control queue cannot consume another peer's send turn");

        now = now.AddMilliseconds(100);
        Pump(() => saturated.Grants.Count == 1, saturated);
        Assert.That(_connector.GatherPermitControlRetryCountForTests, Is.EqualTo(0), "a successful retry must retire its bounded state");

        SaturateControlQueueAtCapacityCheck(saturatedServerPeer, 'R');
        Invoke(_connector, "OnZoneGatherPermitRelease2", PermitRelease(first, 1), saturatedServerPeer);
        PumpConnectorOnlyUntil(() => _connector.GatherPermitControlRetryCountForTests == 1);
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        Assert.That(saturated.ReleaseReceipts, Is.Empty, "the completion receipt also remains retryable while its control queue is full");
        now = now.AddSeconds(2);
        Pump(() => saturatedServerPeer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true) < 64, saturated);
        now = now.AddSeconds(2);
        Pump(() => saturated.ReleaseReceipts.Count == 1, saturated);
        Assert.That(_connector.GatherPermitControlRetryCountForTests, Is.EqualTo(0), "the successful receipt write retires the same bounded permit slot");
        Send(available.Peer, available.Processor, PermitRelease(second, 1));
        Pump(() => available.ReleaseReceipts.Count == 1, available);
    }

    [Test]
    public void NormalCloseReadyRoundRobinsPastAFullControlQueueAndEnqueueDoesNotReleaseCapacity()
    {
        DateTime now = new DateTime(2032, 4, 5, 6, 7, 8, DateTimeKind.Utc);
        GatewayConnector.GatherPermitControlRetryUtcNowForTests = () => now;
        _host.AttachNormalClose(new ZoneNormalCloseCoordinator(_host, 2));
        GatewayClient saturated = Connect(manual: true); GatewayClient available = Connect(); Authenticate(saturated); Authenticate(available);
        ClientJoin2Packet first = Join(611); ClientJoin2Packet second = Join(631); Activate(saturated, first); Activate(available, second);
        NetPeer firstServerPeer = ServerPeerFor(saturated); NetPeer secondServerPeer = ServerPeerFor(available);

        Invoke(_connector, "OnZoneNormalCloseBegin2", NormalBegin(first), firstServerPeer);
        Invoke(_connector, "OnZoneNormalCloseBegin2", NormalBegin(second), secondServerPeer);
        PumpHostOnlyUntil(() => _runtime.GetState(first.PlacementId) == ZonePlacementOutboxState.CloseEligible &&
            _runtime.GetState(second.PlacementId) == ZonePlacementOutboxState.CloseEligible);
        SaturateControlQueueAtCapacityCheck(firstServerPeer, 'N');
        DateTime saturationDeadline = DateTime.UtcNow.AddSeconds(3);
        while (!_controlQueueSaturationObserved && DateTime.UtcNow < saturationDeadline)
        {
            Invoke(_connector, "DrainRemoteOutboxAdmission");
            Thread.Sleep(2);
        }
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        object saturatedRetry = NormalCloseRetry(first.PlacementId);
        Assert.That(_controlQueueSaturationObserved, Is.True,
            "the production capacity check must have observed a real saturated reliable queue before rejecting Ready");
        Assert.That((DateTime)GetField(saturatedRetry, "NextSendUtc"), Is.EqualTo(now.AddMilliseconds(100)),
            "the rejected enqueue must retain the obligation and advance its retry deadline");
        Assert.That((int)GetField(saturatedRetry, "RetryExponent"), Is.EqualTo(1));
        Assert.That(((IDictionary)GetField(_connector, "_normalCloseControlRetryByPlacement")).Count, Is.EqualTo(2),
            "the rejected and successfully enqueued Ready obligations both remain retained");
        Assert.That(_host.NormalClose.CountForTests, Is.EqualTo(2), "neither a rejected nor successful transport enqueue releases an A slot");

        Pump(() => available.NormalReady.Count == 1, available);
        Assert.That(saturated.NormalReady, Is.Empty, "the full peer cannot receive Ready");
        Assert.That(_host.NormalClose.CountForTests, Is.EqualTo(2), "transport enqueue and an empty available queue cannot release either A slot");
        Assert.That(((IDictionary)GetField(_connector, "_normalCloseControlRetryByPlacement")).Count, Is.EqualTo(2));

        now = now.AddMilliseconds(100);
        Pump(() => saturated.NormalReady.Count == 1, saturated, available);
        Assert.That(saturated.NormalReady[0].PlacementId, Is.EqualTo(first.PlacementId));
        Assert.That(available.NormalReady[0].PlacementId, Is.EqualTo(second.PlacementId));
        Assert.That(_host.NormalClose.CountForTests, Is.EqualTo(2));
    }

    [Test]
    public void TransferRetirementAppliedRoundRobinsAndOnlyExactReceiptReleasesCapacity()
    {
        DateTime now=new DateTime(2032,4,5,6,7,8,DateTimeKind.Utc);GatewayConnector.GatherPermitControlRetryUtcNowForTests=()=>now;
        GatewayClient saturated=Connect(),available=Connect();Authenticate(saturated);Authenticate(available);
        ClientJoin2Packet first=Join(661),second=Join(681);Activate(saturated,first);Activate(available,second);
        PrepareSwitchRetirement(saturated,first);PrepareSwitchRetirement(available,second);
        Send(saturated.Peer,saturated.Processor,SourceRetire(first));Send(available.Peer,available.Processor,SourceRetire(second));
        Pump(()=>saturated.SourceReceipts.Count==1&&available.SourceReceipts.Count==1,saturated,available);
        ConfirmSourceRetirementWithoutDrainingControlUntil(
            () => ((IDictionary)GetField(_connector,"_transferDrainControlRetryByTransfer")).Count == 2,
            saturated,available);
        Assert.That(((IDictionary)GetField(_connector,"_transferDrainControlRetryByTransfer")).Count,Is.EqualTo(2));
        NetPeer saturatedServerPeer=ServerPeerFor(saturated);SaturateControlQueueAtCapacityCheck(saturatedServerPeer,'T');
        Invoke(_connector,"DrainRemoteOutboxAdmission");Invoke(_connector,"DrainRemoteOutboxAdmission");GatewayConnector.BeforeControlQueueCapacityCheckForTests=null;
        Pump(()=>available.Applied.Count==1,available);
        Assert.That(saturated.Applied,Is.Empty);Assert.That(_host.TransferDrain.Count,Is.EqualTo(2));
        now=now.AddMilliseconds(100);Pump(()=>saturated.Applied.Count==1,saturated,available);
        Assert.That(_host.TransferDrain.Count,Is.EqualTo(2),"queue acceptance cannot release an AppliedPending slot");
        ZoneTransferRetirementAppliedReceipt2Packet wrong=AppliedReceipt(saturated.Applied[0]);wrong.AppliedId=Id(99999);wrong.Mac=ZoneTransferOrchestrationCanonical.Sign(wrong,_transferKey);
        Send(saturated.Peer,saturated.Processor,wrong);PumpUntilIdle(saturated,available);Assert.That(_host.TransferDrain.Count,Is.EqualTo(2));
        Send(saturated.Peer,saturated.Processor,AppliedReceipt(saturated.Applied[0]));PumpUntilIdle(saturated,available);Assert.That(_host.TransferDrain.Count,Is.EqualTo(1));
        Send(available.Peer,available.Processor,AppliedReceipt(available.Applied[0]));PumpUntilIdle(saturated,available);Assert.That(_host.TransferDrain.Count,Is.Zero);
    }

    [Test]
    public void OrdinaryRetirementAppliedRoundRobinsPastAFullQueueAndOnlyExactReceiptsReleaseCapacity()
    {
        DateTime now=new DateTime(2032,4,5,6,7,8,DateTimeKind.Utc);GatewayConnector.GatherPermitControlRetryUtcNowForTests=()=>now;
        _host.AttachNormalClose(new ZoneNormalCloseCoordinator(_host,2));
        GatewayClient saturated=Connect(),available=Connect();Authenticate(saturated);Authenticate(available);
        ClientJoin2Packet first=Join(701),second=Join(721);Activate(saturated,first);Activate(available,second);
        Send(saturated.Peer,saturated.Processor,NormalBegin(first,971));Send(available.Peer,available.Processor,NormalBegin(second,972));
        Pump(()=>saturated.NormalReady.Count==1&&available.NormalReady.Count==1,saturated,available);
        Send(saturated.Peer,saturated.Processor,SourceRetire(first,"Close",971));Send(available.Peer,available.Processor,SourceRetire(second,"Close",972));
        Pump(()=>saturated.SourceReceipts.Count==1&&available.SourceReceipts.Count==1,saturated,available);
        ConfirmSourceRetirementWithoutDrainingControlUntil(
            () => _connector.NormalRetirementAppliedRetryCountForTests == 2,saturated,available);
        Assert.That(_connector.NormalRetirementAppliedRetryCountForTests,Is.EqualTo(2));
        Assert.That(_host.SourceRetirement.ObligationCountForTests,Is.EqualTo(2));

        NetPeer saturatedPeer=ServerPeerFor(saturated);SaturateControlQueueAtCapacityCheck(saturatedPeer,'A');
        Invoke(_connector,"DrainRemoteOutboxAdmission");Invoke(_connector,"DrainRemoteOutboxAdmission");
        GatewayConnector.BeforeControlQueueCapacityCheckForTests=null;
        Pump(()=>available.NormalApplied.Count==1,available);
        Assert.That(saturated.NormalApplied,Is.Empty);
        Assert.That(_host.SourceRetirement.ObligationCountForTests,Is.EqualTo(2),"queue acceptance cannot release either ordinary AppliedPending slot");
        now=now.AddMilliseconds(100);Pump(()=>saturated.NormalApplied.Count==1,saturated,available);

        ZoneNormalRetirementAppliedReceipt2Packet wrong=NormalAppliedReceipt(saturated.NormalApplied[0]);wrong.AppliedId=Id(99999);
        Send(saturated.Peer,saturated.Processor,wrong);PumpUntilIdle(saturated,available);
        Assert.That(_host.SourceRetirement.ObligationCountForTests,Is.EqualTo(2));
        Send(saturated.Peer,saturated.Processor,NormalAppliedReceipt(saturated.NormalApplied[0]));
        Pump(()=>_host.SourceRetirement.ObligationCountForTests==1,saturated,available);
        Send(available.Peer,available.Processor,NormalAppliedReceipt(available.NormalApplied[0]));
        Pump(()=>_host.SourceRetirement.ObligationCountForTests==0&&_connector.NormalRetirementAppliedRetryCountForTests==0,saturated,available);
    }

    [TestCase(0)]
    [TestCase(int.MinValue)]
    public void SourceRetireEntityRemovalFaultAbortsWithoutReceiptThenRetriesFrozenEntityCleanup(int frozenEntityId)
    {
        GatewayClient gateway = Connect(); Authenticate(gateway); ClientJoin2Packet join = Join(281); Activate(gateway, join);
        int entityId = ReassignSessionEntity(join.SessionId, frozenEntityId);
        PrepareSwitchRetirement(gateway, join);
        GatewayConnector.SourceRetireAfterEntityRemovalForTests = () => throw new IOException("injected after entity map removal");
        Send(gateway.Peer, gateway.Processor, SourceRetire(join));
        Pump(() => SessionEntityCount() == 0, gateway);
        Assert.That(gateway.SourceReceipts, Is.Empty, "abort before remaining cleanup must not create a receipt");
        Assert.That(SessionEntityCount(), Is.EqualTo(0), "the injected fault occurs after the session map was removed");
        Assert.That(EntitySessionCount(), Is.EqualTo(1), "the frozen entity still needs reverse-index cleanup");
        Assert.That(NetworkEntityManager.GetEntity(entityId), Is.Not.Null, "the frozen entity must remain available for the retry");
        Assert.That(_leases.DisposeCount, Is.EqualTo(0),
            "physical retirement hands the lease to the durable metadata obligation until Confirmed");

        ClientJoin2Packet newer = Join(286);
        newer.SessionId = join.SessionId; newer.UserId = join.UserId; newer.AuthSessionId = join.AuthSessionId; newer.SessionEpoch = join.SessionEpoch;
        newer.ConsumerEpoch = join.ConsumerEpoch + 1; newer.GatewayInstanceId = join.GatewayInstanceId; newer.RoutingOwnerFencingToken = join.RoutingOwnerFencingToken + 1;
        int readyCount = gateway.Ready.Count;
        Send(gateway.Peer, gateway.Processor, newer); PumpUntilIdle(gateway);
        Assert.That(gateway.Ready.Count, Is.EqualTo(readyCount), "the same session cannot admit a new C2 while its old local leave is unfinished");

        int foreignEntityId = entityId == 0 ? 1 : 0;
        var foreignEntity = new GameObject("SourceRetireForcedReplacement");
        IDictionary sessionEntities = (IDictionary)GetField(_connector, "_sessionEntities");
        IDictionary entitySessions = (IDictionary)GetField(_connector, "_entitySessions");
        IDictionary sessionGateways = (IDictionary)GetField(_connector, "_sessionGateways");
        IDictionary joinVersions = (IDictionary)GetField(_connector, "_sessionJoinVersions");
        IDictionary reportedHealth = (IDictionary)GetField(_connector, "_reportedHealth");
        NetworkEntityManager.RegisterEntity(foreignEntityId, foreignEntity);
        sessionEntities[join.SessionId] = foreignEntityId; entitySessions[foreignEntityId] = join.SessionId;
        sessionGateways[join.SessionId] = ServerPeerFor(gateway); joinVersions[join.SessionId] = 999; reportedHealth[foreignEntityId] = 71;
        GatewayConnector.SourceRetireAfterEntityRemovalForTests = null;
        PumpUntilIdle(gateway);
        Assert.That(gateway.SourceReceipts, Is.Empty, "a forced replacement entity must make the old cleanup abort without effects");
        Assert.That(sessionEntities[join.SessionId], Is.EqualTo(foreignEntityId));
        Assert.That(entitySessions[foreignEntityId], Is.EqualTo(join.SessionId));
        Assert.That(sessionGateways.Contains(join.SessionId), Is.True);
        Assert.That(joinVersions[join.SessionId], Is.EqualTo(999));
        Assert.That(reportedHealth[foreignEntityId], Is.EqualTo(71));
        Assert.That(NetworkEntityManager.GetEntity(foreignEntityId), Is.SameAs(foreignEntity));
        sessionEntities.Remove(join.SessionId); entitySessions.Remove(foreignEntityId); sessionGateways.Remove(join.SessionId); joinVersions.Remove(join.SessionId); reportedHealth.Remove(foreignEntityId);
        NetworkEntityManager.RemoveEntity(foreignEntityId, recycle: false);
        if (foreignEntity != null) UnityEngine.Object.DestroyImmediate(foreignEntity);
        int completedCleanupPasses = 0;
        GatewayConnector.SourceRetireAfterEntityRemovalForTests = () => completedCleanupPasses++;
        Pump(() => gateway.SourceReceipts.Count == 1, gateway);
        Assert.That(completedCleanupPasses, Is.EqualTo(1),
            "ReceiptReady delivery must not repeat the already completed local leave after a cleanup retry");
        Assert.That(_connector.SourceRetireControlRetryCountForTests, Is.EqualTo(1));
        Assert.That(EntitySessionCount(), Is.EqualTo(0));
        Assert.That(NetworkEntityManager.GetEntity(entityId), Is.Null);
        Assert.That(_leases.DisposeCount, Is.EqualTo(0),
            "receipt delivery retains metadata ownership until the confirmed Applied response exists");
        ConfirmEachRetriedSourceReceiptUntil(() => gateway.Applied.Count == 1,gateway);
        Assert.That(_leases.DisposeCount, Is.EqualTo(1));
        Send(gateway.Peer, gateway.Processor, AppliedReceipt(gateway.Applied[0]));
        Pump(() => _host.SourceRetirement.ObligationCountForTests == 0 && _host.TransferDrain.Count == 0 &&
            _connector.SourceRetireControlRetryCountForTests == 0, gateway);
        Assert.That(completedCleanupPasses, Is.EqualTo(1),
            "confirmation and Applied delivery cannot repeat the exact local cleanup");
    }

    [TestCase(false, "Close")]
    [TestCase(true, "Switch")]
    public void SourceRetirementReasonControlsActiveInitialAdmissionLeave(bool switchRetirement, string expectedReason)
    {
        GatewayClient gateway = Connect(); Authenticate(gateway); ClientJoin2Packet join = Join(291);
        Activate(gateway, join);
        int entityId = SessionEntityId(join.SessionId);
        int localLeavePasses = 0;
        GatewayConnector.SourceRetireAfterEntityRemovalForTests = () => localLeavePasses++;
        if (switchRetirement)
        {
            PrepareSwitchRetirement(gateway, join);
        }
        else
        {
            _host.AttachNormalClose(new ZoneNormalCloseCoordinator(_host, 2));
            Send(gateway.Peer, gateway.Processor, NormalBegin(join, 971));
            Pump(() => gateway.NormalReady.Count == 1, gateway);
        }
        Send(gateway.Peer, gateway.Processor, SourceRetire(join, switchRetirement ? "Switch" : "Close"));
        Pump(() => gateway.SourceReceipts.Count == 1, gateway);

        Assert.That(gateway.SourceReceipts[0].RetirementReason, Is.EqualTo(expectedReason));
        Assert.That(localLeavePasses, Is.EqualTo(1),
            "the ReceiptReady delivery claim reports the stable receipt without repeating local leave");
        Assert.That(NetworkEntityManager.GetEntity(entityId), Is.Null);
        Assert.That(FreeLocalIdsContains(entityId), Is.EqualTo(!switchRetirement), "only Close returns the source-owned local id to the allocator");
        ConfirmEachRetriedSourceReceiptUntil(
            () => switchRetirement ? gateway.Applied.Count == 1 : gateway.NormalApplied.Count == 1,gateway);
        if (switchRetirement)
        {
            Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.Zero,
                "Confirmed transfers the obligation out of the source-retirement ledger");
            Assert.That(_host.TransferDrain.Count, Is.EqualTo(1),
                "transfer Applied transport retains the transferred drain obligation until its exact receipt");
            Send(gateway.Peer, gateway.Processor, AppliedReceipt(gateway.Applied[0]));
            Pump(() => _host.TransferDrain.Count == 0, gateway);
        }
        else
        {
            Assert.That(_host.SourceRetirement.ObligationCountForTests,Is.EqualTo(1));
            Send(gateway.Peer,gateway.Processor,NormalAppliedReceipt(gateway.NormalApplied[0]));
            Pump(() => _host.SourceRetirement.ObligationCountForTests == 0, gateway);
        }
    }

    [Test]
    public void OrdinaryAppliedSurvivesGatewayPeerLossAndOnlyExactReceiptReleasesItsSlot()
    {
        DateTime now=new DateTime(2032,3,4,5,6,7,DateTimeKind.Utc);
        GatewayConnector.GatherPermitControlRetryUtcNowForTests=()=>now;
        GatewayClient gateway=Connect();Authenticate(gateway);ClientJoin2Packet join=Join(294);Activate(gateway,join);
        _host.AttachNormalClose(new ZoneNormalCloseCoordinator(_host,2));
        Send(gateway.Peer,gateway.Processor,NormalBegin(join,971));Pump(()=>gateway.NormalReady.Count==1,gateway);
        Send(gateway.Peer,gateway.Processor,SourceRetire(join,"Close"));Pump(()=>gateway.SourceReceipts.Count==1,gateway);
        ConfirmSourceRetirementWithoutDrainingControlUntil(
            () => _connector.NormalRetirementAppliedRetryCountForTests==1,gateway);
        Pump(()=>gateway.NormalApplied.Count==1,gateway);
        ZoneNormalRetirementApplied2Packet first=gateway.NormalApplied[0];
        Assert.That(_host.SourceRetirement.ObligationCountForTests,Is.EqualTo(1));
        Assert.That(_connector.NormalRetirementAppliedRetryCountForTests,Is.EqualTo(1));

        DateTime deadlineBeforeReplay=_connector.NormalRetirementAppliedNextSendUtcForTests(first.PlacementId);
        int exponentBeforeReplay=_connector.NormalRetirementAppliedRetryExponentForTests(first.PlacementId);
        Invoke(_connector,"OnZoneRegisterAck",new ZoneRegisterAckPacket{Accepted=true},ServerPeerFor(gateway));
        Assert.That(_connector.NormalRetirementAppliedNextSendUtcForTests(first.PlacementId),Is.EqualTo(deadlineBeforeReplay));
        Assert.That(_connector.NormalRetirementAppliedRetryExponentForTests(first.PlacementId),Is.EqualTo(exponentBeforeReplay));

        GatewayClient foreign=Connect();Authenticate(foreign);
        Send(foreign.Peer,foreign.Processor,SourceConfirm(gateway.SourceReceipts[0]));PumpUntilIdle(gateway,foreign);
        Assert.That(foreign.NormalApplied,Is.Empty,"a different live Gateway cannot steal the source retirement binding");

        NetPeer oldServerPeer=ServerPeerFor(gateway);
        gateway.Peer.Disconnect();Pump(()=>GatewayPeerCount()==1,gateway,foreign);
        Invoke(_connector,"OnNormalRetirementAppliedReceipt2",NormalAppliedReceipt(first),oldServerPeer);
        Assert.That(_host.SourceRetirement.ObligationCountForTests,Is.EqualTo(1));

        foreign.Peer.Disconnect();Pump(()=>GatewayPeerCount()==0,foreign);

        GatewayClient rebound=Connect();Authenticate(rebound);
        Invoke(_connector,"OnZoneRegisterAck",new ZoneRegisterAckPacket{Accepted=true},ServerPeerFor(rebound));
        Pump(()=>rebound.NormalApplied.Count==1,rebound);
        Assert.That(rebound.NormalApplied[0].AppliedId,Is.EqualTo(first.AppliedId));
        Assert.That(rebound.NormalApplied[0].SourceRetireReceiptId,Is.EqualTo(first.SourceRetireReceiptId));
        ZoneNormalRetirementAppliedReceipt2Packet wrong=NormalAppliedReceipt(first);wrong.SourceRetireReceiptId=Id(999);
        Send(rebound.Peer,rebound.Processor,wrong);PumpUntilIdle(rebound);
        Assert.That(_host.SourceRetirement.ObligationCountForTests,Is.EqualTo(1));
        Send(rebound.Peer,rebound.Processor,NormalAppliedReceipt(first));
        Pump(()=>_host.SourceRetirement.ObligationCountForTests==0&&_connector.NormalRetirementAppliedRetryCountForTests==0,rebound);
    }

    [Test]
    public void UnsignedTransferJoinCannotCommitOrReachSourceRetirement()
    {
        GatewayClient gateway = Connect(); Authenticate(gateway); ClientJoin2Packet join = Join(291);
        join.AdmissionPurpose = "Transfer"; join.TransferId = Id(1291);
        Send(gateway.Peer, gateway.Processor, join);
        PumpUntilIdle(gateway);
        Assert.That(gateway.Ready.Exists(value => value.AdmissionAttemptId == join.AdmissionAttemptId), Is.False,
            "an unsigned Transfer Join remains one tentative obligation and cannot publish Ready");
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(1));
        Send(gateway.Peer, gateway.Processor, Committed(join));
        PumpUntilIdle(gateway);
        Assert.That(gateway.Receipts, Is.Empty);
        Assert.That(_host.Lifecycle.Count, Is.EqualTo(0));
        Assert.That(EntitySessionCount(), Is.EqualTo(0));

        Send(gateway.Peer, gateway.Processor, SourceRetire(join));
        PumpUntilIdle(gateway);
        Assert.That(gateway.SourceReceipts, Is.Empty);
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(0));
        Send(gateway.Peer, gateway.Processor, Cancel(join));
        Pump(() => PendingRemoteJoinCount() == 0, gateway);
    }

    [Test]
    public void SourceRetirementWithoutOwnedEntityDoesNotTouchAnotherSessionEntityZero()
    {
        GatewayClient gateway = Connect(); Authenticate(gateway); ClientJoin2Packet join = Join(296); Activate(gateway, join);
        _host.AttachNormalClose(new ZoneNormalCloseCoordinator(_host, 2));
        Send(gateway.Peer, gateway.Processor, NormalBegin(join, 971));
        Pump(() => gateway.NormalReady.Count == 1, gateway);
        var other = new GameObject("SourceRetireOtherEntityZero");
        IDictionary sessions = (IDictionary)GetField(_connector, "_sessionEntities");
        IDictionary entities = (IDictionary)GetField(_connector, "_entitySessions");
        IDictionary health = (IDictionary)GetField(_connector, "_reportedHealth");
        const string otherSession = "other-session";
        try
        {
            int removedEntityId = (int)sessions[join.SessionId];
            sessions.Remove(join.SessionId); entities.Remove(removedEntityId); health.Remove(removedEntityId);
            NetworkEntityManager.RemoveEntity(removedEntityId, recycle: false);
            Assert.That(NetworkEntityManager.GetEntity(0), Is.Null);
            NetworkEntityManager.RegisterEntity(0, other);
            sessions[otherSession] = 0; entities[0] = otherSession; health[0] = 73;
            Assert.That(_runtime.GetState(join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.CloseEligible));
            Send(gateway.Peer, gateway.Processor, SourceRetire(join, "Close"));
            Pump(() => gateway.SourceReceipts.Count == 1, gateway);

            Assert.That(NetworkEntityManager.GetEntity(0), Is.SameAs(other));
            Assert.That(sessions[otherSession], Is.EqualTo(0));
            Assert.That(entities[0], Is.EqualTo(otherSession));
            Assert.That(health[0], Is.EqualTo(73));
            ConfirmEachRetriedSourceReceiptUntil(() => gateway.NormalApplied.Count == 1, gateway);
            Send(gateway.Peer,gateway.Processor,NormalAppliedReceipt(gateway.NormalApplied[0]));
            Pump(() => _host.SourceRetirement.ObligationCountForTests == 0, gateway);
        }
        finally
        {
            sessions.Remove(otherSession); entities.Remove(0); health.Remove(0);
            NetworkEntityManager.RemoveEntity(0, recycle: false);
            if (other != null) UnityEngine.Object.DestroyImmediate(other);
        }
    }

    [Test]
    public void SourceRetireRetriesFairlyBacksOffUntilConfirmAndRebindsExactReceiptAfterDisconnect()
    {
        DateTime now = new DateTime(2031, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        GatewayConnector.GatherPermitControlRetryUtcNowForTests = () => now;
        GatewayClient saturated = Connect(); GatewayClient available = Connect();
        Authenticate(saturated); Authenticate(available);
        ClientJoin2Packet first = Join(301); ClientJoin2Packet second = Join(321);
        Activate(saturated, first); Activate(available, second);
        PrepareSwitchRetirement(saturated, first);
        PrepareSwitchRetirement(available, second);

        NetPeer saturatedServerPeer = ServerPeerFor(saturated);
        SaturateControlQueueAtCapacityCheck(saturatedServerPeer, 'S');
        Assert.That(saturatedServerPeer.ConnectionState, Is.EqualTo(ConnectionState.Connected));
        Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(0), "sealed sources must have no admitted runtime ticket before retirement");
        Assert.That(_host.GatherPermits.ActiveCountForPlacement(first.PlacementId), Is.EqualTo(0));

        ZoneSourceRetire2Packet firstRequest = SourceRetire(first);
        ZoneSourceRetire2Packet invalidReason = SourceRetire(first); invalidReason.RetirementReason = "switch";
        Invoke(_connector, "OnZoneSourceRetire2", invalidReason, saturatedServerPeer);
        invalidReason.RetirementReason = "Unknown";
        Invoke(_connector, "OnZoneSourceRetire2", invalidReason, saturatedServerPeer);
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(0));
        Assert.That(_connector.SourceRetireControlRetryCountForTests, Is.EqualTo(0));
        Assert.That(_runtime.GetState(first.PlacementId), Is.EqualTo(ZonePlacementOutboxState.CloseEligible));
        Invoke(_connector, "OnZoneSourceRetire2", firstRequest, saturatedServerPeer);
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        Assert.That(_connector.SourceRetireControlRetryCountForTests, Is.EqualTo(1), "the saturated source retains its frozen transport binding");
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1));
        Send(available.Peer, available.Processor, SourceRetire(second));
        Pump(() => available.SourceReceipts.Exists(value => value.PlacementId == second.PlacementId), available);
        Assert.That(saturated.SourceReceipts, Is.Empty, "one saturated peer cannot consume the other placement's send turn");
        Assert.That(_connector.SourceRetireControlRetryCountForTests, Is.EqualTo(2));
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(2));

        ConfirmSourceRetirementWithoutDrainingControlUntil(
            () => ((IDictionary)GetField(_connector,"_transferDrainControlRetryByTransfer")).Count==1,available);
        Pump(() => available.Applied.Exists(value => value.SourcePlacementId == second.PlacementId),available);
        ZoneTransferRetirementApplied2Packet secondApplied=available.Applied.Find(value=>value.SourcePlacementId==second.PlacementId);
        Send(available.Peer,available.Processor,AppliedReceipt(secondApplied));
        Pump(() => _host.SourceRetirement.ObligationCountForTests == 1 && _host.TransferDrain.Count == 1 &&
            _connector.SourceRetireControlRetryCountForTests == 1, available);

        now = now.AddMilliseconds(100);
        Pump(() => saturated.SourceReceipts.Exists(value => value.PlacementId == first.PlacementId), saturated);
        ZoneSourceRetireReceipt2Packet firstReceipt = saturated.SourceReceipts.Find(value => value.PlacementId == first.PlacementId);
        DateTime secondDeadline = now.AddMilliseconds(200);
        Assert.That(_connector.SourceRetireNextSendUtcForTests(first.PlacementId), Is.EqualTo(secondDeadline));
        Assert.That(_connector.SourceRetireRetryExponentForTests(first.PlacementId), Is.EqualTo(2));
        PumpUntilIdle(saturated);
        Assert.That(_connector.SourceRetireNextSendUtcForTests(first.PlacementId), Is.EqualTo(secondDeadline), "a successful transport enqueue waits for its next semantic retry deadline");
        Assert.That(_connector.SourceRetireRetryExponentForTests(first.PlacementId), Is.EqualTo(2));
        now = now.AddMilliseconds(199);
        PumpUntilIdle(saturated);
        Assert.That(_connector.SourceRetireNextSendUtcForTests(first.PlacementId), Is.EqualTo(secondDeadline), "backoff grows to 200ms after the first scheduled attempt");
        now = now.AddMilliseconds(1);
        Pump(() => _connector.SourceRetireRetryExponentForTests(first.PlacementId) == 3, saturated);
        Assert.That(_connector.SourceRetireNextSendUtcForTests(first.PlacementId), Is.EqualTo(now.AddMilliseconds(400)));
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1), "transport success alone cannot release the obligation");

        saturated.Peer.Disconnect();
        Pump(() => GatewayPeerCount() == 1, saturated, available);
        GatewayClient replacement = Connect(); Authenticate(replacement);
        Send(replacement.Peer, replacement.Processor, firstRequest);
        Pump(() => replacement.SourceReceipts.Exists(value => value.PlacementId == first.PlacementId), replacement, available);
        ZoneSourceRetireReceipt2Packet replay = replacement.SourceReceipts.Find(value => value.PlacementId == first.PlacementId);
        Assert.That(replay.ReceiptId, Is.EqualTo(firstReceipt.ReceiptId));

        NetPeer replacementServerPeer = ServerPeerFor(replacement);
        DateTime duplicateDeadline = _connector.SourceRetireNextSendUtcForTests(first.PlacementId);
        int duplicateExponent = _connector.SourceRetireRetryExponentForTests(first.PlacementId);
        for (int index = 0; index != 128; index++) Invoke(_connector, "OnZoneSourceRetire2", firstRequest, replacementServerPeer);
        Assert.That(_connector.SourceRetireControlRetryCountForTests, Is.EqualTo(1));
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1));
        Assert.That(_connector.SourceRetireNextSendUtcForTests(first.PlacementId), Is.EqualTo(duplicateDeadline));
        Assert.That(_connector.SourceRetireRetryExponentForTests(first.PlacementId), Is.EqualTo(duplicateExponent));
        PumpUntilIdle(replacement, available);
        Assert.That(_connector.SourceRetireNextSendUtcForTests(first.PlacementId), Is.EqualTo(duplicateDeadline), "same-peer duplicate floods cannot reset the pending semantic backoff");
        Assert.That(_connector.SourceRetireRetryExponentForTests(first.PlacementId), Is.EqualTo(duplicateExponent));

        Invoke(_connector, "OnZoneSourceRetireConfirm2", SourceConfirm(replay), saturatedServerPeer);
        ZoneSourceRetireConfirm2Packet wrong = SourceConfirm(replay); wrong.ReceiptId = Id(999);
        Send(replacement.Peer, replacement.Processor, wrong); PumpUntilIdle(replacement, available);
        wrong = SourceConfirm(replay); wrong.RetirementReason = "Close";
        Send(replacement.Peer, replacement.Processor, wrong); PumpUntilIdle(replacement, available);
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1), "stale peers and wrong receipt echoes have no effect");
        ConfirmSourceRetirementWithoutDrainingControlUntil(
            () => ((IDictionary)GetField(_connector,"_transferDrainControlRetryByTransfer")).Count==1,replacement);
        Pump(() => replacement.Applied.Exists(value=>value.SourcePlacementId==first.PlacementId),replacement);
        Send(replacement.Peer,replacement.Processor,
            AppliedReceipt(replacement.Applied.Find(value=>value.SourcePlacementId==first.PlacementId)));
        Pump(() => _host.SourceRetirement.ObligationCountForTests == 0 && _host.TransferDrain.Count == 0 &&
            _connector.SourceRetireControlRetryCountForTests == 0, replacement, available);
    }

    [Test]
    public void SourceRetireConfirmedCacheDoesNotBlockSameSessionNewerConsumerAdmissionAndRetirement()
    {
        GatewayClient gateway = Connect(); Authenticate(gateway); ClientJoin2Packet first = Join(341); Activate(gateway, first);
        PrepareSwitchRetirement(gateway, first);
        Send(gateway.Peer, gateway.Processor, SourceRetire(first));
        Pump(() => gateway.SourceReceipts.Exists(value => value.PlacementId == first.PlacementId), gateway);
        ZoneSourceRetireReceipt2Packet firstReceipt = gateway.SourceReceipts.Find(value => value.PlacementId == first.PlacementId);
        ConfirmEachRetriedSourceReceiptUntil(
            () => gateway.Applied.Exists(value=>value.SourcePlacementId==first.PlacementId),gateway);
        Send(gateway.Peer,gateway.Processor,
            AppliedReceipt(gateway.Applied.Find(value=>value.SourcePlacementId==first.PlacementId)));
        Pump(() => _host.SourceRetirement.ObligationCountForTests == 0 && _host.TransferDrain.Count == 0 &&
            _connector.SourceRetireControlRetryCountForTests == 0, gateway);

        NetPeer oldServerPeer = ServerPeerFor(gateway);
        gateway.Peer.Disconnect(); Pump(() => GatewayPeerCount() == 0, gateway);
        GatewayClient replacement = Connect(); Authenticate(replacement);
        Send(replacement.Peer, replacement.Processor, SourceRetire(first));
        Pump(() => replacement.SourceReceipts.Count == 1, replacement);
        ZoneSourceRetireReceipt2Packet replay = replacement.SourceReceipts[0];
        Assert.That(replay.ReceiptId, Is.EqualTo(firstReceipt.ReceiptId));
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(0));
        Assert.That(_host.SourceRetirement.ConfirmedCountForTests, Is.EqualTo(1));
        Assert.That(_connector.SourceRetireControlRetryCountForTests, Is.EqualTo(0), "an already confirmed replay cannot consume an unconfirmed retry slot");
        Invoke(_connector, "OnZoneSourceRetireConfirm2", SourceConfirm(replay), oldServerPeer);
        Assert.That(_host.SourceRetirement.ConfirmedCountForTests, Is.EqualTo(1));
        ZoneSourceRetireConfirm2Packet wrongReplay = SourceConfirm(replay); wrongReplay.RetirementReason = "Close";
        Send(replacement.Peer, replacement.Processor, wrongReplay); PumpUntilIdle(replacement);
        Assert.That(_connector.SourceRetireControlRetryCountForTests, Is.EqualTo(0));
        Send(replacement.Peer, replacement.Processor, SourceConfirm(replay));
        Pump(() => _connector.SourceRetireControlRetryCountForTests == 0, replacement);
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(0));
        Assert.That(_host.SourceRetirement.ConfirmedCountForTests, Is.EqualTo(1));

        ClientJoin2Packet newer = Join(361);
        newer.SessionId = first.SessionId; newer.UserId = first.UserId; newer.AuthSessionId = first.AuthSessionId; newer.SessionEpoch = first.SessionEpoch;
        newer.ConsumerEpoch = first.ConsumerEpoch + 1; newer.GatewayInstanceId = first.GatewayInstanceId; newer.RoutingOwnerFencingToken = first.RoutingOwnerFencingToken + 1;
        Activate(replacement, newer);
        PrepareSwitchRetirement(replacement, newer);
        Send(replacement.Peer, replacement.Processor, SourceRetire(newer));
        Pump(() => replacement.SourceReceipts.Exists(value => value.PlacementId == newer.PlacementId), replacement);
        ConfirmEachRetriedSourceReceiptUntil(
            () => replacement.Applied.Exists(value=>value.SourcePlacementId==newer.PlacementId),replacement);
        Send(replacement.Peer,replacement.Processor,
            AppliedReceipt(replacement.Applied.Find(value=>value.SourcePlacementId==newer.PlacementId)));
        Pump(() => _host.SourceRetirement.ObligationCountForTests == 0 && _host.TransferDrain.Count == 0, replacement);
    }

    [Test]
    public void SourceRetirePermitRetryRemovesReconciledSenderBeforeLifecycleRelease()
    {
        GatewayClient gateway = Connect(); Authenticate(gateway); ClientJoin2Packet join = Join(381); Activate(gateway, join);
        ZoneOutboxEventSender sender = (ZoneOutboxEventSender)GetField(_connector, "_outboxEventSender");
        bool permitsThrow = true; bool permitsReady = false;
        _host.SourceRetirement.RetirePermitsForTests = _ => { if (permitsThrow) throw new IOException("injected permit cleanup fault"); return permitsReady; };
        PrepareSwitchRetirement(gateway, join);
        Send(gateway.Peer, gateway.Processor, SourceRetire(join));
        Pump(() => _runtime.GetState(join.PlacementId) == ZonePlacementOutboxState.Closed, gateway);
        PumpUntilIdle(gateway);
        Assert.That(_host.Lifecycle.Count, Is.EqualTo(1), "permit refusal keeps admission occupied");
        Assert.That(sender.InflightCount, Is.EqualTo(1), "permit cleanup fault keeps the lifecycle-derived sender entry");
        Assert.That(gateway.SourceReceipts, Is.Empty);
        Assert.That(_leases.DisposeCount, Is.EqualTo(0),
            "a permit-cleanup fault retains the detached metadata lease");

        permitsThrow = false;
        PumpUntilIdle(gateway);
        Assert.That(_host.Lifecycle.Count, Is.EqualTo(1));
        Assert.That(sender.InflightCount, Is.EqualTo(1));
        permitsReady = true;
        Pump(() => gateway.SourceReceipts.Exists(value => value.PlacementId == join.PlacementId), gateway);
        Assert.That(_host.Lifecycle.Count, Is.EqualTo(0));
        Assert.That(sender.InflightCount, Is.EqualTo(0), "final lifecycle release cannot leave a regenerated sender orphan");
        Assert.That(_leases.DisposeCount, Is.EqualTo(0),
            "permit cleanup completion still retains metadata ownership until Confirmed");
        ConfirmEachRetriedSourceReceiptUntil(
            () => gateway.Applied.Exists(value=>value.SourcePlacementId==join.PlacementId),gateway);
        Assert.That(_leases.DisposeCount,Is.EqualTo(1));
        Send(gateway.Peer,gateway.Processor,
            AppliedReceipt(gateway.Applied.Find(value=>value.SourcePlacementId==join.PlacementId)));
        Pump(() => _host.SourceRetirement.ObligationCountForTests == 0 && _host.TransferDrain.Count == 0, gateway);
    }

    [Test]
    public void GatherPermitRequiresCurrentSessionOwnerAndReauthUpdatesOnlyTheDestination()
    {
        GatewayClient owner = Connect(); GatewayClient other = Connect();
        Authenticate(owner); Authenticate(other);
        ClientJoin2Packet join = Join(251); Activate(owner, join);
        ZoneGatherPermitRequest2Packet request = PermitRequest(join, 1);
        Send(other.Peer, other.Processor, request);
        PumpUntilIdle(owner, other);
        Assert.That(other.Grants, Is.Empty, "another authenticated gateway cannot replay the frozen tuple while it is not the session owner");

        Send(other.Peer, other.Processor, Committed(join));
        Pump(() => other.Receipts.Count == 1, owner, other);
        Send(owner.Peer, owner.Processor, request);
        PumpUntilIdle(owner, other);
        Assert.That(owner.Grants, Is.Empty, "the former owner has no permit effect after exact current-owner reauthentication");
        Send(other.Peer, other.Processor, request);
        Pump(() => other.Grants.Count == 1, owner, other);
        Assert.That(other.Grants[0].PermitId, Is.EqualTo(request.PermitId));
        Send(owner.Peer, owner.Processor, PermitRelease(join, 1));
        PumpUntilIdle(owner, other);
        Assert.That(owner.ReleaseReceipts, Is.Empty, "the former owner cannot release an active permit after current-owner reauthentication");
        Assert.That(other.ReleaseReceipts, Is.Empty, "an old-owner release leaves the active permit held without a receipt");
        Send(other.Peer, other.Processor, PermitRelease(join, 1));
        Pump(() => other.ReleaseReceipts.Count == 1, owner, other);
    }


    [Test]
    public void GatherPermitReleaseReceiptSupersedesUnsentGrantAfterCurrentOwnerChanges()
    {
        DateTime now = new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        GatewayConnector.GatherPermitControlRetryUtcNowForTests = () => now;
        GatewayClient oldGateway = Connect(); GatewayClient reauthenticated = Connect();
        Authenticate(oldGateway); Authenticate(reauthenticated);
        ClientJoin2Packet join = Join(271); Activate(oldGateway, join);
        NetPeer oldServerPeer = ServerPeerFor(oldGateway); NetPeer currentServerPeer = ServerPeerFor(reauthenticated);
        SaturateControlQueueAtCapacityCheck(oldServerPeer, 'O');
        Invoke(_connector, "OnZoneGatherPermitRequest2", PermitRequest(join, 1), oldServerPeer);
        PumpConnectorOnlyUntil(() => _connector.GatherPermitControlRetryCountForTests == 1);
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        Assert.That(_connector.GatherPermitControlRetryCountForTests, Is.EqualTo(1));

        // A committed current-owner reauthentication replaces only the delivery peer, never the frozen packet.
        Send(reauthenticated.Peer, reauthenticated.Processor, Committed(join));
        Pump(() => reauthenticated.Receipts.Count == 1, oldGateway, reauthenticated);
        Invoke(_connector, "OnZoneGatherPermitRelease2", PermitRelease(join, 1), currentServerPeer);
        Pump(() => reauthenticated.ReleaseReceipts.Count == 1, reauthenticated);
        Assert.That(reauthenticated.Grants, Is.Empty, "the retained grant must not escape after durable release created its receipt");
        Assert.That(reauthenticated.ReleaseReceipts[0].PermitId, Is.EqualTo(PermitRequest(join, 1).PermitId));
        Assert.That(_connector.GatherPermitControlRetryCountForTests, Is.EqualTo(0));
    }

    [Test]
    public void SamePeerGatherControlDuplicateDoesNotResetPendingRetryCadence()
    {
        DateTime now = new DateTime(2031, 3, 4, 5, 6, 9, DateTimeKind.Utc);
        GatewayConnector.GatherPermitControlRetryUtcNowForTests = () => now;
        GatewayClient gateway = Connect(); Authenticate(gateway);
        ClientJoin2Packet join = Join(273); Activate(gateway, join);
        NetPeer serverPeer = ServerPeerFor(gateway);
        Send(gateway.Peer, gateway.Processor, PermitRequest(join, 1));
        Pump(() => gateway.Grants.Count == 1, gateway);
        SaturateControlQueueAtCapacityCheck(serverPeer, 'D');

        Invoke(_connector, "OnZoneGatherPermitRelease2", PermitRelease(join, 1), serverPeer);
        PumpConnectorOnlyUntil(() => _connector.GatherPermitControlRetryCountForTests == 1);
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        string permitId = PermitRequest(join, 1).PermitId;
        object retry = GatherPermitRetry(permitId);
        DateTime deadline = (DateTime)GetField(retry, "NextSendUtc");
        int exponent = (int)GetField(retry, "RetryExponent");
        Assert.That(deadline, Is.EqualTo(now.AddMilliseconds(100)));
        Assert.That(exponent, Is.EqualTo(1));
        string oldPermitId=permitId;

        for (int duplicate = 0; duplicate < 20; duplicate++)
            Invoke(_connector, "OnZoneGatherPermitRelease2", PermitRelease(join, 1), serverPeer);
        retry = GatherPermitRetry(permitId);
        Assert.That(GetField(retry, "NextSendUtc"), Is.EqualTo(deadline));
        Assert.That(GetField(retry, "RetryExponent"), Is.EqualTo(exponent));
        Assert.That(gateway.ReleaseReceipts, Is.Empty);
        Assert.That(_connector.HasGatherPermitControlRetryForTests(oldPermitId),Is.True);

        ZoneGatherPermitRequest2Packet next=PermitRequest(join,2);
        Invoke(_connector,"OnZoneGatherPermitRequest2",next,serverPeer);
        Assert.That(_connector.HasGatherPermitControlRetryForTests(oldPermitId),Is.False,
            "a new durable permit atomically retires the replaced ordinary receipt retry");
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));
    }

    [Test]
    public void GatherPermitRetryFollowsTheCurrentSessionOwnerWithoutAnotherControlPacket()
    {
        DateTime now = new DateTime(2031, 3, 4, 5, 6, 8, DateTimeKind.Utc);
        GatewayConnector.GatherPermitControlRetryUtcNowForTests = () => now;
        GatewayClient oldGateway = Connect(); GatewayClient reauthenticated = Connect();
        Authenticate(oldGateway); Authenticate(reauthenticated);
        ClientJoin2Packet join = Join(272); Activate(oldGateway, join);
        NetPeer oldServerPeer = ServerPeerFor(oldGateway); NetPeer currentServerPeer = ServerPeerFor(reauthenticated);
        SaturateControlQueueAtCapacityCheck(oldServerPeer, 'O');
        Invoke(_connector, "OnZoneGatherPermitRequest2", PermitRequest(join, 1), oldServerPeer);
        PumpConnectorOnlyUntil(() => _connector.GatherPermitControlRetryCountForTests == 1);
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        Assert.That(_connector.GatherPermitControlRetryCountForTests, Is.EqualTo(1));

        Send(reauthenticated.Peer, reauthenticated.Processor, Committed(join));
        Pump(() => reauthenticated.Receipts.Count == 1, oldGateway, reauthenticated);
        SetField(_leases.Last, "_expiry", DateTime.UtcNow.AddSeconds(-1));
        now = now.AddMilliseconds(100);
        PumpUntilIdle(reauthenticated);
        Assert.That(reauthenticated.Grants, Is.Empty, "the retained retry cannot send while its durable lease is not current");
        Assert.That(_connector.GatherPermitControlRetryCountForTests, Is.EqualTo(1));
        SetField(_leases.Last, "_expiry", DateTime.UtcNow.AddMinutes(1));
        now = now.AddMilliseconds(100);
        Pump(() => reauthenticated.Grants.Count == 1, reauthenticated);
        Assert.That(oldGateway.Grants, Is.Empty, "the connected former owner cannot receive the retained control");
        Assert.That(reauthenticated.Grants[0].PermitId, Is.EqualTo(PermitRequest(join, 1).PermitId));
        Assert.That(_connector.GatherPermitControlRetryCountForTests, Is.EqualTo(0));
    }

    [Test]
    public void RecoveryReceiptRetryNeverFallsBackToOrdinaryOwnerAndExactClaimRebindsIt()
    {
        DateTime now=new DateTime(2031,3,4,5,7,1,DateTimeKind.Utc);
        GatewayConnector.GatherPermitControlRetryUtcNowForTests=()=>now;
        GatewayClient ordinary=Connect(),recovery=Connect();Authenticate(ordinary);Authenticate(recovery);
        ClientJoin2Packet join=Join(274);Activate(ordinary,join);
        Send(ordinary.Peer,ordinary.Processor,PermitRequest(join,1));Pump(()=>ordinary.Grants.Count==1,ordinary);

        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 offer=null;
        DateTime deadline=DateTime.UtcNow.AddSeconds(5);
        while(offer==null&&DateTime.UtcNow<deadline)
        {
            _host.DrainCompletions();
            int budget=_host.GatherPermits.PendingOutboundCountForDrain;
            for(int i=0;i<budget&&_host.TryDequeueGatherPermitControl(out object control);i++)
                if(control is ZoneGatherPermitRecoveryOffer2 value){offer=value;break;}
            Thread.Sleep(2);
        }
        Assert.That(offer,Is.Not.Null);
        ZoneGatherPermitRecoveryClaim2 claim=RecoveryClaim(offer);
        NetPeer recoveryServerPeer=ServerPeerFor(recovery);
        Invoke(_connector,"OnZoneGatherPermitRecoveryClaim2",claim,recoveryServerPeer);
        SaturateControlQueueAtCapacityCheck(recoveryServerPeer,'Q');
        Invoke(_connector,"OnZoneGatherPermitRelease2",PermitRelease(join,1),recoveryServerPeer);
        PumpConnectorOnlyUntil(()=>_connector.GatherPermitControlRetryCountForTests==1);
        GatewayConnector.BeforeControlQueueCapacityCheckForTests=null;

        recovery.Peer.Disconnect();
        Pump(()=>GatewayPeerCount()==1,ordinary);
        now=now.AddSeconds(2);PumpUntilIdle(ordinary);
        Assert.That(ordinary.ReleaseReceipts,Is.Empty,
            "a disconnected recovery receipt must never fall back to the ordinary session owner");
        Assert.That(_connector.GatherPermitControlRetryCountForTests,Is.EqualTo(1));

        GatewayClient rebound=Connect();Authenticate(rebound);
        Invoke(_connector,"OnZoneGatherPermitRecoveryClaim2",claim,ServerPeerFor(rebound));
        Pump(()=>rebound.ReleaseReceipts.Count==1,ordinary,rebound);
        Assert.That(rebound.ReleaseReceipts[0].PermitId,Is.EqualTo(claim.PermitId));
        Assert.That(_connector.GatherPermitControlRetryCountForTests,Is.Zero);
        Assert.That(_connector.GatherPermitRecoveryPeerCountForTests,Is.EqualTo(1));

        ZoneGatherPermitRequest2Packet next=PermitRequest(join,2);
        Send(ordinary.Peer,ordinary.Processor,next);
        Pump(()=>ordinary.Grants.Exists(value=>value.PermitId==next.PermitId),ordinary,rebound);
        Assert.That(_connector.GatherPermitRecoveryPeerCountForTests,Is.Zero,
            "a strictly subsequent permit atomically retires the replaced tombstone's recovery transport mapping");
        int oldReceiptCount=rebound.ReleaseReceipts.Count;
        Invoke(_connector,"OnZoneGatherPermitRecoveryClaim2",claim,ServerPeerFor(rebound));
        PumpUntilIdle(ordinary,rebound);
        Assert.That(rebound.ReleaseReceipts.Count,Is.EqualTo(oldReceiptCount),"an evicted old claim cannot recreate a receipt or mapping");

        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 nextOffer=null;
        deadline=DateTime.UtcNow.AddSeconds(5);
        while(nextOffer==null&&DateTime.UtcNow<deadline)
        {
            _host.DrainCompletions();
            int budget=_host.GatherPermits.PendingOutboundCountForDrain;
            for(int i=0;i<budget&&_host.TryDequeueGatherPermitControl(out object control);i++)
                if(control is ZoneGatherPermitRecoveryOffer2 value&&value.PermitId==next.PermitId){nextOffer=value;break;}
            Thread.Sleep(2);
        }
        Assert.That(nextOffer,Is.Not.Null);
        ZoneGatherPermitRecoveryClaim2 nextClaim=RecoveryClaim(nextOffer);
        Invoke(_connector,"OnZoneGatherPermitRecoveryClaim2",nextClaim,ServerPeerFor(rebound));
        Invoke(_connector,"OnZoneGatherPermitRelease2",PermitRelease(join,2),ServerPeerFor(rebound));
        Pump(()=>rebound.ReleaseReceipts.Exists(value=>value.PermitId==next.PermitId),ordinary,rebound);
        Assert.That(_connector.GatherPermitRecoveryPeerCountForTests,Is.EqualTo(1));

        ZoneGatherPermitRequest2Packet third=PermitRequest(join,3);
        Send(ordinary.Peer,ordinary.Processor,third);
        Pump(()=>ordinary.Grants.Exists(value=>value.PermitId==third.PermitId),ordinary,rebound);
        Assert.That(_connector.GatherPermitRecoveryPeerCountForTests,Is.Zero,
            "repeated successful recovery replacement remains bounded by the current placement");
        int nextReceiptCount=rebound.ReleaseReceipts.Count;
        Invoke(_connector,"OnZoneGatherPermitRecoveryClaim2",nextClaim,ServerPeerFor(rebound));
        PumpUntilIdle(ordinary,rebound);
        Assert.That(rebound.ReleaseReceipts.Count,Is.EqualTo(nextReceiptCount));
        Send(ordinary.Peer,ordinary.Processor,PermitRelease(join,3));
        Pump(()=>ordinary.ReleaseReceipts.Exists(value=>value.PermitId==third.PermitId),ordinary,rebound);
    }

    [Test]
    public void UnauthenticatedAndOldPeersHaveNoEffectButReconnectedHelloGetsANewCurrentContext()
    {
        GatewayClient first = Connect();
        ClientJoin2Packet join = Join(31);
        Send(first.Peer, first.Processor, join);
        Send(first.Peer, first.Processor, Committed(join));
        PumpUntilIdle(first);
        Assert.That(first.Ready, Is.Empty);
        Assert.That(first.Receipts, Is.Empty, "unauthenticated packets have no adapter effects");

        Authenticate(first);
        Send(first.Peer, first.Processor, join);
        Pump(() => first.Ready.Count == 1, first);
        Send(first.Peer, first.Processor, Committed(join));
        Pump(() => first.Receipts.Count == 1, first);
        first.Peer.Disconnect();
        Pump(() => GatewayPeerCount() == 0, first);

        GatewayClient second = Connect();
        Send(second.Peer, second.Processor, Committed(join));
        PumpUntilIdle(second);
        Assert.That(second.Receipts, Is.Empty, "a new peer has no authority before its own Hello");
        Authenticate(second);
        Send(second.Peer, second.Processor, Committed(join));
        Pump(() => second.Receipts.Count == 1, second);
        Assert.That(second.Receipts[0].AdmissionAttemptId, Is.EqualTo(join.AdmissionAttemptId), "the exact tuple may replay only through the newly authenticated context");
    }

    [Test]
    public void SaturatedPeerDoesNotStarveAnotherAuthenticatedPeer()
    {
        GatewayClient saturated = Connect();
        GatewayClient available = Connect();
        Authenticate(saturated);
        Authenticate(available);
        ClientJoin2Packet join = Join(51);
        Send(available.Peer, available.Processor, join);
        Pump(() => available.Ready.Count == 1, saturated, available);
        Send(available.Peer, available.Processor, Committed(join));
        Pump(() => available.Receipts.Count == 1, saturated, available);

        NetPeer saturatedServerPeer = ServerPeerFor(saturated);
        ZoneProgressEventRequest2Packet request = ValidRequest(join);
        request.SavedBytes = new byte[8 * 1024];
        for (int i = 0; i < 96; i++)
            Assert.That(_server.TrySendZoneEvent(saturatedServerPeer, request), Is.True);
        Assert.That(saturatedServerPeer.GetPacketsCountInReliableQueue(NetworkManagerBase.ZoneEventChannel, true), Is.GreaterThanOrEqualTo(64));
        Assert.That(AdapterCanQueue(saturatedServerPeer), Is.False, "the adapter rejects a 64-entry reliable queue before enqueue");

        Assert.That(AdapterTryEnqueue(ServerPeerFor(available), request), Is.True, "a saturated peer cannot prevent a different current peer from accepting a bounded control frame");
        Pump(() => available.Events.Count == 1, available);
        Assert.That(saturated.Events, Is.Empty);
        Assert.That(available.Events[0].AttemptId, Is.EqualTo(request.AttemptId));
    }

    [Test]
    public void PeerBeyondSenderCapacityIsPromotedAfterDisconnectThenCanCommitAndDeliver()
    {
        GatewayClient first = Connect();
        GatewayClient second = Connect();
        GatewayClient promoted = Connect();
        Authenticate(first);
        Authenticate(second);
        Authenticate(promoted);
        ClientJoin2Packet join = Join(121);
        Send(promoted.Peer, promoted.Processor, join);
        Pump(() => promoted.Ready.Count == 1, first, second, promoted);
        Send(promoted.Peer, promoted.Processor, Committed(join));
        PumpUntilIdle(first, second, promoted);
        Assert.That(promoted.Receipts, Is.Empty, "a peer outside the sender capacity cannot activate a durable placement");

        first.Peer.Disconnect();
        Pump(() => GatewayPeerCount() == 2, first, second, promoted);
        Send(promoted.Peer, promoted.Processor, Committed(join));
        Pump(() => promoted.Receipts.Count == 1, second, promoted);
        second.Peer.Disconnect();
        Pump(() => GatewayPeerCount() == 1, second, promoted);
        Assert.That(_runtime.TrySubmitEvent(join.PlacementId, ZoneEventDraft.EnemyKilled("promoted"), DateTime.UtcNow), Is.True);
        Pump(() => promoted.Events.Count == 1, promoted);
        SendEvent(promoted.Peer, promoted.EventProcessor, Terminal(promoted.Events[0]));
        Pump(() => _runtime.OutstandingTicketCount == 0, promoted);
    }

    [Test]
    public void FullLifecycleHasNoThirdReceiptOrEventPath()
    {
        GatewayClient gateway = Connect();
        Authenticate(gateway);
        ClientJoin2Packet first = Join(61);
        ClientJoin2Packet second = Join(81);
        ClientJoin2Packet full = Join(101);
        foreach (ClientJoin2Packet join in new[] { first, second })
        {
            Send(gateway.Peer, gateway.Processor, join);
            Pump(() => gateway.Ready.Exists(value => value.AdmissionAttemptId == join.AdmissionAttemptId), gateway);
            Send(gateway.Peer, gateway.Processor, Committed(join));
        }
        Pump(() => gateway.Receipts.Count == 2, gateway);
        Send(gateway.Peer, gateway.Processor, full);
        PumpUntilIdle(gateway);
        Assert.That(gateway.Ready.Exists(value => value.AdmissionAttemptId == full.AdmissionAttemptId), Is.False, "a full lifecycle registry cannot publish a third Ready");
        Send(gateway.Peer, gateway.Processor, Committed(full));
        PumpUntilIdle(gateway);
        Assert.That(gateway.Receipts.Count, Is.EqualTo(2), "a full lifecycle registry cannot issue a third receipt");
        Assert.That(_runtime.TrySubmitEvent(full.PlacementId, ZoneEventDraft.EnemyKilled("full"), DateTime.UtcNow), Is.False, "a full uncommitted placement has no event path");
    }

    [Test]
    public void ShutdownPumpIsNonblockingForLateCompletionAndGraceFenceIsExactlyFiveSeconds()
    {
        GatewayClient gateway = Connect();
        Authenticate(gateway);
        ClientJoin2Packet join = Join(71);
        Send(gateway.Peer, gateway.Processor, join);
        Pump(() => gateway.Ready.Count == 1, gateway);
        Send(gateway.Peer, gateway.Processor, Committed(join));
        Pump(() => gateway.Receipts.Count == 1, gateway);

        BlockingLease blockedLease = _leases.Last;
        var blocker = new ManualResetEventSlim(false);
        blockedLease.Blocker = blocker;
        Assert.That(_runtime.TryReadOldestPending(join.PlacementId), Is.True);
        Assert.That(blockedLease.Blocked.Wait(1000), Is.True, "the test must retain one late runtime completion");
        ZoneDrainController drain = _object.AddComponent<ZoneDrainController>();
        Invoke(drain, "Awake");
        SetField(drain, "_draining", true);
        SetField(drain, "_drainStartTime", Time.unscaledTime - 6f);
        SetField(drain, "drainDeadlineSec", 5f);
        LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("^\\[ZoneDrainController\\] Drain deadline exceeded"));
        Invoke(drain, "Update");
        Invoke(drain, "Update");
        Assert.That((bool)GetField(drain, "_outboxShutdownStarted"), Is.True, "the shutdown transition is logged and started only once while the grace fence waits");
        Assert.That(GetField(_connector, "_outboxAdmission"), Is.Null, "shutdown releases the coordinator before any further frame can publish Ready or spawn");
        int receiptsBeforeShutdown = gateway.Receipts.Count;
        Send(gateway.Peer, gateway.Processor, Committed(join));
        PumpUntilIdle(gateway);
        Assert.That(gateway.Receipts.Count, Is.EqualTo(receiptsBeforeShutdown), "a committed replay after shutdown has no receipt effect");
        Assert.That(_runtime.TrySubmitEvent(join.PlacementId, ZoneEventDraft.EnemyKilled("after-shutdown"), DateTime.UtcNow), Is.False, "the shutdown host admits no new event work");
        var stopwatch = Stopwatch.StartNew();
        Invoke(_connector, "DrainRemoteOutboxAdmission");
        bool finished = (bool)Invoke(_connector, "PumpOutboxShutdown");
        stopwatch.Stop();
        Assert.That(finished, Is.False);
        Assert.That(stopwatch.ElapsedMilliseconds, Is.LessThan(250), "frame shutdown pumping cannot wait for a late worker completion");
        blocker.Set();
        Pump(() => { Invoke(_connector, "DrainRemoteOutboxAdmission"); return (bool)Invoke(_connector, "PumpOutboxShutdown"); }, gateway);

        MethodInfo withinGrace = typeof(ZoneDrainController).GetMethod("IsWithinOutboxShutdownGrace", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That((bool)withinGrace.Invoke(null, new object[] { 10f, 14.999f }), Is.True);
        Assert.That((bool)withinGrace.Invoke(null, new object[] { 10f, 15f }), Is.False);
    }

    [Test]
    public void ShutdownBeforeReadyDrainAbortsThePendingJoinWithoutPublishingOrSpawning()
    {
        GatewayClient gateway = Connect();
        Authenticate(gateway);
        ClientJoin2Packet join = Join(141);
        Send(gateway.Peer, gateway.Processor, join);
        DateTime deadline = DateTime.UtcNow.AddSeconds(2);
        while (PendingRemoteJoinCount() == 0 && DateTime.UtcNow < deadline)
        {
            gateway.Manager.PollEvents();
            _server.NetManager.PollEvents();
            Thread.Sleep(5);
        }
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(1), "the server handler accepted Join2 but Connector has not drained Ready");
        Thread.Sleep(50);
        Invoke(_connector, "BeginOutboxShutdown");
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(0));
        Assert.That(SessionEntityCount(), Is.EqualTo(0));
        for (int index = 0; index < 6; index++)
        {
            gateway.Manager.PollEvents();
            _server.NetManager.PollEvents();
            Invoke(_connector, "DrainRemoteOutboxAdmission");
            Thread.Sleep(5);
        }
        Assert.That(gateway.Ready, Is.Empty);
        Assert.That(gateway.Receipts, Is.Empty);
        Assert.That(gateway.Events, Is.Empty);
        Assert.That(SessionEntityCount(), Is.EqualTo(0));
        Pump(() => (bool)Invoke(_connector, "PumpOutboxShutdown"), gateway);
    }

    [Test]
    public void FailedOutboxCompositionDisposesTheUnpublishedHostAndLeavesNoPartialConnectorState()
    {
        SetField(_connector, "_boundedEventNetworkPolicy", new BoundedEventChannelPolicy(
            new BoundedEventChannelCapacity(1, 4),
            BoundedEventChannelPolicy.PacketHash<ZoneProgressEventTerminal2Packet>()));
        SetField(_connector, "zoneOutboxStorageRoot", _directory);
        SetField(_connector, "zoneOutboxLeaseAddress", "http://127.0.0.1:1");
        SetField(_connector, "zoneOutboxMaximumActivePlacements", 1);
        SetField(_connector, "zoneOutboxMaximumPendingEvents", 1);
        SetField(_connector, "zoneOutboxMaximumPendingPayloadBytes", 1024L);
        SetField(_connector, "zoneOutboxMaximumOldestAgeSeconds", 60);
        SetField(_connector, "zoneOutboxMaximumJournalBytes", 4096L);
        string activeName = ZoneOutboxAdmissionConfiguration.ActiveCredentialEnvironmentVariable;
        string recoveryName = ZoneOutboxAdmissionConfiguration.RecoveryCredentialEnvironmentVariable;
        string oldActive = Environment.GetEnvironmentVariable(activeName);
        string oldRecovery = Environment.GetEnvironmentVariable(recoveryName);
        ZoneOutboxRuntimeHost captured = null;
        try
        {
            Environment.SetEnvironmentVariable(activeName, "test-active-credential");
            Environment.SetEnvironmentVariable(recoveryName, "test-recovery-credential");
            SetStaticField(typeof(GatewayConnector), "EditorBeforeOutboxCompositionPublishForTests", new Action<ZoneOutboxRuntimeHost>(host => { captured = host; throw new InvalidOperationException("injected composition failure"); }));
            LogAssert.Expect(LogType.Error, "[GatewayConnector] TryCreateOutboxAdmission failed: InvalidOperationException: injected composition failure");
            Assert.That(Invoke(_connector, "TryCreateOutboxAdmission"), Is.Null);
            Assert.That(captured, Is.Not.Null);
            Assert.That(GetField(_connector, "_outboxInitializationCleanupHost"), Is.EqualTo(captured));
            DateTime deadline = DateTime.UtcNow.AddSeconds(2);
            while (!captured.ShutdownCompleted && DateTime.UtcNow < deadline) { Invoke(_connector, "DrainRemoteOutboxAdmission"); Thread.Sleep(5); }
            Assert.That(captured.ShutdownCompleted, Is.True, "the unpublished host is disposed and completion-drained");
            Assert.That(GetField(_connector, "_outboxInitializationCleanupHost"), Is.Null, "the fixed-update cleanup owner releases its completed host");
            Assert.That(GetField(_connector, "_outboxAdmission"), Is.Null);
            Assert.That(GetField(_connector, "_outboxRuntimeHost"), Is.Null);
            Assert.That(GetField(_connector, "_outboxEventSender"), Is.Null);
            Assert.That(GetField(_connector, "_outboxEventTransport"), Is.Null);
            Assert.That(((IDictionary)GetField(_connector, "_outboxTrustedPeers")).Count, Is.EqualTo(0));
            Assert.That(((IDictionary)GetField(_connector, "_outboxTransportPeers")).Count, Is.EqualTo(0));
        }
        finally
        {
            SetStaticField(typeof(GatewayConnector), "EditorBeforeOutboxCompositionPublishForTests", null);
            Environment.SetEnvironmentVariable(activeName, oldActive);
            Environment.SetEnvironmentVariable(recoveryName, oldRecovery);
        }
    }

    private GatewayClient Connect(bool manual = false)
    {
        var client = new GatewayClient();
        _gateways.Add(client.Manager);
        Assert.That(manual ? client.Manager.StartInManualMode(0) : client.Manager.Start(0), Is.True);
        client.Peer = client.Manager.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => client.Peer.ConnectionState == ConnectionState.Connected, client);
        Pump(() => FindConnectedServerPeer(client) != null, client);
        Assert.That(client.Peer.Mtu, Is.EqualTo(BoundedEventChannelCapacity.FixedMtu));
        Assert.That(client.EventPolicy.Prepare(client.Peer), Is.True);
        Assert.That(client.Manager.ActivateChannelThree(client.Peer), Is.True);
        Assert.That(client.EventPolicy.PublishPreparedCurrent(client.Peer), Is.True);
        NetPeer serverPeer = ConnectedServerPeerFor(client);
        Assert.That(serverPeer.Mtu, Is.EqualTo(BoundedEventChannelCapacity.FixedMtu));
        Assert.That(_serverEventPolicy.Prepare(serverPeer), Is.True);
        Assert.That(_server.NetManager.ActivateChannelThree(serverPeer), Is.True);
        Assert.That(_serverEventPolicy.PublishPreparedCurrent(serverPeer), Is.True);
        return client;
    }

    private void Authenticate(GatewayClient gateway)
    {
        int prior = GatewayPeerCount();
        Send(gateway.Peer, gateway.Processor, new GatewayHelloPacket { ServerSecret = NetworkEndpointConfig.DevServerSecret });
        Pump(() => GatewayPeerCount() == prior + 1, gateway);
    }

    private void Pump(Func<bool> done, params GatewayClient[] clients)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!done() && DateTime.UtcNow < deadline)
        {
            foreach (GatewayClient client in clients)
            {
                client.Manager.PollEvents();
                client.Manager.ManualUpdate(1f);
            }
            _server.NetManager.PollEvents();
            Invoke(_connector, "DrainRemoteOutboxAdmission");
            Thread.Sleep(5);
        }
        Assert.That(done(), Is.True, "GatewayConnector direct transport path did not reach its expected observation; tickets=" + _runtime.OutstandingTicketCount + " gatewayPeers=" + GatewayPeerCount());
    }

    private void ConfirmEachRetriedSourceReceiptUntil(Func<bool> done, params GatewayClient[] gateways)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        var confirmedReceipts = new int[gateways.Length];
        while (!done() && DateTime.UtcNow < deadline)
        {
            for (int index=0;index<gateways.Length;index++)
            {
                GatewayClient gateway=gateways[index];
                while (confirmedReceipts[index] < gateway.SourceReceipts.Count)
                    Send(gateway.Peer,gateway.Processor,SourceConfirm(gateway.SourceReceipts[confirmedReceipts[index]++]));
                gateway.Manager.PollEvents();
                gateway.Manager.ManualUpdate(1f);
            }
            _server.NetManager.PollEvents();
            if(done())break;
            Invoke(_connector, "DrainRemoteOutboxAdmission");
            Thread.Sleep(5);
        }
        Assert.That(done(), Is.True,
            "each retried stable source receipt must converge through an exact Confirm; tickets=" +
            _runtime.OutstandingTicketCount + " gatewayPeers=" + GatewayPeerCount());
    }

    private void ConfirmSourceRetirementWithoutDrainingControlUntil(Func<bool> done, params GatewayClient[] gateways)
    {
        DateTime deadline=DateTime.UtcNow.AddSeconds(15);
        while(!done()&&DateTime.UtcNow<deadline)
        {
            foreach(GatewayClient gateway in gateways)
            {
                Assert.That(gateway.SourceReceipts,Is.Not.Empty);
                Invoke(_connector,"OnZoneSourceRetireConfirm2",SourceConfirm(gateway.SourceReceipts[gateway.SourceReceipts.Count-1]),ServerPeerFor(gateway));
            }
            _host.DrainCompletions();
            Thread.Sleep(5);
        }
        Assert.That(done(),Is.True,
            "exact Confirm persistence must create the bounded Applied retry before transport drain; tickets="+
            _runtime.OutstandingTicketCount+" gatewayPeers="+GatewayPeerCount());
    }

    private void PumpUntilIdle(params GatewayClient[] clients)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(250);
        while (DateTime.UtcNow < deadline)
        {
            foreach (GatewayClient client in clients)
            {
                client.Manager.PollEvents();
                client.Manager.ManualUpdate(1f);
            }
            _server.NetManager.PollEvents();
            Invoke(_connector, "DrainRemoteOutboxAdmission");
            Thread.Sleep(5);
        }
    }

    private void Activate(GatewayClient gateway, ClientJoin2Packet join)
    {
        Send(gateway.Peer, gateway.Processor, join);
        Pump(() => gateway.Ready.Exists(value => value.AdmissionAttemptId == join.AdmissionAttemptId), gateway);
        Send(gateway.Peer, gateway.Processor, Committed(join));
        Pump(() => gateway.Receipts.Count > 0, gateway);
    }

    private void PumpServerOnlyUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (!done() && DateTime.UtcNow < deadline)
        {
            _server.NetManager.PollEvents(); Invoke(_connector, "DrainRemoteOutboxAdmission"); Thread.Sleep(5);
        }
        Assert.That(done(), Is.True, "the server did not observe the packet while the client reliable queue remained saturated");
    }

    private void PumpConnectorOnlyUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (!done() && DateTime.UtcNow < deadline)
        {
            Invoke(_connector, "DrainRemoteOutboxAdmission"); Thread.Sleep(5);
        }
        Assert.That(done(), Is.True, "the connector did not retain the control obligation while the real reliable queue remained saturated");
    }

    private void PumpHostOnlyUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (!done() && DateTime.UtcNow < deadline)
        {
            _host.DrainCompletions(); Thread.Sleep(2);
        }
        Assert.That(done(), Is.True, "the runtime did not prepare normal-close Ready before transport saturation");
    }

    private object NormalCloseRetry(string placementId)
    {
        IDictionary retries = (IDictionary)GetField(_connector, "_normalCloseControlRetryByPlacement");
        object node = retries[placementId];
        return node == null ? null : node.GetType().GetProperty("Value").GetValue(node);
    }

    private void SaturateControlQueueAtCapacityCheck(NetPeer expectedPeer, char marker)
    {
        _controlQueueSaturationObserved = false;
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = peer =>
        {
            if (peer != expectedPeer) return;
            for (int index = 0; index != 256 && peer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true) < 64; index++)
                _server.SendControlPacket(peer, new ZoneRegister2Packet { ServerSecret = new string(marker, 32), ZoneName = "capacity-check", ZoneId = index, ZoneManagerId = Id(900), ZoneGeneration = 1 });
            Assert.That(peer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true), Is.GreaterThanOrEqualTo(64),
                "the production capacity check must observe the real reliable queue as saturated");
            _controlQueueSaturationObserved = true;
        };
    }

    private object GatherPermitRetry(string permitId)
    {
        IDictionary retries = (IDictionary)GetField(_connector, "_gatherPermitControlRetryByPermit");
        object node = retries[permitId];
        return node == null ? null : node.GetType().GetProperty("Value").GetValue(node);
    }

    private object CreateAdapter()
    {
        Type type = typeof(ZoneOutboxEventSender).Assembly.GetType("Seamless.ZoneProgress.GatewayZoneEventTransportAdapter");
        MethodInfo current = typeof(GatewayConnector).GetMethod("IsCurrentOutboxPeer", BindingFlags.Instance | BindingFlags.NonPublic);
        Delegate predicate = Delegate.CreateDelegate(typeof(Func<NetPeer, bool>), _connector, current);
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { _server, predicate }, null);
    }

    private void CreateSender(object adapter)
    {
        ConstructorInfo constructor = typeof(ZoneOutboxEventSender).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(ZoneOutboxRuntimeHost), typeof(IZoneOutboxEventTransport), typeof(int), typeof(Func<DateTime>) }, null);
        object sender = constructor.Invoke(new[] { (object)_host, adapter, 2, null });
        SetField(_connector, "_outboxEventSender", sender);
    }

    private bool AdapterCanQueue(NetPeer peer)
    {
        IDictionary peers = (IDictionary)GetField(_connector, "_outboxTransportPeers");
        object context = peers[peer];
        object adapter = GetField(_connector, "_outboxEventTransport");
        return (bool)adapter.GetType().GetMethod("CanQueue").Invoke(adapter, new[] { context });
    }

    private bool AdapterTryEnqueue(NetPeer peer, ZoneProgressEventRequest2Packet request)
    {
        IDictionary peers = (IDictionary)GetField(_connector, "_outboxTransportPeers");
        object context = peers[peer];
        object adapter = GetField(_connector, "_outboxEventTransport");
        return (bool)adapter.GetType().GetMethod("TryEnqueue").Invoke(adapter, new[] { context, request });
    }

    private NetPeer ServerPeerFor(GatewayClient client)
    {
        IEnumerable peers = (IEnumerable)GetField(_connector, "_gatewayPeers");
        foreach (NetPeer peer in peers)
            if (peer.Port == client.Manager.LocalPort) return peer;
        Assert.Fail("the connector did not retain the expected authenticated server peer");
        return null;
    }

    private NetPeer ConnectedServerPeerFor(GatewayClient client)
    {
        NetPeer result = FindConnectedServerPeer(client);
        if (result != null) return result;
        Assert.Fail("the server did not retain the expected connected peer");
        return null;
    }

    private NetPeer FindConnectedServerPeer(GatewayClient client)
    {
        IEnumerable peers = (IEnumerable)GetField(_server, "peers");
        foreach (NetPeer peer in peers)
            if (peer.Port == client.Manager.LocalPort) return peer;
        return null;
    }

    private int GatewayPeerCount()
    {
        object peers = GetField(_connector, "_gatewayPeers");
        return (int)peers.GetType().GetProperty("Count").GetValue(peers);
    }
    private int PendingRemoteJoinCount() => ((IDictionary)GetField(_connector, "_pendingRemoteInitialJoins")).Count;
    private int SessionEntityCount() => ((IDictionary)GetField(_connector, "_sessionEntities")).Count;
    private int EntitySessionCount() => ((IDictionary)GetField(_connector, "_entitySessions")).Count;
    private int SessionEntityId(string sessionId) => (int)((IDictionary)GetField(_connector, "_sessionEntities"))[sessionId];
    private int ReassignSessionEntity(string sessionId, int desiredEntityId)
    {
        int currentEntityId = SessionEntityId(sessionId);
        if (currentEntityId == desiredEntityId) return currentEntityId;
        Assert.That(NetworkEntityManager.GetEntity(desiredEntityId), Is.Null);
        Assert.That(NetworkEntityManager.TryReassignEntityId(currentEntityId, desiredEntityId), Is.True);
        IDictionary sessions = (IDictionary)GetField(_connector, "_sessionEntities");
        IDictionary entities = (IDictionary)GetField(_connector, "_entitySessions");
        sessions[sessionId] = desiredEntityId; entities.Remove(currentEntityId); entities[desiredEntityId] = sessionId;
        IDictionary reported = (IDictionary)GetField(_connector, "_reportedHealth");
        if (reported.Contains(currentEntityId)) { object value = reported[currentEntityId]; reported.Remove(currentEntityId); reported[desiredEntityId] = value; }
        return desiredEntityId;
    }
    private static bool FreeLocalIdsContains(int entityId)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var freeIds = (Queue<int>)typeof(NetworkEntityManager).GetField("freeLocalIds", flags).GetValue(null);
        return freeIds.Contains(entityId & 0x00FFFFFF);
    }
    private void PrepareSwitchRetirement(GatewayClient gateway, ClientJoin2Packet source)
    {
        if (_host.TransferDrain == null) new ZoneTransferDrainCoordinator(_host, _transferKey, 2);
        int seed = _nextTransferSeed;
        _nextTransferSeed += 10;
        string transferId = Id(seed);
        var destination = new ZoneTransferAdmissionTuple(
            2, source.SessionId, source.UserId, source.AuthSessionId, source.SessionEpoch,
            source.ConsumerEpoch, source.ConsumerClaimId, source.GatewayInstanceId,
            source.RoutingOwnerFencingToken, Id(seed + 1), Id(seed + 2), "transfer-destination",
            source.ZoneGeneration + 1, Id(seed + 3), "Transfer", transferId);
        string handoffId = Id(seed + 4);
        ZoneTransferAdmissionTuple sourceTuple = TransferTuple(source);
        var payload = new ZoneTransferSkillHandoffPayload(handoffId, transferId, sourceTuple, destination, Array.Empty<ZoneTransferSkillCooldown>());
        var identity = new ZoneTransferOrchestrationIdentity(handoffId, transferId, payload.PayloadHash(), sourceTuple, destination);
        var begin = new ZoneTransferDrainBegin2Packet
        {
            RetirementId = Id(971), HandoffPayloadBase64 = payload.EncodeBase64(),
            HandoffMac = ZoneTransferHandoffSecret.Sign(payload, _transferKey)
        };
        ZoneTransferOrchestrationCanonical.Populate(begin, identity);
        begin.Mac = ZoneTransferOrchestrationCanonical.Sign(begin, _transferKey);
        Invoke(_connector, "OnTransferDrainBegin2", begin, ServerPeerFor(gateway));
        ZoneSourceRetire2Packet expectedRetirement = SourceRetire(source);
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!_host.TransferDrain.TryResolveSwitchRetirement(expectedRetirement, out _) && DateTime.UtcNow < deadline)
        {
            _host.DrainCompletions();
            Thread.Sleep(2);
        }
        Assert.That(_host.TransferDrain.TryResolveSwitchRetirement(expectedRetirement, out _), Is.True,
            "the signed transfer Begin must reach exact Ready before Switch retirement");
        while (_host.TransferDrain.TryDequeue(out _)) { }
    }

    private static ZoneTransferAdmissionTuple TransferTuple(ClientJoin2Packet source)
        => new ZoneTransferAdmissionTuple(
            source.ProtocolVersion, source.SessionId, source.UserId, source.AuthSessionId,
            source.SessionEpoch, source.ConsumerEpoch, source.ConsumerClaimId, source.GatewayInstanceId,
            source.RoutingOwnerFencingToken, source.PlacementId, source.ZoneId, source.ZoneName,
            source.ZoneGeneration, source.AdmissionAttemptId, source.AdmissionPurpose, source.TransferId);

    private static byte[] TransferKey()
    {
        var key = new byte[32];
        for (int index = 0; index != key.Length; index++) key[index] = (byte)(index + 1);
        return key;
    }

    private static void Send<T>(NetPeer peer, NetPacketProcessor processor, T packet) where T : class, new()
    {
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        peer.Send(writer, NetworkManagerBase.ControlChannel, DeliveryMethod.ReliableOrdered);
    }

    private static ZoneGatherPermitRequest2Packet PermitRequest(ClientJoin2Packet p, long sequence) => new ZoneGatherPermitRequest2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId, PermitId = Id(700 + int.Parse(p.SessionId.Substring(p.SessionId.Length - 3)) + (int)sequence), CommandEpoch = 9, Sequence = sequence, Operation = "Gather", CommandInputHash = new string('A', 64), FrozenRequestByteCount = 1024 };
    private static ZoneSourceRetire2Packet SourceRetire(ClientJoin2Packet p, string reason = "Switch", int retirement = 971) => new ZoneSourceRetire2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=Id(retirement), RetirementReason=reason, FinalEventSequence=0 };
    private static ZoneNormalCloseBegin2Packet NormalBegin(ClientJoin2Packet p, int retirement = 1971) => new ZoneNormalCloseBegin2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=Id(retirement) };
    private static ZoneSourceRetireConfirm2Packet SourceConfirm(ZoneSourceRetireReceipt2Packet p) => new ZoneSourceRetireConfirm2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, ReceiptId=p.ReceiptId };
    private static ZoneTransferRetirementAppliedReceipt2Packet AppliedReceipt(ZoneTransferRetirementApplied2Packet p){var x=new ZoneTransferRetirementAppliedReceipt2Packet{FinalEventSequence=p.FinalEventSequence,RetirementId=p.RetirementId,SourceRetireReceiptId=p.SourceRetireReceiptId,AppliedId=p.AppliedId};ZoneTransferOrchestrationCanonical.CopyIdentity(p,x);x.Mac=ZoneTransferOrchestrationCanonical.Sign(x,TransferKey());return x;}
    private static ZoneNormalRetirementAppliedReceipt2Packet NormalAppliedReceipt(ZoneNormalRetirementApplied2Packet p)=>new ZoneNormalRetirementAppliedReceipt2Packet{ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,RetirementId=p.RetirementId,RetirementReason=p.RetirementReason,FinalEventSequence=p.FinalEventSequence,SourceRetireReceiptId=p.SourceRetireReceiptId,AppliedId=p.AppliedId};
    private static ZoneSourceRetireReceipt2Packet CopySourceReceipt(ZoneSourceRetireReceipt2Packet p) => new ZoneSourceRetireReceipt2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, ReceiptId=p.ReceiptId };
    private static ZoneGatherPermitRelease2Packet PermitRelease(ClientJoin2Packet p, long sequence)
    {
        ZoneGatherPermitRequest2Packet request = PermitRequest(p, sequence);
        return new ZoneGatherPermitRelease2Packet { ProtocolVersion = request.ProtocolVersion, SessionId = request.SessionId, UserId = request.UserId, AuthSessionId = request.AuthSessionId, SessionEpoch = request.SessionEpoch, ConsumerEpoch = request.ConsumerEpoch, ConsumerClaimId = request.ConsumerClaimId, GatewayInstanceId = request.GatewayInstanceId, RoutingOwnerFencingToken = request.RoutingOwnerFencingToken, PlacementId = request.PlacementId, ZoneId = request.ZoneId, ZoneName = request.ZoneName, ZoneGeneration = request.ZoneGeneration, AdmissionAttemptId = request.AdmissionAttemptId, AdmissionPurpose = request.AdmissionPurpose, TransferId = request.TransferId, PermitId = request.PermitId, CommandEpoch = request.CommandEpoch, Sequence = request.Sequence, Operation = request.Operation, CommandInputHash = request.CommandInputHash, FrozenRequestByteCount = request.FrozenRequestByteCount };
    }
    private static ZoneGatherPermitRecoveryClaim2 RecoveryClaim(ZoneGatherPermitRecoveryOffer2 p) => new ZoneGatherPermitRecoveryClaim2
    {
        ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,
        ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,
        RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,
        ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,
        PermitId=p.PermitId,CommandEpoch=p.CommandEpoch,Sequence=p.Sequence,Operation=p.Operation,CommandInputHash=p.CommandInputHash,
        FrozenRequestByteCount=p.FrozenRequestByteCount,LeaseHolderId=p.LeaseHolderId,LeaseRequestId=p.LeaseRequestId,
        LeaseMode=p.LeaseMode,LeaseRuntimeGeneration=p.LeaseRuntimeGeneration,LeaseFencingToken=p.LeaseFencingToken,
        LeaseExpiresUnixMilliseconds=p.LeaseExpiresUnixMilliseconds,CurrentConsumerEpoch=p.ConsumerEpoch+1,
        CurrentConsumerClaimId=Id(902),CurrentGatewayInstanceId="recovery-gateway",
        CurrentRoutingOwnerFencingToken=p.RoutingOwnerFencingToken+1,
    };
    private static ZoneGatherPermitGrant2Packet PermitGrant(ClientJoin2Packet p, long sequence)
    {
        ZoneGatherPermitRequest2Packet request = PermitRequest(p, sequence);
        return new ZoneGatherPermitGrant2Packet { ProtocolVersion = request.ProtocolVersion, SessionId = request.SessionId, UserId = request.UserId, AuthSessionId = request.AuthSessionId, SessionEpoch = request.SessionEpoch, ConsumerEpoch = request.ConsumerEpoch, ConsumerClaimId = request.ConsumerClaimId, GatewayInstanceId = request.GatewayInstanceId, RoutingOwnerFencingToken = request.RoutingOwnerFencingToken, PlacementId = request.PlacementId, ZoneId = request.ZoneId, ZoneName = request.ZoneName, ZoneGeneration = request.ZoneGeneration, AdmissionAttemptId = request.AdmissionAttemptId, AdmissionPurpose = request.AdmissionPurpose, TransferId = request.TransferId, PermitId = request.PermitId, CommandEpoch = request.CommandEpoch, Sequence = request.Sequence, Operation = request.Operation, CommandInputHash = request.CommandInputHash, FrozenRequestByteCount = request.FrozenRequestByteCount };
    }
    private static ZoneGatherPermitReleaseReceipt2Packet PermitReceipt(ClientJoin2Packet p, long sequence)
    {
        ZoneGatherPermitRequest2Packet request = PermitRequest(p, sequence);
        return new ZoneGatherPermitReleaseReceipt2Packet { ProtocolVersion = request.ProtocolVersion, SessionId = request.SessionId, UserId = request.UserId, AuthSessionId = request.AuthSessionId, SessionEpoch = request.SessionEpoch, ConsumerEpoch = request.ConsumerEpoch, ConsumerClaimId = request.ConsumerClaimId, GatewayInstanceId = request.GatewayInstanceId, RoutingOwnerFencingToken = request.RoutingOwnerFencingToken, PlacementId = request.PlacementId, ZoneId = request.ZoneId, ZoneName = request.ZoneName, ZoneGeneration = request.ZoneGeneration, AdmissionAttemptId = request.AdmissionAttemptId, AdmissionPurpose = request.AdmissionPurpose, TransferId = request.TransferId, PermitId = request.PermitId, CommandEpoch = request.CommandEpoch, Sequence = request.Sequence, Operation = request.Operation, CommandInputHash = request.CommandInputHash, FrozenRequestByteCount = request.FrozenRequestByteCount };
    }

    private static void SendEvent<T>(NetPeer peer, NetPacketProcessor processor, T packet) where T : class, new()
    {
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        peer.Send(writer, NetworkManagerBase.ZoneEventChannel, DeliveryMethod.ReliableOrdered);
    }
    private static ZoneAdmissionCommitted2Packet Committed(ClientJoin2Packet p) => new ZoneAdmissionCommitted2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private static ZoneInitialAdmissionCancel2Packet Cancel(ClientJoin2Packet p) => new ZoneInitialAdmissionCancel2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private static ZoneProgressEventTerminal2Packet Terminal(ZoneProgressEventRequest2Packet request)
    {
        ZoneProgressEvent value = ZoneProgressEventCodec.Decode(request.SavedBytes);
        return new ZoneProgressEventTerminal2Packet { AttemptId = request.AttemptId, RuntimeGeneration = request.RuntimeGeneration, FencingToken = request.FencingToken, PlacementId = request.PlacementId, EventId = value.EventId, EventSequence = value.EventSequence, EventKind = value.EventKind.ToString(), SavedBytesSha256 = Hash(request.SavedBytes), Recorded = true, Outcome = "Ok" };
    }
    private static ZoneProgressEventRequest2Packet ValidRequest(ClientJoin2Packet join) => new ZoneProgressEventRequest2Packet { AttemptId = Id(111), HolderId = "00000000000000000000000000000017", RequestId = "00000000000000000000000000000018", ZoneId = join.ZoneId, RuntimeGeneration = join.ZoneGeneration, UserId = join.UserId, SessionEpoch = join.SessionEpoch, PlacementId = join.PlacementId, Mode = "Active", FencingToken = 7, ExpiresUnixMilliseconds = DateTimeOffset.UtcNow.AddSeconds(11).ToUnixTimeMilliseconds(), SavedBytes = new byte[] { 1 } };
    private static ClientJoin2Packet Join(int first) => new ClientJoin2Packet { ProtocolVersion = 2, SessionId = Id(first), UserId = "user" + first, AuthSessionId = Id(first + 1), SessionEpoch = 2, ConsumerEpoch = 3, ConsumerClaimId = Id(first + 3), GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7, PlacementId = Id(first + 4), ZoneId = Zone, ZoneName = "forest", ZoneGeneration = 7, AdmissionAttemptId = Id(first + 5), AdmissionPurpose = "Initial", TransferId = string.Empty };
    private static int SerializedLength(ZoneProgressEventRequest2Packet value) { var processor = new NetPacketProcessor(); var writer = new NetDataWriter(); processor.Write(writer, value); return writer.Length; }
    private static string Hash(byte[] bytes) { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant(); }
    private static string Id(int value) => "00000000-0000-0000-0000-" + value.ToString("D12");
    private static object GetField(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    private static void SetField(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
    private static void SetAutoProperty(object target, string name, object value) => target.GetType().GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
    private static void SetStaticField(Type type, string name, object value) => type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, value);
    private static object Invoke(object target, string name, params object[] values) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, values);

    private sealed class GatewayClient
    {
        internal readonly NetPacketProcessor Processor = new NetPacketProcessor();
        internal readonly NetPacketProcessor EventProcessor = new NetPacketProcessor();
        internal readonly BoundedEventChannelPolicy EventPolicy;
        internal readonly NetManager Manager;
        internal NetPeer Peer;
        internal readonly List<ZoneInitialAdmissionResult2Packet> Ready = new List<ZoneInitialAdmissionResult2Packet>();
        internal readonly List<ZoneAdmissionCommittedReceipt2Packet> Receipts = new List<ZoneAdmissionCommittedReceipt2Packet>();
        internal readonly List<ZoneProgressEventRequest2Packet> Events = new List<ZoneProgressEventRequest2Packet>();
        internal readonly List<ZoneGatherPermitGrant2Packet> Grants = new List<ZoneGatherPermitGrant2Packet>();
        internal readonly List<ZoneGatherPermitReleaseReceipt2Packet> ReleaseReceipts = new List<ZoneGatherPermitReleaseReceipt2Packet>();
        internal readonly List<ZoneSourceRetireReceipt2Packet> SourceReceipts = new List<ZoneSourceRetireReceipt2Packet>();
        internal readonly List<ZoneNormalCloseReady2Packet> NormalReady = new List<ZoneNormalCloseReady2Packet>();
        internal readonly List<ZoneTransferRetirementApplied2Packet> Applied = new List<ZoneTransferRetirementApplied2Packet>();
        internal readonly List<ZoneNormalRetirementApplied2Packet> NormalApplied = new List<ZoneNormalRetirementApplied2Packet>();
        internal GatewayClient()
        {
            var listener = new EventBasedNetListener();
            EventPolicy = new BoundedEventChannelPolicy(
                new BoundedEventChannelCapacity(2, 1),
                BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>());
            Manager = new NetManager(listener)
            {
                AutoRecycle = true,
                ChannelsCount = NetworkManagerBase.ZoneServerChannelCount,
                MtuDiscovery = false,
                MtuOverride = 0,
            };
            Manager.ConfigureChannelThreeFragmentPolicy(EventPolicy);
            Processor.SubscribeReusable<ZoneRegisterPacket>(_ => { });
            Processor.SubscribeReusable<ZoneRegister2Packet>(_ => { });
            Processor.SubscribeReusable<ZoneRegister3Packet>(_ => { });
            Processor.SubscribeReusable<ZoneRegister4Packet>(_ => { });
            Processor.SubscribeReusable<ClientLeavePacket>(_ => { });
            Processor.SubscribeReusable<NetworkPackets.Entity.DespawnEntityPacket>(_ => { });
            Processor.SubscribeReusable<NetworkPackets.Entity.SpawnEntityPacket>(_ => { });
            Processor.SubscribeReusable<NetworkPackets.Combat.EntityHealthPacket>(_ => { });
            Processor.SubscribeReusable<TargetedPacket, NetPeer>((_, _) => { });
            Processor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((packet, _) => Ready.Add(new ZoneInitialAdmissionResult2Packet { Outcome = packet.Outcome, AdmissionAttemptId = packet.AdmissionAttemptId }));
            Processor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((_, __) => { });
            Processor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((packet, _) => Receipts.Add(new ZoneAdmissionCommittedReceipt2Packet { AdmissionAttemptId = packet.AdmissionAttemptId }));
            Processor.SubscribeReusable<ZoneGatherPermitGrant2Packet, NetPeer>((packet, _) => Grants.Add(new ZoneGatherPermitGrant2Packet { ProtocolVersion = packet.ProtocolVersion, SessionId = packet.SessionId, PermitId = packet.PermitId, CommandEpoch = packet.CommandEpoch, Sequence = packet.Sequence, Operation = packet.Operation, CommandInputHash = packet.CommandInputHash, FrozenRequestByteCount = packet.FrozenRequestByteCount }));
            Processor.SubscribeReusable<ZoneGatherPermitReleaseReceipt2Packet, NetPeer>((packet, _) => ReleaseReceipts.Add(new ZoneGatherPermitReleaseReceipt2Packet { ProtocolVersion = packet.ProtocolVersion, SessionId = packet.SessionId, PermitId = packet.PermitId, CommandEpoch = packet.CommandEpoch, Sequence = packet.Sequence, Operation = packet.Operation, CommandInputHash = packet.CommandInputHash, FrozenRequestByteCount = packet.FrozenRequestByteCount }));
            Processor.SubscribeReusable<ZoneGatherPermitRecoveryOffer2, NetPeer>((_, __) => { });
            Processor.SubscribeReusable<ZoneSourceRetireReceipt2Packet, NetPeer>((packet, _) => SourceReceipts.Add(CopySourceReceipt(packet)));
            Processor.SubscribeReusable<ZoneNormalCloseReady2Packet, NetPeer>((packet, _) => NormalReady.Add(new ZoneNormalCloseReady2Packet { PlacementId = packet.PlacementId, RetirementId = packet.RetirementId, FinalEventSequence = packet.FinalEventSequence }));
            Processor.SubscribeReusable<ZoneTransferDrainReady2Packet, NetPeer>((_, __) => { });
            Processor.SubscribeReusable<ZoneTransferDrainAbortAck2Packet, NetPeer>((_, __) => { });
            Processor.SubscribeReusable<ZoneTransferRetirementApplied2Packet, NetPeer>((packet, _) => Applied.Add(CloneApplied(packet)));
            Processor.SubscribeReusable<ZoneNormalRetirementApplied2Packet, NetPeer>((packet, _) => NormalApplied.Add(CloneNormalApplied(packet)));
            EventProcessor.SubscribeReusable<ZoneProgressEventRequest2Packet, NetPeer>((packet, _) => Events.Add(new ZoneProgressEventRequest2Packet { ProtocolVersion = packet.ProtocolVersion, AttemptId = packet.AttemptId, HolderId = packet.HolderId, RequestId = packet.RequestId, ZoneId = packet.ZoneId, RuntimeGeneration = packet.RuntimeGeneration, UserId = packet.UserId, SessionEpoch = packet.SessionEpoch, PlacementId = packet.PlacementId, Mode = packet.Mode, FencingToken = packet.FencingToken, ExpiresUnixMilliseconds = packet.ExpiresUnixMilliseconds, SavedBytes = (byte[])packet.SavedBytes.Clone() }));
            Processor.SubscribeReusable<ZoneInitialAdmissionCleanupProof2Packet>(_ => { });
            Processor.SubscribeReusable<ZoneInitialAdmissionCleanupAckReceipt2Packet>(_ => { });
            listener.NetworkReceiveEvent += (peer, reader, channel, delivery) =>
            {
                if (channel == NetworkManagerBase.ZoneEventChannel)
                {
                    Assert.That(delivery, Is.EqualTo(DeliveryMethod.ReliableOrdered));
                    EventProcessor.ReadAllPackets(reader, peer);
                }
                else
                {
                    Processor.ReadAllPackets(reader, peer);
                }
                reader.Recycle();
            };
        }
        private static ZoneTransferRetirementApplied2Packet CloneApplied(ZoneTransferRetirementApplied2Packet p){var x=new ZoneTransferRetirementApplied2Packet{FinalEventSequence=p.FinalEventSequence,RetirementId=p.RetirementId,SourceRetireReceiptId=p.SourceRetireReceiptId,AppliedId=p.AppliedId};ZoneTransferOrchestrationCanonical.CopyIdentity(p,x);return x;}
        private static ZoneNormalRetirementApplied2Packet CloneNormalApplied(ZoneNormalRetirementApplied2Packet p)=>new ZoneNormalRetirementApplied2Packet{ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,RetirementId=p.RetirementId,RetirementReason=p.RetirementReason,FinalEventSequence=p.FinalEventSequence,SourceRetireReceiptId=p.SourceRetireReceiptId,AppliedId=p.AppliedId};
    }

    private sealed class NetworkEntityAllocatorStateScope : IDisposable
    {
        private readonly Queue<int> _freeLocalIds;
        private readonly int[] _savedFreeLocalIds;
        private readonly Dictionary<int, GameObject> _entities;
        private readonly Dictionary<int, GameObject> _savedEntities;
        private readonly FieldInfo _nextLocalIdField;
        private readonly int _savedNextLocalId;
        private readonly FieldInfo _serverZoneIdField;
        private readonly int _savedServerZoneId;

        internal NetworkEntityAllocatorStateScope()
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            FieldInfo freeField = typeof(NetworkEntityManager).GetField("freeLocalIds", flags);
            FieldInfo entitiesField = typeof(NetworkEntityManager).GetField("entities", flags);
            _nextLocalIdField = typeof(NetworkEntityManager).GetField("nextLocalId", flags);
            _serverZoneIdField = typeof(NetworkEntityManager).GetField("serverZoneId", flags);
            if (freeField == null || entitiesField == null || _nextLocalIdField == null || _serverZoneIdField == null) throw new InvalidOperationException("NetworkEntityManager allocator fields were not found.");
            _freeLocalIds = (Queue<int>)freeField.GetValue(null);
            _entities = (Dictionary<int, GameObject>)entitiesField.GetValue(null);
            _savedFreeLocalIds = _freeLocalIds.ToArray();
            _savedEntities = new Dictionary<int, GameObject>(_entities);
            _savedNextLocalId = (int)_nextLocalIdField.GetValue(null);
            _savedServerZoneId = (int)_serverZoneIdField.GetValue(null);
            _freeLocalIds.Clear();
            _entities.Clear();
        }

        public void Dispose()
        {
            _freeLocalIds.Clear();
            _entities.Clear();
            foreach (int id in _savedFreeLocalIds) _freeLocalIds.Enqueue(id);
            foreach (KeyValuePair<int, GameObject> pair in _savedEntities) _entities.Add(pair.Key, pair.Value);
            _nextLocalIdField.SetValue(null, _savedNextLocalId);
            _serverZoneIdField.SetValue(null, _savedServerZoneId);
        }
    }

    private sealed class BlockingProvider : IZoneOutboxOwnershipLeaseProvider
    {
        internal BlockingLease Last { get; private set; }
        internal int DisposeCount;
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { Last = new BlockingLease(identity, mode, this); return Last; }
    }

    private sealed class BlockingLease : IZoneOutboxAuthoritativeLease
    {
        private DateTime _expiry = DateTime.UtcNow.AddMinutes(1);
        private readonly BlockingProvider _owner;
        internal ManualResetEventSlim Blocker;
        internal readonly ManualResetEventSlim Blocked = new ManualResetEventSlim(false);
        public BlockingLease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, BlockingProvider owner) { Identity = identity; Mode = mode; _owner = owner; }
        public ZoneOutboxIdentity Identity { get; }
        public ZoneOutboxOwnershipMode Mode { get; }
        public long FencingToken => 7;
        public bool IsCurrent => _expiry > DateTime.UtcNow;
        public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof)
        {
            ManualResetEventSlim blocker = Blocker;
            if (blocker != null) { Blocker = null; Blocked.Set(); blocker.Wait(1000); }
            if (!IsCurrent) { proof = null; return false; }
            if (_expiry - DateTime.UtcNow < minimumRemaining) _expiry = DateTime.UtcNow.AddSeconds(11);
            proof = new ZoneOutboxLeaseProof(Identity, Mode, FencingToken, "00000000000000000000000000000017", "00000000000000000000000000000018", _expiry);
            return true;
        }
        public void Dispose() { Interlocked.Increment(ref _owner.DisposeCount); }
    }
}
