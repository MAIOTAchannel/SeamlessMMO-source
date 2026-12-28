namespace Seamless.LoadTest;

/// <summary>
/// 段内で最初に観測した失敗理由を保持する、ネットワーク非依存の状態。
/// 複数 Bot から同時に報告されても、CAS に成功した最初の 1 件だけを残す。
/// </summary>
internal sealed class FirstErrorState
{
    private string _value = string.Empty;

    /// <summary>現在の段で最初に観測した失敗理由。未記録なら空文字。</summary>
    public string FirstError => Volatile.Read(ref _value);

    /// <summary>まだ失敗理由が無い場合だけ記録します。</summary>
    /// <param name="message">失敗理由。</param>
    /// <returns>この呼び出しが最初の失敗理由を記録できた場合は <c>true</c>。</returns>
    public bool TryRecordError(string message)
        => Interlocked.CompareExchange(ref _value, message, string.Empty) == string.Empty;

    /// <summary>段の区切りで、記録済みの失敗理由を捨てます。</summary>
    public void ResetFirstError() => Volatile.Write(ref _value, string.Empty);
}

/// <summary>
/// 測定窓と SLO 判定に使う純粋な計算ロジック。ネットワークや時間に触れないため、
/// ユニットテストで固定値を与えて検証できる（GatewayServer.Tests にリンクして使う）。
/// </summary>
internal static class LoadTestMeasurement
{
    /// <summary>
    /// 意図的な損失・遅延注入中は Unreliable probe の欠落が設計どおり発生するため、
    /// application probe loss を SLO 違反には使わない。値自体は常に報告する。
    /// </summary>
    public static bool ShouldJudgeApplicationProbeLoss(bool networkImpairmentEnabled)
        => !networkImpairmentEnabled;

    /// <summary>
    /// 注入中は §7 の UDP packet loss も SLO 違反には使わない。値自体は常に報告する。
    ///
    /// 注入した損失はそのまま LiteNetLib の統計へ出るため、`--net-loss 2` を付けた実行では
    /// この判定が必ず違反になり、**どの段も合格しなくなって K が常に 0 になる**。
    /// 「実験者が意図的に落とした分」を系の欠陥として数えてしまうと、注入つきの実行では
    /// 前後比較しかできない（K が出せない）どころか、健全な系まで違反として報告してしまう。
    /// application probe loss を判定外にしておきながらこちらだけ判定するのは筋が通らないため、
    /// 損失に由来する 2 つの指標は同じ扱いにする。
    ///
    /// 注入の影響を受けない指標（relay RTT、login、切断・失敗数、zone transfer 成功率）は
    /// 引き続き判定する。損失下でも RTT の tail が伸びていないことは意味のある合格条件である。
    /// </summary>
    /// <param name="networkImpairmentEnabled">損失・遅延を注入しているか。</param>
    /// <returns>SLO 判定に使ってよい場合は <c>true</c>。</returns>
    public static bool ShouldJudgeUdpPacketLoss(bool networkImpairmentEnabled)
        => !networkImpairmentEnabled;

    /// <summary>
    /// 障害を注入している段では、切断そのものを SLO 違反に使わない。値は常に報告する。
    ///
    /// 注入した障害（Gateway 再起動など）は全 Bot を確実に切断するため、この判定を続けると
    /// 障害試験は必ず違反になり K が常に 0 になる。損失注入で同じ誤りをしていたのと同じ構図で、
    /// 「実験者が起こした事象」を系の欠陥として数えてしまう。
    ///
    /// 障害試験で見たいのは切断の有無ではなく**復帰したかどうか**なので、代わりに復帰の失敗を
    /// 判定する（§7 の「disconnect / recovery 成功率」）。
    /// </summary>
    /// <param name="faultInjectionEnabled">障害を注入しているか。</param>
    /// <returns>SLO 判定に使ってよい場合は <c>true</c>。</returns>
    public static bool ShouldJudgeDisconnects(bool faultInjectionEnabled)
        => !faultInjectionEnabled;

