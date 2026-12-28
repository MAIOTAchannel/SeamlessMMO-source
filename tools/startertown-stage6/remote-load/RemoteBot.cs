using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Entity;
using NetworkPackets.Movement;
using NetworkPackets.Zone;

namespace StarterTown.RemoteLoad;

internal sealed record CommandResult(int Account, long Epoch, long Sequence, long ExpectedRevision, long Revision,
    string Outcome, bool Recorded, bool Completed, double ElapsedMs);
internal sealed record BotResult(int Account, int RequestedZone, int CurrentZone, string? BootLifecycleId,
    int EntityId, long AcceptedCount, long OwnerSpawns, long MovementSent, long OwnerSnapshots,
    long SequenceAdvances, double Displacement, long OldBindingFramesDiscarded, long Disconnects,
    long Epoch, long Sequence, long Revision, bool PendingCommand, bool ReloginVerified, bool NewSidVerified,
    int ObservationEntityId, int ReloginEntityId, bool EntityIdChanged, bool NewBindingVerified,
    long? PendingEpoch, long? PendingSequence, long? PendingExpectedRevision, long SnapshotGapSamples, double? MeanSnapshotGapMs, double? MaxSnapshotGapMs, string? Failure,
    string? UserIdSha256, int? FinalReloginClass, PacketFailureDiagnostic? PacketFailure = null,
    long PendingReplays = 0, bool PendingReplayLimitReached = false, long CompletedTerminalDuplicates = 0,
    AdmissionRejections? AdmissionRejections = null);

internal sealed class RemoteBot : IDisposable
{
    private readonly Configuration _config;
    private readonly IAuthentication _auth;
    private readonly ZoneTarget _target;
    private readonly string _username = Authentication.CreateTestUsername(discovery: false);
    private readonly string _password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private string _userId = "", _token = "";
    private string? _reportUserIdSha256;
    private readonly NetManager _net;
    private readonly DiagnosticPacketProcessor _processor = new();
    private readonly ClientProgressCommandState _commands = new();
    private readonly BatchState _batch = new();
    private readonly PendingReplay _replay = new();
    private readonly CompletedTerminalLedger _completedTerminals = new();
    private readonly RetirementHello _retirementHello;
    private RetirementHelloFence? _helloFence;
    private byte[]? _helloBytes;
    private long _connectionGeneration;
    private NetPeer? _peer;
    private bool _framed, _plannedDisconnect;
    private string _binding = "", _boot = "";
    private long _nextInput, _nextSave, _pendingStarted;
    private double _startX, _startZ, _x, _z;
    private uint? _snapshotSequence;
    private int _entity, _zone, _targetClass;
    private int _observationEntity, _reloginEntity;
    private long _accepted, _owners, _sent, _snapshots, _sequenceAdvances, _discarded, _disconnects;
    private long _lastSnapshotAt;
    private long _gapSamples;
    private double _gapSum, _gapMax;
    private double _displacement;
    private bool _relogin;
    private int _expectedClass;
    private long _expectedRevision;
    private string _session = "", _previousSession = "";
    private string _previousBinding = "";
    private bool _newBindingVerified;
    private bool _acceptedOnConnection, _observe;
    private byte _channel;
    internal int Account { get; }
    internal string? Failure { get; private set; }
    internal List<CommandResult> TerminalResults { get; } = [];
    internal List<AuthSample> AuthSamples { get; } = [];
    internal bool Ready => Failure == null && _peer?.ConnectionState == ConnectionState.Connected && _acceptedOnConnection && _entity != 0 && _binding.Length > 0;
    internal bool ReloginVerified { get; private set; }
    internal bool NewSidVerified { get; private set; }
    internal bool HasPending => _commands.HasPendingCommand;

