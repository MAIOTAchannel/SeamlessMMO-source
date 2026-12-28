using GatewayServer.ZoneManager.V1;
using Zone.ZoneManager.V1;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Prometheus;
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;

internal class ZoneManagerServer
{
    // コンテナ運用（Docker / Kubernetes）では環境変数で上書きできるようにする。
    private static readonly int GrpcPort =
        int.TryParse(Environment.GetEnvironmentVariable("ZONEMANAGER_GRPC_PORT"), out var p) ? p : 7060;

    /// <summary>
    /// Unity クライアントから利用できるよう gRPC-Web を HTTP/1.1 で公開し、ゾーン登録・検索サービスと監視 API を起動します。
    /// </summary>
    /// <param name="args">コマンドライン引数。</param>
    private static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenAnyIP(GrpcPort, listenOptions =>
            {
                // gRPC-Web runs over HTTP/1.1 for the Unity client setup.
                listenOptions.Protocols = HttpProtocols.Http1;
            });
        });

        builder.Services.AddGrpc();
        StackExchange.Redis.ConnectionMultiplexer? registryRedis = null;
        IZoneRegistryStore zoneStore;
        if (string.Equals(Environment.GetEnvironmentVariable("ZONE_REGISTRY_STORE"), "redis", StringComparison.OrdinalIgnoreCase))
        {
            string connectionString = Environment.GetEnvironmentVariable("ZONE_REGISTRY_REDIS_CONNECTION")
                ?? throw new InvalidOperationException("ZONE_REGISTRY_REDIS_CONNECTION is required for Redis registry.");
            registryRedis = StackExchange.Redis.ConnectionMultiplexer.Connect(connectionString);
            _ = new ZoneManagerTrafficMetrics(registryRedis);
            registryRedis.GetDatabase().Ping();
            zoneStore = new RedisZoneRegistryStore(registryRedis,
                Environment.GetEnvironmentVariable("ZONE_REGISTRY_PREFIX") ?? "seamlessmmo");
            builder.Services.AddSingleton<IZoneOutboxLeaseStore>(new RedisZoneOutboxLeaseStore(registryRedis,
                Environment.GetEnvironmentVariable("ZONE_REGISTRY_PREFIX") ?? "seamlessmmo"));
            builder.Services.AddSingleton(ZoneOutboxLeaseHttpOptions.FromEnvironment());
        }
        else zoneStore = new InMemoryZoneRegistryStore();
        builder.Services.AddSingleton(zoneStore);
        builder.Services.AddSingleton(ZoneRuntimeTopologyOptions.FromEnvironment());

        // Prometheus 用のカスタムメトリクス。スクレイプ時にオンラインなゾーンから集計する。
        var zonesGauge   = Metrics.CreateGauge("zonemanager_zones_total", "Distinct online zone names.");
        var serversGauge = Metrics.CreateGauge("zonemanager_zone_servers_total", "Online registered zone servers.");
        var playersGauge = Metrics.CreateGauge("zonemanager_players_total", "Total players across online zones.");
        Metrics.DefaultRegistry.AddBeforeCollectCallback(() =>
        {
            var online = zoneStore.GetSnapshot().Zones.Where(ZoneRegistry.IsOnline).ToList();
            serversGauge.Set(online.Count);
            zonesGauge.Set(online.Select(z => z.ZoneName).Distinct().Count());
            playersGauge.Set(online.Sum(z => z.PlayerCount));
            ZoneManagerMetrics.RegisteredZones.Set(zoneStore.GetSnapshot().Zones.Count);
        });

        var app = builder.Build();
        app.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = true });
        app.MapGrpcService<ZoneRegistrationService>();
        app.MapGrpcService<GatewayQueryService>();
        if (registryRedis is not null) ZoneOutboxLeaseHttp.Map(app);
        app.MapMetrics();   // /metrics（Prometheus 形式）
        app.MapGet("/", () => "ZoneManagerServer gRPC is running.");

        // TTL 切れのゾーンを定期的に掃除する。
        //
        // 以前はこの掃除が /api/zones ハンドラの中だけにあった。あれは開発用の制御パネルしか
        // 叩かないので、**本番では誰も呼ばず、落ちたゾーンのレコードも
        // zonemanager_expired_zones_total も一生動かなかった**。TTL は選択候補から外す働きは
        // していたが、「TTL でレジストリから消える」は事実ではなかった。
        // TTL の 1/3 で回す。TTL ちょうどだと最悪 2 倍（30 秒）残ることになる。
        TimeSpan ExpirySweepInterval() => TimeSpan.FromTicks(ZoneRegistry.OnlineTtl.Ticks / 3);
        var expirySweep = new System.Threading.Timer(
            _ =>
            {
                // Redis 障害中など Sweep が例外を投げても、Timer コールバックの未処理例外で
                // プロセスごと落とさない。次周期に再試行させ、Redis 復旧後に自然回復させる。
                try
                {
                    ZoneExpiry.Sweep(zoneStore);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WARN] Expiry sweep failed: {ex.GetType().Name}: {ex.Message}");
                }
            },
            state: null,
            dueTime: ExpirySweepInterval(),
            period: ExpirySweepInterval());
        app.Lifetime.ApplicationStopping.Register(() => { expirySweep.Dispose(); registryRedis?.Dispose(); });

        // Web 制御パネル向けのゾーン状態 API（JSON）。
        // ゾーンごとの登録サーバー数・合計人数を集計して返す。
        app.MapGet("/api/zones", () =>
        {
            // 直前の状態を返したいので、応答を組む前にもう一度掃除する。
            ZoneExpiry.Sweep(zoneStore);

            var servers = zoneStore.GetSnapshot().Zones
                .Select(entry => new
                {
                    zoneId      = entry.ZoneId,
                    zoneName    = entry.ZoneName,
                    ip          = entry.Ip,
                    port        = entry.Port,
                    runtimeZoneId = entry.RuntimeZoneId,
                    distributedGhostEligible = ZoneRuntimeTopology.IsDistributedGhostEligible(entry),
                    playerCount = entry.PlayerCount,
                    draining    = entry.DrainRequested,
                    expiresInSec = Math.Round((entry.ExpiresUtc - DateTime.UtcNow).TotalSeconds, 1),
                })
                .OrderBy(z => z.zoneName)
                .ToList();

            var zones = servers
                .GroupBy(s => s.zoneName)
                .Select(g => new
                {
                    zoneName    = g.Key,
                    serverCount = g.Count(),
                    playerCount = g.Sum(s => s.playerCount),
                    servers     = g.ToList(),
                })
                .OrderBy(z => z.zoneName)
                .ToList();

            return Results.Json(new
            {
                generatedAtUtc = DateTime.UtcNow,
                zoneCount      = zones.Count,
                serverCount    = servers.Count,
                totalPlayers   = servers.Sum(s => s.playerCount),
                zones,
            });
        });

        // ゾーンの計画的終了（drain）制御 API。zoneId は Register 時に払い出した GUID。
        // このバックエンドは drain 要求を記録し、対象を GetZone の割当候補から外す
        // （IsSelectable=false）。在席プレイヤーの退避は、この状態を取得する外部の
        // Zone プロセスまたは別実装の責務であり、この API 自体はプレイヤーを移動しない。
        app.MapPost("/api/zones/{zoneId}/drain", (string zoneId) =>
        {
            if (!zoneStore.TryGet(zoneId, out var entry))
                return Results.NotFound(new { ok = false, zoneId, error = "unknown zone id" });

            ZoneRegistryWriteResult result = zoneStore.SetDrain(zoneId, entry.Generation, entry.Revision, true, out ZoneRegistryEntry? updated);
            if (result == ZoneRegistryWriteResult.Stale) return Results.Conflict(new { ok = false, zoneId, error = "zone changed; retry" });
            if (result != ZoneRegistryWriteResult.Committed) return Results.NotFound(new { ok = false, zoneId, error = "unknown zone id" });
            Console.WriteLine($"Zone drain requested: name={updated!.ZoneName}, {updated.Ip}:{updated.Port} (id: {zoneId})");

            return Results.Json(new { ok = true, zoneId, zoneName = entry.ZoneName, draining = true });
        });

        // drain 指定の取り消し（誤操作時など）。まだ在席プレイヤーが居れば再び割当候補へ戻る。
        app.MapPost("/api/zones/{zoneId}/undrain", (string zoneId) =>
        {
            if (!zoneStore.TryGet(zoneId, out var entry))
                return Results.NotFound(new { ok = false, zoneId, error = "unknown zone id" });

            ZoneRegistryWriteResult result = zoneStore.SetDrain(zoneId, entry.Generation, entry.Revision, false, out ZoneRegistryEntry? updated);
            if (result == ZoneRegistryWriteResult.Stale) return Results.Conflict(new { ok = false, zoneId, error = "zone changed; retry" });
            if (result != ZoneRegistryWriteResult.Committed) return Results.NotFound(new { ok = false, zoneId, error = "unknown zone id" });
            Console.WriteLine($"Zone drain cancelled: name={updated!.ZoneName}, {updated.Ip}:{updated.Port} (id: {zoneId})");

            return Results.Json(new { ok = true, zoneId, zoneName = entry.ZoneName, draining = false });
        });

        // ゾーンサーバー本体・運用者がポーリングする drain 状態。
        app.MapGet("/api/zones/{zoneId}/drain", (string zoneId) =>
        {
            if (!zoneStore.TryGet(zoneId, out var entry))
                return Results.NotFound(new { zoneId, error = "unknown zone id" });

            return Results.Json(new
            {
                zoneId,
                zoneName    = entry.ZoneName,
                draining    = entry.DrainRequested,
                playerCount = entry.PlayerCount,
                online      = ZoneRegistry.IsOnline(entry),
            });
        });

        using var runtimeControl = Seamless.RuntimeOperations.PrivateRuntimeControl.StartFromEnvironment(app.Lifetime.StopApplication);
        app.Run();
    }
}

