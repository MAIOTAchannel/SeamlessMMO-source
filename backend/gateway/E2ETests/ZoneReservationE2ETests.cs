using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading.Tasks;
using GatewayServer.ZoneManager.V1;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Xunit;
using Zone.ZoneManager.V1;

namespace Seamless.E2ETests;

/// <summary>
/// ZoneManager の割り当て予約に関する E2E。
///
/// <c>GetZone</c> は選んだゾーンへ 15 秒の予約を置き、実効人数に数える（同時に参加要求が来ても
/// 同じゾーンへ集中しないようにするため）。問題は取り消しで、以前は「session-id 付きの空の
/// <c>GetZone</c>」を取り消しに使っていた。あれは旧予約を消すが**その場で新しい予約を作る**ので、
/// 取り消しになっていなかった。専用の <c>ReleaseZone</c> が本当に取り消すことを確かめる。
/// </summary>
public class ZoneReservationE2ETests
{
    private const int OnlineTtlSeconds = 15;
    private const int NativeExpiredRetentionSeconds = 60;
    private const string ExpiredZonesCounter = "zonemanager_expired_zones_total";

    // TestCluster connects directly. The C# ZoneManager uses Kestrel even when launched through an executable override.
    private static bool UsesNativeZoneManager(HttpResponseMessage metrics) =>
        !string.Equals(metrics.Headers.Server.ToString(), "Kestrel", StringComparison.OrdinalIgnoreCase);

