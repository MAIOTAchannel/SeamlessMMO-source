using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using NUnit.Framework;
using Seamless.ZoneProgress;
using UnityEngine;

/// <summary>Selected only by the native Gateway host; it composes the production Zone-side E2a stack.</summary>
[TestFixture]
public sealed class NativeGatewayZoneEventPairTests
{
    private const string RunVariable = "SEAMLESS_NATIVE_ZONE_EVENT_PAIR_RUN";
    private const string LeaseVariable = "SEAMLESS_NATIVE_EVENT_LEASE_ADDRESS";
    private const string StorageVariable = "SEAMLESS_NATIVE_EVENT_STORAGE_ROOT";
    private const string ZonePortVariable = "SEAMLESS_NATIVE_EVENT_ZONE_PORT";
    private const string ReadyVariable = "SEAMLESS_NATIVE_EVENT_READY_PATH";
    private const string FinishVariable = "SEAMLESS_NATIVE_EVENT_FINISH_PATH";
    private readonly List<GameObject> _created = new();

    [TearDown]
    public void TearDown()
    {
        NetworkEntitySpawner.EditorInstantiateOverride = null;
        foreach (GameObject value in _created)
            if (value != null) UnityEngine.Object.DestroyImmediate(value);
        _created.Clear();
    }

