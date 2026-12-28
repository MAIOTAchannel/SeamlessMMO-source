using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Entity;
using NetworkPackets.Movement;
using NetworkPackets.Zone;
using Seamless.Networking;
using System;
using UnityEngine;

/// <summary>
/// デモ用の「偽 Player」。本物の Client と同じく Gateway へ接続してセッションを取得し、
/// 左右(ワールド X 軸)の移動入力を自動送信するだけの、ヘッドレスなボットクライアントです。
/// サーバーから見ると本物のプレイヤーと区別がつかないため、ゾーン境界を越えると
/// 実際のサーバー遷移(プレウォーム→ハンドオフ)が通常どおり発生します。
///
/// 1 インスタンス = 1 UDP 接続 = 1 セッション。大量に出す場合は <see cref="BotSwarmSpawner"/> で束ねます。
/// GameObject やレンダラーは一切生成せず、入力送信に必要な所有 entityId だけを追跡します。
/// </summary>
public class BotClient : NetworkManagerBase
{
    [Header("Connection")]
    [SerializeField] private string gatewayHost = "192.168.0.71"; // k3s Node IP default for LAN testing
    [SerializeField] private int gatewayPort = 9050;
    [SerializeField] private string connectionKey = NetworkEndpointConfig.DevConnectionKey;
    [SerializeField] private string userId = "Bot";
    [SerializeField] private int initialZoneId = 1;

    [Header("Patrol (world X ping-pong)")]
    [Tooltip("この X 以下まで来たら +X へ反転。")]
    [SerializeField] private float patrolMinX = -8f;
    [Tooltip("この X 以上まで来たら -X へ反転。境界(遷移発生 X)を必ず挟む範囲にしてください。")]
    [SerializeField] private float patrolMaxX = 8f;
    [Tooltip("位置がほとんど進まない状態がこの秒数続いたら強制反転(壁・遷移ギャップ対策)。0 で無効。")]
    [SerializeField] private float stuckFlipSeconds = 4f;

    // クライアント側と同様に、入力送信をサーバーtick(30Hz)へ間引く。
    // ボットは常に何らかの入力を送り続けるため、変化検出は行わず固定間隔の送信で十分。
    private const float MoveInputSendIntervalSec = 1f / 30f;
    private const float ServerInputTimeoutSec = 0.2f;

    private NetPeer serverPeer;
    private int localEntityId = -1;
    private float moveDir = 1f;
    private float lastInputSendTime = float.NegativeInfinity;
    private float _maxObservedInputSendGapSec;
    private int _inputTimeoutRiskCount;

    private bool hasPosition;
    private float lastKnownX;
    private float lastProgressX;
    private float lastProgressTime;

    private float spreadDirZ;
    private float spreadDuration;
    private float spreadEndTime;
    private bool spreadDone;
    private bool diagnosticsEnabled;
    private bool verboseLogging;
    private string _bindingNonce = string.Empty;
    private bool _dispatchingZoneFrame;

    /// <summary>移動入力を送信できる接続済み状態かを返します。</summary>
    public bool IsReadyForMoveInput => serverPeer != null && localEntityId >= 0;

    /// <summary>前回取得以降の移動入力送信間隔に関する診断値を返してリセットします。</summary>
    public void ConsumeMoveInputDiagnostics(out float maxSendGapSec, out int timeoutRiskCount)
    {
        maxSendGapSec = _maxObservedInputSendGapSec;
        timeoutRiskCount = _inputTimeoutRiskCount;
        _maxObservedInputSendGapSec = 0f;
        _inputTimeoutRiskCount = 0;
    }

    /// <summary>スポナーから Awake 前に呼び出して各ボットを個別設定します。</summary>
    public void Configure(string host, int port, string key, string user, int zoneId, float minX, float maxX, float spreadZ, float spreadSec, bool enableDiagnostics, bool enableVerboseLogging)
    {
        gatewayHost = host;
        gatewayPort = port;
        connectionKey = key;
        userId = user;
        initialZoneId = zoneId;
        patrolMinX = minX;
        patrolMaxX = maxX;
        spreadDirZ = spreadZ;
        spreadDuration = spreadSec;
        diagnosticsEnabled = enableDiagnostics;
        verboseLogging = enableVerboseLogging;
    }