/// <summary>
/// TTL を超えて応答が無いゾーンをレジストリから取り除きます。
/// </summary>
/// <param name="zoneStore">対象のレジストリ。</param>
internal static class ZoneExpiry
{
    public static void Sweep(IZoneRegistryStore zoneStore)
    {
        int removed = zoneStore.SweepExpiredZones();
        if (removed == 0)
            return;

        ZoneManagerMetrics.ExpiredZones.Inc(removed);
        Console.WriteLine($"Expired zones removed: count={removed}");
    }
}

internal static class ZoneRegistry
{
    // ゾーンが生存とみなされる猶予。ハートビート（UpdateStatus）が 5 秒間隔なので余裕をもって 15 秒。
    public static readonly TimeSpan OnlineTtl = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 最終ハートビートからの経過時間が、ゾーンを稼働中とみなす猶予内かを判定します。
    /// </summary>
    /// <param name="e">処理対象のエントリ。</param>
    /// <returns>条件を満たす場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    public static bool IsOnline(ZoneRegistryEntry e) => e.ExpiresUtc > DateTime.UtcNow;

    /// <summary>
    /// GetZone の割当候補となり得るか（稼働中かつ drain 要求されていない）を判定します。
    /// drain 中インスタンスを除外することで、新規参加や、外部実装が退避時に GetZone で
    /// 再選択する処理では、別インスタンスが候補になります。
    /// </summary>
    /// <param name="e">処理対象のエントリ。</param>
    /// <returns>候補にできる場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    public static bool IsSelectable(ZoneRegistryEntry e) => IsOnline(e) && !e.DrainRequested;
}

