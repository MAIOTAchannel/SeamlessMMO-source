using System.Net.Http;
using Auth.V1;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;

namespace Seamless.E2ETests;

/// <summary>
/// Auth / ZoneManager / remote Gateway を 1 セット立ち上げたテスト用クラスタ
/// （docs/system-gap-analysis.md 5.2）。進行データは共有バックエンド
/// （<see cref="RemoteProgressBackend"/>: Redis、PostgreSQL、ProgressServer）が持つ。
///
/// ポートはすべて動的に確保するので、テストを並列に走らせても衝突しない。
/// シークレットはテスト実行ごとに生成し、本番相当の設定（Development 以外）で
/// 起動できることも同時に確かめる。
/// </summary>
internal sealed class TestCluster : IDisposable
{
    private readonly string _workDirectory;
    private readonly string? _questCatalogPath;
    private readonly bool _configureAdminBuildQueue;
    private ServerProcess? _auth;
    private ServerProcess? _zoneManager;
    private ServerProcess? _gateway;
    private RemoteProgressBackend? _backend;
    private string _adminUserIds = string.Empty;

    public string AdminBuildQueuePath => Path.Combine(_workDirectory, "admin-builds");

    public void ConfigureAdminUsers(params string[] userIds)
    {
        _adminUserIds = string.Join(",", userIds);
        RestartGateway();
    }

    private TestCluster(string workDirectory, string? questCatalogPath, bool configureAdminBuildQueue)
    {
        _workDirectory = workDirectory;
        _questCatalogPath = questCatalogPath;
        _configureAdminBuildQueue = configureAdminBuildQueue;
    }

    public int AuthPort { get; private set; }
    public int ZoneManagerPort { get; private set; }

    /// <summary>ポートを取られて起動し直した記録。なければ空。</summary>
    public IReadOnlyList<string> StartupNotes => _startupNotes;
    private readonly List<string> _startupNotes = [];
    public int GatewayUdpPort { get; private set; }

    /// <summary>ゾーン専用の UDP ポート。公開しない前提の内部口。</summary>
    public int GatewayZoneUdpPort { get; private set; }

    public int GatewayMetricsPort { get; private set; }

    /// <summary>Gateway ⇔ Zone のサーバー間シークレット。偽ゾーンが提示する。</summary>
    public string ServerSecret { get; private init; } = string.Empty;

    /// <summary>LiteNetLib の接続キー。</summary>
    public string ConnectionKey { get; private init; } = string.Empty;

    /// <summary>Auth と Gateway が共有するトークン署名秘密。</summary>
    public string AuthTokenSecret { get; private init; } = string.Empty;

    public string ZoneOutboxLeaseActiveSecret { get; private init; } = string.Empty;

    /// <summary>Gateway と Zone が共有するゾーン転送の署名鍵（ZONE_TRANSFER_HANDOFF_SECRET の 32 バイト）。</summary>
    public byte[] ZoneTransferKey => Convert.FromBase64String(
        (_backend ?? throw new InvalidOperationException("共有バックエンドは起動していません。")).ZoneTransferHandoffSecret);
    public string ZoneOutboxLeaseRecoverySecret { get; private init; } = string.Empty;
    public string ZoneOutboxLeaseValidatorSecret { get; private init; } = string.Empty;

    public string AuthAddress => $"http://127.0.0.1:{AuthPort}";
    public string ZoneManagerAddress => $"http://127.0.0.1:{ZoneManagerPort}";

    private RemoteProgressBackend Backend => _backend ?? throw new InvalidOperationException("共有バックエンドは起動していません。");

    public ServerProcess Auth => _auth ?? throw new InvalidOperationException("AuthServer が起動していません。");
    public ServerProcess ZoneManager => _zoneManager ?? throw new InvalidOperationException("ZoneManagerServer が起動していません。");
    public ServerProcess Gateway => _gateway ?? throw new InvalidOperationException("GatewayServer が起動していません。");

