using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using NUnit.Framework;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;
using UnityEngine;
using UnityEngine.TestTools;

public sealed class ZoneTransferSkillHandoffUdpTests
{
    private const string ZoneId = "00000000-0000-0000-0000-000000000013";
    private string _directory;
    private GameObject _object;
    private Server _server;
    private GatewayConnector _connector;
    private ZonePlacementOutboxRuntime _runtime;
    private ZoneOutboxRuntimeHost _host;
    private NetManager _primaryGateway;
    private NetManager _otherGateway;
    private int _instantiateCount;
    private DateTime _retryNow;

    [SetUp]
    public void SetUp()
    {
        LogAssert.ignoreFailingMessages = true;
        _instantiateCount = 0;
        _retryNow = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        GatewayConnector.GatherPermitControlRetryUtcNowForTests = () => _retryNow;
        _directory = Path.Combine(Path.GetTempPath(), "skill-handoff-udp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _object = new GameObject("ZoneTransferSkillHandoffUdpTests");
        _server = _object.AddComponent<Server>();
        _connector = _object.AddComponent<GatewayConnector>();
        Invoke(_server, "Awake");
        _server.NetManager.Stop();
        Assert.That(_server.NetManager.Start(0), Is.True);
        Invoke(_connector, "Awake");
        Invoke(_connector, "Start");
        var registrar = _object.AddComponent<ZoneManagerRegistrar>();
        SetAutoProperty(registrar, "ZoneId", ZoneId);
        SetAutoProperty(registrar, "ZoneGeneration", 7L);
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 2, 2, 8192);
        _host = new ZoneOutboxRuntimeHost(_runtime, new ZoneOutboxLifecycleRegistry(2));
        GatewayZoneEventTransportAdapter transport = new GatewayZoneEventTransportAdapter(_server, _ => true);
        ZoneOutboxEventSender sender = new ZoneOutboxEventSender(_host, transport, 2);
        SetField(_connector, "zoneOutboxMaximumActivePlacements", 2);
        SetField(_connector, "_registrar", registrar);
        SetField(_connector, "_outboxRuntimeHost", _host);
        SetField(_connector, "_outboxAdmission", new ZoneOutboxAdmissionCoordinator(_host, new ZoneOutboxStorageLocator(_directory),
            new ZoneOutboxLimits(8, 8192, TimeSpan.FromMinutes(5), 65536), 2));
        SetField(_connector, "_outboxEventTransport", transport);
        SetField(_connector, "_outboxEventSender", sender);
        _server.AddPacketHandler(_connector);
        NetworkEntitySpawner.EditorInstantiateOverride = (_, position, _, _, _, _) =>
        {
            _instantiateCount++;
            var player = new GameObject("SkillHandoffPreparedPlayer");
            player.transform.position = position;
            return Task.FromResult(player);
        };
    }

    [TearDown]
    public void TearDown()
    {
        NetworkEntitySpawner.EditorInstantiateOverride = null;
        GatewayConnector.EditorAfterTransferInstantiationForTests = null;
        GatewayConnector.EditorAfterTransferGameplayRegistrationForTests = null;
        GatewayConnector.EditorBeforeTransferActivationCompletionForTests = null;
        GatewayConnector.GatherPermitControlRetryUtcNowForTests = null;
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        _otherGateway?.Stop();
        _primaryGateway?.Stop();
        if (_host != null)
        {
            _host.Dispose();
            PumpLocal(() => _host.ShutdownCompleted);
        }
        if (_object != null) UnityEngine.Object.DestroyImmediate(_object);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        LogAssert.ignoreFailingMessages = false;
    }