internal sealed class ZoneRegistrationService : ZoneAndZoneManager.ZoneAndZoneManagerBase
{
    private readonly IZoneRegistryStore _zoneStore;
    private readonly ZoneRuntimeTopologyOptions _runtimeTopologyOptions;

    public ZoneRegistrationService(IZoneRegistryStore zoneStore, ZoneRuntimeTopologyOptions runtimeTopologyOptions)
    {
        _zoneStore = zoneStore;
        _runtimeTopologyOptions = runtimeTopologyOptions;
    }

    /// <summary>
    /// 呼び出し元の接続 IP と申告ポートを記録し、以後の状態更新に使う一意なゾーン ID を払い出します。
    /// </summary>
    /// <param name="request">受信したリクエスト。</param>
    /// <param name="context">呼び出しコンテキスト。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    public override Task<RegisterReply> Register(RegisterRequest request, ServerCallContext context)
    {
        var peerIp = ParseIpFromPeer(context.Peer);
        var ip = peerIp;
        var addressSource = "peer";
        // NAT/SSHトンネル越しの登録では peer IP（例: トンネル終端の内部アドレス）がGatewayから
        // 到達不能なことがあるため、ZoneServer が明示申告した advertise_host を優先する。
        if (request.HasAdvertiseHost && !string.IsNullOrWhiteSpace(request.AdvertiseHost))
        {
            if (!IPAddress.TryParse(request.AdvertiseHost, out var advertised))
            {
                Console.WriteLine($"Zone registration rejected: advertise_host is not a valid IP address: '{request.AdvertiseHost}'.");
                return Task.FromResult(new RegisterReply { Success = false });
            }
            ip = NormalizeIp(advertised.ToString());
            addressSource = "advertised";
        }
        var proposedZoneId = Guid.NewGuid().ToString("N");
        int? runtimeZoneId = request.HasRuntimeZoneId ? request.RuntimeZoneId : null;
        if (!_runtimeTopologyOptions.AcceptsRegistration(runtimeZoneId))
        {
            Console.WriteLine("Zone registration rejected: runtime ZoneId is required for multi-Gateway topology.");
            return Task.FromResult(new RegisterReply { Success = false });
        }
        ZoneRegistryWriteResult result;
        ZoneRegistryEntry? registered;
        try
        {
            if (runtimeZoneId.HasValue)
            {
                result = _zoneStore.RegisterRuntime(proposedZoneId, request.ZoneName, ip, request.Port,
                    runtimeZoneId.Value, ZoneRegistry.OnlineTtl, out registered);
            }
            else
            {
                // Redis Lua cjson の既定の数値精度（14桁）でも丸めずJSONのInt64として往復できる範囲で採番する。
                long generation = Random.Shared.NextInt64(1, InMemoryZoneRegistryStore.MaximumRuntimeGeneration);
                result = _zoneStore.Register(proposedZoneId, generation, request.ZoneName, ip, request.Port,
                    runtimeZoneId, ZoneRegistry.OnlineTtl, out registered);
            }
        }
        catch (ArgumentException)
        {
            return Task.FromResult(new RegisterReply { Success = false });
        }
        if (result != ZoneRegistryWriteResult.Committed || registered is null)
            return Task.FromResult(new RegisterReply { Success = false });
        ZoneManagerMetrics.RegisteredZones.Set(_zoneStore.GetSnapshot().Zones.Count);
        Console.WriteLine($"Zone registered: name={request.ZoneName}, runtime={runtimeZoneId?.ToString() ?? "legacy"}, {ip}:{request.Port} (id: {registered.ZoneId}, source={addressSource})");

        return Task.FromResult(new RegisterReply
        {
            Success = true,
            ZoneId = registered.ZoneId,
            ZoneGeneration = registered.Generation
        });
    }

