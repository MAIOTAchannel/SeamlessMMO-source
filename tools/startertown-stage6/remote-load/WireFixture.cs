using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Entity;
using NetworkPackets.Movement;
using NetworkPackets.Zone;

namespace StarterTown.RemoteLoad;

/// <summary>Controlled loopback protocol fixture; does not start or impersonate a product executable.</summary>
internal sealed class WireFixture : IDisposable, IAuthentication
{
    private sealed class AccountState { internal int Class; internal long Revision; internal long Admissions; internal int InitialEntity; }
    private sealed class Connection(NetPeer peer)
    {
        internal NetPeer Peer = peer;
        internal string User = "", Nonce = "", Session = "";
        internal int Zone, Entity;
        internal long Epoch, NextSequence = 1, Batch = 1;
        internal bool Owner;
        internal double X, Z;
        internal uint Sequence;
    }
    private readonly Dictionary<NetPeer, Connection> _connections = [];
    private readonly Dictionary<string, AccountState> _accounts = [];
    private readonly Dictionary<string, string> _authUsers = [];
    private readonly NetManager _net;
    private readonly NetPacketProcessor _packets = new();
    private readonly List<HttpListener> _http = [];
    private readonly List<Task> _tasks = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private long _ticks = 100;
    private int _entity = 1000;
    internal Configuration Config { get; }
    private readonly string _mode;
    private readonly bool _pendingReplayFixture;
    private readonly Dictionary<int, int> _metricRequests = [];
    private bool Discovery => _mode.StartsWith("discovery-", StringComparison.Ordinal);
    private int _discoveryCommands;
    private sealed class ReplayRecord(byte[] bytes) { internal readonly byte[] Bytes = bytes; internal readonly long FirstSeen = Stopwatch.GetTimestamp(); internal ProgressTerminalPacket? Terminal; }
    private readonly Dictionary<(string Session, long Epoch, long Sequence), ReplayRecord> _replayRecords = [];
    private int _replayDuplicates, _replayEffects, _replaySilentBusy, _replayTerminalDrops;
    private int _duplicateAfterCompletion, _duplicateDuringNextPending, _changedTerminalFields;
    private bool Closure => _mode.StartsWith("closure-", StringComparison.Ordinal);
    private long _closureFirstReject;
    private readonly Dictionary<NetPeer, byte[]> _closureHello = [];
    private int _closureRejects, _closureExactReplays, _closureAuthCalls;
    private bool _closureZeroBeforeReject, _closureApplied;
    private string Boot(int zone) => Config.Zones.Single(z => z.Id == zone).BootLifecycleId;

    private WireFixture(string mode, string? outputRoot = null, bool pendingReplayFixture = false)
    {
        _mode = mode;
        _pendingReplayFixture = pendingReplayFixture;
        int port = FreePort(SocketType.Dgram);
        var listener = new EventBasedNetListener();
        _net = new NetManager(listener) { ChannelsCount = 3, AutoRecycle = true, UpdateTime = 1 };
        listener.ConnectionRequestEvent += request => request.AcceptIfKey("fixture-key");
        listener.PeerConnectedEvent += peer => _connections.Add(peer, new(peer));
        listener.PeerDisconnectedEvent += (peer, _) => _connections.Remove(peer);
        listener.NetworkReceiveEvent += (peer, reader, _, _) => _packets.ReadAllPackets(reader, peer);
        _packets.SubscribeReusable<SessionHello2Packet, NetPeer>((p, peer) => Hello(p, _connections[peer]));
        _packets.SubscribeReusable<ZoneBindingAcknowledgedPacket, NetPeer>((p, peer) => Owner(p, _connections[peer]));
        _packets.SubscribeReusable<PlayerInterestSettingsPacket, NetPeer>((_, _) => { if (Discovery) _discoveryCommands++; });
        _packets.SubscribeReusable<MoveInputPacket, NetPeer>((p, peer) =>
        {
            if (Discovery) _discoveryCommands++;
            var c = _connections[peer]; if (!c.Owner || p.EntityId != c.Entity) throw new ToolFailure("FixtureWrongMovementOwner");
            if (_mode != "no-movement") { c.X += p.InputX * .1; c.Z += p.InputY * .1; }
        });
        _packets.SubscribeReusable<CharacterClassChangeRequestPacket, NetPeer>((p, peer) => ClassCommand(p, _connections[peer]));
        if (!_net.Start(port)) throw new ToolFailure("FixtureUdpPortUnavailable");
        var targets = new List<ZoneTarget>();
        for (int i = 0; i < 4; i++)
        {
            var http = new HttpListener(); int httpPort = FreePort(SocketType.Stream);
            http.Prefixes.Add($"http://127.0.0.1:{httpPort}/"); http.Start(); _http.Add(http);
            targets.Add(new(21 + i, new[] { "StarterTown", "StarterTownWest", "StarterTownEast", "StarterTownSouth" }[i],
                $"http://127.0.0.1:{httpPort}/metrics", 100 + i, DateTimeOffset.UtcNow.AddMinutes(-1), new string('A', 64), Discovery ? Guid.NewGuid().ToString("N") : "fixture-boot-" + i,
                "a" + Guid.NewGuid().ToString("D")[1..], 1)); // Include a letter so uppercase rejection is deterministic.
            int zone = 21 + i;
            _tasks.Add(Serve(http, zone));
        }
        string output = Path.GetFullPath(Path.Combine(outputRoot ?? "outputs/startertown-zone-stage6-20261001/remote-load-validation", "fixture-" + mode + "-" + Guid.NewGuid().ToString("N")));
        Config = new(new Uri("https://fixture.invalid"), "127.0.0.1", port, "fixture-key", targets.ToArray(), Closure || _mode == "unknown" || _mode == "replay-busy-drain" ? 5 : 12, 10, Closure ? 0 : _mode == "unknown" ? 1 : 2, output, Closure && _mode != "closure-default");
        _tasks.Add(Poll());
    }

    public Task<LoginIdentity> Authenticate(string username, string password, bool register, Action<AuthSample> sample, CancellationToken stop)
    {
        lock (_gate)
        {
            _closureAuthCalls++;
            if (register) _authUsers.Add(username, Guid.NewGuid().ToString("N"));
            string user = _authUsers[username]; sample(new(register ? "FixtureRegisterLogin" : "FixtureLogin", 0, true));
            return Task.FromResult(new LoginIdentity(user, "fixture-token"));
        }
    }