    [Test]
    public void ProductionGateway_ReconnectsAndDrainsTwoFrozenEvents()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(RunVariable), "1", StringComparison.Ordinal))
            Assert.Ignore("Requires the opt-in GatewayServer native-pair host.");
        string lease = Require(LeaseVariable);
        string storage = Require(StorageVariable);
        string readyPath = Require(ReadyVariable);
        string finishPath = Require(FinishVariable);
        Assert.IsTrue(int.TryParse(Require(ZonePortVariable), out int expectedPort) && expectedPort is > 0 and <= 65535, "Native host supplied an invalid expected zone port.");
        Require("GATEWAY_CONNECTION_KEY");
        Require("ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL");
        Require("ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL");
        Assert.True(Directory.Exists(storage), "The native host must create the isolated outbox storage root.");

        GameObject owner = new("Native Gateway zone event host");
        _created.Add(owner);
        owner.SetActive(false);
        Server server = owner.AddComponent<Server>();
        GatewayConnector connector = owner.AddComponent<GatewayConnector>();
        ZoneManagerRegistrar registrar = owner.AddComponent<ZoneManagerRegistrar>();
        server.enabled = false;
        connector.enabled = false;
        registrar.enabled = false;
        SetAutoProperty(registrar, "ZoneId", "00000000-0000-0000-0000-000000000811");
        SetAutoProperty(registrar, "ZoneGeneration", 1L);
        SetField(registrar, "zoneName", "NativeEventZone");
        Assert.AreEqual("NativeEventZone", registrar.ZoneName, "the outbound registration must use the same name as the Gateway topology.");
        SetField(connector, "zoneIntId", 71);
        SetField(server, "listenPort", expectedPort);
        SetField(connector, "serverSecret", "native-zone-event-server-secret");
        SetField(connector, "zoneOutboxStorageRoot", storage);
        SetField(connector, "zoneOutboxLeaseAddress", lease);
        SetField(connector, "zoneOutboxMaximumActivePlacements", 2);
        SetField(connector, "zoneOutboxMaximumPendingEvents", 4);
        SetField(connector, "zoneOutboxMaximumPendingPayloadBytes", 16384L);
        SetField(connector, "zoneOutboxMaximumOldestAgeSeconds", 60);
        SetField(connector, "zoneOutboxMaximumJournalBytes", 65536L);
        NetworkEntitySpawner.EditorInstantiateOverride = (_, _, _, _, _, _) =>
        {
            GameObject player = new("NativeEventPlayer");
            _created.Add(player);
            return System.Threading.Tasks.Task.FromResult(player);
        };
        owner.SetActive(true);
        Invoke(server, "Awake");
        Invoke(connector, "Awake");
        Assert.AreEqual(expectedPort, ((NetManager)GetField(server, "netManager")).LocalPort, "The native Server must bind the endpoint selected by the production Gateway manager.");
        Invoke(server, "Start");
        Invoke(connector, "Start");
        Assert.IsNotNull(GetField(connector, "_outboxAdmission"), "the production Connector must compose its outbox coordinator from the supplied lease endpoint.");
        AssertProductionCapacityComposition(connector, 2, 4);
        NativeWireObserver observer = InstallWireObserver(server, connector);
        File.WriteAllText(readyPath, "ready");

        Pump(server, connector, observer, "immutable commit replay", () => observer.TryGetExactReplay(out _, out _));
        Assert.IsTrue(observer.TryGetExactReplay(out ZoneAdmissionCommitted2Packet initial, out ZoneAdmissionCommitted2Packet replay));
        AssertFullTuple(initial, replay);
        Assert.AreEqual(2, initial.ProtocolVersion);
        Assert.AreEqual("Initial", initial.AdmissionPurpose);
        Assert.AreEqual(string.Empty, initial.TransferId);
        Assert.AreNotEqual(71.ToString(), initial.ZoneId, "routing int must not replace the ZoneManager UUID authority.");
        Assert.GreaterOrEqual(observer.Disconnects, 1, "the first committed Gateway peer is deliberately severed before its receipt.");

        ZonePlacementOutboxRuntime runtime = Runtime(connector);
        Pump(server, connector, observer, "replayed admission lifecycle activation", () => IsReplayActivationReady(connector, runtime, replay));
        List<string> durable = new();
        ZoneEventDraft first = ZoneEventDraft.EnemyKilled("native-first");
        Assert.IsTrue(runtime.TrySubmitEvent(initial.PlacementId, first, DateTime.UtcNow, completion => durable.Add(CompletionName(completion))), "the exact replayed current commit must open the first sender path.");
        Pump(server, connector, observer, "first durable event enqueue", () => durable.Count == 1);
        CollectionAssert.AreEqual(new[] { "DurableEnqueued" }, durable);
        // The persisted outbox bytes are now authoritative; this hostile mutation must not alter their POST.
        SetAutoProperty(first, "EnemyId", "mutated-after-submit");
        Assert.IsTrue(runtime.TrySubmitEvent(initial.PlacementId, ZoneEventDraft.EnemyKilled("native-second"), DateTime.UtcNow, completion => durable.Add(CompletionName(completion))), "the durable journal may hold a second item while the first terminal is outstanding.");
        Pump(server, connector, observer, "second durable event enqueue", () => durable.Count == 2);
        CollectionAssert.AreEquivalent(new[] { "DurableEnqueued", "DurableEnqueued" }, durable);
        Pump(server, connector, observer, "two terminal acknowledgements", () => PendingCount(runtime, initial.PlacementId) == 0);
        Assert.AreEqual(0, PendingCount(runtime, initial.PlacementId));
        Pump(server, connector, observer, "parent terminal observation", () => File.Exists(finishPath));
        Assert.GreaterOrEqual(observer.CountMatching(initial), 2, "the first committed tuple must include its exact current-peer replay.");
        Assert.IsTrue(observer.TryGetSecondLogicalAdmission(initial, out ZoneAdmissionCommitted2Packet secondAdmission), "the reconnect-only second user must produce a separate logical admission.");
        Assert.IsTrue(observer.ContainsOnlyLogicalAdmissions(initial, secondAdmission), "every raw C2 must belong to either the exact first replay tuple or the second user's exact tuple.");
        Assert.AreEqual("native-event-b", secondAdmission.UserId, "the reconnect-only second user must not become an event source.");
        Assert.AreEqual("Initial", secondAdmission.AdmissionPurpose);
        Assert.AreEqual(string.Empty, secondAdmission.TransferId);
    }

    private static string Require(string name)
    {
        string value = Environment.GetEnvironmentVariable(name);
        Assert.IsFalse(string.IsNullOrWhiteSpace(value), "Native host setup is missing " + name + ".");
        return value;
    }

    private static void Pump(Server server, GatewayConnector connector, NativeWireObserver observer, string phase, Func<bool> complete)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (!complete())
        {
            Invoke(server, "Update");
            Invoke(connector, "FixedUpdate");
            Thread.Sleep(2);
            if (timer.Elapsed > TimeSpan.FromSeconds(45))
                Assert.Fail("Timed out at native zone-event phase: " + phase + "; hello=" + observer.HelloCount + "; join=" + observer.JoinCount + "; commit=" + observer.Commits.Count + "; terminals=" + observer.TerminalSummary() + "; " + SenderDiagnostics(connector));
        }
    }

    private static string SenderDiagnostics(GatewayConnector connector)
    {
        try
        {
            object sender = GetField(connector, "_outboxEventSender");
            if (sender == null) return "senderPlacements=none";
            IDictionary senderPlacements = (IDictionary)GetField(sender, "_placements");
            if (senderPlacements.Count == 0) return "senderPlacements=[]";
            ZonePlacementOutboxRuntime runtime = Runtime(connector);
            var values = new List<string>();
            foreach (DictionaryEntry entry in senderPlacements)
            {
                object inflight = entry.Value;
                string admissionAttemptId = (string)entry.Key;
                ZoneOutboxLifecycleEntry lifecycleEntry = (ZoneOutboxLifecycleEntry)GetField(inflight, "Entry");
                string placementId = lifecycleEntry.Join.PlacementId;
                string state = GetField(inflight, "State").ToString();
                bool terminal = GetField(inflight, "Terminal") != null;
                string attemptId = GetField(inflight, "AttemptId") as string ?? "none";
                bool lastSuccessfulPeer = GetField(inflight, "LastSuccessfulPeer") != null;
                values.Add("placement=" + placementId + ",admissionAttempt=" + admissionAttemptId + ",state=" + state + ",terminal=" + terminal + ",attempt=" + attemptId + ",lastSuccessfulPeer=" + lastSuccessfulPeer + ",pending=" + PendingCountForDiagnostics(runtime, placementId));
            }
            return "senderPlacements=[" + string.Join("|", values) + "]";
        }
        catch (Exception exception)
        {
            return "senderDiagnostics=" + exception.GetType().Name;
        }
    }

    private static string PendingCountForDiagnostics(ZonePlacementOutboxRuntime runtime, string placementId)
    {
        IDictionary placements = (IDictionary)GetField(runtime, "_placements");
        if (!placements.Contains(placementId)) return "absent";
        object placement = placements[placementId];
        object outbox = GetField(placement, "Outbox");
        object pendingCount = outbox.GetType().GetProperty("PendingCount", BindingFlags.Instance | BindingFlags.Public)?.GetValue(outbox);
        return pendingCount?.ToString() ?? "unknown";
    }

    private static string CompletionName(ZonePlacementOutboxCompletion completion) => completion.Kind.ToString();

    private static NativeWireObserver InstallWireObserver(Server server, GatewayConnector connector)
    {
        EventBasedNetListener listener = (EventBasedNetListener)GetField(server, "listener");
        EventBasedNetListener.OnNetworkReceive production = (EventBasedNetListener.OnNetworkReceive)listener.GetType()
            .GetField("NetworkReceiveEvent", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(listener);
        var observer = new NativeWireObserver();
        EventBasedNetListener.OnNetworkReceive copyFirst = (peer, reader, channel, _) =>
        {
            if (channel != NetworkManagerBase.ControlChannel && channel != NetworkManagerBase.ZoneEventChannel) return;
            int position = reader.Position;
            try
            {
                if (channel == NetworkManagerBase.ControlChannel) observer.ReadControl(reader.GetRemainingBytes(), peer);
                // NetworkManagerBase sends channel 3 directly to zoneEventProcessor.ReadAllPackets;
                // mirror that framing for observation, then restore the reader for production handling.
                else observer.ReadTerminal(reader.GetRemainingBytes(), peer);
            }
            finally { reader.SetPosition(position); }
        };
        // The observer runs first so it can copy the raw C2, but the deliberate disconnect runs only
        // after the production receive handler has accepted that same C2. This exercises the retained-C2
        // reconnect seam rather than disconnecting a pre-C2 Join.
        EventBasedNetListener.OnNetworkReceive afterProduction = (_, _, _, _) => observer.DisconnectFirstCommitAfterProductionCallback(connector);
        listener.GetType().GetField("NetworkReceiveEvent", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(listener, (EventBasedNetListener.OnNetworkReceive)Delegate.Combine(Delegate.Combine(copyFirst, production), afterProduction));
        return observer;
    }


    private static bool IsReplayActivationReady(GatewayConnector connector, ZonePlacementOutboxRuntime runtime, ZoneAdmissionCommitted2Packet replay)
    {
        if (runtime.GetState(replay.PlacementId) != ZonePlacementOutboxState.Active) return false;
        var admission = (ZoneOutboxAdmissionCoordinator)GetField(connector, "_outboxAdmission");
        if (!admission.TryGetActiveLifecycleSnapshot(replay, out ClientJoin2Packet active) ||
            active == null || active.SessionId != replay.SessionId || active.UserId != replay.UserId ||
            active.AuthSessionId != replay.AuthSessionId || active.SessionEpoch != replay.SessionEpoch ||
            active.ConsumerEpoch != replay.ConsumerEpoch || active.ConsumerClaimId != replay.ConsumerClaimId ||
            active.GatewayInstanceId != replay.GatewayInstanceId || active.RoutingOwnerFencingToken != replay.RoutingOwnerFencingToken ||
            active.PlacementId != replay.PlacementId || active.ZoneId != replay.ZoneId || active.ZoneName != replay.ZoneName ||
            active.ZoneGeneration != replay.ZoneGeneration || active.AdmissionAttemptId != replay.AdmissionAttemptId ||
            active.AdmissionPurpose != replay.AdmissionPurpose || active.TransferId != replay.TransferId)
            return false;
        var sessions = (IDictionary)GetField(connector, "_sessionEntities");
        var pending = (IDictionary)GetField(connector, "_pendingRemoteInitialJoins");
        return sessions.Contains(replay.SessionId) && !pending.Contains(replay.SessionId);
    }

    private static ZonePlacementOutboxRuntime Runtime(GatewayConnector connector)
    {
        object host = GetField(connector, "_outboxRuntimeHost");
        Assert.IsNotNull(host);
        return (ZonePlacementOutboxRuntime)host.GetType().GetProperty("Runtime", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(host);
    }

    private static void AssertProductionCapacityComposition(GatewayConnector connector, int expectedActivePlacements, int expectedCurrentGatewayPeers)
    {
        Assert.AreEqual(expectedActivePlacements, (int)GetField(connector, "zoneOutboxMaximumActivePlacements"), "the required environment A must remain the Connector's resolved capacity.");
        var policy = (Seamless.Networking.BoundedEventChannelPolicy)GetField(connector, "_boundedEventNetworkPolicy");
        Assert.AreEqual(expectedActivePlacements, policy.Capacity.MaximumActivePlacements, "the channel-3 policy must use the resolved A.");
        Assert.AreEqual(expectedCurrentGatewayPeers, policy.Capacity.MaximumCurrentPeers, "the channel-3 policy must use the independently configured current-peer P.");

        object host = GetField(connector, "_outboxRuntimeHost");
        var runtime = (ZonePlacementOutboxRuntime)host.GetType().GetProperty("Runtime", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(host);
        object lifecycle = host.GetType().GetProperty("Lifecycle", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(host);
        Assert.AreEqual(expectedActivePlacements, (int)GetField(runtime, "_maxActivePlacements"), "the persistence runtime must use the resolved A.");
        Assert.AreEqual(expectedActivePlacements, (int)GetField(runtime, "_maxDataJobs"), "the persistence data-job budget must use the resolved A.");
        Assert.AreEqual(expectedActivePlacements, (int)GetField(lifecycle, "_maximumEntries"), "the lifecycle registry must use the resolved A.");
        Assert.AreEqual(expectedCurrentGatewayPeers, (int)GetField(GetField(connector, "_outboxEventSender"), "_maximumPeers"), "the sender peer budget must use the resolved P.");
        Assert.AreEqual(expectedActivePlacements, (int)GetField(GetField(connector, "_outboxAdmission"), "_maximumPending"), "the admission coordinator must use the resolved A.");
    }

    private static int PendingCount(ZonePlacementOutboxRuntime runtime, string placementId)
    {
        ZonePlacementOutboxState state = runtime.GetState(placementId);
        Assert.AreEqual(ZonePlacementOutboxState.Active, state, "The committed placement must remain active until its terminal drain.");
        IDictionary placements = (IDictionary)GetField(runtime, "_placements");
        Assert.IsTrue(placements.Contains(placementId), "The active committed placement must remain resident until its terminal drain.");
        object placement = placements[placementId];
        Assert.IsNotNull(placement, "The active committed placement must retain its outbox.");
        object outbox = GetField(placement, "Outbox");
        Assert.IsNotNull(outbox, "The active committed placement must retain its outbox.");
        return (int)outbox.GetType().GetProperty("PendingCount", BindingFlags.Instance | BindingFlags.Public).GetValue(outbox);
    }

    private static void AssertFullTuple(ZoneAdmissionCommitted2Packet a, ZoneAdmissionCommitted2Packet b)
    {
        Assert.AreEqual(a.ProtocolVersion, b.ProtocolVersion); Assert.AreEqual(a.SessionId, b.SessionId); Assert.AreEqual(a.UserId, b.UserId);
        Assert.AreEqual(a.AuthSessionId, b.AuthSessionId); Assert.AreEqual(a.SessionEpoch, b.SessionEpoch); Assert.AreEqual(a.ConsumerEpoch, b.ConsumerEpoch);
        Assert.AreEqual(a.ConsumerClaimId, b.ConsumerClaimId); Assert.AreEqual(a.GatewayInstanceId, b.GatewayInstanceId); Assert.AreEqual(a.RoutingOwnerFencingToken, b.RoutingOwnerFencingToken);
        Assert.AreEqual(a.PlacementId, b.PlacementId); Assert.AreEqual(a.ZoneId, b.ZoneId); Assert.AreEqual(a.ZoneName, b.ZoneName); Assert.AreEqual(a.ZoneGeneration, b.ZoneGeneration); Assert.AreEqual(a.AdmissionAttemptId, b.AdmissionAttemptId);
        Assert.AreEqual(a.AdmissionPurpose, b.AdmissionPurpose); Assert.AreEqual(a.TransferId, b.TransferId);
    }

    private static object GetField(object target, string name)
    {
        for (Type type = target.GetType(); type != null; type = type.BaseType)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field != null) return field.GetValue(target);
        }
        Assert.Fail("Missing private field " + name);
        return null;
    }
    private static void SetField(object target, string name, object value)
    {
        FieldInfo field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, "Missing field " + name); field.SetValue(target, value);
    }
    private static void SetAutoProperty(object target, string name, object value)
        => target.GetType().GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
    private static void Invoke(object target, string name) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(target, null);
    private static void InvokeGatewayDisconnected(GatewayConnector connector, NetPeer peer)
    {
        MethodInfo handler = connector.GetType().GetMethod("OnGatewayDisconnected", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(handler, "The production Connector must retain its private Gateway disconnect handler.");
        handler!.Invoke(connector, new object[] { peer });
    }

    private sealed class NativeWireObserver
    {
        private readonly NetPacketProcessor _processor = new();
        internal List<ZoneAdmissionCommitted2Packet> Commits { get; } = new();
        internal int Disconnects { get; private set; }
        internal int HelloCount { get; private set; }
        internal int JoinCount { get; private set; }
        private NetPeer _firstCommitPeer;
        private bool _disconnectFirstCommitAfterProduction;

        internal NativeWireObserver()
        {
            _processor.SubscribeReusable<ZoneAdmissionCommitted2Packet, NetPeer>((packet, peer) =>
            {
                Commits.Add(Copy(packet));
                if (Commits.Count == 1) { _firstCommitPeer = peer; _disconnectFirstCommitAfterProduction = true; }
            });
            _processor.SubscribeReusable<GatewayHelloPacket, NetPeer>((_, _) => HelloCount++);
            _processor.SubscribeReusable<ClientJoin2Packet, NetPeer>((_, _) => JoinCount++);
            Ignore<ClientJoinPacket>(); Ignore<ClientLeavePacket>();
            Ignore<ZoneRegisterAckPacket>(); Ignore<ZoneInitialAdmissionCancel2Packet>(); Ignore<ZoneInitialAdmissionCleanupAck2Packet>();
            _processor.SubscribeReusable<ZoneProgressEventTerminal2Packet, NetPeer>((packet, _) => Terminals.Add(Copy(packet)));
        }
        internal List<ZoneProgressEventTerminal2Packet> Terminals { get; } = new();
        internal void ReadControl(byte[] bytes, NetPeer peer) => _processor.ReadAllPackets(new NetDataReader(bytes), peer);
        internal void ReadTerminal(byte[] bytes, NetPeer peer) => _processor.ReadAllPackets(new NetDataReader(bytes), peer);
        internal string TerminalSummary() => Terminals.Count == 0
            ? "[]"
            : "[" + string.Join("|", Terminals.Select(value => "sequence=" + value.EventSequence + ",attempt=" + value.AttemptId)) + "]";
        internal void DisconnectFirstCommitAfterProductionCallback(GatewayConnector connector)
        {
            if (!_disconnectFirstCommitAfterProduction || _firstCommitPeer == null) return;
            _disconnectFirstCommitAfterProduction = false;
            // LiteNetLib dispatches PeerDisconnected asynchronously. Detach through the production
            // handler now, while this accepted C2 callback is still before FixedUpdate, then let the
            // physical disconnect deliver its idempotent follow-up notification.
            InvokeGatewayDisconnected(connector, _firstCommitPeer);
            Disconnects++;
            _firstCommitPeer.Disconnect();
        }
        internal bool TryGetExactReplay(out ZoneAdmissionCommitted2Packet initial, out ZoneAdmissionCommitted2Packet replay)
        {
            initial = null; replay = null;
            if (Commits.Count < 2) return false;
            initial = Commits[0]; replay = Commits[1];
            return SameTuple(initial, replay);
        }
        internal int CountMatching(ZoneAdmissionCommitted2Packet value) => Commits.Count(candidate => SameTuple(candidate, value));
        internal bool TryGetSecondLogicalAdmission(ZoneAdmissionCommitted2Packet first, out ZoneAdmissionCommitted2Packet second)
        {
            second = Commits.FirstOrDefault(candidate => !SameTuple(candidate, first));
            return second != null;
        }
        internal bool ContainsOnlyLogicalAdmissions(ZoneAdmissionCommitted2Packet first, ZoneAdmissionCommitted2Packet second) =>
            second != null && Commits.Count(candidate => SameTuple(candidate, first) || SameTuple(candidate, second)) == Commits.Count &&
            CountMatching(first) >= 2 && CountMatching(second) >= 1;
        private void Ignore<T>() where T : class, new() => _processor.SubscribeReusable<T, NetPeer>((_, _) => { });
        private static bool SameTuple(ZoneAdmissionCommitted2Packet a, ZoneAdmissionCommitted2Packet b) =>
            a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId &&
            a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch &&
            a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId &&
            a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId &&
            a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration &&
            a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId;
        private static ZoneAdmissionCommitted2Packet Copy(ZoneAdmissionCommitted2Packet value) => new ZoneAdmissionCommitted2Packet { ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId, SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId, GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken, PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration, AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId };
        private static ZoneProgressEventTerminal2Packet Copy(ZoneProgressEventTerminal2Packet value) => new ZoneProgressEventTerminal2Packet { ProtocolVersion = value.ProtocolVersion, AttemptId = value.AttemptId, RuntimeGeneration = value.RuntimeGeneration, FencingToken = value.FencingToken, PlacementId = value.PlacementId, EventId = value.EventId, EventSequence = value.EventSequence, EventKind = value.EventKind, SavedBytesSha256 = value.SavedBytesSha256, Recorded = value.Recorded, Outcome = value.Outcome };
    }
}
