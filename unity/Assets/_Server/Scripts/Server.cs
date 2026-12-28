// Server.cs
using LiteNetLib;
using LiteNetLib.Utils;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Windows;

public class Server : NetworkManagerBase
{
    [SerializeField] private int listenPort = 10000;
    [Tooltip("LiteNetLib の接続キー。-connectionKey / GATEWAY_CONNECTION_KEY で上書きでき、" +
        "実運用では必ず上書きする")]
    [SerializeField] private string connectionKey = NetworkEndpointConfig.DevConnectionKey;

    /// <summary>起動引数・環境変数で解決済みの接続キー。<see cref="Awake"/> 以降に有効。</summary>
    private string ConnectionKey => connectionKey;
    internal string ResolvedConnectionKey => connectionKey;

    private List<NetPeer> peers = new List<NetPeer>();
    public static Server Instance;

    /// <summary>現在接続中のピア数（ゲームクライアントのみを想定）。</summary>
    public int ConnectedPeerCount => peers.Count;
    public override int? AuditPlayerCount => GetComponent<GatewayConnector>()?.ActivePlayerCount;

    /// <summary>
    /// ピアが切断されたときに発火するイベント。エンティティの後始末などに使う。
    /// </summary>
    public event System.Action<NetPeer> PeerDisconnected;

    /// <summary>
    /// 起動引数のゾーンポートで UDP 待受を開始し、専用サーバー向けフレームレートと生成物の構成方針を適用します。
    /// </summary>
    protected override void Awake()
    {
        Instance = this;
        Application.targetFrameRate = 30;
        base.Awake();
        GatewayConnector connector = GetComponent<GatewayConnector>();
        if (connector != null && connector.TryConfigureBoundedEventNetwork(netManager, out NetPacketProcessor eventProcessor))
        {
            ConfigureZoneEventProcessor(
                eventProcessor,
                Seamless.Networking.BoundedEventChannelPolicy.PacketHash<ZoneProgressEventTerminal2Packet>(),
                Seamless.Networking.BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>());
            netManager.ChannelsCount = ZoneServerChannelCount;
            netManager.MtuDiscovery = false;
            netManager.MtuOverride = 0;
        }
        else
        {
            netManager.ChannelsCount = ChannelCount;
        }
        // 起動引数 -zonePort があれば上書き（同一ホストで複数ゾーンを別ポートで動かすため）
        listenPort = LaunchArgs.GetInt("-zonePort", listenPort);
        // 接続キーは環境ごとに変わるため、成果物へ焼き込まず起動時に解決する
        // （docs/system-gap-analysis.md 3.1）。
        connectionKey = NetworkEndpointConfig.ResolveConnectionKey(connectionKey);
        WarnIfDevelopmentDefaultSecret(nameof(connectionKey), connectionKey);
        netManager.Start(listenPort);

        // フレームのどこに時間が消えているかを出す計器。シーン資産のハッシュを動かさないよう、
        // シーンへ置かずここで足す（実行順の属性は実行時に足しても効く）。
        gameObject.AddComponent<ZoneFrameSpanBegin>();
        gameObject.AddComponent<ZoneFrameSpanEnd>();

        ServerEntityStripPolicy.Install();
        StartMetricsServer();
    }

    private ZoneServerMetricsHttpServer _metricsServer;

    private void StartMetricsServer()
    {
        bool disabled = LaunchArgs.HasArg("-metricsDisabled") ||
            string.Equals(System.Environment.GetEnvironmentVariable("ZONESERVER_METRICS_DISABLED"), "true", System.StringComparison.OrdinalIgnoreCase);

        if (disabled)
            return;

        int defaultPort = listenPort + 1000;
        int metricsPort = LaunchArgs.GetInt("-metricsPort", defaultPort);
        string envPort = System.Environment.GetEnvironmentVariable("ZONESERVER_METRICS_PORT");
        if (!string.IsNullOrEmpty(envPort) && int.TryParse(envPort, out int parsedPort))
            metricsPort = parsedPort;

        try
        {
            _metricsServer = new ZoneServerMetricsHttpServer(metricsPort);
        }
        catch (System.Exception ex)
        {
            Debug.LogError($"[ZoneServerMetrics] Failed to start metrics server on port {metricsPort}: {ex.Message}");
        }
    }