    private void Hello(SessionHello2Packet packet, Connection c)
    {
        if (Closure && _accounts.TryGetValue(packet.UserId, out var old) && old.Admissions > 0 && !c.Owner)
        {
            var frozen = new NetDataWriter(); _packets.Write(frozen, packet); byte[] bytes = frozen.CopyData();
            if (_closureHello.TryGetValue(c.Peer, out byte[]? expected))
            {
                if (!expected.AsSpan().SequenceEqual(bytes)) throw new ToolFailure("FixtureHelloChanged");
                _closureExactReplays++;
            }
            else _closureHello.Add(c.Peer, bytes);
            if (_closureFirstReject == 0)
            {
                _closureFirstReject = Stopwatch.GetTimestamp();
                _closureZeroBeforeReject = _connections.Values.All(connection => !connection.Owner);
            }
            // Controlled terminal boundary, not an actual product Applied or DB acknowledgment.
            _closureApplied = Stopwatch.GetElapsedTime(_closureFirstReject).TotalSeconds >= 2.5;
            if (!_closureApplied)
            {
                _closureRejects++;
                if (_mode == "closure-malformed" || _mode == "closure-malformed-after-retiring" && expected != null)
                {
                    var malformed = new NetDataWriter(); _packets.Write(malformed, new SessionRejectedPacket { Reason = "SessionRetiring" });
                    c.Peer.Send(malformed.CopyData()[..8], 1, DeliveryMethod.ReliableOrdered); return;
                }
                Send(c, new SessionRejectedPacket { Reason = _mode == "closure-other" ? "synthetic-private-reason" : "SessionRetiring" });
                if (_mode == "closure-peer-loss") c.Peer.Disconnect();
                return;
            }
        }
        if (_mode.StartsWith("discovery-rejected-", StringComparison.Ordinal))
        {
            var rejected = new SessionRejectedPacket { Reason = _mode == "discovery-rejected-retiring" ? "SessionRetiring" : "synthetic-private-reason" };
            if (_mode == "discovery-rejected-malformed")
            {
                var malformed = new NetDataWriter(); _packets.Write(malformed, rejected);
                c.Peer.Send(malformed.CopyData()[..8], 1, DeliveryMethod.ReliableOrdered);
            }
            else Send(c, rejected);
            return;
        }
        c.User = packet.UserId; c.Zone = packet.InitialZoneId; c.Entity = ++_entity; c.Nonce = Guid.NewGuid().ToString("N");
        var account = _accounts.GetValueOrDefault(c.User);
        if (account == null) _accounts.Add(c.User, account = new());
        c.Epoch = ++account.Admissions;
        if (account.InitialEntity == 0) account.InitialEntity = c.Entity;
        else c.Entity = account.InitialEntity; // Product allocator legally recycles retired numeric IDs.
        FullSnapshot(c, account);
        c.Session = Guid.NewGuid().ToString("D");
        string manager = Config.Zones.Single(z => z.Id == c.Zone).ZoneManagerId;
        string acceptedManager = _mode == "discovery-accepted-manager" ? manager :
            _mode is "discovery-accepted-manager-n" or "discovery-accepted-n-permit-d" ? Guid.Parse(manager).ToString("N") : string.Empty;
        if (_mode == "discovery-accepted-manager-invalid") acceptedManager = Guid.Parse(manager).ToString("B");
        if (_mode == "discovery-accepted-manager-different") acceptedManager = Guid.NewGuid().ToString("N");
        Send(c, new SessionAcceptedPacket { ProtocolVersion = _mode is "legacy" or "discovery-legacy" ? 1 : 2, SessionId = c.Session, ZoneId = _mode == "discovery-wrong-zone" ? 1 : c.Zone,
            ZoneInstanceId = acceptedManager,
            CommandEpoch = c.Epoch, NextSequence = 1, ProgressRevision = account.Revision });
        if (_mode == "discovery-no-response") return;
        Send(c, new ZoneTransferredPacket { ZoneId = c.Zone, CoordinateProtocolVersion = 1, BootLifecycleId = _mode == "discovery-invalid-boot" ? new string('A', 32) : Boot(c.Zone), BindingNonce = c.Nonce });
        if (_mode == "closure-conflicting-accepted" && _accounts[c.User].Admissions > 1)
            Send(c, new SessionAcceptedPacket { ProtocolVersion = 2, SessionId = Guid.NewGuid().ToString("D"), ZoneId = c.Zone, CommandEpoch = c.Epoch, NextSequence = 1 });
    }

