extern alias gatewayapp;

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Backend.Shared;
using GatewayServer;
using Grpc.Core;
using LiteNetLib;
using LiteNetLib.Utils;
using Production = gatewayapp::GatewayServer;
using Seamless.Progression;
using StackExchange.Redis;

namespace GatewayServer.Tests;

/// <summary>Opt-in only: this starts one real Unity EditMode zone against the executable Gateway.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NativeGatewayZoneEventPairFactAttribute : FactAttribute
{
    public NativeGatewayZoneEventPairFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SEAMLESS_NATIVE_ZONE_EVENT_PAIR_RUN"), "1", StringComparison.Ordinal))
            Skip = "Set SEAMLESS_NATIVE_ZONE_EVENT_PAIR_RUN=1 and select this native Unity pair test.";
        else if (!DockerAvailability.IsAvailable)
            Skip = "Native Unity pair test requires an available Docker daemon.";
    }
}

/// <summary>
/// The Gateway keeps its production outbound Zone connection. Unity owns the real Connector, registrar,
/// admission coordinator, lifecycle registry, sender and transport adapter in a separate process.
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class NativeUnityGatewayZoneEventPairTests(RedisContainerFixture redis)
{
    private const string ManagerId = "00000000-0000-0000-0000-000000000811";
    private const string ZoneName = "NativeEventZone";
    private const int RoutingZoneId = 71;
    private const string ServerSecret = "native-zone-event-server-secret";
    private const string ValidatorSecret = "native-zone-event-validator-secret";
    private const string UnityVariable = "SEAMLESS_NATIVE_ZONE_EVENT_UNITY_EDITOR";
    private const string UnityProjectVariable = "SEAMLESS_NATIVE_ZONE_EVENT_UNITY_PROJECT";
    private const string UnityReadyVariable = "SEAMLESS_NATIVE_EVENT_READY_PATH";
    private const string UnityFinishVariable = "SEAMLESS_NATIVE_EVENT_FINISH_PATH";
    private const string UnityFilter = "NativeGatewayZoneEventPairTests.ProductionGateway_ReconnectsAndDrainsTwoFrozenEvents";
    private const string NativeTempRoot = @"C:\Temp";
    private static readonly TimeSpan NativeTotalTimeout = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan UnityGracefulExitTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan UnityForcedExitTimeout = TimeSpan.FromSeconds(2);

    [NativeGatewayZoneEventPairFact]
    public async Task ProductionGateway_AndNativeUnity_ReconnectCommitAndDrainEventsInOrder()
    {
        Stopwatch total = Stopwatch.StartNew();
        const string stageBootstrap = "bootstrap";
        string stage = stageBootstrap;
        string unityEditor = Environment.GetEnvironmentVariable(UnityVariable) ?? string.Empty;
        string unityProject = Environment.GetEnvironmentVariable(UnityProjectVariable) ?? string.Empty;
        Assert.True(File.Exists(unityEditor), "The explicit native Unity editor path is unavailable.");
        Assert.True(Directory.Exists(unityProject), "The explicit native Unity project path is unavailable.");

        string suffix = Guid.NewGuid().ToString("N");
        string authSecret = "native-event-auth-" + suffix;
        string connectionKey = "native-event-key-" + suffix;
        string prefix = "native-event-pair-" + suffix;
        string storage = Path.Combine(NativeTempRoot, "seamless-native-event-" + suffix);
        string results = Path.Combine(NativeTempRoot, "seamless-native-event-" + suffix + ".xml");
        string log = Path.Combine(NativeTempRoot, "seamless-native-event-" + suffix + ".log");
        string stageFile = Path.Combine(NativeTempRoot, "seamless-native-event-stage-" + suffix + ".txt");
        string readyFile = Path.Combine(NativeTempRoot, "seamless-native-event-ready-" + suffix + ".txt");
        string finishFile = Path.Combine(NativeTempRoot, "seamless-native-event-finish-" + suffix + ".txt");
        int zonePort = ReserveUdpPort();
        void SetStage(string value) { stage = value; File.WriteAllText(stageFile, value, new UTF8Encoding(false)); }

        Production.GatewayRunHandle? host = null;
        NativeLeaseHttpHost? leases = null;
        NativeEventHttpHandler? http = null;
        using var first = new AdmissionClient("native-event-a", authSecret, connectionKey);
        using var second = new AdmissionClient("native-event-b", authSecret, connectionKey);
        var zones = new OrderedZoneManager(zonePort, zonePort);
        var processProbe = new WindowsProcessProbe();
        NativeGuildPairCleanup cleanup = new(new StopwatchMonotonicClock(), () => host?.Dispose(), () => { }, processProbe);
        OwnedUnityEditorProcessAdapter? unityOwner = null;
        ExceptionDispatchInfo? bodyFailure = null;
        bool resultsWritten = false;
        try
        {
            Directory.CreateDirectory(NativeTempRoot);
            SetStage("storage");
            Directory.CreateDirectory(storage);
            SetStage("lease-host");
            leases = await NativeLeaseHttpHost.StartAsync();
            http = new NativeEventHttpHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
            SetStage("redis-topology");
            using ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(redis.ConnectionString);
            SeedGhostZoneAuthority(topology.GetDatabase(), prefix, zonePort);
            Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development",
                "AUTH_TOKEN_SECRET" => authSecret,
                "GATEWAY_SERVER_SECRET" => ServerSecret,
                "GATEWAY_CONNECTION_KEY" => connectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote",
                "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET" => "native-zone-event-progress-secret",
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => ValidatorSecret, "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis",
                "GATEWAY_REDIS_CONNECTION_STRING" => redis.ConnectionString,
                "GATEWAY_REDIS_PREFIX" => prefix,
                _ => null,
            });
            SetStage("gateway-start");
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "native-zone-event-gateway" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, redis.ConnectionString, prefix), DateTime.UtcNow,
                leases.Origin, Production.GatewayProgressStartupPath.Remote, 0, 0, 2, http,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2, zones,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

            var start = new ProcessStartInfo(unityEditor) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = unityProject };
            start.ArgumentList.Add("-batchmode"); start.ArgumentList.Add("-nographics");
            start.ArgumentList.Add("-projectPath"); start.ArgumentList.Add(unityProject);
            start.ArgumentList.Add("-zonePort"); start.ArgumentList.Add(zonePort.ToString(System.Globalization.CultureInfo.InvariantCulture));
            start.ArgumentList.Add("-metricsDisabled");
            start.ArgumentList.Add("-runTests"); start.ArgumentList.Add("-testPlatform"); start.ArgumentList.Add("EditMode");
            start.ArgumentList.Add("-testFilter"); start.ArgumentList.Add(UnityFilter);
            start.ArgumentList.Add("-testResults"); start.ArgumentList.Add(results);
            start.ArgumentList.Add("-logFile"); start.ArgumentList.Add(log);
            start.Environment["GATEWAY_CONNECTION_KEY"] = connectionKey;
            start.Environment["SEAMLESS_NATIVE_ZONE_EVENT_PAIR_RUN"] = "1";
            start.Environment["SEAMLESS_NATIVE_EVENT_ZONE_PORT"] = zonePort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["SEAMLESS_NATIVE_EVENT_LEASE_ADDRESS"] = leases.Origin.AbsoluteUri;
            start.Environment["SEAMLESS_NATIVE_EVENT_STORAGE_ROOT"] = storage;
            start.Environment[UnityReadyVariable] = readyFile;
            start.Environment[UnityFinishVariable] = finishFile;
            start.Environment["ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL"] = "native-event-active-credential";
            start.Environment["ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL"] = "native-event-recovery-credential";
            start.Environment["ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS"] = "2";
            start.Environment["ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS"] = "4";
            SetStage("unity-start");
            TimeSpan remaining = NativeTotalTimeout - total.Elapsed;
            Assert.True(remaining > UnityGracefulExitTimeout + UnityForcedExitTimeout, "Native setup exhausted the shared twelve-minute deadline before Unity could start.");
            IReadOnlyList<NativeProcessIdentity> editorBaseline = OwnedUnityEditorProcessAdapter.Snapshot(unityEditor);
            (unityOwner, NativeGuildPairDeadline deadline) = await NativeUnityProcessAttachment.StartAndAttachAsync(
                start, unityEditor, editorBaseline, cleanup, remaining);
            await unityOwner.ResolveAsync(deadline.Cap(TimeSpan.FromSeconds(8)));
            Assert.True(first.Start()); Assert.True(second.Start());
            SetStage("unity-ready");
            await PumpUntilAsync(() => File.Exists(readyFile), deadline, unityOwner, host, results, null, first, second);
            first.Connect(host.ClientPort);
            SetStage("first-client-connect");
            await PumpUntilAsync(() => first.Connected, deadline, unityOwner, host, results, null, first, second);
            first.SendHello();
            SetStage("first-normal-session");
            await PumpUntilAsync(() => http.NormalSessionRequests == 1, deadline, unityOwner, host, results, null, first, second);
            SetStage("first-zone-selection");
            await PumpUntilAsync(() => zones.QueryCount == 1, deadline, unityOwner, host, results, null, first, second);
            SetStage("first-commit");
            await PumpUntilAsync(() => host.PendingZoneAdmissionCommitCount == 1, deadline, unityOwner, host, results, null, first, second);
            SetStage("old-outbound-disconnect");
            await PumpUntilAsync(() => !host.IsCurrentZoneManagerRegistered(ManagerId), deadline, unityOwner, host, results, null, first, second);
            second.Connect(host.ClientPort);
            SetStage("second-client-connect");
            await PumpUntilAsync(() => second.Connected, deadline, unityOwner, host, results, null, first, second);
            second.SendHello();
            SetStage("replacement-receipt-and-events");
            await PumpUntilAsync(() => host.IsCurrentZoneManagerRegistered(ManagerId) && host.PendingZoneAdmissionCommitCount == 0 && http.ProgressRequests.Count == 2 && host.PendingZoneEventCompletionPermitCount == 0, deadline, unityOwner, host, results,
                () => NativeFailureContext(host, http), first, second);
            File.WriteAllText(finishFile, "complete", new UTF8Encoding(false));
            SetStage("unity-complete");
            if (File.Exists(results)) resultsWritten = true;
            while (!resultsWritten && !unityOwner.HasExited && deadline.Remaining > UnityGracefulExitTimeout + UnityForcedExitTimeout)
            {
                host.Tick(); first.Poll(); second.Poll();
                if (File.Exists(results)) resultsWritten = true;
                await Task.Delay(2);
            }
            if (resultsWritten && !unityOwner.HasExited) await cleanup.WaitForNormalExitAsync(UnityGracefulExitTimeout);

            Assert.True(resultsWritten || File.Exists(results), "Unity did not write its selected-test result XML.");
            XDocument xml = XDocument.Load(results);
            AssertUnityXml(xml);
            Assert.Equal(2, zones.QueryCount);
            Assert.Equal(2, http.ValidatorRequests.Count);
            Assert.Equal(2, http.ProgressRequests.Count);
            Assert.Equal(2, http.GuildSnapshotReads);
            // Two admissions and two event-authorized refreshes require four reads; background polling may add exact-tuple revision-zero reads.
            Assert.True(http.InvalidationReads.Count >= 4, "the two admission polls and two event refresh polls must all occur; later background polls are permitted.");
            Assert.Equal(2, http.QueryRequests.Count);
            Assert.Equal(2, http.InvalidationAcks.Count);
            Assert.All(http.InvalidationReads, request => Assert.True(http.IsCurrent(request) && request.AckThroughRevision == 0, "every invalidation read must use its user's exact current consumer tuple with revision zero."));
            Assert.All(http.QueryRequests, request => Assert.True(request.UserId == "native-event-a" && http.IsCurrent(request) && request.QueryKind == "Player", "every event-authorized query must use the first normal session's exact current consumer tuple."));
            Assert.All(http.InvalidationAcks, request => Assert.True(request.UserId == "native-event-a" && http.IsCurrent(request) && request.AckThroughRevision == 3, "every event-authorized ack must use the first normal session's exact current consumer tuple and the event response revision."));
            Assert.Equal(0, host.PendingZoneAdmissionCommitCount);
            Assert.Equal(0, host.PendingZoneEventCompletionPermitCount);
            Assert.Empty(http.UnexpectedPaths);
            Assert.Equal(0, http.RejectedEvents);
            Assert.Equal(2, http.RecordedEvents);
            Assert.Equal(2, http.ProgressRequests.Select(ReadEventSequence).Distinct().Count());
            Assert.True(ReadEventSequence(http.ProgressRequests[0]) < ReadEventSequence(http.ProgressRequests[1]), "the second journal item is posted only after the first terminal acknowledgement drains.");
            Assert.All(http.ValidatorRequests, value => Assert.Equal(ValidatorSecret, value.Credential));
            AssertAllEventProofs(http.ValidatorRequests, http.ProgressRequests);
        }
        catch (Exception exception)
        {
            bodyFailure = ExceptionDispatchInfo.Capture(new InvalidOperationException("Native zone-event pair failed at " + stage + NativeFailureContext(host, http) + ".", exception));
        }
        var cleanupFailures = new List<Exception>();
        Exception? processCleanup = await cleanup.CleanupAsync();
        if (processCleanup is not null) cleanupFailures.Add(processCleanup);
        try { http?.Dispose(); }
        catch (Exception exception) { cleanupFailures.Add(exception); }
        try { if (leases is not null) await leases.DisposeAsync(); }
        catch (Exception exception) { cleanupFailures.Add(exception); }
        Exception? cleanupFailure = cleanupFailures.Count switch { 0 => null, 1 => cleanupFailures[0], _ => new AggregateException(cleanupFailures) };
        NativeGuildPairCleanup.Rethrow(bodyFailure, cleanupFailure);
        TryDelete(log);
        TryDeleteDirectory(storage);
        TryDelete(stageFile);
        TryDelete(readyFile);
        TryDelete(finishFile);
    }

    private static async Task PumpUntilAsync(Func<bool> complete, NativeGuildPairDeadline deadline, INativeGuildPairProcess unity, Production.GatewayRunHandle host, string results, Func<string>? failureContext, params AdmissionClient[] clients)
    {
        while (!complete() && deadline.Remaining > UnityGracefulExitTimeout + UnityForcedExitTimeout)
        {
            if (unity.HasExited)
                throw new InvalidOperationException("The owned Unity process exited before the required native pair boundary (exit=" + unity.ExitCode + ").");
            ThrowIfUnityResultFailed(results, failureContext);
            host.Tick(); foreach (AdmissionClient client in clients) client.Poll();
            await Task.Delay(2);
        }
        ThrowIfUnityResultFailed(results, failureContext);
        Assert.True(complete(), "The native Gateway/Unity pair did not reach its required causal boundary before the shared deadline.");
    }

    private static void ThrowIfUnityResultFailed(string results, Func<string>? failureContext)
    {
        if (!File.Exists(results)) return;
        try
        {
            XDocument xml = XDocument.Load(results);
            XElement[] tests = xml.Descendants("test-case").ToArray();
            if (tests.Length == 1 && string.Equals((string?)tests[0].Attribute("fullname"), UnityFilter, StringComparison.Ordinal) &&
                !string.Equals((string?)tests[0].Attribute("result"), "Passed", StringComparison.Ordinal))
                throw new InvalidOperationException("The selected Unity native test completed unsuccessfully before the required Gateway boundary" + (failureContext is null ? "." : " (" + failureContext() + ")."));
        }
        catch (XmlException) { }
    }

    private static void AssertUnityXml(XDocument xml)
    {
        XElement[] tests = xml.Descendants("test-case").ToArray();
        XElement test = Assert.Single(tests);
        Assert.Equal(UnityFilter, (string?)test.Attribute("fullname"));
        Assert.Equal("Passed", (string?)test.Attribute("result"));
        Assert.DoesNotContain(xml.Descendants(), value => string.Equals((string?)value.Attribute("result"), "Failed", StringComparison.OrdinalIgnoreCase) || string.Equals((string?)value.Attribute("label"), "Error", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(xml.Descendants("test-case"), value => string.Equals((string?)value.Attribute("result"), "Skipped", StringComparison.OrdinalIgnoreCase) || string.Equals((string?)value.Attribute("result"), "Ignored", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(xml.Descendants("test-case"), value => string.Equals((string?)value.Attribute("result"), "Failed", StringComparison.OrdinalIgnoreCase) || string.Equals((string?)value.Attribute("label"), "Error", StringComparison.OrdinalIgnoreCase));
    }

    private static long ReadEventSequence(string body) { using JsonDocument json = JsonDocument.Parse(body); return json.RootElement.GetProperty("EventSequence").GetInt64(); }
    private static string ProgressSequences(NativeEventHttpHandler handler)
    {
        try { return string.Join(",", handler.ProgressRequests.Select(ReadEventSequence)); }
        catch (Exception exception) { return "unavailable-" + exception.GetType().Name; }
    }
    private static string NativeFailureContext(Production.GatewayRunHandle? host, NativeEventHttpHandler? handler)
    {
        if (host is null || handler is null) return ";nativeContext=unavailable";
        try
        {
            return ";currentRegistration=" + host.IsCurrentZoneManagerRegistered(ManagerId) +
                ";pendingCommit=" + host.PendingZoneAdmissionCommitCount +
                ";posts=" + handler.ProgressRequests.Count +
                ";postSequences=" + ProgressSequences(handler) +
                ";pendingPermit=" + host.PendingZoneEventCompletionPermitCount +
                ";reads=" + handler.InvalidationReads.Count +
                ";queries=" + handler.QueryRequests.Count +
                ";acks=" + handler.InvalidationAcks.Count;
        }
        catch (Exception exception) { return ";nativeContext=" + exception.GetType().Name; }
    }
    private static void AssertAllEventProofs(IReadOnlyList<ValidatorRequest> validator, IReadOnlyList<string> progress)
    {
        var expected = new HashSet<(string Placement, string User, long Sequence, string EventId)>();
        string? placement = null;
        foreach (string body in progress)
        {
            using JsonDocument json = JsonDocument.Parse(body);
            JsonElement root = json.RootElement;
            Assert.Equal("native-event-a", root.GetProperty("UserId").GetString());
            Assert.Equal(ManagerId, root.GetProperty("ZoneId").GetString());
            Assert.Equal("EnemyKilled", root.GetProperty("EventKind").GetString());
            placement ??= root.GetProperty("PlacementId").GetString();
            Assert.Equal(placement, root.GetProperty("PlacementId").GetString());
            expected.Add((root.GetProperty("PlacementId").GetString()!, root.GetProperty("UserId").GetString()!, root.GetProperty("EventSequence").GetInt64(), root.GetProperty("EventId").GetString()!));
        }
        Assert.Equal(2, expected.Count);
        Assert.Equal([1L, 2L], expected.Select(value => value.Sequence).Order());
        Assert.Equal(2, expected.Select(value => value.EventId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(new[] { "native-first", "native-second" }, progress.Select(body => { using JsonDocument json = JsonDocument.Parse(body); return json.RootElement.GetProperty("EnemyId").GetString()!; }).ToArray());
        foreach (ValidatorRequest request in validator)
        {
            using JsonDocument json = JsonDocument.Parse(request.Body);
            JsonElement root = json.RootElement;
            Assert.Equal("native-event-a", root.GetProperty("UserId").GetString());
            Assert.Equal("Active", root.GetProperty("Mode").GetString());
            Assert.Equal(ManagerId, root.GetProperty("ZoneId").GetString());
            Assert.Equal(1, root.GetProperty("RuntimeGeneration").GetInt64());
            Assert.Equal(2, root.GetProperty("SessionEpoch").GetInt64());
            Assert.Equal(placement, root.GetProperty("PlacementId").GetString());
            Assert.Equal("71", root.GetProperty("FencingToken").GetString());
            Assert.True(root.GetProperty("ExpiresUnixMilliseconds").GetInt64() > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
    }
    private static void SeedGhostZoneAuthority(IDatabase database, string prefix, int port)
    {
        database.HashSet(prefix + ":{zone-registry}:zones", ManagerId, JsonSerializer.Serialize(new { id = ManagerId, z = RoutingZoneId, g = 1, n = ZoneName, ip = "127.0.0.1", p = port, e = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds() }));
        database.StreamAdd(prefix + $":{{zone-registry}}:ghost-topology:{RoutingZoneId}:bus", "data", "fixture");
    }
    private static int ReservePort() { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
    private static int ReserveUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
    private static void TryDeleteDirectory(string path)
    {
        try
        {
            string root = Path.GetFullPath(NativeTempRoot);
            string full = Path.GetFullPath(path);
            if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(full).StartsWith("seamless-native-event-", StringComparison.Ordinal) && Directory.Exists(full))
                Directory.Delete(full, true);
        }
        catch { }
    }

    private sealed class OrderedZoneManager(params int[] ports) : Production.IZoneManagerGatewayClient
    {
        private int _queries;
        internal int QueryCount => Volatile.Read(ref _queries);
        public Task<Production.ZoneManager.V1.GetZoneReply> GetZoneAsync(Production.ZoneManager.V1.GetZoneRequest request, Metadata headers, DateTime deadline)
        {
            int index = Math.Min(Interlocked.Increment(ref _queries) - 1, ports.Length - 1);
            return Task.FromResult(new Production.ZoneManager.V1.GetZoneReply { Found = true, Zone = new Production.ZoneManager.V1.ZoneInfo { ZoneId = ManagerId, ZoneName = ZoneName, Ip = "127.0.0.1", Port = ports[index] } });
        }
        public Task<Production.ZoneManager.V1.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(Production.ZoneManager.V1.RuntimeZoneTopologyRequest request, DateTime deadline) => Task.FromResult(new Production.ZoneManager.V1.RuntimeZoneTopologyReply());
        public Task<Production.ZoneManager.V1.ReleaseZoneReply> ReleaseZoneAsync(Production.ZoneManager.V1.ReleaseZoneRequest request, Metadata headers) => Task.FromResult(new Production.ZoneManager.V1.ReleaseZoneReply());
    }

    private sealed class AdmissionClient : IDisposable
    {
        private readonly EventBasedNetListener _listener = new();
        private readonly NetPacketProcessor _processor = new();
        private readonly NetManager _manager;
        private readonly string _userId;
        private readonly string _authSecret;
        private readonly string _connectionKey;
        private NetPeer? _peer;
        private static readonly byte[] ZoneBindingHeader = PacketHeader<gatewayapp::NetworkPackets.Zone.ZoneTransferredPacket>.Value;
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
            _processor.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = _userId, InitialZoneId = -1, AuthToken = AuthTokenCodec.IssueV3(_userId, _userId, Guid.NewGuid(), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), _authSecret) });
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

    private sealed class NativeEventHttpHandler(Func<(int Version, string Fingerprint)> catalog) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<ValidatorRequest> _validator = [];
        private readonly List<string> _progress = [];
        private readonly List<ProgressInvalidationRequest> _invalidationReads = [];
        private readonly List<PlayerQueryRequest> _queries = [];
        private readonly List<ProgressInvalidationRequest> _invalidationAcks = [];
        private readonly Dictionary<string, CurrentConsumer> _currentConsumers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ProgressServerEventResponse> _recordedEvents = new(StringComparer.Ordinal);
        internal IReadOnlyList<ValidatorRequest> ValidatorRequests { get { lock (_gate) return _validator.ToArray(); } }
        internal IReadOnlyList<string> ProgressRequests { get { lock (_gate) return _progress.ToArray(); } }
        internal IReadOnlyList<ProgressInvalidationRequest> InvalidationReads { get { lock (_gate) return _invalidationReads.ToArray(); } }
        internal IReadOnlyList<PlayerQueryRequest> QueryRequests { get { lock (_gate) return _queries.ToArray(); } }
        internal IReadOnlyList<ProgressInvalidationRequest> InvalidationAcks { get { lock (_gate) return _invalidationAcks.ToArray(); } }
        internal List<string> UnexpectedPaths { get; } = [];
        internal int NormalSessionRequests { get; private set; }
        internal int GuildSnapshotReads { get; private set; }
        internal int RecordedEvents { get; private set; }
        internal int RejectedEvents { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/internal/zone-outbox-leases/validate")
            {
                string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                string credential = request.Headers.TryGetValues("X-Zone-Outbox-Lease-Validator-Credential", out IEnumerable<string>? values) ? values.Single() : string.Empty;
                lock (_gate) _validator.Add(new ValidatorRequest(body, credential));
                using JsonDocument json = JsonDocument.Parse(body);
                return Json(new { Outcome = "Valid", FencingToken = json.RootElement.GetProperty("FencingToken").GetString(), ExpiresUnixMilliseconds = json.RootElement.GetProperty("ExpiresUnixMilliseconds").GetInt64() });
            }
            if (path == "/api/progress/normal/session")
            {
                NormalSessionRequest body = (await JsonSerializer.DeserializeAsync<NormalSessionRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                const long sessionEpoch = 2, consumerEpoch = 3;
                lock (_gate)
                {
                    NormalSessionRequests++;
                    _currentConsumers[body.UserId] = new CurrentConsumer(body.UserId, sessionEpoch, body.AuthSessionId, consumerEpoch, body.ConsumerClaimId, body.GatewayInstanceId, body.RoutingOwnerFencingToken);
                }
                (int version, string fingerprint) = catalog();
                return Json(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = sessionEpoch, ConsumerEpoch = consumerEpoch, CommandEpoch = 1, NextSequence = 1, CatalogVersion = version, CatalogFingerprint = fingerprint, Player = Snapshot(body.UserId, version, fingerprint) });
            }
            if (path == "/api/guild/own-snapshot")
            {
                lock (_gate) GuildSnapshotReads++;
                return Json(new GuildResponse { Outcome = "InvalidState" });
            }
            if (path == "/api/progress/invalidations/read")
            {
                ProgressInvalidationRequest body = (await JsonSerializer.DeserializeAsync<ProgressInvalidationRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                lock (_gate)
                {
                    _invalidationReads.Add(body);
                    if (!IsCurrentUnsafe(body) || body.AckThroughRevision != 0) return Json(new ProgressInvalidationResponse { Outcome = "Invalid" });
                }
                return Json(new ProgressInvalidationResponse { Outcome = "Ok", Events = [] });
            }
            if (path == "/api/progress/normal/query")
            {
                PlayerQueryRequest body = (await JsonSerializer.DeserializeAsync<PlayerQueryRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                lock (_gate)
                {
                    _queries.Add(body);
                    if (!IsCurrentUnsafe(body) || body.QueryKind != "Player") return Json(new PlayerQueryResponse { Outcome = "Invalid" });
                }
                (int version, string fingerprint) = catalog();
                return Json(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = version, CatalogFingerprint = fingerprint, Player = Snapshot(body.UserId, version, fingerprint) });
            }
            if (path == "/api/progress/invalidations/ack")
            {
                ProgressInvalidationRequest body = (await JsonSerializer.DeserializeAsync<ProgressInvalidationRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                lock (_gate)
                {
                    _invalidationAcks.Add(body);
                    if (!IsCurrentUnsafe(body) || body.AckThroughRevision != 3) return Json(new ProgressInvalidationResponse { Outcome = "Invalid" });
                }
                return Json(new ProgressInvalidationResponse { Outcome = "Ok" });
            }
            if (path is "/api/progress/placements/prepare" or "/api/progress/placements/activate" or "/api/progress/placements/close")
            {
                ZonePlacementRequest body = (await JsonSerializer.DeserializeAsync<ZonePlacementRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = body.PlacementId });
            }
            if (path == "/api/progress/events")
            {
                string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                ProgressServerEventEnvelope envelope = JsonSerializer.Deserialize<ProgressServerEventEnvelope>(body)!;
                (int version, string fingerprint) = catalog();
                lock (_gate)
                {
                    if (_recordedEvents.TryGetValue(envelope.EventId, out ProgressServerEventResponse? replay)) return Json(replay);
                    var response = new ProgressServerEventResponse { Outcome = "Ok", Recorded = true, EventId = envelope.EventId, ProgressRevision = 3, ChangedDomains = ["Compendium"], Player = Snapshot(envelope.UserId, version, fingerprint) };
                    _recordedEvents.Add(envelope.EventId, response);
                    _progress.Add(body);
                    RecordedEvents++;
                    return Json(response);
                }
            }
            lock (_gate) UnexpectedPaths.Add(path);
            RejectedEvents++;
            return Json(new { Outcome = "Invalid" });
        }
        internal bool IsCurrent(ProgressInvalidationRequest request) { lock (_gate) return IsCurrentUnsafe(request); }
        internal bool IsCurrent(PlayerQueryRequest request) { lock (_gate) return IsCurrentUnsafe(request); }
        private bool IsCurrentUnsafe(ProgressInvalidationRequest request) => request is not null && request.ProtocolVersion == 2 && _currentConsumers.TryGetValue(request.UserId, out CurrentConsumer? current) && current.Matches(request.UserId, request.SessionEpoch, request.AuthSessionId, request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken);
        private bool IsCurrentUnsafe(PlayerQueryRequest request) => request is not null && request.ProtocolVersion == 2 && _currentConsumers.TryGetValue(request.UserId, out CurrentConsumer? current) && current.Matches(request.UserId, request.SessionEpoch, request.AuthSessionId, request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken);
        private sealed record CurrentConsumer(string UserId, long SessionEpoch, string AuthSessionId, long ConsumerEpoch, string ConsumerClaimId, string GatewayInstanceId, long RoutingOwnerFencingToken)
        {
            internal bool Matches(string userId, long sessionEpoch, string authSessionId, long consumerEpoch, string consumerClaimId, string gatewayInstanceId, long routingOwnerFencingToken) =>
                UserId == userId && SessionEpoch == sessionEpoch && AuthSessionId == authSessionId && ConsumerEpoch == consumerEpoch && ConsumerClaimId == consumerClaimId && GatewayInstanceId == gatewayInstanceId && RoutingOwnerFencingToken == routingOwnerFencingToken;
        }
        private static PlayerSnapshot Snapshot(string user, int version, string fingerprint) => new() { UserId = user, CatalogVersion = version, CatalogFingerprint = fingerprint, ProgressRevision = 3, Status = new ProgressStatusSnapshot { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] };
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
    private sealed record ValidatorRequest(string Body, string Credential);

    private sealed class NativeLeaseHttpHost(HttpListener listener, CancellationTokenSource cancellation, Task serve) : IAsyncDisposable
    {
        internal Uri Origin { get; } = new(listener.Prefixes.Single());
        internal static Task<NativeLeaseHttpHost> StartAsync()
        {
            int port = ReservePort(); var listener = new HttpListener(); listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
            var cancellation = new CancellationTokenSource(); Task serve = Task.Run(() => ServeAsync(listener, cancellation.Token));
            return Task.FromResult(new NativeLeaseHttpHost(listener, cancellation, serve));
        }
        private static async Task ServeAsync(HttpListener listener, CancellationToken cancellation)
        {
            while (!cancellation.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync().WaitAsync(cancellation); }
                catch (OperationCanceledException) { break; }
                catch (HttpListenerException) when (cancellation.IsCancellationRequested) { break; }
                try
                {
                    using StreamReader reader = new(context.Request.InputStream, context.Request.ContentEncoding);
                    string body = await reader.ReadToEndAsync(cancellation);
                    using JsonDocument json = JsonDocument.Parse(string.IsNullOrEmpty(body) ? "{}" : body);
                    string op = context.Request.Url!.AbsolutePath.Split('/').Last();
                    long token = context.Request.Headers["X-Zone-Outbox-Fencing-Token"] is string raw && long.TryParse(raw, out long parsed) ? parsed : 71;
                    long expiry = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds();
                    object response = op switch
                    {
                        "acquire" => new { Outcome = "Acquired", FencingToken = token, ExpiresUnixMilliseconds = expiry },
                        "renew" => new { Outcome = "Renewed", FencingToken = token, ExpiresUnixMilliseconds = expiry },
                        "release" => new { Outcome = "Released", FencingToken = 0, ExpiresUnixMilliseconds = 0L },
                        "check" => new { Outcome = "Valid", FencingToken = token.ToString(System.Globalization.CultureInfo.InvariantCulture), ExpiresUnixMilliseconds = json.RootElement.TryGetProperty("ExpiresUnixMilliseconds", out JsonElement found) ? found.GetInt64() : expiry },
                        _ => new { Outcome = "Invalid", FencingToken = 0, ExpiresUnixMilliseconds = 0L },
                    };
                    byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(response); context.Response.ContentType = "application/json"; context.Response.ContentLength64 = bytes.Length; await context.Response.OutputStream.WriteAsync(bytes, cancellation); context.Response.Close();
                }
                catch { try { context.Response.StatusCode = 500; context.Response.Close(); } catch { } }
            }
        }
        public async ValueTask DisposeAsync() { cancellation.Cancel(); listener.Close(); try { await serve; } catch (OperationCanceledException) { } cancellation.Dispose(); }
    }
}
