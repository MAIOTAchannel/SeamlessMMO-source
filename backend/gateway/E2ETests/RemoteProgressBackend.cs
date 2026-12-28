using Npgsql;
using Seamless.Progress;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace Seamless.E2ETests;

/// <summary>
/// remote Gateway が前提にする共有バックエンド（Redis、PostgreSQL、ProgressServer）を起動します。
/// <see cref="TestCluster"/> と <see cref="MultiGatewayTestCluster"/> が共通で使い、
/// このインスタンスが生成したコンテナとプロセスだけを停止します。
/// </summary>
internal sealed class RemoteProgressBackend : IAsyncDisposable
{
    private readonly List<string> _startupNotes;
    private readonly IReadOnlyDictionary<string, string> _progressEnvironment;
    private readonly HashSet<int> _assignedTcpPorts;
    private RedisContainer? _redis;
    private PostgreSqlContainer? _postgres;
    private ServerProcess? _progressServer;
    private int _disposeState;

    private RemoteProgressBackend(string suffix, List<string> startupNotes, IReadOnlyDictionary<string, string> progressEnvironment,
        IEnumerable<int> reservedTcpPorts)
    {
        _startupNotes = startupNotes;
        _progressEnvironment = progressEnvironment;
        _assignedTcpPorts = new HashSet<int>(reservedTcpPorts);
        RedisPrefix = "e2e-" + suffix;
        ProgressServiceSecret = "e2e-progress-" + suffix;
        // Zone 転送の handoff に使う 32 バイトの Base64 秘密。
        ZoneTransferHandoffSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    }

    public int RedisPort { get; private set; }
    public int ProgressServerPort { get; private set; }
    public string RedisPrefix { get; }
    public string ProgressServiceSecret { get; }
    public string ZoneTransferHandoffSecret { get; }
    public string ProgressServiceAddress => $"http://127.0.0.1:{ProgressServerPort}";
    public string RedisConnectionString => _redis is not null
        ? $"{(OperatingSystem.IsWindows() ? "127.0.0.1" : _redis.Hostname)}:{RedisPort}"
        : throw new InvalidOperationException("Redis は起動していません。");
    public string PostgresConnectionString => _postgres?.GetConnectionString()
        ?? throw new InvalidOperationException("PostgreSQL は起動していません。");
    public ServerProcess? ProgressServer => _progressServer;

    /// <summary>空き TCP ポートを選び、このクラスタ内で同じ番号を再利用しないよう記録します。</summary>
    public int AllocateTcpPort()
    {
        int port;
        do
        {
            port = TestPaths.FreeTcpPort();
        } while (!_assignedTcpPorts.Add(port));

        return port;
    }

    /// <summary>
    /// Redis と PostgreSQL を起動し、canonical schema を投入してから ProgressServer を起動します。
    /// </summary>
    /// <param name="suffix">Redis 接頭辞と秘密を一意にする文字列。</param>
    /// <param name="startupNotes">ポートを取り直した記録の追記先。</param>
    /// <param name="progressEnvironment">ProgressServer に追加で渡す環境変数（カタログのパスなど）。</param>
    /// <param name="reservedTcpPorts">テストが後続サービスに明示指定するため、この時点で除外する TCP ポート。</param>
    public static async Task<RemoteProgressBackend> StartAsync(string suffix, List<string> startupNotes,
        IReadOnlyDictionary<string, string>? progressEnvironment = null, CancellationToken cancellationToken = default,
        IEnumerable<int>? reservedTcpPorts = null)
    {
        var backend = new RemoteProgressBackend(suffix, startupNotes, progressEnvironment ?? new Dictionary<string, string>(),
            reservedTcpPorts ?? []);
        try
        {
            // イメージをここで明示するので、CI と開発機で DB の挙動が変わらない。
            await backend.StartRedisContainerWithRetryAsync(cancellationToken);
            backend._postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await backend._postgres.StartAsync(cancellationToken);
            await backend.SeedCanonicalSchemaAsync(cancellationToken);
            backend.ProgressServerPort = backend.AllocateTcpPort();
            backend.StartProgressServer(allowNewPort: true);
            return backend;
        }
        catch
        {
            await backend.DisposeAsync();
            throw;
        }
    }

    /// <summary>このインスタンスが所有する Redis コンテナだけを停止します。</summary>
    public Task StopRedisAsync(CancellationToken cancellationToken = default)
        => (_redis ?? throw new InvalidOperationException("Redis は起動していません。")).StopAsync(cancellationToken);

    /// <summary>停止した Redis コンテナを、同じ公開ポートで再開します。</summary>
    public Task StartRedisAsync(CancellationToken cancellationToken = default)
        => (_redis ?? throw new InvalidOperationException("Redis は起動していません。")).StartAsync(cancellationToken);

    /// <summary>
    /// Redis コンテナを、固定公開ポートに割り当てて起動します。
    /// Redis 停止後も Gateway が同じ endpoint へ再接続できるよう、OS から得た空き port を
    /// コンテナへ固定で公開する。FreeTcpPort() は番号を取ってすぐ close するため、コンテナが
    /// bind するまでの間に他のプロセスへ同じ番号が割り当てられることがある。
    /// 「address already in use」系の失敗だけをポートを取り直して再試行し、その他の失敗はそのまま投げます。
    /// </summary>
    private async Task StartRedisContainerWithRetryAsync(CancellationToken cancellationToken)
    {
        const int maxAttempts = 5;
        for (int attempt = 1; ; attempt++)
        {
            RedisPort = AllocateTcpPort();
            var redis = new RedisBuilder("redis:7.4-alpine")
                .WithPortBinding(RedisPort, 6379)
                .Build();
            try
            {
                await redis.StartAsync(cancellationToken);
                _redis = redis;
                return;
            }
            catch (Docker.DotNet.DockerApiException ex) when (attempt < maxAttempts && IsPortAlreadyInUse(ex))
            {
                await redis.DisposeAsync();
            }
        }
    }