    private void Owner(ZoneBindingAcknowledgedPacket p, Connection c)
    {
        if (p.BindingNonce != c.Nonce || p.ZoneId != c.Zone || (Discovery && p.BootLifecycleId != Boot(c.Zone))) throw new ToolFailure("FixtureWrongBindingAck");
        c.Owner = true;
        var disabled = new AdventureOperationPermitPacket { SessionId = c.Session, ZoneId = c.Zone,
            ZoneInstanceId = Guid.Parse(Config.Zones.Single(z => z.Id == c.Zone).ZoneManagerId).ToString("N") };
        switch (_mode)
        {
            case "discovery-permit-sid": disabled.SessionId = Guid.NewGuid().ToString("D"); break;
            case "discovery-permit-zone": disabled.ZoneId = -1; break;
            case "discovery-permit-manager": disabled.ZoneInstanceId = Guid.NewGuid().ToString("D"); break;
            case "discovery-permit-manager-other-n": disabled.ZoneInstanceId = Guid.NewGuid().ToString("N"); break;
            case "discovery-permit-manager-d":
            case "discovery-accepted-n-permit-d": disabled.ZoneInstanceId = Guid.Parse(disabled.ZoneInstanceId).ToString("D"); break;
            case "discovery-permit-manager-braces": disabled.ZoneInstanceId = Guid.Parse(disabled.ZoneInstanceId).ToString("B"); break;
            case "discovery-permit-manager-x": disabled.ZoneInstanceId = Guid.Parse(disabled.ZoneInstanceId).ToString("X"); break;
            case "discovery-permit-manager-whitespace": disabled.ZoneInstanceId = " " + disabled.ZoneInstanceId; break;
            case "discovery-permit-manager-uppercase": disabled.ZoneInstanceId = disabled.ZoneInstanceId.ToUpperInvariant(); break;
            case "discovery-permit-manager-noncanonical": disabled.ZoneInstanceId = disabled.ZoneInstanceId.Insert(1, "-"); break;
            case "discovery-permit-manager-empty-guid": disabled.ZoneInstanceId = Guid.Empty.ToString("N"); break;
            case "discovery-permit-empty-manager": disabled.ZoneInstanceId = string.Empty; break;
            case "discovery-permit-generation": disabled.TransferGeneration = 1; break;
            case "discovery-permit-enable": disabled.IsAdventureMode = true; break;
            case "discovery-permit-token": disabled.AdventureOperationPermit = "synthetic-permit-not-for-report"; break;
            case "discovery-permit-epoch": disabled.AdventurePermitEpoch = 1; break;
            case "discovery-permit-expiry": disabled.ExpiresAtUnixMilliseconds = 1; break;
        }
        // Match the real Gateway ACK -> disabled normal permit -> gameplay frame route.
        Send(c, disabled);
        if (_mode == "discovery-unknown-prefix") { c.Peer.Send(Encoding.UTF8.GetBytes("synthetic-unknown-not-for-report"), 1, DeliveryMethod.ReliableOrdered); return; }
        if (_mode == "discovery-malformed-known")
        {
            var malformed = new NetDataWriter(); _packets.Write(malformed, new ZoneFramePayloadPacket());
            c.Peer.Send(malformed.CopyData()[..8], 0, DeliveryMethod.ReliableOrdered); return;
        }
        if (_mode == "discovery-unframed") { Send(c, new SpawnEntityPacket { EntityId = c.Entity, EntityType = "Player", IsOwner = true }, 0); return; }
        if (_mode == "discovery-wrong-nonce")
        {
            var bytes = new NetDataWriter(); _packets.Write(bytes, new SpawnEntityPacket { EntityId = c.Entity, EntityType = "Player", IsOwner = true });
            Send(c, new ZoneFramePayloadPacket { BindingNonce = "wrong", Payload = bytes.CopyData() }, 0); return;
        }
        if (_mode == "discovery-early-health") Frame(c, new NetworkPackets.Combat.EntityHealthPacket { EntityId = c.Entity, CurrentHealth = 100, MaxHealth = 100 });
        if (_mode == "discovery-early-death") Frame(c, new NetworkPackets.Combat.EntityDiedPacket { EntityId = c.Entity });
        Frame(c, new SpawnEntityPacket { EntityId = c.Entity, EntityType = "Player", IsOwner = true });
        Frame(c, new NetworkPackets.Combat.EntityHealthPacket { EntityId = c.Entity, CurrentHealth = _mode == "discovery-zero-hp" ? 0 : 100, MaxHealth = 100 });
        if (_mode == "discovery-death") Frame(c, new NetworkPackets.Combat.EntityDiedPacket { EntityId = c.Entity });
        if (_mode == "discovery-damage-zero") Frame(c, new NetworkPackets.Combat.EntityDamagedPacket { EntityId = c.Entity, RemainingHealth = 0 });
        if (_mode == "discovery-despawn") Frame(c, new DespawnEntityPacket { EntityId = c.Entity });
        if (_mode == "discovery-duplicate-owner") Frame(c, new SpawnEntityPacket { EntityId = c.Entity + 1, EntityType = "Player", IsOwner = true });
        if (_mode == "discovery-scene-missing") return;
        Frame(c, new AdminWorldSceneBindingPacket { ZoneId = c.Zone, ZoneName = Config.Zones.Single(z => z.Id == c.Zone).Name, BootLifecycleId = _mode == "discovery-scene-mismatch" ? Guid.NewGuid().ToString("N") : Boot(c.Zone), ClientScene = "StarterTown" });
        if (_mode == "discovery-authority-change") Send(c, new ZoneTransferredPacket { ZoneId = c.Zone, CoordinateProtocolVersion = 1, BootLifecycleId = Guid.NewGuid().ToString("N"), BindingNonce = Guid.NewGuid().ToString("N") });
    }

    private void FullSnapshot(Connection c, AccountState a)
    {
        var begin = new ProgressStateBatchBeginPacket { ProtocolVersion = 2, BatchSequence = c.Batch++, Kind = 1, ChangedDomainMask = 255, ProgressRevision = a.Revision,
            InventorySlotCount = 24, EquipmentSlotCount = 3, CurrencyCount = 1, StatusCount = 1, QuestCount = 6, QuestObjectiveCount = 13, SkillCount = 10, SkillLoadoutCount = 6,
            CompendiumCount = 18, ShopCatalogCount = 18, RecipeCount = 6, RecipeIngredientCount = 12 };
        Send(c, begin);
        for (int i = 0; i < 24; i++) Send(c, new InventorySlotStatePacket { SlotIndex = i });
        for (int i = 0; i < 3; i++) Send(c, new EquipmentSlotStatePacket { EquipSlot = i });
        Send(c, new CurrencyStatePacket()); Send(c, Status(a.Class));
        for (int i = 0; i < 6; i++)
        {
            int n = i == 0 ? 3 : 2; Send(c, new QuestStatePacket { QuestId = "fixture-q" + i, ObjectiveCount = n });
            for (int j = 0; j < n; j++) Send(c, new QuestObjectiveStatePacket { QuestId = "fixture-q" + i, ObjectiveIndex = j, Required = 1 });
        }
        for (int i = 0; i < 10; i++) Send(c, new SkillStatePacket { SkillId = "fixture-s" + i });
        for (int i = 0; i < 6; i++) Send(c, new SkillLoadoutStatePacket { Slot = i });
        for (int i = 0; i < 18; i++) { Send(c, new CompendiumEntryStatePacket { EntryId = "fixture-item" + i }); Send(c, new ShopCatalogEntryPacket { ItemId = "fixture-item" + i, MaxStack = 99 }); }
        for (int i = 0; i < 6; i++)
        {
            Send(c, new RecipeStatePacket { RecipeId = "fixture-r" + i, ResultItemId = "fixture-item0", ResultCount = 1, IngredientCount = 2 });
            for (int j = 0; j < 2; j++) Send(c, new RecipeIngredientStatePacket { RecipeId = "fixture-r" + i, IngredientIndex = j, ItemId = "fixture-i" + j, Count = 1 });
        }
        Send(c, End(begin));
    }