    internal RemoteBot(Configuration config, IAuthentication auth, int account)
    {
        _config = config; _auth = auth; Account = account; _target = config.Zones.Single(z => z.Id == 21 + account / 2);
        _retirementHello = new(config.ClosureFocused);
        var listener = new EventBasedNetListener();
        _net = new NetManager(listener) { ChannelsCount = 3, UpdateTime = 1, AutoRecycle = true };
        RegisterPackets();
        listener.PeerConnectedEvent += peer =>
        {
            if (!ReferenceEquals(_peer, peer) || _helloBytes == null || CurrentHelloFence() != _helloFence)
            { Fail("RetirementHelloIdentityChanged"); return; }
            peer.Send(_helloBytes, 1, DeliveryMethod.ReliableOrdered);
        };
        listener.PeerDisconnectedEvent += (peer, _) =>
        {
            if (!ReferenceEquals(peer, _peer)) { Fail("UnexpectedPeerGeneration"); return; }
            _replay.Cancel(); _completedTerminals.Clear(); _retirementHello.Stop(); _helloFence = null; _helloBytes = null;
            _peer = null; _entity = 0; _binding = ""; _acceptedOnConnection = false;
            if (!_plannedDisconnect) { _disconnects++; Fail("UnexpectedDisconnect"); }
        };
        listener.NetworkReceiveEvent += (peer, reader, channel, _) =>
        {
            if (peer != _peer || Failure != null) return;
            try { _channel = channel; _processor.ReadObserved(reader, false, channel); }
            catch (ToolFailure failure) { Fail(failure.Code); }
            catch { Fail("UnsupportedOrMalformedPacket"); }
        };
        if (!_net.Start()) throw new ToolFailure("UdpStartFailed");
    }

    private void RegisterPackets()
    {
        var extra = new HashSet<string>(StringComparer.Ordinal)
        {
            "SessionAcceptedPacket", "SessionRejectedPacket", "ProgressTerminalPacket", "ProgressStateBatchBeginPacket", "ProgressStateBatchEndPacket",
            "InventorySlotStatePacket", "EquipmentSlotStatePacket", "CurrencyStatePacket", "StatusStatePacket", "QuestStatePacket", "QuestObjectiveStatePacket",
            "SkillStatePacket", "SkillLoadoutStatePacket", "CompendiumEntryStatePacket", "ShopCatalogEntryPacket", "ItemDisplayEntryPacket", "RecipeStatePacket", "RecipeIngredientStatePacket",
            "PartyStatePacket", "PartyMemberStatePacket", "GuildStatePacket", "GuildMemberStatePacket", "ActivityLogPacket", "GuildTerminal2Packet", "GuildState2BeginPacket",
            "GuildState2MemberPacket", "GuildState2EndPacket", "GuildInviteDelivery2Packet", "GuildCandidatePacket", "PartyCandidatePacket", "PartyInvitePacket", "GuildInvitePacket",
            "QuestRewardGrantedPacket", "GatherResultPacket", "AdventureOperationPermitPacket", "AdventureOperationResultPacket", "ChatMessagePacket",
            "FriendSnapshotBeginPacket", "FriendSnapshotEntryPacket", "FriendSnapshotEndPacket", "FriendOperationResultPacket", "FriendCandidateBeginPacket", "FriendCandidatePacket", "FriendCandidateEndPacket"
        };
        MethodInfo register = typeof(RemoteBot).GetMethod(nameof(Register), BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (Type type in typeof(SessionAcceptedPacket).Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && t.Name.EndsWith("Packet") &&
                     (extra.Contains(t.Name) || t.Namespace is "NetworkPackets.Entity" or "NetworkPackets.Movement" or "NetworkPackets.Zone" or "NetworkPackets.Combat")))
            register.MakeGenericMethod(type).Invoke(this, null);
    }

    private void Register<T>() where T : class, new() => _processor.RegisterObserved<T>(p => Handle(p));

    internal async Task Authenticate(bool register, CancellationToken stop)
    {
        try
        {
            var login = await _auth.Authenticate(_username, _password, register, sample => AuthSamples.Add(sample), stop);
            if (_userId.Length > 0 && _userId != login.UserId) throw new ToolFailure("ReloginUserChanged");
            _userId = login.UserId; _token = login.Token;
            _reportUserIdSha256 = ReportIdentity(_userId, false, 0).UserIdSha256;
        }
        catch (ToolFailure failure) { Fail(failure.Code); }
        catch { Fail("AuthRpcFailed"); }
    }

    internal void Connect()
    {
        _replay.Cancel(); _completedTerminals.Clear(); _connectionGeneration++;
        _acceptedOnConnection = false; _entity = 0; _binding = ""; _batch.ResetConnection();
        _plannedDisconnect = false;
        _peer = _net.Connect(_config.GatewayHost, _config.GatewayPort, _config.ConnectionKey);
        var hello = new NetDataWriter();
        _processor.Write(hello, new SessionHello2Packet { ProtocolVersion = 2, AuthToken = _token, UserId = _userId, InitialZoneId = _target.Id, InitialZoneName = _target.Name });
        _helloBytes = hello.CopyData(); _helloFence = CurrentHelloFence();
        _retirementHello.Arm(_helloBytes, _helloFence!, MonotonicMilliseconds(), _relogin);
    }

