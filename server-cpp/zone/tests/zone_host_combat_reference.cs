using System.Diagnostics;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using NetworkPackets.Entity;
using NetworkPackets.Movement;

namespace Seamless.E2ETests;

public sealed class NativeZoneCombatTests
{
    private static System.Text.Json.Nodes.JsonNode CopyPack(string source, DirectoryInfo copy)
    {
            foreach (var path in Directory.GetFiles(source))
                if (Path.GetFileName(path) != "world.json")
                    File.Copy(path, Path.Combine(copy.FullName, Path.GetFileName(path)));
            return System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(source, "world.json")))!;
    }

    private static void SavePack(DirectoryInfo copy, System.Text.Json.Nodes.JsonNode world)
    {
            var data = System.Text.Encoding.UTF8.GetBytes(world.ToJsonString());
            File.WriteAllBytes(Path.Combine(copy.FullName, "world.json"), data);
            var manifestPath = Path.Combine(copy.FullName, "manifest.json");
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!;
            var blob = manifest["blobs"]!.AsArray().Single(b => (string?)b!["name"]=="world.json")!;
            blob["size"] = data.Length;
            blob["sha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
            File.WriteAllText(manifestPath, manifest.ToJsonString());
    }

    [Fact]
    public async Task OverflowingLaunchPortsFallBackToSceneAndListenPortOffset()
    {
        var source = "/admin";
        var copy = Directory.CreateTempSubdirectory("zone-ports-");
        try
        {
            var world = CopyPack(source, copy);
            int port;
            do { port = TestPaths.FreeUdpPort(); } while (port > 64535);
            var server = world["nodes"]!.AsArray().SelectMany(node => node!["scripts"]!.AsArray())
                .Single(script => (string?)script!["type"] == "Server");
            server!["fields"]!["listenPort"] = port;
            SavePack(copy, world);
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("SEAMLESS_TEST_ZONE_BINARY")
                ?? "/build/zone-host/normal/zone/seamless-zone") { UseShellExecute = false, RedirectStandardError = true };
            foreach (var arg in new[] {"-worldPack",copy.FullName,"-zoneName","Zone_Default","-zonePort",
                        "2147483648","-metricsPort","-2147483649"}) info.ArgumentList.Add(arg);
            info.Environment["ZONESERVER_METRICS_PORT"] = "2147483648";
            using var host = Process.Start(info)!;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
                var time = Stopwatch.StartNew();
                while (true)
                {
                    if (host.HasExited) throw new InvalidOperationException(await host.StandardError.ReadToEndAsync());
                    try
                    {
                        using var response = await http.GetAsync($"http://127.0.0.1:{port+1000}/healthz");
                        response.EnsureSuccessStatusCode();
                        break;
                    }
                    catch (HttpRequestException) when (time.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        await Task.Delay(50);
                    }
                }
                using var udp = new System.Net.Sockets.UdpClient();
                var error = Assert.Throws<System.Net.Sockets.SocketException>(() =>
                    udp.Client.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, port)));
                Assert.Equal(System.Net.Sockets.SocketError.AddressAlreadyInUse, error.SocketErrorCode);
            }
            finally { if (!host.HasExited) host.Kill(entireProcessTree:true); host.WaitForExit(); }
        }
        finally { copy.Delete(recursive:true); }
    }
    [Fact]
    public void PrewarmHealthDefenseTelegraphAndOwnerEffectsTraverseHost() => RunHost(Scenario.Combat);

    [Fact]
    public void InstantiatedCollidersHandleProjectileMovementMeleeAndBoundary() => RunHost(Scenario.Physics);

    [Fact]
    public void SceneSpawnersRespectStartupCapsAndIndependentRefillDeadlines() => RunHost(Scenario.Spawning);

    private sealed class TemporaryPack : IDisposable
    {
        public DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("zone-fixture-");
        public void Dispose() => Directory.Delete(recursive:true);
    }

    private enum Scenario { Combat, Physics, Spawning }

    private static void RunHost(Scenario scenario)
    {
        var port = TestPaths.FreeUdpPort();
        var metricsPort = TestPaths.FreeTcpPort();
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("SEAMLESS_TEST_ZONE_BINARY") ??
            "/build/zone-host/normal/zone/seamless-zone") {UseShellExecute = false};
        // Combat and movement fixtures introduce their own enemies. Keep background spawners disabled there.
        using var isolated = new TemporaryPack();
        var packPath = "/admin";
        if (scenario != Scenario.Spawning)
        {
            var world = CopyPack(packPath, isolated.Directory);
            var spawners = world["nodes"]!.AsArray().SelectMany(n => n!["scripts"]!.AsArray())
                .Where(script => (string?)script!["type"] == "EnemySpawner").ToArray();
            Assert.Equal(3, spawners.Length);
            foreach (var script in spawners) script!["enabled"] = false;
            if (scenario == Scenario.Physics)
            {
                var toPm = world["nodes"]!.AsArray().Single(n => (string?)n!["name"] == "ToPM");
                toPm!["scripts"]!.AsArray().Single(s => (string?)s!["type"] == "ZoneBoundaryTrigger")!["enabled"] = false;
            }
            SavePack(isolated.Directory, world);
            packPath = isolated.Directory.FullName;
        }
        var clock = Stopwatch.StartNew();
        foreach (var arg in new[] {"-worldPack", packPath, "-zoneIntId", "42", "-zoneName", "Zone_Default", "-zonePort",
            port.ToString(), "-metricsPort", metricsPort.ToString(), "-connectionKey", "combat-test-key",
            "-serverSecret", "combat-test-secret"}) info.ArgumentList.Add(arg);
        using var zone = Process.Start(info)!;
        var listener = new EventBasedNetListener();
        var net = new NetManager(listener) {ChannelsCount = 3};
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        var messages = new List<(string session, object value)>();
        var handlers = new Dictionary<ulong, Action<NetDataReader>>();
        string session = "";
        void On<T>(Action<T> callback) where T : class, new()
        {
            var header = new NetDataWriter();
            processor.Write(header, new T());
            handlers.Add(BitConverter.ToUInt64(header.CopyData()), reader => processor.ReadAllPackets(reader));
            processor.SubscribeReusable<T>(callback);
        }
        void Decode(byte[] payload)
        {
            if (payload.Length >= sizeof(ulong) && handlers.TryGetValue(BitConverter.ToUInt64(payload), out var read))
                read(new NetDataReader(payload));
        }
        void Record<T>() where T : class, new()
        {
            // The processor reuses packet instances. Keep the decoded value at receipt time.
            On<T>(p => messages.Add((session, System.Text.Json.JsonSerializer.Deserialize<T>(
                System.Text.Json.JsonSerializer.Serialize(p))!)));
        }
        void Send<T>(NetPeer peer, T packet) where T : class, new()
        {
            writer.Reset();
            processor.Write(writer, packet);
            peer.Send(writer, 0, DeliveryMethod.ReliableOrdered);
        }
        NetPeer? gateway = null;
        bool registered = false;
        On<ZoneRegister4Packet>(p => { registered = true; Send(gateway!, new ZoneRegisterAckPacket {Accepted=true, ZoneId=p.ZoneId}); });
        On<TargetedPacket>(p => { session = p.SessionId; Decode(p.Payload); session = ""; });
        Record<PlayerEntityBindingPacket>();
        On<TargetedMovementSnapshotPacket>(p => { session = p.SessionId; Decode(p.Payload); session = ""; });
        Record<MoveUpdatePacket>();
        Record<ZoneTransferRequestPacket>();
        Record<TransferReadyPacket>();
        var spawned = new List<(string session, SpawnEntityPacket packet, double seconds)>();
        On<SpawnEntityPacket>(p => {
            var copy = System.Text.Json.JsonSerializer.Deserialize<SpawnEntityPacket>(System.Text.Json.JsonSerializer.Serialize(p))!;
            messages.Add((session, copy));
            spawned.Add((session, copy, clock.Elapsed.TotalSeconds));
        });
        Record<EntityHealthPacket>();
        Record<EntityDamagedPacket>();
        Record<EntityDiedPacket>();
        Record<GuardianTelegraphStartPacket>();
        Record<GuardianTelegraphSnapshotPacket>();
        Record<GuardianTelegraphReleasePacket>();
        Record<CombatActionAcceptedPacket>();
        Record<DespawnEntityPacket>();
        IEnumerable<T> Seen<T>(string sid = "") => messages.Where(m => m.session == sid).Select(m => m.value).OfType<T>();
        listener.PeerConnectedEvent += peer => {gateway = peer; Send(peer, new GatewayHelloPacket {ServerSecret="combat-test-secret"});};
        listener.NetworkReceiveEvent += (_, reader, _, _) => {try {Decode(reader.GetRemainingBytes());} finally {reader.Recycle();}};
        void Until(Func<bool> condition, string operation)
        {
            var timer = Stopwatch.StartNew();
            while (!condition() && !zone.HasExited && timer.Elapsed < TimeSpan.FromSeconds(8)) {net.PollEvents(); Thread.Sleep(2);}
            Assert.True(condition(), $"{operation}: exit={zone.HasExited}; " +
                string.Join(", ", messages.TakeLast(18).Select(p => p.session + "/" + p.value.GetType().Name)));
        }
        void Join(string id, bool prewarm, int hp, int maximum, int seq, float x = 0, float z = 0) =>
            Send(gateway!, new ClientJoinPacket {SessionId=id, UserId=id, IsZoneTransfer=true, IsPrewarm=prewarm,
                SpawnX=x, SpawnY=1.1f, SpawnZ=z, TransferSequence=seq, CurrentHealth=hp, MaxHealth=maximum, Attack=12, FlatDefense=5});
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
            Until(() => {try {return http.GetAsync($"http://127.0.0.1:{metricsPort}/healthz").Result.IsSuccessStatusCode;}
                        catch (AggregateException) {return false;}}, "host startup");
            Assert.True(net.Start());
            net.Connect("127.0.0.1", port, "combat-test-key");
            Until(() => registered, "registration");
            if (scenario == Scenario.Spawning)
            {
                Join("watch",false,10000,10000,1,4);
                Until(() => Seen<PlayerEntityBindingPacket>().Any(p=>p.SessionId=="watch"), "watcher bound");
                var watcher = Seen<PlayerEntityBindingPacket>().Single(p=>p.SessionId=="watch").EntityId;
                Send(gateway!, new PlayerInterestSettingsPacket {EntityId=watcher, VisibilityDistance=80, MaxOtherPlayers=20});
                var started = clock.Elapsed.TotalSeconds;
                var types = new[] {"Entity/Enemy01","Entity/Enemy02","Entity/Enemy03"};
                var caps = new[] {3,2,1};
                var radii = new[] {6,8,5};
                var firstDelay = new[] {.5,1,1.5};
                var delays = new[] {10,15,30};
                int Count(string key) => spawned.Count(s=>s.session=="watch" && s.packet.EntityType==key);
                Until(() => types.Select(Count).SequenceEqual(caps), "all six naturally spawned enemies");
                foreach (var (key,i) in types.Select((key,i)=>(key,i)))
                {
                    var rows = spawned.Where(s=>s.session=="watch" && s.packet.EntityType==key).ToArray();
                    Assert.InRange(rows[0].seconds, firstDelay[i]-.1, started+firstDelay[i]+1);
                    for (int j=1;j<rows.Length;j++)
                        Assert.InRange(rows[j].seconds-rows[j-1].seconds,.7,1.35);
                    foreach (var row in rows)
                        Assert.InRange(Math.Sqrt(Math.Pow(row.packet.X-5.6849,2)+Math.Pow(row.packet.Z+1.28848,2)),0,radii[i]+.5);
                }
                void PumpFor(double seconds)
                {
                    var end = clock.Elapsed.TotalSeconds + seconds;
                    while (clock.Elapsed.TotalSeconds < end) { net.PollEvents(); Thread.Sleep(2); }
                }
                PumpFor(1.4);
                Assert.Equal(caps,types.Select(Count).ToArray());
                var slain = spawned.Where(p=>p.session=="watch" && types.Contains(p.packet.EntityType))
                    .Select(p=>p.packet.EntityId).ToHashSet();
                Send(gateway!, new ExecuteSkillPacket {SessionId="watch", SkillId="area", ExecutionId=1, EffectKind=4,
                    Attack=10000, PowerMultiplier=1, Range=50, HalfAngleDeg=180});
                Until(() => slain.IsSubsetOf(Seen<EntityDiedPacket>("watch").Select(p=>p.EntityId)), "six deaths");
                var deathTime = clock.Elapsed.TotalSeconds;
                foreach (var (key,i) in types.Select((key,i)=>(key,i)))
                {
                    var remaining = deathTime+delays[i]-.45-clock.Elapsed.TotalSeconds;
                    if (remaining>0) PumpFor(remaining);
                    Assert.Equal(caps[i],Count(key));
                    Until(() => Count(key)>caps[i], "refill of "+key);
                    var first = spawned.Where(s=>s.session=="watch" && s.packet.EntityType==key).Skip(caps[i]).First();
                    Assert.InRange(first.seconds-deathTime,delays[i]-.45,delays[i]+1);
                }
                Assert.Equal(caps.Select(c=>2*c),types.Select(Count));
                return;
            }
            if (scenario == Scenario.Physics)
            {
                Join("walker",false,100,100,1);
                Join("standing",false,100,100,1,2);
                Until(() => Seen<SpawnEntityPacket>("standing").Any(p=>p.IsOwner), "pair spawned");
                var standing = Seen<PlayerEntityBindingPacket>().Single(p=>p.SessionId=="standing").EntityId;
                Send(gateway!, new PlayerInterestSettingsPacket {EntityId=standing, VisibilityDistance=50, MaxOtherPlayers=30});
                var walker = Seen<PlayerEntityBindingPacket>().Single(p=>p.SessionId=="walker").EntityId;
                Send(gateway!, new PlayerInterestSettingsPacket {EntityId=walker, VisibilityDistance=50, MaxOtherPlayers=30});
                Send(gateway!, new NpcTransferPacket {EntityType="Entity/Arrow", SpawnX=-2.5f, SpawnY=1.1f,
                    VelocityX=15, RemainingLifetimeSec=2, ProjectileDamage=17, ProjectileFaction=2});
                Until(() => Seen<EntityDamagedPacket>("walker").Any(p=>p.EntityId==walker && p.Amount==12 && p.RemainingHealth==88),
                    "sphere cast resolves player shape and applies enemy projectile minus defense");
                Send(gateway!, new NpcTransferPacket {EntityType="Entity/Enemy01", SpawnX=3.5f, SpawnY=4});
                Until(() => Seen<SpawnEntityPacket>("walker").Any(p=>p.EntityType=="Entity/Enemy01"), "airborne enemy observed");
                var enemy = Seen<SpawnEntityPacket>("walker").Last(p=>p.EntityType=="Entity/Enemy01").EntityId;
                Until(() => Seen<MoveUpdatePacket>("walker").Any(p=>p.EntityId==enemy && p.PositionY<1.5f && Math.Abs(p.velocityY)<.1f),
                    "enemy falls and grounds on scene");
                Send(gateway!, new AttackRequestPacket {EntityId=standing,DirX=1});
                Until(() => Seen<EntityDamagedPacket>("walker").Any(p=>p.EntityId==enemy && p.AttackerEntityId==standing),
                    "standing player hits enemy in the forward melee arc");
                void WalkUntil(int id, float input, Func<bool> reached, string operation)
                {
                    var clock = Stopwatch.StartNew();
                    long next = 0;
                    Until(() => {
                        if (clock.ElapsedMilliseconds >= next) {
                            Send(gateway!, new MoveInputPacket {EntityId=id,InputX=input});
                            next = clock.ElapsedMilliseconds + 40;
                        }
                        return reached();
                    }, operation);
                    Send(gateway!, new MoveInputPacket {EntityId=id});
                }
                WalkUntil(walker,1,() => Seen<MoveUpdatePacket>("standing").Any(p=>p.EntityId==walker && p.PositionX>4.5f),
                    "player layer mask allows passage through standing player and enemy");

                Join("crossing",false,100,100,1,-44);
                Until(() => Seen<SpawnEntityPacket>("crossing").Any(p=>p.IsOwner), "boundary walker");
                var crossing = Seen<PlayerEntityBindingPacket>().Single(p=>p.SessionId=="crossing").EntityId;

                WalkUntil(crossing,-1,() => Seen<ZoneTransferRequestPacket>().Any(p=>p.SessionId=="crossing" && p.TargetZoneName=="Debug_MP" && p.IsPrewarm),
                    "player collider enters ToMP overlap box");
                Join("disabledCrossing",false,100,100,1,0,-44);
                Join("edgeObserver",false,100,100,1,1,-45);
                Until(() => Seen<SpawnEntityPacket>("edgeObserver").Any(p=>p.IsOwner), "observer at disabled boundary");
                var edge = Seen<PlayerEntityBindingPacket>().Single(p=>p.SessionId=="edgeObserver").EntityId;
                Send(gateway!, new PlayerInterestSettingsPacket {EntityId=edge, VisibilityDistance=50, MaxOtherPlayers=30});
                long nextEdgeInput = 0;
                var mover = Seen<PlayerEntityBindingPacket>().Single(p=>p.SessionId=="disabledCrossing").EntityId;
                Until(() => {
                    if (clock.ElapsedMilliseconds >= nextEdgeInput) {
                        Send(gateway!, new MoveInputPacket {EntityId=mover,InputY=-1});
                        nextEdgeInput = clock.ElapsedMilliseconds + 40;
                    }
                    return Seen<MoveUpdatePacket>("edgeObserver").Any(p=>p.EntityId==mover && p.PositionZ < -49);
                }, "walker entered the disabled ToPM box");
                Assert.DoesNotContain(Seen<ZoneTransferRequestPacket>(), p=>p.SessionId=="disabledCrossing");
                return;
            }
            Join("hero", true, 10, 20, 1);
            Until(() => Seen<TransferReadyPacket>().Any(p => p.SessionId=="hero"), "prewarm ready");
            var hero = Seen<PlayerEntityBindingPacket>().Single(p => p.SessionId=="hero").EntityId;
            Assert.Empty(Seen<SpawnEntityPacket>("hero"));
            Join("hero", false, 40, 70, 2);
            Until(() => Seen<EntityHealthPacket>("hero").Any(p => p.EntityId==hero && p.CurrentHealth==40 && p.MaxHealth==70), "promotion HP");
            Assert.Single(Seen<SpawnEntityPacket>("hero"), p => p.EntityId==hero && p.IsOwner);
            Send(gateway!, new PlayerInterestSettingsPacket { EntityId=hero, VisibilityDistance=50, MaxOtherPlayers=30 });
            // The failed ghost generation stays retired, even if a later packet changes its key.
            const int ghost = 2 << 24 | 53;
            void Ghost(int id, string key, ulong generation, ulong sequence) =>
                Send(gateway!, new EntityGhostUpdatePacket {EntityId=id, EntityType=key, SourceZoneId=2,
                    SourceZoneManagerId="source", SourceZoneGeneration=1, StreamGeneration=generation,
                    StreamSequence=sequence, X=8, Y=1.1f});
            Ghost(ghost, "fixture/missing", 1, 1);
            Ghost(ghost, "Entity/Player", 1, 2);
            Ghost(ghost+1, "Entity/Player", 1, 1);
            Until(() => Seen<SpawnEntityPacket>("hero").Any(p => p.EntityId==ghost+1), "reference ghost");
            Assert.DoesNotContain(Seen<SpawnEntityPacket>("hero"), p => p.EntityId==ghost);
            Ghost(ghost, "Entity/Player", 2, 1);
            Until(() => Seen<SpawnEntityPacket>("hero").Any(p => p.EntityId==ghost), "new ghost generation");
            Send(gateway!, new NpcTransferPacket {EntityType="Entity/TrailGuardian", SpawnY=1.1f, SpawnZ=1.5f});
            Until(() => Seen<GuardianTelegraphStartPacket>("hero").Any(), "guardian start");
            var action = Seen<GuardianTelegraphStartPacket>("hero").First();
            Join("observer", false, 90, 100, 1, 4);
            Until(() => Seen<SpawnEntityPacket>("observer").Any(p=>p.IsOwner), "observer spawn");
            Send(gateway!, new PlayerInterestSettingsPacket {EntityId=Seen<SpawnEntityPacket>("observer").First(p=>p.IsOwner).EntityId, VisibilityDistance=50, MaxOtherPlayers=30});
            Until(() => Seen<GuardianTelegraphSnapshotPacket>("observer").Any(p => p.EntityId==action.EntityId && p.ActionId==action.ActionId), "late viewer snapshot");
            Until(() => Seen<GuardianTelegraphReleasePacket>("hero").Any(p => p.ActionId==action.ActionId), "release");
            Until(() => Seen<EntityDamagedPacket>("hero").Any(p=>p.EntityId==hero && p.AttackerEntityId==action.EntityId), "damage after release " + System.Text.Json.JsonSerializer.Serialize(action));
            var hit = Assert.Single(Seen<EntityDamagedPacket>("hero"), p => p.EntityId==hero && p.AttackerEntityId==action.EntityId);
            Assert.Equal(13,hit.Amount);
            Assert.Equal(27,hit.RemainingHealth);
            Send(gateway!, new ExecuteSkillPacket {SessionId="hero", SkillId="heal", ExecutionId=1, EffectKind=3, MaxHealth=70, ValuePercent=.2f});
            Until(() => Seen<EntityHealthPacket>("hero").Any(p => p.EntityId==hero && p.CurrentHealth>hit.RemainingHealth && p.CurrentHealth!=40), "heal owner");
            Assert.DoesNotContain(Seen<EntityHealthPacket>("observer"), p => p.EntityId==hero && p.CurrentHealth>40);
            Send(gateway!, new ExecuteSkillPacket { SessionId="hero", SkillId="guard", ExecutionId=3,
                EffectKind=2, DurationSec=30, ValuePercent=.5f });
            Send(gateway!, new ExecuteSkillPacket { SessionId="hero", SkillId="barrier", ExecutionId=4,
                EffectKind=7, DurationSec=30, ValuePercent=.5f, Attack=12 });
            Until(() => Seen<EntityDamagedPacket>("hero").Any(p=>p.EntityId==hero && p.AttackerEntityId==action.EntityId && p.Amount==4),
                "barrier absorbs 6 then defense and guard round 3.5 to 4");
            Send(gateway!, new ExecuteSkillPacket { SessionId="hero", SkillId="counter", ExecutionId=5, EffectKind=6, DurationSec=30 });
            Until(() => Seen<EntityDamagedPacket>("hero").Any(p=>p.EntityId==action.EntityId && p.AttackerEntityId==hero && p.Amount==12),
                "player counter reflects base attack");
            Send(gateway!, new MoveInputPacket {EntityId=hero, InputX=1});
            Send(gateway!, new ExecuteSkillPacket {SessionId="hero", SkillId="dash", ExecutionId=2, EffectKind=10, Distance=1});
            Until(() => Seen<CombatActionAcceptedPacket>("observer").Any(p => p.EntityId==hero && p.ActionKind==1 && p.DirX>.99f), "observer dash direction");
            Send(gateway!, new ClientLeavePacket {SessionId="observer"});
            Until(() => Seen<DespawnEntityPacket>("observer").Any(p=>p.EntityId==hero), "leaving viewer despawn");
            int observerId = Seen<PlayerEntityBindingPacket>().First(p=>p.SessionId=="observer").EntityId;
            Join("reuse",false,60,100,1,20);
            Until(() => Seen<SpawnEntityPacket>("reuse").Any(p=>p.IsOwner), "normal exit releases ID");
            Assert.Equal(observerId, Seen<SpawnEntityPacket>("reuse").Single(p=>p.IsOwner).EntityId);
            Send(gateway!, new ClientLeavePacket {SessionId="reuse", IsZoneTransfer=true});
            Join("next",false,60,100,1,20);
            Until(() => Seen<SpawnEntityPacket>("next").Any(p=>p.IsOwner), "transfer exit keeps ID retired");
            Assert.NotEqual(observerId, Seen<SpawnEntityPacket>("next").Single(p=>p.IsOwner).EntityId);
            Assert.Empty(Seen<DespawnEntityPacket>("reuse"));

            Send(gateway!, new PlayerCombatStatsUpdatePacket {SessionId="hero", MaxHealth=0, Attack=0, FlatDefense=0});
            Until(() => Seen<EntityHealthPacket>("hero").Any(p=>p.MaxHealth==1), "nonpositive maximum clamps to one");
            Until(() => Seen<EntityDiedPacket>("hero").Any(p=>p.EntityId==hero), "old player death");
            Send(gateway!, new ClientLeavePacket {SessionId="hero"});
            Join("newHero",false,30,100,1,20);
            Until(() => Seen<SpawnEntityPacket>("newHero").Any(p=>p.IsOwner), "reuse dead player's ID");
            Assert.Equal(hero, Seen<SpawnEntityPacket>("newHero").Single(p=>p.IsOwner).EntityId);
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(3.4)) { net.PollEvents(); Thread.Sleep(2); }
            Assert.DoesNotContain(Seen<EntityHealthPacket>("newHero"), p=>p.CurrentHealth==100);
        }
        finally {net.Stop(); if (!zone.HasExited) zone.Kill(entireProcessTree:true); zone.WaitForExit();}
    }
}


