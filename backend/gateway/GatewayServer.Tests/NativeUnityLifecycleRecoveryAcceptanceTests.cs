extern alias gatewayapp;

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Backend.Shared;
using Seamless.Progress;
using Grpc.Core;
using LiteNetLib;
using LiteNetLib.Utils;
using Npgsql;
using Production = gatewayapp::GatewayServer;
using Seamless.Progression;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace GatewayServer.Tests;

/// <summary>Opt-in only: real PostgreSQL, Redis, Progress, ZoneManager, the executable Gateway and real Unity Zone processes.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NativeLifecycleRecoveryAcceptanceTheoryAttribute : TheoryAttribute
{
    public NativeLifecycleRecoveryAcceptanceTheoryAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(NativeUnityLifecycleRecoveryAcceptanceTests.RunVariable), "1", StringComparison.Ordinal))
            Skip = "Set " + NativeUnityLifecycleRecoveryAcceptanceTests.RunVariable + "=1 and select this native lifecycle recovery acceptance.";
        else if (!DockerAvailability.IsAvailable)
            Skip = "Native lifecycle recovery acceptance requires an available Docker daemon.";
    }
}

/// <summary>
/// Final acceptance of the lifecycle recovery plan with real processes: a Unity Zone admits one placement through
/// the executable Gateway and the real Progress database, is killed cold, and a restarted Zone recovers it end to
/// end (claim, drain, recorded Close, retirement, receipt, confirmation, completion, release). Along the way the
/// Zone is killed again right after a durable phase and resumes from its sidecar through a located claim, and the
/// Gateway is killed between the recorded Close and its acknowledgement so the Zone's exact-digest retransmission
/// reaches a replacement Gateway that takes the claim over.
/// </summary>
public sealed class NativeUnityLifecycleRecoveryAcceptanceTests : IAsyncLifetime
{
    internal const string RunVariable = "SEAMLESS_NATIVE_LIFECYCLE_RECOVERY_RUN";
    private const string UnityVariable = "SEAMLESS_NATIVE_RECOVERY_UNITY_EDITOR";
    private const string UnityProjectVariable = "SEAMLESS_NATIVE_RECOVERY_UNITY_PROJECT";
    /// <summary>An enemy of the real reward catalog, so the replayed kill is recorded Ok.</summary>
    private const string RecoveredEnemyId = "enemy01";
    private const string SecondEnemyId = "enemy02";
    /// <summary>The largest enemy id the production event codec admits (128 bytes); the reward catalog records it as UnknownEnemy.</summary>
    private static readonly string LargestUnknownEnemyId = new('u', 128);
    private const string UnityFilter = "NativeGatewayLifecycleRecoveryPairTests.ProductionZone_AdmitsThenRecoversAColdPlacementThroughTheRealProgressDatabase";
    private const string NativeTempRoot = @"C:\Temp";
    private const string ZoneName = "NativeRecoveryZone";
    private const int RoutingZoneId = 74;
    private const string UserId = "native-recovery-alice";
    private static readonly TimeSpan NativeTotalTimeout = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan UnityGracefulExitTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan UnityForcedExitTimeout = TimeSpan.FromSeconds(2);

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();
    private readonly string _secret = "native-recovery-progress-" + Guid.NewGuid().ToString("N");
    private Process? _progress;
    private Uri? _origin;

