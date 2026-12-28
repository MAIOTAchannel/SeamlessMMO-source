using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seamless.LoadTest;

/// <summary>
/// SLO のしきい値。docs/performance-cost-investigation_20260901.md 7 の初期値。
/// 実測が無いまま置いた暫定値なので、1 回目の計測後に必ず見直すこと。
/// </summary>
internal static class SloThresholds
{
    /// <summary>relay RTT の p95 上限（ミリ秒）。</summary>
    public const double RelayRttP95Ms = 120;

    /// <summary>relay RTT の p99 上限（ミリ秒）。</summary>
    public const double RelayRttP99Ms = 200;

    /// <summary>
    /// login E2E（Auth の Login RPC のみ）の p95 上限（ミリ秒）。§7 の「login E2E p95 1.5秒未満」。
    /// </summary>
    public const double LoginP95Ms = 1500;

    /// <summary>
    /// SessionHello 〜 受理までの p95 上限（ミリ秒）。login とは別経路（Gateway 側）の値なので
    /// 別しきい値を設けている。§7 に明示の数値が無いため、login と同じ 1.5 秒を暫定で流用する参考値。
    /// SLO 判定には使わず、違反があってもログにだけ残す（打ち切りの対象にしない）。
    /// </summary>
    public const double SessionP95ReferenceMs = 1500;

    /// <summary>§7 の「UDP packet loss 1%未満」。Gateway の LiteNetLib 統計の窓内差分で判定する。</summary>
    public const double UdpPacketLossRatio = 0.01;

    /// <summary>§7 の「zone transfer 成功率 99.5%以上」。ZoneTransfer シナリオでのみ判定する。</summary>
    public const double ZoneTransferSuccessRatio = 0.995;

    /// <summary>
    /// §7 の「ZoneServer は 30FPS を維持」。1 フレーム 33.3ms を超えたらシミュレーションが遅れる。
    /// 実 ZoneServer を繋いだ実行（<c>--external-zones</c>）でのみ判定する。ゾーン代役は
    /// シミュレーションをしないので、この値に意味が無い。
    /// </summary>
    public const double ZoneFrameBudgetSeconds = 1.0 / 30.0;

    /// <summary>
    /// ゾーンの平均フレーム間隔を判定するときの許容幅。
    ///
    /// ZoneServer は <c>Application.targetFrameRate = 30</c> で回っているので、健全なときの
    /// 平均フレーム間隔は予算 33.3ms を「わずかに上回る」ところへ張り付く。予算とそのまま
    /// 比較すると 20 bots でも違反になり、判定として使えない（実測で 200 bots が
    /// 33.4ms > 33.3ms の 0.1ms 差で違反と出た）。
    /// ペーシングの揺らぎだけを吸収し、実際の落ち込み（次の段は 35ms 台）は拾える幅として 5% を採る。
    /// </summary>
    public const double ZoneFrameBudgetTolerance = 1.05;

    /// <summary>
    /// 転送を失敗と確定するまでの待ち時間。Gateway 側の TransferReady 待ち（8 秒）より長くする。
    /// 短くすると、Gateway がまだ諦めていない転送を先にこちらが失敗として数えてしまう。
    /// </summary>
    public static readonly TimeSpan ZoneTransferTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// application-level probe loss の上限。通常実行で欠落した場合だけ判定する。
    /// movement snapshot の代役として Unreliable で送るため、意図的な network impairment 中は
    /// 欠落を許容して判定外にするが、これは §7 の UDP loss の代わりではない。
    /// </summary>
    public const double ApplicationProbeLossRatio = 0.01;
}

/// <summary>1 段分の結果。</summary>
/// <param name="Bots">その段の Bot 数。</param>
/// <param name="DurationSeconds">観測時間。</param>
/// <param name="RelayRtt">往復遅延。</param>
/// <param name="SessionLatency">セッション確立時間（参考値。SLO 判定には使わない）。</param>
/// <param name="LoginLatency">Auth Login RPC の所要時間（§7 の login SLO 判定対象）。</param>
/// <param name="RegisterLatency">Auth Register RPC の所要時間（参考値）。</param>
/// <param name="ProbesSentInWindow">その段の観測窓内で送った計測パケット数。</param>
/// <param name="ProbesReceivedInWindow">その段の観測窓内で戻ってきた計測パケット数。</param>
/// <param name="ApplicationProbeLossRatio">
/// 窓内で戻ってこなかった割合（application-level。§7 の UDP loss ではない）。
/// </param>
/// <param name="ApplicationProbeLossExcludedFromSlo">意図的な network impairment のため SLO 判定外か。</param>
/// <param name="UdpPacketLossExcludedFromSlo">
/// 意図的な network impairment のため §7 の UDP packet loss を SLO 判定外にしたか。
/// 注入した損失はそのまま統計に出るので、判定すると必ず違反になり K が常に 0 になる。
/// </param>
/// <param name="UdpPacketLossRatio">
/// 窓内の Gateway LiteNetLib 統計から算出した UDP packet loss（§7 の判定対象）。
/// </param>
/// <param name="DisconnectsCumulative">意図しない切断（実行開始からの累計）。</param>
/// <param name="DisconnectsInStep">
/// この段の増分（前段終了〜この段終了）。§B のレビュー指摘: 累計のまま 0 件超で違反にすると、
/// 一度でも切断が起きた以降の全段が違反扱いになり K が過小評価される。SLO 判定にはこちらを使う。
/// </param>
/// <param name="LoginFailuresCumulative">ログイン失敗（実行開始からの累計）。</param>
/// <param name="LoginFailuresInStep">この段の増分。SLO 判定にはこちらを使う。</param>
/// <param name="SessionFailuresCumulative">セッション確立失敗（実行開始からの累計）。</param>
/// <param name="SessionFailuresInStep">この段の増分。SLO 判定にはこちらを使う。</param>
/// <param name="RecoveryDuration">
/// 再接続を始めてからセッションが再受理されるまでの時間。Reconnect シナリオの意図的な入り直しと、
/// 障害注入からの復帰の両方がここに入る。**どちらもハーネス側の待ち時間は含まない**
/// （前者の 1 秒、後者の 0.5〜2.5 秒はいずれも計測開始より前）。
/// </param>
/// <param name="ReconnectAttemptsInStep">この段で試みた意図的な再接続の回数。</param>
/// <param name="ReconnectFailuresInStep">この段で失敗した再接続の回数。</param>
/// <param name="SessionsByZone">段の終了時点でのゾーン別在席数。全 Bot が 1 ゾーンへ寄っていないかの確認用。</param>
/// <param name="ZoneTransfersRequested">この段で要求したゾーン転送の件数。</param>
/// <param name="ZoneTransfersCompleted">そのうち完了した件数。</param>
/// <param name="ZoneTransfersTimedOut">期限内に完了しなかった件数。</param>
/// <param name="ZoneTransferDuration">要求から完了（転送元への離脱通知）までの時間。</param>
/// <param name="InjectedFault">この段で注入した障害。注入していなければ <c>None</c>。</param>
/// <param name="ControlPacketsSent">Bot が送った制御パケット数（累計）。シナリオが実際に動いたかの裏取り。</param>
/// <param name="ZoneEchoedPackets">ゾーン代役が折り返したパケット数（累計）。実ゾーン接続時は 0。</param>
/// <param name="ZoneEchoedBytes">同バイト数（累計）。</param>
/// <param name="RelayForwarded">損失注入リレーが通したデータグラム数。注入していなければ 0。</param>
/// <param name="RelayDropped">同じく落としたデータグラム数。指定した損失率が本当に効いたかの裏取り。</param>
/// <param name="GatewayLoopIntervalMeanMs">
/// Gateway のループ周回間隔の平均（この段の増分から算出）。負荷が Gateway に届いているかを、
/// RTT とは別の側から見るための値。取れなければ -1。
/// </param>
/// <param name="GatewayLoopWorkMeanMs">1 周回の作業時間の平均（同上）。取れなければ -1。</param>
/// <param name="GatewayCpuSecondsInStep">
/// この段で Gateway が使った CPU 秒。RTT が伸びたとき、それが Gateway の飽和なのか
/// ハーネス側なのかを切り分けるのに要る。取れなければ -1。
/// </param>
/// <param name="GatewayMetricsAvailable">Gateway の /metrics を取得できたか。</param>
/// <param name="FirstError">この段で最初に観測した失敗理由。空なら失敗なし。</param>
/// <param name="Judgement">
/// この段の SLO 判定（§D）。<see cref="LoadTestMeasurement.SloJudgement.Pass"/> のみが合格。
/// /metrics が取れず判定できなかった場合は <see cref="LoadTestMeasurement.SloJudgement.Indeterminate"/>
/// になり、合格とは区別される。
/// </param>
/// <param name="SloViolations">検出できた SLO 違反の一覧。Indeterminate では既知の違反が無くても空になる。</param>
internal sealed record StepResult(
    int Bots,
    int DurationSeconds,
    SampleSummary RelayRtt,
    SampleSummary SessionLatency,
    SampleSummary LoginLatency,
    SampleSummary RegisterLatency,
    long ProbesSentInWindow,
    long ProbesReceivedInWindow,
    double ApplicationProbeLossRatio,
    bool ApplicationProbeLossExcludedFromSlo,
    double UdpPacketLossRatio,
    bool UdpPacketLossExcludedFromSlo,
    long DisconnectsCumulative,
    long DisconnectsInStep,
    long LoginFailuresCumulative,
    long LoginFailuresInStep,
    long SessionFailuresCumulative,
    long SessionFailuresInStep,
    SampleSummary RecoveryDuration,
    long ReconnectAttemptsInStep,
    long ReconnectFailuresInStep,
    IReadOnlyDictionary<string, int> SessionsByZone,
    long ZoneTransfersRequested,
    long ZoneTransfersCompleted,
    long ZoneTransfersTimedOut,
    SampleSummary ZoneTransferDuration,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] LoadFault InjectedFault,
    long ControlPacketsSent,
    long ZoneEchoedPackets,
    long ZoneEchoedBytes,
    long RelayForwarded,
    long RelayDropped,
    double GatewayLoopIntervalMeanMs,
    double GatewayLoopWorkMeanMs,
    double GatewayCpuSecondsInStep,
    bool GatewayMetricsAvailable,
    string FirstError,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] LoadTestMeasurement.SloJudgement Judgement,
    IReadOnlyList<string> SloViolations);