    private void Handle(object packet)
    {
        if (Failure != null) return;
        bool gameplay = packet.GetType().Namespace is "NetworkPackets.Entity" or "NetworkPackets.Movement" or "NetworkPackets.Combat" || packet is AdminWorldSceneBindingPacket;
        if (gameplay && !_framed) throw new ToolFailure("UnframedGameplayPacket");
        if (!gameplay && packet is not ZoneFramePayloadPacket && (_framed || _channel != 1)) throw new ToolFailure("InvalidControlPacketChannel");
        switch (packet)
        {
            case ProgressStateBatchBeginPacket begin:
                if (begin.Kind == 2 && (_commands.PendingCommand is not { } pending || pending.Metadata.CommandEpoch != begin.CommandEpoch || pending.Metadata.Sequence != begin.RequestedSequence || pending.Operation != begin.Operation || begin.ProgressRevision <= _commands.ProgressRevision))
                    throw new ToolFailure("BatchDoesNotMatchPending");
                if (begin.Kind == 3 && (!_acceptedOnConnection || begin.ProgressRevision <= _commands.ProgressRevision)) throw new ToolFailure("InvalidInvalidationRevision");
                _batch.Begin(begin); break;
            case ProgressStateBatchEndPacket end:
                _batch.End(end);
                if (end.Kind == 3) { _commands.ObserveCommittedRevision(end.ProgressRevision); _batch.ConsumeCompleted(); }
                break;
            case SessionAcceptedPacket accepted:
                _retirementHello.BeforeAccepted(CurrentHelloFence(), MonotonicMilliseconds());
                var identity = new ClientProgressIdentity(_userId, accepted.SessionId);
                if (_acceptedOnConnection || _framed || _batch.Completed is not { Kind: 1 } full || full.ProgressRevision != accepted.ProgressRevision || accepted.ZoneId != _target.Id ||
                    !_commands.ApplyAccepted(identity, accepted.ProtocolVersion, accepted.CommandEpoch, accepted.NextSequence, accepted.ProgressRevision))
                    throw new ToolFailure("InvalidV2AdmissionOrFullSnapshot");
                if (_relogin)
                {
                    if (_commands.HasPendingCommand || accepted.SessionId == _previousSession || accepted.ProgressRevision != _expectedRevision || _batch.Class != _expectedClass)
                        throw new ToolFailure("ReloginSnapshotMismatch");
                    ReloginVerified = true; NewSidVerified = true;
                }
                _retirementHello.Accepted(); _helloFence = null; _helloBytes = null;
                _session = accepted.SessionId; _accepted++; _acceptedOnConnection = true; _zone = accepted.ZoneId; _batch.ConsumeCompleted(); break;
            case SessionRejectedPacket rejected:
                if (!_retirementHello.Reject(rejected.Reason, _relogin ? "Relogin" : "InitialAdmission", MonotonicMilliseconds(), CurrentHelloFence(), _acceptedOnConnection, _entity != 0))
                    throw new ToolFailure("SessionRejected");
                break;
            case ZoneTransferredPacket binding:
                if (_framed || binding.ZoneId != _target.Id || binding.BootLifecycleId != _target.BootLifecycleId || string.IsNullOrWhiteSpace(binding.BindingNonce) ||
                    binding.CoordinateProtocolVersion != 1 || !double.IsFinite(binding.OriginX) || !double.IsFinite(binding.OriginY) || !double.IsFinite(binding.OriginZ))
                    throw new ToolFailure("UnsupportedTransferOrZoneIdentity");
                if (_binding.Length > 0 && _binding != binding.BindingNonce) throw new ToolFailure("UnexpectedAuthorityChange");
                if (_relogin && binding.BindingNonce == _previousBinding) throw new ToolFailure("ReloginBindingReused");
                if (_relogin) _newBindingVerified = true;
                _binding = binding.BindingNonce; _boot = binding.BootLifecycleId; _zone = binding.ZoneId;
                Send(new ZoneBindingAcknowledgedPacket { ZoneId = binding.ZoneId, BootLifecycleId = binding.BootLifecycleId, BindingNonce = binding.BindingNonce }, 1, DeliveryMethod.ReliableOrdered);
                break;
            case ZoneFramePayloadPacket frame:
                if (_framed || frame.Payload.Length is 0 or > 1024 * 1024) throw new ToolFailure("InvalidZoneFrame");
                if (_binding.Length == 0 || frame.BindingNonce != _binding) { _discarded++; return; }
                _framed = true;
                try { _processor.ReadObserved(new NetDataReader(frame.Payload), true, _channel); } finally { _framed = false; }
                break;
            case SpawnEntityPacket spawn when spawn.IsOwner:
                if (!_framed || !_acceptedOnConnection || spawn.EntityId == 0 || !float.IsFinite(spawn.X) || !float.IsFinite(spawn.Z) || _entity != 0)
                    throw new ToolFailure("InvalidOrDuplicateOwner");
                _entity = spawn.EntityId; _startX = _x = spawn.X; _startZ = _z = spawn.Z; _owners++; _snapshotSequence = null;
                if (_relogin)
                {
                    _reloginEntity = spawn.EntityId;
                }
                _lastSnapshotAt = Stopwatch.GetTimestamp();
                Send(new PlayerInterestSettingsPacket { EntityId = _entity, VisibilityDistance = 50, MaxOtherPlayers = 30 }, 0, DeliveryMethod.ReliableOrdered);
                break;
            case DespawnEntityPacket despawn when despawn.EntityId == _entity:
                _entity = 0; throw new ToolFailure("OwnerRetiredDuringBaseline");
            case MoveUpdatePacket movement when movement.EntityId == _entity:
                if (!_framed || !float.IsFinite(movement.PositionX) || !float.IsFinite(movement.PositionY) || !float.IsFinite(movement.PositionZ)) throw new ToolFailure("InvalidOwnerSnapshot");
                if (_snapshotSequence.HasValue && unchecked((int)(movement.SnapshotSequence - _snapshotSequence.Value)) <= 0) return;
                if (_snapshotSequence.HasValue && _observe) _sequenceAdvances++;
                _snapshotSequence = movement.SnapshotSequence; _x = movement.PositionX; _z = movement.PositionZ;
                long snapshotAt = Stopwatch.GetTimestamp();
                if (_observe)
                {
                    _snapshots++;
                    if (_snapshots > 1) { double gap = Stopwatch.GetElapsedTime(_lastSnapshotAt, snapshotAt).TotalMilliseconds; _gapSamples++; _gapSum += gap; _gapMax = Math.Max(_gapMax, gap); }
                    _displacement = Math.Max(_displacement, Math.Sqrt(Math.Pow(_x - _startX, 2) + Math.Pow(_z - _startZ, 2)));
                }
                _lastSnapshotAt = snapshotAt;
                break;
            case AdminWorldSceneBindingPacket scene:
                if (scene.ZoneId != _target.Id || scene.ZoneName != _target.Name || scene.BootLifecycleId != _target.BootLifecycleId) throw new ToolFailure("SceneIdentityMismatch");
                break;
            case ProgressTerminalPacket terminal: Terminal(terminal); break;
            default: _batch.Observe(packet); break;
        }
    }

