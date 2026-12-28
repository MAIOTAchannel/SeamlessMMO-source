extern alias gatewayapp;

using System.Diagnostics;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using LiteNetLib;
using LiteNetLib.Utils;
using Npgsql;
using Seamless.Gameplay;
using Seamless.Progress;
using Seamless.Progression;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace GatewayServer.Tests;

using Production = gatewayapp::GatewayServer;
using HostFixture = GatewayZoneEventActualHostAcceptanceTests;

/// <summary>
/// Actual Gateway UDP and Progress HTTP/PostgreSQL coverage for StarterTown gather identities.
/// The Zone peer is a protocol emulator; physical distance and entity liveness are checked by Unity tests.
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class StarterTownStage4ActualHostFaultTests : IAsyncLifetime
{
    private const string User = "stage4-gather";
    private const string Tree = "startertown-forest-tree-01";
    private const string TreeTwo = "startertown-forest-tree-02";
    private const string EastHerb = "startertown-herb-patch-02";
    private const string ManagerId = "51515151-5151-5151-5151-515151515151";
    private const string RefreshTraceArtifactVariable = "STAGE4_REFRESH_TRACE_ARTIFACT";
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();
    private readonly string _progressSecret = "stage4-progress-" + Guid.NewGuid().ToString("N");
    private readonly string? _previousGameplayFlag = Environment.GetEnvironmentVariable(StarterTownGameplayCatalog.EnableEnvironmentVariable);
    private Process? _progress;
    private Uri? _origin;

    public async Task InitializeAsync()
    {
        Assert.True(DockerAvailability.IsAvailable, "Docker is required for the Stage4 actual-host fault tests.");
        Environment.SetEnvironmentVariable(StarterTownGameplayCatalog.EnableEnvironmentVariable, "true");
        await _postgres.StartAsync();
        await _redis.StartAsync();
        await SeedCanonicalReadyAsync(_postgres.GetConnectionString());
        _origin = new Uri($"http://127.0.0.1:{FreePort()}/");
        string dll = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "ProgressServerDll").Value!;
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = Path.GetDirectoryName(dll)!, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(dll);
        start.Environment["ASPNETCORE_URLS"] = _origin.ToString();
        // The default metrics port 9185 can already be taken on a shared CI host.
        start.Environment["PROGRESS_METRICS_PORT"] = FreePort().ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["PROGRESS_RUNTIME_MODE"] = "Canonical";
        start.Environment["PROGRESS_SERVICE_SECRET"] = _progressSecret;
        start.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"] = _postgres.GetConnectionString();
        start.Environment[StarterTownGameplayCatalog.EnableEnvironmentVariable] = "true";
        _progress = Process.Start(start) ?? throw new InvalidOperationException("Progress child could not start.");
        // Keep the last output lines so an early child exit reports why (the CI runner has no other view of it).
        var tail = new System.Collections.Concurrent.ConcurrentQueue<string>();
        DataReceivedEventHandler keep = (_, e) => { if (e.Data is null) return; tail.Enqueue(e.Data); while (tail.Count > 40) tail.TryDequeue(out string? _); };
        _progress.OutputDataReceived += keep;
        _progress.ErrorDataReceived += keep;
        _progress.BeginOutputReadLine();
        _progress.BeginErrorReadLine();
        using var health = new HttpClient { BaseAddress = _origin, Timeout = TimeSpan.FromMilliseconds(250) };
        health.DefaultRequestHeaders.Add("X-Progress-Secret", _progressSecret);
        for (int i = 0; i < 200; i++)
        {
            if (_progress.HasExited)
            {
                _progress.WaitForExit();
                throw new InvalidOperationException($"Progress child exited before health was ready (exit {_progress.ExitCode}):{Environment.NewLine}{string.Join(Environment.NewLine, tail)}");
            }
            try { if ((await health.GetAsync("health")).IsSuccessStatusCode) return; }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            await Task.Delay(50);
        }
        throw new TimeoutException("Progress child did not become ready.");
    }

    public async Task DisposeAsync()
    {
        if (_progress is not null)
        {
            try { if (!_progress.HasExited) _progress.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            try { await _progress.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { }
            _progress.Dispose();
        }
        await _redis.DisposeAsync();
        await _postgres.DisposeAsync();
        Environment.SetEnvironmentVariable(StarterTownGameplayCatalog.EnableEnvironmentVariable, _previousGameplayFlag);
    }

    [Fact]
    public async Task ActualProgressHttp_ReplayConflictAndWrongOwnerCannotAddMaterials()
    {
        using HttpClient client = ProgressClient();
        string auth = Guid.NewGuid().ToString("D"), claim = Guid.NewGuid().ToString("D");
        NormalSessionResponse session = await Post<NormalSessionRequest, NormalSessionResponse>(client, "/api/progress/normal/session", new()
        {
            ProtocolVersion = 2, UserId = User, AuthSessionId = auth, ConsumerClaimId = claim,
            GatewayInstanceId = "gateway-stage4", RoutingOwnerFencingToken = 1,
        });
        Assert.Equal("Ok", session.Outcome);
        ZonePlacementRequest placement = new()
        {
            ProtocolVersion = 2, UserId = User, SessionEpoch = session.SessionEpoch, AuthSessionId = auth,
            ConsumerEpoch = session.ConsumerEpoch, ConsumerClaimId = claim, GatewayInstanceId = "gateway-stage4",
            RoutingOwnerFencingToken = 1, PlacementId = Guid.NewGuid().ToString("D"),
            ZoneId = ManagerId, ZoneName = "StarterTown",
        };
        Assert.Equal("Ok", (await Post<ZonePlacementRequest, ZonePlacementResponse>(client, "/api/progress/placements/prepare", placement)).Outcome);
        Assert.Equal("Ok", (await Post<ZonePlacementRequest, ZonePlacementResponse>(client, "/api/progress/placements/activate", placement)).Outcome);

        NormalProgressCommandEnvelope Gather(string node, long sequence, long revision) => new()
        {
            ProtocolVersion = 2, UserId = User, SessionEpoch = session.SessionEpoch, AuthSessionId = auth,
            ConsumerEpoch = session.ConsumerEpoch, ConsumerClaimId = claim, GatewayInstanceId = "gateway-stage4",
            RoutingOwnerFencingToken = 1,
            Command = new() { Operation = "Gather", GatherNodeId = node, CommandEpoch = session.CommandEpoch,
                Sequence = sequence, ExpectedProgressRevision = revision },
        };
        NormalProgressCommandEnvelope original = Gather(Tree, session.NextSequence, 0);
        NormalProgressResponse applied = await Post<NormalProgressCommandEnvelope, NormalProgressResponse>(client, "/api/progress/normal/command", original);
        NormalProgressResponse replay = await Post<NormalProgressCommandEnvelope, NormalProgressResponse>(client, "/api/progress/normal/command", original);
        Assert.Equal("Ok", applied.Outcome);
        Assert.Equal(JsonSerializer.Serialize(applied), JsonSerializer.Serialize(replay));
        Assert.Equal("IdempotencyConflict", (await Post<NormalProgressCommandEnvelope, NormalProgressResponse>(client,
            "/api/progress/normal/command", Gather(EastHerb, session.NextSequence, 0))).Outcome);

        NormalProgressResponse wrongOwner = await Post<NormalProgressCommandEnvelope, NormalProgressResponse>(client,
            "/api/progress/normal/command", Gather(EastHerb, session.NextSequence + 1, 1));
        Assert.Equal("InvalidState", wrongOwner.Outcome);
        NormalProgressResponse generic = await Post<NormalProgressCommandEnvelope, NormalProgressResponse>(client,
            "/api/progress/normal/command", Gather("forest-tree", session.NextSequence + 2, 1));
        Assert.Equal("InvalidState", generic.Outcome);
        Assert.Equal(1L, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id=@u AND item_definition_id='material_wood';"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM trade_proof.inventory_stack WHERE user_id=@u AND item_definition_id='material_herb';"));
        Assert.Equal(1L, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;"));
        Assert.Equal(3L, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));

        // Fault-inject a missing old result while preserving the advanced canonical sequence.
        // The replay route must not turn that old sequence into a new gather mutation.
        await using (var database = new NpgsqlConnection(_postgres.GetConnectionString()))
        {
            await database.OpenAsync();
            await using var delete = new NpgsqlCommand(
                "DELETE FROM trade_proof.normal_command_result WHERE user_id=@u AND epoch=@e AND sequence=@s;", database);
            delete.Parameters.AddWithValue("u", User);
            delete.Parameters.AddWithValue("e", session.CommandEpoch);
            delete.Parameters.AddWithValue("s", session.NextSequence);
            Assert.Equal(1, await delete.ExecuteNonQueryAsync());
        }
        NormalProgressResponse missingOldResult = await Post<NormalProgressCommandEnvelope, NormalProgressResponse>(client,
            "/api/progress/normal/command", original);
        Assert.Equal("SequenceOutOfOrder", missingOldResult.Outcome);
        Assert.False(missingOldResult.Recorded);
        Assert.Equal(1L, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id=@u AND item_definition_id='material_wood';"));
        Assert.Equal(1L, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;"));
    }

    [Fact]
    public async Task ActualGatewayUdp_ResponseLossAndSuccessorRecoverOneStarterTownGather()
    {
        string prefix = "startertown-stage4-fault-" + Guid.NewGuid().ToString("N");
        string auth = Guid.NewGuid().ToString("D");
        await using var manager = await HostFixture.ZoneManagerHost.StartAsync(_redis.GetConnectionString(), prefix);
        using var zone = new HostFixture.ZonePeer(ManagerId, "StarterTown", 21, 1)
        { AutoGatherGrant = false, AutoGatherReleaseReceipt = false, AutoNormalCloseReady = false, AutoSourceRetireReceipt = false };
        using var first = new HostFixture.AdmissionClient(User, auth, "stage4-auth", observePackets: true);
        using var successor = new HostFixture.AdmissionClient(User, auth, "stage4-auth", observePackets: true);
        Assert.True(zone.Start()); Assert.True(first.Start()); Assert.True(successor.Start());
        using (var topology = ConnectionMultiplexer.Connect(_redis.GetConnectionString()))
            HostFixture.SeedGhostZoneAuthority(topology.GetDatabase(), prefix, ManagerId, "StarterTown", 21, zone.Port);
        using var fault = new DropFirstGatherResponseHandler();
        Production.GatewayRunHandle? host = null;
        try
        {
            Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => "stage4-auth",
                "GATEWAY_SERVER_SECRET" => HostFixture.ServerSecret, "GATEWAY_CONNECTION_KEY" => HostFixture.ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => _origin!.ToString(),
                "PROGRESS_SERVICE_SECRET" => _progressSecret,
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => HostFixture.ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _redis.GetConnectionString(),
                "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
            });
            var zones = new HostFixture.SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
            { ZoneId = ManagerId, ZoneName = "StarterTown", Ip = "127.0.0.1", Port = zone.Port });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-stage4" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _redis.GetConnectionString(), prefix), DateTime.UtcNow,
                manager.Origin, Production.GatewayProgressStartupPath.Remote, 0, 0, 2, fault,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2, zones,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

            first.Connect(host.ClientPort);
            await PumpUntil(() => first.Connected, host, first, successor, zone);
            first.SendHello();
            await PumpUntil(() => zone.Registered && zone.Commits.Count == 1 && first.Accepted.Count == 1, host, first, successor, zone);
            Assert.True(host.TryGetSession(auth, out Production.GatewaySession? active));
            long epoch = active!.RemoteCommandEpoch, sequence = active.RemoteNextSequence, revision = active.RemoteProgressSnapshot!.ProgressRevision;
            SendGather(first, Tree, epoch, sequence, revision);
            SendGather(first, Tree, epoch, sequence, revision);
            SendGather(first, EastHerb, epoch, sequence, revision);
            await PumpUntil(() => zone.GatherPermitRequests.Count >= 1, host, first, successor, zone);
            gatewayapp::ZoneGatherPermitRequest2Packet permit = zone.GatherPermitRequests[0];
            Assert.Equal(Tree, permit.NodeId);
            Assert.Equal(0, permit.TransferGeneration);
            await PumpFor(host, first, successor, zone, 20);
            Assert.All(zone.GatherPermitRequests, retry =>
            {
                Assert.Equal(permit.PermitId, retry.PermitId);
                Assert.Equal(Tree, retry.NodeId);
                Assert.Equal(permit.CommandInputHash, retry.CommandInputHash);
            });
            Assert.Equal(0, fault.MutatingPosts);
            zone.SendGatherGrant(permit, false);
            await PumpUntil(() => fault.DroppedResponses == 1, host, first, successor, zone);
            Assert.Equal(1, fault.MutatingPosts);
            Assert.Equal(1L, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            Assert.Equal(1L, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id=@u AND item_definition_id='material_wood';"));

            // Disconnect-first keeps the old consumer as the owner until its durable Close, so a fresh
            // authentication is refused as SessionRetiring and cannot become the replacement consumer.
            // The unknown outcome is recovered by the same owner resending the frozen body, which
            // Progress answers from the recorded result instead of applying the Gather again.
            first.Disconnect();
            await PumpUntil(() => !first.Connected, host, first, successor, zone);
            successor.Connect(host.ClientPort);
            await PumpUntil(() => successor.Connected, host, first, successor, zone);
            successor.SendHello();
            await PumpUntil(() => successor.Rejected.Count >= 1, host, first, successor, zone);
            Assert.Equal("SessionRetiring", successor.Rejected[0].Reason);
            await PumpUntil(() => zone.GatherPermitReleases.Count >= 1, host, first, successor, zone);
            Assert.Equal(2, fault.MutatingPosts);
            Assert.Equal(0, fault.RecordedQueries);
            Assert.Equal(1L, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            Assert.Equal(1L, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id=@u AND item_definition_id='material_wood';"));
            zone.SendGatherReleaseReceipt(zone.GatherPermitReleases[0], false);
            await PumpUntil(() => zone.NormalCloseBegins.Count >= 1, host, first, successor, zone);
            zone.SendNormalCloseReady(zone.NormalCloseBegins[0], false);
            await PumpUntil(() => zone.SourceRetires.Count >= 1, host, first, successor, zone);
            zone.SendSourceRetireReceipt(zone.SourceRetires[0], false);
            await PumpUntil(() => zone.SourceRetireConfirms.Count >= 1, host, first, successor, zone);
            zone.SendNormalRetirementApplied(zone.SourceRetireConfirms[0]);
            await PumpUntil(() => zone.NormalRetirementAppliedReceipts.Count >= 1, host, first, successor, zone);
            // The client resends Hello after SessionRetiring; the successor now registers with the canonical cursor.
            successor.Rejected.Clear();
            successor.SendHello();
            await PumpUntil(() => successor.Accepted.Count == 1, host, first, successor, zone);
            Assert.Empty(successor.Rejected);
            Assert.True(host.TryGetSession(auth, out Production.GatewaySession? recovered));
            Assert.Equal(sequence + 1, recovered!.RemoteNextSequence);
            Assert.Equal(1, recovered.RemoteProgressSnapshot!.ProgressRevision);
            Assert.Equal(2, fault.MutatingPosts);
            Assert.Equal(0, fault.RecordedQueries);
            Assert.Equal(1L, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            Assert.Equal(1L, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;"));
            Assert.Equal(1L, await Scalar("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND state='Active';"));

            // After the successor has the canonical cursor, replay of the completed command must not
            // ask the Zone for another distance check. Canonical Progress still checks the entire input hash.
            int permitCount = zone.GatherPermitRequests.Count;
            zone.AutoGatherGrant = false;
            // The source's durable terminal is released after Applied without inventing a successor projection.
            Assert.DoesNotContain(successor.Terminals, t => t.Operation == "Gather");
            SendGather(successor, Tree, epoch, sequence, revision);
            await PumpUntil(() => successor.Terminals.Count(t => t.Operation == "Gather") >= 1, host, first, successor, zone);
            gatewayapp::ProgressTerminalPacket replayed = successor.Terminals.Last(t => t.Operation == "Gather");
            Assert.Equal("Ok", replayed.Outcome);
            Assert.True(replayed.Recorded);
            Assert.Equal(permitCount, zone.GatherPermitRequests.Count);

            SendGather(successor, EastHerb, epoch, sequence, revision);
            await PumpUntil(() => successor.Terminals.Any(t => t.Operation == "Gather" && t.Outcome == "IdempotencyConflict"),
                host, first, successor, zone);
            Assert.Equal(permitCount, zone.GatherPermitRequests.Count);
            Assert.Equal(1L, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            Assert.Equal(1L, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id=@u AND item_definition_id='material_wood';"));

            using (HttpClient progressClient = ProgressClient())
            {
                NormalProgressResponse staleOwner = await Post<NormalProgressCommandEnvelope, NormalProgressResponse>(progressClient,
                    "/api/progress/normal/command", new NormalProgressCommandEnvelope
                    {
                        ProtocolVersion = 2, UserId = User, SessionEpoch = permit.SessionEpoch,
                        AuthSessionId = permit.AuthSessionId, ConsumerEpoch = permit.ConsumerEpoch,
                        ConsumerClaimId = permit.ConsumerClaimId, GatewayInstanceId = permit.GatewayInstanceId,
                        RoutingOwnerFencingToken = permit.RoutingOwnerFencingToken,
                        Command = new NormalProgressCommand { Operation = "Gather", GatherNodeId = Tree,
                            CommandEpoch = epoch, Sequence = sequence, ExpectedProgressRevision = revision },
                    });
                Assert.Equal("ConsumerSuperseded", staleOwner.Outcome);
            }

            zone.AutoGatherGrant = true;
            zone.AutoGatherReleaseReceipt = true;
            SendGather(successor, TreeTwo, epoch, sequence + 1, 1);
            await PumpUntil(() => zone.GatherPermitRequests.Count > permitCount, host, first, successor, zone);
            await PumpUntil(() => successor.Terminals.Any(t => t.Operation == "Gather" && t.RequestedSequence == sequence + 1),
                host, first, successor, zone);
            Assert.Equal("Ok", successor.Terminals.Last(t => t.Operation == "Gather" && t.RequestedSequence == sequence + 1).Outcome);
            zone.AutoGatherGrant = false;
            Assert.True(host.TryGetSession(auth, out Production.GatewaySession? afterSecond));
            Assert.Equal(sequence + 2, afterSecond!.RemoteNextSequence);
            int permitsAfterSecond = zone.GatherPermitRequests.Count;

            SendGather(successor, Tree, epoch, sequence, revision);
            await PumpUntil(() => successor.Terminals.Count(t => t.Operation == "Gather" && t.RequestedSequence == sequence && t.Outcome == "Ok") >= 2,
                host, first, successor, zone);
            Assert.Equal(sequence + 2, afterSecond.RemoteNextSequence);
            SendGather(successor, TreeTwo, epoch, sequence + 1, 1);
            await PumpUntil(() => successor.Terminals.Count(t => t.Operation == "Gather" && t.RequestedSequence == sequence + 1 && t.Outcome == "Ok") >= 2,
                host, first, successor, zone);
            Assert.Equal(sequence + 2, afterSecond.RemoteNextSequence);
            Assert.Equal(permitsAfterSecond, zone.GatherPermitRequests.Count);
            Assert.Equal(2L, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            Assert.Equal(2L, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id=@u AND item_definition_id='material_wood';"));

            SendGather(successor, Tree, epoch, sequence + 2, 2);
            await PumpUntil(() => zone.GatherPermitRequests.Count > permitsAfterSecond, host, first, successor, zone);
        }
        finally { host?.Dispose(); }
    }

    [Fact]
    public async Task ActualGatewayPollRefreshReservation_DistinguishesBriefPollsFromOneHeldRead()
    {
        string prefix = "startertown-stage4-refresh-" + Guid.NewGuid().ToString("N");
        string auth = Guid.NewGuid().ToString("D"), otherAuth = Guid.NewGuid().ToString("D");
        await using var manager = await HostFixture.ZoneManagerHost.StartAsync(_redis.GetConnectionString(), prefix);
        using var zone = new HostFixture.ZonePeer(ManagerId, "StarterTown", 21, 1) { AutoGatherGrant = false };
        using var first = new HostFixture.AdmissionClient(User, auth, "stage4-auth", observePackets: true);
        using var other = new HostFixture.AdmissionClient("stage4-refresh-other", otherAuth, "stage4-auth", observePackets: true);
        using var handler = new HoldInvalidationReadHandler();
        Assert.True(zone.Start()); Assert.True(first.Start()); Assert.True(other.Start());
        using (var topology = ConnectionMultiplexer.Connect(_redis.GetConnectionString()))
            HostFixture.SeedGhostZoneAuthority(topology.GetDatabase(), prefix, ManagerId, "StarterTown", 21, zone.Port);
        string? previousDiagnostics = Environment.GetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS");
        TextWriter originalOutput = Console.Out;
        var capture = new RefreshDiagnosticCapture(originalOutput, auth);
        Production.GatewayRunHandle? host = null;
        try
        {
            Environment.SetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS", "true");
            Console.SetOut(capture);
            Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => "stage4-auth",
                "GATEWAY_SERVER_SECRET" => HostFixture.ServerSecret, "GATEWAY_CONNECTION_KEY" => HostFixture.ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => _origin!.ToString(),
                "PROGRESS_SERVICE_SECRET" => _progressSecret,
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => HostFixture.ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _redis.GetConnectionString(),
                "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
            });
            var zones = new HostFixture.SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
            { ZoneId = ManagerId, ZoneName = "StarterTown", Ip = "127.0.0.1", Port = zone.Port });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-stage4" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _redis.GetConnectionString(), prefix), DateTime.UtcNow,
                manager.Origin, Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2, zones,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

            first.Connect(host.ClientPort); other.Connect(host.ClientPort);
            await PumpUntil(() => first.Connected && other.Connected, host, first, other, zone);
            first.SendHello(); other.SendHello();
            await PumpUntil(() => zone.Registered && zone.Commits.Count == 2 && first.Accepted.Count == 1 && other.Accepted.Count == 1,
                host, first, other, zone);
            Assert.True(host.TryGetSession(auth, out Production.GatewaySession? current));
            long epoch = current!.RemoteCommandEpoch, sequence = current.RemoteNextSequence;
            long revision = current.RemoteProgressSnapshot!.ProgressRevision;

            // Two unmodified 2-second poll cycles use the real Progress HTTP and must release promptly.
            await PumpUntil(() => capture.Count("[ST-REFRESH-RESERVATION]", "kind=Poll phase=Release") >= 2,
                host, first, other, zone);
            int baselineAcquires = capture.Count("[ST-REFRESH-RESERVATION]", "kind=Poll phase=Acquire");
            Assert.True(baselineAcquires >= 2);
            Assert.Equal(baselineAcquires, capture.Count("[ST-REFRESH-RESERVATION]", "kind=Poll phase=Release"));
            Assert.Equal(0, capture.Count("[ST-REFRESH-RESERVATION]", "phase=ReleaseSkipped"));

            // This is a controlled transport hold, not an assertion that the historical failure was slow HTTP.
            handler.Arm(User);
            current.RemoteNextInvalidationPollUtc = DateTime.UtcNow;
            await PumpUntil(() => handler.HeldReadStarted, host, first, other, zone);
            int heldReleaseCount = capture.Count("[ST-REFRESH-RESERVATION]", "kind=Poll phase=Release");
            Assert.True(capture.Count("[ST-REFRESH-RESERVATION]", "kind=Poll phase=Acquire") > baselineAcquires);
            SendGather(first, "herb-patch", epoch, sequence, revision);
            await PumpUntil(() => capture.Count("[ST-GATHER-FENCE]", "reason=Refresh") >= 1,
                host, first, other, zone);
            Assert.Equal(heldReleaseCount, capture.Count("[ST-REFRESH-RESERVATION]", "kind=Poll phase=Release"));
            Assert.Empty(zone.GatherPermitRequests);
            handler.Release();
            await PumpUntil(() => capture.Count("[ST-REFRESH-RESERVATION]", "kind=Poll phase=Release") > heldReleaseCount,
                host, first, other, zone);
            SendGather(first, "herb-patch", epoch, sequence, revision);
            await PumpUntil(() => zone.GatherPermitRequests.Any(request => request.NodeId == "herb-patch"),
                host, first, other, zone);

            string[] lines = capture.Lines;
            Assert.Contains(lines, line => line.Contains("kind=Poll phase=Acquire", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.Contains("[ST-REFRESH-COMPLETION]", StringComparison.Ordinal) && line.Contains("phase=Dequeue", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.Contains("[ST-GATHER-FENCE]", StringComparison.Ordinal) && line.Contains("reason=Refresh", StringComparison.Ordinal));
            string? artifact = Environment.GetEnvironmentVariable(RefreshTraceArtifactVariable);
            if (!string.IsNullOrWhiteSpace(artifact))
                File.WriteAllText(artifact, JsonSerializer.Serialize(new
                {
                    SchemaVersion = 1, Scenario = "real-gateway-normal-poll-and-controlled-one-read-hold",
                    SessionId = auth, BaselinePollAcquires = baselineAcquires,
                    HeldPollReleasesBeforeUnblock = heldReleaseCount,
                    HeldReadWasControlled = true, GenericPermitAfterRelease = true, Trace = lines,
                }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            try
            {
                handler.Release();
                host?.Dispose();
            }
            finally
            {
                try { Console.SetOut(originalOutput); }
                finally { Environment.SetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS", previousDiagnostics); }
            }
        }
    }

    private static void SendGather(HostFixture.AdmissionClient client, string node, long epoch, long sequence, long revision)
    {
        // Existing acceptance client deliberately exposes only the legacy fixed node. Its own LiteNetLib
        // peer and serializer are reused so this test sends a real catalog packet on the control channel.
        Type type = typeof(HostFixture.AdmissionClient);
        NetPeer peer = (NetPeer)type.GetField("_peer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        NetPacketProcessor processor = (NetPacketProcessor)type.GetField("_processor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        var writer = new NetDataWriter();
        processor.Write(writer, new gatewayapp::GatherRequestPacket
        { GatherNodeId = node, ProtocolVersion = 2, CommandEpoch = epoch, Sequence = sequence, ExpectedProgressRevision = revision });
        peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
    }

    private HttpClient ProgressClient()
    {
        var client = new HttpClient { BaseAddress = _origin, Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Add("X-Progress-Secret", _progressSecret);
        client.DefaultRequestHeaders.Add("X-Progress-Zone-Id", ManagerId);
        return client;
    }

    private static async Task<TResponse> Post<TRequest, TResponse>(HttpClient client, string path, TRequest request)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(path, request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TResponse>())!;
    }

    private async Task<long> Scalar(string sql)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand(sql, connection);
        query.Parameters.AddWithValue("u", User);
        return Convert.ToInt64(await query.ExecuteScalarAsync());
    }

    private static async Task SeedCanonicalReadyAsync(string connection)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await using (var schema = new NpgsqlCommand(ProgressCanonicalSchema.V6.FullSql + ProgressCutoverSchema.Sql, db, transaction))
            await schema.ExecuteNonQueryAsync();
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await using (var ready = new NpgsqlCommand($"INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,6,'{ProgressCanonicalSchema.V6.ExpectedFingerprint}',16); INSERT INTO trade_proof.service_state(id,generation) VALUES(1,0); UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256='{hash}' WHERE id=1; INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,'33333333-3333-3333-3333-333333333333','Completed','{hash}','{hash}','{hash}');", db, transaction))
            await ready.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task PumpUntil(Func<bool> predicate, Production.GatewayRunHandle host,
        HostFixture.AdmissionClient first, HostFixture.AdmissionClient second, HostFixture.ZonePeer zone)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate() && timer.Elapsed < TimeSpan.FromSeconds(12))
        { first.Poll(); second.Poll(); zone.Poll(); host.Tick(); await Task.Delay(1); }
        Assert.True(predicate(), $"Stage4 host timeout: zoneRegistered={zone.Registered}, commits={zone.Commits.Count}, permits={zone.GatherPermitRequests.Count}, releases={zone.GatherPermitReleases.Count}, close={zone.NormalCloseBegins.Count}, retire={zone.SourceRetires.Count}, firstAccepted={first.Accepted.Count}, secondAccepted={second.Accepted.Count}, secondTerminal={second.Terminals.Count}, admission={host.LastRemoteAdmissionOutcome}.");
    }

    private static async Task PumpFor(Production.GatewayRunHandle host, HostFixture.AdmissionClient first,
        HostFixture.AdmissionClient second, HostFixture.ZonePeer zone, int cycles)
    { for (int i = 0; i < cycles; i++) { first.Poll(); second.Poll(); zone.Poll(); host.Tick(); await Task.Delay(2); } }

    private sealed class HoldInvalidationReadHandler : DelegatingHandler
    {
        private string? _user;
        private TaskCompletionSource? _held;
        private TaskCompletionSource? _release;
        private int _armed;

        internal HoldInvalidationReadHandler() : base(new SocketsHttpHandler()) { }
        internal bool HeldReadStarted => _held?.Task.IsCompleted == true;

        internal void Arm(string user)
        {
            _user = user;
            _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _armed, 1);
        }

        internal void Release() => _release?.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/api/progress/invalidations/read"
                && Volatile.Read(ref _armed) == 1 && request.Content is not null)
            {
                using JsonDocument document = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
                string? user = null;
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                    if (string.Equals(property.Name, "UserId", StringComparison.OrdinalIgnoreCase))
                    { user = property.Value.GetString(); break; }
                if (user == _user && Interlocked.Exchange(ref _armed, 0) == 1)
                {
                    _held!.TrySetResult();
                    await _release!.Task.WaitAsync(cancellationToken);
                }
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class RefreshDiagnosticCapture : TextWriter
    {
        private readonly TextWriter _original;
        private readonly string _session;
        private readonly ConcurrentQueue<string> _lines = new();

        internal RefreshDiagnosticCapture(TextWriter original, string session)
        { _original = original; _session = session; }

        public override System.Text.Encoding Encoding => _original.Encoding;
        internal string[] Lines => _lines.ToArray();
        internal int Count(string prefix, string fragment) => _lines.Count(line =>
            line.StartsWith(prefix, StringComparison.Ordinal) && line.Contains(fragment, StringComparison.Ordinal));

        public override void WriteLine(string? value)
        {
            if (value is not null && value.Contains("session=" + _session + " ", StringComparison.Ordinal)
                && (value.StartsWith("[ST-REFRESH-RESERVATION]", StringComparison.Ordinal)
                    || value.StartsWith("[ST-REFRESH-APPLY]", StringComparison.Ordinal)
                    || value.StartsWith("[ST-REFRESH-COMPLETION]", StringComparison.Ordinal)
                    || value.StartsWith("[ST-GATHER-FENCE]", StringComparison.Ordinal)))
                _lines.Enqueue(value);
            _original.WriteLine(value);
        }
    }

    private sealed class DropFirstGatherResponseHandler : DelegatingHandler
    {
        private int _dropped, _posts, _queries;
        internal int DroppedResponses => Volatile.Read(ref _dropped);
        internal int MutatingPosts => Volatile.Read(ref _posts);
        internal int RecordedQueries => Volatile.Read(ref _queries);
        internal DropFirstGatherResponseHandler() : base(new SocketsHttpHandler()) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool command = request.RequestUri?.AbsolutePath == "/api/progress/normal/command";
            bool recorded = request.RequestUri?.AbsolutePath == "/api/progress/normal/recorded-command";
            if (command) Interlocked.Increment(ref _posts);
            if (recorded) Interlocked.Increment(ref _queries);
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (command && Interlocked.CompareExchange(ref _dropped, 1, 0) == 0)
            { response.Dispose(); throw new HttpRequestException("committed StarterTown Gather response intentionally unavailable"); }
            return response;
        }
    }
}