    /// <summary>
    /// Gateway の /metrics が公開する LiteNetLib 統計から、段の開始・終了スナップショットの
    /// 差分として UDP packet loss を算出します。§7 の「UDP packet loss 1%未満」はこの値で判定する
    /// （Bot の probe は movement snapshot の代役として Unreliable で送るが、probe の未応答率は
    /// application-level の end-to-end loss であり、LiteNetLib の UDP loss の代わりにはならない）。
    /// </summary>
    /// <param name="before">段の開始時のスナップショット。取得できていなければ <c>null</c>。</param>
    /// <param name="after">段の終了時のスナップショット。取得できていなければ <c>null</c>。</param>
    /// <param name="socket">対象ソケット。クライアント側の UDP 経路を見るので既定は "client"。</param>
    /// <returns>
    /// 測定窓内の UDP packet loss 比率（0〜1）。どちらかのスナップショットが無い、または
    /// 窓内の送信が 0 件の場合は 0（「悪化していないと断定できない」ではなく「判定材料が無い」ことは
    /// 呼び出し側で <see cref="StepResult.GatewayMetricsAvailable"/> 等を見て別途扱うこと）。
    /// </returns>
    /// <remarks>
    /// 分母は送信数（<c>direction="out"</c>）。LiteNetLib 2.1.4 の <c>NetStatistics.PacketLoss</c> は
    /// 送信側の統計（ack が返らず再送した回数）で、同クラスの <c>PacketLossPercent</c> も
    /// <c>PacketLoss * 100 / PacketsSent</c> と定義されている。再送そのものも <c>PacketsSent</c> に
    /// 数えられるため、分母に loss を足し直してはいけない。受信数を分母にすると、
    /// スナップショット配信で送信数が受信数を大きく上回る Gateway の client ソケットでは
    /// 実際より大きな loss を報告してしまう。
    /// </remarks>
    public static double ComputeUdpPacketLossRatio(
        GatewayMetricsSnapshot? before, GatewayMetricsSnapshot? after, string socket = "client")
    {
        if (before == null || after == null)
            return 0;

        double lostDelta = Math.Max(
            0, after.DeltaExact(before, "gateway_litenetlib_packet_loss", $"socket=\"{socket}\""));
        double sentDelta = Math.Max(
            0, after.DeltaExact(before, "gateway_litenetlib_packets", "direction=\"out\"", $"socket=\"{socket}\""));

        if (sentDelta <= 0)
            return 0;

        return Math.Min(1, lostDelta / sentDelta);
    }

    /// <summary>
    /// 累計カウンタから、1 段分（測定窓）の application-level probe loss を算出します。
    /// 全段累計のまま計算すると、後半の段では分母が大きくなり loss が薄まってしまうため、
    /// 窓の開始・終了で取った送受信カウントの差分で見る。
    ///
    /// <paramref name="receivedAtWindowEnd"/> は前段で送った probe への遅延応答を含みうるので、
    /// 窓内の送信数を超えないようクランプする（超過分を loss のマイナスとして扱わない）。
    /// </summary>
    /// <param name="sentAtWindowStart">窓の開始時点の累計送信数。</param>
    /// <param name="sentAtWindowEnd">窓の終了時点（送信停止後）の累計送信数。</param>
    /// <param name="receivedAtWindowStart">窓の開始時点の累計受信数。</param>
    /// <param name="receivedAtWindowEnd">drain 後の累計受信数。</param>
    /// <returns>窓内の application-level loss 比率（0〜1）。窓内送信が 0 件なら 0。</returns>
    public static double ComputeWindowedProbeLossRatio(
        long sentAtWindowStart, long sentAtWindowEnd, long receivedAtWindowStart, long receivedAtWindowEnd)
    {
        long sentInWindow = Math.Max(0, sentAtWindowEnd - sentAtWindowStart);
        if (sentInWindow == 0)
            return 0;

        long receivedInWindow = Math.Max(0, receivedAtWindowEnd - receivedAtWindowStart);
        receivedInWindow = Math.Min(receivedInWindow, sentInWindow);

        return Math.Max(0, sentInWindow - receivedInWindow) / (double)sentInWindow;
    }