    private void Terminal(ProgressTerminalPacket terminal)
    {
        if (!_commands.TryMatchTerminal(_commands.AcceptedIdentity, terminal, out var matched))
        {
            if (_completedTerminals.TryIgnore(terminal, ReplayIdentity(), Ready)) return;
            if (_commands.HasPendingCommand && terminal.ProtocolVersion == 2 && terminal.Operation == "SetCharacterClass" && terminal.CommandEpoch == _commands.PendingCommand.Metadata.CommandEpoch && terminal.RequestedSequence == _commands.PendingCommand.Metadata.Sequence && terminal.Outcome is "Busy" or "OutboxBackpressure" or "Unavailable" or "Canceled" or "Unknown")
            {
                if (TerminalResults.Count >= 4096) throw new ToolFailure("TerminalBoundExceeded");
                var metadata = _commands.PendingCommand.Metadata;
                TerminalResults.Add(new(Account, metadata.CommandEpoch, metadata.Sequence, metadata.ExpectedProgressRevision, terminal.ProgressRevision,
                    terminal.Outcome, terminal.Recorded, false, Stopwatch.GetElapsedTime(_pendingStarted).TotalMilliseconds));
                return;
            }
            throw new ToolFailure("UnexpectedTerminal");
        }
        bool successful = CommandTerminalRule.IsSuccessful(terminal, matched.Metadata.ExpectedProgressRevision);
        if (CommandTerminalRule.Evaluate(terminal, matched.Operation, matched.Metadata.ExpectedProgressRevision, _commands.ProgressRevision,
                _batch.Completed, _batch.Open, _batch.Class, _targetClass) is { } mismatch)
            throw new ToolFailure(mismatch);
        if (!_commands.CompleteMatchedTerminal(matched, terminal)) throw new ToolFailure("PendingTerminalMismatch");
        _replay.Cancel();
        if (successful) _completedTerminals.Remember(terminal, ReplayIdentity());
        if (TerminalResults.Count >= 4096) throw new ToolFailure("TerminalBoundExceeded");
        TerminalResults.Add(new(Account, matched.Metadata.CommandEpoch, matched.Metadata.Sequence, matched.Metadata.ExpectedProgressRevision,
            terminal.ProgressRevision, terminal.Outcome, terminal.Recorded, true, Stopwatch.GetElapsedTime(_pendingStarted).TotalMilliseconds));
        _batch.ConsumeCompleted();
        if (!successful) throw new ToolFailure("CanonicalCommandRejected");
    }

