using Seamless.LoadTest;

// 負荷試験ハーネスの入口。
// docs/performance-cost-investigation_20260901.md 8.5「最低負荷試験条件」を回し、
// SLO を満たす最大同時接続数（同 4 章の K）を求めるために使う。
if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine(LoadTestOptions.Usage);
    return 0;
}

LoadTestOptions options;
try
{
    options = LoadTestOptions.Parse(args);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(LoadTestOptions.Usage);
    return 2;
}

// Windows の既定のスリープ粒度は 15.6ms で、Bot とゾーン代役の 1ms ポーリングも
// 実際には 15.6ms 間隔になる。この粒度は**プロセスごと**なので、Gateway が上げていても
// ハーネス側は別に上げる必要がある。上げないと relay RTT に計測装置由来の遅れが乗る。
Seamless.Shared.WindowsTimerResolution.Result timerResolution =
    Seamless.Shared.WindowsTimerResolution.TryRaise();
Console.WriteLine($"タイマー粒度: {timerResolution}");

// **成功の戻り値は証拠にならない。** 実測値だけで判定する。
if (!timerResolution.IsFineGrained)
{
    Console.WriteLine(
        "[WARN] 待ちの粒度が上がっていません（実測 "
        + $"{timerResolution.MeasuredSleepMilliseconds:F2}ms > "
        + $"{Seamless.Shared.WindowsTimerResolution.AcceptableSleepMilliseconds:F1}ms）。");
    Console.WriteLine(
        "[WARN] この実行の relay RTT には計測器の床が乗ります。hop ごとに最大 15.6ms、"
        + "往復 4 hop で 60ms 前後。Gateway 側の数値として読まないこと。");
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    // Ctrl+C は「今の段で止めて結果を書き出す」の意味にする。プロセスは自分で畳む。
    eventArgs.Cancel = true;
    Console.WriteLine("中断要求を受け取りました。片付けています...");
    cancellation.Cancel();
};

Console.WriteLine($"シナリオ: {options.Scenario} / 入力 {options.InputHz}Hz / "
                  + $"{options.StartBots}→{options.MaxBots} bots（+{options.StepBots} ごと、1 段 {options.StepSeconds} 秒）");
Console.WriteLine($"出力先: {options.OutputDirectory}");
Console.WriteLine();

try
{
    var runner = new LoadTestRunner(options);
    LoadTestReport report = await runner.RunAsync(cancellation.Token);
    if (report.StoppedBySlo)
        return 1;

    // §D のレビュー指摘: gateway /metrics が取得できず判定不能で打ち切った場合は、
    // SLO 違反（終了コード 1）とは区別する。「合格」ではないので 0 でもない。
    if (report.StoppedByIndeterminateMetrics)
        return 4;

    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("負荷試験が失敗しました:");
    Console.Error.WriteLine(ex);
    return 3;
}
finally
{
    if (timerResolution.Raised)
        Seamless.Shared.WindowsTimerResolution.Release();
}
