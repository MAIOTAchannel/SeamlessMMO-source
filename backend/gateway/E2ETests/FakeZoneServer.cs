using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using LiteNetLib;
using LiteNetLib.Utils;
using GatewayServer;
using Seamless.Networking;
using Seamless.ZoneTransfer;
using Zone.ZoneManager.V1;

namespace Seamless.E2ETests;

/// <summary>
/// ゾーンサーバーの代役（docs/system-gap-analysis.md 5.2）。
///
/// Unity のゾーンサーバーを立てずに Auth → Gateway → Zone の経路を通すため、
/// ゾーン側が果たす最小限の役割だけを実装する。
///   1. ZoneManager へ自己登録して zoneId をもらう
///   2. Gateway からのアウトバウンド接続を接続キーで受ける
///   3. GatewayHelloPacket に ZoneRegisterPacket で応答する
///   4. ClientJoinPacket / ClientLeavePacket を記録する
///
/// 実装が本物とずれないよう、パケット定義は GatewayControlPackets.cs をそのままリンクしている。
/// </summary>
internal sealed class FakeZoneServer : IDisposable
{
    /// <summary>GatewayServer.NetChannels と同じ値。ずれるとチャンネル違いで届かない。</summary>
    private const byte ControlChannel = 1;
    private const byte MovementSnapshotChannel = 2;
    private const byte ChannelCount = 3;

