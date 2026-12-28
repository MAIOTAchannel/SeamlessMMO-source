extern alias gatewayapp;

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Npgsql;
using LiteNetLib;
using LiteNetLib.Utils;
using Seamless.Progress;
using Seamless.Progression;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace GatewayServer.Tests;

using Production = gatewayapp::GatewayServer;

/// <summary>
/// The actual database portion of the canonical Gather closure. The schema is a disposable Ready-shaped
/// fixture: it uses the shared definition and never claims that a production migration has run. The Zone is a
/// UDP protocol emulator (not a Unity runtime), Gateway runs in-process, and TLS/native release gates are
/// covered by their own acceptance suites. The sole injected fault drops one committed Gather HTTP response.
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class GatewayCanonicalGatherActualDbAcceptanceTests : IAsyncLifetime
{
    private const string User = "actualgather";
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();
    private readonly string _secret = "actual-gather-" + Guid.NewGuid().ToString("N");
    private Process? _progress;
    private Uri? _origin;

    public async Task InitializeAsync()
    {
        if (!DockerAvailability.IsAvailable) return;
        await _postgres.StartAsync();
        await _redis.StartAsync();
        await SeedCanonicalReadyAsync(_postgres.GetConnectionString());
        int port = FreePort();
        _origin = new Uri($"http://127.0.0.1:{port}/");
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ProgressServerDll())!,
        };
        start.ArgumentList.Add(ProgressServerDll());
        start.Environment["ASPNETCORE_URLS"] = _origin.ToString();
        // The default metrics port 9185 can already be taken on a shared CI host.
        start.Environment["PROGRESS_METRICS_PORT"] = FreePort().ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["PROGRESS_RUNTIME_MODE"] = "Canonical";
        start.Environment["PROGRESS_SERVICE_SECRET"] = _secret;
        start.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"] = _postgres.GetConnectionString();
        _progress = Process.Start(start) ?? throw new InvalidOperationException("Progress child could not start.");
        _progress.OutputDataReceived += static (_, _) => { };
        _progress.ErrorDataReceived += static (_, _) => { };
        _progress.BeginOutputReadLine(); _progress.BeginErrorReadLine();
        await WaitForHealthAsync();
    }

    [Fact]
    public async Task CanonicalGather_CommitUnknownReplayAndOwnerFenceUseOneActualPostgresRecord()
    {
        if (!DockerAvailability.IsAvailable) return;
        Assert.NotNull(_origin);
        using (var redis = await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString()))
            Assert.True(redis.IsConnected);
        using var fault = new DropFirstGatherResponseHandler();
        using var client = new HttpClient(fault) { BaseAddress = _origin, Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Add("X-Progress-Secret", _secret);
        client.DefaultRequestHeaders.Add("X-Progress-Zone-Id", "22222222-2222-2222-2222-222222222222");

        string auth = Guid.NewGuid().ToString("D");
        NormalSessionResponse original = await RegisterAsync(client, auth, Guid.NewGuid().ToString("D"), 1);
        Assert.Equal("Ok", original.Outcome);
        ZonePlacementRequest oldPlacement = Placement(original, auth, _originalClaim!, "11111111-1111-1111-1111-111111111111");
        Assert.Equal("Ok", (await PostAsync<ZonePlacementRequest, ZonePlacementResponse>(client, "/api/progress/placements/prepare", oldPlacement)).Outcome);
        Assert.Equal("Ok", (await PostAsync<ZonePlacementRequest, ZonePlacementResponse>(client, "/api/progress/placements/activate", oldPlacement)).Outcome);

        var command = new NormalProgressCommand { Operation = "Gather", GatherNodeId = "forest-tree", CommandEpoch = original.CommandEpoch, Sequence = original.NextSequence, ExpectedProgressRevision = 0 };
        NormalProgressCommandEnvelope envelope = Envelope(original, auth, command, 1);
        await Assert.ThrowsAsync<HttpRequestException>(() => PostAsync<NormalProgressCommandEnvelope, NormalProgressResponse>(client, "/api/progress/normal/command", envelope));
        Assert.Equal(1, fault.DroppedGatherResponses);
        Assert.Equal(1, fault.MutatingPosts);
        Assert.Single(fault.MutatingBodyHashes);
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));

        // The durable close is a distinct authority operation.  It seals the old placement at the exact
        // Gather event boundary before the successor owner is registered below.
        Assert.Equal("Ok", (await PostAsync<ZonePlacementCloseRequest, ZonePlacementResponse>(client,
            "/api/progress/placements/close", new ZonePlacementCloseRequest { Placement = oldPlacement, FinalSequence = 0 })).Outcome);

        // A same-auth registration owns a fresh consumer.  It has no mutation authority over the old request;
        // only the recorded-query endpoint may recover that immutable result.
        NormalSessionResponse current = await RegisterAsync(client, auth, Guid.NewGuid().ToString("D"), 2);
        Assert.Equal("Ok", current.Outcome);
        ZonePlacementRequest newPlacement = Placement(current, auth, _lastClaim!, "44444444-4444-4444-4444-444444444444");
        newPlacement.RoutingOwnerFencingToken = 2;
        Assert.Equal("Ok", (await PostAsync<ZonePlacementRequest, ZonePlacementResponse>(client, "/api/progress/placements/prepare", newPlacement)).Outcome);
        Assert.Equal("Ok", (await PostAsync<ZonePlacementRequest, ZonePlacementResponse>(client, "/api/progress/placements/activate", newPlacement)).Outcome);
        var replay = new NormalProgressRecordedQueryRequest
        {
            ProtocolVersion = 2, UserId = User,
            CurrentSessionEpoch = current.SessionEpoch, CurrentAuthSessionId = auth, CurrentConsumerEpoch = current.ConsumerEpoch,
            CurrentConsumerClaimId = _lastClaim!, CurrentGatewayInstanceId = "gateway-actual", CurrentRoutingOwnerFencingToken = 2,
            OriginalSessionEpoch = original.SessionEpoch, OriginalAuthSessionId = auth, OriginalConsumerEpoch = original.ConsumerEpoch,
            OriginalConsumerClaimId = _originalClaim!, OriginalGatewayInstanceId = "gateway-actual", OriginalRoutingOwnerFencingToken = 1,
            Command = command,
        };
        NormalProgressRecordedQueryResponse recovered = await PostAsync<NormalProgressRecordedQueryRequest, NormalProgressRecordedQueryResponse>(client, "/api/progress/normal/recorded-command", replay);
        Assert.Equal("Recorded", recovered.Outcome);
        Assert.True(recovered.RecordedResponse?.Recorded);
        Assert.Equal(1, fault.MutatingPosts);
        Assert.Equal(1, fault.RecordedQueries);
        Assert.Single(fault.RecordedQueryWitnesses);
        Assert.Equal(_originalClaim, fault.RecordedQueryWitnesses[0].OriginalConsumerClaimId);
        Assert.Equal(_lastClaim, fault.RecordedQueryWitnesses[0].CurrentConsumerClaimId);
        Assert.Equal(NormalProgressCommandHash.Compute(command), fault.RecordedQueryWitnesses[0].CommandInputHash);
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));

        // Wrong current-owner authority must not advance a command, placement, or acknowledgement.
        NormalProgressCommandEnvelope oldOwner = Envelope(original, auth, new NormalProgressCommand
        { Operation = command.Operation, GatherNodeId = command.GatherNodeId, CommandEpoch = command.CommandEpoch,
          Sequence = command.Sequence + 1, ExpectedProgressRevision = command.ExpectedProgressRevision }, 1);
        NormalProgressResponse fenced = await PostAsync<NormalProgressCommandEnvelope, NormalProgressResponse>(client, "/api/progress/normal/command", oldOwner);
        Assert.Equal("ConsumerSuperseded", fenced.Outcome);
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));

        Assert.Equal(command.CommandEpoch, await ScalarAsync<long>("SELECT epoch FROM trade_proof.normal_command_result WHERE user_id=@u;"));
        Assert.Equal(command.Sequence, await ScalarAsync<long>("SELECT sequence FROM trade_proof.normal_command_result WHERE user_id=@u;"));
        Assert.Equal(NormalProgressCommandHash.Compute(command), await ScalarAsync<string>("SELECT input_hash FROM trade_proof.normal_command_result WHERE user_id=@u;"));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;"));
        Assert.Equal(0L, await ScalarAsync<long>("SELECT final_event_sequence FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id='11111111-1111-1111-1111-111111111111';"));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND state='Active' AND placement_id='44444444-4444-4444-4444-444444444444';"));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE user_id=@u AND delivered_at IS NULL;"));

        ProgressInvalidationResponse read = await PostAsync<ProgressInvalidationRequest, ProgressInvalidationResponse>(client, "/api/progress/invalidations/read", Invalidation(current, auth, _lastClaim!, 2, 0));
        Assert.Equal("Ok", read.Outcome);
        Assert.Single(read.Events);
        ProgressInvalidationResponse ack = await PostAsync<ProgressInvalidationRequest, ProgressInvalidationResponse>(client, "/api/progress/invalidations/ack", Invalidation(current, auth, _lastClaim!, 2, 1));
        Assert.Equal("Ok", ack.Outcome);
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE user_id=@u AND delivered_at IS NULL;"));
    }

    [Fact]
    public async Task InProcessGateway_RealUdpPermitAndReplacementDriveTheActualProgressChild()
    {
        if (!DockerAvailability.IsAvailable) return;
        Assert.NotNull(_origin);
        string prefix = "actual-gather-host-" + Guid.NewGuid().ToString("N");
        string auth = Guid.NewGuid().ToString("D");
        string managerId = "55555555-5555-5555-5555-555555555555";
        await using var manager = await GatewayZoneEventActualHostAcceptanceTests.ZoneManagerHost.StartAsync(_redis.GetConnectionString(), prefix);
        using var zone = new GatewayZoneEventActualHostAcceptanceTests.ZonePeer(managerId, "actual-zone", 7, 1);
        zone.AutoGatherGrant = false;
        zone.AutoGatherReleaseReceipt = false;
        zone.AutoNormalCloseReady = false;
        zone.AutoSourceRetireReceipt = false;
        using var first = new GatewayZoneEventActualHostAcceptanceTests.AdmissionClient(User, auth, "actual-gather-auth", observePackets: true);
        using var second = new GatewayZoneEventActualHostAcceptanceTests.AdmissionClient(User, auth, "actual-gather-auth", observePackets: true);
        Assert.True(zone.Start()); Assert.True(first.Start()); Assert.True(second.Start());
        using (var topology = ConnectionMultiplexer.Connect(_redis.GetConnectionString()))
            GatewayZoneEventActualHostAcceptanceTests.SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "actual-zone", 7, zone.Port);
        using var fault = new DropFirstGatherResponseHandler();
        int rejectedConfirm = 0;
        gatewayapp::ZoneSourceRetireConfirm2Packet? rejectedConfirmPacket = null;
        Production.GatewayRunHandle? host = null;
        try
        {
            var security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development",
                "AUTH_TOKEN_SECRET" => "actual-gather-auth",
                "GATEWAY_SERVER_SECRET" => GatewayZoneEventActualHostAcceptanceTests.ServerSecret,
                "GATEWAY_CONNECTION_KEY" => GatewayZoneEventActualHostAcceptanceTests.ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote",
                "PROGRESS_SERVICE_ADDRESS" => _origin!.ToString(),
                "PROGRESS_SERVICE_SECRET" => _secret,
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => GatewayZoneEventActualHostAcceptanceTests.ValidatorSecret, "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis",
                "GATEWAY_REDIS_CONNECTION_STRING" => _redis.GetConnectionString(),
                "GATEWAY_REDIS_PREFIX" => prefix,
                _ => null,
            });
            var zones = new GatewayZoneEventActualHostAcceptanceTests.SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
            { ZoneId = managerId, ZoneName = "actual-zone", Ip = "127.0.0.1", Port = zone.Port });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-actual" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _redis.GetConnectionString(), prefix), DateTime.UtcNow,
                manager.Origin, Production.GatewayProgressStartupPath.Remote, 0, 0, 2, fault,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2, zones,
                RejectSourceRetireConfirmEnqueueForTesting: confirm =>
                {
                    if (Interlocked.CompareExchange(ref rejectedConfirm, 1, 0) != 0) return false;
                    rejectedConfirmPacket = Clone(confirm);
                    return true;
                },
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

            first.Connect(host.ClientPort);
            await PumpUntil(() => first.Connected, host, first, second, zone);
            first.SendHello();
            await PumpUntil(() => zone.Registered && zone.Commits.Count >= 1 && host.TryGetSession(auth, out _), host, first, second, zone);
            await PumpFor(host, first, second, zone, 10);
            int oldBeginCount = first.BatchBegins.Count;
            int oldTerminalCount = first.Terminals.Count;
            string sourcePlacementId = Assert.Single(zone.Commits).PlacementId;
            Assert.True(host.TryGetSession(auth, out Production.GatewaySession? source));
            long sourceCommandEpoch = source!.RemoteCommandEpoch;
            long sourceNextSequence = source.RemoteNextSequence;
            long sourceProgressRevision = source.RemoteProgressSnapshot!.ProgressRevision;
            first.SendGather(sourceCommandEpoch, sourceNextSequence, sourceProgressRevision);
            await PumpUntil(() => zone.GatherPermitRequests.Count >= 1, host, first, second, zone);
            await PumpFor(host, first, second, zone, 20);
            Assert.Equal(0, fault.MutatingPosts);
            Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            Assert.Empty(zone.GatherPermitReleases);
            zone.SendGatherGrant(zone.GatherPermitRequests[0], true);
            await PumpFor(host, first, second, zone, 20);
            Assert.Equal(0, fault.MutatingPosts);
            Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            zone.SendGatherGrant(zone.GatherPermitRequests[0], false);
            await PumpUntil(() => fault.DroppedGatherResponses == 1, host, first, second, zone);
            Assert.Equal(1, fault.MutatingPosts);
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            Assert.Empty(zone.GatherPermitReleases);
            Assert.Empty(zone.NormalCloseBegins);

            // The successor is created before the unknown command may be projected.  The real Gateway must use
            // the recorded lookup under this new consumer rather than issuing a second mutating POST.
            second.Connect(host.ClientPort);
            await PumpUntil(() => second.Connected, host, first, second, zone);
            second.SendHello();
            await PumpUntil(() => zone.GatherPermitReleases.Count >= 1, host, first, second, zone);
            Assert.Equal(1, fault.MutatingPosts);
            Assert.Equal(1, fault.RecordedQueries);
            Assert.Single(fault.MutatingBodyHashes);
            Assert.Single(fault.RecordedQueryWitnesses);
            Assert.Equal(NormalProgressCommandHash.Compute(new NormalProgressCommand { Operation = "Gather", GatherNodeId = "forest-tree", CommandEpoch = sourceCommandEpoch, Sequence = sourceNextSequence, ExpectedProgressRevision = sourceProgressRevision }), fault.RecordedQueryWitnesses[0].CommandInputHash);
            zone.SendGatherReleaseReceipt(zone.GatherPermitReleases[0], true);
            await PumpFor(host, first, second, zone, 20);
            Assert.Empty(zone.NormalCloseBegins);
            zone.SendGatherReleaseReceipt(zone.GatherPermitReleases[0], false);
            await PumpUntil(() => zone.NormalCloseBegins.Count >= 1, host, first, second, zone);
            zone.SendNormalCloseReady(zone.NormalCloseBegins[0], true);
            await PumpFor(host, first, second, zone, 20);
            Assert.Empty(zone.SourceRetires);
            Assert.Empty(zone.SourceRetireConfirms);
            Assert.Single(zone.Commits);
            Assert.Empty(second.Accepted);
            zone.SendNormalCloseReady(zone.NormalCloseBegins[0], false);
            await PumpUntil(() => zone.SourceRetires.Count >= 1, host, first, second, zone);
            zone.SendSourceRetireReceipt(zone.SourceRetires[0], true);
            await PumpFor(host, first, second, zone, 20);
            Assert.Empty(zone.SourceRetireConfirms);
            Assert.Single(zone.Commits);
            Assert.Empty(second.Accepted);
            zone.SendSourceRetireReceipt(zone.SourceRetires[0], false);
            await PumpUntil(() => Volatile.Read(ref rejectedConfirm) == 1, host, first, second, zone);
            Assert.NotNull(rejectedConfirmPacket);
            Assert.Empty(zone.SourceRetireConfirms);
            Assert.Single(zone.Commits);
            Assert.Empty(second.Accepted);
            await PumpUntil(() => zone.SourceRetireConfirms.Count >= 1 &&
                zone.Commits.Any(commit => commit.PlacementId != sourcePlacementId) && second.Accepted.Count >= 1,
                host, first, second, zone, () => $"session={host.TryGetSession(auth, out _)}, mutating={fault.MutatingPosts}, recorded={fault.RecordedQueries}, snapshots={string.Join(';', fault.SnapshotWitnesses)}");
            Assert.Equal(JsonSerializer.Serialize(rejectedConfirmPacket), JsonSerializer.Serialize(Assert.Single(zone.SourceRetireConfirms)));
            // Close and source-retire are retryable transport obligations. Every observed retry must preserve
            // the one immutable semantic tuple; only the successful confirmation is emitted once.
            string closeTuple = JsonSerializer.Serialize(zone.NormalCloseBegins[0]);
            string retireTuple = JsonSerializer.Serialize(zone.SourceRetires[0]);
            Assert.All(zone.NormalCloseBegins, item => Assert.Equal(closeTuple, JsonSerializer.Serialize(item)));
            Assert.All(zone.SourceRetires, item => Assert.Equal(retireTuple, JsonSerializer.Serialize(item)));
            Assert.Equal(0L, zone.SourceRetires[0].FinalEventSequence);
            Assert.Equal(0L, zone.SourceRetireConfirms[0].FinalEventSequence);
            Assert.Equal(zone.SourceRetires[0].RetirementId, zone.SourceRetireConfirms[0].RetirementId);
            Assert.Equal("77777777-7777-7777-7777-777777777777", zone.SourceRetireConfirms[0].ReceiptId);
            gatewayapp::ZoneNormalRetirementApplied2Packet applied=zone.SendNormalRetirementApplied(zone.SourceRetireConfirms[0]);
            await PumpUntil(() => zone.NormalRetirementAppliedReceipts.Count >= 1, host, first, second, zone);
            gatewayapp::ZoneNormalRetirementAppliedReceipt2Packet appliedReceipt=Assert.Single(zone.NormalRetirementAppliedReceipts);
            Assert.Equal(applied.AppliedId,appliedReceipt.AppliedId);
            Assert.Equal(applied.SourceRetireReceiptId,appliedReceipt.SourceRetireReceiptId);
            await PumpUntil(() => second.BatchBegins.Count >= 1 && second.BatchEnds.Count >= 1 && second.Terminals.Count >= 1,
                host, first, second, zone, () => $"mutating={fault.MutatingPosts}, recorded={fault.RecordedQueries}, snapshots={string.Join(';', fault.SnapshotWitnesses)}");
            zone.SendNormalRetirementApplied(applied);
            await PumpUntil(() => zone.NormalRetirementAppliedReceipts.Count >= 2, host, first, second, zone);
            Assert.Equal(JsonSerializer.Serialize(appliedReceipt),JsonSerializer.Serialize(zone.NormalRetirementAppliedReceipts[1]));
            gatewayapp::ZoneNormalRetirementApplied2Packet wrongSource=JsonSerializer.Deserialize<gatewayapp::ZoneNormalRetirementApplied2Packet>(JsonSerializer.Serialize(applied))!;
            wrongSource.ZoneName="other-zone";
            zone.SendNormalRetirementApplied(wrongSource);
            await PumpFor(host,first,second,zone,20);
            Assert.Equal(2,zone.NormalRetirementAppliedReceipts.Count);
            gatewayapp::ProgressStateBatchBeginPacket admission = Assert.Single(second.BatchBegins, x => x.Kind == 1);
            gatewayapp::ProgressStateBatchEndPacket admissionEnd = Assert.Single(second.BatchEnds, x => x.BatchSequence == admission.BatchSequence);
            Assert.Equal(2, admission.ProtocolVersion); Assert.Equal(255, admission.ChangedDomainMask); Assert.Equal(1, admission.ProgressRevision);
            Assert.Equal(JsonSerializer.Serialize(admission), JsonSerializer.Serialize(admissionEnd));
            Assert.True(second.Inventory.Count >= admission.InventorySlotCount);
            gatewayapp::ProgressTerminalPacket terminal = Assert.Single(second.Terminals, x => x.Operation == "Gather");
            Assert.True(terminal.Recorded); Assert.Equal(sourceCommandEpoch, terminal.CommandEpoch);
            Assert.Equal(sourceNextSequence, terminal.RequestedSequence); Assert.Equal(1, terminal.ProgressRevision);
            gatewayapp::SessionAcceptedPacket accepted = Assert.Single(second.Accepted);
            int IndexOf(object packet) => second.ReceivedPackets.FindIndex(frame => ReferenceEquals(frame.Packet, packet));
            int BodyIndexBetween(int begin, int end) => second.ReceivedPackets.FindIndex(begin + 1, end - begin - 1,
                frame => frame.Type == typeof(gatewayapp::InventorySlotStatePacket));
            int admissionBeginIndex = IndexOf(admission);
            int admissionEndIndex = IndexOf(admissionEnd);
            int acceptedIndex = IndexOf(accepted);
            int terminalIndex = IndexOf(terminal);
            int admissionBodyIndex = BodyIndexBetween(admissionBeginIndex, admissionEndIndex);
            Assert.True(admissionBeginIndex >= 0 && admissionBeginIndex < admissionBodyIndex && admissionBodyIndex < admissionEndIndex &&
                admissionEndIndex < acceptedIndex && acceptedIndex < terminalIndex);
            gatewayapp::ProgressStateBatchBeginPacket[] invalidationBegins = second.BatchBegins.Where(begin => begin.Kind == 3).ToArray();
            if (invalidationBegins.Length == 0)
            {
                Assert.Equal(1, accepted.ProgressRevision);
            }
            else
            {
                gatewayapp::ProgressStateBatchBeginPacket invalidation = Assert.Single(invalidationBegins);
                gatewayapp::ProgressStateBatchEndPacket invalidationEnd = Assert.Single(second.BatchEnds, end => end.BatchSequence == invalidation.BatchSequence);
                Assert.Equal(127, invalidation.ChangedDomainMask); Assert.Equal(1, invalidation.ProgressRevision);
                int invalidationBeginIndex = IndexOf(invalidation);
                int invalidationEndIndex = IndexOf(invalidationEnd);
                int invalidationBodyIndex = BodyIndexBetween(invalidationBeginIndex, invalidationEndIndex);
                Assert.True(acceptedIndex < invalidationBeginIndex && invalidationBeginIndex < invalidationBodyIndex &&
                    invalidationBodyIndex < invalidationEndIndex && invalidationEndIndex < terminalIndex);
            }
            Assert.Equal(oldBeginCount, first.BatchBegins.Count);
            Assert.Equal(oldTerminalCount, first.Terminals.Count);
            await PumpFor(host, first, second, zone, 20);
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND state='Closed' AND final_event_sequence=0;"));
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND state='Active';"));
            Assert.Equal(2L, await ScalarAsync<long>("SELECT count(DISTINCT placement_id) FROM trade_proof.player_zone_placement WHERE user_id=@u;"));
            Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE user_id=@u AND delivered_at IS NULL;"));
        }
        finally { host?.Dispose(); }
    }

    [Fact]
    public async Task InProcessGateway_RealUdpTransferRetriesOneFrozenSwitchAndPersistsOneV4Receipt()
    {
        if (!DockerAvailability.IsAvailable) return;
        Assert.NotNull(_origin);
        string prefix = "actual-transfer-host-" + Guid.NewGuid().ToString("N");
        string auth = Guid.NewGuid().ToString("D");
        const string sourceManagerId = "61616161-6161-6161-6161-616161616161";
        const string destinationManagerId = "62626262-6262-6262-6262-626262626262";
        await using var manager = await GatewayZoneEventActualHostAcceptanceTests.ZoneManagerHost.StartAsync(_redis.GetConnectionString(), prefix);
        using var source = new GatewayZoneEventActualHostAcceptanceTests.ZonePeer(sourceManagerId, "transfer-source", 17, 1)
        { AutoTransferDrainReady = false, AutoSourceRetireReceipt = false };
        using var destination = new GatewayZoneEventActualHostAcceptanceTests.ZonePeer(destinationManagerId, "transfer-destination", 18, 1)
        { AutoTransferHandoffAck = false, AutoTransferActivated = false };
        using var client = new GatewayZoneEventActualHostAcceptanceTests.AdmissionClient(User, auth, "actual-gather-auth");
        Assert.True(source.Start()); Assert.True(destination.Start()); Assert.True(client.Start());
        using (var topology = ConnectionMultiplexer.Connect(_redis.GetConnectionString()))
        {
            GatewayZoneEventActualHostAcceptanceTests.SeedGhostZoneAuthority(topology.GetDatabase(), prefix, sourceManagerId, "transfer-source", 17, source.Port);
            GatewayZoneEventActualHostAcceptanceTests.SeedGhostZoneAuthority(topology.GetDatabase(), prefix, destinationManagerId, "transfer-destination", 18, destination.Port);
        }
        using var fault = new DropFirstSwitchResponseHandler();
        Production.GatewayRunHandle? host = null;
        var zones = new GatewayZoneEventActualHostAcceptanceTests.SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
        { ZoneId = sourceManagerId, ZoneName = "transfer-source", Ip = "127.0.0.1", Port = source.Port });
        try
        {
            var security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => "actual-gather-auth",
                "GATEWAY_SERVER_SECRET" => GatewayZoneEventActualHostAcceptanceTests.ServerSecret,
                "GATEWAY_CONNECTION_KEY" => GatewayZoneEventActualHostAcceptanceTests.ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => _origin!.ToString(),
                "PROGRESS_SERVICE_SECRET" => _secret, "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => GatewayZoneEventActualHostAcceptanceTests.ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _redis.GetConnectionString(),
                "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
            });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-actual" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _redis.GetConnectionString(), prefix), DateTime.UtcNow,
                manager.Origin, Production.GatewayProgressStartupPath.Remote, 0, 0, 2, fault,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2, zones,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

            client.Connect(host.ClientPort);
            await PumpTransferUntil(() => client.Connected, host, client, source, destination);
            client.SendHello();
            await PumpTransferUntil(() => source.Registered && source.Commits.Count == 1 && host.PendingZoneAdmissionCommitCount == 0,
                host, client, source, destination);
            gatewayapp::ZoneAdmissionCommitted2Packet sourceCommit = Assert.Single(source.Commits);
            Assert.Empty(sourceCommit.TransferId);

            zones.Current = new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
            { ZoneId = destinationManagerId, ZoneName = "transfer-destination", Ip = "127.0.0.1", Port = destination.Port };
            source.SendTransferRequest(sourceCommit.SessionId, "transfer-destination");
            await PumpTransferUntil(() => destination.Registered && destination.ClientJoins.Count == 1 && destination.TransferHandoffs.Count >= 1,
                host, client, source, destination);
            gatewayapp::ClientJoin2Packet destinationJoin = Assert.Single(destination.ClientJoins);
            Assert.Equal("Transfer", destinationJoin.AdmissionPurpose);
            destination.SendTransferHandoffAck(destination.TransferHandoffs[0]);
            await PumpTransferUntil(() => source.TransferDrainBegins.Count >= 1, host, client, source, destination);
            source.SendTransferDrainReady(source.TransferDrainBegins[0]);
            await PumpTransferUntil(() => fault.SwitchPosts >= 2 && destination.TransferCommits.Count >= 1,
                host, client, source, destination, () => $"switchPosts={fault.SwitchPosts}, hashes={fault.SwitchBodyHashes.Count}");

            Seamless.ZoneTransfer.ZoneTransferCommit2Packet commit = destination.TransferCommits[0];
            Assert.Equal(2, fault.SwitchPosts);
            Assert.Equal(2, fault.SwitchBodyHashes.Count);
            Assert.Single(fault.SwitchBodyHashes.Distinct(StringComparer.Ordinal));
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_switch_result WHERE user_id=@u;"));
            Assert.Equal(commit.SwitchInputHash, await ScalarAsync<string>("SELECT input_hash FROM trade_proof.player_zone_switch_result WHERE user_id=@u;"));
            Assert.Equal(commit.HandoffPayloadHash, await ScalarAsync<string>("SELECT handoff_payload_hash FROM trade_proof.player_zone_switch_result WHERE user_id=@u;"));
            Assert.Equal(0L, await ScalarAsync<long>("SELECT final_event_sequence FROM trade_proof.player_zone_switch_result WHERE user_id=@u;"));
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id='" + sourceCommit.PlacementId + "'::uuid AND state='Closed' AND final_event_sequence=0;"));
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id='" + destinationJoin.PlacementId + "'::uuid AND state='Active';"));

            destination.SendTransferActivated(commit);
            await PumpTransferUntil(() => host.TryGetSession(sourceCommit.SessionId, out Production.GatewaySession? active) &&
                active!.CurrentZoneManagerId == destinationManagerId, host, client, source, destination);
            Assert.Empty(source.SourceRetires);

            string holderId = Guid.NewGuid().ToString("N"), requestId = Guid.NewGuid().ToString("N"), attemptId = Guid.NewGuid().ToString("D");
            (long token, long expires) = await GatewayZoneEventActualHostAcceptanceTests.AcquireLeaseAsync(manager.Origin, holderId, requestId,
                destinationManagerId, 1, User, destinationJoin.SessionEpoch, destinationJoin.PlacementId);
            byte[] visit = GatewayZoneEventActualHostAcceptanceTests.TransferEventBytes(commit.TransferId, User, destinationJoin.SessionEpoch,
                destinationJoin.PlacementId, 1, destinationManagerId);
            destination.Send(GatewayZoneEventActualHostAcceptanceTests.EventRequest(attemptId, holderId, requestId, destinationManagerId, 1,
                User, destinationJoin.SessionEpoch, destinationJoin.PlacementId, token, expires, visit));
            await PumpTransferUntil(() => source.SourceRetires.Count >= 1, host, client, source, destination,
                () => $"eventPosts={fault.EventPosts}, eventResponses={string.Join(" | ", fault.EventResponses)}");
            gatewayapp::ZoneSourceRetire2Packet retire = source.SourceRetires[0];
            Assert.Equal(sourceCommit.TransferId, retire.TransferId);
            source.SendSourceRetireReceipt(retire, false);
            await PumpTransferUntil(() => source.SourceRetireConfirms.Count >= 1, host, client, source, destination);
            Assert.Equal(1, fault.EventPosts);
            using (JsonDocument eventResponse = JsonDocument.Parse(Assert.Single(fault.EventResponses)))
            {
                Assert.True(eventResponse.RootElement.GetProperty("Recorded").GetBoolean());
                Assert.Equal(commit.TransferId, eventResponse.RootElement.GetProperty("EventId").GetString());
                Assert.Equal("NoChange", eventResponse.RootElement.GetProperty("Outcome").GetString());
            }
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_switch_result WHERE user_id=@u;"));
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=@u AND event_id='" + commit.TransferId + "'::uuid AND event_kind='ZoneVisited';"));
        }
        finally { host?.Dispose(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ProcessLossRecoveryUsesAControlOnlyZoneConnectionAndFencesRedisOwnerLoss(int recoveryBoundary)
    {
        if (!DockerAvailability.IsAvailable) return;
        Assert.NotNull(_origin);
        string prefix = "actual-gather-recovery-" + Guid.NewGuid().ToString("N");
        string auth = Guid.NewGuid().ToString("D");
        string managerId = "56565656-5656-5656-5656-565656565656";
        const string zoneName = "actual-recovery-zone";
        const long zoneGeneration = 1;
        await using var manager = await GatewayZoneEventActualHostAcceptanceTests.ZoneManagerHost.StartAsync(_redis.GetConnectionString(), prefix);
        using var zone = new GatewayZoneEventActualHostAcceptanceTests.ZonePeer(managerId, zoneName, 7, zoneGeneration);
        zone.AutoGatherGrant = false; zone.AutoGatherReleaseReceipt = false;
        Assert.True(zone.Start());
        using (var topology = ConnectionMultiplexer.Connect(_redis.GetConnectionString()))
            GatewayZoneEventActualHostAcceptanceTests.SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, zoneName, 7, zone.Port);
        var originalZones = new CountingZoneManagerClient(manager.Origin, new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
        {
            ZoneId = managerId,
            ZoneName = zoneName,
            Ip = "127.0.0.1",
            Port = zone.Port,
        });
        gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply seededTopology =
            await originalZones.GetRuntimeZoneTopologyAsync(new(), DateTime.UtcNow.AddSeconds(2));
        Assert.Contains(seededTopology.Zones, entry => entry.ManagerZoneId == managerId && entry.RuntimeZoneId == 7);
        using var firstWire = new DropFirstGatherResponseHandler();
        using var first = new GatewayZoneEventActualHostAcceptanceTests.AdmissionClient(User, auth, "actual-gather-auth", observePackets:true);
        Assert.True(first.Start());

        Production.GatewaySecurityOptions Security() => Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => "actual-gather-auth",
            "GATEWAY_SERVER_SECRET" => GatewayZoneEventActualHostAcceptanceTests.ServerSecret,
            "GATEWAY_CONNECTION_KEY" => GatewayZoneEventActualHostAcceptanceTests.ConnectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => _origin!.ToString(),
            "PROGRESS_SERVICE_SECRET" => _secret, "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => GatewayZoneEventActualHostAcceptanceTests.ValidatorSecret,
            "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _redis.GetConnectionString(),
            "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        Production.GatewayStartupOptions Options(HttpMessageHandler wire, CountingZoneManagerClient zoneManager) => new(
            Security(), Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-actual" : null, "host"),
            new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _redis.GetConnectionString(), prefix), DateTime.UtcNow,
            manager.Origin, Production.GatewayProgressStartupPath.Remote, 0, 0, 2, wire,
            new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2), 2, zoneManager,
            ZoneOutboxMaximumActivePlacements:2, GatewayMaximumRegisteredZones:2);

        gatewayapp::ZoneGatherPermitRequest2Packet retained;
        string holderId = Guid.NewGuid().ToString("N");
        string leaseRequestId = Guid.NewGuid().ToString("N");
        long leaseToken, leaseExpires;
        Production.GatewayRunHandle? firstHost = null;
        try
        {
            firstHost = Production.GateWayServer.StartGatewayCore(Options(firstWire,originalZones));
            first.Connect(firstHost.ClientPort);
            await PumpUntil(() => first.Connected, firstHost, first, first, zone);
            first.SendHello();
            await PumpUntil(() => zone.Commits.Count == 1 && first.Accepted.Count == 1, firstHost, first, first, zone,
                () => $"getZone={originalZones.GetZoneCalls}, topology={originalZones.TopologyCalls}, registration={zone.RegistrationCount}");
            gatewayapp::ZoneAdmissionCommitted2Packet committed = Assert.Single(zone.Commits);
            Assert.True(firstHost.TryGetSession(auth, out Production.GatewaySession? original));
            first.SendGather(original!.RemoteCommandEpoch, original.RemoteNextSequence, original.RemoteProgressSnapshot!.ProgressRevision);
            await PumpUntil(() => zone.GatherPermitRequests.Count == 1, firstHost, first, first, zone);
            retained = Assert.Single(zone.GatherPermitRequests);
            zone.SendGatherGrant(retained, false);
            await PumpUntil(() => firstWire.DroppedGatherResponses == 1, firstHost, first, first, zone);
            Assert.Empty(zone.GatherPermitReleases);
            Assert.Equal(committed.PlacementId, retained.PlacementId);
            (leaseToken, leaseExpires) = await GatewayZoneEventActualHostAcceptanceTests.AcquireLeaseAsync(manager.Origin,
                holderId, leaseRequestId, managerId, zoneGeneration, retained.UserId, retained.SessionEpoch, retained.PlacementId,
                // A generous TTL here: this lease must merely survive the (highly variable, runner-dependent)
                // recovery host restart/registration/offer sequence below. The short, precisely-timed expiry
                // window used by the expireProofDuringQuery (recoveryBoundary==2) case is established later,
                // anchored to the moment the recovered query actually enters — see the renewal there.
                30_000);
        }
        finally
        {
            firstHost?.Dispose();
            first.Stop();
        }
        for (int i=0;i<100;i++){zone.Poll();await Task.Delay(2);}

        Assert.True(originalZones.GetZoneCalls >= 1);
        int registrationAfterOriginal = zone.RegistrationCount;
        var recoveryZones = new CountingZoneManagerClient(manager.Origin);
        bool stealOwnerDuringQuery = recoveryBoundary == 1;
        bool expireProofDuringQuery = recoveryBoundary == 2;
        bool shutdownDuringQuery = recoveryBoundary == 3;
        using var recoveryWire = new DropFirstGatherResponseHandler(stealOwnerDuringQuery || expireProofDuringQuery || shutdownDuringQuery);
        using var current = new GatewayZoneEventActualHostAcceptanceTests.AdmissionClient(User, auth, "actual-gather-auth", observePackets:true);
        Assert.True(current.Start());
        Production.GatewayRunHandle? recoveryHost = null;
        try
        {
            recoveryHost = Production.GateWayServer.StartGatewayCore(Options(recoveryWire,recoveryZones));
            current.Connect(recoveryHost.ClientPort);
            await PumpUntil(() => current.Connected, recoveryHost, current, current, zone);
            current.SendHello();
            await PumpUntil(() => zone.RegistrationCount > registrationAfterOriginal && recoveryZones.TopologyCalls > 0,
                recoveryHost,current,current,zone,
                () => $"getZone={recoveryZones.GetZoneCalls}, topology={recoveryZones.TopologyCalls}, registration={zone.RegistrationCount}/{registrationAfterOriginal}");
            Assert.Equal(0, recoveryZones.GetZoneCalls);
            Assert.Empty(current.Accepted); Assert.Empty(current.Rejected);
            Assert.False(recoveryHost.TryGetSession(auth, out _));
            Assert.Equal(0, recoveryHost.PendingZoneAdmissionCommitCount);
            Assert.Single(zone.Commits);

            var offer = new gatewayapp::ZoneGatherPermitRecoveryOffer2
            {
                ProtocolVersion=retained.ProtocolVersion,SessionId=retained.SessionId,UserId=retained.UserId,
                AuthSessionId=retained.AuthSessionId,SessionEpoch=retained.SessionEpoch,ConsumerEpoch=retained.ConsumerEpoch,
                ConsumerClaimId=retained.ConsumerClaimId,GatewayInstanceId=retained.GatewayInstanceId,
                RoutingOwnerFencingToken=retained.RoutingOwnerFencingToken,PlacementId=retained.PlacementId,
                ZoneId=retained.ZoneId,ZoneName=retained.ZoneName,ZoneGeneration=retained.ZoneGeneration,
                AdmissionAttemptId=retained.AdmissionAttemptId,AdmissionPurpose=retained.AdmissionPurpose,TransferId=retained.TransferId,
                PermitId=retained.PermitId,CommandEpoch=retained.CommandEpoch,Sequence=retained.Sequence,Operation=retained.Operation,
                CommandInputHash=retained.CommandInputHash,FrozenRequestByteCount=retained.FrozenRequestByteCount,
                LeaseHolderId=holderId,LeaseRequestId=leaseRequestId,LeaseMode="Active",LeaseRuntimeGeneration=zoneGeneration,
                LeaseFencingToken=leaseToken,LeaseExpiresUnixMilliseconds=leaseExpires,
            };
            NetPeer? saturatedGatewayPeer = null;
            int saturatedQueueCount = 0;
            if (recoveryBoundary == 0)
            {
                saturatedGatewayPeer = CurrentGatewayZonePeer(managerId);
                saturatedQueueCount = FillGatewayControlQueue(saturatedGatewayPeer);
            }
            zone.SendGatherRecoveryOffer(offer);
            if (recoveryBoundary == 0)
            {
                for (int i=0;i<500 && GatherRecoveryEntryCount()!=1;i++)
                { current.Poll(); recoveryHost.Tick(); await Task.Delay(2); }
                Assert.Equal(1, GatherRecoveryEntryCount());
                // 飽和させた reliable queue は network thread が並行して捌くため件数は減り得る（遅い CI runner ほど減る）。
                // ここで守るのは「Gateway が飽和 peer へ新しい packet を積まない」ことなので、増えていないことと
                // Zone に claim が届いていないことだけを見る。
                int queuedAfterOffer = saturatedGatewayPeer!.GetPacketsCountInReliableQueue(NetChannels.Control,true);
                Assert.True(queuedAfterOffer <= saturatedQueueCount, $"queue grew from {saturatedQueueCount} to {queuedAfterOffer}");
                Assert.Empty(zone.GatherRecoveryClaims);
                for (int i=0;i<500 && saturatedGatewayPeer.GetPacketsCountInReliableQueue(NetChannels.Control,true)>=64;i++)
                { zone.Poll(); current.Poll(); recoveryHost.Tick(); await Task.Delay(2); }
                Assert.True(saturatedGatewayPeer.GetPacketsCountInReliableQueue(NetChannels.Control,true)<64);
            }
            if (stealOwnerDuringQuery)
            {
                await PumpUntil(() => zone.GatherRecoveryClaims.Count >= 1 && recoveryWire.RecoveredQueryEntered.IsCompleted,
                    recoveryHost,current,current,zone, () => $"claims={zone.GatherRecoveryClaims.Count}, recovered={recoveryWire.RecoveredQueries}");
                using var ownershipConnection = ConnectionMultiplexer.Connect(_redis.GetConnectionString());
                var owners = new Production.RedisSessionOwnershipStore(ownershipConnection, prefix);
                Production.SessionOwnershipLookup owned = owners.Lookup(auth, "gateway-actual", DateTime.UtcNow);
                Assert.Equal(Production.SessionOwnershipStatus.OwnedBySelf, owned.Status);
                DateTime takeoverUtc = owned.Ownership.LeaseExpiresUtc.AddMilliseconds(1);
                Assert.True(owners.TryAcquire(auth, "gateway-recovery-owner-theft", -1, takeoverUtc, TimeSpan.FromMinutes(5), out _));
                recoveryWire.ReleaseRecoveredQuery();
                await PumpFor(recoveryHost,current,current,zone,30);
                Assert.Empty(zone.GatherPermitReleases);
                Assert.Empty(current.Accepted); Assert.Empty(current.Rejected); Assert.Empty(current.Terminals);
                Assert.Equal(0, recoveryHost.PendingZoneAdmissionCommitCount);
                Assert.Equal(1, recoveryWire.RecoveredQueries);
                return;
            }
            if (shutdownDuringQuery)
            {
                await PumpUntil(() => zone.GatherRecoveryClaims.Count >= 1 && recoveryWire.RecoveredQueryEntered.IsCompleted,
                    recoveryHost,current,current,zone, () => $"claims={zone.GatherRecoveryClaims.Count}, recovered={recoveryWire.RecoveredQueries}");
                using var ownershipConnection = ConnectionMultiplexer.Connect(_redis.GetConnectionString());
                var owners = new Production.RedisSessionOwnershipStore(ownershipConnection, prefix);
                Production.SessionOwnershipLookup originalOwner = owners.Lookup(auth, "gateway-actual", DateTime.UtcNow);
                Assert.Equal(Production.SessionOwnershipStatus.OwnedBySelf, originalOwner.Status);
                long originalFencingToken = originalOwner.Ownership.FencingToken;

                recoveryHost.Dispose();
                recoveryHost = null;
                recoveryWire.ReleaseRecoveredQuery();
                current.Stop();
                for (int i=0;i<100;i++){zone.Poll();await Task.Delay(2);}
                await WaitUntilAsync(() => owners.Lookup(auth, "gateway-actual", DateTime.UtcNow).Status == Production.SessionOwnershipStatus.Unknown);
                Assert.Empty(zone.GatherPermitReleases);
                Assert.Empty(current.Accepted); Assert.Empty(current.Rejected); Assert.Empty(current.Terminals);

                int registrationBeforeRestart = zone.RegistrationCount;
                using var restartedZones = new CountingZoneManagerClient(manager.Origin);
                using var restartedWire = new DropFirstGatherResponseHandler();
                using var restarted = new GatewayZoneEventActualHostAcceptanceTests.AdmissionClient(User, auth, "actual-gather-auth", observePackets:true);
                Assert.True(restarted.Start());
                using Production.GatewayRunHandle restartedHost = Production.GateWayServer.StartGatewayCore(Options(restartedWire,restartedZones));
                restarted.Connect(restartedHost.ClientPort);
                await PumpUntil(() => restarted.Connected, restartedHost,restarted,restarted,zone);
                restarted.SendHello();
                await PumpUntil(() => zone.RegistrationCount > registrationBeforeRestart && restartedZones.TopologyCalls > 0,
                    restartedHost,restarted,restarted,zone,
                    () => $"topology={restartedZones.TopologyCalls}, registration={zone.RegistrationCount}/{registrationBeforeRestart}");
                Production.SessionOwnershipLookup restartedOwner = owners.Lookup(auth, "gateway-actual", DateTime.UtcNow);
                Assert.Equal(Production.SessionOwnershipStatus.OwnedBySelf, restartedOwner.Status);
                Assert.True(restartedOwner.Ownership.FencingToken > originalFencingToken);
                Assert.Empty(restarted.Accepted); Assert.Empty(restarted.Rejected); Assert.Empty(restarted.Terminals);
                Assert.False(restartedHost.TryGetSession(auth,out _));
                Assert.Equal(0,restartedHost.PendingZoneAdmissionCommitCount);
                Assert.Single(zone.Commits);
                Assert.Empty(zone.GatherPermitReleases);
                return;
            }
            if (expireProofDuringQuery)
            {
                await PumpUntil(() => zone.GatherRecoveryClaims.Count >= 1 && recoveryWire.RecoveredQueryEntered.IsCompleted,
                    recoveryHost,current,current,zone, () => $"claims={zone.GatherRecoveryClaims.Count}, recovered={recoveryWire.RecoveredQueries}");
                // ここまでの host 再起動・再登録・offer 送出にかかる時間は runner 次第で大きくばらつく。その揺らぎを
                // 「あと僅かで期限切れ」判定の外に追い出すため、リース残存期間をクエリ突入直後を起点にした短い
                // 一定値へ付け替える。こうすると下の期限際どい待機は常に同じ余裕から始まり、遅い runner でも安定する。
                leaseExpires = await GatewayZoneEventActualHostAcceptanceTests.RenewLeaseAsync(manager.Origin,
                    holderId, leaseRequestId, managerId, zoneGeneration, retained.UserId, retained.SessionEpoch,
                    retained.PlacementId, leaseToken, 2_000);
                while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < leaseExpires - 500)
                { zone.Poll(); current.Poll(); recoveryHost.Tick(); await Task.Delay(10); }
                long refreshedLeaseExpires = await GatewayZoneEventActualHostAcceptanceTests.RenewLeaseAsync(manager.Origin,
                    holderId, leaseRequestId, managerId, zoneGeneration, retained.UserId, retained.SessionEpoch,
                    retained.PlacementId, leaseToken, 30_000);
                while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() <= leaseExpires)
                { zone.Poll(); current.Poll(); recoveryHost.Tick(); await Task.Delay(10); }
                recoveryWire.ReleaseRecoveredQuery();
                await PumpFor(recoveryHost,current,current,zone,20);
                Assert.Empty(zone.GatherPermitReleases);

                leaseExpires = refreshedLeaseExpires;
                offer.LeaseExpiresUnixMilliseconds = leaseExpires;
                zone.SendGatherRecoveryOffer(offer);
            }
            await PumpUntil(() => zone.GatherRecoveryClaims.Count >= 1 && zone.GatherPermitReleases.Count >= 1,
                recoveryHost,current,current,zone, () => $"claims={zone.GatherRecoveryClaims.Count}, recovered={recoveryWire.RecoveredQueries}");
            if (expireProofDuringQuery)
            {
                Assert.True(zone.GatherRecoveryClaims.Count >= 2);
                Assert.Contains(zone.GatherRecoveryClaims, value => value.LeaseExpiresUnixMilliseconds == offer.LeaseExpiresUnixMilliseconds);
                Assert.Contains(zone.GatherRecoveryClaims, value => value.LeaseExpiresUnixMilliseconds != offer.LeaseExpiresUnixMilliseconds);
            }
            gatewayapp::ZoneGatherPermitRecoveryClaim2 claim = zone.GatherRecoveryClaims.Last();
            Assert.Equal(offer.PermitId,claim.PermitId); Assert.Equal(offer.PlacementId,claim.PlacementId);
            Assert.Equal(offer.CommandInputHash,claim.CommandInputHash); Assert.Equal(offer.LeaseRequestId,claim.LeaseRequestId);
            Assert.True(claim.CurrentConsumerEpoch > retained.ConsumerEpoch);
            Assert.NotEqual(retained.ConsumerClaimId, claim.CurrentConsumerClaimId);
            Assert.Equal("gateway-actual", claim.CurrentGatewayInstanceId);
            Assert.Equal(1, recoveryWire.RecoveredQueries);
            gatewayapp::ZoneGatherPermitRelease2Packet release = Assert.Single(zone.GatherPermitReleases);
            Assert.Equal(retained.CommandInputHash, release.CommandInputHash);
            zone.SendGatherReleaseReceipt(release, true);
            await PumpFor(recoveryHost,current,current,zone,20);
            Assert.Empty(current.Terminals);
            zone.SendGatherReleaseReceipt(release, false);
            await PumpUntil(() => current.Terminals.Any(packet => packet.Operation == "Gather"), recoveryHost,current,current,zone);

            gatewayapp::ProgressTerminalPacket terminal = Assert.Single(current.Terminals, packet => packet.Operation == "Gather");
            Assert.True(terminal.Recorded); Assert.Equal(retained.CommandEpoch, terminal.CommandEpoch); Assert.Equal(retained.Sequence, terminal.RequestedSequence);
            int terminalIndex=current.ReceivedPackets.FindIndex(frame=>ReferenceEquals(frame.Packet,terminal));
            Assert.True(terminalIndex >= 0);
            string sessionWitness = Assert.Single(recoveryWire.SnapshotWitnesses, witness => witness.StartsWith("/api/progress/normal/session:", StringComparison.Ordinal));
            string queryWitness = Assert.Single(recoveryWire.SnapshotWitnesses, witness => witness.StartsWith("/api/progress/normal/query:", StringComparison.Ordinal));
            gatewayapp::ProgressStateBatchBeginPacket[] canonicalBatches = current.BatchBegins.Where(packet => packet.Kind == 3).ToArray();
            Assert.True(canonicalBatches.Length <= 1);
            if (canonicalBatches.Length == 1)
            {
                gatewayapp::ProgressStateBatchBeginPacket canonical = canonicalBatches[0];
                gatewayapp::ProgressStateBatchEndPacket canonicalEnd = Assert.Single(current.BatchEnds, packet => packet.BatchSequence == canonical.BatchSequence);
                int beginIndex=current.ReceivedPackets.FindIndex(frame=>ReferenceEquals(frame.Packet,canonical));
                int endIndex=current.ReceivedPackets.FindIndex(frame=>ReferenceEquals(frame.Packet,canonicalEnd));
                Assert.True(beginIndex>=0&&beginIndex<endIndex&&endIndex<terminalIndex);
            }
            else
            {
                Assert.Equal(sessionWitness[(sessionWitness.LastIndexOf(':') + 1)..], queryWitness[(queryWitness.LastIndexOf(':') + 1)..]);
                Assert.Empty(current.Inventory);
            }
            Assert.Empty(current.Accepted); Assert.Empty(current.Rejected); Assert.Single(zone.Commits);
            Assert.Equal(0,recoveryZones.GetZoneCalls); Assert.False(recoveryHost.TryGetSession(auth,out _));
            Assert.Equal(0,recoveryHost.PendingZoneAdmissionCommitCount);
            Assert.Equal(1L,await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND state='Active';"));
            Assert.Equal(1L,await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u;"));
            Assert.Equal(1L,await ScalarAsync<long>("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;"));
            Assert.Equal(0L,await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE user_id=@u AND delivered_at IS NULL;"));
        }
        finally { recoveryHost?.Dispose(); }
    }

    [Fact]
    public async Task FreshAuthDrain_ActualHostClosesOldC2BeforeConfirmAndNewRegister()
    {
        if (!DockerAvailability.IsAvailable) return;
        Assert.NotNull(_origin);
        string prefix="actual-fresh-auth-"+Guid.NewGuid().ToString("N"), authA=Guid.NewGuid().ToString("D"), authB=Guid.NewGuid().ToString("D");
        const string managerId="67676767-6767-6767-6767-676767676767", zoneName="actual-fresh-zone";
        await using var manager=await GatewayZoneEventActualHostAcceptanceTests.ZoneManagerHost.StartAsync(_redis.GetConnectionString(),prefix);
        using var zone=new GatewayZoneEventActualHostAcceptanceTests.ZonePeer(managerId,zoneName,9,1){AutoSourceRetireReceipt=false}; Assert.True(zone.Start());
        using(var topology=ConnectionMultiplexer.Connect(_redis.GetConnectionString())) GatewayZoneEventActualHostAcceptanceTests.SeedGhostZoneAuthority(topology.GetDatabase(),prefix,managerId,zoneName,9,zone.Port);
        using var zones=new CountingZoneManagerClient(manager.Origin,new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=managerId,ZoneName=zoneName,Ip="127.0.0.1",Port=zone.Port});
        using var wire=new DropFirstGatherResponseHandler();
        int rejectedConfirm=0;
        using var first=new GatewayZoneEventActualHostAcceptanceTests.AdmissionClient(User,authA,"actual-fresh-auth",observePackets:true);
        using var second=new GatewayZoneEventActualHostAcceptanceTests.AdmissionClient(User,authB,"actual-fresh-auth",observePackets:true);
        Assert.True(first.Start()); Assert.True(second.Start()); Production.GatewayRunHandle? host=null;
        Production.GatewaySecurityOptions Security()=>Production.GatewaySecurityOptions.FromEnvironment(name=>name switch {
            "GATEWAY_ENVIRONMENT"=>"Development","AUTH_TOKEN_SECRET"=>"actual-fresh-auth","GATEWAY_SERVER_SECRET"=>GatewayZoneEventActualHostAcceptanceTests.ServerSecret,
            "GATEWAY_CONNECTION_KEY"=>GatewayZoneEventActualHostAcceptanceTests.ConnectionKey,"GATEWAY_PROGRESS_MODE"=>"Remote","PROGRESS_SERVICE_ADDRESS"=>_origin!.ToString(),"PROGRESS_SERVICE_SECRET"=>_secret,
            "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"=>GatewayZoneEventActualHostAcceptanceTests.ValidatorSecret,"ZONE_TRANSFER_HANDOFF_SECRET"=>"AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE"=>"redis","GATEWAY_REDIS_CONNECTION_STRING"=>_redis.GetConnectionString(),"GATEWAY_REDIS_PREFIX"=>prefix,_=>null});
        Production.GatewayStartupOptions Options()=>new(Security(),Production.GatewayIdentity.FromEnvironment(name=>name==Production.GatewayIdentity.GatewayIdVariable?"gateway-actual":null,"host"),new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis,_redis.GetConnectionString(),prefix),DateTime.UtcNow,manager.Origin,Production.GatewayProgressStartupPath.Remote,0,0,2,wire,new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2),2,zones,RejectSourceRetireConfirmEnqueueForTesting:_=>Interlocked.CompareExchange(ref rejectedConfirm,1,0)==0,ZoneOutboxMaximumActivePlacements:2,GatewayMaximumRegisteredZones:2);
        try
        {
            Assert.NotEqual(authA,authB);
            host=Production.GateWayServer.StartGatewayCore(Options()); first.Connect(host.ClientPort);
            await PumpUntil(()=>first.Connected,host,first,first,zone); first.SendHello();
            await PumpUntil(()=>zone.Commits.Count==1&&first.Accepted.Count==1,host,first,first,zone);
            gatewayapp::ZoneAdmissionCommitted2Packet old=Assert.Single(zone.Commits);
            // Disconnect-first closes the old C2 on the transport loss itself; a fresh authentication arriving
            // meanwhile is refused as SessionRetiring and may register only after the exact confirm.
            first.Disconnect(); await PumpUntil(()=>zone.NormalCloseBegins.Count==1,host,first,first,zone);
            gatewayapp::ZoneNormalCloseBegin2Packet close=Assert.Single(zone.NormalCloseBegins); Assert.Equal(old.AuthSessionId,close.AuthSessionId); Assert.Equal(old.PlacementId,close.PlacementId);
            second.Connect(host.ClientPort); await PumpUntil(()=>second.Connected,host,second,second,zone); second.SendHello();
            await PumpUntil(()=>second.Rejected.Count==1,host,second,second,zone); Assert.Equal("SessionRetiring",second.Rejected[0].Reason);
            Assert.DoesNotContain(authB,wire.SessionAuths); Assert.Single(zone.Commits); Assert.Empty(second.Accepted);
            await PumpUntil(()=>zone.SourceRetires.Count>=1,host,second,second,zone);
            gatewayapp::ZoneSourceRetire2Packet retire=zone.SourceRetires[0]; Assert.Equal(old.AuthSessionId,retire.AuthSessionId); Assert.Equal(old.PlacementId,retire.PlacementId);
            zone.SendInvalidSourceRetireReceipt(retire); await PumpFor(host,second,second,zone,30);
            Assert.Empty(zone.SourceRetireConfirms); Assert.DoesNotContain(authB,wire.SessionAuths);
            zone.SendSourceRetireReceipt(retire,false);
            await PumpUntil(()=>Volatile.Read(ref rejectedConfirm)==1,host,second,second,zone);
            Assert.Empty(zone.SourceRetireConfirms); Assert.DoesNotContain(authB,wire.SessionAuths); Assert.Single(zone.Commits);
            Assert.Equal(1L,await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND state='Closed';"));
            await PumpUntil(()=>zone.SourceRetireConfirms.Count==1,host,second,second,zone);
            zone.SendNormalRetirementApplied(zone.SourceRetireConfirms[0]);
            await PumpUntil(()=>zone.NormalRetirementAppliedReceipts.Count==1,host,second,second,zone);
            second.Rejected.Clear(); second.SendHello();
            await PumpUntil(()=>wire.SessionAuths.Contains(authB)&&zone.Commits.Count==2&&second.Accepted.Count==1,host,second,second,zone);
            Assert.Empty(second.Rejected);
            gatewayapp::ZoneAdmissionCommitted2Packet fresh=zone.Commits[^1]; Assert.Equal(authB,fresh.AuthSessionId); Assert.True(fresh.SessionEpoch>old.SessionEpoch);
            Assert.Equal(1L,await ScalarAsync<long>("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND state='Active';"));
        }
        finally { host?.Dispose(); }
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
    }

    private async Task<NormalSessionResponse> RegisterAsync(HttpClient client, string auth, string claim, long token)
    {
        faultClaims.Add(claim);
        NormalSessionResponse response = await PostAsync<NormalSessionRequest, NormalSessionResponse>(client, "/api/progress/normal/session", new()
        { ProtocolVersion = 2, UserId = User, SessionId = string.Empty, AuthSessionId = auth, ConsumerClaimId = claim, GatewayInstanceId = "gateway-actual", RoutingOwnerFencingToken = token });
        if (faultClaims.Count == 1) _originalClaim = claim; else _lastClaim = claim;
        return response;
    }
    private readonly List<string> faultClaims = []; private string? _originalClaim, _lastClaim;
    private ZonePlacementRequest Placement(NormalSessionResponse r, string auth, string claim, string id) => new()
    { ProtocolVersion = 2, UserId = User, SessionEpoch = r.SessionEpoch, AuthSessionId = auth, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = claim, GatewayInstanceId = "gateway-actual", RoutingOwnerFencingToken = 1, PlacementId = id, ZoneId = "22222222-2222-2222-2222-222222222222", ZoneName = "actual-zone" };
    private NormalProgressCommandEnvelope Envelope(NormalSessionResponse r, string auth, NormalProgressCommand c, long token) => new()
    { ProtocolVersion = 2, UserId = User, SessionEpoch = r.SessionEpoch, AuthSessionId = auth, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = token == 1 ? _originalClaim! : _lastClaim!, GatewayInstanceId = "gateway-actual", RoutingOwnerFencingToken = token, Command = c };
    private static ProgressInvalidationRequest Invalidation(NormalSessionResponse r, string auth, string claim, long token, long revision) => new()
    { ProtocolVersion = 2, UserId = User, SessionEpoch = r.SessionEpoch, AuthSessionId = auth, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = claim, GatewayInstanceId = "gateway-actual", RoutingOwnerFencingToken = token, AckThroughRevision = revision };
    private async Task<T> PostAsync<TRequest, T>(HttpClient client, string path, TRequest request)
    { using HttpResponseMessage response = await client.PostAsJsonAsync(path, request); response.EnsureSuccessStatusCode(); return (await response.Content.ReadFromJsonAsync<T>())!; }
    private async Task<T> ScalarAsync<T>(string sql)
    { await using var c = new NpgsqlConnection(_postgres.GetConnectionString()); await c.OpenAsync(); await using var q = new NpgsqlCommand(sql, c); q.Parameters.AddWithValue("u", User); return (T)(await q.ExecuteScalarAsync())!; }
    private static NetPeer CurrentGatewayZonePeer(string managerId)
    {
        FieldInfo field = typeof(Production.GateWayServer).GetField("ZonesByManagerId", BindingFlags.Static|BindingFlags.NonPublic)!;
        IDictionary zones = (IDictionary)field.GetValue(null)!;
        return Assert.IsType<Production.ZoneConnection>(zones[managerId]).Peer;
    }
    private static int GatherRecoveryEntryCount()
    {
        FieldInfo field = typeof(Production.GateWayServer).GetField("_gatherPermitRecovery", BindingFlags.Static|BindingFlags.NonPublic)!;
        object coordinator = Assert.IsAssignableFrom<object>(field.GetValue(null));
        PropertyInfo count = coordinator.GetType().GetProperty("Count", BindingFlags.Instance|BindingFlags.NonPublic)!;
        return Assert.IsType<int>(count.GetValue(coordinator));
    }
    private static int FillGatewayControlQueue(NetPeer peer)
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        for (int index=0;index<256 && peer.GetPacketsCountInReliableQueue(NetChannels.Control,true)<64;index++)
        {
            writer.Reset();
            processor.Write(writer,new gatewayapp::ZoneInitialAdmissionCancel2Packet { SessionId=new string('Q',8192)+index });
            peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
        }
        int count=peer.GetPacketsCountInReliableQueue(NetChannels.Control,true);
        Assert.True(count>=64);
        return count;
    }
    private static int FreePort() { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
    private static string ProgressServerDll() => Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == "ProgressServerDll").Value!;
    private async Task WaitForHealthAsync() { using var c = new HttpClient { BaseAddress = _origin, Timeout = TimeSpan.FromMilliseconds(250) }; c.DefaultRequestHeaders.Add("X-Progress-Secret", _secret); for (int i = 0; i < 200; i++) { if (_progress!.HasExited) throw new InvalidOperationException("Progress child exited."); try { if ((await c.GetAsync("health")).IsSuccessStatusCode) return; } catch (HttpRequestException) { } catch (TaskCanceledException) { } await Task.Delay(50); } throw new TimeoutException("Progress child did not become ready."); }
    private static async Task SeedCanonicalReadyAsync(string connection) { await using var c = new NpgsqlConnection(connection); await c.OpenAsync(); await using var t = await c.BeginTransactionAsync(); await using (var q = new NpgsqlCommand(ProgressCanonicalSchema.V6.FullSql + ProgressCutoverSchema.Sql, c, t)) await q.ExecuteNonQueryAsync(); const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"; await using (var q = new NpgsqlCommand($"INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,6,'{ProgressCanonicalSchema.V6.ExpectedFingerprint}',16); INSERT INTO trade_proof.service_state(id,generation) VALUES(1,0); UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256='{hash}' WHERE id=1; INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,'33333333-3333-3333-3333-333333333333','Completed','{hash}','{hash}','{hash}');", c, t)) await q.ExecuteNonQueryAsync(); await t.CommitAsync(); }
    private sealed class DropFirstSwitchResponseHandler : DelegatingHandler
    {
        private int _switchPosts, _eventPosts, _dropped;
        internal int SwitchPosts => Volatile.Read(ref _switchPosts);
        internal int EventPosts => Volatile.Read(ref _eventPosts);
        internal List<string> SwitchBodyHashes { get; } = [];
        internal List<string> EventResponses { get; } = [];
        internal DropFirstSwitchResponseHandler() : base(new SocketsHttpHandler()) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[]? body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (body is not null)
            {
                HttpContent old = request.Content!;
                var replacement = new ByteArrayContent(body);
                foreach (var header in old.Headers) replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
                request.Content = replacement;
                old.Dispose();
            }
            bool switchRequest = request.RequestUri?.AbsolutePath == "/api/progress/placements/switch";
            bool eventRequest = request.RequestUri?.AbsolutePath == "/api/progress/events";
            if (switchRequest)
            {
                Interlocked.Increment(ref _switchPosts);
                lock (SwitchBodyHashes) SwitchBodyHashes.Add(Convert.ToHexString(SHA256.HashData(body!)));
            }
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (eventRequest)
            {
                Interlocked.Increment(ref _eventPosts);
                byte[] responseBody = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                lock (EventResponses) EventResponses.Add(Encoding.UTF8.GetString(responseBody));
                HttpContent old = response.Content;
                var replacement = new ByteArrayContent(responseBody);
                foreach (var header in old.Headers) replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content = replacement;
                old.Dispose();
            }
            if (switchRequest && Interlocked.CompareExchange(ref _dropped, 1, 0) == 0)
            {
                response.Dispose();
                throw new HttpRequestException("actual committed Switch response intentionally unavailable");
            }
            return response;
        }
    }
    private sealed class DropFirstGatherResponseHandler : DelegatingHandler
    {
        private int _dropped, _mutatingPosts, _recordedQueries, _recoveredQueries; internal int DroppedGatherResponses => _dropped;
        private readonly bool _blockRecovered;
        private readonly TaskCompletionSource _recoveredQueryEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseRecoveredQuery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int MutatingPosts => _mutatingPosts; internal int RecordedQueries => _recordedQueries; internal int RecoveredQueries => _recoveredQueries;
        internal Task RecoveredQueryEntered => _recoveredQueryEntered.Task;
        internal List<string> MutatingBodyHashes { get; } = [];
        internal List<RecordedQueryWitness> RecordedQueryWitnesses { get; } = [];
        internal List<string> SnapshotWitnesses { get; } = [];
        internal List<string> SessionAuths { get; } = [];
        public DropFirstGatherResponseHandler(bool blockRecovered = false) : base(new SocketsHttpHandler()) { _blockRecovered = blockRecovered; }
        internal void ReleaseRecoveredQuery() => _releaseRecoveredQuery.TrySetResult();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string? path = request.RequestUri?.AbsolutePath;
            byte[]? body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
            if (body is not null)
            {
                HttpContent old = request.Content!;
                var replacement = new ByteArrayContent(body);
                foreach (var header in old.Headers) replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
                request.Content = replacement;
                old.Dispose();
            }
            if (path == "/api/progress/normal/command")
            {
                Interlocked.Increment(ref _mutatingPosts);
                lock (MutatingBodyHashes) MutatingBodyHashes.Add(Convert.ToHexString(SHA256.HashData(body!)));
            }
            if (path == "/api/progress/normal/session")
            {
                NormalSessionRequest session=JsonSerializer.Deserialize<NormalSessionRequest>(body!,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                lock(SessionAuths) SessionAuths.Add(session.AuthSessionId);
            }
            if (path == "/api/progress/normal/recorded-command")
            {
                Interlocked.Increment(ref _recordedQueries);
                NormalProgressRecordedQueryRequest recorded = JsonSerializer.Deserialize<NormalProgressRecordedQueryRequest>(body!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                lock (RecordedQueryWitnesses) RecordedQueryWitnesses.Add(new(recorded.OriginalConsumerClaimId, recorded.CurrentConsumerClaimId, NormalProgressCommandHash.Compute(recorded.Command)));
            }
            if (path == "/api/progress/normal/recovered-gather")
            {
                Interlocked.Increment(ref _recoveredQueries);
                _recoveredQueryEntered.TrySetResult();
                if (_blockRecovered) await _releaseRecoveredQuery.Task.WaitAsync(ct);
            }
            HttpResponseMessage response = await base.SendAsync(request, ct);
            if (path is "/api/progress/normal/session" or "/api/progress/normal/query")
                await CaptureSnapshotWitnessAsync(path!, response, ct);
            if (path == "/api/progress/normal/command" && Interlocked.CompareExchange(ref _dropped, 1, 0) == 0)
            { response.Dispose(); throw new HttpRequestException("actual committed Gather response intentionally unavailable"); }
            return response;
        }
        private async Task CaptureSnapshotWitnessAsync(string path, HttpResponseMessage response, CancellationToken ct)
        {
            if (response.Content is null) return;
            byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);
            HttpContent old = response.Content;
            var replacement = new ByteArrayContent(bytes);
            foreach (var header in old.Headers) replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Content = replacement;
            old.Dispose();
            using JsonDocument document = JsonDocument.Parse(bytes);
            JsonElement root = document.RootElement;
            if (!TryGetPropertyIgnoreCase(root, "player", out JsonElement player) || player.ValueKind == JsonValueKind.Null)
                return;
            long revision = player.TryGetProperty("progressRevision", out JsonElement camelRevision)
                ? camelRevision.GetInt64()
                : player.TryGetProperty("ProgressRevision", out JsonElement pascalRevision) ? pascalRevision.GetInt64() : -1;
            lock (SnapshotWitnesses) SnapshotWitnesses.Add(path + ":r" + revision + ":" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(player))));
        }

        private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
        {
            foreach (JsonProperty property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
            value = default; return false;
        }
    }

    private sealed record RecordedQueryWitness(string OriginalConsumerClaimId, string CurrentConsumerClaimId, string CommandInputHash);

    private sealed class CountingZoneManagerClient : Production.IZoneManagerGatewayClient, IDisposable
    {
        private readonly Production.GrpcZoneManagerGatewayClient _inner;
        private readonly gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo? _fixedInitialZone;
        internal int GetZoneCalls { get; private set; }
        internal int TopologyCalls { get; private set; }
        internal CountingZoneManagerClient(Uri origin, gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo? fixedInitialZone = null)
        {
            GrpcChannel channel = GrpcChannel.ForAddress(origin, new GrpcChannelOptions
            {
                HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
                HttpVersion = HttpVersion.Version11,
                HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            });
            _inner = new Production.GrpcZoneManagerGatewayClient(channel,
                new gatewayapp::GatewayServer.ZoneManager.V1.GatewayAndZoneManager.GatewayAndZoneManagerClient(channel));
            _fixedInitialZone = fixedInitialZone;
        }
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply> GetZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.GetZoneRequest request, Metadata headers, DateTime deadline)
        {
            GetZoneCalls++;
            return _fixedInitialZone is null
                ? _inner.GetZoneAsync(request, headers, deadline)
                : Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply
                {
                    Found = true,
                    Zone = Clone(_fixedInitialZone),
                });
        }
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyRequest request, DateTime deadline)
        { TopologyCalls++; return _inner.GetRuntimeZoneTopologyAsync(request, deadline); }
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply> ReleaseZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneRequest request, Metadata headers) => _inner.ReleaseZoneAsync(request, headers);
        public void Dispose() => _inner.Dispose();
    }

    private static async Task PumpUntil(Func<bool> condition, Production.GatewayRunHandle host, GatewayZoneEventActualHostAcceptanceTests.AdmissionClient first, GatewayZoneEventActualHostAcceptanceTests.AdmissionClient second,
        GatewayZoneEventActualHostAcceptanceTests.ZonePeer zone, Func<string>? extra = null)
    {
        var budget = Stopwatch.StartNew();
        while (budget.Elapsed < TimeSpan.FromSeconds(8) && !condition())
        {
            first.Poll(); second.Poll(); zone.Poll(); host.Tick(); await Task.Delay(1);
        }
        Assert.True(condition(), $"Gateway/Zone actual Gather acceptance timed out: registered={zone.Registered}, commits={zone.Commits.Count}, commitPlacements={zone.Commits.Select(x => x.PlacementId).Distinct().Count()}, permits={zone.GatherPermitRequests.Count}, releases={zone.GatherPermitReleases.Count}, close={zone.NormalCloseBegins.Count}, retire={zone.SourceRetires.Count}, confirm={zone.SourceRetireConfirms.Count}, firstConnected={first.Connected}, firstFrames={first.ReceivedOrder.Count}, secondConnected={second.Connected}, secondDisconnect={string.Join(',', second.DisconnectReasons)}, secondDatagrams={second.ReceivedDatagrams}, secondAccepted={second.Accepted.Count}, secondRejected={string.Join(',', second.Rejected.Select(x => x.Reason))}, secondBegin={second.BatchBegins.Count}, secondEnd={second.BatchEnds.Count}, secondTerminal={second.Terminals.Count}, secondFrames={second.ReceivedOrder.Count}, admission={host.LastRemoteAdmissionOutcome}, extra={extra?.Invoke()}.");
    }
    private static async Task PumpFor(Production.GatewayRunHandle host, GatewayZoneEventActualHostAcceptanceTests.AdmissionClient first, GatewayZoneEventActualHostAcceptanceTests.AdmissionClient second, GatewayZoneEventActualHostAcceptanceTests.ZonePeer zone, int cycles)
    { for(int i=0;i<cycles;i++){first.Poll();second.Poll();zone.Poll();host.Tick();await Task.Delay(2);} }

    private static async Task PumpTransferUntil(Func<bool> condition, Production.GatewayRunHandle host,
        GatewayZoneEventActualHostAcceptanceTests.AdmissionClient client,
        GatewayZoneEventActualHostAcceptanceTests.ZonePeer source,
        GatewayZoneEventActualHostAcceptanceTests.ZonePeer destination, Func<string>? extra = null)
    {
        var budget = Stopwatch.StartNew();
        while (budget.Elapsed < TimeSpan.FromSeconds(12) && !condition())
        {
            client.Poll(); source.Poll(); destination.Poll(); host.Tick(); await Task.Delay(1);
        }
        Assert.True(condition(), $"Gateway/Zone actual Transfer acceptance timed out: sourceRegistered={source.Registered}, destinationRegistered={destination.Registered}, destinationJoins={destination.ClientJoins.Count}, handoffs={destination.TransferHandoffs.Count}, begins={source.TransferDrainBegins.Count}, commits={destination.TransferCommits.Count}, retires={source.SourceRetires.Count}, confirms={source.SourceRetireConfirms.Count}, extra={extra?.Invoke()}.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var budget = Stopwatch.StartNew();
        while (budget.Elapsed < TimeSpan.FromSeconds(8) && !condition()) await Task.Delay(10);
        Assert.True(condition(), "The bounded recovery cleanup condition did not become true.");
    }

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
}