    /// <summary>
    /// 基底のネットワーク初期化後に Gateway 用の 2 チャンネル接続を開始します。
    /// </summary>
    protected override void Awake()
    {
        base.Awake();
        netManager.ChannelsCount = ChannelCount;
        netManager.StartInManualMode(0);

        // BotSwarmSpawner から接続先を注入されていない単体起動でも環境を切り替えられるようにする。
        NetworkEndpointConfig.GatewayEndpoint gateway =
            NetworkEndpointConfig.ResolveGatewayEndpoint(gatewayHost, gatewayPort);
        gatewayHost = gateway.Host;
        gatewayPort = gateway.Port;
        connectionKey = NetworkEndpointConfig.ResolveConnectionKey(connectionKey);
        netManager.Connect(gatewayHost, gatewayPort, connectionKey);
    }

    /// <summary>
    /// セッション応答と所有エンティティの追跡に必要なパケットを購読し、接続確立時にセッションを要求します。
    /// </summary>
    protected override void RegisterEvents()
    {
        processor.SubscribeReusable<SessionAcceptedPacket>(OnSessionAccepted);
        processor.SubscribeReusable<SessionRejectedPacket>(OnSessionRejected);
        processor.SubscribeReusable<SpawnEntityPacket>(OnSpawnEntity);
        processor.SubscribeReusable<DespawnEntityPacket>(_ => { });
        processor.SubscribeReusable<MoveUpdatePacket>(OnMoveUpdate);
        processor.SubscribeReusable<ZoneTransferredPacket, NetPeer>(OnZoneTransferred);
        processor.SubscribeReusable<ZoneFramePayloadPacket, NetPeer>(OnZoneFramePayload);

        listener.PeerConnectedEvent += peer =>
        {
            serverPeer = peer;
            SendControlPacket(serverPeer, new SessionHelloPacket
            {
                UserId = userId,
                AuthToken = "dev-token",
                InitialZoneId = initialZoneId,
            });
        };

        listener.PeerDisconnectedEvent += (peer, _) =>
        {
            if (serverPeer == peer)
            {
                serverPeer = null;
                localEntityId = -1;
                _bindingNonce = string.Empty;
            }
        };
    }

    /// <summary>
    /// セッション受理を確認します(状態保持は不要のためログのみ)。
    /// </summary>
    private void OnSessionAccepted(SessionAcceptedPacket packet)
    {
        if (verboseLogging)
            Debug.Log($"[BotClient] {userId} session accepted: zone={packet.ZoneId}");
    }

    /// <summary>
    /// セッション拒否理由を記録します。
    /// </summary>
    private void OnSessionRejected(SessionRejectedPacket packet)
    {
        Debug.LogWarning($"[BotClient] {userId} rejected: {packet.Reason}");
    }

    /// <summary>
    /// 自分が所有するエンティティの生成通知から最新 entityId と開始位置を取り込みます。
    /// ゾーン遷移後は新しい entityId で再通知されるため、常に上書き追従します。
    /// </summary>
    private void OnSpawnEntity(SpawnEntityPacket packet)
    {
        if (!_dispatchingZoneFrame)
            return;
        if (!packet.IsOwner)
            return;

        if (verboseLogging && localEntityId >= 0 && localEntityId != packet.EntityId)
            Debug.Log($"[BotClient] {userId} entityId changed: {localEntityId} → {packet.EntityId}");

        localEntityId = packet.EntityId;
        lastKnownX = packet.X;
        lastProgressX = packet.X;
        lastProgressTime = Time.time;
        hasPosition = true;

        if (!spreadDone && spreadDuration > 0f)
        {
            spreadEndTime = Time.time + spreadDuration;
            spreadDone = true;
        }
    }

    /// <summary>
    /// 所有エンティティのサーバー位置を取り込み、反転判定に使う現在 X を更新します。
    /// </summary>
    private void OnMoveUpdate(MoveUpdatePacket packet)
    {
        if (!_dispatchingZoneFrame)
            return;
        if (packet.EntityId != localEntityId)
            return;

        lastKnownX = packet.PositionX;
        hasPosition = true;
    }