    internal void Poll(bool observe, double elapsed)
    {
        _net.PollEvents();
        if (Failure == null)
        {
            try
            {
                if (_retirementHello.TryGet(CurrentHelloFence(), _acceptedOnConnection, _entity != 0, MonotonicMilliseconds(), out var hello))
                    _peer!.Send(hello!, 1, DeliveryMethod.ReliableOrdered);
            }
            catch (ToolFailure error) { Fail(error.Code); }
        }
        // Drain polls still recover this frozen pending command; they never create a new command.
        if (_replay.TryGet(_commands, ReplayIdentity(), Ready, MonotonicMilliseconds(), out var replayBytes))
            _peer!.Send(replayBytes!, 1, DeliveryMethod.ReliableOrdered);
        if (_replay.LimitReached) Fail("PendingReplayAttemptLimitReached"); // Sticky run failure, never erase uncertainty.
        if (!observe || !Ready) return;
        long now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastSnapshotAt).TotalSeconds > 15) { Fail("OwnerSnapshotStalled"); return; }
        if (now >= _nextInput)
        {
            // Two-metre square anchored at the actual spawn; direction derives from latest authority snapshot.
            (double dx, double dz)[] offsets = [(2, 0), (2, 2), (0, 2), (0, 0)];
            var destination = offsets[(int)(elapsed / 3 + Account) % offsets.Length];
            double dx = _startX + destination.dx - _x, dz = _startZ + destination.dz - _z;
            double length = Math.Sqrt(dx * dx + dz * dz);
            Send(new MoveInputPacket { EntityId = _entity, InputX = length > .15 ? (float)(dx / length) : 0, InputY = length > .15 ? (float)(dz / length) : 0 }, 0, DeliveryMethod.Unreliable);
            _sent++; _nextInput = now + Stopwatch.Frequency / _config.InputHz;
        }
        if (_config.SaveEverySeconds > 0 && now >= _nextSave && !_commands.HasPendingCommand)
        {
            if (!_commands.TryGetNextMetadata(_commands.AcceptedIdentity, out var metadata)) { Fail("CommandMetadataUnavailable"); return; }
            _targetClass = _batch.Class == 0 ? 1 : 0;
            var writer = new NetDataWriter();
            _processor.Write(writer, new CharacterClassChangeRequestPacket { Class = _targetClass, ProtocolVersion = 2, CommandEpoch = metadata.CommandEpoch, Sequence = metadata.Sequence, ExpectedProgressRevision = metadata.ExpectedProgressRevision });
            byte[] bytes = writer.CopyData();
            if (!_commands.TryFreezePending(_commands.AcceptedIdentity, "SetCharacterClass", metadata, bytes, out _)) { Fail("PendingFreezeFailed"); return; }
            _peer!.Send(bytes, 1, DeliveryMethod.ReliableOrdered); _pendingStarted = now;
            _replay.Arm(_commands.PendingCommand!, ReplayIdentity(), MonotonicMilliseconds());
            _nextSave = now + Stopwatch.Frequency * _config.SaveEverySeconds;
        }
    }

    internal void StartObservation()
    {
        _sent = _snapshots = _sequenceAdvances = 0; _displacement = 0;
        _nextInput = Stopwatch.GetTimestamp(); _nextSave = _nextInput + Stopwatch.Frequency * _config.SaveEverySeconds;
        _observe = true; _gapSamples = 0; _gapSum = _gapMax = 0;
        _observationEntity = _entity;
    }

    internal void EndObservation()
    {
        _observe = false;
        if (Ready) Send(new MoveInputPacket { EntityId = _entity }, 0, DeliveryMethod.Unreliable);
    }

    internal void ValidateObservation()
    {
        if (_sent == 0 || _snapshots < 2 || _sequenceAdvances == 0 || _displacement < .1) Fail("MovementNotObserved");
        if (_config.SaveEverySeconds > 0 && !TerminalResults.Any(t => t.Completed && t.Recorded && t.Outcome == "Ok")) Fail("NoCanonicalSaveTerminal");
        if (_commands.HasPendingCommand) Fail("PendingAtObservationEnd");
        if (_batch.Open) Fail("OpenBatchAtObservationEnd");
    }

    internal void PrepareRelogin()
    {
        _expectedClass = _batch.Class; _expectedRevision = _commands.ProgressRevision; _previousSession = _session; _previousBinding = _binding;
        _relogin = true; Disconnect();
    }
    internal void Disconnect() { _replay.Cancel(); _completedTerminals.Clear(); _retirementHello.Stop(); _helloFence = null; _helloBytes = null; _plannedDisconnect = true; _peer?.Disconnect(); }
    internal bool Disconnected => _peer == null;
    internal void Fail(string failure) => Failure ??= failure;
    private ReplayFence ReplayIdentity() => new(_commands.AcceptedIdentity, _connectionGeneration, _binding, _boot, _zone, _entity, _target.ZoneManagerId, _target.RuntimeGeneration);
    private RetirementHelloFence? CurrentHelloFence() => _peer?.ConnectionState is ConnectionState.Connected or ConnectionState.Outgoing
        ? new(_userId, _token, _connectionGeneration, _peer, _config.GatewayHost, _config.GatewayPort, _config.Zones.Single(z => z.Id == _target.Id)) : null;
    private static long MonotonicMilliseconds() => (long)(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));
    private void Send<T>(T packet, byte channel, DeliveryMethod delivery) where T : class, new()
    {
        if (_peer == null) throw new ToolFailure("NoCurrentPeer");
        var writer = new NetDataWriter(); _processor.Write(writer, packet); _peer.Send(writer, channel, delivery);
    }
    internal static (string? UserIdSha256, int? FinalReloginClass) ReportIdentity(string userId, bool reloginVerified, int expectedClass) =>
        (userId.Length == 0 ? null : Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(userId))),
            reloginVerified ? expectedClass : null);

    internal BotResult Result()
    {
        var identity = ReportIdentity(_userId, ReloginVerified, _expectedClass);
        return new(Account, _target.Id, _zone, _boot.Length == 0 ? null : _boot, _entity, _accepted, _owners, _sent, _snapshots,
        _sequenceAdvances, _displacement, _discarded, _disconnects, _commands.CommandEpoch, _commands.NextSequence, _commands.ProgressRevision, HasPending, ReloginVerified, NewSidVerified,
        _observationEntity, _reloginEntity, _observationEntity != 0 && _reloginEntity != 0 && _observationEntity != _reloginEntity, _newBindingVerified,
        _commands.PendingCommand?.Metadata.CommandEpoch, _commands.PendingCommand?.Metadata.Sequence, _commands.PendingCommand?.Metadata.ExpectedProgressRevision,
        _gapSamples, _gapSamples > 0 ? _gapSum / _gapSamples : null, _gapSamples > 0 ? _gapMax : null, Failure,
        _reportUserIdSha256 ?? identity.UserIdSha256, identity.FinalReloginClass, _processor.FirstFailure, _replay.Sent, _replay.LimitReached, _completedTerminals.Ignored, _retirementHello?.Result());
    }
    public void Dispose() { _replay.Stop(); _completedTerminals.Clear(); _retirementHello.Stop(); _helloFence = null; _helloBytes = null; _plannedDisconnect = true; _net.Stop(); _token = _userId = ""; }
}
