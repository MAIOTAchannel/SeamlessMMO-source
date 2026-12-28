namespace Seamless.LoadTest;

/// <summary>負荷シナリオ。docs/performance-cost-investigation_20260901.md 8.5 の最低条件に対応する。</summary>
internal enum LoadScenario
{
    /// <summary>接続だけ維持し、ゲームプレイパケットを送らない。基準線の取得用。</summary>
    Idle,

    /// <summary>入力 Hz でゲームプレイパケットを送り続ける。通常のプレイ状態。</summary>
    Move,

    /// <summary>移動に加えて制御パケット（スキル使用・チャット）も混ぜる。</summary>
    Combat,

    /// <summary>全 Bot が短時間に一斉ログインする。Auth と Gateway の立ち上がりを見る。</summary>
    LoginBurst,

    /// <summary>移動しながら一定間隔で切断・再接続を繰り返す。</summary>
    Reconnect,

    /// <summary>移動しながら、ゾーン代役が一定間隔で在席者を隣のゾーンへ転送し続ける。</summary>
    ZoneTransfer,

    /// <summary>移動に加え、大インベントリ操作・ギルド操作・チャット・スキルなど高負荷なステート変更を多発させる（#21 対応）。</summary>
    HeavyState,
}

/// <summary>
/// 観測窓の途中で注入する障害。§8.3 の 5「Gateway crash、directory TTL を含む負荷・障害試験」に対応する。
/// </summary>
internal enum LoadFault
{
    /// <summary>注入しない。</summary>
    None,

    /// <summary>Gateway を落として同じポートで起動し直す。全セッションが切れ、復旧を待つ。</summary>
    GatewayRestart,

    /// <summary>ZoneManager を落として同じポートで起動し直す。registry はプロセス内なので再登録待ちになる。</summary>
    ZoneManagerRestart,

    /// <summary>ゾーン代役を 1 つ止める。TTL（15 秒）で registry から外れるまでを見る。</summary>
    ZoneDrop,

    /// <summary>
    /// Bot の送信元アドレスを一斉に変える（NAT リバインド）。<c>--net-loss 0</c> でも中継が要るため、
    /// このフォルトを指定すると中継を必ず挟む。
    /// </summary>
    NatRebind,
}

/// <summary>
/// コマンドライン引数。既定値は 8.5「最低負荷試験条件」に合わせてある。
/// </summary>
internal sealed class LoadTestOptions
{
    /// <summary>最初の段の Bot 数。</summary>
    public int StartBots { get; private set; } = 20;

    /// <summary>1 段ごとに増やす Bot 数。</summary>
    public int StepBots { get; private set; } = 20;

    /// <summary>これ以上は増やさない上限。</summary>
    public int MaxBots { get; private set; } = 200;

    /// <summary>1 段の観測時間（秒）。</summary>
    public int StepSeconds { get; private set; } = 60;

    /// <summary>Bot 1 体あたりのゲームプレイ送信 Hz。</summary>
    public double InputHz { get; private set; } = 30;

    /// <summary>実行するシナリオ。</summary>
    public LoadScenario Scenario { get; private set; } = LoadScenario.Move;

    /// <summary>起動する偽ゾーンの数。ゾーン間 Ghost 中継の負荷に効く。</summary>
    public int Zones { get; private set; } = 2;

    /// <summary>
    /// ハーネスの外で起動する実 ZoneServer の数。0 より大きいとゾーン代役を 1 つも立てず、
    /// この数だけ ZoneManager へ登録されるのを待ってから Bot を入れる。
    ///
    /// 代役はパケットを折り返すだけなので、tick・interest 再計算・physics cast といった
    /// ゾーン側の負荷はいっさい測れない。実 ZoneServer を繋いで初めてそれらが測れる。
    /// </summary>
    public int ExternalZones { get; private set; }

    /// <summary>実 ZoneServer の登録を待つか。</summary>
    public bool UsesExternalZones => ExternalZones > 0;

