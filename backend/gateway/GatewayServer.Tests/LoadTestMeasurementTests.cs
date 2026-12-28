using Seamless.LoadTest;

namespace GatewayServer.Tests;

/// <summary>
/// 負荷試験ハーネスの測定窓・SLO 判定ロジックのテスト。
/// レビュー指摘（docs/observability-metrics_20260903.md 対応）の再発防止用。
/// </summary>
public sealed class LoadTestMeasurementTests
{
    [Fact]
    public void FirstErrorState_Reset_ClearsSourceForNextStepResult()
    {
        var firstError = new FirstErrorState();

        Assert.True(firstError.TryRecordError("前段だけの失敗"));
        Assert.Equal("前段だけの失敗", firstError.FirstError);

        // LoadTestRunner は段の開始時に ResetFirstError() を呼び、StepResult.FirstError へ
        // この FirstError をそのまま渡す。後段で失敗が無ければ、前段の理由は残らない。
        firstError.ResetFirstError();
        string nextStepResultFirstError = firstError.FirstError;

        Assert.Empty(nextStepResultFirstError);
    }

    [Fact]
    public void FirstErrorState_ConcurrentErrors_OnlyOneCallerWinsCas()
    {
        const int workerCount = 8;
        var firstError = new FirstErrorState();
        string[] messages = Enumerable.Range(0, workerCount)
            .Select(index => $"同時エラー-{index}")
            .ToArray();
        var recorded = new bool[workerCount];
        using var ready = new CountdownEvent(workerCount);
        using var start = new ManualResetEventSlim(false);
        Thread[] workers = Enumerable.Range(0, workerCount)
            .Select(index => new Thread(() =>
            {
                ready.Signal();
                start.Wait();
                recorded[index] = firstError.TryRecordError(messages[index]);
            }))
            .ToArray();

        foreach (Thread worker in workers)
            worker.Start();

        try
        {
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)), "全ワーカーが競合開始点へ到達しなかった。");
            start.Set();

            foreach (Thread worker in workers)
                Assert.True(worker.Join(TimeSpan.FromSeconds(5)), "エラー記録ワーカーが終了しなかった。");
        }
        finally
        {
            start.Set();
            foreach (Thread worker in workers)
            {
                if (worker.IsAlive)
                    worker.Join(TimeSpan.FromSeconds(5));
            }
        }

        int winnerIndex = Assert.Single(
            Enumerable.Range(0, workerCount), index => recorded[index]);
        Assert.Equal(messages[winnerIndex], firstError.FirstError);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ShouldJudgeApplicationProbeLoss_ExcludesOnlyIntentionalImpairment(
        bool impairmentEnabled,
        bool expected)
    {
        Assert.Equal(
            expected,
            LoadTestMeasurement.ShouldJudgeApplicationProbeLoss(impairmentEnabled));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ShouldJudgeUdpPacketLoss_ExcludesOnlyIntentionalImpairment(
        bool impairmentEnabled,
        bool expected)
    {
        Assert.Equal(
            expected,
            LoadTestMeasurement.ShouldJudgeUdpPacketLoss(impairmentEnabled));
    }

    [Fact]
    public void 損失由来の2指標は同じ条件で判定外になる()
    {
        // 片方だけ判定外にすると、--net-loss を付けた実行が必ず SLO 違反になり
        // K が常に 0 になる。注入した損失を系の欠陥として数えないという扱いは、
        // application probe loss と §7 UDP packet loss で揃っている必要がある。
        foreach (bool impairmentEnabled in new[] { false, true })
        {
            Assert.Equal(
                LoadTestMeasurement.ShouldJudgeApplicationProbeLoss(impairmentEnabled),
                LoadTestMeasurement.ShouldJudgeUdpPacketLoss(impairmentEnabled));
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ShouldJudgeDisconnects_ExcludesOnlyInjectedFaults(
        bool faultInjectionEnabled,
        bool expected)
    {
        Assert.Equal(
            expected,
            LoadTestMeasurement.ShouldJudgeDisconnects(faultInjectionEnabled));
    }

    // ---- ComputeUdpPacketLossRatio ----

    [Fact]
    public void ComputeUdpPacketLossRatio_UsesWindowDeltaNotCumulativeTotal()
    {
        // 前段まででロスが 100 件、送信が 900 件（cumulative loss 11%）でも、
        // この段の窓内では追加ロス 0 件・追加送信 100 件なら窓内ロスは 0%であるべき。
        GatewayMetricsSnapshot before = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 100\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 900\n");
        GatewayMetricsSnapshot after = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 100\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 1000\n");

        double loss = LoadTestMeasurement.ComputeUdpPacketLossRatio(before, after);

        Assert.Equal(0, loss);
    }

    [Fact]
    public void ComputeUdpPacketLossRatio_ComputesRatioFromWindowDelta()
    {
        GatewayMetricsSnapshot before = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 0\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 0\n");
        GatewayMetricsSnapshot after = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 5\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 100\n");

        double loss = LoadTestMeasurement.ComputeUdpPacketLossRatio(before, after);

        Assert.Equal(0.05, loss, precision: 6);
    }

    [Fact]
    public void ComputeUdpPacketLossRatio_DoesNotConflatePercentSeriesWithRawSeries()
    {
        // "gateway_litenetlib_packet_loss" は "..._percent" の前方一致にもなるため、
        // 完全一致（SumExact）で区別できていることを確認する。
        GatewayMetricsSnapshot before = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 0\n"
            + "gateway_litenetlib_packet_loss_percent{socket=\"client\"} 0\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 0\n");
        GatewayMetricsSnapshot after = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 1\n"
            + "gateway_litenetlib_packet_loss_percent{socket=\"client\"} 999\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 100\n");

        double loss = LoadTestMeasurement.ComputeUdpPacketLossRatio(before, after);

        Assert.Equal(0.01, loss, precision: 6);
    }

    [Fact]
    public void ComputeUdpPacketLossRatio_IgnoresOtherSocket()
    {
        // zone ソケットのロスが増えても、client ソケットのロス判定には影響しない。
        GatewayMetricsSnapshot before = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 0\n"
            + "gateway_litenetlib_packet_loss{socket=\"zone\"} 0\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 0\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"zone\"} 0\n");
        GatewayMetricsSnapshot after = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 0\n"
            + "gateway_litenetlib_packet_loss{socket=\"zone\"} 50\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 100\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"zone\"} 50\n");

        double loss = LoadTestMeasurement.ComputeUdpPacketLossRatio(before, after);

        Assert.Equal(0, loss);
    }

    [Fact]
    public void ComputeUdpPacketLossRatio_ReturnsZeroWhenSnapshotMissing()
    {
        GatewayMetricsSnapshot after = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 5\n");

        Assert.Equal(0, LoadTestMeasurement.ComputeUdpPacketLossRatio(null, after));
        Assert.Equal(0, LoadTestMeasurement.ComputeUdpPacketLossRatio(after, null));
    }

    [Fact]
    public void ComputeUdpPacketLossRatio_DividesBySentNotReceived()
    {
        // Gateway の client ソケットはスナップショット配信で送信数が受信数を大きく上回る。
        // 受信数を分母にすると実際より大きな loss を報告してしまうため、
        // LiteNetLib の定義どおり送信数を分母にしていることを固定する。
        GatewayMetricsSnapshot before = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 0\n"
            + "gateway_litenetlib_packets{direction=\"in\",socket=\"client\"} 0\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 0\n");
        GatewayMetricsSnapshot after = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 10\n"
            + "gateway_litenetlib_packets{direction=\"in\",socket=\"client\"} 100\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 1000\n");

        double loss = LoadTestMeasurement.ComputeUdpPacketLossRatio(before, after);

        Assert.Equal(0.01, loss, precision: 6);
    }

    [Fact]
    public void ComputeUdpPacketLossRatio_ClampsToOneWhenLossExceedsSent()
    {
        // カウンタのリセットや取得タイミングのずれで loss > sent になっても 100%を超えない。
        GatewayMetricsSnapshot before = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 0\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 0\n");
        GatewayMetricsSnapshot after = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 50\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 10\n");

        Assert.Equal(1.0, LoadTestMeasurement.ComputeUdpPacketLossRatio(before, after), precision: 6);
    }

    [Fact]
    public void ComputeUdpPacketLossRatio_ReturnsZeroWhenNothingSentInWindow()
    {
        GatewayMetricsSnapshot before = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 7\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 500\n");

        Assert.Equal(0, LoadTestMeasurement.ComputeUdpPacketLossRatio(before, before));
    }

    // ---- ComputeWindowedProbeLossRatio ----

    [Fact]
    public void ComputeWindowedProbeLossRatio_DilutesAreAvoidedByUsingWindowOnly()
    {
        // 全段累計では 1000 送信 / 990 受信 = 1%ロスに見えても、
        // この段の窓内だけを見れば 100 送信 / 80 受信 = 20%ロスであるべき。
        double loss = LoadTestMeasurement.ComputeWindowedProbeLossRatio(
            sentAtWindowStart: 900,
            sentAtWindowEnd: 1000,
            receivedAtWindowStart: 910, // 前段の遅延応答を含み、窓開始時点で先行している
            receivedAtWindowEnd: 990);

        Assert.Equal(0.20, loss, precision: 6);
    }

    [Fact]
    public void ComputeWindowedProbeLossRatio_ClampsReceivedToSentInWindow()
    {
        // 前段の遅延応答がこの段の窓内で届くと receivedDelta > sentDelta になり得るが、
        // マイナスの loss（100%超の受信）として扱ってはいけない。
        double loss = LoadTestMeasurement.ComputeWindowedProbeLossRatio(
            sentAtWindowStart: 100,
            sentAtWindowEnd: 150,
            receivedAtWindowStart: 100,
            receivedAtWindowEnd: 160);

        Assert.Equal(0, loss);
    }

    [Fact]
    public void ComputeWindowedProbeLossRatio_ReturnsZeroWhenNothingSentInWindow()
    {
        double loss = LoadTestMeasurement.ComputeWindowedProbeLossRatio(500, 500, 480, 480);

        Assert.Equal(0, loss);
    }

    [Fact]
    public void ComputeWindowedProbeLossRatio_AllLostIsFullRatio()
    {
        double loss = LoadTestMeasurement.ComputeWindowedProbeLossRatio(0, 100, 0, 0);

        Assert.Equal(1.0, loss, precision: 6);
    }

    // ---- DetermineK ----

    [Fact]
    public void DetermineK_StoppedBySlo_IsExactValue()
    {
        // SLO 違反で打ち切った場合、ループは自然終了していない（ranToCompletion: false）。
        LoadTestMeasurement.KResult result = LoadTestMeasurement.DetermineK(
            maxHealthyBots: 180, lastStepBots: 180, ranToCompletion: false);

        Assert.False(result.IsLowerBound);
        Assert.Equal(180, result.Value);
        Assert.Equal("K = 180", result.Display);
    }

    [Fact]
    public void DetermineK_ReachedMaxBotsWithoutViolation_IsLowerBound()
    {
        // MaxBots まで一度も SLO 違反・判定不能が出ず、ループが自然終了した場合、
        // K = MaxBots ではなく「そこまでは確認できた」という下限（K >= MaxBots）として扱う。
        LoadTestMeasurement.KResult result = LoadTestMeasurement.DetermineK(
            maxHealthyBots: 200, lastStepBots: 200, ranToCompletion: true);

        Assert.True(result.IsLowerBound);
        Assert.Equal(200, result.Value);
        Assert.Equal("K >= 200", result.Display);
    }

    [Fact]
    public void DetermineK_StoppedEarlyByUserWithoutHittingMaxBots_IsExactValue()
    {
        // Ctrl+C 等、途中で打ち切った場合は ranToCompletion が false になるので確定値。
        LoadTestMeasurement.KResult result = LoadTestMeasurement.DetermineK(
            maxHealthyBots: 120, lastStepBots: 120, ranToCompletion: false);

        Assert.False(result.IsLowerBound);
        Assert.Equal("K = 120", result.Display);
    }

    [Fact]
    public void DetermineK_NoHealthyStepAtAll_IsExactZero()
    {
        LoadTestMeasurement.KResult result = LoadTestMeasurement.DetermineK(
            maxHealthyBots: 0, lastStepBots: 0, ranToCompletion: false);

        Assert.False(result.IsLowerBound);
        Assert.Equal(0, result.Value);
    }

    [Fact]
    public void DetermineK_StepBotsDoesNotDivideMaxBots_LastStepHealthy_IsLowerBound()
    {
        // §C のレビュー指摘の再発防止: start 10 / step 20 / max 100 のような組み合わせでは
        // 最終段が 90 で終わり、MaxBots(100) には届かない。以前は
        // "maxHealthyBots >= maxBots" で判定していたため、この場合に誤って確定値
        // （K = 90）として報告されていた。最後に実行した段（90）と比較する現在の方式なら、
        // 90 までしか試していないことを正しく下限として報告できる。
        LoadTestMeasurement.KResult result = LoadTestMeasurement.DetermineK(
            maxHealthyBots: 90, lastStepBots: 90, ranToCompletion: true);

        Assert.True(result.IsLowerBound);
        Assert.Equal(90, result.Value);
        Assert.Equal("K >= 90", result.Display);
    }

    [Fact]
    public void DetermineK_LastStepUnhealthyButRanToCompletion_IsExactValue()
    {
        // --ignore-slo 実行時、最終段だけ違反していて健全な最大値がそれより前の段だった場合、
        // ループ自体は最後まで進んでいても「最終段＝健全な最大値」ではないので確定値として扱う。
        LoadTestMeasurement.KResult result = LoadTestMeasurement.DetermineK(
            maxHealthyBots: 160, lastStepBots: 200, ranToCompletion: true);

        Assert.False(result.IsLowerBound);
        Assert.Equal("K = 160", result.Display);
    }

    // ---- DetermineSloJudgement ----

    [Fact]
    public void DetermineSloJudgement_NoViolationsAndMetricsAvailable_IsPass()
    {
        Assert.Equal(
            LoadTestMeasurement.SloJudgement.Pass,
            LoadTestMeasurement.DetermineSloJudgement(violationCount: 0, metricsAvailable: true));
    }

    [Fact]
    public void DetermineSloJudgement_HasViolations_IsViolationRegardlessOfMetrics()
    {
        Assert.Equal(
            LoadTestMeasurement.SloJudgement.Violation,
            LoadTestMeasurement.DetermineSloJudgement(violationCount: 2, metricsAvailable: true));
        Assert.Equal(
            LoadTestMeasurement.SloJudgement.Violation,
            LoadTestMeasurement.DetermineSloJudgement(violationCount: 1, metricsAvailable: false));
    }

    [Fact]
    public void DetermineSloJudgement_NoViolationsButMetricsUnavailable_IsIndeterminateNotPass()
    {
        // §D のレビュー指摘の再発防止: /metrics が取れず UDP loss を判定できない段は、
        // 既知の違反が 0 件でも「合格」にしてはいけない。「判定不能」として区別する。
        LoadTestMeasurement.SloJudgement judgement =
            LoadTestMeasurement.DetermineSloJudgement(violationCount: 0, metricsAvailable: false);

        Assert.Equal(LoadTestMeasurement.SloJudgement.Indeterminate, judgement);
        Assert.NotEqual(LoadTestMeasurement.SloJudgement.Pass, judgement);
    }

    // ---- ComputeProbeSettleDelay ----

    [Fact]
    public void ComputeProbeSettleDelay_ScalesWithSendInterval()
    {
        // §A のレビュー指摘の再発防止: settle 時間は送信周期から算出する
        // （固定値だと高 Hz では長すぎ、低 Hz では短すぎて停止フラグの伝播に間に合わない）。
        TimeSpan fastHz = LoadTestMeasurement.ComputeProbeSettleDelay(inputHz: 30);
        TimeSpan slowHz = LoadTestMeasurement.ComputeProbeSettleDelay(inputHz: 1);

        Assert.True(slowHz > fastHz, "低 Hz のほうが送信周期が長いので settle 時間も長いはず。");
        // 1Hz の送信周期は 1 秒なので、安全率（2 倍）を含めて 2 秒以上待つ。
        Assert.True(slowHz >= TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void ComputeProbeSettleDelay_HasFloorForVeryHighHz()
    {
        // 極端に高い Hz でも待ち時間が 0 に潰れないよう下限がある。
        TimeSpan delay = LoadTestMeasurement.ComputeProbeSettleDelay(inputHz: 100000);

        Assert.True(delay >= TimeSpan.FromMilliseconds(50));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.5)]
    [InlineData(-5)]
    public void ComputeProbeSettleDelay_NonPositiveHz_StaysBounded(double inputHz)
    {
        // 回帰防止: --input-hz は 0 や 1 未満も受理する（低レートの計測用）。Bot のループは
        // 送信周期がいくら長くても最長 1 秒で回るので、停止フラグの伝播はその 2 倍で足りる。
        // ここを送信周期そのものから計算すると、0.01Hz で 200 秒待つことになり実行が返らなくなる。
        TimeSpan delay = LoadTestMeasurement.ComputeProbeSettleDelay(inputHz);

        Assert.True(
            delay <= TimeSpan.FromSeconds(2),
            $"inputHz={inputHz} の settle が {delay} と長すぎる（Bot は 1Hz で動くので 2 秒以内のはず）。");
        Assert.True(delay >= TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public void ComputeWindowedProbeLossRatio_InFlightCarryoverCannotHideLoss()
    {
        // 回帰防止（§A 窓の開始側）: 窓開始時点で in-flight の probe が残っていると、その応答が
        // 窓内の受信数に積まれ、窓外で送った分だけ受信が水増しされる。窓の開始側も
        // pause → settle → drain で静めるのはこれを防ぐため。
        // ここでは「水増しが実 loss を打ち消す」計算上の性質そのものを固定する:
        // 送信 1000 / 実 loss 20 のはずが、繰り越し 32 件で loss 0% に見えてしまう。
        double masked = LoadTestMeasurement.ComputeWindowedProbeLossRatio(
            sentAtWindowStart: 0,
            sentAtWindowEnd: 1000,
            receivedAtWindowStart: 0,
            receivedAtWindowEnd: 1000 - 20 + 32);

        Assert.Equal(0, masked);

        // 境界を静めて繰り越しが無ければ、同じ実 loss が 2% として正しく出る。
        double honest = LoadTestMeasurement.ComputeWindowedProbeLossRatio(
            sentAtWindowStart: 0,
            sentAtWindowEnd: 1000,
            receivedAtWindowStart: 0,
            receivedAtWindowEnd: 1000 - 20);

        Assert.Equal(0.02, honest, 6);
    }

    // ---- GatewayMetricsSnapshot.SumExact / DeltaExact (supporting logic) ----

    [Fact]
    public void SumExact_MatchesExactMetricNameOnly()
    {
        GatewayMetricsSnapshot snapshot = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packet_loss{socket=\"client\"} 3\n"
            + "gateway_litenetlib_packet_loss_percent{socket=\"client\"} 12.5\n");

        Assert.Equal(3, snapshot.SumExact("gateway_litenetlib_packet_loss", "socket=\"client\""));
    }

    [Fact]
    public void SumExact_RequiresAllLabelFragments()
    {
        GatewayMetricsSnapshot snapshot = GatewayMetricsSnapshot.FromText(
            "gateway_litenetlib_packets{direction=\"in\",socket=\"client\"} 10\n"
            + "gateway_litenetlib_packets{direction=\"out\",socket=\"client\"} 20\n"
            + "gateway_litenetlib_packets{direction=\"in\",socket=\"zone\"} 30\n");

        double sum = snapshot.SumExact("gateway_litenetlib_packets", "direction=\"in\"", "socket=\"client\"");

        Assert.Equal(10, sum);
    }

    // ---- UpdateKState (pure state transition for K calculation) ----

    [Fact]
    public void UpdateKState_OnPass_WhenRanToCompletion_UpdatesMaxHealthyBots()
    {
        (int newHealthy, bool ranToCompletion, bool shouldStop, string? stopReason) =
            LoadTestMeasurement.UpdateKState(
                LoadTestMeasurement.SloJudgement.Pass,
                targetBots: 40,
                currentMaxHealthyBots: 20,
                ranToCompletion: true,
                ignoreSlo: false);

        Assert.Equal(40, newHealthy);
        Assert.True(ranToCompletion);
        Assert.False(shouldStop);
        Assert.Null(stopReason);
    }

    [Fact]
    public void UpdateKState_OnPass_WhenNotRanToCompletion_KeepsMaxHealthyBots()
    {
        // 過去に違反等があって ranToCompletion が false に落ちている場合、
        // 後段で Pass が出ても maxHealthyBots を上書きしてはいけない
        (int newHealthy, bool ranToCompletion, bool shouldStop, string? stopReason) =
            LoadTestMeasurement.UpdateKState(
                LoadTestMeasurement.SloJudgement.Pass,
                targetBots: 60,
                currentMaxHealthyBots: 20,
                ranToCompletion: false,
                ignoreSlo: true);

        Assert.Equal(20, newHealthy);
        Assert.False(ranToCompletion);
        Assert.False(shouldStop);
        Assert.Null(stopReason);
    }

    [Fact]
    public void UpdateKState_OnViolation_WhenIgnoreSloFalse_SetsRanToCompletionFalseAndStops()
    {
        (int newHealthy, bool ranToCompletion, bool shouldStop, string? stopReason) =
            LoadTestMeasurement.UpdateKState(
                LoadTestMeasurement.SloJudgement.Violation,
                targetBots: 40,
                currentMaxHealthyBots: 20,
                ranToCompletion: true,
                ignoreSlo: false);

        Assert.Equal(20, newHealthy);
        Assert.False(ranToCompletion);
        Assert.True(shouldStop);
        Assert.Equal("SloViolation", stopReason);
    }

    [Fact]
    public void UpdateKState_OnViolation_WhenIgnoreSloTrue_SetsRanToCompletionFalseAndDoesNotStop()
    {
        (int newHealthy, bool ranToCompletion, bool shouldStop, string? stopReason) =
            LoadTestMeasurement.UpdateKState(
                LoadTestMeasurement.SloJudgement.Violation,
                targetBots: 40,
                currentMaxHealthyBots: 20,
                ranToCompletion: true,
                ignoreSlo: true);

        Assert.Equal(20, newHealthy);
        Assert.False(ranToCompletion);
        Assert.False(shouldStop);
        Assert.Null(stopReason);
    }

    [Fact]
    public void UpdateKState_OnIndeterminate_WhenIgnoreSloFalse_SetsRanToCompletionFalseAndStops()
    {
        (int newHealthy, bool ranToCompletion, bool shouldStop, string? stopReason) =
            LoadTestMeasurement.UpdateKState(
                LoadTestMeasurement.SloJudgement.Indeterminate,
                targetBots: 20,
                currentMaxHealthyBots: 0,
                ranToCompletion: true,
                ignoreSlo: false);

        Assert.Equal(0, newHealthy);
        Assert.False(ranToCompletion);
        Assert.True(shouldStop);
        Assert.Equal("IndeterminateMetrics", stopReason);
    }

    [Fact]
    public void UpdateKState_OnIndeterminate_WhenIgnoreSloTrue_SetsRanToCompletionFalseAndDoesNotStop()
    {
        (int newHealthy, bool ranToCompletion, bool shouldStop, string? stopReason) =
            LoadTestMeasurement.UpdateKState(
                LoadTestMeasurement.SloJudgement.Indeterminate,
                targetBots: 20,
                currentMaxHealthyBots: 0,
                ranToCompletion: true,
                ignoreSlo: true);

        Assert.Equal(0, newHealthy);
        Assert.False(ranToCompletion);
        Assert.False(shouldStop);
        Assert.Null(stopReason);
    }
}