    /// <summary>
    /// zone-id ヘッダーを優先して登録済みゾーンを特定し、互換用に呼び出し元 IP での照合へフォールバックします。
    /// </summary>
    /// <param name="request">受信したリクエスト。</param>
    /// <param name="context">呼び出しコンテキスト。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    public override Task<UpdateStatusReply> UpdateStatus(UpdateStatusRequest request, ServerCallContext context)
    {
        ZoneManagerMetrics.Heartbeats.Inc();
        var activeSessionIds = request.ActiveSessionIds
            .Where(sessionId => !string.IsNullOrWhiteSpace(sessionId))
            .ToHashSet(StringComparer.Ordinal);
        if (request.ActiveSessionIds.Count > 0 &&
            (activeSessionIds.Count != request.ActiveSessionIds.Count || activeSessionIds.Count != request.PlayerCount))
        {
            Console.WriteLine("UpdateStatus: active session snapshot is inconsistent with player-count.");
            return Task.FromResult(new UpdateStatusReply { Accepted = false });
        }

        // 複数ゾーンを同一ホスト（同一 IP）で動かせるよう、まず zone-id メタデータヘッダーで識別する。
        // ヘッダーが無い場合のみ、後方互換で caller IP 一致にフォールバックする。
        string? zoneId = context.RequestHeaders.GetValue("zone-id");
        string callerIp = ParseIpFromPeer(context.Peer);
        bool accepted = ZoneHeartbeat.TryApply(_zoneStore, zoneId, request.ZoneGeneration,
            callerIp, request.PlayerCount, ZoneRegistry.OnlineTtl, request.SnapshotSequence, activeSessionIds);
        if (!accepted)
            Console.WriteLine($"UpdateStatus rejected (zone-id='{zoneId}', generation={request.ZoneGeneration}, ip={callerIp}). Re-registration required.");
        return Task.FromResult(new UpdateStatusReply { Accepted = accepted });
    }