    /// <summary>
    /// 3 サーバーを起動し、待ち受けが開くまで待ちます。
    /// </summary>
    /// <param name="zoneManagerPortForTest">
    /// ZoneManager に最初に割り当てるポート。ポートを別のプロセスに取られた状況の検証だけが使う。
    /// 通常は <c>null</c>（空いている番号を選ぶ）。
    /// </param>
    /// <returns>起動済みのクラスタ。</returns>
    public static TestCluster Start(string? questCatalogPath = null, bool configureAdminBuildQueue = true,
        int? zoneManagerPortForTest = null, int? gatewayMetricsPortForTest = null)
    {
        string workDirectory = Path.Combine(Path.GetTempPath(), $"seamless-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDirectory);

        string suffix = Guid.NewGuid().ToString("N");
        var cluster = new TestCluster(workDirectory, questCatalogPath, configureAdminBuildQueue)
        {
            AuthTokenSecret = "e2e-token-secret-" + suffix,
            ServerSecret = "e2e-server-secret-" + suffix,
            ConnectionKey = "e2e-connection-key-" + suffix,
            ZoneOutboxLeaseActiveSecret = "e2e-zone-lease-active-" + suffix,
            ZoneOutboxLeaseRecoverySecret = "e2e-zone-lease-recovery-" + suffix,
            ZoneOutboxLeaseValidatorSecret = "e2e-zone-lease-validator-" + suffix,
        };

        try
        {
            // カスタムのクエストカタログは、Gateway と ProgressServer の両方へ同じものを渡す
            // （カタログのフィンガープリントが一致しないと進行コマンドが拒否される）。
            var progressEnvironment = new Dictionary<string, string>();
            if (!string.IsNullOrWhiteSpace(questCatalogPath))
                progressEnvironment["PROGRESS_QUEST_CATALOG_PATH"] = questCatalogPath;
            var reservedTcpPorts = new List<int>();
            if (zoneManagerPortForTest.HasValue)
                reservedTcpPorts.Add(zoneManagerPortForTest.Value);
            if (gatewayMetricsPortForTest.HasValue)
                reservedTcpPorts.Add(gatewayMetricsPortForTest.Value);
            cluster._backend = RemoteProgressBackend.StartAsync(suffix, cluster._startupNotes, progressEnvironment,
                    reservedTcpPorts: reservedTcpPorts)
                .GetAwaiter().GetResult();
            cluster.AuthPort = cluster.Backend.AllocateTcpPort();
            cluster.StartAuth(allowNewPort: true);
            cluster.ZoneManagerPort = zoneManagerPortForTest ?? cluster.Backend.AllocateTcpPort();
            cluster.StartZoneManager(allowNewPort: true);
            cluster.GatewayMetricsPort = gatewayMetricsPortForTest ?? cluster.Backend.AllocateTcpPort();
            cluster.GatewayUdpPort = TestPaths.FreeUdpPort();
            do
            {
                cluster.GatewayZoneUdpPort = TestPaths.FreeUdpPort();
            } while (cluster.GatewayZoneUdpPort == cluster.GatewayUdpPort);
            cluster.StartGateway(allowNewPort: true);
            return cluster;
        }
        catch
        {
            cluster.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gateway だけを落として同じ設定・同じバックエンドで起動し直します（再起動復元の検証用）。
    /// </summary>
    public void RestartGateway()
    {
        _gateway?.Dispose();
        _gateway = null;
        StartGateway(allowNewPort: false);
    }

    /// <summary>
    /// ZoneManager だけを落として同じポートで起動し直します。
    /// registry はプロセス内にしか無いため、再起動後は各ゾーンの再登録（heartbeat 5 秒周期）を待つことになります。
    /// この「登録が戻るまでの空白」を測るための入口です。
    /// </summary>
    public void RestartZoneManager()
    {
        _zoneManager?.Dispose();
        _zoneManager = null;
        StartZoneManager(allowNewPort: false);
    }

    /// <summary>
    /// Auth へ gRPC-Web で話すクライアントを作ります。Unity クライアントと同じ経路。
    /// </summary>
    /// <returns>呼び出し側が破棄するチャネルとクライアント。</returns>
    public (GrpcChannel Channel, AuthService.AuthServiceClient Client) CreateAuthClient()
    {
        var channel = GrpcChannel.ForAddress(AuthAddress, new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
            HttpVersion = System.Net.HttpVersion.Version11,
            HttpVersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionExact,
        });

        return (channel, new AuthService.AuthServiceClient(channel));
    }

    /// <summary>
    /// ZoneManager のポートで実際に応えている相手を調べて文字列にする。登録が失敗したときの診断用。
    /// 別のプロセスがそのポートを取った場合を見分けるため、このクラスタが選んだポート、ZoneManager の
    /// PID と生死、そのポートで待ち受けている端点の一覧（ZoneManager は 0.0.0.0 と [::] で待ち受ける。
    /// 127.0.0.1 のような個別のアドレスの端点が混じっていれば、別のプロセスが居る）、
    /// 素の HTTP GET への応答（状態コードと Server ヘッダー）を出す。診断の途中の例外は握り、元の失敗を隠さない。
    /// </summary>
    public string DescribeZoneManagerEndpoint()
    {
        string probe;
        try
        {
            using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
            using System.Net.Http.HttpResponseMessage response = http.GetAsync(ZoneManagerAddress + "/").GetAwaiter().GetResult();
            probe = $"status={(int)response.StatusCode} version={response.Version} server=[{string.Join(",", response.Headers.Server)}] " +
                    $"contentType=[{response.Content.Headers.ContentType}]";
        }
        catch (Exception error)
        {
            probe = "failed:" + error.GetType().Name;
        }

        string listeners;
        try
        {
            listeners = string.Join(",", System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Where(endpoint => endpoint.Port == ZoneManagerPort).Select(endpoint => endpoint.ToString()));
        }
        catch (Exception error)
        {
            listeners = "failed:" + error.GetType().Name;
        }

        string process;
        try
        {
            process = _zoneManager is null
                ? "not-started"
                : $"pid={_zoneManager.ProcessId} exited={_zoneManager.HasExited} exitCode={(_zoneManager.ExitCode?.ToString() ?? "n/a")}";
        }
        catch (Exception error)
        {
            process = "failed:" + error.GetType().Name;
        }

        string dump;
        try { dump = DumpAll(); }
        catch (Exception error) { dump = "(dump failed: " + error.GetType().Name + ")"; }

        return $"address={ZoneManagerAddress} ports(auth={AuthPort}, zoneManager={ZoneManagerPort}, gatewayMetrics={GatewayMetricsPort}, " +
               $"gatewayUdp={GatewayUdpPort}, gatewayZoneUdp={GatewayZoneUdpPort}) zoneManager({process}) " +
               $"listenersOnZoneManagerPort=[{listeners}] httpProbe({probe})" + Environment.NewLine + dump;
    }

    /// <summary>失敗時に 3 プロセス分の出力をまとめて返します。</summary>
    /// <returns>整形した診断文字列。</returns>
    public string DumpAll()
        => string.Join(
            Environment.NewLine,
            _startupNotes.Count == 0 ? "(no port retries)" : string.Join(Environment.NewLine, _startupNotes),
            _auth?.DumpOutput() ?? "(auth not started)",
            _zoneManager?.DumpOutput() ?? "(zonemanager not started)",
            _backend?.ProgressServer?.DumpOutput() ?? "(progress server not started)",
            _gateway?.DumpOutput() ?? "(gateway not started)");

    public void Dispose()
    {
        _gateway?.Dispose();
        _zoneManager?.Dispose();
        _auth?.Dispose();
        _backend?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _backend = null;

        try
        {
            if (Directory.Exists(_workDirectory))
                Directory.Delete(_workDirectory, recursive: true);
        }
        catch (IOException)
        {
            // 一時ディレクトリの後始末なので、消せなくてもテスト結果は変えない。
        }
    }

    private void StartAuth(bool allowNewPort)
        => PortRetry.Start("AuthServer", allowNewPort, () => AuthPort, port => AuthPort = port, StartAuthOnce,
            () => { _auth?.Dispose(); _auth = null; }, _startupNotes, Backend.AllocateTcpPort);

    private void StartAuthOnce()
    {
        _auth = ServerProcess.Start("AuthServer", "AuthServerDll", new Dictionary<string, string>
        {
            // 本番相当の設定で起動する。TLS は Ingress 終端の想定なのでプロセス内は平文のまま。
            ["AUTH_ENVIRONMENT"] = "Production",
            ["AUTH_TLS_TERMINATED_BY_PROXY"] = "true",
            ["AUTH_TOKEN_SECRET"] = AuthTokenSecret,
            ["AUTH_DB_PATH"] = Path.Combine(_workDirectory, "auth.db"),
            ["AUTH_PORT"] = AuthPort.ToString(),
        });

        _auth.WaitForTcpPort(AuthPort, TestTimeouts.Scaled(TimeSpan.FromSeconds(30)));
    }

    private void StartZoneManager(bool allowNewPort)
        => PortRetry.Start("ZoneManagerServer", allowNewPort, () => ZoneManagerPort, port => ZoneManagerPort = port, StartZoneManagerOnce,
            () => { _zoneManager?.Dispose(); _zoneManager = null; }, _startupNotes, Backend.AllocateTcpPort);

    private void StartZoneManagerOnce()
    {
        _zoneManager = ServerProcess.Start(
            "ZoneManagerServer", "ZoneManagerServerDll", new Dictionary<string, string>
            {
                ["ZONEMANAGER_GRPC_PORT"] = ZoneManagerPort.ToString(),
                // remote Gateway は Zone の権威（generation など）を Redis registry で照合する。
                ["ZONE_REGISTRY_STORE"] = "redis",
                ["ZONE_REGISTRY_REDIS_CONNECTION"] = (_backend ?? throw new InvalidOperationException("共有バックエンドは起動していません。")).RedisConnectionString,
                ["ZONE_REGISTRY_PREFIX"] = _backend.RedisPrefix,
                ["ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID"] = "true",
                ["ZONE_OUTBOX_LEASE_ACTIVE_SECRET"] = ZoneOutboxLeaseActiveSecret,
                ["ZONE_OUTBOX_LEASE_RECOVERY_SECRET"] = ZoneOutboxLeaseRecoverySecret,
                ["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"] = ZoneOutboxLeaseValidatorSecret,
            });

        _zoneManager.WaitForTcpPort(ZoneManagerPort, TestTimeouts.Scaled(TimeSpan.FromSeconds(30)));
    }

    private void StartGateway(bool allowNewPort)
        => PortRetry.Start("GatewayServer", allowNewPort, () => GatewayMetricsPort, port => GatewayMetricsPort = port, StartGatewayOnce,
            () => { _gateway?.Dispose(); _gateway = null; }, _startupNotes, Backend.AllocateTcpPort);

    private void StartGatewayOnce()
    {
        RemoteProgressBackend backend = _backend ?? throw new InvalidOperationException("共有バックエンドは起動していません。");
        // 開発用フォールバックが無効な構成（Production）であることも同時に確かめる。
        Dictionary<string, string> environment = backend.CreateRemoteGatewayEnvironment($"e2e-gateway-{backend.RedisPrefix}");
        environment["AUTH_TOKEN_SECRET"] = AuthTokenSecret;
        environment["GATEWAY_SERVER_SECRET"] = ServerSecret;
        environment["GATEWAY_CONNECTION_KEY"] = ConnectionKey;
        environment["GATEWAY_UDP_PORT"] = GatewayUdpPort.ToString();
        environment["GATEWAY_ZONE_UDP_PORT"] = GatewayZoneUdpPort.ToString();
        environment["GATEWAY_METRICS_PORT"] = GatewayMetricsPort.ToString();
        environment["ZONEMANAGER_ADDRESS"] = ZoneManagerAddress;
        environment["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"] = ZoneOutboxLeaseValidatorSecret;
        environment["ZONE_OUTBOX_LEASE_ACTIVE_SECRET"] = ZoneOutboxLeaseActiveSecret;
        environment["ZONE_OUTBOX_LEASE_RECOVERY_SECRET"] = ZoneOutboxLeaseRecoverySecret;
        environment["SEAMLESS_ADMIN_USER_IDS"] = _adminUserIds;
        environment["SEAMLESS_ADMIN_WORLD_STORE"] = Path.Combine(_workDirectory, "admin-worlds");
        if (_configureAdminBuildQueue)
            environment["SEAMLESS_ADMIN_BUILD_QUEUE"] = Path.Combine(_workDirectory, "admin-builds");
        if (!string.IsNullOrWhiteSpace(_questCatalogPath))
            environment["QUEST_CATALOG_PATH"] = _questCatalogPath;

        _gateway = ServerProcess.Start("GatewayServer", "GatewayRemoteServerDll", environment);

        // メトリクス用 TCP が開けば UDP も待ち受けている（同じ起動シーケンス内）。
        _gateway.WaitForTcpPort(GatewayMetricsPort, TestTimeouts.Scaled(TimeSpan.FromSeconds(30)));
        _gateway.WaitForOutput("Gateway listening on UDP", TestTimeouts.Scaled(TimeSpan.FromSeconds(30)));
    }
}
