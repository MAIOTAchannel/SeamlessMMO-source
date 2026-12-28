using System.Collections.Concurrent;
using LiteNetLib;
using LiteNetLib.Utils;
using GatewayServer;
using NetworkPackets.Zone;
using NetworkPackets.Entity;

namespace Seamless.E2ETests;

/// <summary>セッション確立要求の結果。</summary>
internal enum SessionOutcome
{
    /// <summary>時間内に応答が無かった。</summary>
    Timeout,

    /// <summary>Gateway がセッションを受理した。</summary>
    Accepted,

    /// <summary>Gateway がセッションを拒否した。</summary>
    Rejected,
}

/// <summary>
/// Unity クライアントの代役（docs/system-gap-analysis.md 5.2）。
///
/// Gateway へ UDP で繋ぎ、SessionHelloPacket を送って受理・拒否を待つところまでを担う。
/// パケット定義は GatewayControlPackets.cs をそのままリンクしているので、
/// クライアントとサーバーで形がずれた場合はこのテストが落ちる。
/// </summary>
internal sealed class TestGameClient : IDisposable
{
    internal readonly record struct ChatNotice(
        int Channel,
        string SenderUserId,
        string Text,
        string ZoneName,
        bool IsSystem);

    internal readonly record struct PartyInviteNotice(string PartyId, string FromUserId, int ExpiresInSec);
    internal readonly record struct PartyStateNotice(string PartyId, string LeaderUserId, int MemberCount);
    internal readonly record struct PartyMemberNotice(
        string PartyId, int MemberIndex, string UserId, string ZoneName, bool IsLeader, bool IsOnline);
    internal readonly record struct GuildInviteNotice(
        string GuildId, string GuildName, string FromUserId, int ExpiresInSec, long InviteRevision = 0);
    internal readonly record struct GuildStateNotice(
        string GuildId, string Name, string MasterUserId, int MemberCount);
    internal readonly record struct GuildMemberNotice(
        string GuildId, int MemberIndex, string UserId, string ZoneName, bool IsMaster, bool IsOnline);
    internal readonly record struct ZoneBindingNotice(int ZoneId, string BootLifecycleId, string BindingNonce, long ReceiveOrder);
    internal readonly record struct GameplayPayloadNotice(byte[] Payload, long ReceiveOrder);

    /// <summary>Gateway から受信したスキル状態の、テストで検証する不変な値コピー。</summary>
    internal readonly record struct SkillStateNotice(string SkillId, float RemainingCooldownSeconds);

    /// <summary>GatewayServer.NetChannels と同じ値。</summary>
    private const byte ControlChannel = 1;
    private const byte GameplayChannel = 0;
    private const byte MovementSnapshotChannel = 2;
    private const byte ChannelCount = 3;
    private static readonly byte[] ForbiddenGameplayZoneBindingTypeHeader = CreateZoneBindingTypeHeader();
    private static readonly byte[] ZoneFramePayloadTypeHeader = CreateZoneFramePayloadTypeHeader();
    private static readonly byte[] AdminObjectStateTypeHeader = CreateAdminObjectStateTypeHeader();
    private static readonly byte[] SpawnEntityTypeHeader = CreateSpawnEntityTypeHeader();
    public bool EnableWorldInterest { get; set; }

    private readonly NetManager _net;
    private readonly NetPacketProcessor _processor = new();
    private readonly NetDataWriter _writer = new();
    // Send はテストスレッドと PollEvents の受信ハンドラ（binding ACK の自動送信）の両方から呼ばれる。
    private readonly object _sendLock = new();
    private readonly CancellationTokenSource _pumpCancellation = new();
    private readonly Task _pump;
    private readonly ConcurrentQueue<string> _chatMessages = new();
    private readonly ConcurrentQueue<AdminResultPacket> _adminResults = new();
    private readonly ConcurrentQueue<AdminObjectStatePacket> _adminObjectStates = new();
    public IReadOnlyCollection<AdminObjectStatePacket> AdminObjectStates => _adminObjectStates;