    /// <summary>Docker デーモンが「ポートが既に使用中」を報告した失敗かどうかを判定します。</summary>
    private static bool IsPortAlreadyInUse(Docker.DotNet.DockerApiException ex)
        => ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("port is already allocated", StringComparison.OrdinalIgnoreCase);

    private async Task SeedCanonicalSchemaAsync(CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(PostgresConnectionString);
        await conn.OpenAsync(cancellationToken);
        await using (var cmd = new NpgsqlCommand(ProgressCanonicalSchema.BaseSql, conn))
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        await using (var cmd = new NpgsqlCommand(ProgressCutoverSchema.Sql, conn))
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        await using (var cmd = new NpgsqlCommand(ProgressCanonicalSchema.V6.FullSql, conn))
            await cmd.ExecuteNonQueryAsync(cancellationToken);

        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO trade_proof.service_state (id, generation) VALUES (1, 1) ON CONFLICT (id) DO NOTHING;
            -- 新規導入と同じく、旧データの移行が無い状態でギルドの移行を Ready にする（Pending のままだとギルド API が 503）。
            INSERT INTO trade_proof.guild_cutover_state (id, state, operation_id, source_manifest_sha256, batch_manifest_sha256, started_at, ready_at)
            VALUES (1, 'Ready', 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb', repeat('a', 64), repeat('b', 64), clock_timestamp(), clock_timestamp())
            ON CONFLICT (id) DO NOTHING;
            INSERT INTO trade_proof.progress_schema_state (id, schema_version, schema_fingerprint, postgres_major)
            VALUES (1, @version, @fingerprint, 16)
            ON CONFLICT (id) DO UPDATE SET schema_version = excluded.schema_version, schema_fingerprint = excluded.schema_fingerprint;
            UPDATE trade_proof.progress_cutover_state SET state = 'Ready', source_manifest_sha256 = repeat('a', 64) WHERE id = 1;
            INSERT INTO trade_proof.progress_cutover_operation (id, operation_id, phase, target_identity_sha256, batch_manifest_sha256, cutover_plan_sha256)
            VALUES (1, 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', 'Completed', repeat('c', 64), repeat('a', 64), repeat('d', 64))
            ON CONFLICT (id) DO UPDATE SET phase = 'Completed', batch_manifest_sha256 = excluded.batch_manifest_sha256;
            """, conn))
        {
            cmd.Parameters.AddWithValue("version", ProgressCanonicalSchema.V6.Version);
            cmd.Parameters.AddWithValue("fingerprint", ProgressCanonicalSchema.V6.ExpectedFingerprint);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private void StartProgressServer(bool allowNewPort)
        => PortRetry.Start("ProgressServer", allowNewPort, () => ProgressServerPort, port => ProgressServerPort = port, StartProgressServerOnce,
            () => { _progressServer?.Dispose(); _progressServer = null; }, _startupNotes, AllocateTcpPort);

    private void StartProgressServerOnce()
    {
        var environment = new Dictionary<string, string>(_progressEnvironment)
        {
            ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{ProgressServerPort}",
            // The default metrics port 9185 can already be taken on a shared CI host.
            ["PROGRESS_METRICS_PORT"] = AllocateTcpPort().ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["PROGRESS_RUNTIME_MODE"] = "Canonical",
            ["PROGRESS_SERVICE_SECRET"] = ProgressServiceSecret,
            ["PROGRESS_POSTGRES_CONNECTION_STRING"] = PostgresConnectionString,
        };
        _progressServer = ServerProcess.Start("ProgressServer", "ProgressServerDll", environment);
        _progressServer.WaitForTcpPort(ProgressServerPort, TestTimeouts.Scaled(TimeSpan.FromSeconds(30)));
    }

    /// <summary>
    /// remote Gateway に渡す共通の環境変数を返します。呼び出し側が Gateway 固有の値（ポート、ID など）を足します。
    /// </summary>
    public Dictionary<string, string> CreateRemoteGatewayEnvironment(string gatewayId) => new()
    {
        ["GATEWAY_ENVIRONMENT"] = "Production",
        ["GATEWAY_PROGRESS_MODE"] = "remote",
        ["GATEWAY_ID"] = gatewayId,
        // Gateway を止める・再起動するシナリオは旧所有者のリース失効を待つ。既定の 30 秒だと
        // 障害系テストが 1 件 40 秒近くかかるため、延長（1/3 周期）が追いつく 10 秒に縮める。
        ["GATEWAY_SESSION_LEASE_SECONDS"] = "10",
        ["GATEWAY_REALTIME_STORE"] = "redis",
        ["GATEWAY_REDIS_CONNECTION_STRING"] = RedisConnectionString,
        ["GATEWAY_REDIS_PREFIX"] = RedisPrefix,
        ["PROGRESS_SERVICE_ADDRESS"] = ProgressServiceAddress,
        ["PROGRESS_SERVICE_SECRET"] = ProgressServiceSecret,
        ["ZONE_TRANSFER_HANDOFF_SECRET"] = ZoneTransferHandoffSecret,
        ["ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS"] = "1024",
        ["GATEWAY_MAX_REGISTERED_ZONES"] = "64",
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;
        try
        {
            _progressServer?.Dispose();
            if (_postgres != null)
                await _postgres.DisposeAsync();
        }
        finally
        {
            // 前段の破棄が失敗しても Redis コンテナを残さない。
            if (_redis != null)
                await _redis.DisposeAsync();
        }
    }
}