/// <summary>試験全体の結果。</summary>
/// <param name="Scenario">シナリオ名。</param>
/// <param name="StartedAtUtc">開始時刻。</param>
/// <param name="InputHz">Bot 1 体の送信 Hz。</param>
/// <param name="Zones">ゾーン代役の数。</param>
/// <param name="NetworkLossPercent">注入した片方向 UDP loss（%）。</param>
/// <param name="NetworkLatencyMs">注入した片方向遅延（ms）。</param>
/// <param name="Fault">各段の観測窓の途中で注入した障害。</param>
/// <param name="Steps">各段の結果。</param>
/// <param name="MaxHealthyBots">SLO を満たした最大 Bot 数。8.5 の K に相当する。</param>
/// <param name="KIsLowerBound">
/// <c>true</c> の場合、<see cref="MaxHealthyBots"/> は MaxBots に達しただけの下限値であり
/// （"K &gt;= MaxHealthyBots"）、それ以上の余力があるかは確認できていない。
/// </param>
/// <param name="StoppedBySlo">既知の SLO 違反で打ち切ったか。</param>
/// <param name="StoppedByIndeterminateMetrics">
/// §D のレビュー指摘: 既知の違反は無いが Gateway /metrics が取得できず判定不能だったために
/// 打ち切ったか。<see cref="StoppedBySlo"/> とは別に区別する（「違反した」わけではない）。
/// </param>
internal sealed record LoadTestReport(
    string Scenario,
    DateTime StartedAtUtc,
    double InputHz,
    int Zones,
    double NetworkLossPercent,
    int NetworkLatencyMs,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] LoadFault Fault,
    IReadOnlyList<StepResult> Steps,
    int MaxHealthyBots,
    bool KIsLowerBound,
    bool StoppedBySlo,
    bool StoppedByIndeterminateMetrics);

/// <summary>
/// 段階的に Bot を増やしながら SLO を満たす上限（K）を探します。
/// </summary>
internal sealed class LoadTestRunner
{
    /// <summary>
    /// probe 送信を止めてから in-flight（送信済み・未応答）が解消するまで待つ時間。
    /// 観測窓の開始側・終了側の両方で同じ値を使い、境界の扱いを揃える。
    /// </summary>
    private static readonly TimeSpan ProbeDrainDelay = TimeSpan.FromSeconds(1);

    /// <summary>外部の実 ZoneServer の登録を待つ上限。Unity の起動とシーン読み込みは時間がかかる。</summary>
    private static readonly TimeSpan ExternalZoneWaitTimeout = TimeSpan.FromMinutes(3);

    /// <summary>ZoneTransfer シナリオで転送を仕掛ける間隔。</summary>
    private static readonly TimeSpan ZoneTransferTickInterval = TimeSpan.FromSeconds(2);

    /// <summary>1 ティックで転送する在席者の割合。</summary>
    private const double ZoneTransferFractionPerTick = 0.1;

    private readonly LoadTestOptions _options;
    private readonly LoadTransferTracker _transfers = new();

    // 実 ZoneServer を繋いだ実行でのみ埋まる。段ごとに取り直す。-1 は取得できなかったことを表す。
    private double _zoneFrameIntervalSeconds = -1;
    private double _zoneMeanFrameIntervalSeconds = -1;
    private long _zoneTicksAtWindowStart = -1;
    private long _zoneWindowStartTimestamp;

    /// <summary>窓開始時点の工程別累計時間（秒）。phase ラベル → 値。</summary>
    private readonly Dictionary<string, double> _zonePhaseSecondsAtWindowStart = new();

    /// <summary>窓を通してのフレーム 1 枚あたりの工程別時間（ミリ秒）。phase ラベル → 値。</summary>
    private readonly Dictionary<string, double> _zonePhaseMsPerFrame = new();

    /// <summary>窓終了時点の工程別累計時間（秒）の読み取りバッファ。</summary>
    private readonly Dictionary<string, double> _zonePhaseAtWindowEnd = new();

    /// <summary>窓開始時点の区間別累計時間（秒）。span ラベル → 値。</summary>
    private readonly Dictionary<string, double> _zoneSpanSecondsAtWindowStart = new();

    /// <summary>窓終了時点の区間別累計時間（秒）の読み取りバッファ。</summary>
    private readonly Dictionary<string, double> _zoneSpanAtWindowEnd = new();

    /// <summary>窓を通してのフレーム 1 枚あたりの区間別時間（ミリ秒）。span ラベル → 値。</summary>
    private readonly Dictionary<string, double> _zoneSpanMsPerFrame = new();

    /// <summary>窓開始時点のマネージドヒープ使用量（バイト）。</summary>
    private double _zoneHeapBytesAtWindowStart = -1;

    /// <summary>窓開始時点の gen0 GC 回数。</summary>
    private double _zoneGen0CollectionsAtWindowStart = -1;

    /// <summary>窓終了時点のマネージドヒープ使用量（バイト）。</summary>
    private double _zoneHeapBytesAtWindowEnd = -1;

    /// <summary>窓の中で起きた gen0 GC の回数。</summary>
    private double _zoneGen0CollectionsInWindow = -1;
    private double _zoneInterestRefreshSeconds = -1;

    /// <summary>ランナーを作ります。</summary>
    /// <param name="options">実行条件。</param>
    public LoadTestRunner(LoadTestOptions options) => _options = options;

    /// <summary>
    /// 試験を実行します。
    /// </summary>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>試験結果。</returns>
    public async Task<LoadTestReport> RunAsync(CancellationToken cancellation)
    {
        Directory.CreateDirectory(_options.OutputDirectory);
        string runId = DateTime.Now.ToString("HHmmss");

        Console.WriteLine($"クラスタを起動します（ゾーン代役 {_options.Zones} 個）...");
        using LoadTestCluster cluster = LoadTestCluster.Start(
            _options.Zones,
            _options.NetworkLossPercent,
            _options.NetworkLatencyMs,
            forceRelay: _options.Fault == LoadFault.NatRebind);
        if (_options.Fault == LoadFault.NatRebind)
            Console.WriteLine("  Bot ⇄ Gateway に中継を挟みます（送信元アドレスを差し替えるため）");
        if (_options.NetworkImpairmentEnabled)
        {
            Console.WriteLine(
                $"  Bot ⇄ Gateway に中継を挟みます: 損失 {_options.NetworkLossPercent}%（片方向） / "
                + $"遅延 +{_options.NetworkLatencyMs}ms（片方向）");
        }

        if (_options.UsesExternalZones)
        {
            Console.WriteLine();
            Console.WriteLine("  ゾーン代役は起動しません。実 ZoneServer を別プロセスで起動してください:");
            Console.WriteLine(
                "    ZoneServer.exe -batchmode -nographics -zoneName Zone_Default -zonePort 10000 -zoneIntId 1 \\");
            Console.WriteLine(
                $"      -zoneManagerAddress {cluster.ZoneManagerAddress} -metricsPort 11000");
            Console.WriteLine("    環境変数:");
            Console.WriteLine($"      GATEWAY_SERVER_SECRET={cluster.ServerSecret}");
            Console.WriteLine($"      GATEWAY_CONNECTION_KEY={cluster.ConnectionKey}");
            Console.WriteLine(
                $"  登録を {_options.ExternalZones} 個ぶん待ちます（{cluster.ZoneManagerAddress}/api/zones）...");
            Console.WriteLine();

            if (!await WaitForExternalZonesAsync(cluster, cancellation))
            {
                throw new InvalidOperationException(
                    $"実 ZoneServer の登録が {_options.ExternalZones} 個に達しませんでした。");
            }

            Console.WriteLine($"  実 ZoneServer {_options.ExternalZones} 個の登録を確認しました。");
        }

        if (_options.FaultInjectionEnabled)
        {
            Console.WriteLine(
                $"  各段の観測窓の 1/3 経過時点で {_options.Fault} を注入します。"
                + " Bot は予期しない切断から自動で入り直し、その成否と所要時間を記録します。");
        }

        Console.WriteLine(
            $"  gateway udp={cluster.GatewayUdpPort} metrics={cluster.GatewayMetricsPort} zone={cluster.PrimaryZoneName}");

        if (_options.Scenario == LoadScenario.ZoneTransfer)
        {
            if (_options.Zones < 2)
                throw new ArgumentException("zonetransfer シナリオには --zones 2 以上が必要です。");

            cluster.AttachTransferTracker(_transfers);
        }

        var counters = new LoadCounters();
        var bots = new List<LoadBot>();
        // Bot ごとにループを持たせず、1 本のティッカーから全員を駆動する
        // （Bot ごとの 1ms タイマーが 600 体で 1,200 本になり、ハーネス自身が重かった）。
        await using var ticker = new LoadBotTicker();
        using var botCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);

