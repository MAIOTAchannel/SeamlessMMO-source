using Auth.V1;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Entity;
using NetworkPackets.Movement;
using NetworkPackets.Combat;
using System.Diagnostics;
using System.Reflection;

namespace Seamless.E2ETests;

public sealed class NativeZoneHostTests
{
    [Theory]
    [InlineData("StarterTown")]
    [InlineData("StarterTownEast")]
    public async Task RemoteJoinAndMovementReturnAnAuthoritativeSnapshot(string zoneName)
    {
        using var cluster = TestCluster.Start();
        var storage = Directory.CreateTempSubdirectory("native-zone-host-");
        int metrics = TestPaths.FreeTcpPort();
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("SEAMLESS_TEST_ZONE_BINARY") ?? "/build/zone-host/normal/zone/seamless-zone") { UseShellExecute = false };
        foreach (var arg in new[] { "-worldPack", "/world", "-zoneName", zoneName, "-zonePort",
            TestPaths.FreeUdpPort().ToString(), "-metricsPort", metrics.ToString(), "-zoneManagerAddress",
            cluster.ZoneManagerAddress, "-zoneAdvertiseHost", "127.0.0.1" }) info.ArgumentList.Add(arg);
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["GATEWAY_CONNECTION_KEY"] = cluster.ConnectionKey,
            ["GATEWAY_SERVER_SECRET"] = cluster.ServerSecret,
            ["ZONE_TRANSFER_HANDOFF_SECRET"] = Convert.ToBase64String(cluster.ZoneTransferKey),
            ["ZONE_OUTBOX_STORAGE_ROOT"] = storage.FullName,
            ["ZONE_OUTBOX_LEASE_ADDRESS"] = cluster.ZoneManagerAddress,
            ["ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL"] = cluster.ZoneOutboxLeaseActiveSecret,
            ["ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL"] = cluster.ZoneOutboxLeaseRecoverySecret,
            ["ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS"] = "8", ["ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS"] = "2",
            ["ZONE_OUTBOX_MAX_PENDING_EVENTS"] = "8", ["ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES"] = "32768",
            ["ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS"] = "3600", ["ZONE_OUTBOX_MAX_JOURNAL_BYTES"] = "65536",
            ["SKILL_CATALOG_PATH"] = "/src/backend/gateway/GatewayServer/skills.json"
        }) info.Environment[key] = value;
        using var sdk = new System.Net.HttpListener();
        var sdkPort = TestPaths.FreeTcpPort();
        sdk.Prefixes.Add($"http://localhost:{sdkPort}/");
        sdk.Start();
        var sdkRequests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        async Task ServeSdk()
        {
            try
            {
                while (sdk.IsListening)
                {
                    var ctx = await sdk.GetContextAsync();
                    sdkRequests.Enqueue(ctx.Request.HttpMethod + " " + ctx.Request.Url!.AbsolutePath);
                    ctx.Response.ContentLength64 = 0;
                    ctx.Response.Close();
                }
            }
            catch (System.Net.HttpListenerException) when (!sdk.IsListening) { }
            catch (ObjectDisposedException) when (!sdk.IsListening) { }
        }
        var serving = ServeSdk();
        info.Environment["AGONES_SDK_HTTP_PORT"] = sdkPort.ToString();
        var targetFile = Path.Combine(storage.FullName, "full-targets.json");
        info.Environment["SEAMLESS_FULL_TARGETS_PATH"] = targetFile;
        info.RedirectStandardOutput = true;
        using var zone = Process.Start(info)!;
        var output = zone.StandardOutput.ReadToEndAsync();
        try
        {
            using var http = new HttpClient();
            Assert.True(TestGameClient.WaitFor(() =>
            {
                try { return http.GetStringAsync($"http://127.0.0.1:{metrics}/metrics").GetAwaiter().GetResult()
                    .Contains("zoneserver_connected_gateways 1\n"); }
                catch (HttpRequestException) { return false; }
            }, TimeSpan.FromSeconds(40)), "Gateway did not connect to the registered native host");
            var (channel, auth) = cluster.CreateAuthClient();
            using var authChannel = channel;
            string username = "host" + Guid.NewGuid().ToString("N")[..12];
            string password = Guid.NewGuid().ToString("N");
            Assert.True(auth.Register(new RegisterRequest { Username = username, Password = password }).Success);
            var login = auth.Login(new LoginRequest { Username = username, Password = password });
            Assert.True(login.Success);
            File.WriteAllText(targetFile, System.Text.Json.JsonSerializer.Serialize(new
            {
                targets = new[] { new { playerId = login.UserId, expiresAtUtc = DateTime.UtcNow.AddHours(1) } }
            }));
            using var client = TestGameClient.Create();
            client.EnableWorldInterest = true;
            var outcome = client.StartSession(cluster, login.UserId, login.AuthToken, zoneName); Assert.True(outcome == SessionOutcome.Accepted, $"{outcome} {client.RejectionReason}");
            var processor = new NetPacketProcessor();
            SpawnEntityPacket? owner = null;
            processor.SubscribeReusable<SpawnEntityPacket>(p => { if (p.IsOwner) owner = new SpawnEntityPacket { EntityId = p.EntityId, X = p.X, Y = p.Y, Z = p.Z, IsOwner = true }; });
            var spawnWriter = new NetDataWriter(); processor.Write(spawnWriter, new SpawnEntityPacket()); var spawnHeader = spawnWriter.CopyData()[..sizeof(ulong)];
            Assert.True(TestGameClient.WaitFor(() =>
            {
                foreach (var data in client.GameplayPayloads.Where(p => p.AsSpan().StartsWith(spawnHeader)))
                    processor.ReadAllPackets(new NetDataReader(data));
                return owner != null;
            }));
            // TestGameClient exposes Send on the control channel only. Match the LoadBot gameplay transport.
            var peer = (NetPeer)typeof(TestGameClient).GetField("_serverPeer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client)!;
            var writer = new NetDataWriter();
            processor.Write(writer, new MoveInputPacket { EntityId = owner!.EntityId, InputX = 1 });
            bool moved = false;
            processor.SubscribeReusable<MoveUpdatePacket>(p =>
            {
                if (p.EntityId == owner.EntityId && p.SnapshotSequence > 0 && p.PositionX > owner.X + .02f && p.velocityX > 0)
                    moved = true;
            });
            Assert.True(TestGameClient.WaitFor(() =>
            {
                peer.Send(writer, 0, DeliveryMethod.Unreliable);
                foreach (var data in client.MovementSnapshots) processor.ReadAllPackets(new NetDataReader(data));
                return moved;
            }, TimeSpan.FromSeconds(10)), "No advancing snapshot for owned entity after movement input");
            var accepted = new HashSet<int>();
            processor.SubscribeReusable<CombatActionAcceptedPacket>(p =>
            {
                if (p.EntityId == owner.EntityId && p.DirX > .99f) accepted.Add(p.ActionKind);
            });
            var actionHeader = new NetDataWriter();
            processor.Write(actionHeader, new CombatActionAcceptedPacket());
            var actionPrefix = actionHeader.CopyData()[..sizeof(ulong)];
            var requests = new NetDataWriter();
            processor.Write(requests, new AttackRequestPacket { EntityId = owner.EntityId, DirX = 1 });
            processor.Write(requests, new DodgeRequestPacket { EntityId = owner.EntityId, DirX = 1 });
            peer.Send(requests, 0, DeliveryMethod.ReliableOrdered);
            Assert.True(TestGameClient.WaitFor(() =>
            {
                foreach (var data in client.GameplayPayloads.Where(p => p.AsSpan().StartsWith(actionPrefix)))
                    processor.ReadAllPackets(new NetDataReader(data));
                return accepted.Contains((int)CombatActionKind.Attack) && accepted.Contains((int)CombatActionKind.Dodge);
            }, TimeSpan.FromSeconds(10)), "Owner did not receive both accepted combat actions");
            if (zoneName == "StarterTown")
            {
                // Gateway starts the client cooldown only on a successful Zone ExecuteSkillResult.
                Assert.True(TestGameClient.WaitFor(() => client.Level == 1, TimeSpan.FromSeconds(10)));
                client.Send(new SkillUseRequestPacket { SkillId = "skill_power_strike" });
                Assert.True(TestGameClient.WaitFor(() => client.SkillStates.Any(skill =>
                    skill.SkillId == "skill_power_strike" && skill.RemainingCooldownSeconds > 0f),
                    TimeSpan.FromSeconds(10)), "Zone skill result did not confirm the client cooldown");
            }
            if (zoneName == "StarterTownEast")
            {
                // The East pack places the meadow slime spawner at the player spawn marker.
                // Read positions from the server so this check is independent of Unity's RNG.
                var live = new Dictionary<int,(float X,float Z)>();
                var enemies = new HashSet<int>();
                var zeroHealth = new HashSet<int>();
                var deathNotice = new HashSet<int>();
                var dead = new HashSet<int>();
                var packets = new NetPacketProcessor();
                packets.SubscribeReusable<SpawnEntityPacket>(p => {
                    live[p.EntityId]=(p.X,p.Z);
                    if (!p.IsOwner && p.EntityType == "Entity/StarterTownSlime")
                        enemies.Add(p.EntityId);
                });
                packets.SubscribeReusable<MoveUpdatePacket>(p => live[p.EntityId]=(p.PositionX,p.PositionZ));
                packets.SubscribeReusable<EntityDamagedPacket>(p => {
                    if (p.AttackerEntityId == owner.EntityId && p.Amount > 0 && p.RemainingHealth == 0)
                        zeroHealth.Add(p.EntityId);
                });
                packets.SubscribeReusable<EntityDiedPacket>(p => {
                    if (p.KillerEntityId == owner.EntityId && zeroHealth.Contains(p.EntityId))
                        deathNotice.Add(p.EntityId);
                });
                packets.SubscribeReusable<DespawnEntityPacket>(p => {
                    if (deathNotice.Contains(p.EntityId)) dead.Add(p.EntityId);
                });
                var deathWriter = new NetDataWriter();
                packets.Write(deathWriter, new EntityDiedPacket());
                var deathHeader = deathWriter.CopyData()[..sizeof(ulong)];
                var despawnWriter = new NetDataWriter();
                packets.Write(despawnWriter, new DespawnEntityPacket());
                var despawnHeader = despawnWriter.CopyData()[..sizeof(ulong)];
                var healthWriter=new NetDataWriter();
                packets.Write(healthWriter,new EntityDamagedPacket());
                var healthHeader=healthWriter.CopyData()[..sizeof(ulong)];
                int payloads=0,snapshots=0;
                var limit=Stopwatch.StartNew();
                while(limit.Elapsed < TimeSpan.FromSeconds(35) && !enemies.Overlaps(dead))
                {
                    var received=client.GameplayPayloads;
                    for(;payloads<received.Count;++payloads)
                    {
                        byte[] data=received[payloads];
                        if(data.AsSpan().StartsWith(spawnHeader) || data.AsSpan().StartsWith(healthHeader) ||
                           data.AsSpan().StartsWith(deathHeader) || data.AsSpan().StartsWith(despawnHeader))
                            packets.ReadAllPackets(new NetDataReader(data));
                    }
                    var movements=client.MovementSnapshots;
                    for(;snapshots<movements.Count;++snapshots) packets.ReadAllPackets(new NetDataReader(movements[snapshots]));
                    if(live.TryGetValue(owner.EntityId,out var position) && enemies.Count>0)
                    {
                        int target=enemies.OrderBy(id=>MathF.Pow(live[id].X-position.X,2)+MathF.Pow(live[id].Z-position.Z,2)).First();
                        float x=live[target].X-position.X,z=live[target].Z-position.Z;
                        float distance=MathF.Sqrt(x*x+z*z);
                        if(distance>0){x/=distance;z/=distance;}else{z=1;}
                        var next=new NetDataWriter();
                        packets.Write(next,new MoveInputPacket { EntityId=owner.EntityId,InputX=distance>1.2f?x:0,InputY=distance>1.2f?z:0 });
                        packets.Write(next,new AttackRequestPacket { EntityId=owner.EntityId,DirX=x,DirZ=z });
                        peer.Send(next,0,DeliveryMethod.ReliableOrdered);
                    }
                    await Task.Delay(90);
                }
                Assert.True(enemies.Overlaps(dead), $"No durable enemy death after {enemies.Count} visible enemies, {snapshots} snapshots");
            }
            Assert.True(TestGameClient.WaitFor(() => sdkRequests.Contains("POST /ready") &&
                sdkRequests.Contains("POST /health"), TimeSpan.FromSeconds(10)));
            // Full-targets polls every five seconds while the session is still active.
            await Task.Delay(TimeSpan.FromSeconds(6));
        }
        finally
        {
            if (!zone.HasExited) Process.Start("kill", $"-TERM {zone.Id}")!.WaitForExit();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70));
            try { await zone.WaitForExitAsync(deadline.Token); }
            finally { if (!zone.HasExited) { zone.Kill(); await zone.WaitForExitAsync(); } storage.Delete(true); sdk.Stop(); await serving; }
        }
        Assert.Equal(0, zone.ExitCode);
        Assert.Contains("POST /shutdown", sdkRequests);
        var log = await output;
        Assert.Contains("management.full_targets_changed", log);
        Assert.Contains("Zone.TickPosition", log);
        if (zoneName == "StarterTownEast")
        {
            Assert.Contains("Combat.Damage", log);
            Assert.Contains("Combat.Death", log);
        }
    }
}