    public async Task InitializeAsync()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(RunVariable), "1", StringComparison.Ordinal) || !DockerAvailability.IsAvailable) return;
        await _postgres.StartAsync();
        await _redis.StartAsync();
        await SeedCanonicalReadyAsync(_postgres.GetConnectionString());
        int port = ReservePort();
        _origin = new Uri($"http://127.0.0.1:{port}/");
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ProgressServerDll())!,
        };
        start.ArgumentList.Add(ProgressServerDll());
        start.Environment["ASPNETCORE_URLS"] = _origin.ToString();
        // The default metrics port 9185 can already be taken on a shared CI host.
        start.Environment["PROGRESS_METRICS_PORT"] = ReservePort().ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["PROGRESS_RUNTIME_MODE"] = "Canonical";
        start.Environment["PROGRESS_SERVICE_SECRET"] = _secret;
        start.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"] = _postgres.GetConnectionString();
        _progress = Process.Start(start) ?? throw new InvalidOperationException("Progress child could not start.");
        _progress.OutputDataReceived += static (_, _) => { };
        _progress.ErrorDataReceived += static (_, _) => { };
        _progress.BeginOutputReadLine(); _progress.BeginErrorReadLine();
        await WaitForHealthAsync();
    }

    public async Task DisposeAsync()
    {
        if (_progress is not null)
        {
            try { if (!_progress.HasExited) _progress.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { await _progress.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
            _progress.Dispose();
        }
        if (_origin is not null) { await _redis.DisposeAsync(); await _postgres.DisposeAsync(); }
    }

    /// <summary>
    /// The replay matrix. Recorded: Progress recorded the Gather and the Gateway never learned it, one saved event.
    /// NotRecorded: the Gateway never reached Progress with the Gather, and three saved events wait in the journal —
    /// a real enemy, the largest event the production codec admits (a 128-byte enemy id the reward catalog does not
    /// know, recorded as the UnknownEnemy rejection) and a second real enemy — so the recovered drain replays a
    /// multi-event window in order and seals at its last sequence.
    /// </summary>
    [NativeLifecycleRecoveryAcceptanceTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RealProcesses_RecoverAColdPlacementAcrossZoneKillsAndAGatewayReplacement(bool gatherRecorded)
    {
        Assert.NotNull(_origin);
        string[] savedEnemies = gatherRecorded ? [RecoveredEnemyId] : [RecoveredEnemyId, LargestUnknownEnemyId, SecondEnemyId];
        string unityEditor = Environment.GetEnvironmentVariable(UnityVariable) ?? string.Empty;
        string unityProject = Environment.GetEnvironmentVariable(UnityProjectVariable) ?? string.Empty;
        Assert.True(File.Exists(unityEditor), "The explicit native Unity editor path is unavailable.");
        Assert.True(Directory.Exists(unityProject), "The explicit native Unity project path is unavailable.");

        Stopwatch total = Stopwatch.StartNew();
        string suffix = Guid.NewGuid().ToString("N");
        string managerId = Guid.NewGuid().ToString("D");
        string authSecret = "native-recovery-auth-" + suffix;
        string prefix = "native-recovery-" + suffix;
        string storage = Path.Combine(NativeTempRoot, "seamless-native-recovery-" + suffix);
        string stageFile = Path.Combine(NativeTempRoot, "seamless-native-recovery-stage-" + suffix + ".txt");
        string eventTrigger = Path.Combine(NativeTempRoot, "seamless-native-recovery-event-trigger-" + suffix + ".txt");
        var stages = new List<string>();
        void SetStage(string value) { stages.Add(value); File.AppendAllText(stageFile, value + "\n", new UTF8Encoding(false)); }
        int zonePort = ReserveUdpPort();
        Directory.CreateDirectory(NativeTempRoot);
        Directory.CreateDirectory(storage);

        await using var manager = await GatewayZoneEventActualHostAcceptanceTests.ZoneManagerHost.StartAsync(_redis.GetConnectionString(), prefix);
        using var topology = await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString());
        // The Zone registrar is not driven here, so the registry entry the Gateway verifies registrations against
        // is seeded with a validity that outlives the whole multi-process scenario.
        // Every restarted Zone process registers as the next runtime generation, like a real relaunch: the lease
        // service grants a Recovery lease only for a generation that is no longer live, and Progress requires the
        // recovery lease generation to be older than the registering Zone.
        long zoneGeneration = 1;
        SeedZoneAuthority(topology.GetDatabase(), prefix, managerId, zonePort, zoneGeneration, TimeSpan.FromMinutes(40));
        var zones = new AcceptanceZoneManager(managerId, RoutingZoneId, zoneGeneration, ZoneName, zonePort);
        using var client = new AdmissionClient(UserId, authSecret, GatewayZoneEventActualHostAcceptanceTests.ConnectionKey);
        Production.GatewayRunHandle? host = null;
        RecoveryProgressHandler? handler = null;
        UnityRun? unity = null;
        ExceptionDispatchInfo? bodyFailure = null;
        Production.GatewayRunHandle StartGateway(string gatewayId, RecoveryProgressHandler wire) => Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
            Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
                "GATEWAY_SERVER_SECRET" => GatewayZoneEventActualHostAcceptanceTests.ServerSecret,
                "GATEWAY_CONNECTION_KEY" => GatewayZoneEventActualHostAcceptanceTests.ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => _origin!.ToString(), "PROGRESS_SERVICE_SECRET" => _secret,
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => GatewayZoneEventActualHostAcceptanceTests.ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _redis.GetConnectionString(), "GATEWAY_REDIS_PREFIX" => prefix,
                _ => null,
            }),
            Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? gatewayId : null, "host"),
            new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _redis.GetConnectionString(), prefix), DateTime.UtcNow,
            manager.Origin, Production.GatewayProgressStartupPath.Remote, 0, 0, 2, wire,
            new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2, zones,
            ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
        async Task<UnityRun> StartUnityAsync(string mode, string killAt, int index, bool severEachPhase = false)
        {
            if (index > 1)
            {
                zoneGeneration = index;
                SeedZoneAuthority(topology.GetDatabase(), prefix, managerId, zonePort, zoneGeneration, TimeSpan.FromMinutes(40));
                zones.Generation = zoneGeneration;
            }
            string ready = Path.Combine(NativeTempRoot, $"seamless-native-recovery-ready-{suffix}-{index}.txt");
            string finish = Path.Combine(NativeTempRoot, $"seamless-native-recovery-finish-{suffix}-{index}.txt");
            string zoneStages = Path.Combine(NativeTempRoot, $"seamless-native-recovery-zone-{suffix}-{index}.txt");
            string results = Path.Combine(NativeTempRoot, $"seamless-native-recovery-{suffix}-{index}.xml");
            string log = Path.Combine(NativeTempRoot, $"seamless-native-recovery-{suffix}-{index}.log");
            var start = new ProcessStartInfo(unityEditor) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = unityProject };
            start.ArgumentList.Add("-batchmode"); start.ArgumentList.Add("-nographics");
            start.ArgumentList.Add("-projectPath"); start.ArgumentList.Add(unityProject);
            start.ArgumentList.Add("-zonePort"); start.ArgumentList.Add(zonePort.ToString(System.Globalization.CultureInfo.InvariantCulture));
            start.ArgumentList.Add("-metricsDisabled");
            start.ArgumentList.Add("-runTests"); start.ArgumentList.Add("-testPlatform"); start.ArgumentList.Add("EditMode");
            start.ArgumentList.Add("-testFilter"); start.ArgumentList.Add(UnityFilter);
            start.ArgumentList.Add("-testResults"); start.ArgumentList.Add(results);
            start.ArgumentList.Add("-logFile"); start.ArgumentList.Add(log);
            start.Environment["GATEWAY_CONNECTION_KEY"] = GatewayZoneEventActualHostAcceptanceTests.ConnectionKey;
            start.Environment[RunVariable] = "1";
            start.Environment["SEAMLESS_NATIVE_RECOVERY_MODE"] = mode;
            start.Environment["SEAMLESS_NATIVE_RECOVERY_KILL_AT"] = killAt;
            start.Environment["SEAMLESS_NATIVE_RECOVERY_SEVER_EACH_PHASE"] = severEachPhase ? "1" : "0";
            start.Environment["SEAMLESS_NATIVE_RECOVERY_EVENT_TRIGGER_PATH"] = eventTrigger;
            start.Environment["SEAMLESS_NATIVE_RECOVERY_ZONE_PORT"] = zonePort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["SEAMLESS_NATIVE_RECOVERY_LEASE_ADDRESS"] = manager.Origin.AbsoluteUri;
            start.Environment["SEAMLESS_NATIVE_RECOVERY_STORAGE_ROOT"] = storage;
            start.Environment["SEAMLESS_NATIVE_RECOVERY_READY_PATH"] = ready;
            start.Environment["SEAMLESS_NATIVE_RECOVERY_FINISH_PATH"] = finish;
            start.Environment["SEAMLESS_NATIVE_RECOVERY_STAGE_PATH"] = zoneStages;
            start.Environment["SEAMLESS_NATIVE_RECOVERY_ZONE_ID"] = managerId;
            start.Environment["SEAMLESS_NATIVE_RECOVERY_ZONE_NAME"] = ZoneName;
            start.Environment["SEAMLESS_NATIVE_RECOVERY_ZONE_GENERATION"] = zoneGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["SEAMLESS_NATIVE_RECOVERY_ROUTING_ZONE_ID"] = RoutingZoneId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL"] = GatewayZoneEventActualHostAcceptanceTests.ActiveLeaseSecret;
            start.Environment["ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL"] = GatewayZoneEventActualHostAcceptanceTests.RecoveryLeaseSecret;
            start.Environment["ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS"] = "2";
            start.Environment["ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS"] = "4";
            TimeSpan remaining = NativeTotalTimeout - total.Elapsed;
            Assert.True(remaining > UnityGracefulExitTimeout + UnityForcedExitTimeout, "Native setup exhausted the shared deadline before Unity run " + index + " could start.");
            var cleanup = new NativeGuildPairCleanup(new StopwatchMonotonicClock(), () => { }, () => { }, new WindowsProcessProbe());
            IReadOnlyList<NativeProcessIdentity> baseline = OwnedUnityEditorProcessAdapter.Snapshot(unityEditor);
            (OwnedUnityEditorProcessAdapter owner, NativeGuildPairDeadline deadline) = await NativeUnityProcessAttachment.StartAndAttachAsync(start, unityEditor, baseline, cleanup, remaining);
            await owner.ResolveAsync(deadline.Cap(TimeSpan.FromSeconds(8)));
            return new UnityRun(index, owner, deadline, cleanup, ready, finish, zoneStages, results, log);
        }
        var ingress = new List<string>();
        Production.GateWayServer.LifecycleRecoveryIngressObserverForTests = (packet, outcome) => { lock (ingress) { string entry = packet.GetType().Name.Replace("ZoneLifecycle", string.Empty).Replace("2Packet", string.Empty) + "=" + (outcome?.ToString() ?? "undispatched"); if (ingress.Count == 0 || ingress[^1] != entry) ingress.Add(entry); if (ingress.Count > 200) ingress.RemoveAt(0); } };
        Production.GatewayLifecycleRecoveryBootstrapCoordinator.DiagnosticForTests = reason => { lock (ingress) { if (ingress.Count == 0 || ingress[^1] != reason) ingress.Add(reason); if (ingress.Count > 200) ingress.RemoveAt(0); } };
        Production.GatewayLifecycleRecoveryVerifiedAuthorityFactory.DiagnosticForTests = reason => { lock (ingress) { if (ingress.Count == 0 || ingress[^1] != reason) ingress.Add(reason); if (ingress.Count > 200) ingress.RemoveAt(0); } };
        Production.GateWayServer.RemoteCommandQueueObserverForTests = reason => { lock (ingress) { string entry = "remote-command:" + reason; if (ingress.Count == 0 || ingress[^1] != entry) ingress.Add(entry); if (ingress.Count > 200) ingress.RemoveAt(0); } };
        string Ingress() { lock (ingress) return string.Join(",", ingress); }
        try
        {
            SetStage("gateway-start");
            handler = new RecoveryProgressHandler(_origin!, manager.Origin);
            host = StartGateway("native-recovery-gateway", handler);
            Assert.True(client.Start());

            // Run 1: the production admission opens the placement through the real Progress database, and the
            // Zone is killed cold with its sidecar at Active.
            SetStage("unity-1-admit");
            unity = await StartUnityAsync("admit", string.Empty, 1);
            await PumpUntilAsync(() => File.Exists(unity.Ready), unity, host, client, () => "unity ready");
            client.Connect(host.ClientPort);
            await PumpUntilAsync(() => client.Connected, unity, host, client, () => "client connect");
            client.SendHello();
            await PumpUntilAsync(() => unity.Stage("active:") is not null, unity, host, client, () => "zone active stage; db=" + PlacementStateAsync().GetAwaiter().GetResult());
            string placementId = unity.Stage("active:")!["active:".Length..].Trim();
            Assert.Equal("Active", await PlacementStateAsync());
            Assert.Equal(1, Directory.GetFiles(storage, "*.lifecycle").Length);

            // Work the recovery must replay later. The client gathers: the executable Gateway asks the production
            // permit registry for a Gather permit (GrantIntent then Granted in the sidecar), Progress records the
            // Gather, and this host drops the Gateway's response so the permit is never released. Then the Zone
            // saves one EnemyKilled event through the production event API and the host refuses the Gateway's
            // `/api/progress/events` call, so the saved event is never acknowledged.
            SetStage("unity-1-gather-permit:recorded=" + gatherRecorded);
            if (gatherRecorded) handler.DropGatherResponses = true; else handler.RefuseGatherCommands = true;
            Production.GatewaySession? session = null;
            await PumpUntilAsync(() => host.TryGetSession(client.AuthSessionId, out session) && session?.RemoteProgressSnapshot is not null && session.ZonePeer is not null, unity, host, client,
                () => "gateway session snapshot; session=" + (session is null ? "none" : "snapshot=" + (session.RemoteProgressSnapshot is not null) + ",consumer=" + (session.RemoteProgressConsumer is not null) + ",zonePeer=" + (session.ZonePeer is not null)), limit: TimeSpan.FromMinutes(2));
            SetStage("unity-1-gather-sent:epoch=" + session!.RemoteCommandEpoch + ",sequence=" + session.RemoteNextSequence + ",revision=" + session.RemoteProgressSnapshot!.ProgressRevision);
            client.SendGather(session.RemoteCommandEpoch, session.RemoteNextSequence, session.RemoteProgressSnapshot.ProgressRevision);
            await PumpUntilAsync(() => (gatherRecorded ? handler.DroppedGatherResponses : handler.RefusedGatherCommands) >= 1 && unity.Stage("permit:Granted") is not null, unity, host, client,
                () => "gather permit granted and response dropped or refused; stages=" + unity.Stages() + "; dropped=" + handler.DroppedGatherResponses + "; refused=" + handler.RefusedGatherCommands + "; paths=" + handler.AllPaths() + "; ingress=" + Ingress(), limit: TimeSpan.FromMinutes(2));
            Assert.Equal(gatherRecorded ? 1L : 0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            SetStage("unity-1-saved-events:" + savedEnemies.Length);
            handler.DropEvents = true;
            File.WriteAllText(eventTrigger, string.Join("\n", savedEnemies) + "\n", new UTF8Encoding(false));
            await PumpUntilAsync(() => handler.DroppedEvents >= 1 && savedEnemies.Select((enemy, index) =>
                unity.Stage("event-submit:" + enemy + ":True") is not null &&
                unity.Stage("event:DurableEnqueued:" + (index + 1) + ":" + enemy) is not null).All(complete => complete), unity, host, client,
                () => "saved events and dropped events call; stages=" + unity.Stages() + "; droppedEvents=" + handler.DroppedEvents + "; paths=" + handler.AllPaths(), limit: TimeSpan.FromMinutes(2));
            for (int i = 0; i < savedEnemies.Length; i++)
            {
                Assert.Contains("event-submit:" + savedEnemies[i] + ":True", unity.Stages());
                Assert.Contains("event:DurableEnqueued:" + (i + 1) + ":" + savedEnemies[i], unity.Stages());
            }
            Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.enemy_kill_count WHERE user_id=@u;"));
            Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=@u;"));
            Assert.Equal("Granted", unity.Stages().Split(" | ").Where(s => s.StartsWith("permit:", StringComparison.Ordinal)).Last()["permit:".Length..].Trim());
            SetStage("unity-1-kill:" + placementId);
            await unity.KillAsync();
            handler.DropGatherResponses = false; handler.DropEvents = false;
            Assert.Equal(1, Directory.GetFiles(storage, "*.lifecycle").Length);
            Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;"));

            // Run 2: the restarted Zone discovers the cold placement, the Gateway connects from the topology, the
            // claim is created against the database and the recovery Close is begun; the Zone kills itself right
            // after the Draining generation is checkpointed.
            SetStage("unity-2-recover-kill-at-draining");
            unity = await StartUnityAsync("recover", "Draining", 2, severEachPhase: true);
            await PumpUntilAsync(() => File.Exists(unity.Ready), unity, host, client, () => "unity 2 ready");
            await PumpUntilAsync(() => unity.HasExited, unity, host, client, () => "zone self-kill at Draining; stages=" + unity.Stages() + "; claim=" + ClaimPhaseAsync().GetAwaiter().GetResult() + "; paths=" + handler.Paths() + "; gateway=" + RecoverySnapshots() + "; ingress=" + Ingress(), allowExit: true, limit: TimeSpan.FromMinutes(4));
            Assert.Contains("kill:Draining", unity.Stages());
            // The same-owner reconnect at DrainIntent: the Zone severed its connection, the Gateway reconnected and
            // the retained claim was re-offered and rebound to the same routing owner before Draining was written.
            Assert.Contains("sever:DrainIntent", unity.Stages());
            Assert.Contains("ClaimRecoveryOffer=Accepted", Ingress());
            // Recovered Gather replay: the DrainIntent held on the Granted permit, the Gateway leased and queried
            // the recorded Gather against the real database, and the Zone released the exact permit from that
            // verdict (ReleaseIntent, then Released, one checkpoint each) before the drain wrote Draining.
            string run2 = unity.Stages();
            Assert.Contains("phase:DrainIntent:Granted", run2);
            Assert.Contains("trace:recovered-hold-permit", run2);
            Assert.Contains(gatherRecorded ? "trace:recovered-gather-Recorded" : "trace:recovered-gather-NotRecorded", run2);
            Assert.DoesNotContain(gatherRecorded ? "trace:recovered-gather-NotRecorded" : "trace:recovered-gather-Recorded", run2);
            Assert.Equal(gatherRecorded ? 1L : 0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            Assert.Contains("phase:DrainIntent:ReleaseIntent", run2);
            Assert.Contains("phase:DrainIntent:Released", run2);
            Assert.Contains("phase:Draining:Released", run2);
            Assert.Contains("/api/progress/lifecycle-recovery/recovered-gather/lease", handler.Paths());
            Assert.Contains("/api/progress/lifecycle-recovery/recovered-gather/query", handler.Paths());
            Assert.Equal("Draining", await ClaimPhaseAsync());
            Assert.Equal("Active", await PlacementStateAsync());
            await unity.KillAsync();

            // Run 3: the Zone resumes from the sidecar through a located claim. The Gateway is killed while the
            // recorded Close is held between Progress and its acknowledgement; a replacement Gateway with a new
            // identity takes the claim over from the Zone's exact-digest retransmission and drives the recorded
            // result, retirement, receipt and confirmation. The Zone kills itself right after the Confirmed
            // checkpoint is acknowledged, before any completion result reaches it; the Gateway completes the claim
            // against the database on its own.
            SetStage("unity-3-recover-kill-at-confirmed");
            handler.HoldAdvanceClose = true;
            unity = await StartUnityAsync("recover", "Confirmed", 3, severEachPhase: true);
            await PumpUntilAsync(() => File.Exists(unity.Ready), unity, host, client, () => "unity 3 ready");
            lock (ingress) ingress.Clear();
            await PumpUntilAsync(() => handler.AdvanceCloseHeld, unity, host, client, () => "advance-close held; stages=" + unity.Stages() + "; claim=" + ClaimPhaseAsync().GetAwaiter().GetResult() + "; paths=" + handler.Paths() + "; gateway=" + RecoverySnapshots() + "; ingress=" + Ingress());
            Assert.Equal("Closed", await PlacementStateAsync());
            Assert.Equal("LifecycleIntent", await ClaimPhaseAsync());
            // The saved event was replayed at Draining through the first Gateway, before it is killed below.
            string firstGatewayPaths = handler.Paths();
            SetStage("gateway-kill-between-advance-and-ack");
            host.Dispose(); host = null;
            handler.Dispose();
            handler = new RecoveryProgressHandler(_origin!, manager.Origin);
            host = StartGateway("native-recovery-gateway-replacement", handler);
            SetStage("gateway-replacement-started");
            await PumpUntilAsync(() => unity.HasExited, unity, host, client,
                () => "zone self-kill at Confirmed; stages=" + unity.Stages() + "; claim=" + ClaimPhaseAsync().GetAwaiter().GetResult() + "; completions=" + CompletionCountAsync().GetAwaiter().GetResult() + "; paths=" + handler.Paths() + "; gateway=" + RecoverySnapshots() + "; ingress=" + Ingress(), allowExit: true);
            string zoneStages = unity.Stages();
            Assert.Contains("kill:Confirmed", zoneStages);
            Assert.Contains("phase:LifecycleRecorded", zoneStages);
            Assert.Contains("phase:Confirmed", zoneStages);
            Assert.DoesNotContain("released", zoneStages);
            // Recovered event replay: the resumed Draining held on the unacknowledged saved event, offered its
            // frozen bytes, the Gateway leased and submitted them to the real database (the kill is recorded
            // once, Ok) and the Zone acknowledged its outbox from the recorded outcome and sealed at that sequence.
            Assert.Contains("trace:recovered-hold-unacknowledged", zoneStages);
            Assert.Contains("RecoveredEventOffer=Accepted", Ingress());
            Assert.Contains("/api/progress/lifecycle-recovery/recovered-events/lease", firstGatewayPaths);
            Assert.Contains("/api/progress/lifecycle-recovery/recovered-events/submit", firstGatewayPaths);
            // Every saved event was read and acknowledged in sequence order, once each, and Progress recorded each
            // exactly once: the real enemies as Ok kills, the largest admissible unknown enemy as the recorded
            // UnknownEnemy rejection.
            string[] zoneLines = zoneStages.Split(" | ");
            for (int i = 1; i <= savedEnemies.Length; i++) Assert.Contains("trace:recovered-event-read " + i, zoneLines);
            Assert.Equal(savedEnemies.Length, zoneLines.Count(l => l == "trace:recovered-event-TerminalAcknowledged"));
            Assert.Equal((long)savedEnemies.Length, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=@u;"));
            Assert.Equal(string.Join(",", Enumerable.Range(1, savedEnemies.Length)),
                await ScalarAsync<string>("SELECT string_agg(event_sequence::text, ',' ORDER BY event_sequence) FROM trade_proof.reward_event_result WHERE user_id=@u;"));
            Assert.Equal(string.Join(",", savedEnemies.Select(e => e == LargestUnknownEnemyId ? "UnknownEnemy" : "Ok")),
                await ScalarAsync<string>("SELECT string_agg(outcome, ',' ORDER BY event_sequence) FROM trade_proof.reward_event_result WHERE user_id=@u;"));
            Assert.Equal(1, await ScalarAsync<int>("SELECT COALESCE((SELECT kill_count FROM trade_proof.enemy_kill_count WHERE user_id=@u AND enemy_id='" + RecoveredEnemyId + "'),0);"));
            Assert.Equal(gatherRecorded ? 0 : 1, await ScalarAsync<int>("SELECT COALESCE((SELECT kill_count FROM trade_proof.enemy_kill_count WHERE user_id=@u AND enemy_id='" + SecondEnemyId + "'),0);"));
            Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.enemy_kill_count WHERE user_id=@u AND enemy_id='" + LargestUnknownEnemyId + "';"));
            foreach (string phase in new[] { "DrainReady", "LifecycleIntent", "LifecycleRecorded", "RetirementAccepted", "ReceiptReady" })
                Assert.Contains("sever:" + phase, zoneStages);
            Assert.Contains("ClaimRecoveryOffer=Accepted", Ingress());
            Assert.Contains("/api/progress/lifecycle-recovery/claims/takeover", handler.Paths());
            // The Gateway holds the Confirmed checkpoint and completes the claim without the Zone.
            SetStage("gateway-completes-without-zone");
            await PumpUntilAsync(() => CompletionCountAsync().GetAwaiter().GetResult() == 1L && ClaimPhaseAsync().GetAwaiter().GetResult() == "none", unity, host, client,
                () => "gateway completion without the zone; claim=" + ClaimPhaseAsync().GetAwaiter().GetResult() + "; completions=" + CompletionCountAsync().GetAwaiter().GetResult() + "; paths=" + handler.Paths() + "; gateway=" + RecoverySnapshots(), allowExit: true);
            await unity.KillAsync();
            Assert.Contains("/api/progress/lifecycle-recovery/claims/complete", handler.Paths());
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_lifecycle_recovery_completion WHERE user_id=@u AND outcome='Completed';"));
            Assert.Equal("Closed", await PlacementStateAsync());
            Assert.Equal(1, Directory.GetFiles(storage, "*.lifecycle").Length);

            // Run 4 (terminal cleanup takeover): the restarted Zone discovers the Confirmed sidecar whose claim is
            // gone and offers it; the database reports the recovery already completed, the completion query matches
            // the exact offered record and the Gateway answers the offer with the completion notice instead of a
            // claim. The Zone releases the sidecar, the journal and its lock without ever holding a claim.
            SetStage("unity-4-terminal-cleanup");
            lock (ingress) ingress.Clear();
            handler.ResetPaths();
            unity = await StartUnityAsync("recover", string.Empty, 4);
            await PumpUntilAsync(() => File.Exists(unity.Ready), unity, host, client, () => "unity 4 ready");
            await PumpUntilAsync(() => File.Exists(unity.Results) || unity.HasExited, unity, host, client,
                () => "terminal cleanup; stages=" + unity.Stages() + "; completions=" + CompletionCountAsync().GetAwaiter().GetResult() + "; paths=" + handler.Paths() + "; gateway=" + RecoverySnapshots() + "; ingress=" + Ingress(), allowExit: true);
            if (!unity.HasExited) await unity.Cleanup.WaitForNormalExitAsync(UnityGracefulExitTimeout);
            Assert.True(File.Exists(unity.Results), "Unity did not write its selected-test result XML; stages=" + unity.Stages());
            Assert.True(string.Equals((string?)XDocument.Load(unity.Results).Descendants("test-case").Single().Attribute("result"), "Passed", StringComparison.Ordinal),
                "Unity run 4 failed; stages=" + unity.Stages() + "; gateway=" + RecoverySnapshots() + "; ingress=" + Ingress() + "; paths=" + handler.Paths());
            AssertUnityXml(XDocument.Load(unity.Results));
            SetStage("verify");
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_lifecycle_recovery_completion WHERE user_id=@u AND outcome='Completed';"));
            Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;"));
            Assert.Equal("Closed", await PlacementStateAsync());
            Assert.Empty(Directory.GetFiles(storage));
            zoneStages = unity.Stages();
            Assert.Contains("phase:Confirmed", zoneStages);
            Assert.Contains("released", zoneStages);
            Assert.DoesNotContain("kill:", zoneStages);
            string ingressLog = Ingress();
            Assert.Contains("RecoveryOffer=Accepted", ingressLog);
            Assert.DoesNotContain("ClaimRecoveryOffer=", ingressLog);
            Assert.DoesNotContain("CreateClaimAck", ingressLog);
            string paths = handler.Paths();
            Assert.Contains("/api/progress/lifecycle-recovery/claims/current-consumer", paths);
            Assert.Contains("/api/progress/lifecycle-recovery/completions/query", paths);
            Assert.DoesNotContain("/api/progress/lifecycle-recovery/claims/complete", paths);
            Assert.DoesNotContain("/api/progress/lifecycle-recovery/claims/checkpoint", paths);
            Assert.DoesNotContain("/api/progress/lifecycle-recovery/claims/takeover", paths);
            Assert.Contains("CompletionObserved", RecoverySnapshots());
            await unity.KillAsync();
            unity = null;
        }
        catch (Exception exception) { bodyFailure = ExceptionDispatchInfo.Capture(exception); }
        finally
        {
            Exception? cleanupFailure = null;
            if (unity is not null) { try { await unity.KillAsync(); } catch (Exception exception) { cleanupFailure = exception; } }
            try { host?.Dispose(); } catch (Exception exception) { cleanupFailure ??= exception; }
            handler?.Dispose();
            Production.GateWayServer.LifecycleRecoveryIngressObserverForTests = null;
            Production.GatewayLifecycleRecoveryBootstrapCoordinator.DiagnosticForTests = null;
            Production.GateWayServer.RemoteCommandQueueObserverForTests = null;
            Production.GatewayLifecycleRecoveryVerifiedAuthorityFactory.DiagnosticForTests = null;
            if (bodyFailure is null && cleanupFailure is null) { TryDeleteDirectory(storage); }
            NativeGuildPairCleanup.Rethrow(bodyFailure, cleanupFailure);
        }
    }

    private async Task PumpUntilAsync(Func<bool> complete, UnityRun unity, Production.GatewayRunHandle host, AdmissionClient client, Func<string> context, bool allowExit = false, TimeSpan? limit = null)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!complete() && unity.Deadline.Remaining > UnityGracefulExitTimeout + UnityForcedExitTimeout && (limit is null || elapsed.Elapsed < limit.Value))
        {
            if (!allowExit && unity.HasExited)
                throw new InvalidOperationException("The owned Unity process exited before the required boundary (exit=" + unity.ExitCode + "; " + context() + ").");
            host.Tick(); client.Poll();
            await Task.Delay(2);
        }
        Assert.True(complete(), "The native lifecycle recovery acceptance did not reach its boundary before the deadline (" + context() + ").");
    }

    /// <summary>The executable Gateway's lifecycle recovery entries, read through the same static the host composes.</summary>
    private static string RecoverySnapshots()
    {
        try
        {
            FieldInfo field = typeof(Production.GateWayServer).GetField("_lifecycleRecovery", BindingFlags.Static | BindingFlags.NonPublic)!;
            if (field.GetValue(null) is not Production.GatewayLifecycleRecoveryBootstrapCoordinator recovery) return "none";
            return string.Join(";", recovery.Snapshots.Select(s => $"{s.AttemptId[^4..]}:{s.Phase}:rev={s.OwnerBindingRevision}:claim={s.HasClaim}:completion={s.HasCompletion}"));
        }
        catch (Exception exception) { return exception.GetType().Name; }
    }

    private static void AssertUnityXml(XDocument xml)
    {
        XElement test = Assert.Single(xml.Descendants("test-case").ToArray());
        Assert.Equal(UnityFilter, (string?)test.Attribute("fullname"));
        Assert.Equal("Passed", (string?)test.Attribute("result"));
    }

    private async Task<string> PlacementStateAsync() => await ScalarAsync<string>("SELECT COALESCE((SELECT string_agg(state, ',' ORDER BY state) FROM trade_proof.player_zone_placement WHERE user_id=@u),'none');");
    private async Task<string> ClaimPhaseAsync() => await ScalarAsync<string>("SELECT COALESCE((SELECT main_phase FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u),'none');");
    private async Task<long> CompletionCountAsync() => await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_lifecycle_recovery_completion WHERE user_id=@u;");
    private async Task<T> ScalarAsync<T>(string sql)
    { await using var c = new NpgsqlConnection(_postgres.GetConnectionString()); await c.OpenAsync(); await using var q = new NpgsqlCommand(sql, c); q.Parameters.AddWithValue("u", UserId); return (T)(await q.ExecuteScalarAsync())!; }
    private async Task WaitForHealthAsync()
    {
        using var c = new HttpClient { BaseAddress = _origin, Timeout = TimeSpan.FromMilliseconds(250) };
        c.DefaultRequestHeaders.Add("X-Progress-Secret", _secret);
        for (int i = 0; i < 200; i++)
        {
            if (_progress!.HasExited) throw new InvalidOperationException("Progress child exited.");
            try { if ((await c.GetAsync("health")).IsSuccessStatusCode) return; } catch (HttpRequestException) { } catch (TaskCanceledException) { }
            await Task.Delay(50);
        }
        throw new TimeoutException("Progress child did not become healthy.");
    }
    private static async Task SeedCanonicalReadyAsync(string connection)
    {
        await using var c = new NpgsqlConnection(connection); await c.OpenAsync(); await using var t = await c.BeginTransactionAsync();
        await using (var q = new NpgsqlCommand(ProgressCanonicalSchema.V6.FullSql + ProgressCutoverSchema.Sql, c, t)) await q.ExecuteNonQueryAsync();
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await using (var q = new NpgsqlCommand($"INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,6,'{ProgressCanonicalSchema.V6.ExpectedFingerprint}',16); INSERT INTO trade_proof.service_state(id,generation) VALUES(1,0); UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256='{hash}' WHERE id=1; INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,'33333333-3333-3333-3333-333333333333','Completed','{hash}','{hash}','{hash}');", c, t)) await q.ExecuteNonQueryAsync();
        await t.CommitAsync();
    }
    private static string ProgressServerDll() => Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == "ProgressServerDll").Value!;
    private static void SeedZoneAuthority(IDatabase database, string prefix, string managerId, int port, long generation, TimeSpan validity)
    {
        database.HashSet(prefix + ":{zone-registry}:zones", managerId, System.Text.Json.JsonSerializer.Serialize(new
        { id = managerId, z = RoutingZoneId, g = generation, n = ZoneName, ip = "127.0.0.1", p = port, e = DateTimeOffset.UtcNow.Add(validity).ToUnixTimeMilliseconds() }));
        database.StreamAdd(prefix + $":{{zone-registry}}:ghost-topology:{RoutingZoneId}:bus", "data", "fixture");
    }
    private static int ReservePort() { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
    private static int ReserveUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
    private static void TryDeleteDirectory(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(Path.GetFullPath(NativeTempRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(full).StartsWith("seamless-native-recovery-", StringComparison.Ordinal) && Directory.Exists(full)) Directory.Delete(full, true);
        }
        catch { }
    }

    private sealed class UnityRun(int index, OwnedUnityEditorProcessAdapter owner, NativeGuildPairDeadline deadline, NativeGuildPairCleanup cleanup,
        string ready, string finish, string stages, string results, string log)
    {
        internal int Index => index;
        internal NativeGuildPairDeadline Deadline => deadline;
        internal NativeGuildPairCleanup Cleanup => cleanup;
        internal string Ready => ready;
        internal string Finish => finish;
        internal string Results => results;
        internal string Log => log;
        internal bool HasExited => owner.HasExited;
        internal int ExitCode => owner.ExitCode;
        internal string Stages() { try { return File.Exists(stages) ? File.ReadAllText(stages).Replace("\n", " | ") : string.Empty; } catch { return string.Empty; } }
        internal string? Stage(string prefixText)
        {
            try
            {
                if (!File.Exists(stages)) return null;
                foreach (string line in File.ReadAllLines(stages)) if (line.StartsWith(prefixText, StringComparison.Ordinal)) return line;
            }
            catch { }
            return null;
        }
        internal async Task KillAsync()
        {
            Exception? failure = await cleanup.CleanupAsync();
            if (failure is not null) throw failure;
        }
    }

    /// <summary>Lists the one Unity Zone for admission and for the lifecycle recovery topology.</summary>
    private sealed class AcceptanceZoneManager(string managerId, int routingZoneId, long generation, string zoneName, int port) : Production.IZoneManagerGatewayClient
    {
        internal long Generation { get; set; } = generation;
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply> GetZoneAsync(gatewayapp::GatewayServer.ZoneManager.V1.GetZoneRequest request, Metadata headers, DateTime deadline) =>
            Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply { Found = true, Zone = new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = zoneName, Ip = "127.0.0.1", Port = port } });
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyRequest request, DateTime deadline)
        {
            var reply = new gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply();
            reply.Zones.Add(new gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyEntry
            {
                ManagerZoneId = managerId, RuntimeZoneId = routingZoneId, Generation = Generation, ZoneName = zoneName,
                Ip = "127.0.0.1", Port = port, ExpiresUnixTimeMs = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),
            });
            return Task.FromResult(reply);
        }
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply> ReleaseZoneAsync(gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneRequest request, Metadata headers) =>
            Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply());
    }

    private sealed class AdmissionClient : IDisposable
    {
        private readonly EventBasedNetListener _listener = new();
        private readonly NetPacketProcessor _processor = new();
        private readonly NetManager _manager;
        private readonly string _userId, _authSecret, _connectionKey;
        private NetPeer? _peer;
        private static readonly byte[] ZoneBindingHeader = PacketHeader<gatewayapp::NetworkPackets.Zone.ZoneTransferredPacket>.Value;
        internal string AuthSessionId { get; } = Guid.NewGuid().ToString("D");
        internal bool Connected => _peer?.ConnectionState == ConnectionState.Connected;
        internal AdmissionClient(string userId, string authSecret, string connectionKey)
        {
            _userId = userId; _authSecret = authSecret; _connectionKey = connectionKey;
            _manager = new NetManager(_listener) { AutoRecycle = true, ChannelsCount = 3 };
            _listener.PeerConnectedEvent += peer => _peer = peer;
            _processor.SubscribeReusable<gatewayapp::NetworkPackets.Zone.ZoneTransferredPacket, NetPeer>(AcknowledgeZoneBinding);
            _listener.NetworkReceiveEvent += (peer, reader, _, _) =>
            {
                try
                {
                    if (reader.AvailableBytes >= ZoneBindingHeader.Length &&
                        reader.RawData.AsSpan(reader.Position, ZoneBindingHeader.Length).SequenceEqual(ZoneBindingHeader))
                        _processor.ReadAllPackets(reader, peer);
                }
                finally { reader.Recycle(); }
            };
        }
        internal bool Start() => _manager.Start();
        internal void Connect(int port) => _manager.Connect("127.0.0.1", port, _connectionKey);
        internal void Poll() => _manager.PollEvents();
        internal void SendHello()
        {
            var writer = new NetDataWriter();
            _processor.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = _userId, InitialZoneId = -1, AuthToken = AuthTokenCodec.IssueV3(_userId, _userId, Guid.Parse(AuthSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), _authSecret) });
            Assert.IsType<NetPeer>(_peer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }
        internal void SendGather(long commandEpoch, long sequence, long revision)
        {
            var writer = new NetDataWriter();
            _processor.Write(writer, new gatewayapp::GatherRequestPacket { GatherNodeId = "forest-tree", ProtocolVersion = 2,
                CommandEpoch = commandEpoch, Sequence = sequence, ExpectedProgressRevision = revision });
            Assert.IsType<NetPeer>(_peer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }
        private void AcknowledgeZoneBinding(gatewayapp::NetworkPackets.Zone.ZoneTransferredPacket binding, NetPeer peer)
        {
            var writer = new NetDataWriter();
            _processor.Write(writer, new gatewayapp::NetworkPackets.Zone.ZoneBindingAcknowledgedPacket
            {
                ZoneId = binding.ZoneId, BootLifecycleId = binding.BootLifecycleId, BindingNonce = binding.BindingNonce,
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }
        private static class PacketHeader<T> where T : class, new()
        {
            internal static readonly byte[] Value = Create();
            private static byte[] Create()
            {
                var writer = new NetDataWriter();
                new NetPacketProcessor().Write(writer, new T());
                return writer.CopyData()[..sizeof(ulong)];
            }
        }
        public void Dispose() => _manager.Stop();
    }

    /// <summary>
    /// Forwards every Gateway HTTP call to the real Progress or ZoneManager and records lifecycle recovery paths.
    /// When asked, it holds the recorded advance-close response so the Gateway can be killed between the database
    /// result and its acknowledgement.
    /// </summary>
    private sealed class RecoveryProgressHandler(Uri progressOrigin, Uri managerOrigin) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _forward = new(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true);
        private readonly object _gate = new();
        private readonly List<string> _paths = [], _allPaths = [];
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _held, _droppedGather, _droppedEvents, _refusedGather;
        internal bool HoldAdvanceClose { get; set; }
        internal bool AdvanceCloseHeld => Volatile.Read(ref _held) == 1;
        /// <summary>Forward `/api/progress/normal/command`, then drop its response: Progress recorded the Gather, the Gateway never learns it.</summary>
        internal bool DropGatherResponses { get; set; }
        internal int DroppedGatherResponses => Volatile.Read(ref _droppedGather);
        /// <summary>Refuse `/api/progress/normal/command` without forwarding: Progress never records the Gather, the permit stays Granted.</summary>
        internal bool RefuseGatherCommands { get; set; }
        internal int RefusedGatherCommands => Volatile.Read(ref _refusedGather);
        /// <summary>Refuse the ordinary `/api/progress/events` call without forwarding: the Zone's saved event is never acknowledged.</summary>
        internal bool DropEvents { get; set; }
        internal int DroppedEvents => Volatile.Read(ref _droppedEvents);
        internal string Paths() { lock (_gate) return string.Join(",", _paths.Distinct()); }
        internal string AllPaths() { lock (_gate) return string.Join(",", _allPaths.Distinct()); }
        internal void ResetPaths() { lock (_gate) _paths.Clear(); }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is null || !(progressOrigin.IsBaseOf(request.RequestUri) || managerOrigin.IsBaseOf(request.RequestUri)))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            string path = request.RequestUri.AbsolutePath;
            if (path.Contains("lifecycle-recovery", StringComparison.Ordinal)) lock (_gate) _paths.Add(path);
            lock (_gate) _allPaths.Add(path);
            if (RefuseGatherCommands && path == "/api/progress/normal/command")
            {
                Interlocked.Increment(ref _refusedGather);
                throw new HttpRequestException("Gather command intentionally unavailable before Progress");
            }
            if (DropEvents && path == "/api/progress/events")
            {
                Interlocked.Increment(ref _droppedEvents);
                throw new HttpRequestException("ordinary saved-event submission intentionally unavailable");
            }
            HttpResponseMessage response = await _forward.SendAsync(request, cancellationToken);
            if (DropGatherResponses && path == "/api/progress/normal/command")
            {
                Interlocked.Increment(ref _droppedGather);
                response.Dispose();
                throw new HttpRequestException("recorded Gather response intentionally unavailable");
            }
            if (HoldAdvanceClose && path == "/api/progress/lifecycle-recovery/lifecycle/advance-close" && Interlocked.CompareExchange(ref _held, 1, 0) == 0)
            {
                // Progress recorded the Close; the acknowledgement never leaves this Gateway.
                await _release.Task.WaitAsync(cancellationToken);
            }
            return response;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { _release.TrySetCanceled(); _forward.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