        var steps = new List<StepResult>();
        var maxHealthyBots = 0;
        var lastStepBots = 0;
        var stoppedBySlo = false;
        var stoppedByIndeterminateMetrics = false;
        // 「ここまで一度も躓いていない」ことを表す。ループが break したとき（Ctrl+C・打ち切り）と、
        // 合格しなかった段（違反・判定不能）が出たときに false になる。後者は --ignore-slo で
        // ループを続ける場合も同じで、K の確定と下限報告の両方をこの値で止める。
        // §C: DetermineK はこれを見て「最後まで自然に段を進められたか」を判定する
        // （MaxBots ちょうどへの到達では判定しない）。
        var ranToCompletion = true;

        try
        {
            for (int target = _options.StartBots; target <= _options.MaxBots; target += _options.StepBots)
            {
                if (cancellation.IsCancellationRequested)
                {
                    ranToCompletion = false;
                    break;
                }

                // §B: 段ごとの増分判定のため、増員の前に切断／ログイン失敗／セッション失敗の累計を控えておく。
                long disconnectsAtStepStart = counters.Disconnects;
                long loginFailuresAtStepStart = counters.LoginFailures;
                long sessionFailuresAtStepStart = counters.SessionFailures;
                long reconnectAttemptsAtStepStart = counters.ReconnectAttempts;
                long reconnectFailuresAtStepStart = counters.ReconnectFailures;

                // login / session は増員（AddBotsAsync）中にしか発生しないので、その値を
                // 消さないよう増員の "前" にリセットする。
                counters.ResetLoginAndSessionLatencies();
                // 再接続の所要時間も段ごとの値として出す。
                counters.RecoveryDuration.Reset();
                // 転送も同様。段をまたいだ転送はどちらの段にも数えない。
                _transfers.Reset();
                // FirstError は段ごとの値として出すため、増員の前に捨てる。
                counters.ResetFirstError();

                await AddBotsAsync(cluster, counters, bots, ticker, target, runId, botCancellation.Token);

                // §A の残課題（レビューで実測）: 窓の "終了" 側だけを静めても、"開始" 側に同じ
                // 境界問題が残る。増員（AddBotsAsync）中も既存 Bot は probe を送り続けているため、
                // 窓開始のスナップショットを取る瞬間には in-flight（送信済み・未応答）の probe が残る。
                // その応答は窓の内側で受信数に積まれる一方、送信は窓の外で数えられているので、
                // 受信数が送信数を上回る（実測: 30 bots / 20Hz で 送信 4700 / 受信 4732）。
                // 窓内 loss はクランプされるので負にはならないが、in-flight 件数
                // （≒ bots × Hz × RTT）ぶんの実 loss が 0 に埋もれてしまう。
                // 窓の終了側と同じ手順（pause → settle → drain）で開始側の境界も静める。
                counters.PauseProbeSending();
                long probesSentAtWindowStart;
                long probesReceivedAtWindowStart;
                GatewayMetricsSnapshot? windowStartMetrics;
                GatewayMetricsSnapshot? progressStartMetrics = null;
                try
                {
                    try
                    {
                        await Task.Delay(
                            LoadTestMeasurement.ComputeProbeSettleDelay(_options.InputHz) + ProbeDrainDelay,
                            cancellation);
                    }
                    catch (TaskCanceledException)
                    {
                        ranToCompletion = false;
                        break;
                    }

                    // relay RTT は境界を静めた "後" にリセットする。増員処理中に旧 Bot が出した
                    // サンプルも、drain 中に返ってきた窓外 probe の応答も、この段には混ぜない。
                    counters.ResetRelayRtt();

                    probesSentAtWindowStart = counters.ProbesSent;
                    probesReceivedAtWindowStart = counters.ProbesReceived;

                    // /metrics も送信が止まっている同じ瞬間に取り、UDP loss の窓を probe の窓と揃える
                    // （窓の終了側も pause 中に取得している）。
                    windowStartMetrics =
                        await GatewayMetricsSnapshot.FetchAsync(cluster.GatewayMetricsPort, cancellation);
                    if (_options.ProgressMetricsPort > 0)
                        progressStartMetrics =
                            await GatewayMetricsSnapshot.FetchAsync(_options.ProgressMetricsPort, cancellation);

                    // ゾーンのフレーム数もここで押さえる。窓の終わりとの差で平均フレーム間隔を出す。
                    if (_options.UsesExternalZones)
                        await CaptureZoneWindowStartAsync(cancellation);
                }
                finally
                {
                    counters.ResumeProbeSending();
                }

                Console.WriteLine($"[{target} bots] {_options.StepSeconds} 秒観測します...");
                try
                {
                    // 転送は観測窓の中だけで回す。窓の外（境界を静めている間）に仕掛けると、
                    // その転送の完了が次の段の集計へ混ざる。
                    if (_options.Scenario == LoadScenario.ZoneTransfer)
                        await DriveZoneTransfersAsync(cluster, TimeSpan.FromSeconds(_options.StepSeconds), cancellation);
                    else if (_options.FaultInjectionEnabled)
                        await RunWindowWithFaultAsync(cluster, TimeSpan.FromSeconds(_options.StepSeconds), cancellation);
                    else
                        await Task.Delay(TimeSpan.FromSeconds(_options.StepSeconds), cancellation);
                }
                catch (TaskCanceledException)
                {
                    ranToCompletion = false;
                    break;
                }

                // 窓の終わりに間に合わなかった転送を、失敗として確定させてから集計する。
                _transfers.SweepTimeouts(SloThresholds.ZoneTransferTimeout);

                // §A のレビュー指摘: 送信数を確定してから pause すると、その間に送られた probe の
                // "応答だけ" が受信数に混ざり、received > sent が起こり得る（loss が過小に出る）。
                // 順序を pause → settle 待ち → 送信数確定 → /metrics 取得 → drain → 受信数確定 に直す。
                counters.PauseProbeSending();
                try
                {
                    // PauseProbeSending は volatile フラグなので、全 Bot に伝わるまで最大 1 送信周期の
                    // ラグがある。送信数を確定する前にその周期ぶん待つ。
                    TimeSpan settleDelay = LoadTestMeasurement.ComputeProbeSettleDelay(_options.InputHz);
                    try
                    {
                        await Task.Delay(settleDelay, cancellation);
                    }
                    catch (TaskCanceledException)
                    {
                        ranToCompletion = false;
                        break;
                    }

                    // 観測窓はここで閉じる。Gateway の /metrics も probe 送信数もこの時点でスナップショットを取り、
                    // UDP loss と application loss を同じ窓で揃える。送信はまだ止まっているので、
                    // これ以降 probesSentAtWindowEnd が動くことはない。
                    long probesSentAtWindowEnd = counters.ProbesSent;
                    GatewayMetricsSnapshot? windowEndMetrics =
                        await GatewayMetricsSnapshot.FetchAsync(cluster.GatewayMetricsPort, cancellation);
                    GatewayMetricsSnapshot? progressEndMetrics = _options.ProgressMetricsPort > 0
                        ? await GatewayMetricsSnapshot.FetchAsync(_options.ProgressMetricsPort, cancellation)
                        : null;

                    // 実ゾーンを繋いでいるときは、ゾーン側の /metrics も同じ瞬間に残す。
                    // tick / interest / physics cast はここでしか取れない。
                    if (_options.UsesExternalZones)
                        await SaveExternalZoneMetricsAsync(target, cancellation);
                    if (windowEndMetrics != null)
                    {
                        await File.WriteAllTextAsync(
                            Path.Combine(_options.OutputDirectory, $"metrics-{target:D5}bots.txt"),
                            windowEndMetrics.RawText,
                            cancellation);
                    }

                    // 送信を止めたまま drain する。送り続けたまま待つと in-flight が解消せず、
                    // まだ返ってきていないだけの probe まで loss に数えてしまう。
                    try
                    {
                        await Task.Delay(ProbeDrainDelay, cancellation);
                    }
                    catch (TaskCanceledException)
                    {
                        ranToCompletion = false;
                        break;
                    }

                    long probesReceivedAtWindowEnd = counters.ProbesReceived;

                    StepResult step = Summarize(
                        target,
                        counters,
                        windowStartMetrics,
                        windowEndMetrics,
                        probesSentAtWindowStart,
                        probesSentAtWindowEnd,
                        probesReceivedAtWindowStart,
                        probesReceivedAtWindowEnd,
                        disconnectsAtStepStart,
                        loginFailuresAtStepStart,
                        sessionFailuresAtStepStart,
                        reconnectAttemptsAtStepStart,
                        reconnectFailuresAtStepStart,
                        cluster.SessionCountByZone(),
                        cluster);
                    steps.Add(step);
                    lastStepBots = target;
                    Print(step, windowStartMetrics, windowEndMetrics, progressStartMetrics, progressEndMetrics);

                    (maxHealthyBots, ranToCompletion, bool shouldStop, string? stopReason) =
                        LoadTestMeasurement.UpdateKState(
                            step.Judgement,
                            target,
                            maxHealthyBots,
                            ranToCompletion,
                            _options.IgnoreSlo);

                    if (shouldStop)
                    {
                        if (stopReason == "SloViolation")
                        {
                            stoppedBySlo = true;
                            Console.WriteLine("SLO 違反のため打ち切ります。");
                        }
                        else if (stopReason == "IndeterminateMetrics")
                        {
                            stoppedByIndeterminateMetrics = true;
                            Console.WriteLine(
                                "SLO 判定不能（gateway /metrics が取得できず UDP packet loss を評価できません）"
                                + "のため打ち切ります。--ignore-slo を付けると判定不能でも段階を進め続けます。");
                        }
                    }
                }
                finally
                {
                    counters.ResumeProbeSending();
                }

                if (stoppedBySlo || stoppedByIndeterminateMetrics)
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Ctrl+C は「今の段で止めて結果を書き出す」の意味（Program.cs / README）。
            // 個別の Task.Delay は TaskCanceledException を捕まえて break しているが、
            // AddBotsAsync の中の待ち合わせや /metrics スナップショットのファイル書き出しは
            // 素通しで抜けてしまい、report.json が書かれないまま終了コード 3 になっていた。
            // 中断はここで一括して受け、確定済みの段までを結果に残す。
            ranToCompletion = false;
        }
        finally
        {
            botCancellation.Cancel();

            // 駆動を先に外してから捨てる。ティッカーが回ったまま Dispose すると、
            // 停止済みの NetManager を触って毎ティック例外を記録し続ける。
            foreach (LoadBot bot in bots)
                ticker.Unregister(bot);

            foreach (LoadBot bot in bots)
                bot.Dispose();
        }

        LoadTestMeasurement.KResult kResult =
            LoadTestMeasurement.DetermineK(maxHealthyBots, lastStepBots, ranToCompletion);

        var report = new LoadTestReport(
            _options.Scenario.ToString(),
            DateTime.UtcNow,
            _options.InputHz,
            _options.Zones,
            _options.NetworkLossPercent,
            _options.NetworkLatencyMs,
            _options.Fault,
            steps,
            maxHealthyBots,
            kResult.IsLowerBound,
            stoppedBySlo,
            stoppedByIndeterminateMetrics);

        string reportPath = Path.Combine(_options.OutputDirectory, "report.json");
        var serializerOptions = new JsonSerializerOptions { WriteIndented = true };
        serializerOptions.Converters.Add(new JsonStringEnumConverter());
        await File.WriteAllTextAsync(
            reportPath,
            JsonSerializer.Serialize(report, serializerOptions),
            CancellationToken.None);

        Console.WriteLine();
        Console.WriteLine($"SLO を満たした最大 Bot 数（K）: {kResult.Display}");
        if (_options.FaultInjectionEnabled)
        {
            Console.WriteLine(
                $"  各段で {_options.Fault} を注入した条件での値です。切断は注入の結果なので判定外にし、"
                + "代わりに復帰の失敗を判定しています。注入なしの K とは直接比較できません。");
        }

        if (_options.NetworkImpairmentEnabled)
        {
            Console.WriteLine(
                $"  損失 {_options.NetworkLossPercent}% / 遅延 +{_options.NetworkLatencyMs}ms を注入した条件での値です。"
                + " 損失由来の 2 指標（application probe loss と §7 UDP packet loss）は判定外にしてあります"
                + "（注入した損失を系の欠陥として数えないため）。注入なしの K とは直接比較できません。");
        }

        if (kResult.IsLowerBound)
        {
            Console.WriteLine(
                "  最後まで自然に段を進められ、SLO 違反・判定不能は出ていません。まだ余力があるかは不明です。"
                + " より高い --max-bots で再計測してください。");
        }

        if (stoppedByIndeterminateMetrics)
        {
            Console.WriteLine(
                "  gateway /metrics が取得できず判定不能だったため打ち切りました（SLO 違反ではありません）。");
        }

        Console.WriteLine($"結果: {reportPath}");
        return report;
    }