    /// <summary>
    /// Gateway が確定した binding を受理して nonce を保存し、座標を保持しないボットでも先に ACK する。
    /// gameplay は ACK 後の envelope からだけ受けるため、旧 zone の裸パケットを混在させない。
    /// </summary>
    private void OnZoneTransferred(ZoneTransferredPacket packet, NetPeer peer)
    {
        if (_dispatchingZoneFrame || peer != serverPeer || packet == null ||
            string.IsNullOrWhiteSpace(packet.BootLifecycleId) || string.IsNullOrWhiteSpace(packet.BindingNonce) ||
            !ZoneCoordinateFrame.TryCreate(packet.CoordinateProtocolVersion, packet.OriginX, packet.OriginY, packet.OriginZ, out _))
            return;

        _bindingNonce = packet.BindingNonce;
        SendControlPacket(peer, new ZoneBindingAcknowledgedPacket
        {
            ZoneId = packet.ZoneId,
            BootLifecycleId = packet.BootLifecycleId,
            BindingNonce = packet.BindingNonce,
        });
    }

    /// <summary>
    /// 現在の binding nonce と一致する zone payload だけを既存 processor へ戻す。
    /// envelope の入れ子と容量超過は、retire 済み frame の再送として破棄する。
    /// </summary>
    private void OnZoneFramePayload(ZoneFramePayloadPacket packet, NetPeer peer)
    {
        if (_dispatchingZoneFrame || peer != serverPeer || packet == null || packet.Payload == null ||
            packet.Payload.Length is 0 or > 1024 * 1024 ||
            !HasCurrentBindingNonce(packet.BindingNonce))
            return;

        _dispatchingZoneFrame = true;
        try
        {
            processor.ReadAllPackets(new NetDataReader(packet.Payload), peer);
        }
        finally
        {
            _dispatchingZoneFrame = false;
        }
    }

    private bool HasCurrentBindingNonce(string bindingNonce) =>
        !string.IsNullOrWhiteSpace(_bindingNonce) &&
        string.Equals(_bindingNonce, bindingNonce, StringComparison.Ordinal);

    /// <summary>
    /// ネットワークイベントを処理し、巡回範囲に応じて方向を決めて移動入力を送信します。
    /// </summary>
    protected override void Update()
    {
        base.Update(); // PollEvents
        netManager.ManualUpdate(Time.unscaledDeltaTime * 1000f);

        if (serverPeer == null || localEntityId < 0)
            return;

        bool spreading = spreadEndTime > 0f && Time.time < spreadEndTime && spreadDone;

        if (!spreading)
            UpdateDirection();

        float now = Time.unscaledTime;
        if (now - lastInputSendTime < MoveInputSendIntervalSec)
            return;
        if (diagnosticsEnabled && !float.IsNegativeInfinity(lastInputSendTime))
        {
            float sendGapSec = now - lastInputSendTime;
            _maxObservedInputSendGapSec = Mathf.Max(_maxObservedInputSendGapSec, sendGapSec);
            if (sendGapSec >= ServerInputTimeoutSec)
                _inputTimeoutRiskCount++;
        }

        lastInputSendTime = now;

        SendObject(serverPeer, new MoveInputPacket
        {
            EntityId = localEntityId,
            InputX = spreading ? 0f : moveDir,
            InputY = spreading ? spreadDirZ : 0f,
            IsJumping = false,
        }, DeliveryMethod.Unreliable);
    }

    /// <summary>
    /// 巡回範囲の端で反転し、位置が進まない場合は強制反転して詰まりを回避します。
    /// </summary>
    private void UpdateDirection()
    {
        if (!hasPosition)
            return;

        if (lastKnownX >= patrolMaxX && moveDir > 0f)
        {
            FlipDirection();
        }
        else if (lastKnownX <= patrolMinX && moveDir < 0f)
        {
            FlipDirection();
        }

        // 壁や遷移ギャップで位置がほぼ動かない状態が続いたら強制反転する。
        if (Mathf.Abs(lastKnownX - lastProgressX) > 0.25f)
        {
            lastProgressX = lastKnownX;
            lastProgressTime = Time.time;
        }
        else if (stuckFlipSeconds > 0f && Time.time - lastProgressTime > stuckFlipSeconds)
        {
            FlipDirection();
        }
    }

    /// <summary>
    /// 進行方向を反転し、強制反転タイマーを初期化します。
    /// </summary>
    private void FlipDirection()
    {
        moveDir = -moveDir;
        lastProgressX = lastKnownX;
        lastProgressTime = Time.time;
    }
}