    /// <summary>外部の実 ZoneServer が /metrics を公開しているポート。段ごとに保存する。</summary>
    public int ExternalZoneMetricsPort { get; private set; } = 11000;

    /// <summary>
    /// ProgressServer の /metrics ポート。0 なら取得しない。
    /// この負荷試験のクラスタは ProgressServer を起動しないので、remote 構成の保存失敗
    /// （<c>progress_save_failures_total</c>）を見たいときだけ、別途立てた ProgressServer のポートを渡す。
    /// </summary>
    public int ProgressMetricsPort { get; private set; }

    /// <summary>
    /// Bot ⇄ Gateway 間に挟む中継で落とすデータグラムの割合（片方向・%）。
    /// 0 なら中継自体を挟まない。
    /// </summary>
    public double NetworkLossPercent { get; private set; }

    /// <summary>Bot ⇄ Gateway 間に挟む中継で加える片方向の遅延（ミリ秒）。0 なら加えない。</summary>
    public int NetworkLatencyMs { get; private set; }

    /// <summary>損失または遅延の注入が有効か。</summary>
    public bool NetworkImpairmentEnabled => NetworkLossPercent > 0 || NetworkLatencyMs > 0;

    /// <summary>各段の観測窓の途中で注入する障害。</summary>
    public LoadFault Fault { get; private set; } = LoadFault.None;

    /// <summary>障害を注入するか。</summary>
    public bool FaultInjectionEnabled => Fault != LoadFault.None;

    /// <summary>SLO 違反を検知しても段階を進め続けるか。</summary>
    public bool IgnoreSlo { get; private set; }

    /// <summary>結果 JSON と /metrics スナップショットの出力先。</summary>
    public string OutputDirectory { get; private set; } =
        Path.Combine(Path.GetTempPath(), $"seamless-loadtest-{DateTime.Now:yyyyMMdd-HHmmss}");

    /// <summary>
    /// 引数を解釈します。未知のオプションは例外にして、黙って既定値で走るのを防ぐ。
    /// </summary>
    /// <param name="args">コマンドライン引数。</param>
    /// <returns>解釈済みオプション。</returns>
    /// <exception cref="ArgumentException">未知のオプション、または値が不正な場合。</exception>
    public static LoadTestOptions Parse(string[] args)
    {
        var options = new LoadTestOptions();

        for (var i = 0; i < args.Length; i++)
        {
            string key = args[i];
            string Next()
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"{key} に値がありません。");

                return args[++i];
            }