    public AdminResultPacket? WaitForAdminResult(string requestId, TimeSpan timeout)
    {
        WaitFor(() => _adminResults.Any(result => result.RequestId == requestId), timeout);
        return _adminResults.LastOrDefault(result => result.RequestId == requestId);
    }
    private readonly ConcurrentQueue<ChatNotice> _chatNotices = new();
    private readonly ConcurrentQueue<byte[]> _gameplayPayloads = new();
    private readonly ConcurrentQueue<GameplayPayloadNotice> _gameplayPayloadNotices = new();
    private readonly ConcurrentQueue<ZoneBindingNotice> _zoneBindings = new();
    private readonly ConcurrentQueue<byte[]> _movementSnapshots = new();
    private readonly ConcurrentQueue<SkillStateNotice> _skillStates = new();
    private readonly ConcurrentQueue<PartyInviteNotice> _partyInvites = new();
    private readonly ConcurrentQueue<PartyStateNotice> _partyStates = new();
    private readonly ConcurrentQueue<PartyMemberNotice> _partyMembers = new();
    private readonly ConcurrentQueue<GuildInviteNotice> _guildInvites = new();
    private readonly ConcurrentQueue<GuildStateNotice> _guildStates = new();
    private readonly ConcurrentDictionary<string, string> _guildMasterById = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<GuildMemberNotice> _guildMembers = new();
    private readonly ConcurrentQueue<AdventureOperationPermitPacket> _adventurePermits = new();
    private readonly ConcurrentQueue<AdventureOperationResultPacket> _adventureResults = new();
    private readonly ConcurrentQueue<ProgressTerminalPacket> _terminals = new();
    private readonly ConcurrentDictionary<int, InventorySlotStatePacket> _inventorySlots = new();
    private readonly ConcurrentDictionary<string, int> _questStatuses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string QuestId, int ObjectiveIndex), long> _questObjectiveProgress = new();

    private long _nextSequence;
    private long _progressRevision;

    public int ProtocolVersion { get; private set; }
    public long CommandEpoch { get; private set; }

    /// <summary>ネットワーク受信スレッドとテスト操作スレッドの間で可視性を保証する command watermark。</summary>
    public long NextSequence
    {
        get => Volatile.Read(ref _nextSequence);
        set => Volatile.Write(ref _nextSequence, value);
    }

    /// <summary>ネットワーク受信スレッドとテスト操作スレッドの間で可視性を保証する progress revision。</summary>
    public long ProgressRevision
    {
        get => Volatile.Read(ref _progressRevision);
        set => Volatile.Write(ref _progressRevision, value);
    }
    public IReadOnlyCollection<ProgressTerminalPacket> Terminals => _terminals;

    public int? GetInventorySlotOfItem(string itemId)
        => _inventorySlots.Values.FirstOrDefault(slot => string.Equals(slot.ItemId, itemId, StringComparison.Ordinal) && slot.Count > 0)?.SlotIndex;

    private volatile NetPeer? _serverPeer;
    private int _zoneBindingCount;
    private int _rejectedGameplayZoneBindingPayloadCount;
    private string _currentZoneBindingNonce = string.Empty;
    private long _receiveOrder;
    private volatile int _outcome = (int)SessionOutcome.Timeout;

    private TestGameClient()
    {
        var listener = new EventBasedNetListener();
        _net = new NetManager(listener) { ChannelsCount = ChannelCount };

        _processor.SubscribeReusable<AdminResultPacket>(packet =>
        {
            string json = System.Text.Json.JsonSerializer.Serialize(packet);
            _adminResults.Enqueue(System.Text.Json.JsonSerializer.Deserialize<AdminResultPacket>(json)!);
        });
        _processor.SubscribeReusable<AdminObjectStatePacket>(packet =>
            _adminObjectStates.Enqueue(System.Text.Json.JsonSerializer.Deserialize<AdminObjectStatePacket>(System.Text.Json.JsonSerializer.Serialize(packet))!));
        _processor.SubscribeReusable<SpawnEntityPacket>(packet =>
        {
            if (!EnableWorldInterest || !packet.IsOwner || _serverPeer == null) return;
            var writer = new NetDataWriter();
            _processor.Write(writer, new PlayerInterestSettingsPacket { EntityId = packet.EntityId, VisibilityDistance = 50, MaxOtherPlayers = 30 });
            _serverPeer.Send(writer, GameplayChannel, DeliveryMethod.ReliableOrdered);
        });

        _processor.SubscribeReusable<SessionAcceptedPacket, NetPeer>((packet, _) =>
        {
            SessionId = packet.SessionId;
            ProtocolVersion = packet.ProtocolVersion;
            CommandEpoch = packet.CommandEpoch;
            NextSequence = packet.NextSequence;
            ProgressRevision = packet.ProgressRevision;
            _outcome = (int)SessionOutcome.Accepted;
        });
        _processor.SubscribeReusable<ProgressTerminalPacket, NetPeer>((packet, _) =>
        {
            if (packet.CommandEpoch == CommandEpoch && packet.NextSequence > NextSequence)
                NextSequence = packet.NextSequence;
            if (packet.ProgressRevision > ProgressRevision)
                ProgressRevision = packet.ProgressRevision;
            _terminals.Enqueue(CopyPacket(packet));
        });
        _processor.SubscribeReusable<ProgressStateBatchBeginPacket, NetPeer>((packet, _) =>
        {
            if (packet.ProgressRevision > ProgressRevision)
                ProgressRevision = packet.ProgressRevision;
        });
        _processor.SubscribeReusable<SessionRejectedPacket, NetPeer>((packet, _) =>
        {
            RejectionReason = packet.Reason;
            _outcome = (int)SessionOutcome.Rejected;
        });
        _processor.SubscribeReusable<AdventureOperationPermitPacket, NetPeer>((packet, _) =>
            _adventurePermits.Enqueue(CopyPacket(packet)));
        _processor.SubscribeReusable<AdventureOperationResultPacket, NetPeer>((packet, _) =>
            _adventureResults.Enqueue(CopyPacket(packet)));
        _processor.SubscribeReusable<InventorySlotStatePacket, NetPeer>((packet, _) =>
            _inventorySlots[packet.SlotIndex] = new InventorySlotStatePacket
            {
                SlotIndex = packet.SlotIndex, ItemId = packet.ItemId, Count = packet.Count,
            });
        _processor.SubscribeReusable<StatusStatePacket, NetPeer>((packet, _) =>
        {
            Level = packet.Level;
            Experience = packet.Experience;
            CharacterClass = packet.Class;
            StatusUpdateCount++;
        });
        _processor.SubscribeReusable<ChatMessagePacket, NetPeer>((packet, _) =>
        {
            _chatMessages.Enqueue(packet.Text);
            _chatNotices.Enqueue(new ChatNotice(
                packet.Channel, packet.SenderUserId, packet.Text, packet.ZoneName, packet.IsSystem));
        });
        _processor.SubscribeReusable<PartyInvitePacket, NetPeer>((packet, _) =>
            _partyInvites.Enqueue(new PartyInviteNotice(packet.PartyId, packet.FromUserId, packet.ExpiresInSec)));
        _processor.SubscribeReusable<PartyStatePacket, NetPeer>((packet, _) =>
            _partyStates.Enqueue(new PartyStateNotice(packet.PartyId, packet.LeaderUserId, packet.MemberCount)));
        _processor.SubscribeReusable<PartyMemberStatePacket, NetPeer>((packet, _) =>
            _partyMembers.Enqueue(new PartyMemberNotice(
                packet.PartyId, packet.MemberIndex, packet.UserId, packet.ZoneName, packet.IsLeader, packet.IsOnline)));
        _processor.SubscribeReusable<GuildInvitePacket, NetPeer>((packet, _) =>
            _guildInvites.Enqueue(new GuildInviteNotice(
                packet.GuildId, packet.GuildName, packet.FromUserId, packet.ExpiresInSec)));
        _processor.SubscribeReusable<GuildStatePacket, NetPeer>((packet, _) =>
            _guildStates.Enqueue(new GuildStateNotice(
                packet.GuildId, packet.Name, packet.MasterUserId, packet.MemberCount)));
        _processor.SubscribeReusable<GuildMemberStatePacket, NetPeer>((packet, _) =>
            _guildMembers.Enqueue(new GuildMemberNotice(
                packet.GuildId, packet.MemberIndex, packet.UserId, packet.ZoneName, packet.IsMaster, packet.IsOnline)));
        // remote のギルドは protocol v2: 状態は Begin / Member / End の分割フレームで届き、
        // 未所属は GuildId が空の Begin / End になる。招待は InviteRevision 付きで届く。
        _processor.SubscribeReusable<GuildState2BeginPacket, NetPeer>((packet, _) =>
        {
            _guildMasterById[packet.GuildId] = packet.MasterUserId;
            _guildStates.Enqueue(new GuildStateNotice(packet.GuildId, packet.Name, packet.MasterUserId, packet.MemberCount));
        });
        _processor.SubscribeReusable<GuildState2MemberPacket, NetPeer>((packet, _) =>
            _guildMembers.Enqueue(new GuildMemberNotice(
                packet.GuildId, packet.MemberIndex, packet.UserId, packet.ZoneName,
                _guildMasterById.TryGetValue(packet.GuildId, out string? master) && master == packet.UserId, packet.IsOnline)));
        _processor.SubscribeReusable<GuildState2EndPacket, NetPeer>((_, _) => { });
        _processor.SubscribeReusable<GuildInviteDelivery2Packet, NetPeer>((packet, _) =>
            _guildInvites.Enqueue(new GuildInviteNotice(
                packet.GuildId, packet.GuildName, packet.FromUserId, packet.ExpiresInSec, packet.InviteRevision)));
        _processor.SubscribeReusable<GuildTerminal2Packet, NetPeer>((_, _) => { });
        _processor.SubscribeReusable<QuestStatePacket, NetPeer>((packet, _) =>
            _questStatuses[packet.QuestId] = packet.Status);
        _processor.SubscribeReusable<QuestObjectiveStatePacket, NetPeer>((packet, _) =>
            _questObjectiveProgress[(packet.QuestId, packet.ObjectiveIndex)] = packet.Progress);
        _processor.SubscribeReusable<SkillStatePacket, NetPeer>((packet, _) =>
            _skillStates.Enqueue(new SkillStateNotice(packet.SkillId, packet.RemainingCooldownSeconds)));
        _processor.SubscribeReusable<ZoneTransferredPacket, NetPeer>((packet, _) =>
        {
            if (!string.IsNullOrWhiteSpace(packet.BootLifecycleId))
            {
                _currentZoneBindingNonce = packet.BindingNonce;
                _zoneBindings.Enqueue(new ZoneBindingNotice(packet.ZoneId, packet.BootLifecycleId, packet.BindingNonce,
                    Interlocked.Increment(ref _receiveOrder)));
                Interlocked.Increment(ref _zoneBindingCount);
                if (AutomaticallyAcknowledgeZoneBindings)
                    Send(new ZoneBindingAcknowledgedPacket
                    {
                        ZoneId = packet.ZoneId,
                        BootLifecycleId = packet.BootLifecycleId,
                        BindingNonce = packet.BindingNonce,
                    });
            }
        });

        listener.PeerConnectedEvent += peer =>
        {
            _serverPeer = peer;
        };
        listener.PeerDisconnectedEvent += (_, _) =>
        {
            _serverPeer = null;
        };
        listener.NetworkReceiveEvent += (fromPeer, reader, channel, _) =>
        {
            try
            {

                if (channel == ControlChannel)
                    _processor.ReadAllPackets(reader, fromPeer);
                else if (channel == GameplayChannel)
                {
                    byte[] payload = reader.GetRemainingBytes();
                    if (!TryUnwrapZoneFramePayload(payload, out payload))
                    {
                        Interlocked.Increment(ref _rejectedGameplayZoneBindingPayloadCount);
                        return;
                    }
                    if (ContainsForbiddenGameplayZoneBinding(payload))
                        Interlocked.Increment(ref _rejectedGameplayZoneBindingPayloadCount);
                    else
                    {
                        _gameplayPayloads.Enqueue(payload);
                        _gameplayPayloadNotices.Enqueue(new GameplayPayloadNotice(payload,
                            Interlocked.Increment(ref _receiveOrder)));
                        if (payload.AsSpan().StartsWith(AdminObjectStateTypeHeader) || payload.AsSpan().StartsWith(SpawnEntityTypeHeader))
                            _processor.ReadAllPackets(new NetDataReader(payload), fromPeer);
                    }
                }
                else if (channel == MovementSnapshotChannel)
                {
                    byte[] payload = reader.GetRemainingBytes();
                    if (TryUnwrapZoneFramePayload(payload, out payload))
                        _movementSnapshots.Enqueue(payload);
                    else
                        Interlocked.Increment(ref _rejectedGameplayZoneBindingPayloadCount);
                }
            }
            catch (Exception)
            {
                // 購読していないパケットは無視する。
            }
            finally
            {
                reader.Recycle();
            }
        };

        TestPaths.StartNetManager(_net);
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>受理されたセッション ID。</summary>
    public string SessionId { get; private set; } = string.Empty;

    /// <summary>拒否理由。</summary>
    public string RejectionReason { get; private set; } = string.Empty;
    public bool AutomaticallyAcknowledgeZoneBindings { get; set; } = true;
    public bool IsConnected => _serverPeer != null;

    private static byte[] CreateAdminObjectStateTypeHeader()
    {
        var writer = new NetDataWriter();
        new NetPacketProcessor().Write(writer, new AdminObjectStatePacket());
        return writer.CopyData()[..sizeof(ulong)];
    }

    private static byte[] CreateSpawnEntityTypeHeader()
    {
        var writer = new NetDataWriter();
        new NetPacketProcessor().Write(writer, new SpawnEntityPacket());
        return writer.CopyData().AsSpan(0, sizeof(ulong)).ToArray();
    }

    /// <summary>直近に受け取ったレベル（StatusStatePacket）。未受信なら 0。</summary>
    public int Level { get; private set; }

    /// <summary>直近に受け取った経験値。未受信なら 0。</summary>
    public long Experience { get; private set; }

    /// <summary>直近に受け取った職（CharacterClass の数値）。</summary>
    public int CharacterClass { get; private set; }

    /// <summary>StatusStatePacket を受け取った回数。保存確定の同期に使う。</summary>
    public int StatusUpdateCount { get; private set; }

    /// <summary>チャンネルや送信者を含む受信チャット。</summary>
    public IReadOnlyList<ChatNotice> ChatNotices => _chatNotices.ToArray();

    /// <summary>control 以外のゲームプレイ payload。転送時の順序検証に使います。</summary>
    public IReadOnlyList<byte[]> GameplayPayloads => _gameplayPayloads.ToArray();
    public IReadOnlyList<GameplayPayloadNotice> GameplayPayloadNotices => _gameplayPayloadNotices.ToArray();
    public int RejectedGameplayZoneBindingPayloadCount => Volatile.Read(ref _rejectedGameplayZoneBindingPayloadCount);

    /// <summary>Gateway が current Zone connection を照合して echo した transfer binding。</summary>
    public IReadOnlyList<ZoneBindingNotice> ZoneBindings => _zoneBindings.ToArray();
    /// <summary>指定した現在 Zone の認証済み boot binding を Gateway から受信済みか返します。</summary>
    public bool HasAuthenticatedZoneBindingFor(int zoneId, string bootLifecycleId)
        => !string.IsNullOrWhiteSpace(bootLifecycleId) && ZoneBindings.Any(binding =>
            binding.ZoneId == zoneId &&
            string.Equals(binding.BootLifecycleId, bootLifecycleId, StringComparison.Ordinal));

    /// <summary>専用 Unreliable channel で受信した movement snapshot payload。</summary>
    public IReadOnlyList<byte[]> MovementSnapshots => _movementSnapshots.ToArray();

    /// <summary>Gateway から受信したスキル状態更新。</summary>
    public IReadOnlyList<SkillStateNotice> SkillStates => _skillStates.ToArray();

    public IReadOnlyList<PartyInviteNotice> PartyInvites => _partyInvites.ToArray();
    public IReadOnlyList<PartyStateNotice> PartyStates => _partyStates.ToArray();
    public IReadOnlyList<PartyMemberNotice> PartyMembers => _partyMembers.ToArray();
    public IReadOnlyList<GuildInviteNotice> GuildInvites => _guildInvites.ToArray();
    public IReadOnlyList<GuildStateNotice> GuildStates => _guildStates.ToArray();
    public IReadOnlyList<GuildMemberNotice> GuildMembers => _guildMembers.ToArray();
    public IReadOnlyList<AdventureOperationPermitPacket> AdventurePermits => _adventurePermits.ToArray();
    public IReadOnlyList<AdventureOperationResultPacket> AdventureResults => _adventureResults.ToArray();

    /// <summary>
    /// タイムアウト失敗時の診断用に、受信済みの terminal / adventure result を時系列でまとめます。
    /// 「結果が返らない」失敗が Gateway 側の黙殺なのか ProgressServer の reject なのか、
    /// この出力だけで切り分けられるようにする（本体挙動には影響しない）。
    /// </summary>
    public string DescribeState()
    {
        var builder = new System.Text.StringBuilder();
        builder.AppendLine($"NextSequence={NextSequence} ProgressRevision={ProgressRevision} CommandEpoch={CommandEpoch} " +
            $"AdventurePermits.Count={AdventurePermits.Count}");
        builder.AppendLine("Terminals (時系列):");
        if (_terminals.IsEmpty)
            builder.AppendLine("  (none)");
        foreach (ProgressTerminalPacket terminal in _terminals)
        {
            builder.AppendLine(
                $"  op={terminal.Operation} outcome={terminal.Outcome} recorded={terminal.Recorded} " +
                $"epoch={terminal.CommandEpoch} requestedSeq={terminal.RequestedSequence} nextSeq={terminal.NextSequence} " +
                $"progressRevision={terminal.ProgressRevision} message={terminal.Message}");
        }
        builder.AppendLine("AdventureResults (時系列):");
        if (_adventureResults.IsEmpty)
            builder.AppendLine("  (none)");
        foreach (AdventureOperationResultPacket result in _adventureResults)
        {
            builder.AppendLine(
                $"  executionId={result.InteractionExecutionId} operationSeq={result.OperationSequence} " +
                $"succeeded={result.Succeeded} resultCode={result.ResultCode} retryable={result.Retryable} " +
                $"sequenceConsumed={result.SequenceConsumed} message={result.Message}");
        }
        return builder.ToString();
    }

    private static bool ContainsForbiddenGameplayZoneBinding(byte[] payload)
    {
        if (payload == null || payload.Length < sizeof(ulong))
            return false;
        for (int start = 0; start <= payload.Length - ForbiddenGameplayZoneBindingTypeHeader.Length; start++)
        {
            if (payload.AsSpan(start, ForbiddenGameplayZoneBindingTypeHeader.Length).SequenceEqual(ForbiddenGameplayZoneBindingTypeHeader))
                return true;
        }
        return false;
    }

    private static byte[] CreateZoneBindingTypeHeader()
    {
        var writer = new NetDataWriter();
        var processor = new NetPacketProcessor();
        processor.Write(writer, new ZoneTransferredPacket());
        return writer.CopyData().Take(sizeof(ulong)).ToArray();
    }

    private static byte[] CreateZoneFramePayloadTypeHeader()
    {
        var writer = new NetDataWriter();
        var processor = new NetPacketProcessor();
        processor.Write(writer, new ZoneFramePayloadPacket());
        return writer.CopyData().Take(sizeof(ulong)).ToArray();
    }

    private bool TryUnwrapZoneFramePayload(byte[] raw, out byte[] payload)
    {
        payload = Array.Empty<byte>();
        if (raw.Length < ZoneFramePayloadTypeHeader.Length ||
            !raw.AsSpan(0, ZoneFramePayloadTypeHeader.Length).SequenceEqual(ZoneFramePayloadTypeHeader))
            return false;

        try
        {
            bool accepted = false;
            byte[]? candidate = null;
            var processor = new NetPacketProcessor();
            processor.SubscribeReusable<ZoneFramePayloadPacket, NetPeer>((packet, _) =>
            {
                if (!string.IsNullOrWhiteSpace(_currentZoneBindingNonce) &&
                    string.Equals(packet.BindingNonce, _currentZoneBindingNonce, StringComparison.Ordinal) &&
                    packet.Payload is { Length: > 0 })
                {
                    candidate = (byte[])packet.Payload.Clone();
                    accepted = true;
                }
            });
            processor.ReadAllPackets(new NetDataReader(raw), _serverPeer!);
            payload = candidate ?? Array.Empty<byte>();
            return accepted;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>最後に受信したクエスト状態を返します。未受信なら <c>null</c>。</summary>
    public int? GetQuestStatus(string questId)
        => _questStatuses.TryGetValue(questId, out int status) ? status : null;

    /// <summary>最後に受信したクエスト目的の進行数を返します。未受信なら <c>null</c>。</summary>
    public long? GetQuestObjectiveProgress(string questId, int objectiveIndex)
        => _questObjectiveProgress.TryGetValue((questId, objectiveIndex), out long progress) ? progress : null;

    /// <summary>直近の絶対 inventory slot state から対象 item の総数を返します。</summary>
    public int GetInventoryItemCount(string itemId)
        => _inventorySlots.Values.Where(slot => string.Equals(slot.ItemId, itemId, StringComparison.Ordinal)).Sum(slot => (int)slot.Count);

    /// <summary>新しいクライアントを起動します。</summary>
    /// <returns>クライアント。</returns>
    public static TestGameClient Create() => new();

    /// <summary>
    /// Gateway へ接続し、認証情報を提示してセッション確立を要求します。
    /// </summary>
    /// <param name="cluster">対象クラスタ。</param>
    /// <param name="userId">申告するユーザー ID。空ならトークンの subject に任せる。</param>
    /// <param name="authToken">提示する authToken。</param>
    /// <param name="initialZoneName">希望ゾーン名。</param>
    /// <param name="timeout">応答を待つ上限。</param>
    /// <returns>セッション確立の結果。</returns>
    public SessionOutcome StartSession(
        TestCluster cluster,
        string userId,
        string authToken,
        string initialZoneName = "Zone_Default",
        TimeSpan? timeout = null)
    {
        return StartSession(
            "127.0.0.1", cluster.GatewayUdpPort, cluster.ConnectionKey, userId, authToken, initialZoneName, timeout, protocolVersion: 2);
    }

    /// <summary>
    /// 再接続をセッションが受理されるまで繰り返します。remote Gateway は、前のセッションの退役
    /// （通常 close）やリースの失効が終わるまで同じ利用者の新しいセッションを拒否するので、
    /// 切断や Gateway の再起動の直後は一度で受理されないことがある。
    /// </summary>
    /// <returns>受理されたクライアント。期限までに受理されなければ例外。</returns>
    public static TestGameClient StartSessionUntilAccepted(
        TestCluster cluster, string userId, string authToken, TimeSpan timeout, string initialZoneName = "Zone_Default")
        => StartSessionUntilAccepted("127.0.0.1", cluster.GatewayUdpPort, cluster.ConnectionKey, userId, authToken,
            initialZoneName, timeout, cluster.DumpAll);

    /// <summary>任意の Gateway endpoint へ、セッションが受理されるまで再接続を繰り返します。</summary>
    public static TestGameClient StartSessionUntilAccepted(
        string host, int port, string connectionKey, string userId, string authToken, string initialZoneName,
        TimeSpan timeout, Func<string> dumpOnFailure)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var client = Create();
            TimeSpan remaining = deadline - DateTime.UtcNow;
            TimeSpan attempt = remaining < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1)
                : remaining > TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : remaining;
            SessionOutcome outcome = client.StartSession(host, port, connectionKey, userId, authToken, initialZoneName, attempt);
            if (outcome == SessionOutcome.Accepted)
                return client;
            string lastOutcome = $"{outcome} ({client.RejectionReason})";
            // 待てば受理されうるのは、前のセッションの退役中（SessionRetiring）と応答待ちの時間切れだけ。
            // 認証の失敗などは再試行で隠さず、その場で失敗させる。
            bool retryable = outcome == SessionOutcome.Timeout ||
                outcome == SessionOutcome.Rejected && client.RejectionReason == "SessionRetiring";
            client.Dispose();
            if (!retryable || DateTime.UtcNow >= deadline)
                throw new InvalidOperationException(
                    $"再接続が受理されませんでした（最後の結果: {lastOutcome}）。{Environment.NewLine}{dumpOnFailure()}");
            Thread.Sleep(500);
        }
    }

    /// <summary>
    /// 任意の UDP endpoint（テスト用ロードバランサーを含む）へ接続してセッションを確立します。
    /// 通常の単一 Gateway テストは従来どおり <see cref="StartSession(TestCluster,string,string,string,TimeSpan?)"/>
    /// を使うため、プロキシをこのクライアントの既定経路へ混ぜません。
    /// </summary>
    public SessionOutcome StartSession(
        string host,
        int port,
        string connectionKey,
        string userId,
        string authToken,
        string initialZoneName = "Zone_Default",
        TimeSpan? timeout = null,
        int protocolVersion = 2)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(20);
        _net.Connect(host, port, connectionKey);

        if (!WaitFor(() => _serverPeer != null, TimeSpan.FromSeconds(10)))
            return SessionOutcome.Timeout;

        if (protocolVersion == 2)
        {
            Send(new SessionHello2Packet
            {
                ProtocolVersion = 2,
                UserId = userId,
                AuthToken = authToken,
                InitialZoneId = -1,
                InitialZoneName = initialZoneName,
            });
        }
        else
        {
            Send(new SessionHelloPacket
            {
                UserId = userId,
                AuthToken = authToken,
                InitialZoneId = 1,
                InitialZoneName = initialZoneName,
            });
        }

        WaitFor(() => (SessionOutcome)_outcome != SessionOutcome.Timeout, limit);
        return (SessionOutcome)_outcome;
    }

    /// <summary>受理済みセッションで任意の制御パケットを送ります。</summary>
    /// <typeparam name="T">パケット型。</typeparam>
    /// <param name="packet">送るパケット。</param>
    // SubscribeReusable は同じ packet インスタンスを次の受信で上書きする。保持する packet は必ず複製する。
    private static T CopyPacket<T>(T packet) where T : class
        => System.Text.Json.JsonSerializer.Deserialize<T>(System.Text.Json.JsonSerializer.Serialize(packet))!;

    /// <summary>
    /// 進行コマンドを protocol v2 の形（ProtocolVersion、CommandEpoch、Sequence、期待リビジョン）で送り、
    /// その Sequence の terminal（NextSequence の前進）が届くまで待ちます。remote Gateway は
    /// これらの項目のないコマンドを受け付けない。
    /// </summary>
    /// <returns>terminal が期限内に届いたら <c>true</c>。</returns>
    public bool SendProgressCommand<T>(T packet, TimeSpan? timeout = null) where T : class, new()
    {
        long sentSequence = NextSequence;
        SetCommandField(packet, "ProtocolVersion", 2);
        SetCommandField(packet, "CommandEpoch", CommandEpoch);
        SetCommandField(packet, "Sequence", sentSequence);
        SetCommandField(packet, "ExpectedProgressRevision", ProgressRevision);
        Send(packet);
        return WaitFor(() => NextSequence > sentSequence, timeout);
    }

    private static void SetCommandField<T>(T packet, string name, long value)
    {
        System.Reflection.PropertyInfo property = typeof(T).GetProperty(name)
            ?? throw new InvalidOperationException($"{typeof(T).Name} は進行コマンドの項目 {name} を持ちません。");
        property.SetValue(packet, property.PropertyType == typeof(int) ? (object)checked((int)value) : value);
    }

    public void ConnectWithoutSession(TestCluster cluster)
    {
        _net.Connect("127.0.0.1", cluster.GatewayUdpPort, cluster.ConnectionKey);
        Assert.True(WaitFor(() => _serverPeer != null));
    }

    public byte[] SendGameplay<T>(T packet) where T : class, new()
    {
        var peer = _serverPeer ?? throw new InvalidOperationException("Client is disconnected.");
        var writer = new NetDataWriter();
        new NetPacketProcessor().Write(writer, packet);
        peer.Send(writer, GameplayChannel, DeliveryMethod.ReliableOrdered);
        return writer.CopyData();
    }

    public void Send<T>(T packet) where T : class, new()
    {
        NetPeer peer = _serverPeer ?? throw new InvalidOperationException("Gateway へ接続していません。");
        lock (_sendLock)
        {
            _writer.Reset();
            _processor.Write(_writer, packet);
            peer.Send(_writer, ControlChannel, DeliveryMethod.ReliableOrdered);
        }
    }

    /// <summary>条件が満たされるまで待ちます。</summary>
    /// <param name="condition">判定式。</param>
    /// <param name="timeout">上限時間。</param>
    /// <returns>満たされたら <c>true</c>。</returns>
    public static bool WaitFor(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TestTimeouts.Default);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;

            Thread.Sleep(25);
        }

        return condition();
    }

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _pumpCancellation.Cancel();
        try
        {
            _pump.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 停止時の競合は無視する。
        }

        _net.Stop();
        _pumpCancellation.Dispose();
    }

    private async Task PumpAsync()
    {
        while (!_pumpCancellation.IsCancellationRequested)
        {
            _net.PollEvents();
            try
            {
                await Task.Delay(10, _pumpCancellation.Token);
            }
            catch (TaskCanceledException)
            {
                return;
            }
        }
    }

}
