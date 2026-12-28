using System.Net.Http;
using Auth.V1;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;

namespace Seamless.E2ETests;

/// <summary>
/// #29 の複数 Gateway を、実サーバープロセスと共有バックエンド（<see cref="RemoteProgressBackend"/>）で
/// 検証するクラスタ。2 つの remote Gateway と 2 つの ZoneManager（Redis registry）を起動します。
/// このクラスが生成したプロセスとコンテナだけを停止します。
/// </summary>
internal sealed class MultiGatewayTestCluster : IAsyncDisposable
{
    private readonly string _workDirectory;
    private readonly ServerProcess?[] _gateways = new ServerProcess?[2];
    private readonly ServerProcess?[] _zoneManagers = new ServerProcess?[2];
    private ServerProcess? _auth;
    private RemoteProgressBackend? _backend;
    private int _disposeState;

    private MultiGatewayTestCluster(string workDirectory)
    {
        _workDirectory = workDirectory;
    }

    public int AuthPort { get; private set; }

    /// <summary>ポートを取られて起動し直した記録。なければ空。</summary>
    public IReadOnlyList<string> StartupNotes => _startupNotes;
    private readonly List<string> _startupNotes = [];
    public int[] ZoneManagerPorts { get; } = new int[2];
    public int[] GatewayUdpPorts { get; } = new int[2];
    public int[] GatewayZoneUdpPorts { get; } = new int[2];
    public int[] GatewayMetricsPorts { get; } = new int[2];
    public string AuthTokenSecret { get; private init; } = string.Empty;
    public string ServerSecret { get; private init; } = string.Empty;
    public string ConnectionKey { get; private init; } = string.Empty;
    public string ZoneOutboxLeaseActiveSecret { get; private init; } = string.Empty;
    public string ZoneOutboxLeaseRecoverySecret { get; private init; } = string.Empty;
    public string ZoneOutboxLeaseValidatorSecret { get; private init; } = string.Empty;
    public string AuthAddress => $"http://127.0.0.1:{AuthPort}";
    private RemoteProgressBackend Backend => _backend ?? throw new InvalidOperationException("共有バックエンドは起動していません。");
    public string RedisConnectionString => Backend.RedisConnectionString;

    /// <summary>Gateway と Zone が共有するゾーン転送の署名鍵（ZONE_TRANSFER_HANDOFF_SECRET の 32 バイト）。</summary>
    public byte[] ZoneTransferKey => Convert.FromBase64String(Backend.ZoneTransferHandoffSecret);

    public string ZoneManagerAddress(int index) => $"http://127.0.0.1:{ZoneManagerPorts[ValidateIndex(index)]}";
    public ServerProcess Gateway(int index) => _gateways[ValidateIndex(index)]
        ?? throw new InvalidOperationException($"Gateway {index} は起動していません。");
    public ServerProcess ZoneManager(int index) => _zoneManagers[ValidateIndex(index)]
        ?? throw new InvalidOperationException($"ZoneManager {index} は起動していません。");