    /// <summary>
    /// gRPC の peer 文字列からポートと IPv6 の角括弧を取り除き、登録に使用するホスト部分だけを返します。
    /// </summary>
    /// <param name="peer">通信相手の peer。</param>
    /// <returns>処理結果。</returns>
    private static string ParseIpFromPeer(string peer)
    {
        var withoutPrefix = peer.Contains(':') ? peer[(peer.IndexOf(':') + 1)..] : peer;
        var lastColon = withoutPrefix.LastIndexOf(':');
        var ip = lastColon >= 0 ? withoutPrefix[..lastColon] : withoutPrefix;
        if (ip.StartsWith('[') && ip.EndsWith(']'))
            ip = ip[1..^1];
        return NormalizeIp(ip);
    }

    /// <summary>
    /// IPv4 射影 IPv6 アドレス（<c>::ffff:a.b.c.d</c>）を素の IPv4 表記へ正規化します。
    ///
    /// Kestrel はデュアルスタック待ち受け時、コンテナ/Pod からの接続元を射影表記で報告する。
    /// この文字列をそのままゾーンの接続先として配ると、Gateway 側の LiteNetLib が Linux 上で
    /// IPv6 エンドポイントとして解決し、V6ONLY ソケットからは射影アドレスへ送信できずに
    /// 接続要求がネットワークに一切出ない（ConnectionFailed のまま再試行し続ける）。
    /// ループバック（<c>::1</c>）等はそのまま返す。
    /// </summary>
    /// <param name="ip">解析済みのアドレス文字列。</param>
    /// <returns>正規化したアドレス文字列。解析できない場合は入力をそのまま返す。</returns>
    private static string NormalizeIp(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address))
            return ip;

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6)
            return address.MapToIPv4().ToString();

        return ip;
    }
}

internal sealed class GatewayQueryService : GatewayAndZoneManager.GatewayAndZoneManagerBase
{
    private readonly IZoneRegistryStore _zoneStore;

    public GatewayQueryService(IZoneRegistryStore zoneStore)
    {
        _zoneStore = zoneStore;
    }

    /// <summary>
    /// 指定名があればその稼働中ゾーンを返し、未指定なら除外条件を満たさない最少人数のゾーンを選びます。
    /// </summary>
    /// <param name="request">受信したリクエスト。</param>
    /// <param name="context">呼び出しコンテキスト。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    public override Task<GetZoneReply> GetZone(GetZoneRequest request, ServerCallContext context)
    {
        long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var excludedZoneIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var header in context.RequestHeaders)
            {
                if (string.Equals(header.Key, "excluded-zone-id", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(header.Value)) excludedZoneIds.Add(header.Value);
            }
            string sessionId = context.RequestHeaders.GetValue("session-id") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(sessionId)) sessionId = Guid.NewGuid().ToString("N");
            if (!TryReadQueryFence(context.RequestHeaders, out long ownerFence, out long queryVersion))
            {
                Console.WriteLine("GetZone rejected: invalid query fence metadata.");
                return Task.FromResult(new GetZoneReply { Found = false });
            }
            string excludedZoneName = request.ExcludedZoneName;
            var selection = new ZoneSelectionRequest(sessionId, ownerFence, queryVersion, request.PreferredZoneName,
                excludedZoneName, excludedZoneIds, TimeSpan.FromSeconds(15));
            ZoneRegistryWriteResult result = _zoneStore.SelectAndReserve(selection, out ZoneRegistryEntry? zone,
                out _);
            if (result != ZoneRegistryWriteResult.Committed || zone is null)
            {
                Console.WriteLine($"GetZone found no candidate: result={result}, preferred={request.PreferredZoneName}.");
                return Task.FromResult(new GetZoneReply { Found = false });
            }

