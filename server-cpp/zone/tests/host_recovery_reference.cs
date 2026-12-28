using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Auth.V1;
using Npgsql;
using Seamless.Admin;
namespace Seamless.E2ETests;

// SIGKILL just as the actual source host receives its source-retirement request after Gateway records the switch.
// gdb controls timing, so there is no production kill switch or change to packet ordering.
public sealed class NativeSwitchRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KilledSourceRecoversHistoricalSwitchWithoutClosingActiveDestination(bool takeover)
    {
        using var cluster = TestCluster.Start();
        var backend =
            (RemoteProgressBackend) typeof(TestCluster)
                .GetField("_backend", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cluster)!;
        var root = Directory.CreateTempSubdirectory("native-switch-");
        var sourceRoot = Directory.CreateDirectory(Path.Combine(root.FullName, "source"));
        var destRoot = Directory.CreateDirectory(Path.Combine(root.FullName, "destination"));
        int portA = TestPaths.FreeUdpPort(), portB = TestPaths.FreeUdpPort(), metricsA = TestPaths.FreeTcpPort(),
            metricsB = TestPaths.FreeTcpPort();
        var sources = new List<Process>();
        var marker = Path.Combine(root.FullName, "observed-source-retire-request");
        var gdb = Path.Combine(root.FullName, "break.gdb");
        File.WriteAllText(
            gdb,
            "set pagination off\nset confirm off\nbreak " +
                "seamless::zone::PlacementSourceRetirementCoordinator::request\ncommands\nsilent\npython open('" +
                marker +
                "','w').close(); __import__('os').kill(gdb.selected_inferior().pid,9)\ncontinue\nend\nrun\n");
        var trace = Path.Combine(root.FullName, "recovery-steps");
        var resume = Path.Combine(root.FullName, "resume");
        var debug = Path.Combine(root.FullName, "restart.gdb");
        string[] steps = { "discover", "bind", "on_owner_binding_reply", "on_claim_ack", "on_lifecycle_command" };
        File.WriteAllText(
            debug,
            "set pagination off\nset confirm off\n" +
                string.Concat(steps.Select(
                    name => "break " + ("seamless::zone::PlacementRecoveryTransportCoordinator::" + name) +
                            "\ncommands\nsilent\npython open('" + trace + "','a').write('" + name + "\\n')\n" +
                            (name == "on_lifecycle_command"
                                 ? "python open('" + trace +
                                       ("','a').write('historical='+str('RecordedSwitchHistorical' in " +
                                        "str(gdb.parse_and_eval('packet')))+'\\n')\n")
                                 : "") +
                            (takeover && name == "on_lifecycle_command"
                                 ? "shell timeout 25 sh -c 'until test -f " + resume + "; do sleep .05; done'\n"
                                 : "") +
                            "disable $_hit_bpnum\ncontinue\nend\n")) +
                "run\n");
        Process StartZone(string name, int port, int metrics, DirectoryInfo storage, bool killOnRetirementRequest)
        {
            string exe = Environment.GetEnvironmentVariable("SEAMLESS_TEST_ZONE_BINARY")!;
            bool tracing = name == "StarterTown";
            var info = new ProcessStartInfo(tracing ? "gdb" : exe) { UseShellExecute = false };
            if (tracing)
                foreach (var arg in new[] { "-q", "-batch", "-x", killOnRetirementRequest ? gdb : debug, "--args",
                                            exe })
                    info.ArgumentList.Add(arg);
            foreach (var arg in new[] { "-worldPack", "/world", "-zoneName", name, "-zonePort", port.ToString(),
                                        "-metricsPort", metrics.ToString(), "-zoneManagerAddress",
                                        cluster.ZoneManagerAddress, "-zoneAdvertiseHost", "127.0.0.1" })
                info.ArgumentList.Add(arg);
            info.Environment["GATEWAY_CONNECTION_KEY"] = cluster.ConnectionKey;
            info.Environment["GATEWAY_SERVER_SECRET"] = cluster.ServerSecret;
            info.Environment["ZONE_TRANSFER_HANDOFF_SECRET"] = Convert.ToBase64String(cluster.ZoneTransferKey);
            info.Environment["ZONE_OUTBOX_STORAGE_ROOT"] = storage.FullName;
            info.Environment["ZONE_OUTBOX_LEASE_ADDRESS"] = cluster.ZoneManagerAddress;
            info.Environment["ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL"] = cluster.ZoneOutboxLeaseActiveSecret;
            info.Environment["ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL"] = cluster.ZoneOutboxLeaseRecoverySecret;
            info.Environment["ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS"] = "8";
            info.Environment["ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS"] = "2";
            info.Environment["ZONE_OUTBOX_MAX_PENDING_EVENTS"] = "8";
            info.Environment["ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES"] = "32768";
            info.Environment["ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS"] = "3600";
            info.Environment["ZONE_OUTBOX_MAX_JOURNAL_BYTES"] = "65536";
            info.Environment["SKILL_CATALOG_PATH"] = Path.Combine(
                Path.GetDirectoryName(TestPaths.ResolveServerDll("GatewayRemoteServerDll"))!, "skills.json");
            var process = Process.Start(info)!;
            sources.Add(process);
            return process;
        }
        try
        {
            var accountClient = cluster.CreateAuthClient();
            using var authChannel = accountClient.Item1;
            var user = accountClient.Item2.Register(
                new RegisterRequest { Username = "switch" + Guid.NewGuid().ToString("N")[..12],
                                      Password = "switch-test-password" });
            Assert.True(user.Success, user.Error);
            cluster.ConfigureAdminUsers(user.UserId);
            using var db = new NpgsqlConnection(backend.PostgresConnectionString);
            db.Open();
            long Count(string table, string clause = "")
            {
                using var cmd = new NpgsqlCommand(
                    "SELECT count(*) FROM trade_proof." + table + " WHERE user_id=@u " + clause, db);
                cmd.Parameters.AddWithValue("u", user.UserId);
                return (long)cmd.ExecuteScalar()!;
            }
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            bool Ready(int port)
            {
                try
                {
                    return http.GetStringAsync($"http://127.0.0.1:{port}/metrics")
                        .GetAwaiter()
                        .GetResult()
                        .Contains("zoneserver_connected_gateways 1\n");
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
                {
                    return false;
                }
            }
            var source = StartZone("StarterTown", portA, metricsA, sourceRoot, true);
            StartZone("StarterTownEast", portB, metricsB, destRoot, false);
            using var client = TestGameClient.Create();
            Assert.True(TestGameClient.WaitFor(() => Ready(metricsA) && Ready(metricsB), TimeSpan.FromSeconds(45)),
                        "Hosts did not register");
            Assert.True(client.StartSession(cluster, user.UserId, user.AuthToken, "StarterTown") ==
                            SessionOutcome.Accepted,
                        client.RejectionReason);
            Assert.True(Count("player_zone_placement") == 1);
            var opts = new JsonSerializerOptions { IncludeFields = true };
            var list = new AdminRequestPacket { RequestId = Guid.NewGuid().ToString("N"),
                                                Operation = AdminOperation.ListZones, PayloadJson = "{}" };
            client.Send(list);
            var result = client.WaitForAdminResult(list.RequestId, TimeSpan.FromSeconds(20));
            Assert.True(result?.Succeeded, result?.ErrorCode);
            var zones = JsonSerializer.Deserialize<AdminZoneListDto>(result!.PayloadJson, opts)!;
            var dest = Assert.Single(zones.Zones, z => z.ZoneName == "StarterTownEast");
            var req =
                new AdminRequestPacket { RequestId = Guid.NewGuid().ToString("N"),
                                         Operation = AdminOperation.TransferPlayer,
                                         TargetZoneName = dest.ZoneName,
                                         TargetZoneInstanceId = dest.ZoneInstanceId,
                                         TargetZoneBootLifecycleId = dest.BootLifecycleId,
                                         PayloadJson = JsonSerializer.Serialize(
                                             new AdminTransferPlayerRequest { SpawnX = 1, SpawnY = 2 }, opts) };
            client.Send(req);
            var routed = client.WaitForAdminResult(req.RequestId, TimeSpan.FromSeconds(30));
            Assert.True(routed?.Succeeded, routed?.ErrorCode);
            Assert.True(
                TestGameClient.WaitFor(() => File.Exists(marker), TimeSpan.FromSeconds(45)),
                $"Source did not receive the retirement request. Placement rows={Count("player_zone_placement")}");
            Assert.True(source.WaitForExit(15000));
            Assert.NotEmpty(Directory.GetFiles(sourceRoot.FullName, "*.lifecycle", SearchOption.AllDirectories));
            var restart = StartZone("StarterTown", portA, metricsA, sourceRoot, false);
            Assert.True(TestGameClient.WaitFor(() => Ready(metricsA), TimeSpan.FromSeconds(45)),
                        "Restart failed to register");
            const string active = "AND state='Active'";
            if (takeover)
            {
                Assert.True(TestGameClient.WaitFor(() => File.Exists(trace) &&
                                                         File.ReadAllLines(trace).Contains("on_lifecycle_command"),
                                                   TimeSpan.FromSeconds(60)),
                            "First owner did not deliver the historical result");
                Assert.Equal(1, Count("player_lifecycle_recovery_claim", "AND recovery_epoch=1"));
                var old = cluster.Gateway;
                var process =
                    (Process) typeof(ServerProcess)
                        .GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(old)!;
                var environment = process.StartInfo.Environment.Where(entry => entry.Value != null)
                                      .ToDictionary(entry => entry.Key, entry => entry.Value!);
                var id = environment["GATEWAY_ID"] + "-takeover";
                environment["GATEWAY_ID"] = id;
                old.Dispose();
                var replacement = ServerProcess.Start("GatewayServer", "GatewayRemoteServerDll", environment);
                typeof(TestCluster)
                    .GetField("_gateway", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(cluster,
                                                                                                    replacement);
                replacement.WaitForOutput("Gateway listening on UDP", TimeSpan.FromSeconds(20));
                File.WriteAllText(resume, "");
                Assert.True(TestGameClient.WaitFor(() => Count("player_lifecycle_recovery_claim",
                                                               "AND recovery_epoch>=2 AND claim_version>=2 AND " +
                                                                   "gateway_instance_id LIKE '%-takeover'") > 0,
                                                   TimeSpan.FromSeconds(75)),
                            "New Gateway did not acquire the durable claim");
            }
            Assert.True(
                TestGameClient.WaitFor(() => Count("player_lifecycle_recovery_claim",
                                                   "AND main_phase='Confirmed' AND operation_intent='Switch'") > 0,
                                       TimeSpan.FromSeconds(75)),
                "Historical Switch did not reach Confirmed");
            Assert.Equal(1, Count("player_zone_placement", active));
            Assert.Equal(1, Count("player_zone_placement", "AND state='Closed'"));
            Assert.Contains("historical=True", File.ReadAllLines(trace));
            Assert.Equal(0, Count("player_lifecycle_recovery_completion"));
            Assert.Equal(1, Count("reward_event_result"));
            Assert.Equal(
                1,
                Count("reward_event_result",
                      "AND event_kind='ZoneVisited' AND event_sequence=1 AND placement_id IN (SELECT " +
                      "placement_id FROM trade_proof.player_zone_placement WHERE user_id=@u AND state='Active')"));
            Assert.Single(Directory.GetFiles(sourceRoot.FullName, "*.lifecycle", SearchOption.AllDirectories));
            Assert.False(restart.HasExited);
        }
        finally
        {
            foreach (var p in sources)
            {
                if (!p.HasExited)
                {
                    p.Kill(true);
                    p.WaitForExit();
                }
                p.Dispose();
            }
            root.Delete(true);
        }
    }
}
