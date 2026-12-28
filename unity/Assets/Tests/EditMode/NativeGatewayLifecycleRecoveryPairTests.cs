using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using LiteNetLib;
using NUnit.Framework;
using Seamless.ZoneProgress;
using UnityEngine;

/// <summary>
/// Selected only by the native lifecycle recovery acceptance host. It composes the production Zone-side stack
/// (Server, GatewayConnector, outbox runtime host with the lifecycle recovery coordinator) against the executable
/// Gateway, the real Progress database and the real ZoneManager lease service. One run admits a placement and is
/// killed by the host or kills itself after a durable phase; the next run recovers the cold placement from disk.
/// </summary>
[TestFixture]
public sealed class NativeGatewayLifecycleRecoveryPairTests
{
    private const string RunVariable = "SEAMLESS_NATIVE_LIFECYCLE_RECOVERY_RUN";
    private const string ModeVariable = "SEAMLESS_NATIVE_RECOVERY_MODE";
    private const string LeaseVariable = "SEAMLESS_NATIVE_RECOVERY_LEASE_ADDRESS";
    private const string StorageVariable = "SEAMLESS_NATIVE_RECOVERY_STORAGE_ROOT";
    private const string ZonePortVariable = "SEAMLESS_NATIVE_RECOVERY_ZONE_PORT";
    private const string ReadyVariable = "SEAMLESS_NATIVE_RECOVERY_READY_PATH";
    private const string FinishVariable = "SEAMLESS_NATIVE_RECOVERY_FINISH_PATH";
    private const string StageVariable = "SEAMLESS_NATIVE_RECOVERY_STAGE_PATH";
    private const string KillAtVariable = "SEAMLESS_NATIVE_RECOVERY_KILL_AT";
    private const string ZoneIdVariable = "SEAMLESS_NATIVE_RECOVERY_ZONE_ID";
    private const string ZoneNameVariable = "SEAMLESS_NATIVE_RECOVERY_ZONE_NAME";
    private const string RoutingZoneIdVariable = "SEAMLESS_NATIVE_RECOVERY_ROUTING_ZONE_ID";
    private const string ZoneGenerationVariable = "SEAMLESS_NATIVE_RECOVERY_ZONE_GENERATION";
    private const string SeverEachPhaseVariable = "SEAMLESS_NATIVE_RECOVERY_SEVER_EACH_PHASE";
    private const string EventTriggerVariable = "SEAMLESS_NATIVE_RECOVERY_EVENT_TRIGGER_PATH";
    private static readonly TimeSpan PhaseTimeout = TimeSpan.FromMinutes(3);
    private readonly System.Collections.Generic.List<GameObject> _created = new();

    [TearDown]
    public void TearDown()
    {
        NetworkEntitySpawner.EditorInstantiateOverride = null;
        GatewayConnector.GatherPermitRequestDiagnosticForTests = null;
        foreach (GameObject value in _created)
            if (value != null) UnityEngine.Object.DestroyImmediate(value);
        _created.Clear();
    }