    /// <summary>
    /// SLO を満たした最大 Bot 数（K）の報告値。<see cref="IsLowerBound"/> が <c>true</c> の場合、
    /// <see cref="Value"/> は「ここまでは確認できた」という下限であり、MaxBots に達しただけで
    /// それ以上の余力があるかどうかは分かっていない。
    /// </summary>
    /// <param name="Value">報告する Bot 数。</param>
    /// <param name="IsLowerBound"><c>true</c> なら "K &gt;= Value"、<c>false</c> なら "K == Value" として扱う。</param>
    public readonly record struct KResult(int Value, bool IsLowerBound)
    {
        /// <summary>コンソールや report.json にそのまま出せる表記（例: "K &gt;= 200" / "K = 180"）。</summary>
        public string Display => IsLowerBound ? $"K >= {Value}" : $"K = {Value}";
    }

    /// <summary>
    /// K の報告値を決めます。
    ///
    /// レビュー指摘（§C）: 以前は "maxHealthyBots &gt;= maxBots" で下限を判定していたが、
    /// <c>--step-bots</c> が <c>--max-bots</c> を割り切らない場合（例: start 10 / step 20 / max 100 → 最終段 90）、
    /// 最終段が MaxBots に届かないまま確定値として報告されてしまい、「90 までしか試していない」という
    /// 実態と矛盾していた。ここでは「最後に実行した段」と比較する方式に変更した
    /// （下限判定を MaxBots ちょうどへの到達ではなく、ループが自然終了かつ最終段が健全だったかで行う）。
    /// これなら --max-bots を割り切らない刻みでも、実際に試せた最大値を正しく下限として報告できる。
    /// </summary>
    /// <param name="maxHealthyBots">SLO を満たした最大 Bot 数。</param>
    /// <param name="lastStepBots">最後に実行した段の Bot 数（0 なら 1 段も実行していない）。</param>
    /// <param name="ranToCompletion">
    /// ループが打ち切り（SLO 違反・判定不能・Ctrl+C 等）を一度も経ずに自然終了したか。
    /// <c>false</c> なら「そこで止めた」ことが明確なので確定値として扱う。
    /// </param>
    /// <returns>K の報告値。</returns>
    public static KResult DetermineK(int maxHealthyBots, int lastStepBots, bool ranToCompletion)
    {
        bool isLowerBound = ranToCompletion && maxHealthyBots > 0 && maxHealthyBots == lastStepBots;
        return new KResult(maxHealthyBots, isLowerBound);
    }

    /// <summary>1 段の SLO 判定結果。§D のレビュー指摘: 「判定不能」を「合格」と区別する。</summary>
    public enum SloJudgement
    {
        /// <summary>既知の SLO 違反が無く、判定材料（Gateway /metrics 含む）も揃っている。</summary>
        Pass,

        /// <summary>既知の SLO 違反がある。</summary>
        Violation,

        /// <summary>
        /// 既知の違反は検出されなかったが、Gateway の /metrics が取得できず UDP packet loss
        /// （§7 の判定対象）を評価できていない。「合格」ではなく「判定不能」として扱う。
        /// </summary>
        Indeterminate,
    }

    /// <summary>
    /// 1 段の SLO 判定を確定します。violation が 1 件でもあれば Violation、
    /// violation が無くても /metrics が取れていなければ Indeterminate（合格と区別する）。
    /// </summary>
    /// <param name="violationCount">検出した SLO 違反の件数。</param>
    /// <param name="metricsAvailable">Gateway の /metrics を取得できたか。</param>
    /// <returns>判定結果。</returns>
    public static SloJudgement DetermineSloJudgement(int violationCount, bool metricsAvailable)
    {
        if (violationCount > 0)
            return SloJudgement.Violation;

        return metricsAvailable ? SloJudgement.Pass : SloJudgement.Indeterminate;
    }

