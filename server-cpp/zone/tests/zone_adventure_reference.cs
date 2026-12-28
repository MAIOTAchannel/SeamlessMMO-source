using Auth.V1;
using LiteNetLib.Utils;
using LiteNetLib;
using NetworkPackets.Movement;
using NetworkPackets.Combat;
using System.Collections.Concurrent;
using System.Reflection;
using NetworkPackets.Entity;
using System.Diagnostics;

namespace Seamless.E2ETests;

public sealed class NativeAdventureHostTests
{
    [Fact]
    public async Task CurrentZoneVerifiesGatherAndPublishesTransferredNpc()
    {
        const string zoneName = "AdventureTrailGrassland";
        using var cluster = TestCluster.Start();
        using var source = FakeZoneServer.Start(cluster, "AdventureTrailVillage", zoneIntId: 11);
        var storage = Directory.CreateTempSubdirectory("native-adventure-");
        using var http = new HttpClient();
        using var registrarProxy = new System.Net.HttpListener();
        var proxyAddress = $"http://127.0.0.1:{TestPaths.FreeTcpPort()}";
        registrarProxy.Prefixes.Add(proxyAddress + "/");
        registrarProxy.Start();
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proxyCancel = new CancellationTokenSource();
        var (sourceChannel, sourceAuth) = cluster.CreateAuthClient();
        using var sourceAuthChannel = sourceChannel;
        var sourceUser = "src" + Guid.NewGuid().ToString("N")[..12];
        var sourcePassword = Guid.NewGuid().ToString("N");
        Assert.True(sourceAuth.Register(new RegisterRequest { Username = sourceUser, Password = sourcePassword }).Success);
        var sourceLogin = sourceAuth.Login(new LoginRequest { Username = sourceUser, Password = sourcePassword });
        using var sourceClient = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, sourceClient.StartSession(cluster, sourceLogin.UserId, sourceLogin.AuthToken, source.ZoneName));
        Assert.True(source.WaitForJoin(sourceClient.SessionId, TimeSpan.FromSeconds(20)));
        var metrics = TestPaths.FreeTcpPort();
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("SEAMLESS_TEST_ZONE_BINARY")!)
            { UseShellExecute = false };
        foreach (var arg in new[] { "-worldPack", "/adventure", "-zoneName", zoneName, "-zonePort",
            TestPaths.FreeUdpPort().ToString(), "-metricsPort", metrics.ToString(), "-zoneManagerAddress",
            proxyAddress, "-zoneAdvertiseHost", "127.0.0.1" }) info.ArgumentList.Add(arg);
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
        using var zone = Process.Start(info)!;
        void Signal(string signal) {
            using var process = Process.Start("kill", $"-{signal} {zone.Id}")!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        async Task Proxy() {
            while (!proxyCancel.IsCancellationRequested) {
                var context = await registrarProxy.GetContextAsync().WaitAsync(proxyCancel.Token);
                bool first = !registered.Task.IsCompleted && context.Request.Url!.AbsolutePath.EndsWith("/Register");
                if (first) Signal("STOP");
                using var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod),
                    cluster.ZoneManagerAddress + context.Request.RawUrl);
                if (context.Request.HasEntityBody) {
                    using var bytes = new MemoryStream();
                    await context.Request.InputStream.CopyToAsync(bytes);
                    request.Content = new ByteArrayContent(bytes.ToArray());
                    request.Content.Headers.TryAddWithoutValidation("Content-Type", context.Request.ContentType);
                }
                foreach (var key in new[] { "zone-id", "Accept", "x-grpc-web" })
                    if (context.Request.Headers[key] is string value) request.Headers.TryAddWithoutValidation(key, value);
                using var reply = await http.SendAsync(request, proxyCancel.Token);
                context.Response.StatusCode = (int)reply.StatusCode;
                context.Response.ContentType = reply.Content.Headers.ContentType?.ToString();
                var result = await reply.Content.ReadAsByteArrayAsync();
                context.Response.ContentLength64 = result.Length;
                await context.Response.OutputStream.WriteAsync(result);
                context.Response.Close();
                if (first) registered.SetResult();
            }
        }
        var forwarding = Proxy();
        try
        {
            await registered.Task.WaitAsync(TimeSpan.FromSeconds(60));
            long QueryCount() {
                var text = http.GetStringAsync($"http://127.0.0.1:{cluster.GatewayMetricsPort}/metrics").GetAwaiter().GetResult();
                var line = text.Split('\n').FirstOrDefault(l => l.StartsWith("gateway_zonemanager_getzone_duration_seconds_count{") && l.Contains("\"async\""));
                return line == null ? 0 : long.Parse(line.Split(' ').Last());
            }
            // A registered endpoint whose UDP owner is stopped forces both lookups down the cold path.
            var queries = QueryCount();
            source.RequestTransfer(sourceClient.SessionId, zoneName, isPrewarm: true);
            Assert.True(TestGameClient.WaitFor(() => QueryCount() > queries), "Prewarm did not resolve the stopped zone");
            queries = QueryCount();
            source.SendNpcTransfer(zoneName, "Entity/Player", 152.96f, 2.3f, -106.49f, 0, 0, 0);
            Assert.True(TestGameClient.WaitFor(() => QueryCount() > queries), "NPC did not resolve the stopped zone");
            Signal("CONT");
            Assert.True(TestGameClient.WaitFor(() => {
                if (zone.HasExited) throw new InvalidOperationException($"Zone exited {zone.ExitCode}");
                try { return http.GetStringAsync($"http://127.0.0.1:{metrics}/metrics").GetAwaiter().GetResult()
                    .Contains("zoneserver_connected_gateways 1\n"); }
                catch (HttpRequestException) { return false; }
            }, TimeSpan.FromSeconds(60)), "Native Grassland did not register");
            var (channel, auth) = cluster.CreateAuthClient();
            using var authChannel = channel;
            var user = "adv" + Guid.NewGuid().ToString("N")[..12];
            var password = Guid.NewGuid().ToString("N");
            Assert.True(auth.Register(new RegisterRequest { Username = user, Password = password }).Success);
            var login = auth.Login(new LoginRequest { Username = user, Password = password });
            Assert.True(login.Success);
            using var client = TestGameClient.Create();
            client.EnableWorldInterest = true;
            var outcome = client.StartSession(cluster, login.UserId, login.AuthToken, zoneName);
            Assert.True(outcome == SessionOutcome.Accepted, $"{outcome}: {client.RejectionReason}");
            Assert.True(TestGameClient.WaitFor(() => client.AdventurePermits.Any(p => p.IsAdventureMode)));
            var spawn = new NetPacketProcessor();
            var writer = new NetDataWriter();
            spawn.Write(writer, new SpawnEntityPacket());
            var header = writer.CopyData()[..sizeof(ulong)];
            bool coldNpc = false;
            bool ownerSpawned = false;
            int ownerId = -1;
            float ownerX = 0, ownerZ = 0;
            var seen = new HashSet<int>();
            spawn.SubscribeReusable<SpawnEntityPacket>(p => {
                if (!p.IsOwner && p.EntityType == "Entity/Player" && p.EntityId >> 24 == 12) coldNpc = true;
                if (p.IsOwner) { ownerSpawned = true; ownerId = p.EntityId; ownerX = p.X; ownerZ = p.Z; }
                if (p.EntityType == "Entity/Enemy01" && !p.IsOwner) seen.Add(p.EntityId);
            });
            void ReadSpawns() {
                foreach (var data in client.GameplayPayloads.Where(p => p.AsSpan().StartsWith(header)))
                    spawn.ReadAllPackets(new NetDataReader(data));
            }
            ReadSpawns();
            Assert.True(TestGameClient.WaitFor(() => { ReadSpawns(); return ownerSpawned; }), "Owner spawn missing");
            Assert.True(TestGameClient.WaitFor(() => { ReadSpawns(); return coldNpc; }), "Queued cold NPC missing at late observer");
            Assert.True(sourceClient.HasAuthenticatedZoneBindingFor(11, source.BootLifecycleId));
            // Step off the edge of the 2 m planar interaction radius into its interior.
            var peer = (NetPeer)typeof(TestGameClient).GetField("_serverPeer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
            float latestX = ownerX, latestZ = ownerZ;
            spawn.SubscribeReusable<MoveUpdatePacket>(p => {
                if (p.EntityId == ownerId) { latestX = p.PositionX; latestZ = p.PositionZ; }
            });
            void Move(float x, float z) {
                var buffer = new NetDataWriter();
                spawn.Write(buffer, new MoveInputPacket { EntityId = ownerId, InputX = x, InputY = z });
                peer.Send(buffer, 0, DeliveryMethod.Unreliable);
            }
            Assert.True(TestGameClient.WaitFor(() => {
                Move(0, 1);
                foreach (var bytes in client.MovementSnapshots) spawn.ReadAllPackets(new NetDataReader(bytes));
                return latestZ > ownerZ + .6f;
            }), $"No movement from spawn ({ownerX}, {ownerZ}) to node, last ({latestX}, {latestZ})");
            Move(0, 0);
            var permit = client.AdventurePermits.Last(p => p.IsAdventureMode);
            var request = new AdventureInteractionRequestPacket {
                NodeId = "trail_grassland_iron_ore_01", InteractionKind = 3,
                InteractionExecutionId = Guid.NewGuid().ToString("N"),
                AdventureOperationPermit = permit.AdventureOperationPermit, OperationSequence = 1,
                SessionId = client.SessionId, ZoneInstanceId = permit.ZoneInstanceId,
                TransferGeneration = permit.TransferGeneration, Operation = "Gather"
            };
            // Remote admission can durably publish ZoneVisited after the initial progress snapshot.
            Assert.True(TestGameClient.WaitFor(() => client.CommandEpoch > 0), client.DescribeState());
            var before = client.GetInventoryItemCount("material_iron_ore");
            client.SendProgressCommand(request);
            Assert.True(TestGameClient.WaitFor(() => client.AdventureResults.Any()), client.DescribeState() + "\nZone exited: " + zone.HasExited + "\n" + string.Join("\n", (await http.GetStringAsync($"http://127.0.0.1:{cluster.GatewayMetricsPort}/metrics")).Split('\n').Where(l => l.Contains("Adventure"))));
            Assert.True(client.AdventureResults.Last().ResultCode == "Gathered", $"{client.AdventureResults.Last().ResultCode} owner spawn ({ownerX}, {ownerZ}), latest ({latestX}, {latestZ})");
            Assert.True(client.AdventureResults.Last().SequenceConsumed);
            Assert.True(TestGameClient.WaitFor(() => client.GetInventoryItemCount("material_iron_ore") == before + 1));
            client.Send(request);
            Assert.True(TestGameClient.WaitFor(() => client.AdventureResults.Count >= 2));
            Assert.All(client.AdventureResults, r => Assert.Equal("Gathered", r.ResultCode));

            Assert.True(source.WaitForRegistration(TimeSpan.FromSeconds(15)));
            var previous = seen.ToHashSet();
            var arrows = new HashSet<int>();
            var despawns = new HashSet<int>();
            var remainingHp = new Dictionary<int,int>();
            var state = new NetPacketProcessor();
            var prefixes = new List<byte[]>();
            void Header<T>() where T : class, new() {
                var w = new NetDataWriter();
                state.Write(w, new T());
                prefixes.Add(w.CopyData()[..sizeof(ulong)]);
            }
            Header<SpawnEntityPacket>(); Header<DespawnEntityPacket>(); Header<EntityHealthPacket>();
            state.SubscribeReusable<SpawnEntityPacket>(p => {
                if (p.EntityType == "Entity/Arrow") arrows.Add(p.EntityId);
            });
            state.SubscribeReusable<DespawnEntityPacket>(p => despawns.Add(p.EntityId));
            state.SubscribeReusable<EntityHealthPacket>(p => remainingHp[p.EntityId] = p.CurrentHealth);
            void ReadStates() {
                foreach (var bytes in client.GameplayPayloads.Where(b => prefixes.Any(h => b.AsSpan().StartsWith(h))))
                    state.ReadAllPackets(new NetDataReader(bytes));
            }
            // The fixture's public SendNpcTransfer overload omits health and projectile state.
            var members = BindingFlags.Instance | BindingFlags.NonPublic;
            var gateways = (ConcurrentDictionary<NetPeer,byte>)typeof(FakeZoneServer).GetField("_gatewayPeers", members)!.GetValue(source)!;
            var sendTransfer = typeof(FakeZoneServer).GetMethod("Send", members)!.MakeGenericMethod(typeof(NpcTransferPacket));
            void Transfer(NpcTransferPacket p) => sendTransfer.Invoke(source, new object[] { gateways.Keys.Single(), p });
            // Source fixture advertises origin zero. The actual destination uses (110, 0, -30.25).
            Transfer(new NpcTransferPacket { TargetZoneName = zoneName, EntityType = "Entity/Enemy01",
                SpawnX = 152.96f, SpawnY = 2.3f, SpawnZ = -106.49f, VelocityY = 1, CurrentHealth = 17 });
            Assert.True(TestGameClient.WaitFor(() => {
                ReadSpawns();
                ReadStates();
                return seen.Any(id => (id >> 24) == 12 && !previous.Contains(id) && remainingHp.GetValueOrDefault(id) == 17);
            }), "No destination-allocated NPC with 17 HP reached the observer");
            Transfer(new NpcTransferPacket { TargetZoneName = zoneName, EntityType = "Entity/Arrow",
                SpawnX = 152.96f, SpawnY = 10f, SpawnZ = -106.49f, VelocityY = 1,
                RemainingLifetimeSec = .5f, ProjectileDamage = 7, ProjectileFaction = 2 });
            Assert.True(TestGameClient.WaitFor(() => { ReadStates(); return arrows.Overlaps(despawns); }),
                "The observer did not see the transferred projectile spawn and expire");
        }
        finally
        {
            if (!zone.HasExited) zone.Kill();
            await zone.WaitForExitAsync();
            proxyCancel.Cancel();
            registrarProxy.Stop();
            try { await forwarding; } catch (OperationCanceledException) when (proxyCancel.IsCancellationRequested) { }
            storage.Delete(true);
        }
    }
}