    /// <summary>
    /// 外部の実 ZoneServer の /metrics を段ごとに保存します。取得できなくても実行は止めません。
    /// </summary>
    /// <param name="bots">その段の Bot 数。ファイル名に使います。</param>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>完了を表す Task。</returns>
    /// <summary>
    /// 観測窓の開始時点でゾーンの累計フレーム数を控えます。取得できなくても実行は止めません。
    /// </summary>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>完了を表す Task。</returns>
    private async Task CaptureZoneWindowStartAsync(CancellationToken cancellation)
    {
        _zoneTicksAtWindowStart = -1;

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string text = await http.GetStringAsync(
                $"http://127.0.0.1:{_options.ExternalZoneMetricsPort}/metrics", cancellation);
            _zoneWindowStartTimestamp = Stopwatch.GetTimestamp();
            _zoneTicksAtWindowStart = (long)ReadZoneMetric(text, "zoneserver_ticks_total");
            ReadZonePhaseTotals(text, _zonePhaseSecondsAtWindowStart);
            ReadZoneLabelledTotals(
                text, "zoneserver_frame_span_seconds_total{span=", _zoneSpanSecondsAtWindowStart);
            _zoneHeapBytesAtWindowStart = ReadZoneMetric(text, "zoneserver_gc_heap_bytes");
            _zoneGen0CollectionsAtWindowStart =
                ReadZoneMetric(text, "zoneserver_gc_collections_total{generation=\"0\"}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [WARN] zone /metrics（窓開始）を取得できませんでした: {ex.GetType().Name}");
        }
    }

    private async Task SaveExternalZoneMetricsAsync(int bots, CancellationToken cancellation)
    {
        _zoneFrameIntervalSeconds = -1;
        _zoneInterestRefreshSeconds = -1;
        _zoneMeanFrameIntervalSeconds = -1;

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string text = await http.GetStringAsync(
                $"http://127.0.0.1:{_options.ExternalZoneMetricsPort}/metrics", cancellation);
            string path = Path.Combine(_options.OutputDirectory, $"zone-metrics-{bots:D5}bots.txt");
            await File.WriteAllTextAsync(path, text, cancellation);
            Console.WriteLine($"  zone /metrics: {Path.GetFileName(path)} に保存");

            _zoneFrameIntervalSeconds = ReadZoneMetric(
                text, "zoneserver_frame_interval_seconds{stat=\"last\"}");
            _zoneInterestRefreshSeconds = ReadZoneMetric(
                text, "zoneserver_interest_refresh_duration_seconds");

            // 窓を通しての平均フレーム間隔。zoneserver_ticks_total は Server.Update から
            // 1 フレームに 1 回上がるので、フレーム数として使える。
            long ticksNow = (long)ReadZoneMetric(text, "zoneserver_ticks_total");
            long frames = ticksNow - _zoneTicksAtWindowStart;
            if (_zoneTicksAtWindowStart >= 0 && frames > 0)
            {
                double elapsedSeconds =
                    (Stopwatch.GetTimestamp() - _zoneWindowStartTimestamp) / (double)Stopwatch.Frequency;
                _zoneMeanFrameIntervalSeconds = elapsedSeconds / frames;

                // 工程ごとの累計も同じ窓で差を取り、フレーム 1 枚あたりへ落とす。
                // 「フレーム予算の残りが何なのか」はこれが無いと指せない。
                ReadZonePhaseTotals(text, _zonePhaseAtWindowEnd);
                _zonePhaseMsPerFrame.Clear();
                foreach (KeyValuePair<string, double> pair in _zonePhaseAtWindowEnd)
                {
                    _zonePhaseSecondsAtWindowStart.TryGetValue(pair.Key, out double before);
                    _zonePhaseMsPerFrame[pair.Key] = (pair.Value - before) / frames * 1000.0;
                }

                _zoneHeapBytesAtWindowEnd = ReadZoneMetric(text, "zoneserver_gc_heap_bytes");

                double gen0Now = ReadZoneMetric(text, "zoneserver_gc_collections_total{generation=\"0\"}");
                if (_zoneGen0CollectionsAtWindowStart >= 0 && gen0Now >= 0)
                    _zoneGen0CollectionsInWindow = gen0Now - _zoneGen0CollectionsAtWindowStart;

                ReadZoneLabelledTotals(
                    text, "zoneserver_frame_span_seconds_total{span=", _zoneSpanAtWindowEnd);
                _zoneSpanMsPerFrame.Clear();
                foreach (KeyValuePair<string, double> pair in _zoneSpanAtWindowEnd)
                {
                    _zoneSpanSecondsAtWindowStart.TryGetValue(pair.Key, out double before);
                    _zoneSpanMsPerFrame[pair.Key] = (pair.Value - before) / frames * 1000.0;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [WARN] zone /metrics を取得できませんでした: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// ゾーンの /metrics テキストから 1 系列の値を読みます。
    /// </summary>
    /// <param name="metrics">/metrics の応答本文。</param>
    /// <param name="seriesName">系列名（ラベルまで含めた完全一致の前半部分）。</param>
    /// <returns>読めた値。読めなければ -1。</returns>
    private static double ReadZoneMetric(string metrics, string seriesName)
    {
        foreach (string line in metrics.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#')
                continue;
            if (!trimmed.StartsWith(seriesName, StringComparison.Ordinal))
                continue;

            string value = trimmed[seriesName.Length..].Trim();
            if (double.TryParse(
                    value,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double parsed))
            {
                return parsed;
            }
        }

        return -1;
    }

    /// <summary>
    /// <c>zoneserver_frame_phase_seconds_total{phase="..."}</c> の全系列を読み取ります。
    /// </summary>
    /// <param name="metrics">/metrics の応答本文。</param>
    /// <param name="destination">読み取り結果の書き込み先。呼び出し時にクリアされます。</param>
    private static void ReadZonePhaseTotals(string metrics, Dictionary<string, double> destination)
        => ReadZoneLabelledTotals(metrics, "zoneserver_frame_phase_seconds_total{phase=", destination);

    /// <summary>
    /// <c>&lt;series&gt;{&lt;label&gt;="..."} &lt;value&gt;</c> 形式の系列をまとめて読み取ります。
    /// </summary>
    /// <param name="metrics">/metrics の応答本文。</param>
    /// <param name="seriesPrefix">系列名とラベル名まで（末尾の <c>="</c> の <c>"</c> は含めない）。</param>
    /// <param name="destination">読み取り結果の書き込み先。呼び出し時にクリアされます。</param>
    private static void ReadZoneLabelledTotals(
        string metrics, string seriesPrefix, Dictionary<string, double> destination)
    {
        string prefix = seriesPrefix + '"';
        destination.Clear();

        foreach (string line in metrics.Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            int labelEnd = trimmed.IndexOf('"', prefix.Length);
            if (labelEnd < 0)
                continue;
            int valueStart = trimmed.IndexOf(' ', labelEnd);
            if (valueStart < 0)
                continue;

            if (double.TryParse(
                    trimmed[(valueStart + 1)..].Trim(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double parsed))
            {
                destination[trimmed[prefix.Length..labelEnd]] = parsed;
            }
        }
    }

    /// <summary>
    /// 外部の実 ZoneServer が ZoneManager へ登録されるのを待ちます。
    /// </summary>
    /// <param name="cluster">対象クラスタ。</param>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>必要数に達したら <c>true</c>。</returns>
    private async Task<bool> WaitForExternalZonesAsync(LoadTestCluster cluster, CancellationToken cancellation)
    {
        DateTime deadline = DateTime.UtcNow + ExternalZoneWaitTimeout;
        var lastReported = -1;

        while (DateTime.UtcNow < deadline && !cancellation.IsCancellationRequested)
        {
            int registered = await cluster.CountRegisteredZonesAsync(cancellation);
            if (registered >= _options.ExternalZones)
                return true;

            if (registered != lastReported)
            {
                Console.WriteLine($"    登録済み {registered}/{_options.ExternalZones}...");
                lastReported = registered;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
        }

        return false;
    }

    /// <summary>
    /// 観測窓の中ほどで障害を 1 回注入し、残りの時間で復旧を観測します。
    /// 窓の外で注入すると、切断と復帰が集計の外側で起きてしまい何も測れません。
    /// </summary>
    /// <param name="cluster">対象クラスタ。</param>
    /// <param name="duration">観測時間。</param>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>完了を表す Task。</returns>
    private async Task RunWindowWithFaultAsync(
        LoadTestCluster cluster,
        TimeSpan duration,
        CancellationToken cancellation)
    {
        // 復旧の様子を見る時間を残すため、窓の 1/3 が過ぎた時点で注入する。
        TimeSpan beforeFault = duration / 3;
        await Task.Delay(beforeFault, cancellation);

        long faultTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        switch (_options.Fault)
        {
            case LoadFault.GatewayRestart:
                Console.WriteLine("  [障害注入] Gateway を再起動します。");
                cluster.RestartGateway();
                break;
            case LoadFault.ZoneManagerRestart:
                Console.WriteLine("  [障害注入] ZoneManager を再起動します。");
                cluster.RestartZoneManager();
                break;
            case LoadFault.NatRebind:
                int rebound = cluster.Relay?.RebindClientSockets() ?? 0;
                Console.WriteLine(
                    $"  [障害注入] {rebound} 体の送信元アドレスを変えました（NAT リバインド相当）。");
                break;
            case LoadFault.ZoneDrop:
                string dropped = cluster.DropOneZone();
                Console.WriteLine(
                    dropped.Length > 0
                        ? $"  [障害注入] ゾーン代役 {dropped} を停止しました（TTL で registry から外れるはず）。"
                        : "  [障害注入] 止められるゾーンがありません（--zones 2 以上が必要）。");
                break;
        }

        Console.WriteLine(
            $"  [障害注入] 所要 {System.Diagnostics.Stopwatch.GetElapsedTime(faultTimestamp).TotalMilliseconds:F0}ms。"
            + $"残り {(duration - beforeFault).TotalSeconds:F0} 秒で復旧を観測します。");

        await Task.Delay(duration - beforeFault, cancellation);
    }

    /// <summary>
    /// 観測時間のあいだ、一定間隔でゾーン転送を仕掛けます。
    /// </summary>
    /// <param name="cluster">対象クラスタ。</param>
    /// <param name="duration">回し続ける時間。</param>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>完了を表す Task。</returns>
    private async Task DriveZoneTransfersAsync(
        LoadTestCluster cluster,
        TimeSpan duration,
        CancellationToken cancellation)
    {
        DateTime deadline = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < deadline)
        {
            TimeSpan remaining = deadline - DateTime.UtcNow;
            await Task.Delay(remaining < ZoneTransferTickInterval ? remaining : ZoneTransferTickInterval, cancellation);

            // 期限切れの確定は毎ティック行う。ここでやらないと、失敗した転送が
            // 「まだ完了していないだけ」の状態で残り、次の要求も TryBegin で弾かれ続ける。
            _transfers.SweepTimeouts(SloThresholds.ZoneTransferTimeout);

            if (DateTime.UtcNow >= deadline)
                break;

            cluster.DriveZoneTransfers(ZoneTransferFractionPerTick);
        }
    }

    /// <summary>
    /// 目標数まで Bot を足し、接続できたものから負荷をかけ始めます。
    /// </summary>
    /// <param name="cluster">接続先。</param>
    /// <param name="counters">集計先。</param>
    /// <param name="bots">既存の Bot 一覧。</param>
    /// <param name="ticker">全 Bot を駆動する共有ティッカー。</param>
    /// <param name="target">目標 Bot 数。</param>
    /// <param name="runId">実行識別子。</param>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>完了を表す Task。</returns>
    private async Task AddBotsAsync(
        LoadTestCluster cluster,
        LoadCounters counters,
        List<LoadBot> bots,
        LoadBotTicker ticker,
        int target,
        string runId,
        CancellationToken cancellation)
    {
        var added = new List<LoadBot>();
        for (int index = bots.Count; index < target; index++)
        {
            var bot = new LoadBot(cluster, counters, index, runId);
            bots.Add(bot);
            added.Add(bot);

            // 駆動は接続より先に始める。受信イベントは PollEvents でしか届かないので、
            // ここで登録しないと ConnectAsync が接続完了を永久に待つ
            // （Bot ごとにポンプを持っていた頃は、コンストラクタから回り始めていた）。
            ticker.Register(bot);
        }

        // LoginBurst は一斉に、それ以外は少しずらして接続する。
        // ずらさないと Auth の PBKDF2 が同時多発して、そこだけがボトルネックに見える。
        if (_options.Scenario == LoadScenario.LoginBurst)
        {
            // 増分だけを一斉に入れると、20 bots ずつ増やす設定では「20 人同時ログイン」を
            // 何度も繰り返すだけで、段が進んでも同時ログイン数が増えない。
            // 既存 Bot もいったん落として、その段の全員（target 人）を同時にログインさせる。
            foreach (LoadBot bot in bots)
            {
                if (!added.Contains(bot))
                    bot.Disconnect();
            }

            // 入り直す既存 Bot は登録済み。Register を打つと Auth のレート制限に数えられる。
            await Task.WhenAll(bots.Select(bot => bot.ConnectAsync(cancellation, register: added.Contains(bot))));
        }
        else
        {
            foreach (LoadBot bot in added)
            {
                await bot.ConnectAsync(cancellation);
                await Task.Delay(20, cancellation);
            }
        }

        // 走行の開始は Bot 1 体につき 1 回だけ。LoginBurst で入り直した既存 Bot は、
        // 共有ティッカーが再接続後の peer をそのまま使うので起こし直さない。
        foreach (LoadBot bot in added)
        {
            bot.StartRun(
                _options.Scenario,
                _options.InputHz,
                cancellation,
                recoverFromUnexpectedDisconnect: _options.FaultInjectionEnabled,
                sendsRealMovement: _options.UsesExternalZones);
        }

        int connected = bots.Count(bot => bot.IsConnected);
        Console.WriteLine($"  接続済み {connected}/{bots.Count}");
    }

    /// <summary>
    /// 現在のカウンタから 1 段分の結果を作り、SLO 違反を判定します。
    /// </summary>
    /// <param name="bots">その段の Bot 数。</param>
    /// <param name="counters">集計元。</param>
    /// <param name="windowStartMetrics">観測窓の開始時に取得した Gateway /metrics。</param>
    /// <param name="windowEndMetrics">観測窓の終了時に取得した Gateway /metrics。</param>
    /// <param name="probesSentAtWindowStart">観測窓開始時点の累計送信 probe 数。</param>
    /// <param name="probesSentAtWindowEnd">観測窓終了時点（送信停止後）の累計送信 probe 数。</param>
    /// <param name="probesReceivedAtWindowStart">観測窓開始時点の累計受信 probe 数。</param>
    /// <param name="probesReceivedAtWindowEnd">drain 後の累計受信 probe 数。</param>
    /// <param name="disconnectsAtStepStart">この段の開始前（増員前）時点の累計切断数。</param>
    /// <param name="loginFailuresAtStepStart">この段の開始前時点の累計ログイン失敗数。</param>
    /// <param name="sessionFailuresAtStepStart">この段の開始前時点の累計セッション確立失敗数。</param>
    /// <param name="reconnectAttemptsAtStepStart">この段の開始前時点の累計再接続試行数。</param>
    /// <param name="reconnectFailuresAtStepStart">この段の開始前時点の累計再接続失敗数。</param>
    /// <param name="sessionsByZone">段の終了時点でのゾーン別在席数。</param>
    /// <returns>段の結果。</returns>
    private StepResult Summarize(
        int bots,
        LoadCounters counters,
        GatewayMetricsSnapshot? windowStartMetrics,
        GatewayMetricsSnapshot? windowEndMetrics,
        long probesSentAtWindowStart,
        long probesSentAtWindowEnd,
        long probesReceivedAtWindowStart,
        long probesReceivedAtWindowEnd,
        long disconnectsAtStepStart,
        long loginFailuresAtStepStart,
        long sessionFailuresAtStepStart,
        long reconnectAttemptsAtStepStart,
        long reconnectFailuresAtStepStart,
        IReadOnlyDictionary<string, int> sessionsByZone,
        LoadTestCluster cluster)
    {
        SampleSummary relay = counters.RelayRtt.Summarize();
        SampleSummary session = counters.SessionLatency.Summarize();
        SampleSummary login = counters.LoginLatency.Summarize();
        SampleSummary register = counters.RegisterLatency.Summarize();

        double applicationLoss = LoadTestMeasurement.ComputeWindowedProbeLossRatio(
            probesSentAtWindowStart, probesSentAtWindowEnd, probesReceivedAtWindowStart, probesReceivedAtWindowEnd);
        double udpLoss = LoadTestMeasurement.ComputeUdpPacketLossRatio(windowStartMetrics, windowEndMetrics);
        bool metricsAvailable = windowStartMetrics != null && windowEndMetrics != null;

        var violations = new List<string>();
        if (relay.Count > 0 && relay.P95 > SloThresholds.RelayRttP95Ms)
            violations.Add($"relay RTT p95 {relay.P95:F1}ms > {SloThresholds.RelayRttP95Ms}ms");

        if (relay.Count > 0 && relay.P99 > SloThresholds.RelayRttP99Ms)
            violations.Add($"relay RTT p99 {relay.P99:F1}ms > {SloThresholds.RelayRttP99Ms}ms");

        // §7 の login SLO は Login RPC 単体（Register を含まない）で判定する。
        if (login.Count > 0 && login.P95 > SloThresholds.LoginP95Ms)
            violations.Add($"login p95 {login.P95:F1}ms > {SloThresholds.LoginP95Ms}ms");

        // session（SessionHello〜受理）は login とは別経路の参考値。SLO 判定からは外し、
        // 打ち切りの理由にはしない（違反していてもログに残すだけ）。
        if (session.Count > 0 && session.P95 > SloThresholds.SessionP95ReferenceMs)
        {
            Console.WriteLine(
                $"  [参考] session p95 {session.P95:F1}ms が暫定しきい値 "
                + $"{SloThresholds.SessionP95ReferenceMs}ms を超えています（SLO 判定外）。");
        }

        // 注入した損失は「系の欠陥」ではないので、損失由来の 2 指標は同じ扱いにする。
        // 片方だけ判定すると、注入つきの実行が必ず違反になり K が常に 0 になる。
        bool excludeUdpLossFromSlo =
            !LoadTestMeasurement.ShouldJudgeUdpPacketLoss(_options.NetworkImpairmentEnabled);
        if (!excludeUdpLossFromSlo && metricsAvailable && udpLoss > SloThresholds.UdpPacketLossRatio)
            violations.Add($"UDP packet loss {udpLoss:P2} > {SloThresholds.UdpPacketLossRatio:P2}");

        // 実 ZoneServer は LoadProbe を知らないので折り返さない（あれは代役だけの仕掛け）。
        // 実ゾーンを繋いだ実行では probe loss が必ず 100% になるため、判定に使わない。
        bool excludeApplicationLossFromSlo =
            _options.UsesExternalZones
            || !LoadTestMeasurement.ShouldJudgeApplicationProbeLoss(_options.NetworkImpairmentEnabled);
        if (!excludeApplicationLossFromSlo &&
            applicationLoss > SloThresholds.ApplicationProbeLossRatio)
        {
            violations.Add(
                $"application probe loss {applicationLoss:P2} > {SloThresholds.ApplicationProbeLossRatio:P2}");
        }

        // §B のレビュー指摘: SessionFailures / LoginFailures / Disconnects は実行開始からの累計なので、
        // 累計を > 0 で判定すると一度でも切断が起きた以降の全段が違反扱いになり K が過小評価される。
        // 段ごとの増分（この段の開始前と終了時点の差分）で判定する。
        long sessionFailuresInStep = Math.Max(0, counters.SessionFailures - sessionFailuresAtStepStart);
        long loginFailuresInStep = Math.Max(0, counters.LoginFailures - loginFailuresAtStepStart);
        long disconnectsInStep = Math.Max(0, counters.Disconnects - disconnectsAtStepStart);

        if (sessionFailuresInStep > 0)
            violations.Add($"session failures {sessionFailuresInStep}（この段の増分）");

        if (loginFailuresInStep > 0)
            violations.Add($"login failures {loginFailuresInStep}（この段の増分）");

        // 障害注入中の切断は注入そのものの結果なので、判定するのは「復帰できたか」に切り替える。
        bool excludeDisconnectsFromSlo =
            !LoadTestMeasurement.ShouldJudgeDisconnects(_options.FaultInjectionEnabled);
        if (!excludeDisconnectsFromSlo && disconnectsInStep > 0)
            violations.Add($"disconnects {disconnectsInStep}（この段の増分）");

        long reconnectAttemptsInStep = Math.Max(0, counters.ReconnectAttempts - reconnectAttemptsAtStepStart);
        long reconnectFailuresInStep = Math.Max(0, counters.ReconnectFailures - reconnectFailuresAtStepStart);
        if (_options.FaultInjectionEnabled)
        {
            if (reconnectFailuresInStep > 0)
            {
                violations.Add(
                    $"復帰失敗 {reconnectFailuresInStep} 件 / 試行 {reconnectAttemptsInStep} 件"
                    + "（§7 の disconnect / recovery 成功率）");
            }
            else if (disconnectsInStep > 0 && reconnectAttemptsInStep == 0)
            {
                // 切れたのに復帰を試みてすらいない段は「合格」ではない。
                violations.Add($"切断 {disconnectsInStep} 件に対して復帰の試行が 0 件");
            }
        }

        // §7 の zone transfer 成功率。転送を仕掛けていない段では判定しない。
        if (_transfers.Requested > 0)
        {
            double successRatio = (double)_transfers.Completed / _transfers.Requested;
            if (successRatio < SloThresholds.ZoneTransferSuccessRatio)
            {
                violations.Add(
                    $"zone transfer 成功率 {successRatio:P2} < {SloThresholds.ZoneTransferSuccessRatio:P2}"
                    + $"（要求 {_transfers.Requested} / 完了 {_transfers.Completed}）");
            }
        }
        else if (_options.Scenario == LoadScenario.ZoneTransfer)
        {
            // 仕掛けたはずの転送が 1 件も記録されていない段は、合格ではなく異常。
            violations.Add("zone transfer が 1 件も要求されていない（シナリオが機能していない）");
        }

        // 1 件も往復できていない段は「速い」のではなく「動いていない」。
        // ただし実ゾーンを繋いだ実行では折り返しが無いので 0 件が正常。
        if (relay.Count == 0
            && !_options.UsesExternalZones
            && _options.Scenario is not (LoadScenario.Idle or LoadScenario.LoginBurst))
        {
            violations.Add("relay RTT のサンプルが 0 件（負荷が届いていない）");
        }

        // 実ゾーンを繋いでいるときは、ゾーン側のフレーム予算も判定する。
        // これが無いと「Gateway から見て何も問題が無い」だけで合格になり、ゾーンが 14FPS まで
        // 落ちていても気づけない（2026-09-06 に 240 bots で実際に起きた）。
        if (_options.UsesExternalZones && _zoneFrameIntervalSeconds > 0)
        {
            // 判定は「窓を通しての平均」で行う。stat="last" は 1 サンプルなので、
            // 30FPS を狙って回っているループでは予算の両側へ普通に振れる。実測で 200 bots が
            // 33.4ms で違反、280 bots が 33.1ms で合格と、負荷と逆の順序が出た。
            // 平均なら窓じゅうのフレームを漏れなく含むので、速いフレームに当たって見逃すこともない。
            double meanBudget = SloThresholds.ZoneFrameBudgetSeconds * SloThresholds.ZoneFrameBudgetTolerance;
            if (_zoneMeanFrameIntervalSeconds > meanBudget)
            {
                violations.Add(
                    $"ゾーンの平均フレーム間隔 {_zoneMeanFrameIntervalSeconds * 1000:F1}ms > "
                    + $"{meanBudget * 1000:F1}ms（30FPS の予算 "
                    + $"{SloThresholds.ZoneFrameBudgetSeconds * 1000:F1}ms ＋ 許容 "
                    + $"{(SloThresholds.ZoneFrameBudgetTolerance - 1) * 100:F0}%）");
            }
            else if (_zoneMeanFrameIntervalSeconds <= 0)
            {
                violations.Add("ゾーンの平均フレーム間隔を測れなかった（zoneserver_ticks_total を読めていない）");
            }

            // 1 つの工程だけで予算を超えているなら、そのフレームは確実に収まっていない。
            // 平均とは独立に効くので併せて判定する。
            if (_zoneInterestRefreshSeconds > SloThresholds.ZoneFrameBudgetSeconds)
            {
                violations.Add(
                    $"ゾーンの interest 再計算だけで {_zoneInterestRefreshSeconds * 1000:F1}ms"
                    + $" > フレーム予算 {SloThresholds.ZoneFrameBudgetSeconds * 1000:F1}ms");
            }
        }

        // §D のレビュー指摘: /metrics が取れず UDP loss を評価できていない段は「合格」ではなく
        // 「判定不能」として区別する。violations が 0 件でも Pass にはしない。
        LoadTestMeasurement.SloJudgement judgement =
            LoadTestMeasurement.DetermineSloJudgement(violations.Count, metricsAvailable);

        // RTT が伸びたとき、それが Gateway の飽和なのかハーネス側なのかを切り分けるための値。
        // 手で /metrics を読み比べないと分からない状態だったので report に載せる。
        double loopIntervalMeanMs = HistogramMeanMs(
            windowStartMetrics, windowEndMetrics, "gateway_loop_interval_seconds");
        double loopWorkMeanMs = HistogramMeanMs(
            windowStartMetrics, windowEndMetrics, "gateway_loop_work_duration_seconds");
        double gatewayCpuSecondsInStep = metricsAvailable
            ? Math.Max(0, windowEndMetrics!.SumExact("process_cpu_seconds_total")
                          - windowStartMetrics!.SumExact("process_cpu_seconds_total"))
            : -1;

        return new StepResult(
            bots,
            _options.StepSeconds,
            relay,
            session,
            login,
            register,
            Math.Max(0, probesSentAtWindowEnd - probesSentAtWindowStart),
            Math.Max(0, probesReceivedAtWindowEnd - probesReceivedAtWindowStart),
            applicationLoss,
            excludeApplicationLossFromSlo,
            udpLoss,
            excludeUdpLossFromSlo,
            counters.Disconnects,
            disconnectsInStep,
            counters.LoginFailures,
            loginFailuresInStep,
            counters.SessionFailures,
            sessionFailuresInStep,
            counters.RecoveryDuration.Summarize(),
            reconnectAttemptsInStep,
            reconnectFailuresInStep,
            sessionsByZone,
            _transfers.Requested,
            _transfers.Completed,
            _transfers.TimedOut,
            _transfers.Duration.Summarize(),
            _options.Fault,
            counters.ControlSent,
            cluster.Zones.Sum(zone => zone.EchoedPackets),
            cluster.Zones.Sum(zone => zone.EchoedBytes),
            cluster.Relay?.Forwarded ?? 0,
            cluster.Relay?.Dropped ?? 0,
            loopIntervalMeanMs,
            loopWorkMeanMs,
            gatewayCpuSecondsInStep,
            metricsAvailable,
            counters.FirstError,
            judgement,
            violations);
    }

    /// <summary>
    /// 2 つのスナップショットの差分から、ヒストグラムの平均をミリ秒で求めます。
    /// 累積値どうしの差なので、実行開始からの平均ではなくこの段の平均になる。
    /// </summary>
    /// <param name="before">段の開始時の /metrics。</param>
    /// <param name="after">段の終了時の /metrics。</param>
    /// <param name="metricName">ヒストグラムの系列名（_sum / _count を除いたもの）。</param>
    /// <returns>平均ミリ秒。取得できない、または件数が増えていない場合は -1。</returns>
    private static double HistogramMeanMs(
        GatewayMetricsSnapshot? before, GatewayMetricsSnapshot? after, string metricName)
    {
        if (before == null || after == null)
            return -1;

        double sum = after.SumExact(metricName + "_sum") - before.SumExact(metricName + "_sum");
        double count = after.SumExact(metricName + "_count") - before.SumExact(metricName + "_count");
        return count > 0 ? sum / count * 1000.0 : -1;
    }

    /// <summary>1 段分の結果を表示します。</summary>
    /// <param name="step">段の結果。</param>
    /// <param name="before">段の開始時の /metrics。</param>
    /// <param name="after">段の終了時の /metrics。</param>
    /// <param name="progressBefore">段の開始時の ProgressServer /metrics。未指定なら <c>null</c>。</param>
    /// <param name="progressAfter">段の終了時の ProgressServer /metrics。未指定なら <c>null</c>。</param>
    private void Print(
        StepResult step,
        GatewayMetricsSnapshot? before,
        GatewayMetricsSnapshot? after,
        GatewayMetricsSnapshot? progressBefore,
        GatewayMetricsSnapshot? progressAfter)
    {
        Console.WriteLine($"  relay RTT   {step.RelayRtt}");
        if (_options.UsesExternalZones && _zoneFrameIntervalSeconds > 0)
        {
            Console.WriteLine(
                $"  zone フレーム間隔 平均 {_zoneMeanFrameIntervalSeconds * 1000:F2}ms"
                + $" / last {_zoneFrameIntervalSeconds * 1000:F1}ms"
                + $"（予算 {SloThresholds.ZoneFrameBudgetSeconds * 1000:F1}ms） / "
                + $"interest 再計算 {_zoneInterestRefreshSeconds * 1000:F2}ms");

            if (_zonePhaseMsPerFrame.Count > 0)
            {
                // 工程の合計とフレーム間隔の差が「まだ計器が入っていない部分」。
                // 内訳を出す目的からするとこの残差こそが読みどころなので、必ず並べて出す。
                double accounted = _zonePhaseMsPerFrame.Values.Sum();
                string phases = string.Join(
                    " / ",
                    _zonePhaseMsPerFrame
                        .OrderByDescending(pair => pair.Value)
                        .Select(pair => $"{pair.Key} {pair.Value:F2}ms"));
                Console.WriteLine($"  zone フレーム内訳 {phases}");
                Console.WriteLine(
                    $"  zone 計測済み合計 {accounted:F2}ms / 残差 "
                    + $"{_zoneMeanFrameIntervalSeconds * 1000 - accounted:F2}ms");

                // 区間は工程を入れ子に含むので、工程の合計とは足さずに引き算で読む。
                // 「区間 − その中の工程」が計器の無い MonoBehaviour、
                // 「フレーム間隔 − 区間の合計」が Unity 自身の処理と 30FPS 待ち。
                if (_zoneSpanMsPerFrame.Count > 0)
                {
                    // update / between_update_and_lateupdate / lateupdate は
                    // update_to_lateupdate の内訳なので、合計には入れない（二重に数えてしまう）。
                    _zoneSpanMsPerFrame.TryGetValue("update_to_lateupdate", out double scriptSpan);
                    _zoneSpanMsPerFrame.TryGetValue("fixedupdate", out double fixedSpan);
                    double spanTotal = scriptSpan + fixedSpan;
                    string spans = string.Join(
                        " / ",
                        _zoneSpanMsPerFrame
                            .OrderByDescending(pair => pair.Value)
                            .Select(pair => $"{pair.Key} {pair.Value:F2}ms"));
                    Console.WriteLine($"  zone スクリプト区間 {spans}");
                    Console.WriteLine(
                        $"  zone 区間内の未計測 {spanTotal - accounted:F2}ms / 区間外"
                        + $"（Unity 自身＋30FPS 待ち） {_zoneMeanFrameIntervalSeconds * 1000 - spanTotal:F2}ms");
                }

                if (_zoneGen0CollectionsInWindow >= 0)
                {
                    // GC はどの工程にも計上されない。区間の中で工程が説明できていないとき、
                    // まず疑うのがここ。窓内の gen0 回収がフレーム数に対して少なければ GC ではない。
                    Console.WriteLine(
                        $"  zone GC gen0 回収 {_zoneGen0CollectionsInWindow:F0} 回（窓内） / "
                        + $"ヒープ {_zoneHeapBytesAtWindowEnd / 1024 / 1024:F1} MiB"
                        + $"（窓開始 {_zoneHeapBytesAtWindowStart / 1024 / 1024:F1} MiB）");
                }
            }
        }

        if (step.GatewayLoopIntervalMeanMs >= 0)
        {
            Console.WriteLine(
                $"  gateway ループ 周回間隔 平均 {step.GatewayLoopIntervalMeanMs:F2}ms / "
                + $"1 周回の作業 平均 {step.GatewayLoopWorkMeanMs:F3}ms / "
                + $"CPU {step.GatewayCpuSecondsInStep:F1}秒");
        }

        if (step.RelayForwarded + step.RelayDropped > 0)
        {
            double dropRatio = (double)step.RelayDropped / (step.RelayForwarded + step.RelayDropped);
            Console.WriteLine(
                $"  損失注入リレー 通過 {step.RelayForwarded} / 破棄 {step.RelayDropped}"
                + $"（実効 {dropRatio:P2}）");
        }
        Console.WriteLine($"  login       {step.LoginLatency}");
        Console.WriteLine($"  session（参考） {step.SessionLatency}");
        Console.WriteLine(
            $"  probe loss（application-level） {step.ApplicationProbeLossRatio:P2}"
            + $"（送信 {step.ProbesSentInWindow} / 受信 {step.ProbesReceivedInWindow}、この段の窓内）"
            + (step.ApplicationProbeLossExcludedFromSlo
                ? _options.UsesExternalZones
                    ? " [実 ZoneServer は LoadProbe を折り返さないため SLO 判定外]"
                    : " [意図的な network impairment 中のため SLO 判定外]"
                : string.Empty));
        Console.WriteLine(
            step.GatewayMetricsAvailable
                ? $"  UDP packet loss（§7）        {step.UdpPacketLossRatio:P2}"
                    + (step.UdpPacketLossExcludedFromSlo
                        ? " [意図的な network impairment 中のため SLO 判定外]"
                        : string.Empty)
                : "  UDP packet loss（§7）        取得できず（gateway /metrics 未取得）");
        Console.WriteLine(
            $"  切断 {step.DisconnectsInStep}（累計 {step.DisconnectsCumulative}）"
            + (step.InjectedFault != LoadFault.None ? " [障害注入中のため SLO 判定外]" : string.Empty)
            + $" / ログイン失敗 {step.LoginFailuresInStep}（累計 {step.LoginFailuresCumulative}） / "
            + $"セッション失敗 {step.SessionFailuresInStep}（累計 {step.SessionFailuresCumulative}）");

        if (step.ReconnectAttemptsInStep > 0)
        {
            Console.WriteLine(
                $"  再接続 {step.ReconnectAttemptsInStep} 回中 失敗 {step.ReconnectFailuresInStep} 回"
                + $"（成功率 {1.0 - (double)step.ReconnectFailuresInStep / step.ReconnectAttemptsInStep:P2}）");
            Console.WriteLine($"  復旧時間（再接続開始→セッション再受理） {step.RecoveryDuration}");
        }

        if (step.ZoneTransfersRequested > 0)
        {
            Console.WriteLine(
                $"  ゾーン転送 要求 {step.ZoneTransfersRequested} / 完了 {step.ZoneTransfersCompleted} / "
                + $"期限切れ {step.ZoneTransfersTimedOut}"
                + $"（成功率 {(double)step.ZoneTransfersCompleted / step.ZoneTransfersRequested:P2}）");
            Console.WriteLine($"  転送所要時間 {step.ZoneTransferDuration}");
        }

        // 全 Bot が 1 ゾーンへ寄っていると、ゾーン間の中継も転送も測れていないことになる。
        if (step.SessionsByZone.Count > 0)
        {
            Console.WriteLine(
                "  ゾーン別在席 "
                + string.Join(" / ", step.SessionsByZone.Select(pair => $"{pair.Key}={pair.Value}")));
        }

        if (after == null)
        {
            Console.WriteLine("  gateway /metrics: 取得できず");
        }
        else
        {
            Console.WriteLine(
                $"  gateway /metrics: 系列 {after.SeriesCount} 件、"
                + $"sessions={after.Sum("gateway_client_sessions"):F0}");
        }

        // 進行データの保存失敗は、本番（remote 構成）では ProgressServer の指標を見る。
        // Gateway の gateway_progress_save_failures_total は Legacy 経路でしか増えないので使わない。
        if (_options.ProgressMetricsPort <= 0)
        {
            Console.WriteLine("  progress保存失敗: 計測対象外（--progress-metrics-port 未指定）");
        }
        else if (progressAfter == null)
        {
            Console.WriteLine($"  progress /metrics: 取得できず（port {_options.ProgressMetricsPort}）");
        }
        else
        {
            // 開始側が取れていない、または ProgressServer の再起動でカウンタが戻った場合、増分は信用できない。
            const string failureMetric = "progress_save_failures_total";
            double failuresBefore = progressBefore?.SumExact(failureMetric) ?? double.NaN;
            double failuresAfter = progressAfter.SumExact(failureMetric);
            Console.WriteLine(
                double.IsNaN(failuresBefore) || failuresAfter < failuresBefore
                    ? $"  progress保存失敗: 算出不能（開始側が未取得、またはカウンタが減少。{failureMetric}）"
                    : $"  progress保存失敗 +{failuresAfter - failuresBefore:F0}（{failureMetric}）");
        }

        if (step.FirstError.Length > 0)
            Console.WriteLine($"  この段の最初の失敗: {step.FirstError}");

        Console.WriteLine(step.Judgement switch
        {
            LoadTestMeasurement.SloJudgement.Pass => "  SLO: 合格",
            LoadTestMeasurement.SloJudgement.Violation =>
                "  SLO: 違反 → " + string.Join(" / ", step.SloViolations),
            LoadTestMeasurement.SloJudgement.Indeterminate =>
                "  SLO: 判定不能（gateway /metrics が取得できず UDP packet loss を評価できません。合格ではありません）",
            _ => throw new InvalidOperationException($"未知の SLO 判定: {step.Judgement}"),
        });
    }
}