    [Test]
    public void ProductionZone_AdmitsThenRecoversAColdPlacementThroughTheRealProgressDatabase()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(RunVariable), "1", StringComparison.Ordinal))
            Assert.Ignore("Requires the opt-in native lifecycle recovery acceptance host.");
        string mode = Require(ModeVariable);
        string lease = Require(LeaseVariable);
        string storage = Require(StorageVariable);
        string readyPath = Require(ReadyVariable);
        string finishPath = Require(FinishVariable);
        string stagePath = Require(StageVariable);
        string zoneId = Require(ZoneIdVariable);
        string zoneName = Require(ZoneNameVariable);
        string killAt = Environment.GetEnvironmentVariable(KillAtVariable) ?? string.Empty;
        bool severEachPhase = string.Equals(Environment.GetEnvironmentVariable(SeverEachPhaseVariable), "1", StringComparison.Ordinal);
        Assert.IsTrue(int.TryParse(Require(ZonePortVariable), out int expectedPort) && expectedPort is > 0 and <= 65535, "Native host supplied an invalid zone port.");
        Assert.IsTrue(int.TryParse(Require(RoutingZoneIdVariable), out int routingZoneId) && routingZoneId > 0, "Native host supplied an invalid routing zone id.");
        Assert.IsTrue(long.TryParse(Require(ZoneGenerationVariable), out long zoneGeneration) && zoneGeneration > 0, "Native host supplied an invalid zone generation.");
        Require("GATEWAY_CONNECTION_KEY");
        Require("ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL");
        Require("ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL");
        Assert.True(Directory.Exists(storage), "The native host must create the isolated outbox storage root.");
        Assert.That(mode, Is.EqualTo("admit").Or.EqualTo("recover"));

        GameObject owner = new("Native lifecycle recovery zone host");
        _created.Add(owner);
        owner.SetActive(false);
        Server server = owner.AddComponent<Server>();
        GatewayConnector connector = owner.AddComponent<GatewayConnector>();
        ZoneManagerRegistrar registrar = owner.AddComponent<ZoneManagerRegistrar>();
        server.enabled = false; connector.enabled = false; registrar.enabled = false;
        SetAutoProperty(registrar, "ZoneId", zoneId);
        SetAutoProperty(registrar, "ZoneGeneration", zoneGeneration);
        SetField(registrar, "zoneName", zoneName);
        SetField(connector, "zoneIntId", routingZoneId);
        SetField(server, "listenPort", expectedPort);
        SetField(connector, "serverSecret", "actual-zone-event-server-secret");
        SetField(connector, "zoneOutboxStorageRoot", storage);
        SetField(connector, "zoneOutboxLeaseAddress", lease);
        SetField(connector, "zoneOutboxMaximumActivePlacements", 2);
        SetField(connector, "zoneOutboxMaximumPendingEvents", 4);
        SetField(connector, "zoneOutboxMaximumPendingPayloadBytes", 16384L);
        SetField(connector, "zoneOutboxMaximumOldestAgeSeconds", 60);
        SetField(connector, "zoneOutboxMaximumJournalBytes", 65536L);
        NetworkEntitySpawner.EditorInstantiateOverride = (_, _, _, _, _, _) =>
        {
            GameObject player = new("NativeRecoveryPlayer");
            _created.Add(player);
            return System.Threading.Tasks.Task.FromResult(player);
        };
        owner.SetActive(true);
        Invoke(server, "Awake");
        Invoke(connector, "Awake");
        Assert.AreEqual(expectedPort, ((NetManager)GetField(server, "netManager")).LocalPort, "The native Server must bind the endpoint listed in the Gateway topology.");
        Invoke(server, "Start");
        Invoke(connector, "Start");
        Assert.IsNotNull(GetField(connector, "_outboxAdmission"), "the production Connector must compose its outbox coordinator from the ZoneManager lease endpoint.");
        object host = GetField(connector, "_outboxRuntimeHost");
        Assert.IsTrue((bool)host.GetType().GetProperty("RecoveryEnabled", BindingFlags.Instance | BindingFlags.Public).GetValue(host), "the production composition must attach the lifecycle recovery coordinator.");
        ZonePlacementOutboxRuntime runtime = Runtime(connector);
        var stages = new StageWriter(stagePath);
        var coordinator = (ZoneLifecycleRecoveryTransportCoordinator)GetField(connector, "_lifecycleRecovery");
        Assert.IsNotNull(coordinator);
        coordinator.TraceForTests = trace => stages.Write("trace:" + trace);
        GatewayConnector.GatherPermitRequestDiagnosticForTests = reason => stages.Write("trace:" + reason);
        stages.Write("composed:" + mode + ":generation=" + zoneGeneration);
        File.WriteAllText(readyPath, "ready", new UTF8Encoding(false));

        if (mode == "admit")
        {
            // The host admits one client through the executable Gateway; the production admission opens the
            // authorized placement and its sidecar reaches Active on the commit receipt. The host kills this
            // process afterwards, so the placement is left cold on disk with its lease still current.
            string placementId = null;
            Pump(server, connector, "authorized admission", () =>
            {
                placementId ??= FirstPlacement(runtime);
                return placementId != null && Phase(runtime, placementId) == ZoneLifecycleAuthorityPhase.Active;
            }, stages);
            stages.Write("active:" + placementId);
            // The host may leave work behind for the recovery to replay: the Gather permit the executable Gateway
            // requests for the admitted client is granted by the production registry (its phase is traced here),
            // and when the host drops the trigger file the production event API saves one EnemyKilled event per
            // enemy it names, in order. The host holds the Gateway's Progress paths so none is ever acknowledged.
            string eventTrigger = Environment.GetEnvironmentVariable(EventTriggerVariable) ?? string.Empty;
            ZoneLifecyclePermitPhase lastAdmittedPermit = ZoneLifecyclePermitPhase.None;
            // One reservation is outstanding per placement at a time, as gameplay submits: the next enemy is
            // saved once the previous save completed.
            System.Collections.Generic.Queue<string> enemies = null;
            bool eventInFlight = false;
            Pump(server, connector, "host kill after Active", () =>
            {
                ZoneLifecyclePermitPhase? permit = PermitPhase(runtime, placementId);
                if (permit.HasValue && permit.Value != lastAdmittedPermit)
                {
                    lastAdmittedPermit = permit.Value;
                    stages.Write("permit:" + permit.Value);
                }
                if (enemies == null && eventTrigger.Length != 0 && File.Exists(eventTrigger))
                {
                    enemies = new System.Collections.Generic.Queue<string>();
                    foreach (string line in File.ReadAllLines(eventTrigger)) if (line.Trim().Length != 0) enemies.Enqueue(line.Trim());
                }
                if (enemies != null && enemies.Count != 0 && !eventInFlight)
                {
                    string enemyId = enemies.Dequeue();
                    eventInFlight = true;
                    bool accepted = runtime.TrySubmitEvent(placementId, ZoneEventDraft.EnemyKilled(enemyId), DateTime.UtcNow, completion =>
                    {
                        stages.Write("event:" + completion.Kind + ":" + (completion.Event?.EventSequence ?? 0) + ":" + enemyId);
                        eventInFlight = false;
                    });
                    stages.Write("event-submit:" + enemyId + ":" + accepted);
                    if (!accepted) eventInFlight = false;
                }
                return File.Exists(finishPath);
            }, stages);
            return;
        }

        // Recovery: the coordinator discovers the cold placement, the Gateway connects from the topology, and the
        // typed exchange runs to completion. An optional kill-at phase ends this process right after that durable
        // phase is checkpointed, so the next run resumes from the sidecar through a located claim.
        string recovered = null;
        ZoneLifecycleAuthorityPhase lastPhase = 0;
        ZoneLifecyclePermitPhase lastPermit = ZoneLifecyclePermitPhase.None;
        // Same-owner reconnect: once per settled retained phase the Zone severs its Gateway connection; the Gateway
        // reconnects from the topology, the Zone rebinds the new peer and re-offers its retained claim.
        var severed = new System.Collections.Generic.HashSet<ZoneLifecycleAuthorityPhase>();
        var netManager = (NetManager)GetField(server, "netManager");
        Pump(server, connector, "recovery to completion", () =>
        {
            recovered ??= FirstPlacement(runtime);
            if (recovered != null && runtime.GetState(recovered) == ZonePlacementOutboxState.Draining && TryObserveRecoveredAuthority(runtime, recovered, out RecoveryObservation observation))
            {
                ZoneLifecycleAuthorityRecord current = observation.Current;
                if (current.Phase != lastPhase || current.PermitPhase != lastPermit || stages.Tick(5000))
                {
                    lastPhase = current.Phase; lastPermit = current.PermitPhase;
                    stages.Write("phase:" + current.Phase + ":" + current.PermitPhase + ":" + current.Generation + ":claimPending=" + observation.ClaimPending +
                        ":checkpointPending=" + observation.CheckpointPending + ":prepared=" + observation.Prepared + ":terminal=" + observation.Terminal +
                        ":obligations=" + coordinator.ObligationCount + ":admission=" + coordinator.OrdinaryAdmissionOpen);
                }
                if (severEachPhase && !observation.CheckpointPending && !observation.ClaimPending && observation.HasClaim &&
                    !string.Equals(current.Phase.ToString(), killAt, StringComparison.Ordinal) && severed.Add(current.Phase))
                {
                    int count = netManager.ConnectedPeersCount;
                    netManager.DisconnectAll();
                    stages.Write("sever:" + current.Phase + ":" + current.Generation + ":peers=" + count);
                }
                if (killAt.Length != 0 && string.Equals(current.Phase.ToString(), killAt, StringComparison.Ordinal) && !observation.CheckpointPending)
                {
                    // The durable phase is written and acknowledged; a killed Zone must resume from exactly here.
                    stages.Write("kill:" + current.Phase + ":" + current.Generation);
                    Process.GetCurrentProcess().Kill();
                }
            }
            return File.Exists(finishPath) || (recovered != null && Directory.GetFiles(storage, "*.lifecycle").Length == 0 && runtime.GetState(recovered) == ZonePlacementOutboxState.Closed);
        }, stages);
        stages.Write("released");
        Assert.AreEqual(0, Directory.GetFiles(storage, "*.lifecycle").Length, "the completed recovery deletes the sidecar");
        Assert.AreEqual(0, Directory.GetFiles(storage, "*.outbox").Length, "the completed recovery deletes the journal");
        Assert.AreEqual(0, Directory.GetFiles(storage, "*.outbox.lock").Length, "the completed recovery deletes the journal lock");
    }

    private static string Require(string name)
    {
        string value = Environment.GetEnvironmentVariable(name);
        Assert.IsFalse(string.IsNullOrWhiteSpace(value), "Native host setup is missing " + name + ".");
        return value;
    }

    private static void Pump(Server server, GatewayConnector connector, string phase, Func<bool> complete, StageWriter stages)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (!complete())
        {
            Invoke(server, "Update");
            Invoke(connector, "FixedUpdate");
            Thread.Sleep(2);
            if (timer.Elapsed > PhaseTimeout)
            {
                stages.Write("timeout:" + phase);
                Assert.Fail("Timed out at native lifecycle recovery phase: " + phase);
            }
        }
    }

    private static ZonePlacementOutboxRuntime Runtime(GatewayConnector connector)
    {
        object host = GetField(connector, "_outboxRuntimeHost");
        Assert.IsNotNull(host);
        return (ZonePlacementOutboxRuntime)host.GetType().GetProperty("Runtime", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(host);
    }

    private static string FirstPlacement(ZonePlacementOutboxRuntime runtime)
    {
        IDictionary placements = (IDictionary)GetField(runtime, "_placements");
        lock (GetField(runtime, "_gate"))
        {
            foreach (DictionaryEntry entry in placements) return (string)entry.Key;
        }
        return null;
    }

    private static ZoneLifecycleAuthorityPhase? Phase(ZonePlacementOutboxRuntime runtime, string placementId)
    {
        IDictionary placements = (IDictionary)GetField(runtime, "_placements");
        object placement;
        lock (GetField(runtime, "_gate")) { placement = placements.Contains(placementId) ? placements[placementId] : null; }
        if (placement == null) return null;
        var authority = (ZoneLifecycleAuthorityHandle)GetField(placement, "LifecycleAuthority");
        if (authority == null) return null;
        try { return authority.Current.Phase; } catch (ObjectDisposedException) { return null; }
    }

    private static ZoneLifecyclePermitPhase? PermitPhase(ZonePlacementOutboxRuntime runtime, string placementId)
    {
        IDictionary placements = (IDictionary)GetField(runtime, "_placements");
        object placement;
        lock (GetField(runtime, "_gate")) { placement = placements.Contains(placementId) ? placements[placementId] : null; }
        if (placement == null) return null;
        var authority = (ZoneLifecycleAuthorityHandle)GetField(placement, "LifecycleAuthority");
        if (authority == null) return null;
        try { return authority.Current.PermitPhase; } catch (ObjectDisposedException) { return null; }
    }

    private sealed class RecoveryObservation
    {
        internal ZoneLifecycleAuthorityRecord Current;
        internal bool ClaimPending, CheckpointPending, Prepared, Terminal, HasClaim;
    }

    private static bool TryObserveRecoveredAuthority(ZonePlacementOutboxRuntime runtime, string placementId, out RecoveryObservation observation)
    {
        observation = null;
        if (!runtime.TryGetRecoveryRegistrationIssuer(placementId, out ZoneLifecycleRecoveryRegistrationIssuer issuer)) return false;
        if (!(GetField(issuer, "_owner") is ZoneLifecycleAuthorityHandle authority)) return false;
        // The worker may close this handle after the runtime lookup. Read one complete observation under its
        // lock, and leave completion to the existing Closed/files/finish checks if closure won that race.
        lock (GetField(authority, "_gate"))
        {
            try
            {
                observation = new RecoveryObservation
                {
                    Current = authority.Current,
                    ClaimPending = authority.RecoveryClaimPending,
                    CheckpointPending = authority.RecoveryCheckpointPending,
                    Prepared = authority.RecoveryBootstrapPrepared,
                    Terminal = authority.RecoveryBootstrapTerminal,
                    HasClaim = authority.RecoveryClaim != null,
                };
                return true;
            }
            catch (ObjectDisposedException) { return false; }
        }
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

    /// <summary>Appends one observed stage per line so the host can follow and diagnose the Zone side.</summary>
    private sealed class StageWriter
    {
        private readonly string _path;
        private int _ticks;
        internal StageWriter(string path) { _path = path; }
        /// <summary>True once every <paramref name="every"/> calls, for periodic progress lines.</summary>
        internal bool Tick(int every) => ++_ticks % every == 0;
        internal void Write(string stage)
        {
            try { File.AppendAllText(_path, stage + "\n", new UTF8Encoding(false)); } catch { }
        }
    }
}
