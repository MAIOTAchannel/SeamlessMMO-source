extern alias gatewayapp;

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using LiteNetLib;
using LiteNetLib.Utils;
using Npgsql;
using Seamless.Gameplay;
using Seamless.Progress;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace GatewayServer.Tests;

using Production = gatewayapp::GatewayServer;
using HostFixture = GatewayZoneEventActualHostAcceptanceTests;

/// <summary>
/// Actual Gateway UDP and Progress HTTP/PostgreSQL coverage for the StarterTown Stage6 relogin that failed on
/// 2026-10-02: after a normal disconnect emptied all four zones, every fresh login was refused as SessionRejected.
/// The Zone peers are protocol emulators; a zone counts as empty once it has sent the source-retire receipt.
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class StarterTownStage6ReloginActualHostTests : IAsyncLifetime
{
    private const int UsersPerZone = 2;
    private static readonly (string ManagerId, string Name, int RoutingId)[] Zones =
    [
        ("61616161-6161-6161-6161-616161616161", "StarterTown", 31),
        ("62626262-6262-6262-6262-626262626262", "StarterTownEast", 32),
        ("63636363-6363-6363-6363-636363636363", "StarterTownWest", 33),
        ("64646464-6464-6464-6464-646464646464", "StarterTownSouth", 34),
    ];
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();
    private readonly string _progressSecret = "stage6-progress-" + Guid.NewGuid().ToString("N");
    private readonly string? _previousGameplayFlag = Environment.GetEnvironmentVariable(StarterTownGameplayCatalog.EnableEnvironmentVariable);
    private Process? _progress;
    private Uri? _origin;

    public async Task InitializeAsync()
    {
        Assert.True(DockerAvailability.IsAvailable, "Docker is required for the Stage6 relogin actual-host tests.");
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
    public async Task ActualGatewayUdp_NormalDisconnectEmptiesFourZonesAndFreshSidReloginAdvancesSessionEpoch()
    {
        string prefix = "startertown-stage6-relogin-" + Guid.NewGuid().ToString("N");
        await using var manager = await HostFixture.ZoneManagerHost.StartAsync(_redis.GetConnectionString(), prefix);
        var zones = Zones.Select(z => new HostFixture.ZonePeer(z.ManagerId, z.Name, z.RoutingId, 1)).ToArray();
        var players = Enumerable.Range(0, Zones.Length * UsersPerZone).Select(i => new Player(i)).ToArray();
        var clients = new List<HostFixture.AdmissionClient>();
        Production.GatewayRunHandle? host = null;
        try
        {
            foreach (HostFixture.ZonePeer zone in zones) Assert.True(zone.Start());
            using (var topology = ConnectionMultiplexer.Connect(_redis.GetConnectionString()))
                for (int z = 0; z < Zones.Length; z++)
                    HostFixture.SeedGhostZoneAuthority(topology.GetDatabase(), prefix, Zones[z].ManagerId, Zones[z].Name, Zones[z].RoutingId, zones[z].Port);
            Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => "stage6-auth",
                "GATEWAY_SERVER_SECRET" => HostFixture.ServerSecret, "GATEWAY_CONNECTION_KEY" => HostFixture.ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => _origin!.ToString(),
                "PROGRESS_SERVICE_SECRET" => _progressSecret,
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => HostFixture.ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _redis.GetConnectionString(),
                "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
            });
            var router = new HostFixture.SwitchingZoneManager(ZoneInfo(0, zones));
            int capacity = players.Length * 2;
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-stage6" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _redis.GetConnectionString(), prefix), DateTime.UtcNow,
                manager.Origin, Production.GatewayProgressStartupPath.Remote, 0, 0, 2, null,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: capacity), capacity, router,
                ZoneOutboxMaximumActivePlacements: UsersPerZone * 2, GatewayMaximumRegisteredZones: Zones.Length));
            Production.GatewayRunHandle run = host;
            Task Pump(Func<bool> done, string phase) => PumpUntil(done, phase, run, clients, zones, players);

            // Initial admission: two players in each of the four zones, each recording one canonical class change.
            foreach (Player player in players)
            {
                router.Current = ZoneInfo(player.InitialZone, zones);
                HostFixture.AdmissionClient client = player.Login(clients, run.ClientPort);
                await Pump(() => client.Connected, "first-connect");
                client.SendHello();
                await Pump(() => client.Accepted.Count == 1 && zones[player.InitialZone].Commits.Any(c => c.UserId == player.User), "first-admission");
                Assert.True(run.TryGetSession(player.AuthSessionId, out Production.GatewaySession? session));
                Assert.Equal(1, session!.RemoteProgressConsumer!.Value.SessionEpoch);
                SendControl(client, new gatewayapp::CharacterClassChangeRequestPacket
                {
                    Class = player.Class, ProtocolVersion = 2, CommandEpoch = session.RemoteCommandEpoch,
                    Sequence = session.RemoteNextSequence, ExpectedProgressRevision = session.RemoteProgressSnapshot!.ProgressRevision,
                });
                await Pump(() => client.Terminals.Any(t => t.Operation == "SetCharacterClass"), "first-class");
                Assert.Equal("Ok", client.Terminals.Single(t => t.Operation == "SetCharacterClass").Outcome);
            }
            for (int z = 0; z < Zones.Length; z++) Assert.Equal(UsersPerZone, Placements(zones[z].Commits, c => c.PlacementId));
            foreach (Player player in players)
                Assert.Equal((1L, 1L, (long)player.Class, 1L), await RootAsync(player.User));

            // Normal disconnect of everyone. Each zone does its local leave and receipt, which empties all four zones,
            // but the Gateway still owns the retirement until the zone's Applied arrives.
            foreach (Player player in players) player.Client!.Disconnect();
            await Pump(() => zones.Sum(z => Placements(z.SourceRetireConfirms, c => c.PlacementId)) == players.Length, "four-zones-empty");
            for (int z = 0; z < Zones.Length; z++)
                Assert.Equal(UsersPerZone, Placements(zones[z].SourceRetireConfirms, c => c.PlacementId));

            // This is the 2026-10-02 timing: fresh Auth and Hello right after the zones reported zero players.
            // The Gateway refuses it as SessionRetiring (never another reason) and registers nothing new.
            foreach (Player player in players)
            {
                player.Relogin();
                router.Current = ZoneInfo(player.ReloginZone, zones);
                HostFixture.AdmissionClient client = player.Login(clients, run.ClientPort);
                await Pump(() => client.Connected, "relogin-connect");
                client.SendHello();
                await Pump(() => client.Rejected.Count == 1, "relogin-while-retiring");
                Assert.Equal("SessionRetiring", client.Rejected[0].Reason);
                Assert.Empty(client.Accepted);
            }
            Assert.Equal(players.Length, zones.Sum(z => Placements(z.Commits, c => c.PlacementId)));
            foreach (Player player in players) Assert.Equal((1L, 1L, (long)player.Class, 1L), await RootAsync(player.User));

            foreach (HostFixture.ZonePeer zone in zones)
                foreach (gatewayapp::ZoneSourceRetireConfirm2Packet confirm in zone.SourceRetireConfirms.DistinctBy(c => c.PlacementId).ToArray())
                    zone.SendNormalRetirementApplied(confirm);
            await Pump(() => zones.Sum(z => Placements(z.NormalRetirementAppliedReceipts, r => r.PlacementId)) == players.Length &&
                Production.GateWayServer.GetNormalDisconnectCountsForTests() == (0, 0, 0), "retirement-applied");

            // No residue of the first sessions: no Gateway session, every placement Closed with its final event.
            foreach (Player player in players)
            {
                Assert.False(run.TryGetSession(player.PreviousAuthSessionId!, out _));
                Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND state<>'Closed';", player.User));
                Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND final_event_sequence IS NULL;", player.User));
            }

            // The client resends Hello after SessionRetiring; now every player registers with the new SID.
            foreach (Player player in players)
            {
                router.Current = ZoneInfo(player.ReloginZone, zones);
                HostFixture.AdmissionClient client = player.Client!;
                client.Rejected.Clear();
                client.SendHello();
                await Pump(() => client.Accepted.Count == 1 || client.Rejected.Count > 0, "relogin-admission");
                Assert.Empty(client.Rejected);
                await Pump(() => zones[player.ReloginZone].Commits.Any(c => c.AuthSessionId == player.AuthSessionId), "relogin-commit");
            }

            // Session epoch advanced, ownership is the new SID in the zone that admitted it, and the class survived.
            for (int z = 0; z < Zones.Length; z++)
                Assert.Equal(UsersPerZone * 2, Placements(zones[z].Commits, c => c.PlacementId));
            foreach (Player player in players)
            {
                // The Gateway resends a commit until its receipt, so the same placement may be observed more than once.
                Assert.Equal(1, Placements(zones[player.ReloginZone].Commits.Where(c => c.AuthSessionId == player.AuthSessionId), c => c.PlacementId));
                gatewayapp::ZoneAdmissionCommitted2Packet commit = zones[player.ReloginZone].Commits.First(c => c.AuthSessionId == player.AuthSessionId);
                Assert.Equal(player.User, commit.UserId);
                Assert.Equal(2, commit.SessionEpoch);
                Assert.Equal(Zones[player.ReloginZone].ManagerId, commit.ZoneId);
                Assert.True(run.TryGetSession(player.AuthSessionId, out Production.GatewaySession? session));
                Assert.Equal(2, session!.RemoteProgressConsumer!.Value.SessionEpoch);
                Assert.Equal(player.AuthSessionId, session.RemoteProgressConsumer!.Value.AuthSessionId);
                Assert.Equal(Zones[player.ReloginZone].ManagerId, session.CurrentZoneManagerId);
                Assert.Equal(1, session.RemoteProgressSnapshot!.ProgressRevision);
                Assert.Equal((2L, 1L, (long)player.Class, 1L), await RootAsync(player.User));
                Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND state='Active' AND session_epoch=2 AND zone_id='{Zones[player.ReloginZone].ManagerId}';", player.User));
                Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@u AND state<>'Closed';", player.User));
            }
            Assert.Equal((0, 0, 0), Production.GateWayServer.GetNormalDisconnectCountsForTests());
        }
        finally
        {
            host?.Dispose();
            foreach (HostFixture.AdmissionClient client in clients) client.Dispose();
            foreach (HostFixture.ZonePeer zone in zones) zone.Dispose();
        }
    }

    private sealed class Player(int index)
    {
        internal string User { get; } = $"stage6-relogin-{index}";
        internal int InitialZone { get; } = index % Zones.Length;
        // Relogin into the next zone so ownership has to move rather than reuse the closed placement's zone.
        internal int ReloginZone => (InitialZone + 1) % Zones.Length;
        internal int Class { get; } = 1 + index % 3;
        internal string AuthSessionId { get; private set; } = Guid.NewGuid().ToString("D");
        internal string? PreviousAuthSessionId { get; private set; }
        internal HostFixture.AdmissionClient? Client { get; private set; }

        internal void Relogin()
        {
            PreviousAuthSessionId = AuthSessionId;
            AuthSessionId = Guid.NewGuid().ToString("D");
        }

        internal HostFixture.AdmissionClient Login(List<HostFixture.AdmissionClient> clients, int port)
        {
            Client = new HostFixture.AdmissionClient(User, AuthSessionId, "stage6-auth", observePackets: true);
            Assert.True(Client.Start());
            clients.Add(Client);
            Client.Connect(port);
            return Client;
        }
    }

    private static void SendControl<T>(HostFixture.AdmissionClient client, T packet) where T : class, new()
    {
        // The acceptance client exposes no class-change sender; its own peer and serializer are reused, as in Stage4.
        Type type = typeof(HostFixture.AdmissionClient);
        NetPeer peer = (NetPeer)type.GetField("_peer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        NetPacketProcessor processor = (NetPacketProcessor)type.GetField("_processor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
    }

    private static int Placements<T>(IEnumerable<T> packets, Func<T, string> placement) => packets.Select(placement).Distinct(StringComparer.Ordinal).Count();

    private static gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo ZoneInfo(int zone, HostFixture.ZonePeer[] peers) =>
        new() { ZoneId = Zones[zone].ManagerId, ZoneName = Zones[zone].Name, Ip = "127.0.0.1", Port = peers[zone].Port };

    private async Task<(long SessionEpoch, long Revision, long CharacterClass, long CommandEpoch)> RootAsync(string user)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand(
            "SELECT r.session_epoch, r.progress_revision, s.character_class, r.current_command_epoch FROM trade_proof.player_root r " +
            "JOIN trade_proof.player_status s ON s.user_id=r.user_id WHERE r.user_id=@u;", connection);
        query.Parameters.AddWithValue("u", user);
        await using NpgsqlDataReader reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        // A relogin issues a new command epoch, so only its presence is part of the comparison.
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt16(2), reader.IsDBNull(3) ? 0 : 1);
    }

    private async Task<long> ScalarAsync(string sql, string user)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand(sql, connection);
        query.Parameters.AddWithValue("u", user);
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

    private static async Task PumpUntil(Func<bool> predicate, string phase, Production.GatewayRunHandle host,
        List<HostFixture.AdmissionClient> clients, HostFixture.ZonePeer[] zones, Player[] players)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate() && timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            foreach (HostFixture.AdmissionClient client in clients) client.Poll();
            foreach (HostFixture.ZonePeer zone in zones) zone.Poll();
            host.Tick();
            await Task.Delay(1);
        }
        Assert.True(predicate(), $"Stage6 relogin timeout at {phase}: " +
            $"commits=[{string.Join(',', zones.Select(z => z.Commits.Count))}], close=[{string.Join(',', zones.Select(z => z.NormalCloseBegins.Count))}], " +
            $"retire=[{string.Join(',', zones.Select(z => z.SourceRetires.Count))}], confirm=[{string.Join(',', zones.Select(z => z.SourceRetireConfirms.Count))}], " +
            $"applied=[{string.Join(',', zones.Select(z => z.NormalRetirementAppliedReceipts.Count))}], " +
            $"rejected=[{string.Join(',', players.Select(p => p.Client?.Rejected.LastOrDefault()?.Reason ?? "-"))}], " +
            $"disconnect={Production.GateWayServer.GetNormalDisconnectCountsForTests()}, admission={host.LastRemoteAdmissionOutcome}.");
    }
}