    /// <summary>2 つの remote Gateway、2 つの ZoneManager と共有バックエンドを起動します。</summary>
    /// <param name="gatewayEnvironment">Gateway のプロセスに追加で渡す環境変数（設定の読み取りの検証用）。</param>
    public static async Task<MultiGatewayTestCluster> StartAsync(
        IReadOnlyDictionary<string, string>? gatewayEnvironment = null, CancellationToken cancellationToken = default)
    {
        string workDirectory = Path.Combine(Path.GetTempPath(), $"seamless-multi-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDirectory);
        string suffix = Guid.NewGuid().ToString("N");
        var cluster = new MultiGatewayTestCluster(workDirectory)
        {
            AuthTokenSecret = "e2e-multi-token-" + suffix,
            ServerSecret = "e2e-multi-server-" + suffix,
            ConnectionKey = "e2e-multi-key-" + suffix,
            ZoneOutboxLeaseActiveSecret = "e2e-zone-lease-active-" + suffix,
            ZoneOutboxLeaseRecoverySecret = "e2e-zone-lease-recovery-" + suffix,
            ZoneOutboxLeaseValidatorSecret = "e2e-zone-lease-validator-" + suffix,
            _gatewayEnvironment = gatewayEnvironment ?? new Dictionary<string, string>(),
        };

        try
        {
            cluster._backend = await RemoteProgressBackend.StartAsync("multi-" + suffix, cluster._startupNotes, cancellationToken: cancellationToken);
            // Assign each port shortly before its listener starts so later allocations see it as in use.
            cluster.AuthPort = cluster.Backend.AllocateTcpPort();
            cluster.StartAuth(allowNewPort: true);
            for (int index = 0; index < cluster.ZoneManagerPorts.Length; index++)
            {
                cluster.ZoneManagerPorts[index] = cluster.Backend.AllocateTcpPort();
                cluster.StartZoneManager(index, allowNewPort: true);
            }
            for (int index = 0; index < cluster.GatewayMetricsPorts.Length; index++)
            {
                cluster.GatewayUdpPorts[index] = cluster.ChooseGatewayUdpPort();
                cluster.GatewayZoneUdpPorts[index] = cluster.ChooseGatewayUdpPort();
                cluster.GatewayMetricsPorts[index] = cluster.Backend.AllocateTcpPort();
                cluster.StartGateway(index);
            }
            return cluster;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    private IReadOnlyDictionary<string, string> _gatewayEnvironment = new Dictionary<string, string>();

    /// <summary>テストが所有する指定 Gateway のみを停止し、同じ endpoint / ID で再起動します。</summary>
    public void RestartGateway(int index)
    {
        index = ValidateIndex(index);
        _gateways[index]?.Dispose();
        _gateways[index] = null;
        // 同一IPで停止前の送信元endpointを即時再利用すると、FakeZoneに残る旧LiteNetLib peerと衝突する。
        GatewayZoneUdpPorts[index] = ChooseGatewayUdpPort();
        StartGateway(index);
    }

    private int ChooseGatewayUdpPort()
    {
        int port;
        do
        {
            port = TestPaths.FreeUdpPort();
        } while (GatewayUdpPorts.Contains(port) || GatewayZoneUdpPorts.Contains(port));

        return port;
    }

    /// <summary>このクラスタが所有するRedisコンテナだけを停止します。</summary>
    public Task StopRedisAsync(CancellationToken cancellationToken = default)
        => Backend.StopRedisAsync(cancellationToken);

    /// <summary>停止した、このクラスタが所有するRedisコンテナを再開します。</summary>
    public Task StartRedisAsync(CancellationToken cancellationToken = default)
        => Backend.StartRedisAsync(cancellationToken);

    /// <summary>テストが所有する指定 ZoneManager のみを停止し、同じ endpoint で再起動します。</summary>
    public void RestartZoneManager(int index)
    {
        index = ValidateIndex(index);
        _zoneManagers[index]?.Dispose();
        _zoneManagers[index] = null;
        StartZoneManager(index, allowNewPort: false);
    }

    /// <summary>Unity と同じ gRPC-Web 経路で Auth を呼ぶクライアントを作ります。</summary>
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

    /// <summary>ポートを取られて起動し直した記録。なければその旨。</summary>
    private string StartupNotesDump()
        => _startupNotes.Count == 0 ? "(no port retries)" : string.Join(Environment.NewLine, _startupNotes);

    /// <summary>失敗診断用に、このクラスタが所有する全プロセスの出力を返します。</summary>
    public string DumpAll()
    {
        var output = new List<string> { StartupNotesDump(), _auth?.DumpOutput() ?? "(auth not started)" };
        if (_backend?.ProgressServer != null)
            output.Add(_backend.ProgressServer.DumpOutput());
        for (int index = 0; index < 2; index++)
        {
            output.Add(_zoneManagers[index]?.DumpOutput() ?? $"(zone manager {index} not started)");
            output.Add(_gateways[index]?.DumpOutput() ?? $"(gateway {index} not started)");
        }
        return string.Join(Environment.NewLine, output);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        for (int index = _gateways.Length - 1; index >= 0; index--)
            _gateways[index]?.Dispose();
        for (int index = _zoneManagers.Length - 1; index >= 0; index--)
            _zoneManagers[index]?.Dispose();
        _auth?.Dispose();
        if (_backend != null)
            await _backend.DisposeAsync();

        try
        {
            if (Directory.Exists(_workDirectory))
                Directory.Delete(_workDirectory, recursive: true);
        }
        catch (IOException)
        {
            // テスト用一時ディレクトリ。Windows の遅延ハンドルで消せなくても結果を変えない。
        }
    }

    private void StartAuth(bool allowNewPort)
        => PortRetry.Start("AuthServer", allowNewPort, () => AuthPort, port => AuthPort = port, StartAuthOnce,
            () => { _auth?.Dispose(); _auth = null; }, _startupNotes, Backend.AllocateTcpPort);

    private void StartAuthOnce()
    {
        _auth = ServerProcess.Start("AuthServer", "AuthServerDll", new Dictionary<string, string>
        {
            ["AUTH_ENVIRONMENT"] = "Production",
            ["AUTH_TLS_TERMINATED_BY_PROXY"] = "true",
            ["AUTH_TOKEN_SECRET"] = AuthTokenSecret,
            ["AUTH_DB_PATH"] = Path.Combine(_workDirectory, "auth.db"),
            ["AUTH_PORT"] = AuthPort.ToString(),
        });
        _auth.WaitForTcpPort(AuthPort, TestTimeouts.Scaled(TimeSpan.FromSeconds(30)));
    }

    private void StartZoneManager(int index, bool allowNewPort)
        => PortRetry.Start($"ZoneManagerServer-{index}", allowNewPort, () => ZoneManagerPorts[index], port => ZoneManagerPorts[index] = port,
            () => StartZoneManagerOnce(index), () => { _zoneManagers[index]?.Dispose(); _zoneManagers[index] = null; },
            _startupNotes, Backend.AllocateTcpPort);

    private void StartZoneManagerOnce(int index)
    {
        _zoneManagers[index] = ServerProcess.Start($"ZoneManagerServer-{index}", "ZoneManagerServerDll", new Dictionary<string, string>
        {
            ["ZONEMANAGER_GRPC_PORT"] = ZoneManagerPorts[index].ToString(),
            ["ZONE_REGISTRY_STORE"] = "redis",
            ["ZONE_REGISTRY_REDIS_CONNECTION"] = RedisConnectionString,
            ["ZONE_REGISTRY_PREFIX"] = Backend.RedisPrefix,
            ["ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID"] = "true",
            ["ZONE_OUTBOX_LEASE_ACTIVE_SECRET"] = ZoneOutboxLeaseActiveSecret,
            ["ZONE_OUTBOX_LEASE_RECOVERY_SECRET"] = ZoneOutboxLeaseRecoverySecret,
            ["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"] = ZoneOutboxLeaseValidatorSecret,
        });
        _zoneManagers[index]!.WaitForTcpPort(ZoneManagerPorts[index], TestTimeouts.Scaled(TimeSpan.FromSeconds(30)));
    }

    private void StartGateway(int index)
    {
        Dictionary<string, string> environment = Backend.CreateRemoteGatewayEnvironment($"e2e-gateway-{index}-{Backend.RedisPrefix}");
        foreach ((string key, string value) in _gatewayEnvironment)
            environment[key] = value;
        environment["AUTH_TOKEN_SECRET"] = AuthTokenSecret;
        environment["GATEWAY_SERVER_SECRET"] = ServerSecret;
        environment["GATEWAY_CONNECTION_KEY"] = ConnectionKey;
        environment["GATEWAY_UDP_PORT"] = GatewayUdpPorts[index].ToString();
        environment["GATEWAY_ZONE_UDP_PORT"] = GatewayZoneUdpPorts[index].ToString();
        environment["GATEWAY_METRICS_PORT"] = GatewayMetricsPorts[index].ToString();
        environment["ZONEMANAGER_ADDRESS"] = ZoneManagerAddress(index);
        environment["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"] = ZoneOutboxLeaseValidatorSecret;
        environment["ZONE_OUTBOX_LEASE_ACTIVE_SECRET"] = ZoneOutboxLeaseActiveSecret;
        environment["ZONE_OUTBOX_LEASE_RECOVERY_SECRET"] = ZoneOutboxLeaseRecoverySecret;
        _gateways[index] = ServerProcess.Start($"GatewayServer-{index}", "GatewayRemoteServerDll", environment);
        _gateways[index]!.WaitForTcpPort(GatewayMetricsPorts[index], TestTimeouts.Scaled(TimeSpan.FromSeconds(30)));
        _gateways[index]!.WaitForOutput("Gateway listening on UDP", TestTimeouts.Scaled(TimeSpan.FromSeconds(30)));
    }

    private static int ValidateIndex(int index)
    {
        if ((uint)index >= 2)
            throw new ArgumentOutOfRangeException(nameof(index));
        return index;
    }
}