    private void ClassCommand(CharacterClassChangeRequestPacket p, Connection c)
    {
        if (Discovery) _discoveryCommands++;
        var a = _accounts[c.User];
        ReplayRecord? replay = null;
        if (_pendingReplayFixture)
        {
            var writer = new NetDataWriter(); _packets.Write(writer, p); byte[] bytes = writer.CopyData();
            var key = (c.Session, p.CommandEpoch, p.Sequence);
            if (_replayRecords.TryGetValue(key, out replay))
            {
                if (!bytes.AsSpan().SequenceEqual(replay.Bytes)) throw new ToolFailure("FixtureReplayBytesChanged");
                _replayDuplicates++;
                if (replay.Terminal != null)
                {
                    Send(c, replay.Terminal);
                    if (_mode == "replay-delayed-terminal") { Send(c, replay.Terminal); _duplicateAfterCompletion++; }
                    if (_mode == "replay-terminal-mismatch")
                    {
                        var changed = JsonSerializer.Deserialize<ProgressTerminalPacket>(JsonSerializer.Serialize(replay.Terminal))!;
                        changed.Message = "changed-terminal-field"; Send(c, changed); _changedTerminalFields++;
                    }
                    return;
                }
                if (_mode == "replay-busy-drain" && p.Sequence == 2 && Stopwatch.GetElapsedTime(replay.FirstSeen).TotalSeconds < 1.5)
                { _replaySilentBusy++; return; }
            }
            else
            {
                replay = new(bytes); _replayRecords.Add(key, replay);
                if (_mode == "replay-delayed-terminal" && p.Sequence > 1 &&
                    _replayRecords.TryGetValue((c.Session, p.CommandEpoch, p.Sequence - 1), out var prior) && prior.Terminal != null)
                { Send(c, prior.Terminal); _duplicateDuringNextPending++; }
                if (_mode == "replay-busy-drain") { _replaySilentBusy++; return; }
            }
        }
        if (p.ProtocolVersion != 2 || p.CommandEpoch != c.Epoch || p.Sequence != c.NextSequence || p.ExpectedProgressRevision != a.Revision || p.Class == a.Class)
            throw new ToolFailure("FixtureCommandMetadataMismatch");
        if (_mode == "unknown")
        {
            Send(c, new ProgressTerminalPacket { ProtocolVersion = 2, Operation = "SetCharacterClass", Outcome = "Unavailable", CommandEpoch = p.CommandEpoch, RequestedSequence = p.Sequence, NextSequence = p.Sequence, ProgressRevision = a.Revision }); return;
        }
        a.Class = p.Class; a.Revision++; c.NextSequence++;
        var begin = new ProgressStateBatchBeginPacket { ProtocolVersion = 2, BatchSequence = c.Batch++, Kind = 2, Operation = "SetCharacterClass", CommandEpoch = p.CommandEpoch, RequestedSequence = p.Sequence, ProgressRevision = a.Revision, ChangedDomainMask = 8, StatusCount = 1 };
        Send(c, begin); Send(c, Status(a.Class)); Send(c, End(begin));
        var terminal = new ProgressTerminalPacket { ProtocolVersion = 2, Operation = "SetCharacterClass", Outcome = "Ok", Recorded = true, CommandEpoch = p.CommandEpoch, RequestedSequence = p.Sequence, NextSequence = c.NextSequence, ProgressRevision = a.Revision };
        if (replay != null)
        {
            replay.Terminal = terminal; _replayEffects++;
            if (_mode is "replay-terminal-drop" or "replay-delayed-terminal" or "replay-terminal-mismatch") { _replayTerminalDrops++; return; }
        }
        Send(c, terminal);
    }