            return Task.FromResult(ToReply(zone));
        }
        finally
        {
            double getZoneDuration = ZoneManagerMetrics.ElapsedSeconds(startTimestamp);
            ZoneManagerMetrics.GlobalLockWaitDuration.Observe(0);
            ZoneManagerMetrics.GetZoneDuration.Observe(getZoneDuration);
        }
    }

    /// <summary>
    /// セッションの割り当て予約だけを取り消します。新しい予約は作りません。
    ///
    /// <see cref="GetZone"/> でも同じ session-id の予約は消えますが、その直後に選んだゾーンへ
    /// 予約を取り直すため、取り消しには使えません（別ゾーンに TTL 分だけ幽霊の予約が残り、
    /// そのゾーンの実効人数が 1 人分多く見える）。
    /// </summary>
    /// <param name="request">対象セッションを含むリクエスト。</param>
    /// <param name="context">呼び出しコンテキスト。</param>
    /// <returns>取り消した予約の数を含む応答。</returns>
    public override Task<ReleaseZoneReply> ReleaseZone(ReleaseZoneRequest request, ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId))
            return Task.FromResult(new ReleaseZoneReply { Released = 0 });

        int released = ZoneReservationRelease.TryRelease(
            _zoneStore,
            request.SessionId,
            context.RequestHeaders.GetValue("ownership-fencing-token"),
            context.RequestHeaders.GetValue("zone-query-version")) ? 1 : 0;

        return Task.FromResult(new ReleaseZoneReply { Released = released });
    }

    /// <summary>
    /// 複数 Gateway が同じ Ghost topology を構築するため、runtime ZoneId を持つ生存ゾーンだけを返します。
    /// runtime ID が無い旧ゾーンは通常の割当 API では引き続き読めますが、分散 Ghost には載せません。
    /// </summary>
    public override Task<RuntimeZoneTopologyReply> GetRuntimeZoneTopology(RuntimeZoneTopologyRequest request, ServerCallContext context)
    {
        var reply = new RuntimeZoneTopologyReply();
        foreach (ZoneRegistryEntry entry in _zoneStore.GetSnapshot().Zones
                     .Where(ZoneRuntimeTopology.IsDistributedGhostEligible)
                     .OrderBy(entry => entry.RuntimeZoneId).ThenBy(entry => entry.ZoneId, StringComparer.Ordinal))
        {
            reply.Zones.Add(new RuntimeZoneTopologyEntry
            {
                ManagerZoneId = entry.ZoneId,
                RuntimeZoneId = entry.RuntimeZoneId!.Value,
                Generation = entry.Generation,
                ZoneName = entry.ZoneName,
                Ip = entry.Ip,
                Port = entry.Port,
                ExpiresUnixTimeMs = new DateTimeOffset(entry.ExpiresUtc).ToUnixTimeMilliseconds(),
            });
        }
        return Task.FromResult(reply);
    }

    private static bool TryReadQueryFence(Metadata headers, out long ownerFence, out long queryVersion)
        => ZoneQueryFenceMetadata.TryParse(
            headers.GetValue("ownership-fencing-token"),
            headers.GetValue("zone-query-version"),
            out ownerFence,
            out queryVersion);

    /// <summary>
    /// 除外名が空でない場合に限り、候補ゾーン名との完全一致を除外条件として扱います。
    /// </summary>
    /// <param name="zoneName">対象のゾーン名。</param>
    /// <param name="excludedZoneName">候補から除外するゾーン名。</param>
    /// <returns>条件を満たす場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    private static bool IsExcluded(string zoneName, string excludedZoneName)
        => !string.IsNullOrWhiteSpace(excludedZoneName) &&
           string.Equals(zoneName, excludedZoneName, StringComparison.Ordinal);

    /// <summary>
    /// レジストリ内部の情報から、Gateway が接続先として利用できる応答形式を組み立てます。
    /// </summary>
    /// <param name="id">対象を識別する ID。</param>
    /// <param name="entry">処理対象のエントリ。</param>
    /// <returns>処理結果。</returns>
    private static GetZoneReply ToReply(ZoneRegistryEntry entry)
    {
        return new GetZoneReply
        {
            Found = true,
            Zone  = new ZoneInfo
            {
                ZoneId   = entry.ZoneId,
                ZoneName = entry.ZoneName,
                Ip       = entry.Ip,
                Port     = entry.Port
            }
        };
    }
}
