using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using NUnit.Framework;
using NetworkPackets.Combat;
using NetworkPackets.Entity;
using Seamless.ZoneProgress;
using UnityEngine;
using UnityEngine.TestTools;

public sealed class GatewayConnectorPendingDeathAdmissionTests
{
    private const string Zone = "00000000-0000-0000-0000-000000000013";
    private string _directory;
    private GameObject _object;
    private Server _server;
    private GatewayConnector _connector;
    private ZonePlacementOutboxRuntime _runtime;
    private ZoneOutboxRuntimeHost _host;
    private ZoneOutboxLifecycleRegistry _registry;
    private NetManager _gateway;
    private readonly List<GameObject> _deathHandlerObjects = new();
    private readonly List<int> _deathHandlerEntityIds = new();
    private readonly List<UnityEngine.Object> _deathHandlerDefinitions = new();

    [SetUp]
    public void SetUp()
    {
        LogAssert.ignoreFailingMessages = true;
        _directory = Path.Combine(Path.GetTempPath(), "pending-death-admission-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _object = new GameObject("GatewayConnectorPendingDeathAdmissionTests");
        _server = _object.AddComponent<Server>(); _connector = _object.AddComponent<GatewayConnector>();
        Invoke(_server, "Awake"); _server.NetManager.Stop(); Assert.That(_server.NetManager.Start(0), Is.True); Invoke(_connector, "Awake");
    }

    [TearDown]
    public void TearDown()
    {
        if (_host != null) { _host.Dispose(); Drain(() => _host.ShutdownCompleted); }
        _gateway?.Stop();
        foreach (int entityId in _deathHandlerEntityIds) NetworkEntityManager.RemoveEntity(entityId);
        foreach (GameObject obj in _deathHandlerObjects) if (obj != null) UnityEngine.Object.DestroyImmediate(obj);
        foreach (UnityEngine.Object definition in _deathHandlerDefinitions) if (definition != null) UnityEngine.Object.DestroyImmediate(definition);
        _deathHandlerEntityIds.Clear(); _deathHandlerObjects.Clear(); _deathHandlerDefinitions.Clear();
        _server?.NetManager.Stop();
        if (_object != null) UnityEngine.Object.DestroyImmediate(_object);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        LogAssert.ignoreFailingMessages = false;
    }

    [Test]
    public void V2RequirementIsResolvedLazilyBeforeGatewayStartOrderCanConfigureTheHost()
    {
        string activeName = ZoneOutboxAdmissionConfiguration.ActiveCredentialEnvironmentVariable;
        string recoveryName = ZoneOutboxAdmissionConfiguration.RecoveryCredentialEnvironmentVariable;
        string oldActive = Environment.GetEnvironmentVariable(activeName), oldRecovery = Environment.GetEnvironmentVariable(recoveryName);
        try
        {
            SetField(_connector, "zoneOutboxStorageRoot", Path.Combine(_directory, "configured"));
            SetField(_connector, "zoneOutboxLeaseAddress", "http://127.0.0.1:1");
            SetField(_connector, "zoneOutboxMaximumActivePlacements", 1); SetField(_connector, "zoneOutboxMaximumPendingEvents", 1);
            SetField(_connector, "zoneOutboxMaximumPendingPayloadBytes", 1024L); SetField(_connector, "zoneOutboxMaximumOldestAgeSeconds", 1); SetField(_connector, "zoneOutboxMaximumJournalBytes", 1024L);
            Environment.SetEnvironmentVariable(activeName, "test-active"); Environment.SetEnvironmentVariable(recoveryName, "test-recovery");
            Assert.That(_connector.RequiresEnemyKilledAdmission, Is.True);
            SetField(_connector, "zoneOutboxLeaseAddress", string.Empty);
            SetField(_connector, "zoneOutboxMaximumActivePlacements", 0); SetField(_connector, "zoneOutboxMaximumPendingEvents", 0);
            SetField(_connector, "zoneOutboxMaximumPendingPayloadBytes", 0L); SetField(_connector, "zoneOutboxMaximumOldestAgeSeconds", 0); SetField(_connector, "zoneOutboxMaximumJournalBytes", 0L);
            Environment.SetEnvironmentVariable(activeName, null); Environment.SetEnvironmentVariable(recoveryName, null);
            Assert.That(_connector.RequiresEnemyKilledAdmission, Is.True, "a partial configured V2 intent must fail closed before host construction");
        }
        finally
        {
            Environment.SetEnvironmentVariable(activeName, oldActive); Environment.SetEnvironmentVariable(recoveryName, oldRecovery);
        }
    }

    [Test]
    public void ExactActiveLifecycleReservesThenDurablyCompletesEnemyKilled()
    {
        ClientJoin2Packet join = OpenActive(entityId: 41);
        EntityHealthDamageAdmission admission = _connector.TryReserveEnemyKilledAdmission(41, "slime");
        Assert.That(admission, Is.Not.Null);
        bool? durable = null;
        Assert.That(admission.TryCommit(value => durable = value), Is.True);
        Drain(() => durable.HasValue);
        Assert.That(durable, Is.True);
    }

    [Test]
    public void DamageAdmissionReservedBeforeCloseBeginStillCompletesAndReadyWaitsForItsSavedAck()
    {
        ClientJoin2Packet join = OpenActive(entityId: 41);
        var close = new ZoneNormalCloseCoordinator(_host, 2);
        _host.AttachNormalClose(close);
        GameObject target = new GameObject("PendingDeathAcrossNormalCloseBegin");
        _deathHandlerObjects.Add(target);
        CombatIdentity.Ensure(target, CombatFaction.Enemy);
        EntityHealth health = target.AddComponent<EntityHealth>();
        health.Initialize(10);
        health.DamageAdmission = (_, _, killer, _) => _connector.TryReserveEnemyKilledAdmission(killer, "slime");
        bool filterObserved = false;
        health.DamageFilter = (_, amount, _, _) =>
        {
            filterObserved = true;
            Assert.That(close.TryBegin(NormalBegin(join), Trusted(), out _), Is.True,
                "Begin must occur after the production damage admission reserved its ticket");
            return amount;
        };
        int damaged = 0, died = 0;
        health.Damaged += (_, _, _) => damaged++;
        health.Died += (_, _) => died++;

        Assert.That(health.ApplyDamage(10, 41, CombatFaction.Player), Is.True);
        Assert.That(filterObserved, Is.True);
        Assert.That(health.IsPendingDeath, Is.True);
        Assert.That(health.IsDead, Is.False);
        Assert.That(health.ApplyDamage(1, 41, CombatFaction.Player), Is.False, "pending death remains one-shot while durable completion is outstanding");
        Drain(() => died == 1);
        Assert.That(health.IsPendingDeath, Is.False);
        Assert.That(health.IsDead, Is.True);
        Assert.That(damaged, Is.EqualTo(1));
        Assert.That(died, Is.EqualTo(1));
        Assert.That(_connector.TryReserveEnemyKilledAdmission(41, "after-close"), Is.Null,
            "the durable DrainIntent fence rejects new production reservations without invalidating the pre-Begin ticket");
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False, "the durable event still requires its terminal ACK");

        ZonePlacementOutboxCompletion read = null;
        Assert.That(_runtime.TryReadOldestPending(join.PlacementId, completion => read = completion), Is.True);
        Drain(() => read != null);
        Assert.That(read.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.ReadOldestPending), read.Error?.ToString());
        Assert.That(read.Error, Is.Null);
        Assert.That(read.Event, Is.Not.Null);
        Assert.That(read.Event.EventKind, Is.EqualTo(ZoneProgressEventKind.EnemyKilled));
        Assert.That(read.Event.EnemyId, Is.EqualTo("slime"));
        Assert.That(_runtime.TryAcknowledgeTerminal(join.PlacementId,
            ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(read.Event, true, "Ok", read.Event.EventId)), Is.True);
        ZoneNormalCloseReady2Packet ready = null;
        Drain(() => ready != null || _host.TryDequeueNormalCloseReady(out ready));
        Assert.That(ready.FinalEventSequence, Is.EqualTo(read.Event.EventSequence));
        Assert.That(ready.FinalEventSequence, Is.EqualTo(1));
    }

    [Test]
    public void UnknownOrInactiveKillerCannotReserveAndLeavesNoTicket()
    {
        OpenActive(entityId: 41);
        Assert.That(_connector.TryReserveEnemyKilledAdmission(999, "slime"), Is.Null);
        Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(0));
    }

    [Test]
    public void CancellationIsObservedOnlyOnTheHostDrain()
    {
        OpenActive(entityId: 41);
        EntityHealthDamageAdmission admission = _connector.TryReserveEnemyKilledAdmission(41, "slime");
        bool? settled = null;
        admission.Cancel(value => settled = value);
        Assert.That(settled, Is.Null);
        Drain(() => settled.HasValue);
        Assert.That(settled, Is.True);
    }

    [Test]
    public void StaleOwnerAtDurableCompletionFailsClosed()
    {
        ClientJoin2Packet join = OpenActive(entityId: 41);
        EntityHealthDamageAdmission admission = _connector.TryReserveEnemyKilledAdmission(41, "slime");
        bool? durable = null; Assert.That(admission.TryCommit(value => durable = value), Is.True);
        Dictionary<string, int> entities = (Dictionary<string, int>)typeof(GatewayConnector).GetField("_sessionEntities", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        entities[join.SessionId] = 42;
        Drain(() => durable.HasValue);
        Assert.That(durable, Is.False);
    }

    [Test]
    public void ConsumerTupleReplacementBeforeDurableCompletionFailsClosed()
    {
        OpenActive(entityId: 41);
        EntityHealthDamageAdmission admission = _connector.TryReserveEnemyKilledAdmission(41, "slime");
        bool? durable = null; Assert.That(admission.TryCommit(value => durable = value), Is.True);
        ZoneOutboxLifecycleEntry entry = _registry.SnapshotActive()[0]; ClientJoin2Packet replacement = entry.Join; replacement.ConsumerEpoch++;
        typeof(ZoneOutboxLifecycleEntry).GetProperty("JoinValue", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(entry, replacement);
        Drain(() => durable.HasValue);
        Assert.That(durable, Is.False);
    }

    [Test]
    public void PreFenceShutdownKeepsTheFrozenTicketAndRetainedLifecycleEligibleForDurableCompletion()
    {
        OpenActive(entityId: 41);
        EntityHealthDamageAdmission admission = _connector.TryReserveEnemyKilledAdmission(41, "slime");
        Assert.That(admission, Is.Not.Null);
        _host.Dispose();
        bool? durable = null;
        Assert.That(admission.TryCommit(value => durable = value), Is.True);
        Drain(() => durable.HasValue);
        Assert.That(durable, Is.True);
    }

    [Test]
    public void ShutdownBeforeReservationRejectsWithoutOpeningAFilterAdmission()
    {
        OpenActive(entityId: 41);
        _host.Dispose();
        Assert.That(_connector.TryReserveEnemyKilledAdmission(41, "slime"), Is.Null);
    }

    [Test]
    public void EnemyBaseConfigureSelectsNoAdmissionForV1AndTheProductionReservationFactoryForV2()
    {
        LogAssert.Expect(LogType.Error, new Regex("EnemyDefinition に Unity Behavior Graph"));
        MeleeEnemy v1 = CreateConfiguredEnemy("configure-v1", out EntityHealth v1Health);
        Assert.That(v1Health.DamageAdmission, Is.Null);

        OpenActive(entityId: 41);
        SetField(_connector, "_outboxProtocolConfigured", true);
        LogAssert.Expect(LogType.Error, new Regex("EnemyDefinition に Unity Behavior Graph"));
        MeleeEnemy v2 = CreateConfiguredEnemy("configure-v2", out EntityHealth v2Health);
        Assert.That(v2Health.DamageAdmission, Is.Not.Null);
    }

    [Test]
    public void DurableV2EnemyDeathSuppressesQuestKillUntilTheLaterReliableMarker()
    {
        int questKills = 0, markers = 0, deaths = 0, despawns = 0;
        NetPeer peer = ConnectGateway(out _, () => questKills++, () => markers++, () => deaths++, () => despawns++);
        ClientJoin2Packet join = OpenActive(entityId: 41);
        MapGatewaySession(join, peer, 41);
        SetField(_connector, "_outboxProtocolConfigured", true);

        DeathListener listener = new DeathListener();
        MeleeEnemy enemy = CreateDeathEnemy("durable-loopback", listener, out EntityHealth health, wirePendingAdmission: true, join.SessionId);
        int damaged = 0;
        health.Damaged += (_, _, _) => damaged++;

        Assert.That(health.ApplyDamage(99, 41, CombatFaction.Player), Is.True);
        Assert.That(health.IsPendingDeath, Is.True);
        Assert.That(health.IsDead, Is.False);
        Assert.That(health.CurrentHealth, Is.EqualTo(30));
        Assert.That(damaged, Is.EqualTo(0));
        Assert.That(listener.DiedCount, Is.EqualTo(0));
        Assert.That(listener.ColliderWasDisabledWhenDied, Is.False);
        Assert.That(questKills, Is.EqualTo(0)); Assert.That(deaths, Is.EqualTo(0)); Assert.That(despawns, Is.EqualTo(0));

        PumpNetwork(() => listener.DiedCount == 1, "durable EnemyBase death handler did not complete");
        Assert.That(damaged, Is.EqualTo(1));
        Assert.That(listener.ColliderWasDisabledWhenDied, Is.True);
        _server.SendControlPacket(peer, new ZoneTransferRequestPacket { SessionId = join.SessionId, TargetZoneName = "post-durable-death-marker" });
        PumpNetwork(() => markers == 1, "the reliable marker did not arrive after the durable death handler");
        Assert.That(questKills, Is.EqualTo(0), "no legacy QuestKill may precede the later reliable marker for a durable V2 death");
        Assert.That(deaths, Is.EqualTo(1)); Assert.That(despawns, Is.EqualTo(1));
    }

    [Test]
    public void V1EnemyDeathRetainsExactlyOneQuestKillBeforeTheLaterReliableMarker()
    {
        int questKills = 0, markers = 0, deaths = 0, despawns = 0;
        NetPeer peer = ConnectGateway(out _, () => questKills++, () => markers++, () => deaths++, () => despawns++);
        ClientJoin2Packet join = Join();
        MapGatewaySession(join, peer, 41);

        DeathListener listener = new DeathListener();
        MeleeEnemy enemy = CreateDeathEnemy("v1-loopback", listener, out EntityHealth health, wirePendingAdmission: false, join.SessionId);

        Assert.That(health.ApplyDamage(99, 41, CombatFaction.Player), Is.True);
        Assert.That(listener.DiedCount, Is.EqualTo(1));
        Assert.That(listener.ColliderWasDisabledWhenDied, Is.True);
        _server.SendControlPacket(peer, new ZoneTransferRequestPacket { SessionId = join.SessionId, TargetZoneName = "post-v1-death-marker" });
        PumpNetwork(() => markers == 1, "the reliable marker did not arrive after the V1 death handler");
        Assert.That(questKills, Is.EqualTo(1), "the unchanged V1 path must send exactly one QuestKill before its later reliable marker");
        Assert.That(deaths, Is.EqualTo(1)); Assert.That(despawns, Is.EqualTo(1));
    }

    private ClientJoin2Packet OpenActive(int entityId)
    {
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 2, 2, 8192);
        _registry = new ZoneOutboxLifecycleRegistry(2);
        _host = new ZoneOutboxRuntimeHost(_runtime, _registry);
        ClientJoin2Packet join = Join();
        ZoneOutboxIdentity identity = new ZoneOutboxIdentity(join.ZoneId, join.ZoneGeneration, join.UserId, join.SessionEpoch, join.PlacementId);
        ZoneLifecycleFullC2 c2 = C2(join);
        ZoneLifecycleAuthorityHandle authority = null;
        var request = new ZoneLifecycleAuthorizedOpenRequest(c2, _directory, 8, ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(8));
        Assert.That(_runtime.TryOpenAuthorized(request, new ZoneOutboxLimits(8, 8192, TimeSpan.FromMinutes(5), 65536),
            new ZoneOutboxStorageLocator(_directory).GetPath(identity),
            completion => authority = completion.Kind == ZonePlacementOutboxCompletionKind.OpenSucceeded ? completion.Authority : null), Is.True);
        Drain(() => authority != null);
        var open = new ZoneLifecycleOutboxSnapshot(c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        Persist(authority, new ZoneLifecycleAuthorityRecord(authority.Current.Generation + 1, authority.Current.Role,
            ZoneLifecycleAuthorityPhase.CommitIntent, authority.Current.PermitPhase, authority.Current.OperationIntent,
            authority.Current.RecoveryAction, authority.Current.OriginalC2, authority.Current.OriginalLease, open,
            authority.Current.Correlations, authority.Current.Receipt, authority.Current.LatestPermit, authority.Current.Handoff));
        Persist(authority, new ZoneLifecycleAuthorityRecord(authority.Current.Generation + 1, authority.Current.Role,
            ZoneLifecycleAuthorityPhase.Active, authority.Current.PermitPhase, authority.Current.OperationIntent,
            authority.Current.RecoveryAction, authority.Current.OriginalC2, authority.Current.OriginalLease, open,
            authority.Current.Correlations, authority.Current.Receipt, authority.Current.LatestPermit, authority.Current.Handoff));
        ZoneOutboxTrustedConnectionContext trusted = Trusted();
        Assert.That(_registry.TryAdoptActive(join, identity, new ZoneOutboxLifecycleSenderState(), trusted, out _), Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
        SetField(_connector, "_outboxRuntimeHost", _host);
        Dictionary<int, string> sessions = (Dictionary<int, string>)typeof(GatewayConnector).GetField("_entitySessions", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        sessions[entityId] = join.SessionId;
        Dictionary<string, int> entities = (Dictionary<string, int>)typeof(GatewayConnector).GetField("_sessionEntities", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        entities[join.SessionId] = entityId;
        return join;
    }

    private void Persist(ZoneLifecycleAuthorityHandle authority, ZoneLifecycleAuthorityRecord next)
    {
        ZonePlacementOutboxCompletion completion = null;
        Assert.That(_runtime.TryPersistLifecycleAuthority(next.OriginalC2.PlacementId, next, value => completion = value), Is.True);
        Drain(() => completion != null);
        Assert.That(completion.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted));
        Assert.That(completion.Authority, Is.SameAs(authority));
    }

    private NetPeer ConnectGateway(out NetPacketProcessor processor, Action onQuestKill, Action onMarker, Action onDeath, Action onDespawn)
    {
        var listener = new EventBasedNetListener();
        _gateway = new NetManager(listener) { AutoRecycle = true, ChannelsCount = NetworkManagerBase.ChannelCount };
        NetPacketProcessor packetProcessor = new NetPacketProcessor();
        packetProcessor.SubscribeReusable<QuestKillEventPacket, NetPeer>((_, _) => onQuestKill());
        packetProcessor.SubscribeReusable<ZoneTransferRequestPacket, NetPeer>((_, _) => onMarker());
        var gameplayProcessor = new NetPacketProcessor();
        gameplayProcessor.SubscribeReusable<EntityDiedPacket>(_ => onDeath());
        gameplayProcessor.SubscribeReusable<DespawnEntityPacket>(_ => onDespawn());
        packetProcessor.SubscribeReusable<TargetedPacket, NetPeer>((packet, _) =>
        {
            var payloadReader = new NetDataReader(packet.Payload);
            gameplayProcessor.ReadAllPackets(payloadReader);
        });
        listener.NetworkReceiveEvent += (peer, reader, _, _) => { packetProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.That(_gateway.Start(0), Is.True);
        NetPeer clientPeer = _gateway.Connect("127.0.0.1", _server.NetManager.LocalPort, NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        PumpNetwork(() => clientPeer.ConnectionState == ConnectionState.Connected, "loopback gateway did not connect");
        packetProcessor.SubscribeReusable<ZoneRegister4Packet>(_ => { });
        Send(clientPeer, packetProcessor, new GatewayHelloPacket { ServerSecret = NetworkEndpointConfig.DevServerSecret });
        PumpNetwork(() => GatewayPeerCount() == 1, "GatewayHello was not accepted");
        processor = packetProcessor;
        return ServerGatewayPeer();
    }

    private void MapGatewaySession(ClientJoin2Packet join, NetPeer peer, int entityId)
    {
        Dictionary<int, string> sessions = (Dictionary<int, string>)typeof(GatewayConnector).GetField("_entitySessions", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        Dictionary<string, int> entities = (Dictionary<string, int>)typeof(GatewayConnector).GetField("_sessionEntities", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        Dictionary<string, NetPeer> gateways = (Dictionary<string, NetPeer>)typeof(GatewayConnector).GetField("_sessionGateways", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        sessions[entityId] = join.SessionId; entities[join.SessionId] = entityId; gateways[join.SessionId] = peer;
    }

    private MeleeEnemy CreateDeathEnemy(string enemyId, DeathListener listener, out EntityHealth health, bool wirePendingAdmission, string viewerSessionId)
    {
        GameObject obj = new GameObject("DeathHandler-" + enemyId);
        _deathHandlerObjects.Add(obj);
        obj.AddComponent<CapsuleCollider>();
        PlayerMovement movement = obj.AddComponent<PlayerMovement>();
        MeleeEnemy enemy = obj.AddComponent<MeleeEnemy>();
        EnemyDefinition definition = ScriptableObject.CreateInstance<EnemyDefinition>();
        _deathHandlerDefinitions.Add(definition);
        SetField(definition, "enemyId", enemyId);
        SetField(definition, "experienceReward", 9);
        SetField(enemy, "definition", definition); SetField(enemy, "_movement", movement); SetField(enemy, "_gatewayConnector", _connector);
        SetField(enemy, "_isServer", true); SetField(enemy, "_blackboard", new EnemyBlackboard(null, obj.transform.position)); SetField(enemy, "_deathListener", listener);
        CombatIdentity.Ensure(obj, CombatFaction.Enemy);
        health = obj.AddComponent<EntityHealth>(); health.Initialize(30);
        SetField(enemy, "_health", health);
        int entityId = NetworkEntityManager.SpawnEntityOnServer(obj);
        _deathHandlerEntityIds.Add(entityId);
        _connector.RegisterNpcEntity(entityId, "Entity/Enemy");
        var visibleBySession = (Dictionary<string, HashSet<int>>)typeof(GatewayConnector).GetField("_visibleEntitiesBySession", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        var visible = new HashSet<int>(); visibleBySession[viewerSessionId] = visible;
        Invoke(_connector, "AddVisibleEntity", viewerSessionId, visible, entityId);
        ServerCombatSystem combatSystem = _object.GetComponent<ServerCombatSystem>() ?? _object.AddComponent<ServerCombatSystem>();
        SetField(enemy, "_combatSystem", combatSystem);
        health.Died += (current, killer) => Invoke(enemy, "OnHealthDied", current, killer);
        if (wirePendingAdmission)
        {
            health.DamageAdmission = (_, _, killer, _) => _connector.TryReserveEnemyKilledAdmission(killer, definition.EnemyId);
            health.PendingDeathStarted += (current, killer, generation) => Invoke(enemy, "OnPendingDeathStarted", current, killer, generation);
        }
        return enemy;
    }

    private MeleeEnemy CreateConfiguredEnemy(string enemyId, out EntityHealth health)
    {
        GameObject obj = new GameObject("ConfiguredEnemy-" + enemyId); _deathHandlerObjects.Add(obj);
        obj.AddComponent<CapsuleCollider>(); PlayerMovement movement = obj.AddComponent<PlayerMovement>();
        MeleeEnemy enemy = obj.AddComponent<MeleeEnemy>();
        EnemyDefinition definition = ScriptableObject.CreateInstance<EnemyDefinition>(); _deathHandlerDefinitions.Add(definition);
        SetField(definition, "enemyId", enemyId);
        SetField(enemy, "_movement", movement); SetField(enemy, "_gatewayConnector", _connector); SetField(enemy, "_isServer", true);
        enemy.Configure(definition, null);
        health = enemy.Health;
        Assert.That(health, Is.Not.Null);
        return enemy;
    }

    private void PumpNetwork(Func<bool> done, string message)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (!done() && DateTime.UtcNow < deadline)
        {
            _gateway?.PollEvents(); _server.NetManager.PollEvents(); _host?.DrainCompletions(); Thread.Sleep(5);
        }
        Assert.That(done(), Is.True, message);
    }

    private void Drain(Func<bool> done, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        // タイムアウトを 15 秒に設定する。Windows の temp ディレクトリでアンチウイルスの
        // ファイルスキャンが介入すると、durable completion の I/O が 5 秒を超えることがある。
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!done() && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(5); }
        _host.DrainCompletions();
        Assert.That(done(), Is.True, $"Drain timed out in {caller}. Outstanding tickets: {_runtime?.OutstandingTicketCount}");
    }

    private static ClientJoin2Packet Join() => new ClientJoin2Packet { ProtocolVersion = 2, SessionId = Id(11), UserId = "alice", AuthSessionId = Id(12), SessionEpoch = 2, ConsumerEpoch = 3, ConsumerClaimId = Id(14), GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7, PlacementId = Id(15), ZoneId = Zone, ZoneName = "forest", ZoneGeneration = 7, AdmissionAttemptId = Id(16), AdmissionPurpose = "Initial", TransferId = string.Empty };
    private static ZoneLifecycleFullC2 C2(ClientJoin2Packet p) => new ZoneLifecycleFullC2(p.ProtocolVersion, p.SessionId,
        p.UserId, p.AuthSessionId, p.SessionEpoch, p.ConsumerEpoch, p.ConsumerClaimId, p.GatewayInstanceId,
        p.RoutingOwnerFencingToken, p.PlacementId, p.ZoneId, p.ZoneName, p.ZoneGeneration,
        p.AdmissionAttemptId, p.AdmissionPurpose, p.TransferId);
    private static ZoneNormalCloseBegin2Packet NormalBegin(ClientJoin2Packet p) => new ZoneNormalCloseBegin2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId, RetirementId = Id(901) };
    private static void Send<T>(NetPeer peer, NetPacketProcessor processor, T packet) where T : class, new()
    {
        var writer = new NetDataWriter(); processor.Write(writer, packet); peer.Send(writer, NetworkManagerBase.ControlChannel, DeliveryMethod.ReliableOrdered);
    }
    private static string Id(int value) => "00000000-0000-0000-0000-" + value.ToString("D12");
    private static ZoneOutboxTrustedConnectionContext Trusted()
    {
        ConstructorInfo constructor = typeof(ZoneOutboxTrustedConnectionContext).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(object), typeof(Func<object, ClientJoin2Packet, bool>) }, null);
        return (ZoneOutboxTrustedConnectionContext)constructor.Invoke(new object[] { new object(), new Func<object, ClientJoin2Packet, bool>((_, _) => true) });
    }
    private int GatewayPeerCount() => ((HashSet<NetPeer>)typeof(GatewayConnector).GetField("_gatewayPeers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector)).Count;
    private NetPeer ServerGatewayPeer()
    {
        var peers = (HashSet<NetPeer>)typeof(GatewayConnector).GetField("_gatewayPeers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_connector);
        Assert.That(peers.Count, Is.EqualTo(1));
        foreach (NetPeer peer in peers) return peer;
        Assert.Fail("authenticated server-side Gateway peer was not available"); return null;
    }
    private static void Invoke(object target, string name) => FindMethod(target, name, 0).Invoke(target, null);
    private static void Invoke(object target, string name, params object[] arguments) => FindMethod(target, name, arguments.Length).Invoke(target, arguments);
    private static MethodInfo FindMethod(object target, string name, int parameterCount)
    {
        for (Type type = target.GetType(); type != null; type = type.BaseType)
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (method.Name == name && method.GetParameters().Length == parameterCount) return method;
        }
        Assert.Fail("missing private method: " + name); return null;
    }
    private static void SetField(object target, string name, object value)
    {
        for (Type type = target.GetType(); type != null; type = type.BaseType)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field != null) { field.SetValue(target, value); return; }
        }
        Assert.Fail("missing private field: " + name);
    }
    private sealed class Provider : IZoneOutboxOwnershipLeaseProvider
    {
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) => new Lease(identity, mode);
    }
    private sealed class Lease : IZoneOutboxAuthoritativeLease
    {
        // Capture a stable lease proof, as the real provider does between actual renewals.
        private readonly DateTime _expiresUtc = DateTime.UtcNow.AddHours(1);
        public Lease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { Identity = identity; Mode = mode; }
        public ZoneOutboxIdentity Identity { get; }
        public ZoneOutboxOwnershipMode Mode { get; }
        public long FencingToken => 1;
        public bool IsCurrent => true;
        public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof)
        {
            proof = new ZoneOutboxLeaseProof(Identity, Mode, FencingToken, new string('a', 32), new string('b', 32), _expiresUtc);
            return true;
        }
        public void Dispose() { }
    }
    private sealed class DeathListener : IEnemyDeathListener
    {
        public int DiedCount { get; private set; }
        public bool ColliderWasDisabledWhenDied { get; private set; }
        public void OnEnemyDied(EnemyBase enemy, int killerEntityId)
        {
            DiedCount++;
            Collider body = enemy.GetComponent<Collider>();
            ColliderWasDisabledWhenDied = body != null && !body.enabled;
        }
        public void OnEnemyLeft(EnemyBase enemy) { }
    }
}