    private static StatusStatePacket Status(int value) => new() { Level = 1, Class = value, CurrentHealth = 100, MaxHealth = 100 };
    private static ProgressStateBatchEndPacket End(ProgressStateBatchBeginPacket p) => JsonSerializer.Deserialize<ProgressStateBatchEndPacket>(JsonSerializer.Serialize(p))!;
    private void Send(Connection c, object packet, byte channel = 1, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
    {
        var writer = new NetDataWriter(); Write(_packets, writer, packet); c.Peer.Send(writer, channel, method);
    }
    private void Frame(Connection c, object packet, byte channel = 0, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
    {
        var writer = new NetDataWriter(); Write(_packets, writer, packet);
        Send(c, new ZoneFramePayloadPacket { BindingNonce = c.Nonce, Payload = writer.CopyData() }, channel, method);
    }
    private static void Write(NetPacketProcessor processor, NetDataWriter writer, object packet) => typeof(WireFixture).GetMethod(nameof(WriteGeneric), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(packet.GetType()).Invoke(null, [processor, writer, packet]);
    private static void WriteGeneric<T>(NetPacketProcessor processor, NetDataWriter writer, T packet) where T : class, new() => processor.Write(writer, packet);

    private async Task Poll()
    {
        long next = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                lock (_gate)
                {
                    _net.PollEvents(); long now = Stopwatch.GetTimestamp();
                    if (now >= next)
                    {
                        next = now + Stopwatch.Frequency / 20; _ticks++;
                        foreach (var c in _connections.Values.Where(c => c.Owner)) Frame(c, new MoveUpdatePacket { EntityId = c.Entity, SnapshotSequence = ++c.Sequence, PositionX = (float)c.X, PositionZ = (float)c.Z }, 2, DeliveryMethod.Sequenced);
                    }
                }
                await Task.Delay(3, _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task Serve(HttpListener listener, int zone)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync().WaitAsync(_stop.Token);
                string text;
                bool hang = false;
                lock (_gate)
                {
                    int request = _metricRequests.GetValueOrDefault(zone) + 1; _metricRequests[zone] = request;
                    if (_mode is "missing" or "discovery-missing" && zone == 21 && request >= 3) { context.Response.StatusCode = 503; context.Response.Close(); continue; }
                    hang = _mode is "timeout" or "discovery-timeout" && zone == 21 && request >= 3;
                    int players = _connections.Values.Count(c => c.Owner && c.Zone == zone);
                    if (_mode == "discovery-residue" && _accounts.Count > 0) players = Math.Max(1, players);
                    if (_mode == "discovery-occupied" && zone == 21) players = 2;
                    text = _mode == "discovery-n0" && zone == 21 ? "" : MetricsText(_mode is "restart" or "discovery-restart" && zone == 21 && request >= 3 ? 1 : _ticks, players);
                }
                byte[] body = Encoding.UTF8.GetBytes(text); context.Response.ContentLength64 = body.Length;
                if (hang)
                {
                    // Deliver valid headers and an incomplete body: timeout must cover stream reads too.
                    await context.Response.OutputStream.WriteAsync(body.AsMemory(0, 1), _stop.Token);
                    await context.Response.OutputStream.FlushAsync(_stop.Token);
                    await Task.Delay(TimeSpan.FromSeconds(10), _stop.Token); context.Response.Close(); continue;
                }
                await context.Response.OutputStream.WriteAsync(body, _stop.Token); context.Response.Close();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (HttpListenerException) when (_stop.IsCancellationRequested) { }
    }

    internal static string MetricsText(long ticks, int players) => $"zoneserver_ticks_total {ticks}\nzoneserver_active_players {players}\nzoneserver_active_npcs 1\nzoneserver_frame_interval_seconds{{stat=\"last\"}} 0.05\nzoneserver_gc_heap_bytes 1000\nzoneserver_gateway_packets_total {ticks}\n";
    private static int FreePort(SocketType type) { using var socket = new Socket(AddressFamily.InterNetwork, type, type == SocketType.Stream ? ProtocolType.Tcp : ProtocolType.Udp); socket.Bind(new IPEndPoint(IPAddress.Loopback, 0)); return ((IPEndPoint)socket.LocalEndPoint!).Port; }

    internal static async Task<int> RunRetirementHello()
    {
        string root = Path.GetFullPath("outputs/startertown-zone-stage6-20261001/relogin-retirement-validation-v6");
        var results = new List<object>(); bool passed = true;
        try
        {
            foreach (string mode in new[] { "closure-wait", "closure-default", "closure-other", "closure-malformed", "closure-malformed-after-retiring", "closure-peer-loss", "closure-conflicting-accepted" })
            {
                using var fixture = new WireFixture(mode, root);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                var report = await new Runner(fixture.Config, fixture).Run(deadline.Token);
                bool success = mode == "closure-wait";
                bool ok = success ? report.Status == "observation_complete" && report.Accounts.All(a => a.AcceptedCount == 2 && a.ReloginVerified && a.NewSidVerified && a.NewBindingVerified &&
                    a.AdmissionRejections is { ComparisonMode: "ClosureFocused", SessionRetiring: > 0, OtherRejected: 0, HelloReplays: > 0, WaitState: "AcceptedAfterWait" }) && fixture._closureApplied && fixture._closureExactReplays >= 8
                    : report.Status == "observation_incomplete" && report.Failure?.Contains(mode switch
                    { "closure-malformed" or "closure-malformed-after-retiring" => "UnsupportedOrMalformedPacket", "closure-peer-loss" => "UnexpectedDisconnect", "closure-conflicting-accepted" => "InvalidV2AdmissionOrFullSnapshot", _ => "SessionRejected" }, StringComparison.Ordinal) == true;
                ok &= fixture._closureZeroBeforeReject && fixture._closureRejects >= 1 && fixture._closureAuthCalls == 16 && report.Commands.Length == 0;
                if (mode is "closure-default" or "closure-other" or "closure-malformed") ok &= fixture._closureExactReplays == 0;
                if (mode == "closure-default") ok &= report.Accounts.Any(a => a.AdmissionRejections is { ComparisonMode: "None", FirstReason: "SessionRetiring" });
                if (mode == "closure-other") ok &= report.Accounts.Any(a => a.AdmissionRejections is { FirstReason: "OtherRejected" });
                string serialized = JsonSerializer.Serialize(report);
                ok &= !serialized.Contains("synthetic-private-reason", StringComparison.Ordinal) && !serialized.Contains("fixture-token", StringComparison.Ordinal);
                passed &= ok;
                var result = new { mode, passed = ok, report.Status, report.Failure, physicalZeroBeforeReject = fixture._closureZeroBeforeReject,
                    controlledAppliedBoundary = fixture._closureApplied, rejected = fixture._closureRejects, exactHelloReplays = fixture._closureExactReplays,
                    authenticationCalls = fixture._closureAuthCalls, commandCount = report.Commands.Length, output = fixture.Config.Output };
                results.Add(result); Console.WriteLine(JsonSerializer.Serialize(result));
            }
            foreach (string mode in new[] { "discovery-rejected-retiring", "discovery-rejected-other", "discovery-rejected-malformed" })
            {
                using var fixture = new WireFixture(mode, root);
                var identity = new DiscoveryIdentityDocument(1, DateTimeOffset.UtcNow, new string('A', 64), fixture.Config.Zones.Select(z => new DiscoveryZoneIdentity(
                    z.Id, z.Name, z.MetricsUri, z.ProcessId, z.ProcessStartUtc, Path.GetFullPath("fixture-zone.exe"), new string('A', 64), z.BuildSha256, z.ZoneManagerId, z.RuntimeGeneration)).ToArray());
                var config = new DiscoveryConfiguration(fixture.Config.AuthUri, fixture.Config.GatewayHost, fixture.Config.GatewayPort, fixture.Config.ConnectionKey,
                    identity, new string('A', 64), "unused-post-path", fixture.Config.Output);
                using var bot = new DiscoveryClient(config, fixture, 0, identity.Zones[0]);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await bot.Authenticate(stop.Token); bot.Connect();
                long started = Stopwatch.GetTimestamp();
                while (bot.Failure == null && Stopwatch.GetElapsedTime(started).TotalSeconds < 3) { bot.Poll(); await Task.Delay(3); }
                var account = bot.Result();
                bool ok = mode == "discovery-rejected-malformed" ? account.Failure == "UnsupportedOrMalformedPacket" && account.AdmissionRejections?.Count == 0 :
                    account.Failure == "SessionRejected" && account.AdmissionRejections is { Count: 1, HelloReplays: 0, ComparisonMode: "None" } &&
                    account.AdmissionRejections.FirstReason == (mode == "discovery-rejected-retiring" ? "SessionRetiring" : "OtherRejected");
                ok &= !JsonSerializer.Serialize(account).Contains("synthetic-private-reason", StringComparison.Ordinal);
                passed &= ok; var result = new { mode, passed = ok, account.Failure, account.AdmissionRejections };
                results.Add(result); Console.WriteLine(JsonSerializer.Serialize(result));
            }
        }
        catch { passed = false; results.Add(new { failure = "RetirementHelloFixtureFailed" }); }
        string summary = Path.Combine(root, "retirement-hello-fixture-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json");
        await File.WriteAllTextAsync(summary, JsonSerializer.Serialize(new { passed, cases = results, productHost = false, tlsAuthTested = false,
            databaseTested = false, productAppliedTested = false, oldLiveCauseConfirmed = false }, Configuration.JsonOptions));
        Console.WriteLine(JsonSerializer.Serialize(new { passed, summary })); return passed ? 0 : 1;
    }

    internal static async Task<int> RunPendingReplay()
    {
        string outputRoot = Path.GetFullPath("outputs/startertown-zone-stage6-20261001/pending-replay-validation-v5-1");
        var results = new List<object>(); bool passed = true;
        try
        {
            foreach (string mode in new[] { "replay-busy-drain", "replay-delayed-terminal", "replay-terminal-mismatch", "unknown" })
            {
                using var fixture = new WireFixture(mode, outputRoot, pendingReplayFixture: true);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
                var report = await new Runner(fixture.Config, fixture).Run(deadline.Token);
                int completed = report.Commands.Count(c => c.Completed && c.Recorded && c.Outcome == "Ok");
                bool casePassed = mode == "unknown"
                    ? report.Status == "observation_incomplete" && report.Failure == "PhaseTimeout:final_command_drain" &&
                      report.Accounts.All(a => a.PendingCommand && a.PendingSequence == 1 && a.PendingReplays > 0) &&
                      completed == 0 && fixture._replayEffects == 0 && fixture._replayRecords.Count == 8
                    : report.Status == "observation_complete" && report.Accounts.All(a => !a.PendingCommand && a.ReloginVerified && a.NewSidVerified && a.PendingReplays > 0) &&
                      completed >= 16 && completed == fixture._replayEffects && fixture._replayRecords.Count == fixture._replayEffects &&
                      report.Commands.GroupBy(c => (c.Account, c.Epoch, c.Sequence)).All(g => g.Count() == 1) && fixture._replayDuplicates > 0;
                if (mode == "replay-busy-drain") casePassed &= fixture._replaySilentBusy >= 24 && report.Commands.Count(c => c.Sequence == 2 && c.Completed && c.ElapsedMs >= 1500) == 8 &&
                    report.Phases.Single(p => p.Phase == "final_command_drain") is { Completed: true, Seconds: >= 0.5 };
                if (mode == "replay-delayed-terminal") casePassed &= fixture._replayTerminalDrops == completed &&
                    fixture._duplicateAfterCompletion == completed && fixture._duplicateDuringNextPending >= 8 &&
                    report.Accounts.Sum(a => a.CompletedTerminalDuplicates) == fixture._duplicateAfterCompletion + fixture._duplicateDuringNextPending;
                if (mode == "replay-terminal-mismatch") casePassed = report.Status == "observation_incomplete" &&
                    report.Failure?.Contains("UnexpectedTerminal", StringComparison.Ordinal) == true && fixture._changedTerminalFields > 0 &&
                    fixture._replayEffects == fixture._replayRecords.Count && report.Accounts.All(a => a.CompletedTerminalDuplicates == 0);
                passed &= casePassed;
                var result = new { mode, passed = casePassed, report.Status, report.Failure, completed, canonicalEffects = fixture._replayEffects,
                    distinctKeys = fixture._replayRecords.Count, immutableDuplicates = fixture._replayDuplicates,
                    silentBusy = fixture._replaySilentBusy, droppedTerminals = fixture._replayTerminalDrops,
                    duplicateAfterCompletion = fixture._duplicateAfterCompletion, duplicateDuringNextPending = fixture._duplicateDuringNextPending,
                    ignoredTerminalDuplicates = report.Accounts.Sum(a => a.CompletedTerminalDuplicates), changedTerminalFields = fixture._changedTerminalFields, output = fixture.Config.Output };
                results.Add(result); Console.WriteLine(JsonSerializer.Serialize(result));
            }
        }
        catch { passed = false; results.Add(new { failure = "PendingReplayFixtureFailed" }); }
        string summary = Path.Combine(outputRoot, "pending-replay-fixture-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json");
        await File.WriteAllTextAsync(summary, JsonSerializer.Serialize(new { passed, cases = results, productHost = false, tlsAuthTested = false, databaseTested = false }, Configuration.JsonOptions));
        Console.WriteLine(JsonSerializer.Serialize(new { passed, summary })); return passed ? 0 : 1;
    }

    internal static async Task<int> Run()
    {
        try
        {
            var results = new List<object>(); bool passed = true;
            foreach (string mode in new[] { "normal", "legacy", "missing", "timeout", "restart", "no-movement", "unknown" })
            {
                using var fixture = new WireFixture(mode);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
                var report = await new Runner(fixture.Config, fixture).Run(deadline.Token);
                bool casePassed = mode switch
                {
                    "normal" => report.Status == "observation_complete" && report.Accounts.Length == 8 && report.Accounts.All(a => a.ReloginVerified && a.NewSidVerified && a.NewBindingVerified && !a.EntityIdChanged && a.OwnerSnapshots > 1 && a.Displacement >= .1) &&
                        report.Commands.Count(c => c.Completed && c.Recorded && c.Outcome == "Ok") >= 8 && report.ZoneObservations.All(z => z.WindowSampleCount > 0 && z.TickAdvances > 0),
                    "legacy" => report.Status == "observation_incomplete" && report.Failure?.Contains("InvalidV2AdmissionOrFullSnapshot") == true && report.PureObservationSeconds == 0,
                    "missing" => report.Status == "observation_incomplete" && report.Failure == "MetricsHttpFailure",
                    "timeout" => report.Status == "observation_incomplete" && report.Failure == "MetricsTimeout",
                    "restart" => report.Status == "observation_incomplete" && report.Failure == "MetricsCounterReset" && report.ZoneObservations.Any(z => z.CounterResets > 0),
                    "no-movement" => report.Status == "observation_incomplete" && report.Failure?.Contains("MovementNotObserved") == true && report.Accounts.All(a => a.MovementSent > 0 && a.Displacement == 0),
                    "unknown" => report.Status == "observation_incomplete" && report.Failure == "PhaseTimeout:final_command_drain" && report.Accounts.All(a => a.PendingCommand && a.PendingEpoch > 0 && a.PendingSequence > 0) && report.Commands.All(c => !c.Completed),
                    _ => false
                };
                passed &= casePassed;
                var result = new { mode, passed = casePassed, report.Status, report.Failure, report.PureObservationSeconds, output = fixture.Config.Output };
                results.Add(result); Console.WriteLine(JsonSerializer.Serialize(result));
            }
            string summary = Path.GetFullPath("outputs/startertown-zone-stage6-20261001/remote-load-validation/wire-fixture-results-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json");
            await File.WriteAllTextAsync(summary, JsonSerializer.Serialize(new { fixture = "controlled_loopback_wire", passed, cases = results, productHost = false, tlsAuthTested = false }, Configuration.JsonOptions));
            Console.WriteLine(JsonSerializer.Serialize(new { fixture = "controlled_loopback_wire", passed, summary, productHost = false, tlsAuthTested = false }));
            return passed ? 0 : 1;
        }
        catch { Console.WriteLine("{\"fixture\":\"controlled_loopback_wire\",\"passed\":false,\"failure\":\"FixtureExecutionFailed\"}"); return 1; }
    }
    internal static async Task<int> RunDiscovery()
    {
        try
        {
            var results = new List<object>(); bool passed = true;
            string[] modes = ["normal", "early-health", "legacy", "wrong-zone", "invalid-boot", "unframed", "wrong-nonce", "scene-mismatch", "scene-missing", "duplicate-owner", "zero-hp", "death", "damage-zero", "early-death", "despawn", "authority-change", "missing", "timeout", "n0", "restart", "occupied", "residue", "post-changed", "post-stale", "post-missing", "post-existing", "cancel", "no-response",
                "accepted-manager", "permit-sid", "permit-zone", "permit-manager", "permit-empty-manager", "permit-generation", "permit-enable", "permit-token", "permit-epoch", "permit-expiry", "unknown-prefix", "malformed-known",
                "accepted-manager-n", "permit-manager-d", "accepted-n-permit-d", "accepted-manager-invalid", "accepted-manager-different",
                "permit-manager-other-n", "permit-manager-braces", "permit-manager-x", "permit-manager-whitespace", "permit-manager-uppercase", "permit-manager-noncanonical", "permit-manager-empty-guid"];
            foreach (string mode in modes)
            {
                using var fixture = new WireFixture("discovery-" + mode);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var before = new DiscoveryIdentityDocument(1, DateTimeOffset.UtcNow, new string('A', 64), fixture.Config.Zones.Select(z => new DiscoveryZoneIdentity(
                    z.Id, z.Name, z.MetricsUri, z.ProcessId, z.ProcessStartUtc, Path.GetFullPath("fixture-zone.exe"), new string('A', 64), z.BuildSha256, z.ZoneManagerId, z.RuntimeGeneration)).ToArray());
                string beforePath = fixture.Config.Output + "-before.json", postPath = fixture.Config.Output + "-post.json";
                await File.WriteAllTextAsync(beforePath, JsonSerializer.Serialize(before, Configuration.JsonOptions));
                var input = DiscoveryConfiguration.ReadIdentity(beforePath);
                var config = new DiscoveryConfiguration(fixture.Config.AuthUri, fixture.Config.GatewayHost, fixture.Config.GatewayPort, fixture.Config.ConnectionKey,
                    input.Identity, input.Hash, postPath, fixture.Config.Output);
                Task parent = Task.CompletedTask;
                if (mode == "post-existing") await File.WriteAllTextAsync(postPath, JsonSerializer.Serialize(before, Configuration.JsonOptions));
                else if (mode != "post-missing") parent = SimulateParentPost(config, mode, deadline);
                DiscoveryReport? report = null; string? refused = null;
                try { report = await new DiscoveryRunner(config, fixture, new(4, 4, 1, .15, 5)).Run(deadline.Token); }
                catch (ToolFailure error) { refused = error.Code; }
                finally { deadline.Cancel(); try { await parent; } catch (OperationCanceledException) { } }
                bool manifestExists = File.Exists(Path.Combine(config.Output, "manifest.json"));
                bool success = mode is "normal" or "early-health" or "accepted-manager" or "accepted-manager-n" or "permit-manager-d" or "accepted-n-permit-d";
                bool casePassed;
                if (success)
                {
                    var manifest = manifestExists ? JsonSerializer.Deserialize<ZoneTarget[]>(await File.ReadAllTextAsync(Path.Combine(config.Output, "manifest.json")), Configuration.JsonOptions) : null;
                    casePassed = report is { Status: "boot_discovery_complete", CleanupConfirmed: true, IndependentPidBootAuthentication: false, Stage6Complete: false, PerformancePassClaimed: false } &&
                        report.Accounts.Length == 4 && report.Accounts.All(a => a.Accepted && a.BindingAcknowledged && a.OwnerCurrentHealth > 0 && a.SceneMatched && a.Disconnected && a.BootLifecycleId == fixture.Boot(a.ZoneId)) &&
                        report.ParentPostIdentity != null && report.Phases.All(p => p.Completed) && report.ZoneObservations.All(o =>
                        { var element = JsonSerializer.SerializeToElement(o); return element.GetProperty("ZeroBefore").GetBoolean() && element.GetProperty("OneReady").GetBoolean() && element.GetProperty("ZeroAfter").GetBoolean(); }) &&
                        manifest is { Length: 4 } && fixture._discoveryCommands == 0;
                    if (manifest != null) Configuration.ValidateZones(manifest);
                }
                else if (mode == "post-existing") casePassed = refused == "PostIdentityMustBeAbsentAtStart" && report == null && !manifestExists && fixture._accounts.Count == 0;
                else
                {
                    string? error = report?.Failure;
                    string expected = mode switch
                    {
                        "legacy" or "wrong-zone" => "InvalidV2AdmissionOrFullSnapshot", "invalid-boot" => "InvalidDiscoveryControlBinding", "unframed" => "UnframedGameplayPacket",
                        "wrong-nonce" => "InvalidDiscoveryZoneFrame", "scene-mismatch" => "DiscoverySceneIdentityMismatch", "duplicate-owner" or "early-death" => "InvalidOrDuplicateDiscoveryOwner",
                        "zero-hp" or "damage-zero" => "DiscoveryOwnerNotAlive", "death" => "DiscoveryOwnerDied", "despawn" => "DiscoveryOwnerRetired", "authority-change" => "UnexpectedAuthorityChange",
                        "missing" => "MetricsHttpFailure", "timeout" => "MetricsTimeout", "n0" => "MissingOrZeroMetrics", "restart" => "MetricsCounterReset", "occupied" => "UnexpectedDiscoveryOccupancy",
                        "residue" => "CleanupUnconfirmed", "post-changed" or "post-stale" => "ParentIdentityRecheckMismatch", "cancel" => "Canceled", _ => "PhaseTimeout"
                    };
                    if (mode.StartsWith("permit-", StringComparison.Ordinal)) expected = "InvalidDiscoveryDisabledPermit";
                    if (mode is "accepted-manager-invalid" or "accepted-manager-different") expected = "InvalidV2AdmissionOrFullSnapshot";
                    if (mode == "unknown-prefix") expected = "UnsupportedOrMalformedPacket";
                    if (mode == "malformed-known") expected = "InvalidDiscoveryZoneFrame";
                    casePassed = report?.Status == "boot_discovery_incomplete" && error?.Contains(expected, StringComparison.Ordinal) == true && !manifestExists && fixture._discoveryCommands == 0;
                    if (mode.StartsWith("permit-", StringComparison.Ordinal)) casePassed &= report!.Accounts.Any(a => a.PacketFailure is { KnownPacketName: "AdventureOperationPermitPacket", Scope: "OuterDatagram", ExceptionType: "ToolFailure" });
                    if (mode == "unknown-prefix") casePassed &= report!.Accounts.Any(a => a.PacketFailure is { KnownPacketName: null, UnknownPrefixSha256.Length: 64, ReasonCode: "UnknownPacketPrefix" });
                    if (mode == "malformed-known") casePassed &= report!.Accounts.Any(a => a.PacketFailure is { KnownPacketName: "ZoneFramePayloadPacket", UnknownPrefixSha256: null, ReasonCode: "KnownPacketDispatchFailed" });
                    if (mode == "occupied" || mode == "n0") casePassed &= fixture._accounts.Count == 0;
                    if (mode == "residue") casePassed &= report?.CleanupConfirmed == false;
                }
                passed &= casePassed;
                var result = new { mode, passed = casePassed, status = report?.Status ?? "refused", failure = report?.Failure ?? refused, cleanup = report?.CleanupConfirmed,
                    manifestExists, commandsReceived = fixture._discoveryCommands, output = config.Output };
                results.Add(result); Console.WriteLine(JsonSerializer.Serialize(result));
            }
            using (var regular = new WireFixture("normal"))
            {
                var wrong = regular.Config with { Zones = regular.Config.Zones.Select(z => z with { BootLifecycleId = "deliberately-wrong-boot-" + z.Id }).ToArray(), DurationSeconds = 5, SaveEverySeconds = 0 };
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var report = await new Runner(wrong, regular).Run(deadline.Token);
                bool refused = report.Status == "observation_incomplete" && report.Failure?.Contains("UnsupportedTransferOrZoneIdentity") == true && report.PureObservationSeconds == 0;
                passed &= refused;
                var result = new { mode = "regular-exact-boot-refusal", passed = refused, report.Status, report.Failure, report.PureObservationSeconds, output = wrong.Output };
                results.Add(result); Console.WriteLine(JsonSerializer.Serialize(result));
            }
            string summary = Path.GetFullPath("outputs/startertown-zone-stage6-20261001/remote-load-validation/discovery-fixture-results-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json");
            await File.WriteAllTextAsync(summary, JsonSerializer.Serialize(new { fixture = "controlled_loopback_boot_discovery", passed, cases = results, productHost = false, tlsAuthTested = false, remotePidAuthenticated = false }, Configuration.JsonOptions));
            Console.WriteLine(JsonSerializer.Serialize(new { fixture = "controlled_loopback_boot_discovery", passed, summary })); return passed ? 0 : 1;
        }
        catch { Console.WriteLine("{\"fixture\":\"controlled_loopback_boot_discovery\",\"passed\":false,\"failure\":\"FixtureExecutionFailed\"}"); return 1; }
    }
    private static async Task SimulateParentPost(DiscoveryConfiguration config, string mode, CancellationTokenSource deadline)
    {
        string checkpoint = Path.Combine(config.Output, "awaiting-parent-identity.json");
        while (!File.Exists(checkpoint)) await Task.Delay(10, deadline.Token);
        if (mode == "cancel") { deadline.Cancel(); return; }
        var post = config.Identity with { ParentEvidenceCapturedUtc = DateTimeOffset.UtcNow, ParentEvidenceSha256 = new string('B', 64) };
        if (mode == "post-changed") post = post with { Zones = post.Zones.Select((z, index) => index == 0 ? z with { RuntimeGeneration = z.RuntimeGeneration + 1 } : z).ToArray() };
        if (mode == "post-stale") post = post with { ParentEvidenceCapturedUtc = config.Identity.ParentEvidenceCapturedUtc };
        string staging = config.PostIdentityPath + ".staging";
        await File.WriteAllTextAsync(staging, JsonSerializer.Serialize(post, Configuration.JsonOptions), deadline.Token);
        File.Move(staging, config.PostIdentityPath);
    }
    public void Dispose()
    {
        _stop.Cancel(); foreach (var http in _http) http.Close();
        try { Task.WhenAll(_tasks).GetAwaiter().GetResult(); } finally { _net.Stop(); _stop.Dispose(); }
    }
}