    private readonly NetManager _net;
    private readonly NetPacketProcessor _processor = new();
    private readonly NetPacketProcessor _boundedEventProcessor = new();
    private readonly BoundedEventChannelPolicy? _boundedEventPolicy;
    private readonly NetDataWriter _writer = new();
    private readonly object _writerGate = new();
    private readonly string _connectionKey;
    private readonly string _serverSecret;
    private readonly ConcurrentQueue<JoinNotice> _joins = new();
    private readonly ConcurrentQueue<string> _leftSessionIds = new();
    private readonly ConcurrentQueue<SkillExecutionNotice> _executedSkills = new();
    private readonly ConcurrentQueue<EntityGhostUpdatePacket> _ghostUpdates = new();
    private readonly ConcurrentQueue<EntityGhostRemovePacket> _ghostRemoves = new();
    private readonly ConcurrentQueue<NpcTransferPacket> _npcTransfers = new();
    private readonly ConcurrentQueue<GuardianKillAckPacket> _guardianKillAcks = new();
    private readonly ConcurrentQueue<ZoneProgressEventTerminal2Packet> _terminals = new();
    private readonly ConcurrentQueue<ZoneAdminCommandPacket> _adminCommands = new();
    private readonly ConcurrentDictionary<string, NetPeer> _adminCommandPeers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ClientJoin2Packet> _joins2 = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _finalEventSequenceByPlacement = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sourceRetireReceiptByRetirement = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _normalAppliedByRetirement = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ZoneTransferDrainBegin2Packet> _drainBeginBySourcePlacement = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _activationReceiptByTransfer = new(StringComparer.Ordinal);
    // drain / close の開始後は、その placement の新しい durable event を受け付けない（実 Zone の seal と同じ）。
    private readonly ConcurrentDictionary<string, bool> _sealedPlacements = new(StringComparer.Ordinal);
    // 送ったが Terminal ACK がまだの event（EventId → placement）。Ready はこれが無くなってから返す。
    private readonly ConcurrentDictionary<string, string> _outstandingEvents = new(StringComparer.Ordinal);
    // 自分が返した CloseReady2 / DrainReady2 の内容。SourceRetire2 はこれと一致するときだけ応じる。
    private readonly ConcurrentDictionary<string, (string RetirementId, long FinalEventSequence)> _closeReadyByPlacement = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string RetirementId, long FinalEventSequence)> _drainReadyByPlacement = new(StringComparer.Ordinal);
    // autoConfirmTransfers が false のとき、ConfirmTransfer まで保留する Activated2（転送先の session ごと）。
    private readonly ConcurrentDictionary<string, (NetPeer Peer, ZoneTransferActivated2Packet Packet)> _heldActivations = new(StringComparer.Ordinal);
    private readonly object _leftGate = new();
    // seal と未完了 event の登録を同じ境界で行う（seal 後に event が出て Ready の最終 sequence を追い越さない）。
    private readonly object _sealGate = new();
    // drain / close の Begin の再送に、同じ Ready を返し直すための送信（placement ごと）。
    private readonly ConcurrentDictionary<string, Action> _readyResendByPlacement = new(StringComparer.Ordinal);
    // Commit2 は転送ごとに一度だけ処理し、再送には同じ Activated2 を返す（実 Zone の prepared.Activated と同じ）。
    private readonly ConcurrentDictionary<string, bool> _commitStarted = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ZoneTransferActivated2Packet> _activatedByTransfer = new(StringComparer.Ordinal);

    /// <summary>Gateway と共有するゾーン転送の署名鍵。転送の各パケットの MAC に使う。</summary>
    internal byte[] TransferKey { get; init; } = Array.Empty<byte>();

    /// <summary>durable zone-event の outbox lease を取る ZoneManager の HTTP アドレス。</summary>
    internal string ZoneManagerHttpAddress { get; init; } = string.Empty;

    /// <summary>outbox lease の active 秘密。</summary>
    internal string OutboxActiveSecret { get; init; } = string.Empty;
    private readonly CancellationTokenSource _pumpCancellation = new();
    private readonly Task _pump;
    private Task? _statusHeartbeat;
    private volatile bool _registerAcknowledged;
    private volatile bool _everConnected;
    // 同じゾーンへ複数 Gateway が同時に接続する。最後に接続した 1 本だけを覚えると、
    // Gateway A が参加させたセッションへの返信を Gateway B へ誤送信してしまう。
    private readonly ConcurrentDictionary<NetPeer, byte> _gatewayPeers = new();
    private readonly HashSet<NetPeer> _authenticatedGatewayPeers = new();
    private readonly ConcurrentDictionary<string, NetPeer> _gatewayPeerBySession = new(StringComparer.Ordinal);
    // 失敗時の診断用に、session 所有の変化と冒険操作の検証結果を時系列で残す。
    private readonly ConcurrentQueue<string> _sessionDiagnostics = new();

    /// <summary>session の join / leave / 切断と冒険操作の検証結果の時系列。</summary>
    public string SessionDiagnostics => string.Join(Environment.NewLine, _sessionDiagnostics);

    private void RecordDiagnostic(string message) =>
        _sessionDiagnostics.Enqueue($"{DateTime.UtcNow:HH:mm:ss.fff} [{ZoneName}] {message}");
    private readonly ConcurrentDictionary<string, string> _userBySession = new(StringComparer.Ordinal);
    // 実 Zone の _sessionTransferSequences と同じく、参加済み session の現在世代を記録する。
    // E2E の FakeZone だけが無条件に検証成功すると production validator の退行を見逃す。
    private readonly ConcurrentDictionary<string, int> _transferGenerationBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _playerEntityIdsBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, uint> _movementSnapshotSequences = new(StringComparer.Ordinal);
    private readonly bool _autoConfirmTransfers;
    private readonly bool _autoRespondToSkillExecutions;
    // 本物の GatewayConnector が scene の AdventureWorldLayout から登録する属性を、
    // E2E 偽 Zone ではテスト起動者が明示する。Zone 名の prefix 推測に戻さない。
    private readonly bool _isAdventureMode;
    private readonly bool _isRemoteMode;
    private readonly int _zoneRegistrationVersion;
    private readonly double _originX;
    private readonly double _originY;
    private readonly double _originZ;
    private readonly int _zoneRegister3ProtocolVersion;
    private readonly string? _zoneRegister3BootLifecycleIdOverride;
    private readonly string _bootLifecycleId = Guid.NewGuid().ToString("N");
    private long _nextGuardianKillSequence;
    private int _nextPlayerEntityId = 100_000;
    private int _disposeState;

    private FakeZoneServer(
        NetManager net,
        string connectionKey,
        string serverSecret,
        int zoneIntId,
        string zoneName,
        bool autoConfirmTransfers,
        bool autoRespondToSkillExecutions,
        bool isAdventureMode,
        bool isRemoteMode = false,
        bool useZoneRegister2 = false,
        bool useZoneRegister3 = false,
        bool useZoneRegister4 = false,
        int zoneRegister3ProtocolVersion = 3,
        string? zoneRegister3BootLifecycleIdOverride = null,
        double originX = 0d,
        double originY = 0d,
        double originZ = 0d,
        BoundedEventChannelPolicy? boundedEventPolicy = null)
    {
        _net = net;
        _connectionKey = connectionKey;
        _serverSecret = serverSecret;
        ZoneIntId = zoneIntId;
        ZoneName = zoneName;
        _autoConfirmTransfers = autoConfirmTransfers;
        _autoRespondToSkillExecutions = autoRespondToSkillExecutions;
        _isAdventureMode = isAdventureMode;
        _isRemoteMode = isRemoteMode;
        _zoneRegistrationVersion = useZoneRegister4 || (isRemoteMode && !useZoneRegister2 && !useZoneRegister3)
            ? 4
            : useZoneRegister3 ? 3 : useZoneRegister2 ? 2 : 1;
        _originX = originX;
        _originY = originY;
        _originZ = originZ;
        _zoneRegister3ProtocolVersion = zoneRegister3ProtocolVersion;
        _zoneRegister3BootLifecycleIdOverride = zoneRegister3BootLifecycleIdOverride;
        _boundedEventPolicy = boundedEventPolicy;
        _pump = Task.Run(PumpAsync);
    }

    public int Port { get; private init; }
    public int ZoneIntId { get; }
    public string ZoneName { get; }
    /// <summary>実 Zone と同じく process 起動ごとに一度だけ生成する boot identity。</summary>
    public string BootLifecycleId => _bootLifecycleId;
    public double OriginX => _originX;
    public double OriginY => _originY;
    public double OriginZ => _originZ;

    /// <summary>ZoneManager が発行したゾーン ID（GUID 文字列）。</summary>
    public string ZoneManagerId { get; private set; } = string.Empty;
    public long ZoneManagerGeneration { get; private set; }

    /// <summary>Gateway が ZoneRegisterPacket を受理したか。</summary>
    public bool IsRegistered => _registerAcknowledged;

    /// <summary>Gateway から届いた参加通知 1 件分。</summary>
    /// <param name="SessionId">対象セッション。</param>
    /// <param name="IsZoneTransfer">ゾーン間移動による参加か。</param>
    /// <param name="TransferSequence">転送の連番。TransferReadyPacket にそのまま返す。</param>
    internal readonly record struct JoinNotice(
        string SessionId,
        bool IsZoneTransfer,
        bool IsPrewarm,
        int TransferSequence,
        float SpawnX,
        float SpawnY,
        float SpawnZ,
        float VelocityX,
        float VelocityY,
        float VelocityZ);

    /// <summary>Gateway から届いたスキル実行要求の、テストで検証する不変な値コピー。</summary>
    internal readonly record struct SkillExecutionNotice(string SessionId, string SkillId, long ExecutionId);

    /// <summary>参加を通知されたセッション ID。</summary>
    public IReadOnlyList<string> JoinedSessionIds => _joins.Select(join => join.SessionId).ToArray();

    /// <summary>参加通知の全件。</summary>
    public IReadOnlyList<JoinNotice> Joins => _joins.ToArray();

    /// <summary>離脱を通知されたセッション ID。</summary>
    public IReadOnlyList<string> LeftSessionIds => _leftSessionIds.ToArray();

    /// <summary>Gateway から届いたスキル実行要求。</summary>
    public IReadOnlyList<SkillExecutionNotice> ExecutedSkills => _executedSkills.ToArray();

    public IReadOnlyList<EntityGhostUpdatePacket> GhostUpdates => _ghostUpdates.ToArray();

    public IReadOnlyList<EntityGhostRemovePacket> GhostRemoves => _ghostRemoves.ToArray();

    public IReadOnlyList<NpcTransferPacket> NpcTransfers => _npcTransfers.ToArray();


    /// <summary>Gateway から受領した管理 command。nonce を含む不変コピーをテストで検証します。</summary>
    public IReadOnlyList<ZoneAdminCommandPacket> AdminCommands => _adminCommands.ToArray();

    public bool WaitForNpcTransfer(string targetZoneName, TimeSpan timeout)
        => WaitFor(() => _npcTransfers.Any(packet => string.Equals(packet.TargetZoneName, targetZoneName, StringComparison.Ordinal)), timeout);

    /// <summary>
    /// 偽ゾーンを起動し、ZoneManager へ登録します。
    /// </summary>
    /// <param name="cluster">対象クラスタ。</param>
    /// <param name="zoneName">ゾーン名。</param>
    /// <param name="zoneIntId">整数ゾーン ID（1〜255 で一意にする）。</param>
    /// <param name="serverSecretOverride">わざと違うシークレットを出したい場合に指定する。</param>
    /// <returns>起動した偽ゾーン。</returns>
    public static FakeZoneServer Start(
        TestCluster cluster,
        string zoneName = "Zone_Default",
        int zoneIntId = 1,
        string? serverSecretOverride = null,
        bool autoConfirmTransfers = true,
        bool autoRespondToSkillExecutions = false,
        bool isAdventureMode = false,
        bool includeRuntimeTopology = false,
        bool isRemoteMode = true,
        bool useZoneRegister2 = false,
        bool useZoneRegister3 = false,
        int zoneRegister3ProtocolVersion = 3,
        string? zoneRegister3BootLifecycleIdOverride = null,
        bool useZoneRegister4 = false,
        double originX = 0d,
        double originY = 0d,
        double originZ = 0d)
    {
        var listener = new EventBasedNetListener();
        (NetManager net, BoundedEventChannelPolicy? policy) = CreateNetManager(listener, isRemoteMode);

        int port = TestPaths.StartNetManagerOnFreeUdpPort(net);

        var zone = new FakeZoneServer(
            net, cluster.ConnectionKey, serverSecretOverride ?? cluster.ServerSecret, zoneIntId, zoneName,
            autoConfirmTransfers, autoRespondToSkillExecutions, isAdventureMode, isRemoteMode,
            useZoneRegister2, useZoneRegister3, useZoneRegister4, zoneRegister3ProtocolVersion,
            zoneRegister3BootLifecycleIdOverride, originX, originY, originZ, policy)
        {
            Port = port,
            TransferKey = cluster.ZoneTransferKey,
            ZoneManagerHttpAddress = cluster.ZoneManagerAddress,
            OutboxActiveSecret = cluster.ZoneOutboxLeaseActiveSecret,
        };

        zone.Wire(listener);
        // remote Gateway の Zone は runtime id を登録する。admin topology の E2E も、
        // 未接続 target を発見するためにこれを使う。
        try
        {
            zone.RegisterWithZoneManager(cluster.ZoneManagerAddress,
                runtimeZoneId: isRemoteMode || includeRuntimeTopology ? zone.ZoneIntId : null);
        }
        catch (RpcException error)
        {
            // 検査は変えていない（失敗は失敗のまま）。CI で間欠的に Unimplemented が出るので、
            // そのポートで実際に応えた相手と ZoneManager の状態を、失敗メッセージに残す。
            string diagnostic = cluster.DescribeZoneManagerEndpoint();
            zone.Dispose();
            throw new InvalidOperationException(
                $"ZoneManager への登録が gRPC {error.StatusCode} で失敗しました。{diagnostic}", error);
        }
        return zone;
    }

    /// <summary>
    /// remote モードの Zone は channel 3 に bounded event の断片化方針を設定した NetManager を使う。
    /// </summary>
    private static (NetManager Net, BoundedEventChannelPolicy? Policy) CreateNetManager(EventBasedNetListener listener, bool isRemoteMode)
    {
        if (!isRemoteMode)
            return (new NetManager(listener) { ChannelsCount = ChannelCount }, null);
        var net = new NetManager(listener)
        {
            ChannelsCount = 4,
            MtuDiscovery = false,
            MtuOverride = 0,
        };
        // Gateway は 1 つの Zone へ複数の peer（control と zone-event）で繋ぐ。current peer の上限が 1 だと
        // 2 本目の Prepare が拒否され、どちらの peer で session が join したかで Channel 3 が使えなくなる（CI で再現）。
        var policy = new BoundedEventChannelPolicy(
            new BoundedEventChannelCapacity(1024, 4),
            BoundedEventChannelPolicy.PacketHash<ZoneProgressEventTerminal2Packet>());
        net.ConfigureChannelThreeFragmentPolicy(policy);
        return (net, policy);
    }

    /// <summary>
    /// 複数 Gateway 実プロセスクラスタへ偽ゾーンを登録します。
    /// 同じ FakeZone を 2 台の Gateway が利用する場合でも、返信先は参加セッションごとに
    /// 記録するため、接続順で配送先が入れ替わりません。
    /// </summary>
    public static FakeZoneServer Start(
        MultiGatewayTestCluster cluster,
        int zoneManagerIndex,
        string zoneName = "Zone_Default",
        int zoneIntId = 1,
        string? serverSecretOverride = null,
        bool autoConfirmTransfers = true,
        bool autoRespondToSkillExecutions = false,
        bool isAdventureMode = false,
        bool isRemoteMode = true,
        bool useZoneRegister2 = false,
        bool useZoneRegister3 = false,
        int zoneRegister3ProtocolVersion = 3,
        string? zoneRegister3BootLifecycleIdOverride = null,
        bool useZoneRegister4 = false,
        double originX = 0d,
        double originY = 0d,
        double originZ = 0d)
    {
        var listener = new EventBasedNetListener();
        (NetManager net, BoundedEventChannelPolicy? policy) = CreateNetManager(listener, isRemoteMode);

        int port = TestPaths.StartNetManagerOnFreeUdpPort(net);

        var zone = new FakeZoneServer(
            net, cluster.ConnectionKey, serverSecretOverride ?? cluster.ServerSecret, zoneIntId, zoneName,
            autoConfirmTransfers, autoRespondToSkillExecutions, isAdventureMode, isRemoteMode,
            useZoneRegister2, useZoneRegister3, useZoneRegister4, zoneRegister3ProtocolVersion,
            zoneRegister3BootLifecycleIdOverride, originX, originY, originZ, policy)
        {
            Port = port,
            TransferKey = cluster.ZoneTransferKey,
            ZoneManagerHttpAddress = cluster.ZoneManagerAddress(zoneManagerIndex),
            OutboxActiveSecret = cluster.ZoneOutboxLeaseActiveSecret,
        };

        zone.Wire(listener);
        try
        {
            zone.RegisterWithZoneManager(cluster.ZoneManagerAddress(zoneManagerIndex), zone.ZoneIntId);
        }
        catch (Exception exception)
        {
            zone.Dispose();
            throw new InvalidOperationException(cluster.DumpAll(), exception);
        }
        return zone;
    }

    /// <summary>
    /// 指定セッションの参加通知が届くまで待ちます。
    /// </summary>
    /// <param name="timeout">上限時間。</param>
    /// <returns>届いたら <c>true</c>。</returns>
    public bool WaitForAnyJoin(TimeSpan timeout) => WaitFor(() => !_joins.IsEmpty, timeout);

    /// <summary>
    /// 指定セッションの参加通知が届くまで待ちます。
    /// </summary>
    /// <param name="sessionId">対象セッション。</param>
    /// <param name="timeout">上限時間。</param>
    /// <returns>届いたら <c>true</c>。</returns>
    public bool WaitForJoin(string sessionId, TimeSpan timeout)
        => WaitFor(() => _joins.Any(join => join.SessionId == sessionId), timeout);

    public bool WaitForAdminCommand(string requestId, TimeSpan timeout)
        => WaitFor(() => _adminCommands.Any(command => string.Equals(command.RequestId, requestId, StringComparison.Ordinal)), timeout);

    /// <summary>受領済み管理 command に対する Zone 権威結果を返します。nonce を任意に差し替えて偽造防止も検証できます。</summary>
    public void ReplyAdminCommand(ZoneAdminCommandPacket command, bool succeeded, string worldId = "", long worldRevision = -1,
        string payloadJson = "", string errorCode = "", string message = "", string? commandNonceOverride = null)
    {
        if (!_adminCommandPeers.TryGetValue(command.CommandNonce, out NetPeer? peer))
            throw new InvalidOperationException("管理 command の送信元 Gateway peer がありません。");
        Send(peer, new ZoneAdminResultPacket
        {
            RequestId = command.RequestId,
            Succeeded = succeeded,
            ErrorCode = errorCode,
            Message = message,
            WorldId = worldId,
            WorldRevision = worldRevision,
            PayloadJson = payloadJson,
            CommandNonce = commandNonceOverride ?? command.CommandNonce,
        });
    }

    /// <summary>
    /// 別ゾーンへの移動を Gateway へ要求します（境界通過の代役）。
    /// </summary>
    /// <param name="sessionId">移動させるセッション。</param>
    /// <param name="targetZoneName">移動先のゾーン名。空なら Gateway が選ぶ。</param>
    public void RequestTransfer(
        string sessionId,
        string targetZoneName,
        float spawnX = 1f,
        float spawnY = 2f,
        float spawnZ = 3f,
        float velocityX = 0f,
        float velocityY = 0f,
        float velocityZ = 0f,
        bool isPrewarm = false)
    {
        NetPeer peer = GatewayPeerFor(sessionId);
        Send(peer, new ZoneTransferRequestPacket
        {
            SessionId = sessionId,
            TargetZoneName = targetZoneName,
            IsPrewarm = isPrewarm,
            SpawnX = spawnX,
            SpawnY = spawnY,
            SpawnZ = spawnZ,
            VelocityX = velocityX,
            VelocityY = velocityY,
            VelocityZ = velocityZ,
        });
    }

    /// <summary>指定セッションへ snapshot wrapper を専用 Unreliable channel で送ります。</summary>
    public void SendMovementSnapshot(string sessionId, int transferSequence, byte[] payload)
    {
        NetPeer peer = GatewayPeerFor(sessionId);
        SendMovementSnapshot(peer, new TargetedMovementSnapshotPacket
        {
            SessionId = sessionId,
            TransferSequence = transferSequence,
            SnapshotSequence = _movementSnapshotSequences.AddOrUpdate(sessionId, 1u, static (_, previous) => unchecked(previous + 1u)),
            Payload = payload,
        });
    }

    /// <summary>
    /// 権威でなくなった Zone から snapshot を送る検証用。session との対応が消えていても、
    /// 接続中のいずれかの Gateway peer から指定 session 宛てに送ります。
    /// </summary>
    public void SendMovementSnapshotFromAnyGatewayPeer(string sessionId, int transferSequence, byte[] payload)
    {
        NetPeer peer = _gatewayPeers.Keys.FirstOrDefault(candidate => candidate.ConnectionState == ConnectionState.Connected)
            ?? throw new InvalidOperationException("接続中の Gateway peer がありません。");
        SendMovementSnapshot(peer, new TargetedMovementSnapshotPacket
        {
            SessionId = sessionId,
            TransferSequence = transferSequence,
            SnapshotSequence = _movementSnapshotSequences.AddOrUpdate(sessionId, 1u, static (_, previous) => unchecked(previous + 1u)),
            Payload = payload,
        });
    }

    /// <summary>2 つのセッションが、この Zone へ別々の Gateway 接続で参加しているか。</summary>
    public bool UsesDifferentGatewayPeers(string firstSessionId, string secondSessionId)
        => _gatewayPeerBySession.TryGetValue(firstSessionId, out NetPeer? first) &&
           _gatewayPeerBySession.TryGetValue(secondSessionId, out NetPeer? second) &&
           first != second;

    /// <summary>参加通知の transfer sequence。remote の参加は 0。</summary>
    public int TransferSequenceFor(string sessionId)
        => _joins.LastOrDefault(join => join.SessionId == sessionId) is JoinNotice join
            ? join.TransferSequence
            : throw new InvalidOperationException($"session={sessionId} の参加通知がありません。");

    /// <summary>
    /// sourceSession を参加させた Gateway へ、targetSession 宛ての packet を送ります。
    /// 2 セッションが別 Gateway に属していれば、Gateway 間の転送が必須になります。
    /// </summary>
    public void SendTargetedPayloadVia(string sourceSessionId, string targetSessionId, int targetTransferSequence, byte[] payload)
    {
        if (!_gatewayPeerBySession.TryGetValue(sourceSessionId, out NetPeer? sourcePeer) ||
            sourcePeer.ConnectionState != ConnectionState.Connected)
            throw new InvalidOperationException($"source session={sourceSessionId} の Gateway 接続がありません。");
        Send(sourcePeer, new TargetedPacket
        {
            SessionId = targetSessionId,
            TransferSequence = targetTransferSequence,
            Payload = (byte[])payload.Clone(),
        });
    }

    /// <summary>転送 Ready 前のバッファ順序検証用に、信頼性ゲームプレイ payload を送ります。</summary>
    public void SendTargetedPayload(string sessionId, int transferSequence, byte[] payload)
    {
        NetPeer peer = GatewayPeerFor(sessionId);
        Send(peer, new TargetedPacket
        {
            SessionId = sessionId,
            TransferSequence = transferSequence,
            Payload = payload,
        });
    }

    /// <summary>未知/通常 gameplay の後ろへ forged binding を連結する fail-open 回帰用 payload。</summary>
    public void SendCompositeForgedZoneBindingPayload(string sessionId, int transferSequence, int zoneId, string bootLifecycleId)
    {
        byte[] payload;
        lock (_writerGate)
        {
            _writer.Reset();
            _processor.Write(_writer, new StatusStatePacket { Level = 1, Experience = 2, Class = 0 });
            _processor.Write(_writer, new NetworkPackets.Zone.ZoneTransferredPacket
            {
                ZoneId = zoneId,
                BootLifecycleId = bootLifecycleId,
                BindingNonce = "forged-nonce",
            });
            payload = _writer.CopyData();
        }
        SendTargetedPayload(sessionId, transferSequence, payload);
    }

    public void SendGhostUpdate(string sessionId, int entityId, float x = 1f, float y = 2f, float z = 3f) =>
        Send(GatewayPeerFor(sessionId), CreateGhostUpdate(sessionId, entityId, x, y, z));

    public void BroadcastGhostUpdate(string sessionId, int entityId, float x = 1f, float y = 2f, float z = 3f)
    {
        // 実 Zone と同じく、ghost の relay lease を持つ Gateway に届くよう全認証済み接続へ送る。
        lock (_writerGate)
        {
            _writer.Reset();
            _processor.Write(_writer, CreateGhostUpdate(sessionId, entityId, x, y, z));
            foreach (NetPeer peer in _authenticatedGatewayPeers)
            {
                if (peer.ConnectionState == ConnectionState.Connected)
                    peer.Send(_writer, ControlChannel, DeliveryMethod.ReliableOrdered);
            }
        }
    }

    private static EntityGhostUpdatePacket CreateGhostUpdate(string sessionId, int entityId, float x, float y, float z) => new()
    {
        EntityId = entityId,
        SessionId = sessionId,
        EntityType = "Entity/Player",
        X = x,
        Y = y,
        Z = z,
    };

    public void SendNpcTransfer(string targetZoneName, string entityType, float spawnX, float spawnY, float spawnZ,
        float velocityX, float velocityY, float velocityZ)
    {
        Send(_gatewayPeers.Keys.First(), new NpcTransferPacket
        {
            TargetZoneName = targetZoneName,
            EntityType = entityType,
            SpawnX = spawnX,
            SpawnY = spawnY,
            SpawnZ = spawnZ,
            VelocityX = velocityX,
            VelocityY = velocityY,
            VelocityZ = velocityZ,
        });
    }

    public void SendGhostRemove(string sessionId, int entityId)
    {
        Send(GatewayPeerFor(sessionId), new EntityGhostRemovePacket { EntityId = entityId });
    }

    public bool WaitForTerminal(string eventId, TimeSpan timeout)
        => WaitFor(() => _terminals.Any(t => string.Equals(t.EventId, eventId, StringComparison.Ordinal) && t.Recorded && t.Outcome == "Ok"), timeout);

    /// <summary>
    /// remote Gateway へ、実 Zone と同じ durable zone-event（outbox lease つきの EnemyKilled）で撃破を送り、
    /// Terminal ACK が返るまで同じ eventId で再送します（event は EventId で冪等）。経験値と drop は
    /// ProgressServer の報酬カタログが決める（Zone は値を申告しない）。
    /// </summary>
    /// <returns>Terminal ACK が返ったら <c>true</c>。</returns>
    public bool ReportEnemyKilledRemote(string sessionId, string zoneManagerAddress, string activeSecret, string enemyId)
    {
        string eventId = Guid.NewGuid().ToString("D");
        long sequence = Interlocked.Increment(ref _nextGuardianKillSequence);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            ReportGuardianKillRemoteAsync(sessionId, zoneManagerAddress, activeSecret, enemyId, sequence, eventId)
                .GetAwaiter().GetResult();
            if (WaitForTerminal(eventId, TimeSpan.FromSeconds(10)))
                return true;
        }
        return false;
    }

    public async Task<string> ReportGuardianKillRemoteAsync(
        string sessionId,
        string zoneManagerHttpAddress,
        string activeSecret,
        string enemyId = "enemy_trail_guardian",
        long? guardianKillSequence = null,
        string? eventId = null)
    {
        if (!_joins2.TryGetValue(sessionId, out ClientJoin2Packet? join))
            throw new InvalidOperationException($"session={sessionId} の ClientJoin2 がありません。");

        NetPeer peer = GatewayPeerFor(sessionId);
        long sequence = guardianKillSequence ?? Interlocked.Increment(ref _nextGuardianKillSequence);
        // eventId を呼び出し側から固定できるようにする。ZoneEventTransportBridge の lease 検証は
        // 3 秒でタイムアウトすると（本体側リトライなしで）その回だけ黙って握り潰され、Terminal ACK が
        // 永久に返らなくなる。event は EventId で冪等なので、同じ eventId のまま再送すれば安全に retry できる。
        eventId ??= Guid.NewGuid().ToString("D");
        await SendZoneEventAsync(join, peer, zoneManagerHttpAddress, activeSecret,
            kind: 1, eventId, transferId: string.Empty, enemyId, sequence).ConfigureAwait(false);
        return eventId;
    }

    /// <summary>
    /// 実 Zone の durable outbox と同じ形で、outbox lease を取ってから ZoneProgressEventRequest2 を channel 3 へ送る。
    /// kind は 1 = EnemyKilled、2 = ZoneVisited（転送先の到着記録。EventId と TransferId に転送 ID を入れる）。
    /// </summary>
    private async Task SendZoneEventAsync(ClientJoin2Packet join, NetPeer peer, string zoneManagerHttpAddress, string activeSecret,
        byte kind, string eventId, string transferId, string enemyId, long sequence)
    {
        lock (_sealGate)
        {
            if (_sealedPlacements.ContainsKey(join.PlacementId))
                throw new InvalidOperationException($"placement={join.PlacementId} は drain / close 済みで、新しい event を受け付けない。");
            _outstandingEvents[eventId] = join.PlacementId;
        }
        try
        {
            await SendZoneEventCoreAsync(join, peer, zoneManagerHttpAddress, activeSecret, kind, eventId, transferId, enemyId, sequence)
                .ConfigureAwait(false);
        }
        catch
        {
            // 送れなかった event は未完了に残さない（Ready を永久に止めない）。
            _outstandingEvents.TryRemove(eventId, out string? _);
            throw;
        }
    }

    private async Task SendZoneEventCoreAsync(ClientJoin2Packet join, NetPeer peer, string zoneManagerHttpAddress, string activeSecret,
        byte kind, string eventId, string transferId, string enemyId, long sequence)
    {
        EnsureChannelThree(peer, TimeSpan.FromSeconds(10));
        string attemptId = Guid.NewGuid().ToString("D");
        // outbox lease の HolderId / RequestId は 32 文字 ("N") を要求する (ZoneOutboxLeaseHttp.TryRequest)。
        string holderId = ZoneManagerId;
        string requestId = Guid.NewGuid().ToString("N");

        (long token, long expires) = await AcquireLeaseAsync(
            zoneManagerHttpAddress, activeSecret, holderId, requestId,
            join.ZoneId, join.ZoneGeneration, join.UserId, join.SessionEpoch, join.PlacementId);

        byte[] savedBytes = BuildEventSavedBytes(kind, eventId, join.UserId, join.SessionEpoch, join.PlacementId, sequence, join.ZoneId, transferId, enemyId);
        // 通常 close / drain の Ready は、この placement で送った最後の event sequence を返す。
        _finalEventSequenceByPlacement.AddOrUpdate(join.PlacementId, sequence, (_, previous) => Math.Max(previous, sequence));

        var request = new ZoneProgressEventRequest2Packet
        {
            ProtocolVersion = 2,
            AttemptId = attemptId,
            HolderId = holderId,
            RequestId = requestId,
            ZoneId = join.ZoneId,
            RuntimeGeneration = join.ZoneGeneration,
            UserId = join.UserId,
            SessionEpoch = join.SessionEpoch,
            PlacementId = join.PlacementId,
            Mode = "Active",
            FencingToken = token,
            ExpiresUnixMilliseconds = expires,
            SavedBytes = savedBytes,
        };

        // Gateway は同じ Zone へ複数 peer で繋ぎ、Channel 3 の権威（zone-event 接続）は Gateway 側が決める。
        // 権威でない peer への送信は Gateway が黙って捨てるだけで、event は EventId で冪等なので、
        // Channel 3 を活性化できた接続中の全 peer へ同じ event を送って確実に権威へ届ける。
        var targets = new List<NetPeer> { peer };
        foreach (NetPeer candidate in _gatewayPeers.Keys)
        {
            if (!ReferenceEquals(candidate, peer) && candidate.ConnectionState == ConnectionState.Connected && TryActivateChannelThree(candidate))
                targets.Add(candidate);
        }
        lock (_writerGate)
        {
            foreach (NetPeer target in targets)
            {
                _writer.Reset();
                _boundedEventProcessor.Write(_writer, request);
                target.Send(_writer, 3, DeliveryMethod.ReliableOrdered);
            }
        }
    }

    private static async Task<(long Token, long ExpiresUnixMilliseconds)> AcquireLeaseAsync(
        string zoneManagerHttpAddress, string activeSecret, string holderId, string requestId,
        string zoneId, long generation, string userId, long sessionEpoch, string placementId, long ttlMilliseconds = 30_000)
    {
        using var client = new HttpClient { BaseAddress = new Uri(zoneManagerHttpAddress), Timeout = TimeSpan.FromSeconds(5) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/zone-outbox-leases/acquire")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                HolderId = holderId,
                RequestId = requestId,
                ZoneId = zoneId,
                RuntimeGeneration = generation,
                UserId = userId,
                SessionEpoch = sessionEpoch,
                PlacementId = placementId,
                Mode = "Active",
                TtlMilliseconds = ttlMilliseconds,
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Zone-Outbox-Lease-Credential", activeSecret);
        using HttpResponseMessage response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using JsonDocument reply = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        return (reply.RootElement.GetProperty("FencingToken").GetInt64(), reply.RootElement.GetProperty("ExpiresUnixMilliseconds").GetInt64());
    }

    /// <summary>ZoneProgressEventCodec.Encode と同じ並び（magic、形式、protocol、kind、各項目）で saved bytes を作る。</summary>
    private static byte[] BuildEventSavedBytes(
        byte kind, string eventId, string userId, long sessionEpoch, string placementId, long sequence, string zoneId,
        string transferId, string enemyId)
    {
        using var stream = new MemoryStream();
        WriteInt32(stream, unchecked((int)0x5A504556));
        stream.WriteByte(1);
        WriteInt32(stream, 2);
        stream.WriteByte(kind);
        WriteString(stream, eventId);
        WriteString(stream, userId);
        WriteInt64(stream, sessionEpoch);
        WriteString(stream, placementId);
        WriteInt64(stream, sequence);
        WriteString(stream, zoneId);
        WriteString(stream, transferId);
        WriteString(stream, enemyId);
        return stream.ToArray();
    }

    private static void WriteInt32(Stream stream, int value)
    {
        for (int i = 3; i >= 0; i--) stream.WriteByte((byte)(value >> (8 * i)));
    }

    private static void WriteInt64(Stream stream, long value)
    {
        unchecked { for (int i = 7; i >= 0; i--) stream.WriteByte((byte)(value >> (8 * i))); }
    }

    private static void WriteString(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    public bool WaitForGhostUpdate(int entityId, TimeSpan timeout) =>
        WaitFor(() => _ghostUpdates.Any(packet => packet.EntityId == entityId), timeout);

    public bool WaitForGhostRemove(int entityId, TimeSpan timeout) =>
        WaitFor(() => _ghostRemoves.Any(packet => packet.EntityId == entityId), timeout);

    /// <summary>
    /// 自動応答を無効化した転送のコミットを明示的に許可します。remote の転送では、保留していた
    /// 転送先の Activated2 を送る（Gateway はこれで転送を確定する）。
    /// </summary>
    public void ConfirmTransfer(string sessionId, int transferSequence)
    {
        if (_isRemoteMode)
        {
            // Commit2 は ProgressServer の switch の後に届くので、保留の Activated2 ができるまで待つ。
            // remote の Gateway は Legacy の TransferReady で転送を確定しないので、それは送らない。
            if (!WaitFor(() => _heldActivations.ContainsKey(sessionId), TestTimeouts.Scaled(TimeSpan.FromSeconds(30))) ||
                !_heldActivations.TryRemove(sessionId, out (NetPeer Peer, ZoneTransferActivated2Packet Packet) held))
                throw new InvalidOperationException($"session={sessionId} の転送先 Activated2 が保留されていません（Commit2 が届いていない）。");
            Send(held.Peer, held.Packet);
            return;
        }
        NetPeer peer = GatewayPeerFor(sessionId);
        Send(peer, new TransferReadyPacket
        {
            SessionId = sessionId,
            TransferSequence = transferSequence,
            MovementSnapshotFence = _movementSnapshotSequences.GetValueOrDefault(sessionId),
        });
    }

    /// <summary>
    /// 否定試験用に、remote モードでも Legacy の TransferReadyPacket をそのまま送ります。
    /// </summary>
    public void SendLegacyTransferReady(string sessionId, int transferSequence)
    {
        NetPeer peer = GatewayPeerFor(sessionId);
        Send(peer, new TransferReadyPacket
        {
            SessionId = sessionId,
            TransferSequence = transferSequence,
            MovementSnapshotFence = _movementSnapshotSequences.GetValueOrDefault(sessionId),
        });
    }

    /// <summary>Gateway による登録受理を待ちます。</summary>
    /// <param name="timeout">上限時間。</param>
    /// <returns>受理されたら <c>true</c>。</returns>
    public bool WaitForRegistration(TimeSpan timeout) => WaitFor(() => _registerAcknowledged, timeout);

    /// <summary>Gateway に切断されるまで待ちます（不正シークレットの検証用）。</summary>
    /// <param name="timeout">上限時間。</param>
    /// <returns>切断されたら <c>true</c>。</returns>
    public bool WaitForDisconnect(TimeSpan timeout) => WaitFor(() => _everConnected && _gatewayPeers.IsEmpty, timeout);

    /// <summary>現在接続中の Gateway 本数。2 Gateway 起動確認に使う。</summary>
    public int GatewayPeerCount => _gatewayPeers.Count;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        _pumpCancellation.Cancel();
        try
        {
            _pump.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 停止時の競合は無視する。
        }
        try
        {
            _statusHeartbeat?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 停止時のRPC中断は無視する。
        }

        _net.Stop();
        _pumpCancellation.Dispose();
    }

    /// <summary>
    /// remote Gateway の通常 close（切断）に、実 Zone（ZoneNormalCloseCoordinator）と同じ順で応答する。
    /// CloseBegin2 → CloseReady2（最終 event sequence）→ SourceRetire2 → Receipt2 → Confirm2 →
    /// NormalRetirementApplied2 → AppliedReceipt2。CloseBegin2 を受けた時点で、その session は離脱したとみなす。
    /// </summary>
    private void WireRemoteNormalClose()
    {
        // 実 Zone（GatewayConnector.OnAdmissionCommitted2）と同じく、入場の確定には同じ tuple の受領で答える。
        // これが無いと Gateway は commit を保留したままにし、通常 close の Draining から先へ進めない。
        _processor.SubscribeReusable<ZoneAdmissionCommitted2Packet, NetPeer>((p, peer) =>
        {
            RecordDiagnostic($"admission-committed session={p.SessionId} placement={p.PlacementId} purpose={p.AdmissionPurpose}");
            Send(peer, new ZoneAdmissionCommittedReceipt2Packet
            {
                ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId,
                SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId,
                GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken,
                PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration,
                AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId,
            });
        });
        _processor.SubscribeReusable<ZoneNormalCloseBegin2Packet, NetPeer>((packet, peer) =>
        {
            RecordDiagnostic($"close-begin session={packet.SessionId} placement={packet.PlacementId} retirement={packet.RetirementId}");
            AddLeftSession(packet.SessionId);
            var ready = new ZoneNormalCloseReady2Packet
            {
                ProtocolVersion = packet.ProtocolVersion, SessionId = packet.SessionId, UserId = packet.UserId,
                AuthSessionId = packet.AuthSessionId, SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch,
                ConsumerClaimId = packet.ConsumerClaimId, GatewayInstanceId = packet.GatewayInstanceId,
                RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken, PlacementId = packet.PlacementId,
                ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration,
                AdmissionAttemptId = packet.AdmissionAttemptId, AdmissionPurpose = packet.AdmissionPurpose,
                TransferId = packet.TransferId, RetirementId = packet.RetirementId,
            };
            // 実 Zone と同じく、新しい event を止め（seal）、未完了の event が無くなってから最終 sequence を返す。
            SealThenReady(packet.PlacementId, final =>
            {
                ready.FinalEventSequence = final;
                _closeReadyByPlacement[packet.PlacementId] = (packet.RetirementId, final);
                Send(peer, ready);
            });
        });
        _processor.SubscribeReusable<ZoneSourceRetire2Packet, NetPeer>((r, peer) =>
        {
            RecordDiagnostic($"source-retire session={r.SessionId} placement={r.PlacementId} reason={r.RetirementReason} final={r.FinalEventSequence}");
            // SourceRetire2 は、自分が返した Ready（同じ RetirementId と最終 sequence）に対してだけ応じる。
            var ledger = r.RetirementReason == "Switch" ? _drainReadyByPlacement : r.RetirementReason == "Close" ? _closeReadyByPlacement : null;
            if (ledger is null || !ledger.TryGetValue(r.PlacementId, out (string RetirementId, long FinalEventSequence) ready) ||
                ready.RetirementId != r.RetirementId || ready.FinalEventSequence != r.FinalEventSequence)
            {
                RecordDiagnostic($"source-retire rejected placement={r.PlacementId} reason={r.RetirementReason}");
                return;
            }
            string receiptId = _sourceRetireReceiptByRetirement.GetOrAdd(r.RetirementId, _ => Guid.NewGuid().ToString("D"));
            Send(peer, new ZoneSourceRetireReceipt2Packet
            {
                ProtocolVersion = r.ProtocolVersion, SessionId = r.SessionId, UserId = r.UserId, AuthSessionId = r.AuthSessionId,
                SessionEpoch = r.SessionEpoch, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId,
                GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken,
                PlacementId = r.PlacementId, ZoneId = r.ZoneId, ZoneName = r.ZoneName, ZoneGeneration = r.ZoneGeneration,
                AdmissionAttemptId = r.AdmissionAttemptId, AdmissionPurpose = r.AdmissionPurpose, TransferId = r.TransferId,
                RetirementId = r.RetirementId, RetirementReason = r.RetirementReason, FinalEventSequence = r.FinalEventSequence,
                ReceiptId = receiptId,
            });
        });
        _processor.SubscribeReusable<ZoneSourceRetireConfirm2Packet, NetPeer>((c, peer) =>
        {
            RecordDiagnostic($"source-retire-confirm session={c.SessionId} placement={c.PlacementId} reason={c.RetirementReason}");
            // Confirm2 は自分が発行した Receipt に対するものだけを受け付ける。
            if (!_sourceRetireReceiptByRetirement.TryGetValue(c.RetirementId, out string? issuedReceipt) || issuedReceipt != c.ReceiptId)
            {
                RecordDiagnostic($"source-retire-confirm rejected placement={c.PlacementId}");
                return;
            }
            if (c.RetirementReason == "Switch")
            {
                SendTransferRetirementApplied(c, peer);
                return;
            }
            if (c.RetirementReason != "Close")
                return;
            string appliedId = _normalAppliedByRetirement.GetOrAdd(c.RetirementId, _ => Guid.NewGuid().ToString("D"));
            Send(peer, new ZoneNormalRetirementApplied2Packet
            {
                ProtocolVersion = c.ProtocolVersion, SessionId = c.SessionId, UserId = c.UserId, AuthSessionId = c.AuthSessionId,
                SessionEpoch = c.SessionEpoch, ConsumerEpoch = c.ConsumerEpoch, ConsumerClaimId = c.ConsumerClaimId,
                GatewayInstanceId = c.GatewayInstanceId, RoutingOwnerFencingToken = c.RoutingOwnerFencingToken,
                PlacementId = c.PlacementId, ZoneId = c.ZoneId, ZoneName = c.ZoneName, ZoneGeneration = c.ZoneGeneration,
                AdmissionAttemptId = c.AdmissionAttemptId, AdmissionPurpose = c.AdmissionPurpose, TransferId = c.TransferId,
                RetirementId = c.RetirementId, RetirementReason = c.RetirementReason, FinalEventSequence = c.FinalEventSequence,
                SourceRetireReceiptId = c.ReceiptId, AppliedId = appliedId,
            });
        });
        _processor.SubscribeReusable<ZoneNormalRetirementAppliedReceipt2Packet, NetPeer>((packet, _) =>
            RecordDiagnostic($"normal-applied-receipt session={packet.SessionId} placement={packet.PlacementId}"));
        WireRemoteTransfer();
    }

    /// <summary>
    /// remote Gateway のゾーン転送に、実 Zone（GatewayConnector と各 Coordinator）と同じ順と前提で応答する。
    /// 転送先: SkillHandoff2 → HandoffAck2、Commit2 → 到着の durable event（ZoneVisited）→ Activated2。
    /// 転送元: DrainBegin2 → DrainReady2（最終 event sequence）、SourceRetire2（Switch）→ Receipt2、
    /// Confirm2 → TransferRetirementApplied2。Gateway からの転送パケットは共有鍵で検証し、合わなければ捨てる。
    /// </summary>
    private void WireRemoteTransfer()
    {
        _processor.SubscribeReusable<ZoneTransferSkillHandoff2Packet, NetPeer>((h, peer) =>
        {
            // 実 Zone（ZoneTransferSkillHandoffImportCoordinator.TryImport）と同じく、MAC を検証し、hash を計算し直し、
            // 準備済みの転送先（ClientJoin2 を受けた session と placement）に対してだけ ACK を返す。
            if (!ZoneTransferSkillHandoffPayload.TryDecodeBase64(h.PayloadBase64, out ZoneTransferSkillHandoffPayload? payload) || payload is null ||
                !ZoneTransferHandoffSecret.Verify(payload, h.Mac, TransferKey))
            {
                RecordDiagnostic("transfer-handoff rejected: undecodable or bad mac");
                return;
            }
            string hash = payload.PayloadHash();
            if (!string.Equals(hash, h.PayloadHash, StringComparison.Ordinal) ||
                !_joins2.TryGetValue(payload.Destination.SessionId, out ClientJoin2Packet? join) ||
                join.PlacementId != payload.Destination.PlacementId)
            {
                RecordDiagnostic($"transfer-handoff rejected: hash or destination mismatch transfer={payload.TransferId}");
                return;
            }
            RecordDiagnostic($"transfer-handoff transfer={payload.TransferId} handoff={payload.HandoffId}");
            Send(peer, new ZoneTransferSkillHandoffAck2Packet
            {
                HandoffId = payload.HandoffId,
                TransferId = payload.TransferId,
                PayloadBase64 = h.PayloadBase64,
                PayloadHash = hash,
                Acknowledgement = h.PayloadBase64 + "." + hash,
            });
        });
        _processor.SubscribeReusable<ZoneTransferDrainBegin2Packet, NetPeer>((begin, peer) =>
        {
            if (!ZoneTransferOrchestrationCanonical.Verify(begin, TransferKey))
            {
                RecordDiagnostic($"transfer-drain-begin rejected: bad mac transfer={begin.TransferId}");
                return;
            }
            RecordDiagnostic($"transfer-drain-begin transfer={begin.TransferId} source={begin.SourcePlacementId}");
            var stored = new ZoneTransferDrainBegin2Packet
            {
                RetirementId = begin.RetirementId, HandoffPayloadBase64 = begin.HandoffPayloadBase64, HandoffMac = begin.HandoffMac,
            };
            ZoneTransferOrchestrationCanonical.CopyIdentity(begin, stored);
            _drainBeginBySourcePlacement[begin.SourcePlacementId] = stored;
            SealThenReady(begin.SourcePlacementId, final =>
            {
                var ready = new ZoneTransferDrainReady2Packet { FinalEventSequence = final };
                ZoneTransferOrchestrationCanonical.CopyIdentity(stored, ready);
                ready.Mac = ZoneTransferOrchestrationCanonical.Sign(ready, TransferKey);
                _drainReadyByPlacement[stored.SourcePlacementId] = (stored.RetirementId, final);
                Send(peer, ready);
            });
        });
        _processor.SubscribeReusable<ZoneTransferCommit2Packet, NetPeer>((commit, peer) =>
        {
            if (!ZoneTransferOrchestrationCanonical.Verify(commit, TransferKey))
            {
                RecordDiagnostic($"transfer-commit rejected: bad mac transfer={commit.TransferId}");
                return;
            }
            RecordDiagnostic($"transfer-commit transfer={commit.TransferId} destination={commit.DestinationPlacementId}");
            if (!_commitStarted.TryAdd(commit.TransferId, true))
            {
                // Commit2 の再送: 到着の event は一度だけ送り、同じ Activated2 を返し直す（保留中なら返さない）。
                if (_autoConfirmTransfers && _activatedByTransfer.TryGetValue(commit.TransferId, out ZoneTransferActivated2Packet? replay))
                    Send(peer, replay);
                return;
            }
            var copy = new ZoneTransferCommit2Packet { FinalEventSequence = commit.FinalEventSequence, SwitchInputHash = commit.SwitchInputHash };
            ZoneTransferOrchestrationCanonical.CopyIdentity(commit, copy);
            // 到着の durable event は outbox lease の HTTP を伴うので、受信の pump を止めないよう別タスクで送る。
            _ = Task.Run(async () =>
            {
                // 実 Zone は到着の event を outbox に積めなかったら有効化しない。
                try
                {
                    if (!_joins2.TryGetValue(copy.DestinationSessionId, out ClientJoin2Packet? join) ||
                        join.PlacementId != copy.DestinationPlacementId)
                    {
                        RecordDiagnostic($"transfer-commit missing destination join transfer={copy.TransferId}");
                        return;
                    }
                    long sequence = Interlocked.Increment(ref _nextGuardianKillSequence);
                    await SendZoneEventAsync(join, peer, ZoneManagerHttpAddress, OutboxActiveSecret,
                        kind: 2, eventId: copy.TransferId, transferId: copy.TransferId, enemyId: string.Empty, sequence).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    RecordDiagnostic($"transfer-visit failed transfer={copy.TransferId} error={exception.GetType().Name}: {exception.Message}");
                    return;
                }
                var activated = new ZoneTransferActivated2Packet
                {
                    FinalEventSequence = copy.FinalEventSequence,
                    SwitchInputHash = copy.SwitchInputHash,
                    ActivationReceiptId = _activationReceiptByTransfer.GetOrAdd(copy.TransferId, _ => Guid.NewGuid().ToString("D")),
                };
                ZoneTransferOrchestrationCanonical.CopyIdentity(copy, activated);
                activated.Mac = ZoneTransferOrchestrationCanonical.Sign(activated, TransferKey);
                _activatedByTransfer[copy.TransferId] = activated;
                if (_autoConfirmTransfers)
                    Send(peer, activated);
                else
                    _heldActivations[copy.DestinationSessionId] = (peer, activated);
            });
        });
        _processor.SubscribeReusable<ZoneTransferRetirementAppliedReceipt2Packet, NetPeer>((packet, _) =>
            RecordDiagnostic($"transfer-applied-receipt transfer={packet.TransferId} valid={ZoneTransferOrchestrationCanonical.Verify(packet, TransferKey)}"));
    }

    /// <summary>
    /// placement の新しい event を止め、未完了の event（Terminal ACK 待ち）が無くなってから最終 sequence を渡す。
    /// 実 Zone の drain / close は、outbox を seal して未完了が無くなるまで Ready を返さない。
    /// </summary>
    private void SealThenReady(string placementId, Action<long> sendReady)
    {
        if (_readyResendByPlacement.TryGetValue(placementId, out Action? resend))
        {
            // Begin の再送: 同じ Ready をもう一度返す。
            resend();
            return;
        }
        lock (_sealGate)
        {
            if (!_sealedPlacements.TryAdd(placementId, true))
                return; // 先の Begin の drain 待ちが続いている。
        }
        _ = Task.Run(() =>
        {
            bool drained = WaitFor(() => !_outstandingEvents.Values.Contains(placementId, StringComparer.Ordinal),
                TestTimeouts.Scaled(TimeSpan.FromSeconds(30)));
            if (!drained)
            {
                RecordDiagnostic($"drain timed out placement={placementId}");
                return;
            }
            long final = _finalEventSequenceByPlacement.GetValueOrDefault(placementId);
            _readyResendByPlacement[placementId] = () => sendReady(final);
            sendReady(final);
        });
    }

    private void AddLeftSession(string sessionId)
    {
        lock (_leftGate)
        {
            if (!_leftSessionIds.Contains(sessionId))
                _leftSessionIds.Enqueue(sessionId);
        }
    }

    private void SendTransferRetirementApplied(ZoneSourceRetireConfirm2Packet confirm, NetPeer peer)
    {
        if (!_drainBeginBySourcePlacement.TryGetValue(confirm.PlacementId, out ZoneTransferDrainBegin2Packet? begin))
        {
            RecordDiagnostic($"transfer-retire-confirm without drain placement={confirm.PlacementId}");
            return;
        }
        AddLeftSession(confirm.SessionId);
        var applied = new ZoneTransferRetirementApplied2Packet
        {
            FinalEventSequence = confirm.FinalEventSequence,
            RetirementId = confirm.RetirementId,
            SourceRetireReceiptId = confirm.ReceiptId,
            AppliedId = _normalAppliedByRetirement.GetOrAdd(confirm.RetirementId, _ => Guid.NewGuid().ToString("D")),
        };
        ZoneTransferOrchestrationCanonical.CopyIdentity(begin, applied);
        applied.Mac = ZoneTransferOrchestrationCanonical.Sign(applied, TransferKey);
        Send(peer, applied);
    }

    private void Wire(EventBasedNetListener listener)
    {
        _processor.SubscribeReusable<GatewayHelloPacket, NetPeer>(OnGatewayHello);
        _processor.SubscribeReusable<ZoneRegisterAckPacket, NetPeer>(OnZoneRegisterAck);
        _processor.SubscribeReusable<ZoneAdminCommandPacket, NetPeer>((packet, peer) =>
        {
            var copy = new ZoneAdminCommandPacket
            {
                RequestId = packet.RequestId, AdminUserId = packet.AdminUserId, Operation = packet.Operation,
                TargetZoneName = packet.TargetZoneName, TargetZoneInstanceId = packet.TargetZoneInstanceId,
                TargetZoneBootLifecycleId = packet.TargetZoneBootLifecycleId, ExpectedRevision = packet.ExpectedRevision,
                PayloadJson = packet.PayloadJson, CommandNonce = packet.CommandNonce,
            };
            _adminCommandPeers[copy.CommandNonce] = peer;
            _adminCommands.Enqueue(copy);
        });
        _processor.SubscribeReusable<GuardianKillAckPacket, NetPeer>((packet, _) =>
            _guardianKillAcks.Enqueue(new GuardianKillAckPacket
            {
                ZoneInstanceId = packet.ZoneInstanceId,
                GuardianProducerId = packet.GuardianProducerId,
                GuardianKillSequence = packet.GuardianKillSequence,
            }));
        _processor.SubscribeReusable<ClientJoinPacket, NetPeer>((packet, peer) =>
        {
            RecordDiagnostic($"join session={packet.SessionId} peer={peer.Id} transfer={packet.TransferSequence}");
            _gatewayPeerBySession[packet.SessionId] = peer;
            _userBySession[packet.SessionId] = packet.UserId;
            _transferGenerationBySession[packet.SessionId] = packet.TransferSequence;
            int entityId = _playerEntityIdsBySession.GetOrAdd(packet.SessionId,
                _ => Interlocked.Increment(ref _nextPlayerEntityId));
            Send(peer, new PlayerEntityBindingPacket
            {
                SessionId = packet.SessionId,
                UserId = packet.UserId,
                EntityId = entityId,
            });
            _joins.Enqueue(new JoinNotice(
                packet.SessionId,
                packet.IsZoneTransfer,
                packet.IsPrewarm,
                packet.TransferSequence,
                packet.SpawnX,
                packet.SpawnY,
                packet.SpawnZ,
                packet.VelocityX,
                packet.VelocityY,
                packet.VelocityZ));

            // 本物のゾーンと同じく、受け入れ準備ができたことを返す。
            // これが無いとゾーン間移動が完了せず、Gateway 側でタイムアウトする。
            if (_autoConfirmTransfers && !packet.IsPrewarm)
            {
                Send(peer, new TransferReadyPacket
                {
                    SessionId = packet.SessionId,
                    TransferSequence = packet.TransferSequence,
                    MovementSnapshotFence = _movementSnapshotSequences.GetValueOrDefault(packet.SessionId),
                });
            }
        });
        _processor.SubscribeReusable<ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            Console.WriteLine($"[FakeZone:{ZoneName}] received ClientJoin2Packet: session={packet.SessionId}, zone={packet.ZoneName}");
            RecordDiagnostic($"join2 session={packet.SessionId} peer={peer.Id} transferId={packet.TransferId}");
            _gatewayPeerBySession[packet.SessionId] = peer;
            _userBySession[packet.SessionId] = packet.UserId;
            // 冒険 permit 照合用に、TransferGeneration を 0（初回）またはパケットから保持する
            _transferGenerationBySession[packet.SessionId] = string.IsNullOrEmpty(packet.TransferId) ? 0 : 1;
            int entityId = _playerEntityIdsBySession.GetOrAdd(packet.SessionId,
                _ => Interlocked.Increment(ref _nextPlayerEntityId));
            Send(peer, new PlayerEntityBindingPacket
            {
                SessionId = packet.SessionId,
                UserId = packet.UserId,
                EntityId = entityId,
            });
            _joins.Enqueue(new JoinNotice(
                packet.SessionId,
                IsZoneTransfer: !string.IsNullOrEmpty(packet.TransferId),
                IsPrewarm: false,
                TransferSequence: 0,
                SpawnX: packet.SpawnX, SpawnY: packet.SpawnY, SpawnZ: packet.SpawnZ,
                VelocityX: packet.VelocityX, VelocityY: packet.VelocityY, VelocityZ: packet.VelocityZ));

            _joins2[packet.SessionId] = CopyPacket(packet);
            Send(peer, new ZoneInitialAdmissionResult2Packet
            {
                Outcome = "Ready",
                SessionId = packet.SessionId,
                UserId = packet.UserId,
                AuthSessionId = packet.AuthSessionId,
                SessionEpoch = packet.SessionEpoch,
                ConsumerEpoch = packet.ConsumerEpoch,
                ConsumerClaimId = packet.ConsumerClaimId,
                GatewayInstanceId = packet.GatewayInstanceId,
                RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken,
                PlacementId = packet.PlacementId,
                ZoneId = packet.ZoneId,
                ZoneName = packet.ZoneName,
                ZoneGeneration = packet.ZoneGeneration,
                AdmissionAttemptId = packet.AdmissionAttemptId,
                AdmissionPurpose = packet.AdmissionPurpose,
                TransferId = packet.TransferId,
            });
        });
        _boundedEventProcessor.SubscribeReusable<ZoneProgressEventTerminal2Packet, NetPeer>((packet, sourcePeer) =>
        {
            _outstandingEvents.TryRemove(packet.EventId, out string? _);
            _terminals.Enqueue(CopyPacket(packet));
        });
        WireRemoteNormalClose();
        _processor.SubscribeReusable<ClientLeavePacket, NetPeer>((packet, peer) =>
        {
            RecordDiagnostic($"leave session={packet.SessionId} peer={peer.Id} owner={(_gatewayPeerBySession.TryGetValue(packet.SessionId, out NetPeer? ownerPeer) ? ownerPeer.Id : -1)}");
            if (_gatewayPeerBySession.TryGetValue(packet.SessionId, out NetPeer? knownPeer) && knownPeer == peer)
                _gatewayPeerBySession.TryRemove(packet.SessionId, out _);
            _userBySession.TryRemove(packet.SessionId, out _);
            _transferGenerationBySession.TryRemove(packet.SessionId, out _);
            _leftSessionIds.Enqueue(packet.SessionId);
        });
        _processor.SubscribeReusable<ExecuteSkillPacket, NetPeer>((packet, peer) =>
        {
            _executedSkills.Enqueue(new SkillExecutionNotice(packet.SessionId, packet.SkillId, packet.ExecutionId));
            if (_autoRespondToSkillExecutions)
            {
                Send(peer, new ExecuteSkillResultPacket
                {
                    SessionId = packet.SessionId,
                    SkillId = packet.SkillId,
                    ExecutionId = packet.ExecutionId,
                    Success = true,
                });
            }
        });
        _processor.SubscribeReusable<AdventureZoneInteractionRequestPacket, NetPeer>((packet, peer) =>
        {
            bool owned = _gatewayPeerBySession.TryGetValue(packet.SessionId, out NetPeer? owner) && owner == peer &&
                         _userBySession.TryGetValue(packet.SessionId, out string? userId) && userId == packet.UserId;
            string resultCode = ValidateAdventureInteraction(packet, owned);
            RecordDiagnostic($"interaction session={packet.SessionId} node={packet.NodeId} kind={packet.InteractionKind} execution={packet.InteractionExecutionId} peer={peer.Id} owned={owned} result={resultCode}");
            Send(peer, new AdventureZoneInteractionResultPacket
            {
                NodeId = packet.NodeId, InteractionKind = packet.InteractionKind,
                InteractionExecutionId = packet.InteractionExecutionId, AdventureOperationPermit = packet.AdventureOperationPermit,
                OperationSequence = packet.OperationSequence, SessionId = packet.SessionId,
                ZoneInstanceId = packet.ZoneInstanceId, TransferGeneration = packet.TransferGeneration,
                UserId = owned ? packet.UserId : string.Empty,
                Verified = string.Equals(resultCode, "Verified", StringComparison.Ordinal),
                ResultCode = resultCode,
            });
        });
        _processor.SubscribeReusable<EntityGhostUpdatePacket, NetPeer>((packet, _) =>
            _ghostUpdates.Enqueue(Copy(packet)));
        _processor.SubscribeReusable<NpcTransferPacket, NetPeer>((packet, _) =>
            _npcTransfers.Enqueue(Copy(packet)));
        _processor.SubscribeReusable<EntityGhostRemovePacket, NetPeer>((packet, _) =>
            _ghostRemoves.Enqueue(new EntityGhostRemovePacket
            {
                SourceZoneId = packet.SourceZoneId,
                SourceZoneManagerId = packet.SourceZoneManagerId,
                SourceZoneGeneration = packet.SourceZoneGeneration,
                StreamGeneration = packet.StreamGeneration,
                StreamSequence = packet.StreamSequence,
                EntityId = packet.EntityId,
            }));

        listener.ConnectionRequestEvent += request => request.AcceptIfKey(_connectionKey);
        listener.PeerConnectedEvent += peer =>
        {
            _everConnected = true;
            _gatewayPeers.TryAdd(peer, 0);
        };
        listener.PeerDisconnectedEvent += (peer, disconnectInfo) =>
        {
            RecordDiagnostic($"gateway peer disconnected peer={peer.Id} reason={disconnectInfo.Reason}");
            _gatewayPeers.TryRemove(peer, out _);
            _authenticatedGatewayPeers.Remove(peer);
            foreach ((string sessionId, NetPeer mappedPeer) in _gatewayPeerBySession)
            {
                if (mappedPeer == peer)
                    _gatewayPeerBySession.TryRemove(sessionId, out _);
            }
        };
        listener.NetworkReceiveEvent += (fromPeer, reader, channel, _) =>
        {
            try
            {
                if (channel == 3)
                    _boundedEventProcessor.ReadAllPackets(reader, fromPeer);
                else if (channel == 0 && _observedGameplay is { } observed)
                    observed.Enqueue(reader.GetRemainingBytes());
                else if (channel == ControlChannel)
                    _processor.ReadAllPackets(reader, fromPeer);
            }
            catch (Exception)
            {
                // 未知のパケットは無視する。ここで落とすとテストの原因が分かりにくくなる。
            }
            finally
            {
                reader.Recycle();
            }
        };
    }

    private void OnGatewayHello(GatewayHelloPacket packet, NetPeer peer)
    {
        Console.WriteLine($"[FakeZone:{ZoneName}] received GatewayHelloPacket from {peer.Address}:{peer.Port}");
        // 本物のゾーンと同じく、Gateway が名乗ったシークレットを照合してから登録を返す。
        if (!string.Equals(packet.ServerSecret, _serverSecret, StringComparison.Ordinal))
            return;

        // MTU 交渉が終わる前は ActivateChannelThree が false を返す。登録は進め、実使用前にも再試行する。
        if (_isRemoteMode && _boundedEventPolicy != null)
            TryActivateChannelThree(peer);

        if (_zoneRegistrationVersion == 4)
        {
            Send(peer, new ZoneRegister4Packet
            {
                ProtocolVersion = 4,
                ServerSecret = _serverSecret,
                ZoneName = ZoneName,
                ZoneId = ZoneIntId,
                ZoneManagerId = ZoneManagerId,
                ZoneGeneration = Math.Max(1, ZoneManagerGeneration),
                BootLifecycleId = BootLifecycleId,
                IsAdventureMode = _isAdventureMode,
                CoordinateProtocolVersion = ZoneCoordinateFrame.CurrentProtocolVersion,
                OriginX = _originX,
                OriginY = _originY,
                OriginZ = _originZ,
            });
        }
        else if (_zoneRegistrationVersion == 3)
        {
            Send(peer, new ZoneRegister3Packet
            {
                ProtocolVersion = _zoneRegister3ProtocolVersion,
                ServerSecret = _serverSecret,
                ZoneName = ZoneName,
                ZoneId = ZoneIntId,
                ZoneManagerId = ZoneManagerId,
                ZoneGeneration = Math.Max(1, ZoneManagerGeneration),
                BootLifecycleId = _zoneRegister3BootLifecycleIdOverride ?? BootLifecycleId,
                IsAdventureMode = _isAdventureMode,
            });
        }
        else if (_zoneRegistrationVersion == 2)
        {
            Send(peer, new ZoneRegister2Packet
            {
                ProtocolVersion = 2,
                ServerSecret = _serverSecret,
                ZoneName = ZoneName,
                ZoneId = ZoneIntId,
                ZoneManagerId = ZoneManagerId,
                ZoneGeneration = Math.Max(1, ZoneManagerGeneration),
            });
        }
        else
        {
            Send(peer, new ZoneRegisterPacket
            {
                ZoneId = ZoneIntId,
                ZoneManagerId = ZoneManagerId,
                ZoneName = ZoneName,
                ServerSecret = _serverSecret,
                BootLifecycleId = BootLifecycleId,
                IsAdventureMode = _isAdventureMode,
            });
        }
        _authenticatedGatewayPeers.Add(peer);
    }

    private void OnZoneRegisterAck(ZoneRegisterAckPacket packet, NetPeer peer)
    {
        if (packet.Accepted)
            _registerAcknowledged = true;
    }

    /// <summary>
    /// FakeZone でも production と同じく、session 所有者・transfer record・runtime Zone・固定 Node
    /// の組み合わせを照合する。物理座標は Unity Zone 固有のためここでは代替しないが、Gateway が
    /// Zone の <see cref="AdventureZoneInteractionResultPacket"/> を終端扱いにする E2E を実接続で固定する。
    /// </summary>
    private string ValidateAdventureInteraction(AdventureZoneInteractionRequestPacket packet, bool ownsSession)
    {
        if (!ownsSession)
            return "SessionMismatch";
        if (!_transferGenerationBySession.TryGetValue(packet.SessionId, out int transferGeneration) ||
            transferGeneration != packet.TransferGeneration)
            return "StaleTransfer";
        if (!string.Equals(packet.ZoneInstanceId, ZoneManagerId, StringComparison.Ordinal))
            return "ZoneMismatch";

        return ZoneName switch
        {
            "AdventureTrail" => packet.NodeId switch
            {
                "trail_village_requester" when packet.InteractionKind == 1 => "Verified",
                "trail_village_crafting_station" when packet.InteractionKind == 2 => "Verified",
                "trail_grassland_iron_ore_01" when packet.InteractionKind == 3 => "Verified",
                "trail_grassland_fiber_01" when packet.InteractionKind == 3 => "Verified",
                _ => "InvalidNode",
            },
            "AdventureTrailVillage" when
                (packet.NodeId == "trail_village_requester" && packet.InteractionKind == 1) ||
                (packet.NodeId == "trail_village_crafting_station" && packet.InteractionKind == 2)
                => "Verified",
            "AdventureTrailGrassland" when
                (packet.NodeId == "trail_grassland_iron_ore_01" && packet.InteractionKind == 3) ||
                (packet.NodeId == "trail_grassland_fiber_01" && packet.InteractionKind == 3)
                => "Verified",
            _ => "InvalidNode",
        };
    }

    private readonly HashSet<NetPeer> _channelThreeActivePeers = new();

    private bool TryActivateChannelThree(NetPeer peer)
    {
        // _net.PollEvents() は PumpAsync 専用スレッドで継続的に回っており、MTU 交渉パケットの処理や
        // peer/channel の内部状態更新はそのスレッド上で起きる。ここ（呼び出し元は概ね async のテスト
        // 進行スレッド）から _net.ActivateChannelThree/peer.Send を _writerGate なしで呼ぶと、
        // PollEvents 側の内部状態更新と競合し得る。実際 CI では「Channel-3 must be activated before
        // creating its ReliableOrdered channel」（内部状態が noticed 前に Send された）や
        // 「Channel 3 could not be activated (mtu=1024)」（MTU 更新の可視性が間に合わない）が
        // 発生していた。Send 呼び出し側は既に _writerGate を取っているため、PollEvents 側も含めて
        // 同じロックで統一し、_net/peer への操作が常に排他になるようにする。
        lock (_writerGate)
        {
            if (_channelThreeActivePeers.Contains(peer)) return true;
            if (peer.Mtu != BoundedEventChannelCapacity.FixedMtu || !_boundedEventPolicy!.Prepare(peer)) return false;
            if (!_net.ActivateChannelThree(peer)) return false;
            _boundedEventPolicy.PublishPreparedCurrent(peer);
            _channelThreeActivePeers.Add(peer);
            return true;
        }
    }

    /// <summary>Channel 3 へ送る直前に活性化を保証する。MTU 交渉待ちなら最大 <paramref name="timeout"/> 再試行する。</summary>
    private void EnsureChannelThree(NetPeer peer, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!TryActivateChannelThree(peer))
        {
            if (DateTime.UtcNow >= deadline)
                throw new InvalidOperationException($"Channel 3 could not be activated for {peer.Address}:{peer.Port} (mtu={peer.Mtu}).");
            Thread.Sleep(20);
        }
    }

    private NetPeer GatewayPeerFor(string sessionId)
    {
        if (_gatewayPeerBySession.TryGetValue(sessionId, out NetPeer? peer) && peer.ConnectionState == ConnectionState.Connected)
            return peer;

        throw new InvalidOperationException($"session={sessionId} の Gateway 接続がありません。");
    }

    private void RegisterWithZoneManager(string zoneManagerAddress, int? runtimeZoneId)
    {
        using GrpcChannel channel = GrpcChannel.ForAddress(zoneManagerAddress, new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
            HttpVersion = System.Net.HttpVersion.Version11,
            HttpVersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionExact,
        });

        var client = new ZoneAndZoneManager.ZoneAndZoneManagerClient(channel);
        var request = new RegisterRequest { ZoneName = ZoneName, Port = Port };
        if (runtimeZoneId.HasValue)
            request.RuntimeZoneId = runtimeZoneId.Value;
        RegisterReply reply = client.Register(request);
        // 同じ runtime id の前の登録（停止した偽ゾーンなど）は、Redis registry の有効期限（15 秒）が
        // 切れるまで残る。本物の Zone も heartbeat で登録を繰り返して復帰するので、期限切れまで（余裕 2 秒）
        // だけ再試行する。応答に拒否理由が無いので、それ以上は待たずに失敗させ、本当の重複を隠さない。
        DateTime retryDeadline = DateTime.UtcNow + TestTimeouts.Scaled(TimeSpan.FromSeconds(17));
        int retries = 0;
        while (!reply.Success && runtimeZoneId.HasValue && DateTime.UtcNow < retryDeadline)
        {
            Thread.Sleep(500);
            retries++;
            reply = client.Register(request);
        }
        if (retries > 0)
            Console.WriteLine($"[FakeZone:{ZoneName}] ZoneManager registration retried {retries} times (runtime={runtimeZoneId}) success={reply.Success}");
        if (!reply.Success)
            throw new InvalidOperationException("ZoneManager へのゾーン登録に失敗しました。");

        ZoneManagerId = reply.ZoneId;
        ZoneManagerGeneration = reply.ZoneGeneration;
        _statusHeartbeat ??= Task.Run(() => SendStatusHeartbeatsAsync(zoneManagerAddress));
    }

    private async Task SendStatusHeartbeatsAsync(string zoneManagerAddress)
    {
        while (!_pumpCancellation.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _pumpCancellation.Token);
                using GrpcChannel channel = GrpcChannel.ForAddress(zoneManagerAddress, new GrpcChannelOptions
                {
                    HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
                    HttpVersion = System.Net.HttpVersion.Version11,
                    HttpVersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionExact,
                });
                var client = new ZoneAndZoneManager.ZoneAndZoneManagerClient(channel);
                var headers = new Metadata { { "zone-id", ZoneManagerId } };
                await client.UpdateStatusAsync(new UpdateStatusRequest
                {
                    PlayerCount = 0,
                    ZoneGeneration = ZoneManagerGeneration
                }, headers,
                    deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: _pumpCancellation.Token);
            }
            catch (OperationCanceledException) when (_pumpCancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // ZoneManager再起動やRedis停止中は次周期で再試行する。
            }
        }
    }

    // SubscribeReusable は同じ packet インスタンスを次の受信で上書きする。保持する packet は必ず複製する。
    private static T CopyPacket<T>(T packet) where T : class
        => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(packet))!;

    private volatile ConcurrentQueue<byte[]>? _observedGameplay;
    public ConcurrentQueue<byte[]> ObserveGameplay() => _observedGameplay = new();

    public void SendEntityBinding(string sessionId, int entityId)
    {
        var join = _joins2[sessionId];
        Send(GatewayPeerFor(sessionId), new PlayerEntityBinding2Packet
        {
            SessionId = join.SessionId, UserId = join.UserId, AuthSessionId = join.AuthSessionId,
            SessionEpoch = join.SessionEpoch, ConsumerEpoch = join.ConsumerEpoch, ConsumerClaimId = join.ConsumerClaimId,
            GatewayInstanceId = join.GatewayInstanceId, RoutingOwnerFencingToken = join.RoutingOwnerFencingToken,
            PlacementId = join.PlacementId, ZoneId = join.ZoneId, ZoneName = join.ZoneName, ZoneGeneration = join.ZoneGeneration,
            AdmissionAttemptId = join.AdmissionAttemptId, AdmissionPurpose = join.AdmissionPurpose, TransferId = join.TransferId,
            EntityId = entityId,
        });
    }

    private void Send<T>(NetPeer peer, T packet) where T : class, new()
    {
        lock (_writerGate)
        {
            _writer.Reset();
            _processor.Write(_writer, packet);
            peer.Send(_writer, ControlChannel, DeliveryMethod.ReliableOrdered);
        }
    }


    private void SendMovementSnapshot(NetPeer peer, TargetedMovementSnapshotPacket packet)
    {
        lock (_writerGate)
        {
            _writer.Reset();
            _processor.Write(_writer, packet);
            peer.Send(_writer, MovementSnapshotChannel, DeliveryMethod.Sequenced);
        }
    }

    private static NpcTransferPacket Copy(NpcTransferPacket packet) => new()
    {
        TargetZoneName = packet.TargetZoneName,
        EntityType = packet.EntityType,
        SpawnX = packet.SpawnX,
        SpawnY = packet.SpawnY,
        SpawnZ = packet.SpawnZ,
        VelocityX = packet.VelocityX,
        VelocityY = packet.VelocityY,
        VelocityZ = packet.VelocityZ,
        RemainingLifetimeSec = packet.RemainingLifetimeSec,
        CurrentHealth = packet.CurrentHealth,
        ProjectileDamage = packet.ProjectileDamage,
        ProjectileFaction = packet.ProjectileFaction,
    };

    private static EntityGhostUpdatePacket Copy(EntityGhostUpdatePacket packet) => new()
    {
        CoordinateProtocolVersion = packet.CoordinateProtocolVersion,
        OriginX = packet.OriginX,
        OriginY = packet.OriginY,
        OriginZ = packet.OriginZ,
        SourceZoneId = packet.SourceZoneId,
        SourceZoneManagerId = packet.SourceZoneManagerId,
        SourceZoneGeneration = packet.SourceZoneGeneration,
        StreamGeneration = packet.StreamGeneration,
        StreamSequence = packet.StreamSequence,
        EntityId = packet.EntityId,
        SnapshotSequence = packet.SnapshotSequence,
        SessionId = packet.SessionId,
        EntityType = packet.EntityType,
        X = packet.X,
        Y = packet.Y,
        Z = packet.Z,
        VelocityX = packet.VelocityX,
        VelocityY = packet.VelocityY,
        VelocityZ = packet.VelocityZ,
    };

    private async Task PumpAsync()
    {
        while (!_pumpCancellation.IsCancellationRequested)
        {
            // Send/ActivateChannelThree 側と同じ _writerGate で排他する（上の TryActivateChannelThree 参照）。
            lock (_writerGate) _net.PollEvents();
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

    private static bool WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;

            Thread.Sleep(25);
        }

        return condition();
    }
}