    private static (GrpcChannel Channel, T Client) CreateClient<T>(
        string address, Func<GrpcChannel, T> factory)
    {
        var channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
            HttpVersion = System.Net.HttpVersion.Version11,
            HttpVersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionExact,
        });

        return (channel, factory(channel));
    }

    [Fact]
    public async Task ReleaseZone_RemovesTheReservationInsteadOfMovingIt()
    {
        using var cluster = TestCluster.Start();

        var (zoneChannel, zoneClient) = CreateClient(
            cluster.ZoneManagerAddress, c => new ZoneAndZoneManager.ZoneAndZoneManagerClient(c));
        using (zoneChannel)
        {
            RegisterReply registered = await zoneClient.RegisterAsync(
                new RegisterRequest { ZoneName = "Zone_Reservation", Port = 10500, RuntimeZoneId = 200 });
            Assert.True(registered.Success, cluster.DumpAll());

            var (gatewayChannel, gatewayClient) = CreateClient(
                cluster.ZoneManagerAddress, c => new GatewayAndZoneManager.GatewayAndZoneManagerClient(c));
            using (gatewayChannel)
            {
                const string sessionId = "reservation-session";
                var headers = new Grpc.Core.Metadata { { "session-id", sessionId } };

                GetZoneReply assigned = await gatewayClient.GetZoneAsync(
                    new GetZoneRequest { PreferredZoneName = string.Empty, ExcludedZoneName = string.Empty },
                    headers);
                Assert.True(assigned.Found, cluster.DumpAll());

                // 予約が実際に置かれていることは、取り消せた件数で分かる。
                ReleaseZoneReply released = await gatewayClient.ReleaseZoneAsync(
                    new ReleaseZoneRequest { SessionId = sessionId });
                Assert.Equal(1, released.Released);

                // 2 度目は何も残っていない。ここが 1 のままなら、取り消しが別ゾーンへ
                // 予約を作り直している（修正前の GetZone を使った取り消しの症状）。
                ReleaseZoneReply again = await gatewayClient.ReleaseZoneAsync(
                    new ReleaseZoneRequest { SessionId = sessionId });
                Assert.Equal(0, again.Released);
            }
        }
    }

    [Fact]
    public async Task EmptyGetZone_LeavesAReservationBehind()
    {
        // 「なぜ GetZone を取り消しに使えないか」の記録。空の GetZone は旧予約を消したうえで
        // 選び直したゾーンへ予約を作る。取り消したつもりの後に 1 件残っているのがその証拠。
        using var cluster = TestCluster.Start();

        var (zoneChannel, zoneClient) = CreateClient(
            cluster.ZoneManagerAddress, c => new ZoneAndZoneManager.ZoneAndZoneManagerClient(c));
        using (zoneChannel)
        {
            RegisterReply registered = await zoneClient.RegisterAsync(
                new RegisterRequest { ZoneName = "Zone_Reservation", Port = 10501, RuntimeZoneId = 201 });
            Assert.True(registered.Success, cluster.DumpAll());

            var (gatewayChannel, gatewayClient) = CreateClient(
                cluster.ZoneManagerAddress, c => new GatewayAndZoneManager.GatewayAndZoneManagerClient(c));
            using (gatewayChannel)
            {
                const string sessionId = "get-zone-release-session";
                var headers = new Grpc.Core.Metadata { { "session-id", sessionId } };
                var empty = new GetZoneRequest { PreferredZoneName = string.Empty, ExcludedZoneName = string.Empty };

                Assert.True((await gatewayClient.GetZoneAsync(empty, headers)).Found, cluster.DumpAll());

                // 「取り消し」のつもりの 2 回目。
                await gatewayClient.GetZoneAsync(empty, headers);

                ReleaseZoneReply leftover = await gatewayClient.ReleaseZoneAsync(
                    new ReleaseZoneRequest { SessionId = sessionId });
                Assert.Equal(1, leftover.Released);
            }
        }
    }

    [Fact]
    public async Task ExpiredZones_AreExcludedFromAssignmentAfterOnlineTtl()
    {
        using var cluster = TestCluster.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string metricsAddress = $"{cluster.ZoneManagerAddress}/metrics";
        using var initialMetrics = await http.GetAsync(metricsAddress);
        initialMetrics.EnsureSuccessStatusCode();
        double expiredBefore = MetricValue(await initialMetrics.Content.ReadAsStringAsync(), ExpiredZonesCounter);
        Assert.True(expiredBefore >= 0, $"{ExpiredZonesCounter} is missing from /metrics.");

        const string zoneName = "Zone_Expiring";
        var (zoneChannel, zoneClient) = CreateClient(
            cluster.ZoneManagerAddress, c => new ZoneAndZoneManager.ZoneAndZoneManagerClient(c));
        using var zoneConnection = zoneChannel;
        RegisterReply registered = await zoneClient.RegisterAsync(
            new RegisterRequest { ZoneName = zoneName, Port = 10502, RuntimeZoneId = 202 });
        Assert.True(registered.Success, cluster.DumpAll());
        var onlineTime = Stopwatch.StartNew();

        var (gatewayChannel, gatewayClient) = CreateClient(
            cluster.ZoneManagerAddress, c => new GatewayAndZoneManager.GatewayAndZoneManagerClient(c));
        using var gatewayConnection = gatewayChannel;
        var request = new GetZoneRequest { PreferredZoneName = zoneName };
        GetZoneReply beforeExpiry = await gatewayClient.GetZoneAsync(request);
        Assert.True(beforeExpiry.Found, cluster.DumpAll());
        Assert.Equal(registered.ZoneId, beforeExpiry.Zone.ZoneId);

        // Leave 100 ms for timer resolution when sampling immediately after the online TTL.
        TimeSpan remaining = TimeSpan.FromSeconds(OnlineTtlSeconds + 0.1) - onlineTime.Elapsed;
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining);

        Assert.False((await gatewayClient.GetZoneAsync(request)).Found, cluster.DumpAll());
        if (UsesNativeZoneManager(initialMetrics))
            Assert.Equal(expiredBefore, MetricValue(await http.GetStringAsync(metricsAddress), ExpiredZonesCounter));
    }

    [Fact]
    public async Task ExpiredZones_AreSweptWithoutAnyoneCallingTheApi()
    {
        // 以前は TTL 切れの掃除が /api/zones ハンドラの中だけにあった。あれは開発用の制御パネル
        // しか叩かないので、本番では落ちたゾーンのレコードも expired_zones_total も動かなかった。
        // ここでは **/api/zones を一度も呼ばずに** 掃除が進むことを確かめる。
        using var cluster = TestCluster.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string metricsAddress = $"{cluster.ZoneManagerAddress}/metrics";
        using var initialMetrics = await http.GetAsync(metricsAddress);
        initialMetrics.EnsureSuccessStatusCode();
        string metrics = await initialMetrics.Content.ReadAsStringAsync();
        double expiredBefore = MetricValue(metrics, ExpiredZonesCounter);
        Assert.True(expiredBefore >= 0, $"{ExpiredZonesCounter} is missing from /metrics.");

        var (zoneChannel, zoneClient) = CreateClient(
            cluster.ZoneManagerAddress, c => new ZoneAndZoneManager.ZoneAndZoneManagerClient(c));
        using (zoneChannel)
        {
            RegisterReply registered = await zoneClient.RegisterAsync(
                new RegisterRequest { ZoneName = "Zone_Expiring", Port = 10502, RuntimeZoneId = 202 });
            Assert.True(registered.Success, cluster.DumpAll());
        }

        // C++ はオンライン TTL 後も同じ世代の復帰用に保持し、保持期間後の掃除でカウンターを増やす。
        // 掃除の周期はオンライン TTL の 1/3。観測にはポーリングとタイマー遅延のため 3 秒の余裕を持たせる。
        // 登録以降は /metrics だけを取得する。
        TimeSpan timeout = TimeSpan.FromSeconds(UsesNativeZoneManager(initialMetrics)
            ? OnlineTtlSeconds + NativeExpiredRetentionSeconds + OnlineTtlSeconds / 3 + 3
            : 40);
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            metrics = await http.GetStringAsync(metricsAddress);
            TimeSpan remaining = timeout - elapsed.Elapsed;
            if (MetricValue(metrics, ExpiredZonesCounter) >= expiredBefore + 1 || remaining <= TimeSpan.Zero)
                break;

            TimeSpan pollInterval = TimeSpan.FromSeconds(2);
            await Task.Delay(remaining < pollInterval ? remaining : pollInterval);
        }

        Assert.True(
            MetricValue(metrics, ExpiredZonesCounter) == expiredBefore + 1,
            "TTL 切れのゾーンが掃除されなかった。/metrics:" + Environment.NewLine + metrics);
        Assert.Equal(0, MetricValue(metrics, "zonemanager_registered_zones"));
    }

    /// <summary>Prometheus 形式のテキストから、ラベル無しの系列の値を読み取ります。</summary>
    /// <param name="metrics">/metrics の応答本文。</param>
    /// <param name="name">系列名。</param>
    /// <returns>見つかった値。無ければ -1。</returns>
    private static double MetricValue(string metrics, string name)
    {
        foreach (string line in metrics.Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith(name + " ", StringComparison.Ordinal))
                continue;

            if (double.TryParse(
                    trimmed[(name.Length + 1)..],
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double value))
            {
                return value;
            }
        }

        return -1;
    }

    [Fact]
    public async Task ReleaseZone_WithoutSessionId_IsANoOp()
    {
        using var cluster = TestCluster.Start();

        var (channel, client) = CreateClient(
            cluster.ZoneManagerAddress, c => new GatewayAndZoneManager.GatewayAndZoneManagerClient(c));
        using (channel)
        {
            ReleaseZoneReply reply = await client.ReleaseZoneAsync(
                new ReleaseZoneRequest { SessionId = string.Empty });
            Assert.Equal(0, reply.Released);
        }
    }
}