            switch (key)
            {
                case "--start-bots":
                    options.StartBots = ParsePositive(key, Next());
                    break;
                case "--step-bots":
                    options.StepBots = ParsePositive(key, Next());
                    break;
                case "--max-bots":
                    options.MaxBots = ParsePositive(key, Next());
                    break;
                case "--step-seconds":
                    options.StepSeconds = ParsePositive(key, Next());
                    break;
                case "--input-hz":
                    options.InputHz = ParseRate(key, Next());
                    break;
                case "--zones":
                    options.Zones = ParsePositive(key, Next());
                    break;
                case "--external-zones":
                    options.ExternalZones = ParsePositive(key, Next());
                    break;
                case "--external-zone-metrics-port":
                    options.ExternalZoneMetricsPort = ParsePositive(key, Next());
                    break;
                case "--progress-metrics-port":
                    options.ProgressMetricsPort = ParsePositive(key, Next());
                    break;
                case "--scenario":
                    options.Scenario = Enum.Parse<LoadScenario>(Next(), ignoreCase: true);
                    break;
                case "--output":
                    options.OutputDirectory = Path.GetFullPath(Next());
                    break;
                case "--net-loss":
                    options.NetworkLossPercent = ParsePercent(key, Next());
                    break;
                case "--net-latency-ms":
                    options.NetworkLatencyMs = ParseNonNegative(key, Next());
                    break;
                case "--fault":
                    options.Fault = Enum.Parse<LoadFault>(Next().Replace("-", string.Empty), ignoreCase: true);
                    break;
                case "--ignore-slo":
                    options.IgnoreSlo = true;
                    break;
                default:
                    throw new ArgumentException($"未知のオプション: {key}");
            }
        }

        if (options.MaxBots < options.StartBots)
            throw new ArgumentException("--max-bots は --start-bots 以上にしてください。");

        // 代役と実ゾーンが混在すると、どちらの負荷を見ているのか分からなくなる。
        if (options.UsesExternalZones)
            options.Zones = 0;

        return options;
    }

    /// <summary>使い方を返します。</summary>
    /// <returns>ヘルプ文字列。</returns>
    public static string Usage =>
        """
        使い方: dotnet run --project backend/gateway/LoadTest -- [オプション]

          --scenario <name>      idle | move | combat | loginburst | reconnect | zonetransfer | heavystate （既定: move）
          --start-bots <n>       最初の段の Bot 数（既定: 20）
          --step-bots <n>        1 段ごとの増分（既定: 20）
          --max-bots <n>         上限（既定: 200）
          --step-seconds <n>     1 段の観測時間（既定: 60）
          --input-hz <n>         Bot 1 体の送信 Hz（既定: 30、1 未満も可、0 で送信しない）
          --zones <n>            起動する偽ゾーン数（既定: 2）
          --external-zones <n>   代役を立てず、外部で起動した実 ZoneServer が n 個
                                 登録されるのを待つ。ゾーン側の tick / physics を測るときに使う
          --output <dir>         結果の出力先（既定: 一時ディレクトリ）
          --net-loss <percent>   Bot ⇄ Gateway 間で落とすデータグラムの割合（片方向・既定: 0）
          --net-latency-ms <n>   Bot ⇄ Gateway 間に加える片方向の遅延（既定: 0）
          --fault <kind>         観測窓の途中で障害を注入する:
                                 none | gateway-restart | zonemanager-restart | zone-drop |
                                 nat-rebind（Bot の送信元アドレスを一斉に変える）（既定: none）
          --ignore-slo           SLO 違反でも最後まで増やし続ける
        """;

    /// <summary>
    /// 送信 Hz として解釈します。<c>NaN</c> は判定が常に false になり settle 計算が壊れ、
    /// <c>Infinity</c> は Bot の送信周期が 0 になってホットループへ入るため、どちらも弾く。
    /// </summary>
    /// <param name="key">オプション名。</param>
    /// <param name="value">値。</param>
    /// <returns>解釈した値。</returns>
    private static double ParseRate(string key, string value)
    {
        if (!double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double parsed)
            || !double.IsFinite(parsed) || parsed < 0)
        {
            throw new ArgumentException($"{key} には 0 以上の有限な数値を指定してください: {value}");
        }

        return parsed;
    }

    /// <summary>0〜100 の割合として解釈します。</summary>
    /// <param name="key">オプション名。</param>
    /// <param name="value">値。</param>
    /// <returns>解釈した値。</returns>
    private static double ParsePercent(string key, string value)
    {
        if (!double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double parsed)
            || !double.IsFinite(parsed) || parsed < 0 || parsed > 100)
        {
            throw new ArgumentException($"{key} には 0〜100 の数値を指定してください: {value}");
        }

        return parsed;
    }

    /// <summary>0 以上の整数として解釈します。</summary>
    /// <param name="key">オプション名。</param>
    /// <param name="value">値。</param>
    /// <returns>解釈した値。</returns>
    private static int ParseNonNegative(string key, string value)
    {
        if (!int.TryParse(value, out int parsed) || parsed < 0)
            throw new ArgumentException($"{key} には 0 以上の整数を指定してください: {value}");

        return parsed;
    }

    /// <summary>正の整数として解釈します。</summary>
    /// <param name="key">オプション名。</param>
    /// <param name="value">値。</param>
    /// <returns>解釈した値。</returns>
    private static int ParsePositive(string key, string value)
    {
        if (!int.TryParse(value, out int parsed) || parsed <= 0)
            throw new ArgumentException($"{key} には正の整数を指定してください: {value}");

        return parsed;
    }
}