    protected override void OnDestroy()
    {
        _metricsServer?.Dispose();
        _metricsServer = null;
        GetComponent<GatewayConnector>()?.InvalidateAllBoundedEventPeers();
        if (Instance == this)
            Instance = null;
        base.OnDestroy();
    }

    internal bool TrySendZoneEvent(NetPeer peer, ZoneProgressEventRequest2Packet packet)
        => ZoneEventTransportPacketValidation.IsValid(packet) && TrySendZoneEventPacket(peer, packet);

    /// <summary>
    /// リポジトリ既定の開発用シークレットのまま起動した場合に警告します。
    /// 専用サーバービルドでは、そのまま外部公開すると誰でもゾーンを詐称できるため必ず上書きすること。
    /// </summary>
    /// <param name="fieldName">対象のフィールド名。</param>
    /// <param name="value">解決後の値。</param>
    internal static void WarnIfDevelopmentDefaultSecret(string fieldName, string value)
    {
        if (!NetworkEndpointConfig.IsDevelopmentDefaultSecret(value))
            return;

        // EditMode テストは既定シークレットのまま Awake を直接呼ぶため警告が量産される。
        // 実サーバー（専用ビルド・Editor Play）では isPlaying=true のため警告は維持される。
        if (!Application.isPlaying)
            return;

        Debug.LogWarning(
            $"{fieldName} がリポジトリ既定の開発用の値のままです。"
            + " 外部公開する構成では -connectionKey / -serverSecret、"
            + " または GATEWAY_CONNECTION_KEY / GATEWAY_SERVER_SECRET で必ず上書きしてください。");
    }

    /// <summary>
    /// 接続上限と共有キーを検証し、接続中 peer 一覧および切断通知を LiteNetLib のイベントと同期します。
    /// </summary>
    protected override void RegisterEvents()
    {
        listener.ConnectionRequestEvent += request =>
        {
            if (netManager.ConnectedPeersCount < 9999)
                request.AcceptIfKey(ConnectionKey);
            else
                request.Reject();
        };

        listener.PeerConnectedEvent += peer =>
        {
            peers.Add(peer);
        };

        listener.PeerDisconnectedEvent += (peer, disconnectInfo) =>
        {
            peers.Remove(peer);
            PeerDisconnected?.Invoke(peer);
        };
    }

    /// <summary>
    /// 基底クラスに保留中のパケットハンドラーを確定させます。Gateway への接続管理は別コンポーネントが担当します。
    /// </summary>
    protected override void Start()
    {
        base.Start(); // 保留中のハンドラーを登録
        // Gateway への接続は GatewayConnector が担当する
    }

    /// <summary>
    /// 基底のネットワークイベントポーリングを Unity のフレーム更新から継続実行します。
    /// </summary>
    protected override void Update()
    {
        // フレームの間隔（＝実効フレームレート）と、ポーリングだけの所要時間は別物。
        // 前者が §7 の 30FPS 予算に対応する。
        ZoneServerMetrics.RecordFrame();

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        base.Update();
        long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
        ZoneServerMetrics.RecordTick(elapsed);
        ZoneServerMetrics.AddFramePhaseTicks(ZoneFramePhase.Poll, elapsed);
    }

    /// <summary>
    /// 現在接続中として追跡している全 peer へ、同じ配送方式で型付きパケットを配布します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    /// <param name="method">method。</param>
    public void BroadcastObject(object packet, DeliveryMethod method)
    {
        foreach (NetPeer peer in peers)
        {
            SendObject(peer, packet, method);
        }
    }

    /// <summary>
    /// 送信元へのエコーバックを避けながら、指定 peer 以外の接続先へ型付きパケットを配布します。
    /// </summary>
    /// <param name="except">except。</param>
    /// <param name="packet">処理対象のパケット。</param>
    /// <param name="method">method。</param>
    public void BroadcastObjectExcept(NetPeer except, object packet, DeliveryMethod method)
    {
        foreach (NetPeer peer in peers)
        {
            if (peer == except)
            {
                continue;
            }

            SendObject(peer, packet, method);
        }
    }
}
