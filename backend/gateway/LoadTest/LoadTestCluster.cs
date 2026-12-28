using System.Net.Http;
using System.Text.Json;
using Auth.V1;
using Grpc.Net.Client;
using Seamless.E2ETests;

namespace Seamless.LoadTest;

/// <summary>
/// 1 台のマシン上に Auth / ZoneManager / Gateway とゾーン代役を立てた負荷試験用クラスタ
/// （docs/performance-cost-investigation_20260901.md 5.4 の案 A）。
///
/// クラウドやラズパイを挟まないぶんネットワーク要因が入らないので、
/// 「この構成で何人まで捌けるか」の相対比較には向くが、本番の絶対値ではない。
/// Unity のゾーンサーバーは含まないため、ゾーン側のシミュレーション負荷も測れない。
/// </summary>
internal sealed class LoadTestCluster : IDisposable
{
    private readonly TestCluster _cluster;
    private readonly List<LoadZoneServer> _zones = new();
    private readonly GrpcChannel _authChannel;
    private LossyUdpRelay? _relay;

    private LoadTestCluster(TestCluster cluster, GrpcChannel authChannel, AuthService.AuthServiceClient authClient)
    {
        _cluster = cluster;
        _authChannel = authChannel;
        AuthClient = authClient;
    }

    /// <summary>
    /// Bot が接続する UDP ポート。損失・遅延を注入している場合は中継のポートを返すため、
    /// Bot 側のコードは注入の有無を意識しなくてよい。
    /// </summary>
    public int GatewayUdpPort => _relay?.Port ?? _cluster.GatewayUdpPort;

    /// <summary>損失・遅延を注入する中継。注入していない場合は <c>null</c>。</summary>
    public LossyUdpRelay? Relay => _relay;

    /// <summary>Gateway の /metrics ポート。</summary>
    public int GatewayMetricsPort => _cluster.GatewayMetricsPort;

    /// <summary>LiteNetLib の接続キー。</summary>
    public string ConnectionKey => _cluster.ConnectionKey;

    /// <summary>ZoneManager の HTTP アドレス。外部の実 ZoneServer へ渡す。</summary>
    public string ZoneManagerAddress => _cluster.ZoneManagerAddress;

    /// <summary>Gateway ⇔ Zone のサーバー間シークレット。外部の実 ZoneServer へ渡す。</summary>
    public string ServerSecret => _cluster.ServerSecret;

    /// <summary>全 Bot で共有する Auth クライアント。</summary>
    public AuthService.AuthServiceClient AuthClient { get; }

    /// <summary>Bot が最初に入るゾーン名。</summary>
    public string PrimaryZoneName => _zones.Count > 0 ? _zones[0].ZoneName : "Zone_Default";

    /// <summary>
    /// Bot 番号に対応する初期ゾーン名を返します。番号で振り分けることで、
    /// 2 個目以降のゾーン代役にも負荷が乗るようにします（全 Bot が同じゾーンへ入ると、
    /// ゾーン間の Ghost 中継も転送も一切発生せず、Gateway の一部経路しか測れない）。
    /// </summary>
    /// <param name="botIndex">Bot 番号（0 始まり）。</param>
    /// <returns>初期ゾーン名。</returns>
    public string ZoneNameForBot(int botIndex)
        => _zones.Count == 0 ? "Zone_Default" : _zones[botIndex % _zones.Count].ZoneName;

    /// <summary>
    /// 全ゾーン代役へ転送の追跡先を渡します。
    /// </summary>
    /// <param name="tracker">追跡先。</param>
    public void AttachTransferTracker(LoadTransferTracker tracker)
    {
        foreach (LoadZoneServer zone in _zones)
            zone.AttachTransferTracker(tracker);
    }

    /// <summary>
    /// 各ゾーンから「次のゾーン」へ、在席数に応じた件数の転送を要求します。
    /// 転送先を隣へ固定しているので、Bot は起動中ずっとゾーンを巡回することになる。
    /// </summary>
    /// <param name="fraction">1 回のティックで転送する在席者の割合（0〜1）。</param>
    /// <returns>要求した合計件数。</returns>
    public int DriveZoneTransfers(double fraction)
    {
        if (_zones.Count < 2)
            return 0;

        var requested = 0;
        for (var i = 0; i < _zones.Count; i++)
        {
            LoadZoneServer source = _zones[i];
            string target = _zones[(i + 1) % _zones.Count].ZoneName;
            int count = Math.Max(1, (int)(source.SessionCount * fraction));
            requested += source.RequestTransfers(count, target);
        }

        return requested;
    }