    [Test]
    public void ProductionUdpPath_FailsClosedWithoutConfiguredHandoffAuthority()
    {
        var listener = new EventBasedNetListener();
        _primaryGateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor();
        int readyCount = 0;
        int acknowledgementCount = 0;
        int targetedPackets = 0;
        SubscribeControlNoise(processor, packet => { if (packet.Outcome == "Ready") readyCount++; }, () => targetedPackets++);
        processor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => acknowledgementCount++);
        listener.NetworkReceiveEvent += (peer, reader, _, __) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_primaryGateway.Start(0), Is.True);
        NetPeer peer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor, () => GatewayPeerCount() == 1);

        ClientJoin2Packet join = Join(60);
        Send(peer, processor, join);
        PumpUntilIdle();
        Assert.That(readyCount, Is.EqualTo(0));
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(1));
        AssertPreparedHasNoGameplayEffects(join, targetedPackets);
        Send(peer, processor, Packet(Payload(join, 140, "strike", 1), Key()));
        PumpUntilIdle();
        Assert.That(readyCount, Is.EqualTo(0));
        Assert.That(acknowledgementCount, Is.EqualTo(0));
        Assert.That(GetField(_connector, "_transferSkillHandoffs"), Is.Null);
        AssertPreparedHasNoGameplayEffects(join, targetedPackets);
        Send(peer, processor, Cancel(join));
        Pump(() => PendingRemoteJoinCount() == 0);
    }

    [Test]
    public void ProductionUdpPath_PreDrainNegativeResultRetriesUntilExactCancel()
    {
        ((ZoneOutboxAdmissionCoordinator)GetField(_connector, "_outboxAdmission")).Dispose();
        SetField(_connector, "zoneOutboxMaximumActivePlacements", 1);
        SetField(_connector, "_outboxAdmission", new ZoneOutboxAdmissionCoordinator(_host, new ZoneOutboxStorageLocator(_directory),
            new ZoneOutboxLimits(8, 8192, TimeSpan.FromMinutes(5), 65536), 1));
        byte[] key = Key();
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.True);
        var listener = new EventBasedNetListener();
        _primaryGateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor();
        int ready = 0, handoffAck = 0, negative = 0;
        ZoneInitialAdmissionResult2Packet lastNegative = null;
        SubscribeControlNoise(processor, packet =>
        {
            if (packet.Outcome == "Ready") ready++;
            else { negative++; lastNegative = Copy(packet); }
        });
        processor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => handoffAck++);
        listener.NetworkReceiveEvent += (peer, reader, _, __) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_primaryGateway.Start(0), Is.True);
        NetPeer peer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor, () => GatewayPeerCount() == 1);

        ClientJoin2Packet join = Join(64);
        Send(peer, processor, join);
        Send(peer, processor, Packet(Payload(join, 144, "strike", 1), key));
        Pump(() => ready == 1 && handoffAck == 1 && PreparedTransferCount() == 1);

        Invoke(_connector, "HandleNegativeRemoteInitialAdmissionResult", Negative(join, "AdmissionTimeout"));
        Pump(() => negative == 1 && PreparedTransferCount() == 0 && _connector.NegativeAdmissionRetryCountForTests == 1);
        Assert.That(lastNegative.ProtocolVersion, Is.EqualTo(join.ProtocolVersion));
        Assert.That(lastNegative.AdmissionAttemptId, Is.EqualTo(join.AdmissionAttemptId));
        Assert.That(lastNegative.ConsumerClaimId, Is.EqualTo(join.ConsumerClaimId));

        _retryNow = _retryNow.AddSeconds(3);
        Pump(() => negative == 2);
        ZoneInitialAdmissionCancel2Packet wrong = Cancel(join);
        wrong.ConsumerClaimId = Id(999);
        Send(peer, processor, wrong);
        PumpUntilIdle();
        Assert.That(_connector.NegativeAdmissionRetryCountForTests, Is.EqualTo(1), "only the exact authenticated cancel acknowledges the retained negative result");

        ZoneInitialAdmissionCancel2Packet malformed = Cancel(join);
        malformed.AdmissionAttemptId = null;
        Invoke(_connector, "OnInitialAdmissionCancel2", malformed, ServerPeerFor(_primaryGateway));
        Assert.That(_connector.NegativeAdmissionRetryCountForTests, Is.EqualTo(1), "a malformed cancel cannot throw or acknowledge the retained result");

        Send(peer, processor, Cancel(join));
        Pump(() => _connector.NegativeAdmissionRetryCountForTests == 0);
        Assert.That(AdmissionPendingCount(), Is.EqualTo(1), "the pre-drain cancellation leaves recovery to the coordinator instead of recreating a transfer admission");
        ClientJoin2Packet next = Join(74);
        Send(peer, processor, Packet(Payload(next, 154, "strike", 1), key));
        Send(peer, processor, next);
        PumpUntilIdle();
        Assert.That(EarlyTransferCount(), Is.EqualTo(0), "the coordinator RecoveryRequired reservation keeps the handoff-first cache within A");
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(0));
        Assert.That(AdmissionPendingCount(), Is.EqualTo(1));
    }

    [Test]
    public void ProductionUdpPath_ControlQueueBackpressureRetainsPreparedReadyWithoutDuplicateAmplification()
    {
        byte[] key = Key();
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.True);
        var listener = new EventBasedNetListener();
        _primaryGateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor();
        int readyCount = 0;
        int acknowledgementCount = 0;
        int targetedPackets = 0;
        SubscribeControlNoise(processor, packet => { if (packet.Outcome == "Ready") readyCount++; }, () => targetedPackets++);
        processor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => acknowledgementCount++);
        listener.NetworkReceiveEvent += (peer, reader, _, __) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_primaryGateway.StartInManualMode(0), Is.True);
        NetPeer peer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor, () => GatewayPeerCount() == 1);

        ClientJoin2Packet firstJoin = Join(70);
        ClientJoin2Packet secondJoin = Join(80);
        Send(peer, processor, firstJoin);
        _primaryGateway.ManualUpdate(1f);
        PumpServerOnlyUntil(() => PendingRemoteJoinCount() == 1);
        Send(peer, processor, Packet(Payload(firstJoin, 150, "strike", 1), key));
        _primaryGateway.ManualUpdate(1f);
        PollServerOnly();
        Send(peer, processor, secondJoin);
        _primaryGateway.ManualUpdate(1f);
        PumpServerOnlyUntil(() => PendingRemoteJoinCount() == 2);
        Send(peer, processor, Packet(Payload(secondJoin, 160, "strike", 1), key));
        _primaryGateway.ManualUpdate(1f);
        PollServerOnly();
        PumpHostOnlyUntil(() => AdmissionResultQueueCount() == 2);

        NetPeer serverPeer = ServerPeerFor(_primaryGateway);
        MaintainControlQueueAtCapacityCheck(serverPeer, 64, 'Q');
        Invoke(_connector, "DrainRemoteOutboxAdmission");
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        Assert.That(readyCount, Is.EqualTo(0));
        Assert.That(PreparedTransferCount(), Is.EqualTo(2));
        Assert.That(AdmissionPendingCount(), Is.EqualTo(2));
        object firstPrepared = PreparedTransfer(firstJoin.SessionId);
        object secondPrepared = PreparedTransfer(secondJoin.SessionId);
        Assert.That(GetField(firstPrepared, "ReadyQueueAccepted"), Is.False);
        Assert.That(GetField(secondPrepared, "ReadyQueueAccepted"), Is.False);
        DateTime retryDeadline = (DateTime)GetField(firstPrepared, "NextReadySendUtc");
        int retryExponent = (int)GetField(firstPrepared, "ReadyRetryExponent");
        Assert.That(retryDeadline, Is.EqualTo(_retryNow.AddMilliseconds(100)));
        Assert.That(retryExponent, Is.EqualTo(1));
        Assert.That(GetField(secondPrepared, "NextReadySendUtc"), Is.EqualTo(retryDeadline));
        Assert.That(GetField(secondPrepared, "ReadyRetryExponent"), Is.EqualTo(retryExponent));
        AssertPreparedHasNoGameplayEffects(firstJoin, targetedPackets);

        Send(peer, processor, Packet(Payload(firstJoin, 150, "strike", 1), key));
        _primaryGateway.ManualUpdate(1f);
        PollServerOnly();
        Assert.That(TransferLedgerCount(), Is.EqualTo(0), "a Prepared capability is unusable until Ready reaches the real control queue");
        Assert.That(acknowledgementCount, Is.EqualTo(0));

        Send(peer, processor, Copy(firstJoin));
        _primaryGateway.ManualUpdate(1f);
        PollServerOnly();
        Assert.That(GetField(firstPrepared, "NextReadySendUtc"), Is.EqualTo(retryDeadline));
        Assert.That(GetField(firstPrepared, "ReadyRetryExponent"), Is.EqualTo(retryExponent));
        Assert.That(PreparedTransferCount(), Is.EqualTo(2));

        PumpNetworkOnlyUntil(() => serverPeer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true) < 64);
        MaintainControlQueueAtCapacityCheck(serverPeer, 63, 'R');
        _retryNow = retryDeadline;
        Invoke(_connector, "DrainRemoteOutboxAdmission");
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        Assert.That(GetField(firstPrepared, "ReadyQueueAccepted"), Is.False);
        Assert.That(GetField(secondPrepared, "ReadyQueueAccepted"), Is.True, "persistent round robin must give the second Prepared the first single-slot retry turn");
        Assert.That(PreparedTransferCount(), Is.EqualTo(2));
        Assert.That(AdmissionPendingCount(), Is.EqualTo(2));

        PumpNetworkOnlyUntil(() => serverPeer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true) < 64);
        MaintainControlQueueAtCapacityCheck(serverPeer, 63, 'S');
        _retryNow = (DateTime)GetField(firstPrepared, "NextReadySendUtc");
        Invoke(_connector, "DrainRemoteOutboxAdmission");
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        Assert.That(GetField(firstPrepared, "ReadyQueueAccepted"), Is.True, "the next single-slot retry turn must reach the formerly first Prepared");
        Assert.That(GetField(secondPrepared, "ReadyQueueAccepted"), Is.True);
        Assert.That(PreparedTransferCount(), Is.EqualTo(2));
        Assert.That(AdmissionPendingCount(), Is.EqualTo(2), "control transport never releases either unresolved A slot");
        Pump(() => readyCount >= 2);
        AssertPreparedHasNoGameplayEffects(firstJoin, targetedPackets);

        Send(peer, processor, Cancel(firstJoin));
        Pump(() => PreparedTransferCount() == 1);
        Send(peer, processor, Cancel(secondJoin));
        Pump(() => PreparedTransferCount() == 0);
        AssertPreparedHasNoGameplayEffects(firstJoin, targetedPackets);
    }

    [Test]
    public void ProductionUdpPath_EnforcesExactPreparedPeerCatalogAndBoundedStableAcknowledgement()
    {
        byte[] key = Key();
        SetField(_connector, "zoneOutboxMaximumActivePlacements", 1);
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.True);
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.False,
            "remote V2 handoff configuration is immutable once installed");
        SetField(_connector, "zoneOutboxMaximumActivePlacements", 2);

        var primaryListener = new EventBasedNetListener();
        _primaryGateway = new NetManager(primaryListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var primaryProcessor = new NetPacketProcessor();
        var readyCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var admissionOutcomes = new List<string>();
        var acknowledgements = new List<ReceivedAck>();
        int targetedPackets = 0;
        int committedReceipts = 0;
        byte receivingChannel = byte.MaxValue;
        SubscribeControlNoise(primaryProcessor, packet =>
            {
                admissionOutcomes.Add(packet.AdmissionAttemptId + ":" + packet.Outcome + ":" + packet.Reason);
                if (packet.Outcome == "Ready") readyCounts[packet.AdmissionAttemptId] = ReadyCount(readyCounts, packet.AdmissionAttemptId) + 1;
            },
            () => targetedPackets++);
        primaryProcessor.SubscribeReusable<ZoneAdmissionCommittedReceipt2Packet, NetPeer>((_, __) => committedReceipts++);
        primaryProcessor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((packet, _) =>
            acknowledgements.Add(new ReceivedAck(packet, receivingChannel)));
        primaryListener.NetworkReceiveEvent += (peer, reader, channel, _) =>
        {
            receivingChannel = channel;
            primaryProcessor.ReadAllPackets(reader, peer);
            reader.Recycle();
        };
        Assert.That(_primaryGateway.Start(0), Is.True);
        NetPeer primaryPeer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => primaryPeer.ConnectionState == ConnectionState.Connected);
        Authenticate(primaryPeer, primaryProcessor, () => GatewayPeerCount() == 1);

        ClientJoin2Packet firstJoin = Join(10);
        ClientJoin2Packet secondJoin = Join(30);
        ZoneTransferSkillHandoffPayload first = Payload(firstJoin, 90, "strike", 500);
        ZoneTransferSkillHandoff2Packet firstPacket = Packet(first, key);
        Send(primaryPeer, primaryProcessor, firstJoin);
        PumpUntilIdle();
        Assert.That(ReadyCount(readyCounts, firstJoin.AdmissionAttemptId), Is.EqualTo(0));
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(1));
        AssertPreparedHasNoGameplayEffects(firstJoin, targetedPackets);

        ZoneTransferSkillHandoff2Packet wrongMac = Packet(first, key); wrongMac.Mac = new string('0', 64);
        Send(primaryPeer, primaryProcessor, wrongMac); PumpUntilIdle(); Assert.That(acknowledgements, Is.Empty);
        ZoneTransferSkillHandoff2Packet wrongHash = Packet(first, key); wrongHash.PayloadHash = new string('0', 64);
        Send(primaryPeer, primaryProcessor, wrongHash); PumpUntilIdle(); Assert.That(acknowledgements, Is.Empty);
        Send(primaryPeer, primaryProcessor, Packet(Payload(firstJoin, 91, "unknown", 1), key));
        PumpUntilIdle(); Assert.That(acknowledgements, Is.Empty);
        Send(primaryPeer, primaryProcessor, Packet(Payload(firstJoin, 92, "strike", 5001), key));
        PumpUntilIdle(); Assert.That(acknowledgements, Is.Empty);
        Send(primaryPeer, primaryProcessor, Packet(Payload(ChangedAttempt(firstJoin), 93, "strike", 1), key));
        PumpUntilIdle(); Assert.That(acknowledgements, Is.Empty);
        Send(primaryPeer, primaryProcessor, Packet(Payload(ChangedGeneration(firstJoin), 94, "strike", 1), key));
        PumpUntilIdle(); Assert.That(acknowledgements, Is.Empty);
        byte[] malformedCanonicalBytes = first.CanonicalBytes();
        malformedCanonicalBytes[Find(malformedCanonicalBytes, Encoding.UTF8.GetBytes("strike"))] = 0xff;
        Send(primaryPeer, primaryProcessor, RawPacket(malformedCanonicalBytes, key));
        PumpUntilIdle(); Assert.That(acknowledgements, Is.Empty, "a correctly hashed and MACed noncanonical UTF-8 payload must still be rejected");

        var otherListener = new EventBasedNetListener();
        _otherGateway = new NetManager(otherListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var otherProcessor = new NetPacketProcessor();
        int otherAcks = 0;
        SubscribeControlNoise(otherProcessor, _ => { });
        otherProcessor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => otherAcks++);
        otherListener.NetworkReceiveEvent += (peer, reader, _, __) => { otherProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_otherGateway.Start(0), Is.True);
        NetPeer otherPeer = _otherGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        PumpAll(() => otherPeer.ConnectionState == ConnectionState.Connected, _primaryGateway, _otherGateway);
        Authenticate(otherPeer, otherProcessor, () => GatewayPeerCount() == 2, _primaryGateway, _otherGateway);
        Send(otherPeer, otherProcessor, firstPacket);
        PumpAllUntilIdle(_primaryGateway, _otherGateway);
        Assert.That(otherAcks, Is.EqualTo(0), "an authenticated peer other than the Prepared session owner must not receive an ACK");

        Send(primaryPeer, primaryProcessor, firstPacket);
        PumpAll(() => acknowledgements.Count == 1 && ReadyCount(readyCounts, firstJoin.AdmissionAttemptId) == 1, _primaryGateway, _otherGateway);
        object firstPrepared = PreparedTransfer(firstJoin.SessionId);
        DateTime retryDeadline = (DateTime)GetField(firstPrepared, "NextReadySendUtc");
        int retryExponent = (int)GetField(firstPrepared, "ReadyRetryExponent");
        Send(primaryPeer, primaryProcessor, Copy(firstJoin));
        PumpAllUntilIdle(_primaryGateway, _otherGateway);
        Assert.That(ReadyCount(readyCounts, firstJoin.AdmissionAttemptId), Is.EqualTo(1));
        Assert.That(GetField(firstPrepared, "NextReadySendUtc"), Is.EqualTo(retryDeadline));
        Assert.That(GetField(firstPrepared, "ReadyRetryExponent"), Is.EqualTo(retryExponent), "duplicate joins must not reset or amplify the retained Ready cadence");
        _retryNow = retryDeadline;
        PumpAll(() => ReadyCount(readyCounts, firstJoin.AdmissionAttemptId) == 2, _primaryGateway, _otherGateway);
        ReceivedAck firstAck = acknowledgements[0];
        Assert.That(firstAck.Channel, Is.EqualTo(NetworkManagerBase.ControlChannel));
        Assert.That(firstAck.HandoffId, Is.EqualTo(first.HandoffId));
        Assert.That(firstAck.TransferId, Is.EqualTo(first.TransferId));
        Assert.That(firstAck.PayloadHash, Is.EqualTo(first.PayloadHash()));
        Assert.That(firstAck.PayloadBase64, Is.EqualTo(first.EncodeBase64()));
        Assert.That(TransferLedgerCount(), Is.EqualTo(1));
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.False,
            "live unresolved imports must not be replaced by a configuration retry");
        Assert.That(TransferLedgerCount(), Is.EqualTo(1));
        AssertPreparedHasNoGameplayEffects(firstJoin, targetedPackets);

        ZoneTransferSkillHandoffPayload second = Payload(secondJoin, 95, "strike", 1);
        Send(primaryPeer, primaryProcessor, secondJoin);
        PumpAllUntilIdle(_primaryGateway, _otherGateway);
        Assert.That(ReadyCount(readyCounts, secondJoin.AdmissionAttemptId), Is.EqualTo(0));
        Send(primaryPeer, primaryProcessor, Packet(second, key));
        PumpAllUntilIdle(_primaryGateway, _otherGateway);
        Assert.That(ReadyCount(readyCounts, secondJoin.AdmissionAttemptId), Is.EqualTo(1), string.Join(" | ", admissionOutcomes));
        Assert.That(acknowledgements.Count, Is.EqualTo(1), "A saturation must retain the first unresolved handoff and reject new imports");
        Assert.That(TransferLedgerCount(), Is.EqualTo(1));
        Assert.That(PreparedTransferCount(), Is.EqualTo(2));

        Send(primaryPeer, primaryProcessor, Committed(firstJoin));
        PumpAllUntilIdle(_primaryGateway, _otherGateway);
        Assert.That(committedReceipts, Is.EqualTo(0), "a generic Transfer commit must not enter the durable Transfer activation lifecycle");
        AssertPreparedHasNoGameplayEffects(firstJoin, targetedPackets);

        Send(primaryPeer, primaryProcessor, firstPacket);
        PumpAll(() => acknowledgements.Count == 2, _primaryGateway, _otherGateway);
        Assert.That(acknowledgements[1].Acknowledgement, Is.EqualTo(firstAck.Acknowledgement));
        Assert.That(acknowledgements[1].PayloadHash, Is.EqualTo(firstAck.PayloadHash));
        Assert.That(TransferLedgerCount(), Is.EqualTo(1));

        Send(primaryPeer, primaryProcessor, Cancel(firstJoin));
        PumpAllUntilIdle(_primaryGateway, _otherGateway);
        Send(primaryPeer, primaryProcessor, firstPacket);
        PumpAllUntilIdle(_primaryGateway, _otherGateway);
        Assert.That(acknowledgements.Count, Is.EqualTo(2), "cancel must revoke the Prepared capability even for an already imported exact duplicate");
        Assert.That(TransferLedgerCount(), Is.EqualTo(1), "transport cancellation does not silently reclaim an unresolved import obligation");
        Assert.That(PreparedTransferCount(), Is.EqualTo(1));
        AssertPreparedHasNoGameplayEffects(firstJoin, targetedPackets);

        _primaryGateway.Stop();
        PumpAll(() => GatewayPeerCount() == 1, _otherGateway);
        Assert.That(PreparedTransferCount(), Is.EqualTo(0));
        AssertPreparedHasNoGameplayEffects(secondJoin, targetedPackets);
        Send(otherPeer, otherProcessor, Packet(second, key));
        PumpAllUntilIdle(_otherGateway);
        Assert.That(otherAcks, Is.EqualTo(0), "disconnect and replacement must not transfer the Prepared capability to another authenticated peer");
        Assert.That(TransferLedgerCount(), Is.EqualTo(1));
    }

    [Test]
    public void ProductionUdpPath_JoinFirstRetainsOneSlotAcrossPeerLossAndRequiresExactCurrentReplay()
    {
        byte[] key = Key();
        SetField(_connector, "zoneOutboxMaximumActivePlacements", 1);
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.True);

        var primaryListener = new EventBasedNetListener();
        _primaryGateway = new NetManager(primaryListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var primaryProcessor = new NetPacketProcessor();
        SubscribeControlNoise(primaryProcessor, _ => { });
        primaryProcessor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => { });
        primaryListener.NetworkReceiveEvent += (peer, reader, _, __) => { primaryProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_primaryGateway.Start(0), Is.True);
        NetPeer primaryPeer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => primaryPeer.ConnectionState == ConnectionState.Connected);
        Authenticate(primaryPeer, primaryProcessor, () => GatewayPeerCount() == 1);

        ClientJoin2Packet join = Join(230);
        Send(primaryPeer, primaryProcessor, join);
        Pump(() => PendingRemoteJoinCount() == 1 && AdmissionPendingCount() == 1);
        Assert.That(EarlyTransferCount(), Is.EqualTo(0));
        NetPeer formerServerPeer = ServerPeerFor(_primaryGateway);
        _primaryGateway.Stop();
        Pump(() => GatewayPeerCount() == 0);
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(1));
        Assert.That(AdmissionPendingCount(), Is.EqualTo(1), "peer loss cannot release the unresolved Join-first A slot");
        Assert.That(GetField(((IDictionary)GetField(_connector, "_pendingRemoteInitialJoins"))[join.SessionId], "Peer"), Is.Null);
        Invoke(_connector, "OnInitialAdmissionCancel2", Cancel(join), formerServerPeer);
        Invoke(_connector, "OnClientLeavePacket", new ClientLeavePacket { SessionId = join.SessionId }, formerServerPeer);
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(1), "a disconnected former peer cannot release the retained obligation");
        Assert.That(AdmissionPendingCount(), Is.EqualTo(1));

        var replacementListener = new EventBasedNetListener();
        _otherGateway = new NetManager(replacementListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var replacementProcessor = new NetPacketProcessor();
        int ready = 0;
        int ack = 0;
        SubscribeControlNoise(replacementProcessor, packet => { if (packet.Outcome == "Ready") ready++; });
        replacementProcessor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => ack++);
        replacementListener.NetworkReceiveEvent += (peer, reader, _, __) => { replacementProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_otherGateway.Start(0), Is.True);
        NetPeer replacementPeer = _otherGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        PumpAll(() => replacementPeer.ConnectionState == ConnectionState.Connected, _otherGateway);
        Authenticate(replacementPeer, replacementProcessor, () => GatewayPeerCount() == 1, _otherGateway);

        ClientJoin2Packet conflicting = Copy(join); conflicting.PlacementId = Id(281);
        Send(replacementPeer, replacementProcessor, conflicting);
        PumpAllUntilIdle(_otherGateway);
        Assert.That(GetField(((IDictionary)GetField(_connector, "_pendingRemoteInitialJoins"))[join.SessionId], "Peer"), Is.Null);
        Assert.That(AdmissionPendingCount(), Is.EqualTo(1));

        ClientJoin2Packet competing = Join(240);
        Send(replacementPeer, replacementProcessor, competing);
        PumpAllUntilIdle(_otherGateway);
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(1), "the retained Join-first obligation blocks a distinct second admission");
        Assert.That(AdmissionPendingCount(), Is.EqualTo(1));

        Send(replacementPeer, replacementProcessor, join);
        PumpAllUntilIdle(_otherGateway);
        Assert.That(GetField(((IDictionary)GetField(_connector, "_pendingRemoteInitialJoins"))[join.SessionId], "Peer"), Is.EqualTo(ServerPeerFor(_otherGateway)));
        Send(replacementPeer, replacementProcessor, Packet(Payload(join, 300, "strike", 1), key));
        PumpAll(() => ready == 1 && ack == 1, _otherGateway);
        Assert.That(PreparedTransferCount(), Is.EqualTo(1));
        Assert.That(AdmissionPendingCount(), Is.EqualTo(1));

        Send(replacementPeer, replacementProcessor, Cancel(join));
        PumpAll(() => PreparedTransferCount() == 0, _otherGateway);
    }

    [Test]
    public void ProductionUdpPath_HandoffFirstRetainsOneSlotAcrossAgeConflictAndPeerReplacement()
    {
        byte[] key = Key();
        SetField(_connector, "zoneOutboxMaximumActivePlacements", 1);
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.True);

        var primaryListener = new EventBasedNetListener();
        _primaryGateway = new NetManager(primaryListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var primaryProcessor = new NetPacketProcessor();
        int primaryReady = 0;
        SubscribeControlNoise(primaryProcessor, packet => { if (packet.Outcome == "Ready") primaryReady++; });
        primaryProcessor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => { });
        primaryListener.NetworkReceiveEvent += (peer, reader, _, __) => { primaryProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_primaryGateway.Start(0), Is.True);
        NetPeer primaryPeer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => primaryPeer.ConnectionState == ConnectionState.Connected);
        Authenticate(primaryPeer, primaryProcessor, () => GatewayPeerCount() == 1);

        ClientJoin2Packet join = Join(210);
        ZoneTransferSkillHandoff2Packet handoff = Packet(Payload(join, 270, "strike", 1), key);
        Send(primaryPeer, primaryProcessor, handoff);
        Pump(() => EarlyTransferCount() == 1);
        object early = EarlyTransfer(join.AdmissionAttemptId);
        SetField(early, "StartedUtc", DateTime.MinValue);
        Invoke(_connector, "DrainRemoteOutboxAdmission");
        Assert.That(EarlyTransferCount(), Is.EqualTo(1), "a signed handoff-first obligation has no TTL-based capacity release");

        ClientJoin2Packet conflicting = Copy(join);
        conflicting.PlacementId = Id(280);
        Send(primaryPeer, primaryProcessor, conflicting);
        PumpUntilIdle();
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(0));
        Assert.That(AdmissionPendingCount(), Is.EqualTo(0), "a conflicting Join must not open a second journal beside the retained handoff");
        Assert.That(EarlyTransferCount(), Is.EqualTo(1));

        ClientJoin2Packet competing = Join(220);
        Send(primaryPeer, primaryProcessor, Packet(Payload(competing, 290, "strike", 1), key));
        PumpUntilIdle();
        Assert.That(EarlyTransferCount(), Is.EqualTo(1), "the retained handoff must continue to consume the sole connector admission slot");

        _primaryGateway.Stop();
        Pump(() => GatewayPeerCount() == 0);
        Assert.That(EarlyTransferCount(), Is.EqualTo(1));
        Assert.That(GetField(EarlyTransfer(join.AdmissionAttemptId), "Peer"), Is.Null,
            "peer loss unbinds transport ownership without releasing the unresolved handoff");

        var replacementListener = new EventBasedNetListener();
        _otherGateway = new NetManager(replacementListener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var replacementProcessor = new NetPacketProcessor();
        int replacementReady = 0;
        int replacementAck = 0;
        SubscribeControlNoise(replacementProcessor, packet => { if (packet.Outcome == "Ready") replacementReady++; });
        replacementProcessor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => replacementAck++);
        replacementListener.NetworkReceiveEvent += (peer, reader, _, __) => { replacementProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_otherGateway.Start(0), Is.True);
        NetPeer replacementPeer = _otherGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        PumpAll(() => replacementPeer.ConnectionState == ConnectionState.Connected, _otherGateway);
        Authenticate(replacementPeer, replacementProcessor, () => GatewayPeerCount() == 1, _otherGateway);

        Send(replacementPeer, replacementProcessor, join);
        PumpAllUntilIdle(_otherGateway);
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(0), "a Join alone cannot seize an unbound signed handoff");
        Assert.That(AdmissionPendingCount(), Is.EqualTo(0));
        Assert.That(EarlyTransferCount(), Is.EqualTo(1));

        Send(replacementPeer, replacementProcessor, handoff);
        PumpAllUntilIdle(_otherGateway);
        Assert.That(GetField(EarlyTransfer(join.AdmissionAttemptId), "Peer"), Is.EqualTo(ServerPeerFor(_otherGateway)));
        Send(replacementPeer, replacementProcessor, Cancel(join));
        PumpAll(() => EarlyTransferCount() == 0, _otherGateway);
        Assert.That(AdmissionPendingCount(), Is.EqualTo(0), "the exact current pre-open Cancel is the release boundary");

        Send(replacementPeer, replacementProcessor, handoff);
        PumpAll(() => EarlyTransferCount() == 1, _otherGateway);
        Send(replacementPeer, replacementProcessor, join);
        PumpAll(() => replacementReady == 1 && replacementAck == 1, _otherGateway);
        Assert.That(EarlyTransferCount(), Is.EqualTo(0));
        Assert.That(PendingRemoteJoinCount(), Is.EqualTo(0));
        Assert.That(PreparedTransferCount(), Is.EqualTo(1), "the exact pair atomically moves the single obligation into Prepared");

        Send(replacementPeer, replacementProcessor, Cancel(join));
        PumpAll(() => PreparedTransferCount() == 0, _otherGateway);
        Assert.That(primaryReady, Is.EqualTo(0));
    }

    [Test]
    public void ProductionUdpPath_VisitBackpressureThenPeerLossAbandonsTheSingleDurableActivation()
    {
        byte[] key = Key();
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.True);
        var listener = new EventBasedNetListener();
        _primaryGateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor();
        int ready = 0;
        int handoffAck = 0;
        int activated = 0;
        SubscribeControlNoise(processor, packet => { if (packet.Outcome == "Ready") ready++; });
        processor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => handoffAck++);
        processor.SubscribeReusable<ZoneTransferActivated2Packet, NetPeer>((_, __) => activated++);
        listener.NetworkReceiveEvent += (peer, reader, _, __) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_primaryGateway.Start(0), Is.True);
        NetPeer peer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor, () => GatewayPeerCount() == 1);

        ClientJoin2Packet join = Join(250);
        ZoneTransferSkillHandoffPayload payload = Payload(join, 310, "strike", 1);
        Send(peer, processor, join);
        Send(peer, processor, Packet(payload, key));
        Pump(() => ready == 1 && handoffAck == 1);
        NetPeer formerServerPeer = ServerPeerFor(_primaryGateway);
        SetField(_runtime, "_maxDataJobs", 0);
        ZoneTransferCommit2Packet commit = Commit(new ZoneTransferOrchestrationIdentity(
            payload.HandoffId, payload.TransferId, payload.PayloadHash(), payload.Source, payload.Destination), key);
        Send(peer, processor, commit);
        Pump(() => PreparedTransferCount() == 1 &&
            (bool)GetField(PreparedTransfer(join.SessionId), "GameplayActivated") &&
            !(bool)GetField(PreparedTransfer(join.SessionId), "ActivationStarted"));
        Assert.That(activated, Is.EqualTo(0));
        Assert.That(GetField(PreparedTransfer(join.SessionId), "VisitSubmitted"), Is.False);
        Assert.That(PendingGameplayActivationCount(), Is.EqualTo(1));

        _primaryGateway.Stop();
        Pump(() => GatewayPeerCount() == 0);
        Assert.That(PreparedTransferCount(), Is.EqualTo(0));
        Assert.That(PendingGameplayActivationCount(), Is.EqualTo(1), "the durable Active obligation remains bounded after local gameplay rollback");
        IDictionary markers = (IDictionary)GetField((ZoneOutboxAdmissionCoordinator)GetField(_connector, "_outboxAdmission"), "_gameplayActivationPending");
        Assert.That(markers.Contains(join.AdmissionAttemptId), Is.True, "the abandoned marker remains keyed by the exact durable admission attempt");
        object marker = markers[join.AdmissionAttemptId];
        Assert.That(marker.GetType().GetProperty("Abandoned", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(marker), Is.True);
        Assert.That(_host.Lifecycle.Count, Is.EqualTo(1));
        Assert.That(SessionEntityCount(), Is.EqualTo(0));

        Invoke(_connector, "OnTransferCommit2", commit, formerServerPeer);
        Assert.That(activated, Is.EqualTo(0));
        Assert.That(_instantiateCount, Is.EqualTo(1));
    }

    [TestCase("Null")]
    [TestCase("Throw")]
    [TestCase("OwnerLossAfterAwait")]
    [TestCase("PostSpawnThrow")]
    [TestCase("CompleteRejected")]
    public void ProductionUdpPath_DurableActiveLocalFailureIsAbandonedAndExactCommitCannotRetry(string failure)
    {
        byte[] key = Key();
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.True);
        int attempts = 0;
        NetworkEntitySpawner.EditorInstantiateOverride = (_, _, _, _, _, _) =>
        {
            attempts++;
            if (failure == "Null") return Task.FromResult<GameObject>(null);
            if (failure == "Throw") return Task.FromException<GameObject>(new InvalidOperationException("injected transfer activation failure"));
            return Task.FromResult(new GameObject("InjectedTransferActivationPlayer"));
        };
        var listener = new EventBasedNetListener();
        _primaryGateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor();
        int ready = 0, handoffAck = 0, activated = 0, targeted = 0;
        SubscribeControlNoise(processor, packet => { if (packet.Outcome == "Ready") ready++; }, () => targeted++);
        processor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => handoffAck++);
        processor.SubscribeReusable<ZoneTransferActivated2Packet, NetPeer>((_, __) => activated++);
        listener.NetworkReceiveEvent += (peer, reader, _, __) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_primaryGateway.Start(0), Is.True);
        NetPeer peer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor, () => GatewayPeerCount() == 1);

        ClientJoin2Packet join = Join(320);
        ZoneTransferSkillHandoffPayload payload = Payload(join, 380, "strike", 1);
        Send(peer, processor, join); Send(peer, processor, Packet(payload, key));
        Pump(() => ready == 1 && handoffAck == 1);
        if (failure == "OwnerLossAfterAwait")
        {
            NetPeer serverPeer = ServerPeerFor(_primaryGateway);
            GatewayConnector.EditorAfterTransferInstantiationForTests = () =>
            {
                object peers = GetField(_connector, "_gatewayPeers");
                peers.GetType().GetMethod("Remove").Invoke(peers, new object[] { serverPeer });
            };
        }
        if (failure == "PostSpawnThrow")
            GatewayConnector.EditorAfterTransferGameplayRegistrationForTests = () => throw new InvalidOperationException("injected after gameplay registration");
        if (failure == "CompleteRejected")
            GatewayConnector.EditorBeforeTransferActivationCompletionForTests = () =>
                ((ZoneOutboxAdmissionCoordinator)GetField(_connector, "_outboxAdmission")).TryAbandonGameplayActivation(join);
        ZoneTransferCommit2Packet commit = Commit(new ZoneTransferOrchestrationIdentity(
            payload.HandoffId, payload.TransferId, payload.PayloadHash(), payload.Source, payload.Destination), key);
        Send(peer, processor, commit);
        Pump(() => attempts == 1 && PendingGameplayActivationCount() == 1 &&
            (bool)GetField(PreparedTransfer(join.SessionId), "ActivationAbandoned"));

        Assert.That(_host.Lifecycle.Count, Is.EqualTo(1));
        Assert.That(SessionEntityCount(), Is.EqualTo(0));
        Assert.That(SessionGatewayCount(), Is.EqualTo(0));
        Assert.That(activated, Is.EqualTo(0));
        if (failure != "CompleteRejected") Assert.That(targeted, Is.EqualTo(0));
        Send(peer, processor, commit); PumpAllUntilIdle(_primaryGateway);
        Assert.That(attempts, Is.EqualTo(1), "an exact Commit replay cannot restart an abandoned durable-Active activation");
        Assert.That(activated, Is.EqualTo(0));
        Assert.That(PendingGameplayActivationCount(), Is.EqualTo(1));
    }

    [Test]
    public void ProductionUdpPath_ActivatedSendFailureKeepsGameplayAndReplaysTheExactReceipt()
    {
        byte[] key = Key();
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.True);
        var listener = new EventBasedNetListener();
        _primaryGateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor();
        int ready = 0, handoffAck = 0;
        int bindings = 0;
        ClientJoin2Packet join = Join(340);
        var activated = new List<ZoneTransferActivated2Packet>();
        SubscribeControlNoise(processor, packet => { if (packet.Outcome == "Ready") ready++; },
            binding: packet => { AssertBindingMatches(join, packet, activated.Count, bindings); bindings++; });
        processor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => handoffAck++);
        processor.SubscribeReusable<ZoneTransferActivated2Packet, NetPeer>((packet, _) => activated.Add(Copy(packet)));
        listener.NetworkReceiveEvent += (peer, reader, _, __) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_primaryGateway.Start(0), Is.True);
        NetPeer peer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor, () => GatewayPeerCount() == 1);

        ZoneTransferSkillHandoffPayload payload = Payload(join, 400, "strike", 1);
        Send(peer, processor, join);
        Send(peer, processor, Packet(payload, key));
        Pump(() => ready == 1 && handoffAck == 1);
        ZoneTransferCommit2Packet commit = Commit(new ZoneTransferOrchestrationIdentity(
            payload.HandoffId, payload.TransferId, payload.PayloadHash(), payload.Source, payload.Destination), key);
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = _ => throw new InvalidOperationException("injected Activated send failure");
        Send(peer, processor, commit);
        Pump(() => PendingGameplayActivationCount() == 0 && SessionEntityCount() == 1);
        object prepared = PreparedTransfer(join.SessionId);
        object frozen = GetField(prepared, "Activated");
        Assert.That(frozen, Is.Not.Null);
        Assert.That(GetField(prepared, "ActivationAbandoned"), Is.False);
        Assert.That(activated, Is.Empty);

        GatewayConnector.BeforeControlQueueCapacityCheckForTests = null;
        Send(peer, processor, commit);
        Pump(() => activated.Count == 1 && bindings == 1);
        Assert.That(activated[0].ActivationReceiptId, Is.EqualTo(((ZoneTransferActivated2Packet)frozen).ActivationReceiptId));
        Assert.That(_instantiateCount, Is.EqualTo(1));
        Assert.That(SessionEntityCount(), Is.EqualTo(1));
        Assert.That(bindings, Is.EqualTo(1));
    }

    [Test]
    public void ProductionUdpPath_ExactCommitActivatesOnceImportsCooldownAndDurablySubmitsVisit()
    {
        byte[] key = Key();
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.True);
        var listener = new EventBasedNetListener();
        _primaryGateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor();
        int readyCount = 0;
        int acknowledgementCount = 0;
        int bindings = 0;
        ClientJoin2Packet join = Join(100);
        var activated = new List<ZoneTransferActivated2Packet>();
        SubscribeControlNoise(processor, packet => { if (packet.Outcome == "Ready") readyCount++; },
            binding: packet => { AssertBindingMatches(join, packet, activated.Count, bindings); bindings++; });
        processor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => acknowledgementCount++);
        processor.SubscribeReusable<ZoneTransferActivated2Packet, NetPeer>((packet, _) => activated.Add(Copy(packet)));
        listener.NetworkReceiveEvent += (peer, reader, _, __) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_primaryGateway.Start(0), Is.True);
        NetPeer peer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor, () => GatewayPeerCount() == 1);

        ZoneTransferSkillHandoffPayload payload = Payload(join, 180, "strike", 500);
        // The signed handoff is allowed to arrive first, but remains tentative: no journal,
        // Ready, import ACK, gameplay state, or packet is produced until the exact Join pairs it.
        Send(peer, processor, Packet(payload, key));
        PumpUntilIdle();
        Assert.That(readyCount, Is.EqualTo(0));
        Assert.That(acknowledgementCount, Is.EqualTo(0));
        Assert.That(AdmissionPendingCount(), Is.EqualTo(0));
        AssertPreparedHasNoGameplayEffects(join, 0);
        Send(peer, processor, join);
        Pump(() => readyCount == 1 && acknowledgementCount == 1);
        var identity = new ZoneTransferOrchestrationIdentity(payload.HandoffId, payload.TransferId, payload.PayloadHash(), payload.Source, payload.Destination);
        ZoneTransferCommit2Packet commit = Commit(identity, key);
        ZoneTransferCommit2Packet forged = Commit(identity, key); forged.DestinationZoneGeneration++;
        Send(peer, processor, forged); PumpUntilIdle();
        Assert.That(activated, Is.Empty); AssertPreparedHasNoGameplayEffects(join, 0);

        Send(peer, processor, commit);
        Pump(() => activated.Count == 1 && bindings == 1);
        Assert.That(_instantiateCount, Is.EqualTo(1));
        Assert.That(SessionEntityCount(), Is.EqualTo(1));
        Assert.That(SessionGatewayCount(), Is.EqualTo(1));
        Assert.That(bindings, Is.EqualTo(1));
        Assert.That(_host.Lifecycle.Count, Is.EqualTo(1));
        object prepared = PreparedTransfer(join.SessionId);
        Assert.That(GetField(prepared, "GameplayActivated"), Is.True);
        Assert.That(GetField(prepared, "VisitSubmitted"), Is.True);
        Assert.That(ZoneTransferOrchestrationCanonical.Verify(activated[0], key), Is.True);
        Assert.That(activated[0].FinalEventSequence, Is.EqualTo(commit.FinalEventSequence));
        Assert.That(activated[0].SwitchInputHash, Is.EqualTo(commit.SwitchInputHash));
        Assert.That(activated[0].ActivationReceiptId, Is.Not.Empty);
        var cooldowns = (IDictionary)GetField(_connector, "_transferredSkillCooldownDeadlines");
        Assert.That(cooldowns.Contains(join.SessionId), Is.True);

        Send(peer, processor, commit);
        Pump(() => activated.Count == 2 && bindings == 2);
        Assert.That(activated[1].ActivationReceiptId, Is.EqualTo(activated[0].ActivationReceiptId));
        Assert.That(_instantiateCount, Is.EqualTo(1));
        Assert.That(bindings, Is.EqualTo(2));
        Assert.That(SessionEntityCount(), Is.EqualTo(1));
        Assert.That(GetField(prepared, "VisitSubmitted"), Is.True);

        Send(peer, processor, new ClientLeavePacket { SessionId = join.SessionId, IsZoneTransfer = false });
        Pump(() => SessionEntityCount() == 0);
        Assert.That(cooldowns.Contains(join.SessionId), Is.False);
        Assert.That(PreparedTransferCount(), Is.EqualTo(0));
    }

    [Test]
    public void ProductionUdpPath_ExactSourceRetirementAllowsSameSessionRevisitAndStaleRetirementCannotRemoveIt()
    {
        byte[] key = Key();
        SetField(_connector, "zoneOutboxMaximumActivePlacements", 1);
        Assert.That(_connector.ConfigureTransferSkillHandoffForRemoteV2(Convert.ToBase64String(key), Array.Empty<string>(), Catalog()), Is.True);
        var listener = new EventBasedNetListener();
        _primaryGateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        var processor = new NetPacketProcessor();
        int ready = 0, handoffAck = 0, activated = 0;
        int bindings = 0;
        ClientJoin2Packet first = Join(410);
        SubscribeControlNoise(processor, packet => { if (packet.Outcome == "Ready") ready++; },
            binding: packet => { AssertBindingMatches(first, packet, activated, bindings); bindings++; });
        processor.SubscribeReusable<ZoneTransferSkillHandoffAck2Packet, NetPeer>((_, __) => handoffAck++);
        processor.SubscribeReusable<ZoneTransferActivated2Packet, NetPeer>((_, __) => activated++);
        listener.NetworkReceiveEvent += (peer, reader, _, __) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_primaryGateway.Start(0), Is.True);
        NetPeer peer = _primaryGateway.Connect("127.0.0.1", _server.NetManager.LocalPort,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Pump(() => peer.ConnectionState == ConnectionState.Connected);
        Authenticate(peer, processor, () => GatewayPeerCount() == 1);

        ZoneTransferSkillHandoffPayload firstPayload = Payload(first, 490, "strike", 1);
        Send(peer, processor, first); Send(peer, processor, Packet(firstPayload, key));
        Pump(() => ready == 1 && handoffAck == 1 && PreparedTransferCount() == 1);
        Send(peer, processor, Commit(new ZoneTransferOrchestrationIdentity(firstPayload.HandoffId, firstPayload.TransferId,
            firstPayload.PayloadHash(), firstPayload.Source, firstPayload.Destination), key));
        Pump(() => activated == 1 && SessionEntityCount() == 1 && bindings == 1);
        Assert.That(bindings, Is.EqualTo(1));
        Assert.That(TransferLedgerCount(), Is.EqualTo(1), "active visit retains its ACK and cooldown identity");

        ZoneSourceRetire2Packet retiredFirst = Retire(first, 491);
        Assert.That(_host.Lifecycle.TryRetireActive(retiredFirst), Is.True,
            "the focused fixture must model the exact lifecycle-index retirement completed before local leave");
        Invoke(_connector, "ExecuteSourceRetirementLocalLeave", retiredFirst);
        Assert.That(PreparedTransferCount(), Is.EqualTo(0));
        Assert.That(SessionEntityCount(), Is.EqualTo(0));
        Assert.That(TransferLedgerCount(), Is.Zero, "exact completed retirement releases the imported capacity slot");

        ClientJoin2Packet revisit = Copy(first);
        revisit.PlacementId = Id(492); revisit.AdmissionAttemptId = Id(493); revisit.TransferId = Id(494);
        ZoneTransferSkillHandoffPayload revisitPayload = Payload(revisit, 495, "strike", 1);
        Send(peer, processor, revisit); Send(peer, processor, Packet(revisitPayload, key));
        Pump(() => ready == 2 && handoffAck == 2 && PreparedTransferCount() == 1);
        Assert.That(TransferLedgerCount(), Is.EqualTo(1));
        Assert.That(((ClientJoin2Packet)GetField(PreparedTransfer(revisit.SessionId), "Join")).TransferId, Is.EqualTo(revisit.TransferId));

        Invoke(_connector, "RevokeExactRetiredPreparedTransfer", retiredFirst);
        Assert.That(PreparedTransferCount(), Is.EqualTo(1), "a late retirement for the prior visit cannot revoke the current admission");
        Assert.That(TransferLedgerCount(), Is.EqualTo(1));
        ZoneSourceRetire2Packet wrongCurrent = Retire(revisit, 496); wrongCurrent.ConsumerClaimId = Id(999);
        Invoke(_connector, "RevokeExactRetiredPreparedTransfer", wrongCurrent);
        Assert.That(PreparedTransferCount(), Is.EqualTo(1), "a non-exact retirement tuple cannot revoke the current admission");
        Assert.That(TransferLedgerCount(), Is.EqualTo(1));

        Send(peer, processor, Packet(firstPayload, key));
        PumpUntilIdle();
        Assert.That(handoffAck, Is.EqualTo(2), "the retired handoff cannot replay against the current visit");
        Assert.That(TransferLedgerCount(), Is.EqualTo(1));

        Send(peer, processor, new ClientLeavePacket { SessionId = revisit.SessionId, IsZoneTransfer = false });
        Pump(() => PreparedTransferCount() == 0);
    }

    private sealed class ReceivedAck
    {
        public ReceivedAck(ZoneTransferSkillHandoffAck2Packet packet, byte channel)
        {
            Channel = channel; HandoffId = packet.HandoffId; TransferId = packet.TransferId; PayloadBase64 = packet.PayloadBase64;
            PayloadHash = packet.PayloadHash; Acknowledgement = packet.Acknowledgement;
        }
        public byte Channel { get; }
        public string HandoffId { get; }
        public string TransferId { get; }
        public string PayloadBase64 { get; }
        public string PayloadHash { get; }
        public string Acknowledgement { get; }
    }

    private static void SubscribeControlNoise(NetPacketProcessor processor, Action<ZoneInitialAdmissionResult2Packet> ready, Action targeted = null,
        Action<PlayerEntityBinding2Packet> binding = null)
    {
        processor.SubscribeReusable<ZoneRegister4Packet>(_ => { });
        processor.SubscribeReusable<ZoneInitialAdmissionResult2Packet, NetPeer>((packet, _) => ready(packet));
        processor.SubscribeReusable<TargetedPacket, NetPeer>((_, __) => targeted?.Invoke());
        processor.SubscribeReusable<ZoneInitialAdmissionCleanupProof2Packet>(_ => { });
        processor.SubscribeReusable<ZoneInitialAdmissionCleanupAckReceipt2Packet>(_ => { });
        processor.SubscribeReusable<PlayerEntityBinding2Packet, NetPeer>((packet, _) => binding?.Invoke(packet));
    }

    private void AssertBindingMatches(ClientJoin2Packet join, PlayerEntityBinding2Packet binding, int activatedCount, int priorBindingCount)
    {
        Assert.That(binding.ProtocolVersion, Is.EqualTo(join.ProtocolVersion));
        Assert.That(binding.SessionId, Is.EqualTo(join.SessionId));
        Assert.That(binding.UserId, Is.EqualTo(join.UserId));
        Assert.That(binding.AuthSessionId, Is.EqualTo(join.AuthSessionId));
        Assert.That(binding.SessionEpoch, Is.EqualTo(join.SessionEpoch));
        Assert.That(binding.ConsumerEpoch, Is.EqualTo(join.ConsumerEpoch));
        Assert.That(binding.ConsumerClaimId, Is.EqualTo(join.ConsumerClaimId));
        Assert.That(binding.GatewayInstanceId, Is.EqualTo(join.GatewayInstanceId));
        Assert.That(binding.RoutingOwnerFencingToken, Is.EqualTo(join.RoutingOwnerFencingToken));
        Assert.That(binding.PlacementId, Is.EqualTo(join.PlacementId));
        Assert.That(binding.ZoneId, Is.EqualTo(join.ZoneId));
        Assert.That(binding.ZoneName, Is.EqualTo(join.ZoneName));
        Assert.That(binding.ZoneGeneration, Is.EqualTo(join.ZoneGeneration));
        Assert.That(binding.AdmissionAttemptId, Is.EqualTo(join.AdmissionAttemptId));
        Assert.That(binding.AdmissionPurpose, Is.EqualTo(join.AdmissionPurpose));
        Assert.That(binding.TransferId, Is.EqualTo(join.TransferId));
        Assert.That(binding.EntityId, Is.GreaterThan(0));
        var entities = (IDictionary)GetField(_connector, "_sessionEntities");
        Assert.That(entities.Contains(join.SessionId), Is.True);
        Assert.That(binding.EntityId, Is.EqualTo((int)entities[join.SessionId]));
        Assert.That(activatedCount, Is.EqualTo(priorBindingCount + 1), "binding follows the matching Activated receipt");
    }

    private void Authenticate(NetPeer peer, NetPacketProcessor processor, Func<bool> authenticated, params NetManager[] managers)
    {
        Send(peer, processor, new GatewayHelloPacket { ServerSecret = NetworkEndpointConfig.DevServerSecret });
        if (managers.Length == 0) Pump(authenticated); else PumpAll(authenticated, managers);
    }

    private void Pump(Func<bool> done) => PumpAll(done, _primaryGateway);

    private void PumpAll(Func<bool> done, params NetManager[] managers)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (!done() && DateTime.UtcNow < deadline)
        {
            foreach (NetManager manager in managers)
            {
                manager?.PollEvents();
                manager?.ManualUpdate(1f);
            }
            _server.NetManager.PollEvents();
            _host.DrainCompletions();
            Invoke(_connector, "DrainRemoteOutboxAdmission");
            Thread.Sleep(5);
        }
        Assert.That(done(), Is.True, "production UDP handoff did not reach its expected observation");
    }

    private void PumpUntilIdle() => PumpAllUntilIdle(_primaryGateway);

    private void PumpAllUntilIdle(params NetManager[] managers)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(250);
        while (DateTime.UtcNow < deadline)
        {
            foreach (NetManager manager in managers)
            {
                manager?.PollEvents();
                manager?.ManualUpdate(1f);
            }
            _server.NetManager.PollEvents();
            _host.DrainCompletions();
            Invoke(_connector, "DrainRemoteOutboxAdmission");
            Thread.Sleep(5);
        }
    }

    private void PumpLocal(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(5); }
    }

    private void PumpServerOnlyUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < deadline) { _server.NetManager.PollEvents(); Thread.Sleep(5); }
        Assert.That(done(), Is.True, "the server did not receive the expected control packet");
    }

    private void PumpHostOnlyUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(5); }
        Assert.That(done(), Is.True, "the outbox host did not produce the admission result");
    }

    private void PollServerOnly()
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(250);
        while (DateTime.UtcNow < deadline) { _server.NetManager.PollEvents(); Thread.Sleep(5); }
    }

    private void PumpNetworkOnlyUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < deadline)
        {
            _primaryGateway.PollEvents();
            _primaryGateway.ManualUpdate(1f);
            _server.NetManager.PollEvents();
            Thread.Sleep(5);
        }
        Assert.That(done(), Is.True, "the real reliable queue did not recover");
    }

    private void FillControlQueue(NetPeer peer, int targetCount, char fill)
    {
        for (int index = 0; index != 256 && peer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true) < targetCount; index++)
            _server.SendControlPacket(peer, new ZoneRegister4Packet { ServerSecret = new string(fill, 32), ZoneName = "single-slot", ZoneId = index, ZoneManagerId = ZoneId, ZoneGeneration = 7 });
        Assert.That(peer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true), Is.EqualTo(targetCount),
            "the fairness test requires exactly one available control-queue slot");
    }

    private void MaintainControlQueueAtCapacityCheck(NetPeer expectedPeer, int minimumCount, char marker)
    {
        GatewayConnector.BeforeControlQueueCapacityCheckForTests = peer =>
        {
            if (peer != expectedPeer) return;
            if (peer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true) < minimumCount)
                FillControlQueue(peer, minimumCount, marker);
            Assert.That(peer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true), Is.GreaterThanOrEqualTo(minimumCount),
                "the production capacity check must observe the intended real reliable queue depth");
        };
    }

    private int GatewayPeerCount() => (int)GetField(_connector, "_gatewayPeers").GetType().GetProperty("Count").GetValue(GetField(_connector, "_gatewayPeers"));
    private int PendingRemoteJoinCount() => ((IDictionary)GetField(_connector, "_pendingRemoteInitialJoins")).Count;
    private int SessionEntityCount() => ((IDictionary)GetField(_connector, "_sessionEntities")).Count;
    private int SessionGatewayCount() => ((IDictionary)GetField(_connector, "_sessionGateways")).Count;
    private int PreparedTransferCount() => ((IDictionary)GetField(_connector, "_preparedRemoteTransfers")).Count;
    private int EarlyTransferCount() => ((IDictionary)GetField(_connector, "_earlyTransferHandoffs")).Count;
    private int AdmissionPendingCount() => ((ZoneOutboxAdmissionCoordinator)GetField(_connector, "_outboxAdmission")).PendingAdmissionCount;
    private int PendingGameplayActivationCount() => ((ZoneOutboxAdmissionCoordinator)GetField(_connector, "_outboxAdmission")).PendingGameplayActivationCount;
    private int AdmissionResultQueueCount() => (int)GetField(GetField(_connector, "_outboxAdmission"), "_results").GetType().GetProperty("Count").GetValue(GetField(GetField(_connector, "_outboxAdmission"), "_results"));
    private int TransferLedgerCount() => ((ZoneTransferSkillHandoffImportCoordinator)GetField(_connector, "_transferSkillHandoffs")).Count;

    private object PreparedTransfer(string sessionId) => ((IDictionary)GetField(_connector, "_preparedRemoteTransfers"))[sessionId];
    private object EarlyTransfer(string admissionAttemptId) => ((IDictionary)GetField(_connector, "_earlyTransferHandoffs"))[admissionAttemptId];

    private NetPeer ServerPeerFor(NetManager gateway)
    {
        foreach (NetPeer peer in (IEnumerable)GetField(_connector, "_gatewayPeers"))
            if (peer.Port == gateway.LocalPort) return peer;
        Assert.Fail("the connector did not retain the expected authenticated Gateway peer");
        return null;
    }

    private void AssertPreparedHasNoGameplayEffects(ClientJoin2Packet join, int targetedPackets)
    {
        Assert.That(SessionEntityCount(), Is.EqualTo(0), $"Prepared {join.AdmissionAttemptId} must not create an entity");
        Assert.That(SessionGatewayCount(), Is.EqualTo(0), $"Prepared {join.AdmissionAttemptId} must not bind a gameplay session");
        Assert.That(_host.Lifecycle.Count, Is.EqualTo(0), $"Prepared {join.AdmissionAttemptId} must not open lifecycle/event sending");
        Assert.That(_instantiateCount, Is.EqualTo(0), $"Prepared {join.AdmissionAttemptId} must not instantiate a player object");
        Assert.That(targetedPackets, Is.EqualTo(0), $"Prepared {join.AdmissionAttemptId} must not publish spawn, health, interest, or visit packets");
    }

    private static int ReadyCount(Dictionary<string, int> counts, string attemptId)
        => counts.TryGetValue(attemptId, out int count) ? count : 0;

    private static TransferSkillCatalogSnapshot Catalog()
        => new TransferSkillCatalogSnapshot(new[] { new TransferSkillCatalogEntry("strike", 5000) }, maximumSkillIdUtf8Bytes: 6);

    private static byte[] Key()
    {
        var key = new byte[32];
        for (int i = 0; i < key.Length; i++) key[i] = (byte)(i + 1);
        return key;
    }

    private static ZoneTransferSkillHandoffPayload Payload(ClientJoin2Packet destination, int handoffId, string skillId, long remaining)
    {
        ZoneTransferAdmissionTuple tuple = Tuple(destination);
        return new ZoneTransferSkillHandoffPayload(Id(handoffId), destination.TransferId, Source(tuple), tuple,
            new[] { new ZoneTransferSkillCooldown(skillId, remaining) });
    }

    private static ZoneTransferAdmissionTuple Tuple(ClientJoin2Packet packet) => new ZoneTransferAdmissionTuple(
        packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch,
        packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId,
        packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId);

    private static ZoneTransferAdmissionTuple Source(ZoneTransferAdmissionTuple destination) => new ZoneTransferAdmissionTuple(
        destination.ProtocolVersion, destination.SessionId, destination.UserId, destination.AuthSessionId, destination.SessionEpoch,
        destination.ConsumerEpoch, destination.ConsumerClaimId, destination.GatewayInstanceId, destination.RoutingOwnerFencingToken,
        Id(200), Id(201), "source", 6, Id(202), "Initial", string.Empty);

    private static ZoneTransferSkillHandoff2Packet Packet(ZoneTransferSkillHandoffPayload payload, byte[] key)
        => new ZoneTransferSkillHandoff2Packet { PayloadBase64 = payload.EncodeBase64(), PayloadHash = payload.PayloadHash(), Mac = ZoneTransferHandoffSecret.Sign(payload, key) };

    private static ZoneTransferSkillHandoff2Packet RawPacket(byte[] payload, byte[] key)
    {
        byte[] hash;
        byte[] mac;
        using (var sha = SHA256.Create()) hash = sha.ComputeHash(payload);
        using (var hmac = new HMACSHA256(key)) mac = hmac.ComputeHash(payload);
        return new ZoneTransferSkillHandoff2Packet { PayloadBase64 = Convert.ToBase64String(payload), PayloadHash = Hex(hash), Mac = Hex(mac) };
    }

    private static ZoneTransferCommit2Packet Commit(ZoneTransferOrchestrationIdentity identity, byte[] key)
    {
        var packet = new ZoneTransferCommit2Packet { FinalEventSequence = 0, SwitchInputHash = new string('b', 64) };
        ZoneTransferOrchestrationCanonical.Populate(packet, identity);
        packet.Mac = ZoneTransferOrchestrationCanonical.Sign(packet, key);
        return packet;
    }

    private static ZoneTransferActivated2Packet Copy(ZoneTransferActivated2Packet packet)
    {
        var copy = new ZoneTransferActivated2Packet { FinalEventSequence = packet.FinalEventSequence, SwitchInputHash = packet.SwitchInputHash, ActivationReceiptId = packet.ActivationReceiptId };
        ZoneTransferOrchestrationCanonical.CopyIdentity(packet, copy);
        return copy;
    }

    private static ClientJoin2Packet Join(int value) => new ClientJoin2Packet
    {
        ProtocolVersion = 2, SessionId = Id(value), UserId = "user" + value, AuthSessionId = Id(value + 1),
        SessionEpoch = 2, ConsumerEpoch = 3, ConsumerClaimId = Id(value + 2), GatewayInstanceId = "gateway-a",
        RoutingOwnerFencingToken = 7, PlacementId = Id(value + 3), ZoneId = ZoneId, ZoneName = "forest", ZoneGeneration = 7,
        AdmissionAttemptId = Id(value + 4), AdmissionPurpose = "Transfer", TransferId = Id(value + 5),
    };

    private static ClientJoin2Packet ChangedAttempt(ClientJoin2Packet source)
    {
        ClientJoin2Packet copy = Copy(source); copy.AdmissionAttemptId = Id(240); return copy;
    }

    private static ClientJoin2Packet ChangedGeneration(ClientJoin2Packet source)
    {
        ClientJoin2Packet copy = Copy(source); copy.ZoneGeneration++; return copy;
    }

    private static ClientJoin2Packet Copy(ClientJoin2Packet packet) => new ClientJoin2Packet
    {
        ProtocolVersion = packet.ProtocolVersion, SessionId = packet.SessionId, UserId = packet.UserId, AuthSessionId = packet.AuthSessionId,
        SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId,
        GatewayInstanceId = packet.GatewayInstanceId, RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken,
        PlacementId = packet.PlacementId, ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration,
        AdmissionAttemptId = packet.AdmissionAttemptId, AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId,
    };

    private static ZoneInitialAdmissionCancel2Packet Cancel(ClientJoin2Packet packet) => new ZoneInitialAdmissionCancel2Packet
    {
        ProtocolVersion = packet.ProtocolVersion, SessionId = packet.SessionId, UserId = packet.UserId, AuthSessionId = packet.AuthSessionId,
        SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId,
        GatewayInstanceId = packet.GatewayInstanceId, RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken,
        PlacementId = packet.PlacementId, ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration,
        AdmissionAttemptId = packet.AdmissionAttemptId, AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId,
    };

    private static ZoneInitialAdmissionResult2Packet Negative(ClientJoin2Packet packet, string reason) => new ZoneInitialAdmissionResult2Packet
    {
        ProtocolVersion = packet.ProtocolVersion, Outcome = "RecoveryRequired", Reason = reason, SessionId = packet.SessionId, UserId = packet.UserId,
        AuthSessionId = packet.AuthSessionId, SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId,
        GatewayInstanceId = packet.GatewayInstanceId, RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken, PlacementId = packet.PlacementId,
        ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration, AdmissionAttemptId = packet.AdmissionAttemptId,
        AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId,
    };

    private static ZoneInitialAdmissionResult2Packet Copy(ZoneInitialAdmissionResult2Packet packet) => new ZoneInitialAdmissionResult2Packet
    {
        ProtocolVersion = packet.ProtocolVersion, Outcome = packet.Outcome, Reason = packet.Reason, SessionId = packet.SessionId, UserId = packet.UserId,
        AuthSessionId = packet.AuthSessionId, SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId,
        GatewayInstanceId = packet.GatewayInstanceId, RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken, PlacementId = packet.PlacementId,
        ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration, AdmissionAttemptId = packet.AdmissionAttemptId,
        AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId,
    };

    private static ZoneAdmissionCommitted2Packet Committed(ClientJoin2Packet packet) => new ZoneAdmissionCommitted2Packet
    {
        ProtocolVersion = packet.ProtocolVersion, SessionId = packet.SessionId, UserId = packet.UserId, AuthSessionId = packet.AuthSessionId,
        SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId,
        GatewayInstanceId = packet.GatewayInstanceId, RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken,
        PlacementId = packet.PlacementId, ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration,
        AdmissionAttemptId = packet.AdmissionAttemptId, AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId,
    };

    private static ZoneSourceRetire2Packet Retire(ClientJoin2Packet packet, int retirement) => new ZoneSourceRetire2Packet
    {
        ProtocolVersion = packet.ProtocolVersion, SessionId = packet.SessionId, UserId = packet.UserId, AuthSessionId = packet.AuthSessionId,
        SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId,
        GatewayInstanceId = packet.GatewayInstanceId, RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken,
        PlacementId = packet.PlacementId, ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration,
        AdmissionAttemptId = packet.AdmissionAttemptId, AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId,
        RetirementId = Id(retirement), RetirementReason = "Switch", FinalEventSequence = 0,
    };

    private static void Send<T>(NetPeer peer, NetPacketProcessor processor, T packet) where T : class, new()
    {
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        peer.Send(writer, NetworkManagerBase.ControlChannel, DeliveryMethod.ReliableOrdered);
    }

    private static string Id(int value) => "00000000-0000-0000-0000-" + value.ToString("D12");
    private static string Hex(byte[] bytes)
    {
        var builder = new StringBuilder(bytes.Length * 2);
        foreach (byte value in bytes) builder.Append(value.ToString("x2"));
        return builder.ToString();
    }
    private static int Find(byte[] haystack, byte[] needle)
    {
        for (int offset = 0; offset <= haystack.Length - needle.Length; offset++)
        {
            bool equal = true;
            for (int index = 0; index < needle.Length; index++) if (haystack[offset + index] != needle[index]) { equal = false; break; }
            if (equal) return offset;
        }
        throw new InvalidOperationException("Expected canonical field was not found.");
    }
    private static object GetField(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    private static void Invoke(object target, string name, params object[] values) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, values);
    private static void SetField(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
    private static void SetAutoProperty(object target, string name, object value) => target.GetType().GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);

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
