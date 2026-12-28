using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using NetworkPackets.Entity;
using NetworkPackets.Movement;
using NetworkPackets.Zone;

namespace StarterTown.RemoteLoad;

internal sealed record DiscoveryAccountResult(int Account, int ZoneId, bool Accepted, long Epoch, long NextSequence,
    long Revision, string? BootLifecycleId, string? BindingNonceSha256, bool BindingAcknowledged, int OwnerEntityId,
    int? OwnerCurrentHealth, int? OwnerMaxHealth, int? SnapshotCurrentHealth, bool SceneMatched,
    string? ClientScene, long FramedPackets, bool PlannedDisconnect, bool Disconnected, string? Failure,
    PacketFailureDiagnostic? PacketFailure = null, AdmissionRejections? AdmissionRejections = null);

/// <summary>A separate passive admission client. Unknown Boot becomes evidence only after framed alive-owner and scene checks.</summary>
internal sealed class DiscoveryClient : IDisposable
{
    private readonly DiscoveryConfiguration _config;
    private readonly DiscoveryZoneIdentity _zone;
    private readonly IAuthentication _auth;
    private readonly string _username = Authentication.CreateTestUsername(discovery: true);
    private readonly string _password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private string _user = "", _token = "", _boot = "", _nonce = "", _scene = "";
    private string _acceptedSession = "", _acceptedManager = "";
    private int _acceptedZone, _acceptedGeneration;
    private readonly NetManager _net;
    private readonly DiagnosticPacketProcessor _packets = new();
    private readonly BatchState _batch = new();
    private readonly RetirementHello _rejections = new();
    private readonly ClientProgressCommandState _canonical = new();
    private readonly Dictionary<int, (int Current, int Maximum)> _earlyHealth = [];
    private readonly HashSet<int> _earlyRetired = [];
    private NetPeer? _peer;
    private byte _channel;
    private bool _framed, _accepted, _ack, _sceneMatched, _plannedDisconnect, _connectedOnce;
    private int _entity;
    private int? _hp, _max, _snapshotHp;
    private long _frames;
    private double _originX, _originY, _originZ;
    internal int Account { get; }
    internal string? Failure { get; private set; }
    internal List<AuthSample> AuthSamples { get; } = [];
    internal bool Ready => Failure == null && _peer?.ConnectionState == ConnectionState.Connected && _accepted && _ack && _entity != 0 && _hp > 0 && _max >= _hp && _snapshotHp > 0 && _sceneMatched;
    internal bool Disconnected => _peer == null;
    internal DiscoveryClient(DiscoveryConfiguration config, IAuthentication auth, int account, DiscoveryZoneIdentity zone)
    {
        _config = config; _auth = auth; _zone = zone; Account = account;
        var listener = new EventBasedNetListener();
        _net = new NetManager(listener) { ChannelsCount = 3, UpdateTime = 1, AutoRecycle = true };
        RegisterPackets();
        listener.PeerConnectedEvent += peer =>
        {
            if (_connectedOnce || _plannedDisconnect || Failure != null) { peer.Disconnect(); Fail("UnexpectedPeerGeneration"); return; }
            _connectedOnce = true; _peer = peer;
            Send(new SessionHello2Packet { ProtocolVersion = 2, AuthToken = _token, UserId = _user, InitialZoneId = _zone.Id, InitialZoneName = _zone.Name });
        };
        listener.PeerDisconnectedEvent += (peer, _) =>
        {
            if (peer != _peer) return;
            _peer = null; if (!_plannedDisconnect) Fail("UnexpectedDisconnect");
        };
        listener.NetworkReceiveEvent += (peer, reader, channel, _) =>
        {
            if (peer != _peer || Failure != null || _plannedDisconnect) return;
            try { _channel = channel; _packets.ReadObserved(reader, false, channel); }
            catch (ToolFailure error) { Fail(error.Code); }
            catch { Fail("UnsupportedOrMalformedPacket"); }
        };
        if (!_net.Start()) throw new ToolFailure("UdpStartFailed");
    }
    private void RegisterPackets()
    {
        var controls = new HashSet<string>(StringComparer.Ordinal)
        {
            "SessionAcceptedPacket", "SessionRejectedPacket", "AdventureOperationPermitPacket", "ProgressTerminalPacket", "ProgressStateBatchBeginPacket", "ProgressStateBatchEndPacket",
            "InventorySlotStatePacket", "EquipmentSlotStatePacket", "CurrencyStatePacket", "StatusStatePacket", "QuestStatePacket", "QuestObjectiveStatePacket",
            "SkillStatePacket", "SkillLoadoutStatePacket", "CompendiumEntryStatePacket", "ShopCatalogEntryPacket", "ItemDisplayEntryPacket", "RecipeStatePacket", "RecipeIngredientStatePacket",
            "PartyStatePacket", "PartyMemberStatePacket", "GuildStatePacket", "GuildMemberStatePacket", "ActivityLogPacket", "GuildTerminal2Packet", "GuildState2BeginPacket",
            "GuildState2MemberPacket", "GuildState2EndPacket", "GuildInviteDelivery2Packet", "GuildCandidatePacket", "PartyCandidatePacket", "PartyInvitePacket", "GuildInvitePacket",
            "FriendSnapshotBeginPacket", "FriendSnapshotEntryPacket", "FriendSnapshotEndPacket", "FriendOperationResultPacket", "FriendCandidateBeginPacket", "FriendCandidatePacket", "FriendCandidateEndPacket"
        };
        MethodInfo register = typeof(DiscoveryClient).GetMethod(nameof(Register), BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (Type type in typeof(SessionAcceptedPacket).Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && t.Name.EndsWith("Packet") &&
            (controls.Contains(t.Name) || t.Namespace is "NetworkPackets.Entity" or "NetworkPackets.Movement" or "NetworkPackets.Zone" or "NetworkPackets.Combat"))) register.MakeGenericMethod(type).Invoke(this, null);
    }
    private void Register<T>() where T : class, new() => _packets.RegisterObserved<T>(p => Handle(p));
    internal async Task Authenticate(CancellationToken stop)
    {
        try { var login = await _auth.Authenticate(_username, _password, true, sample => AuthSamples.Add(sample), stop); _user = login.UserId; _token = login.Token; }
        catch (ToolFailure error) { Fail(error.Code); }
        catch { Fail("AuthRpcFailed"); }
    }
    internal void Connect()
    {
        if (Failure != null || _user.Length == 0 || _connectedOnce || _plannedDisconnect) throw new ToolFailure("InvalidDiscoveryConnect");
        _rejections.BeginAdmission((long)(System.Diagnostics.Stopwatch.GetTimestamp() * (1000d / System.Diagnostics.Stopwatch.Frequency)));
        _peer = _net.Connect(_config.GatewayHost, _config.GatewayPort, _config.ConnectionKey);
    }
    private void Handle(object packet)
    {
        bool gameplay = packet.GetType().Namespace is "NetworkPackets.Entity" or "NetworkPackets.Movement" or "NetworkPackets.Combat" || packet is AdminWorldSceneBindingPacket;
        if (gameplay && (!_framed || !_accepted || !_ack)) throw new ToolFailure("UnframedGameplayPacket");
        if (!gameplay && packet is not ZoneFramePayloadPacket && (_framed || _channel != 1)) throw new ToolFailure("InvalidControlPacketChannel");
        switch (packet)
        {
            case ProgressStateBatchBeginPacket begin:
                if (_accepted || begin.Kind != 1) throw new ToolFailure("UnexpectedDiscoveryCanonicalBatch");
                _batch.Begin(begin); break;
            case StatusStatePacket status:
                _batch.Observe(status);
                if (status.MaxHealth <= 0 || status.CurrentHealth <= 0) throw new ToolFailure("SnapshotOwnerNotAlive");
                _snapshotHp = status.CurrentHealth; break;
            case ProgressStateBatchEndPacket end: _batch.End(end); break;
            case SessionAcceptedPacket accepted:
                if (_accepted || _batch.Completed is not { Kind: 1 } full || full.ProgressRevision != accepted.ProgressRevision || accepted.ZoneId != _zone.Id || accepted.IsAdventureMode || _snapshotHp <= 0 ||
                    accepted.ZoneInstanceId == null || accepted.TransferGeneration < 0 || (accepted.ZoneInstanceId.Length > 0 && !SameCanonicalManager(accepted.ZoneInstanceId, _zone.ZoneManagerId)) ||
                    !_canonical.ApplyAccepted(new ClientProgressIdentity(_user, accepted.SessionId), accepted.ProtocolVersion, accepted.CommandEpoch, accepted.NextSequence, accepted.ProgressRevision)) throw new ToolFailure("InvalidV2AdmissionOrFullSnapshot");
                _acceptedSession = accepted.SessionId; _acceptedZone = accepted.ZoneId;
                _acceptedManager = accepted.ZoneInstanceId; _acceptedGeneration = accepted.TransferGeneration;
                _accepted = true; _batch.ConsumeCompleted(); break;
            case AdventureOperationPermitPacket permit:
                if (!_accepted || !_ack || permit.IsAdventureMode || permit.AdventureOperationPermit != string.Empty ||
                    permit.AdventurePermitEpoch != 0 || permit.ExpiresAtUnixMilliseconds != 0 ||
                    permit.SessionId != _acceptedSession || permit.ZoneId != _acceptedZone || permit.TransferGeneration != _acceptedGeneration ||
                    !SameCanonicalManager(permit.ZoneInstanceId, _zone.ZoneManagerId) ||
                    (_acceptedManager.Length > 0 && !SameCanonicalManager(permit.ZoneInstanceId, _acceptedManager))) throw new ToolFailure("InvalidDiscoveryDisabledPermit");
                break;
            case SessionRejectedPacket rejected:
                _rejections.Reject(rejected.Reason, "Discovery", (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (1000d / System.Diagnostics.Stopwatch.Frequency)));
                throw new ToolFailure("SessionRejected");
            case ProgressTerminalPacket: throw new ToolFailure("UnexpectedDiscoveryTerminal");
            case ZoneTransferredPacket binding:
                if (_framed || !_accepted || binding.ZoneId != _zone.Id || !DiscoveryConfiguration.CanonicalBoot(binding.BootLifecycleId) || string.IsNullOrWhiteSpace(binding.BindingNonce) || binding.BindingNonce.Length > 128 ||
                    binding.CoordinateProtocolVersion != 1 || !double.IsFinite(binding.OriginX) || !double.IsFinite(binding.OriginY) || !double.IsFinite(binding.OriginZ)) throw new ToolFailure("InvalidDiscoveryControlBinding");
                if (_nonce.Length > 0 && (_nonce != binding.BindingNonce || _boot != binding.BootLifecycleId || _originX != binding.OriginX || _originY != binding.OriginY || _originZ != binding.OriginZ)) throw new ToolFailure("UnexpectedAuthorityChange");
                _boot = binding.BootLifecycleId; _nonce = binding.BindingNonce;
                _originX = binding.OriginX; _originY = binding.OriginY; _originZ = binding.OriginZ;
                Send(new ZoneBindingAcknowledgedPacket { ZoneId = _zone.Id, BootLifecycleId = _boot, BindingNonce = _nonce }); _ack = true; break;
            case ZoneFramePayloadPacket frame:
                if (_framed || !_ack || frame.Payload == null || frame.Payload.Length is 0 or > 1024 * 1024 || frame.BindingNonce != _nonce) throw new ToolFailure("InvalidDiscoveryZoneFrame");
                _framed = true; _frames++;
                try { _packets.ReadObserved(new NetDataReader(frame.Payload), true, _channel); } finally { _framed = false; }
                break;
            case SpawnEntityPacket spawn when spawn.IsOwner:
                if (_entity != 0 || spawn.EntityId == 0 || !float.IsFinite(spawn.X) || !float.IsFinite(spawn.Y) || !float.IsFinite(spawn.Z) || _earlyRetired.Contains(spawn.EntityId)) throw new ToolFailure("InvalidOrDuplicateDiscoveryOwner");
                _entity = spawn.EntityId;
                if (_earlyHealth.TryGetValue(_entity, out var stagedHealth)) Health(_entity, stagedHealth.Current, stagedHealth.Maximum);
                _earlyHealth.Clear(); _earlyRetired.Clear(); break;
            case EntityHealthPacket health: Health(health.EntityId, health.CurrentHealth, health.MaxHealth); break;
            case EntityDamagedPacket damage:
                if (damage.EntityId == _entity && damage.RemainingHealth <= 0) throw new ToolFailure("DiscoveryOwnerNotAlive");
                if (_entity == 0 && damage.RemainingHealth <= 0) EarlyRetired(damage.EntityId);
                break;
            case EntityDiedPacket death:
                if (death.EntityId == _entity) throw new ToolFailure("DiscoveryOwnerDied");
                if (_entity == 0) EarlyRetired(death.EntityId); break;
            case DespawnEntityPacket retired:
                if (retired.EntityId == _entity) throw new ToolFailure("DiscoveryOwnerRetired");
                if (_entity == 0) EarlyRetired(retired.EntityId); break;
            case AdminWorldSceneBindingPacket scene:
                if (scene.ZoneId != _zone.Id || scene.ZoneName != _zone.Name || scene.BootLifecycleId != _boot || string.IsNullOrWhiteSpace(scene.ClientScene) || scene.ClientScene.Length > 256) throw new ToolFailure("DiscoverySceneIdentityMismatch");
                if (_sceneMatched && scene.ClientScene != _scene) throw new ToolFailure("DiscoverySceneChanged");
                _scene = scene.ClientScene; _sceneMatched = true; break;
            case MoveUpdatePacket move when move.EntityId == _entity:
                if (!float.IsFinite(move.PositionX) || !float.IsFinite(move.PositionY) || !float.IsFinite(move.PositionZ)) throw new ToolFailure("InvalidOwnerSnapshot"); break;
            default: _batch.Observe(packet); break;
        }
    }
    private static bool SameCanonicalManager(string value, string expected)
    {
        static bool Parse(string text, out Guid id)
        {
            id = Guid.Empty;
            if (text == null || text.Length is not (32 or 36)) return false;
            string format = text.Length == 32 ? "N" : "D";
            return Guid.TryParseExact(text, format, out id) && id != Guid.Empty && id.ToString(format) == text;
        }
        return Parse(value, out Guid actual) && Parse(expected, out Guid identity) && actual == identity;
    }
    private void EarlyRetired(int id) { if (_earlyRetired.Count >= 64 && !_earlyRetired.Contains(id)) throw new ToolFailure("DiscoveryEarlyEntityBudgetExceeded"); _earlyRetired.Add(id); }
    private void Health(int id, int current, int maximum)
    {
        if (id == _entity && _entity != 0)
        {
            if (maximum <= 0 || current <= 0 || current > maximum) throw new ToolFailure("DiscoveryOwnerNotAlive");
            _hp = current; _max = maximum;
        }
        else if (_entity == 0)
        {
            if (_earlyHealth.Count >= 64 && !_earlyHealth.ContainsKey(id)) throw new ToolFailure("DiscoveryEarlyEntityBudgetExceeded");
            // Once observed dead, a later positive sample cannot revive this admission.
            if (current <= 0) EarlyRetired(id);
            _earlyHealth[id] = (current, maximum);
        }
    }
    private void Send<T>(T packet) where T : class, new()
    { if (_peer == null) throw new ToolFailure("NoCurrentPeer"); var writer = new NetDataWriter(); _packets.Write(writer, packet); _peer.Send(writer, 1, DeliveryMethod.ReliableOrdered); }
    internal void Poll() => _net.PollEvents();
    internal void Disconnect() { _plannedDisconnect = true; _peer?.Disconnect(); }
    private void Fail(string failure) => Failure ??= failure;
    internal DiscoveryAccountResult Result() => new(Account, _zone.Id, _accepted, _canonical.CommandEpoch, _canonical.NextSequence, _canonical.ProgressRevision,
        _boot.Length == 0 ? null : _boot, _nonce.Length == 0 ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_nonce))), _ack,
        _entity, _hp, _max, _snapshotHp, _sceneMatched, _scene.Length == 0 ? null : _scene, _frames, _plannedDisconnect, Disconnected, Failure, _packets.FirstFailure, _rejections.Result());
    public void Dispose() { _plannedDisconnect = true; _net.Stop(); _peer = null; _user = _token = ""; }
}