    /// <summary>ゾーン名ごとの現在の在席数（参加 - 離脱）を返します。</summary>
    /// <returns>ゾーン名 → 在席数。</returns>
    public Dictionary<string, int> SessionCountByZone()
    {
        var result = new Dictionary<string, int>(_zones.Count);
        foreach (LoadZoneServer zone in _zones)
            result[zone.ZoneName] = zone.SessionCount;

        return result;
    }

    /// <summary>起動しているゾーン代役。</summary>
    public IReadOnlyList<LoadZoneServer> Zones => _zones;

    /// <summary>
    /// クラスタとゾーン代役を起動します。
    /// </summary>
    /// <param name="zoneCount">起動するゾーン代役の数。</param>
    /// <param name="networkLossPercent">Bot ⇄ Gateway 間で落とすデータグラムの割合（片方向・%）。</param>
    /// <param name="networkLatencyMs">Bot ⇄ Gateway 間に加える片方向の遅延（ミリ秒）。</param>
    /// <returns>起動済みクラスタ。</returns>
    public static LoadTestCluster Start(
        int zoneCount,
        double networkLossPercent = 0,
        int networkLatencyMs = 0,
        bool forceRelay = false)
    {
        TestCluster cluster = TestCluster.Start();
        (GrpcChannel channel, AuthService.AuthServiceClient client) = cluster.CreateAuthClient();
        var loadCluster = new LoadTestCluster(cluster, channel, client);

        try
        {
            // NAT リバインドの注入は中継の後段ソケットを差し替えて行うので、損失も遅延も
            // 入れない実行でも中継そのものは必要になる。
            if (forceRelay || networkLossPercent > 0 || networkLatencyMs > 0)
            {
                loadCluster._relay = LossyUdpRelay.Start(
                    cluster.GatewayUdpPort, networkLossPercent, networkLatencyMs);
            }

            for (var i = 0; i < zoneCount; i++)
            {
                string zoneName = i == 0 ? "Zone_Default" : $"Zone_Load{i + 1}";
                loadCluster._zones.Add(LoadZoneServer.Start(
                    cluster.ZoneManagerAddress,
                    cluster.ConnectionKey,
                    cluster.ServerSecret,
                    zoneName,
                    zoneIntId: i + 1));
            }
        }
        catch (Exception)
        {
            loadCluster.Dispose();
            throw;
        }

        return loadCluster;
    }

    /// <summary>Gateway を落として同じポートで起動し直します。</summary>
    public void RestartGateway() => _cluster.RestartGateway();

    /// <summary>ZoneManager を落として同じポートで起動し直します。</summary>
    public void RestartZoneManager() => _cluster.RestartZoneManager();

    /// <summary>
    /// ゾーン代役を 1 つ止めます。ZoneManager の TTL（15 秒）で registry から外れるまでを観測できます。
    /// 止めたゾーンは戻しません（この試験では「欠けたまま運用が続くか」を見るため）。
    /// </summary>
    /// <returns>止めたゾーン名。止められるゾーンが無ければ空文字列。</returns>
    public string DropOneZone()
    {
        // 最後の 1 個は残す。全滅させると以降のログインが "No available zone." で弾かれ、
        // 見たいもの（欠けても運用が続くか）ではなく別の失敗を測ることになる。
        if (_zones.Count < 2)
            return string.Empty;

        LoadZoneServer dropped = _zones[^1];
        _zones.RemoveAt(_zones.Count - 1);
        string name = dropped.ZoneName;
        dropped.Dispose();
        return name;
    }

    /// <summary>
    /// ZoneManager に登録されているゾーンの数を返します。外部の実 ZoneServer を待つのに使います。
    /// </summary>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>登録数。取得に失敗した場合は 0。</returns>
    public async Task<int> CountRegisteredZonesAsync(CancellationToken cancellation)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string json = await http.GetStringAsync($"{ZoneManagerAddress}/api/zones", cancellation);

            // /api/zones はゾーン名でまとめたオブジェクトを返す（配列ではない）。
            // 欲しいのは「登録されているゾーンサーバーのプロセス数」なので serverCount を読む。
            // zoneCount はゾーン名の種類数なので、同名ゾーンを複数立てたときに数が合わない。
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("serverCount", out JsonElement serverCount)
                && serverCount.TryGetInt32(out int count)
                ? count
                : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>失敗時の診断用に 3 プロセスの出力をまとめます。</summary>
    /// <returns>整形済みの出力。</returns>
    public string DumpServerOutput() => _cluster.DumpAll();

    public void Dispose()
    {
        foreach (LoadZoneServer zone in _zones)
            zone.Dispose();

        _zones.Clear();
        _relay?.Dispose();
        _authChannel.Dispose();
        _cluster.Dispose();
    }
}