    /// <summary>
    /// §A のレビュー指摘: <c>PauseProbeSending</c> は volatile フラグなので、全 Bot に伝わるまで
    /// 最大 1 送信周期のラグがある。送信を止めた直後に送信数を確定すると、まだ停止を見ていない
    /// Bot が出した probe の応答だけが受信数に混ざり、received &gt; sent が起こり得る。
    /// そのため送信周期から算出した settle 時間だけ待ってから送信数を確定する。
    /// 安全率として送信周期の 2 倍を最低ラインとし、極端に高い Hz でも待ち時間が 0 に潰れないよう
    /// 下限（50ms）も設ける。
    ///
    /// 待つべき長さを決めるのは**送信周期ではなくループの刻み**。<see cref="LoadBot.RunAsync"/> は
    /// 毎周回でフラグを読み、その刻みは送信周期と 1 秒の短いほうなので、伝播の遅れも 1 周回に収まる。
    /// ここを送信周期そのものにすると、<c>--input-hz 0.01</c> のような低レートで settle が
    /// 200 秒になり、観測窓ごとにそれだけ待たされる。
    /// </summary>
    /// <param name="inputHz">Bot 1 体の送信 Hz。0 以下なら送信しないので下限だけ待つ。</param>
    /// <returns>停止が全 Bot に伝わるまで待つ時間。</returns>
    public static TimeSpan ComputeProbeSettleDelay(double inputHz)
    {
        if (inputHz <= 0)
            return TimeSpan.FromSeconds(0.05);

        double loopTickSeconds = Math.Min(1.0, 1.0 / inputHz);
        double settleSeconds = Math.Max(0.05, loopTickSeconds * 2);
        return TimeSpan.FromSeconds(settleSeconds);
    }

    /// <summary>
    /// 各段の SLO 判定結果に基づき、K 測定の健全性状態とループ継続要否を更新します（純粋関数）。
    /// </summary>
    /// <param name="judgement">この段の SLO 判定結果。</param>
    /// <param name="targetBots">この段の Bot 数。</param>
    /// <param name="currentMaxHealthyBots">これまでに確認できた健全な最大 Bot 数。</param>
    /// <param name="ranToCompletion">これまで一度も違反・判定不能がなく自然完了状態を維持しているか。</param>
    /// <param name="ignoreSlo">SLO 違反・判定不能後もループを継続するフラグ。</param>
    /// <returns>
    /// newMaxHealthyBots: 更新後の最大健全 Bot 数。
    /// newRanToCompletion: 更新後の自然完了フラグ。
    /// shouldStop: ループを打ち切るべきかどうか。
    /// stopReason: 打ち切る場合の理由（"SloViolation" / "IndeterminateMetrics" / null）。
    /// </returns>
    public static (int newMaxHealthyBots, bool newRanToCompletion, bool shouldStop, string? stopReason) UpdateKState(
        SloJudgement judgement,
        int targetBots,
        int currentMaxHealthyBots,
        bool ranToCompletion,
        bool ignoreSlo)
    {
        switch (judgement)
        {
            case SloJudgement.Pass:
                int newHealthy = ranToCompletion ? targetBots : currentMaxHealthyBots;
                return (newHealthy, ranToCompletion, false, null);

            case SloJudgement.Violation:
                bool stopOnViolation = !ignoreSlo;
                return (currentMaxHealthyBots, false, stopOnViolation, stopOnViolation ? "SloViolation" : null);

            case SloJudgement.Indeterminate:
                bool stopOnIndeterminate = !ignoreSlo;
                return (currentMaxHealthyBots, false, stopOnIndeterminate, stopOnIndeterminate ? "IndeterminateMetrics" : null);

            default:
                throw new ArgumentOutOfRangeException(nameof(judgement), judgement, null);
        }
    }
}
