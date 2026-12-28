using System;
using System.Globalization;
using System.Text;
using System.Threading;

/// <summary>
/// ZoneServer (Unity) の実行時パフォーマンスメトリクスを保持・フォーマットするクラス。
/// ゲームループ（メインスレッド）からロックフリーで更新され、
/// バックグラウンドの HTTP リスナースレッドから安全に読み出されます。
/// </summary>
public static class ZoneServerMetrics
{
    private static long _ticksTotal;
    private static long _lastTickDurationTicks;
    private static long _maxTickDurationTicks;

    private static long _interestRefreshDurationTicks;
    private static int _interestPairs;

    private static long _ghostBroadcastDurationTicks;
    private static int _ghostEntitiesPlayer;
    private static int _ghostEntitiesNpc;

    private static long _physicsCastsCapsule;
    private static long _physicsCastsSphere;
    private static long _physicsCastsRay;
    private static long _physicsCastsCheck;

    private static long _gatewayPacketsTotal;
    private static long _gatewayBytesTotal;

    private static int _connectedGateways;
    private static int _activePlayers;
    private static int _activeNpcs;

    private static int _eventAssembliesCurrent;
    private static int _eventAssembliesPeak;
    private static long _eventAssemblyBytesCurrent;
    private static long _eventAssemblyBytesPeak;
    private static long _eventReorderBytesCurrent;
    private static long _eventReorderBytesPeak;
    private static long _eventRejects;
    private static long _eventExpiries;

    private static long _frameIntervalTicks;
    private static long _maxFrameIntervalTicks;
    private static long _previousFrameTimestamp;

    private static readonly double StopwatchFrequency = System.Diagnostics.Stopwatch.Frequency;

    /// <summary>
    /// 工程ごとの累計所要時間（Stopwatch tick）。<see cref="ZoneFramePhase"/> の値で添字を引く。
    /// 累計にしてあるのは、観測窓の両端で差を取ればフレーム 1 枚あたりの平均が出せるため。
    /// 瞬間値にすると、30FPS を狙って回っているループでは 1 サンプルがどちらへも振れて使えない。
    /// </summary>
    private static readonly long[] _framePhaseTicks = new long[ZoneFramePhaseInfo.Count];

    /// <summary>
    /// 区間ごとの累計所要時間（Stopwatch tick）。<see cref="ZoneFrameSpan"/> の値で添字を引く。
    /// 工程と違い区間は工程を入れ子に含むので、両者を足さないこと。
    /// </summary>
    private static readonly long[] _frameSpanTicks = new long[ZoneFrameSpanInfo.Count];

    /// <summary>
    /// ネットワークポーリング（<c>NetManager.PollEvents</c>）の所要時間を記録します。
    ///
    /// **これはフレーム全体の時間ではない。** 物理・移動・興味範囲・Ghost 配信は含まれず、
    /// 受信キューの取り出しだけを測っている。実測で 0.5μs 程度にしかならないのはそのため。
    /// §7 の「tick 時間 33.3ms 未満（30FPS 予算）」を判定したいなら
    /// <see cref="RecordFrame"/> が出すフレーム間隔を使うこと。
    /// </summary>
    /// <param name="elapsedStopwatchTicks">ポーリングに要した Stopwatch tick 数。</param>
    public static void RecordTick(long elapsedStopwatchTicks)
    {
        Interlocked.Increment(ref _ticksTotal);
        Volatile.Write(ref _lastTickDurationTicks, elapsedStopwatchTicks);

        long currentMax = Volatile.Read(ref _maxTickDurationTicks);
        while (elapsedStopwatchTicks > currentMax)
        {
            long original = Interlocked.CompareExchange(ref _maxTickDurationTicks, elapsedStopwatchTicks, currentMax);
            if (original == currentMax)
                break;
            currentMax = original;
        }
    }

    /// <summary>
    /// フレームの間隔を記録します。前回の呼び出しからの実時間なので、
    /// シミュレーション・物理・描画待ちを含む「1 フレームに実際かかっている時間」になる。
    /// 30FPS なら 33.3ms 前後で、これが伸びていればゾーンが予算を超えている。
    /// </summary>
    public static void RecordFrame()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long previous = Volatile.Read(ref _previousFrameTimestamp);
        Volatile.Write(ref _previousFrameTimestamp, now);

        // 初回は前回値が無いので間隔を出せない。
        if (previous == 0)
            return;

        long interval = now - previous;
        Volatile.Write(ref _frameIntervalTicks, interval);

        long currentMax = Volatile.Read(ref _maxFrameIntervalTicks);
        while (interval > currentMax)
        {
            long original = Interlocked.CompareExchange(ref _maxFrameIntervalTicks, interval, currentMax);
            if (original == currentMax)
                break;
            currentMax = original;
        }
    }

    /// <summary>興味集合（可視範囲）の再計算時間を記録します。</summary>
    public static void RecordInterestRefresh(long elapsedStopwatchTicks, int visiblePairs)
    {
        Volatile.Write(ref _interestRefreshDurationTicks, elapsedStopwatchTicks);
        Volatile.Write(ref _interestPairs, visiblePairs);
    }

    /// <summary>自ゾーン所有エンティティのゴースト配信時間を記録します。</summary>
    public static void RecordGhostBroadcast(long elapsedStopwatchTicks, int playerCount, int npcCount)
    {
        Volatile.Write(ref _ghostBroadcastDurationTicks, elapsedStopwatchTicks);
        Volatile.Write(ref _ghostEntitiesPlayer, playerCount);
        Volatile.Write(ref _ghostEntitiesNpc, npcCount);
    }

    /// <summary>Physics キャストの実行回数をインクリメントします。</summary>
    public static void IncrementPhysicsCast(PhysicsCastType type)
    {
        switch (type)
        {
            case PhysicsCastType.Capsule:
                Interlocked.Increment(ref _physicsCastsCapsule);
                break;
            case PhysicsCastType.Sphere:
                Interlocked.Increment(ref _physicsCastsSphere);
                break;
            case PhysicsCastType.Ray:
                Interlocked.Increment(ref _physicsCastsRay);
                break;
            case PhysicsCastType.Check:
                Interlocked.Increment(ref _physicsCastsCheck);
                break;
        }
    }

    /// <summary>Gateway への送信パケット・バイト数を記録します。</summary>
    public static void RecordGatewayEgress(int byteCount)
    {
        Interlocked.Increment(ref _gatewayPacketsTotal);
        Interlocked.Add(ref _gatewayBytesTotal, byteCount);
    }

    /// <summary>
    /// 1 フレームの中の 1 工程にかかった時間を累計へ加えます。
    /// 工程どうしは入れ子にしないこと（入れ子にすると内側が二重に数えられる）。
    /// </summary>
    /// <param name="phase">対象の工程。</param>
    /// <param name="elapsedStopwatchTicks">その工程に要した Stopwatch tick 数。</param>
    public static void AddFramePhaseTicks(ZoneFramePhase phase, long elapsedStopwatchTicks)
    {
        Interlocked.Add(ref _framePhaseTicks[(int)phase], elapsedStopwatchTicks);
    }

    /// <summary>
    /// <c>using</c> で工程を囲んで計時します。<see cref="FramePhaseScope"/> は struct なので確保は起きません。
    /// </summary>
    /// <param name="phase">対象の工程。</param>
    /// <returns>破棄した時点で累計へ加算するスコープ。</returns>
    public static FramePhaseScope MeasureFramePhase(ZoneFramePhase phase) => new FramePhaseScope(phase);

    /// <summary>
    /// エンティティ 1 体につき 1 回走る工程を計時します。<c>-framePhaseDetail</c> が渡されていなければ
    /// 何もしません。
    ///
    /// これらは人数に比例して呼ばれるため、計器のコスト自体が無視できない。280 人での実測で
    /// <see cref="ZoneFramePhase.Simulate"/> の計時だけでフレームあたり約 1ms（予算の 3%）増えた。
    /// 常時オンにすると、測ろうとしている当のフレーム予算を計器が削ることになる。
    /// </summary>
    /// <param name="phase">対象の工程。</param>
    /// <returns>計時スコープ。無効時は破棄しても何も加算しない。</returns>
    public static FramePhaseScope MeasurePerEntityFramePhase(ZoneFramePhase phase)
        => PerEntityFramePhasesEnabled ? new FramePhaseScope(phase) : default;

    /// <summary>
    /// エンティティ単位の工程を計時するかどうか。<c>-framePhaseDetail</c> で有効になります。
    /// </summary>
    public static readonly bool PerEntityFramePhasesEnabled = LaunchArgs.HasArg("-framePhaseDetail");

    /// <summary><see cref="MeasureFramePhase"/> が返す計時スコープ。</summary>
    public readonly struct FramePhaseScope : IDisposable
    {
        private readonly ZoneFramePhase _phase;
        private readonly long _startTimestamp;

        internal FramePhaseScope(ZoneFramePhase phase)
        {
            _phase = phase;
            _startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        /// <summary>
        /// スコープを抜けた時点までの経過を工程の累計へ加えます。
        /// <c>default</c>（＝無効時に返るスコープ）なら何もしません。
        /// </summary>
        public void Dispose()
        {
            if (_startTimestamp == 0)
                return;

            AddFramePhaseTicks(_phase, System.Diagnostics.Stopwatch.GetTimestamp() - _startTimestamp);
        }
    }

    /// <summary>
    /// フレーム内の 1 区間にかかった時間を累計へ加えます。
    /// 区間は工程を入れ子に含むので、工程の合計と足し合わせないこと。
    /// </summary>
    /// <param name="span">対象の区間。</param>
    /// <param name="elapsedStopwatchTicks">その区間に要した Stopwatch tick 数。</param>
    public static void AddFrameSpanTicks(ZoneFrameSpan span, long elapsedStopwatchTicks)
    {
        Interlocked.Add(ref _frameSpanTicks[(int)span], elapsedStopwatchTicks);
    }

    /// <summary>ゾーンサーバーの接続状態・エンティティ数を更新します。</summary>
    public static void UpdateGauges(int connectedGateways, int activePlayers, int activeNpcs)
    {
        Volatile.Write(ref _connectedGateways, connectedGateways);
        Volatile.Write(ref _activePlayers, activePlayers);
        Volatile.Write(ref _activeNpcs, activeNpcs);
    }

    public static void UpdateBoundedEventNetwork(
        int currentAssemblies,
        int peakAssemblies,
        long currentAssemblyBytes,
        long peakAssemblyBytes,
        long currentReorderBytes,
        long peakReorderBytes,
        long rejects,
        long expiries)
    {
        Volatile.Write(ref _eventAssembliesCurrent, currentAssemblies);
        Volatile.Write(ref _eventAssembliesPeak, peakAssemblies);
        Volatile.Write(ref _eventAssemblyBytesCurrent, currentAssemblyBytes);
        Volatile.Write(ref _eventAssemblyBytesPeak, peakAssemblyBytes);
        Volatile.Write(ref _eventReorderBytesCurrent, currentReorderBytes);
        Volatile.Write(ref _eventReorderBytesPeak, peakReorderBytes);
        Volatile.Write(ref _eventRejects, rejects);
        Volatile.Write(ref _eventExpiries, expiries);
    }

    /// <summary>
    /// 現在のメトリクス値を Prometheus テキストフォーマット（0.0.4）文字列として生成します。
    /// </summary>
    public static string GetPrometheusText()
    {
        var sb = new StringBuilder(2048);
        CultureInfo inv = CultureInfo.InvariantCulture;

        double lastTickSec = Volatile.Read(ref _lastTickDurationTicks) / StopwatchFrequency;
        double maxTickSec = Volatile.Read(ref _maxTickDurationTicks) / StopwatchFrequency;
        double interestSec = Volatile.Read(ref _interestRefreshDurationTicks) / StopwatchFrequency;
        double ghostSec = Volatile.Read(ref _ghostBroadcastDurationTicks) / StopwatchFrequency;

        // Ticks
        sb.AppendLine("# HELP zoneserver_ticks_total Total number of server ticks executed.");
        sb.AppendLine("# TYPE zoneserver_ticks_total counter");
        sb.Append("zoneserver_ticks_total ").Append(Interlocked.Read(ref _ticksTotal)).AppendLine();

        double frameIntervalSec = Volatile.Read(ref _frameIntervalTicks) / StopwatchFrequency;
        double maxFrameIntervalSec = Volatile.Read(ref _maxFrameIntervalTicks) / StopwatchFrequency;
        sb.AppendLine(
            "# HELP zoneserver_frame_interval_seconds Wall time between consecutive frames. "
            + "This is the 30FPS budget figure; zoneserver_tick_duration_seconds is network polling only. "
            + "stat=max is the worst frame since process start and is never reset, so a single "
            + "startup hitch keeps it above budget forever - alert on stat=last instead.");
        sb.AppendLine("# TYPE zoneserver_frame_interval_seconds gauge");
        sb.Append("zoneserver_frame_interval_seconds{stat=\"last\"} ").Append(frameIntervalSec.ToString("G9", inv)).AppendLine();
        sb.Append("zoneserver_frame_interval_seconds{stat=\"max\"} ").Append(maxFrameIntervalSec.ToString("G9", inv)).AppendLine();

        sb.AppendLine(
            "# HELP zoneserver_tick_duration_seconds Duration of NetManager.PollEvents only. "
            + "Not the frame time - use zoneserver_frame_interval_seconds for the 30FPS budget.");
        sb.AppendLine("# TYPE zoneserver_tick_duration_seconds gauge");
        sb.Append("zoneserver_tick_duration_seconds{stat=\"last\"} ").Append(lastTickSec.ToString("G9", inv)).AppendLine();
        sb.Append("zoneserver_tick_duration_seconds{stat=\"max\"} ").Append(maxTickSec.ToString("G9", inv)).AppendLine();

        sb.AppendLine(
            "# HELP zoneserver_frame_phase_seconds_total Cumulative time spent in each phase of the frame. "
            + "Take the difference across a window and divide by the frames in that window "
            + "(zoneserver_ticks_total) to get the per-frame cost of a phase. Phases do not nest, "
            + "so the frame time they do not account for is the difference against "
            + "zoneserver_frame_interval_seconds.");
        sb.AppendLine("# TYPE zoneserver_frame_phase_seconds_total counter");
        for (int i = 0; i < ZoneFramePhaseInfo.Count; i++)
        {
            double phaseSec = Interlocked.Read(ref _framePhaseTicks[i]) / StopwatchFrequency;
            sb.Append("zoneserver_frame_phase_seconds_total{phase=\"")
                .Append(ZoneFramePhaseInfo.Labels[i])
                .Append("\"} ")
                .Append(phaseSec.ToString("G9", inv))
                .AppendLine();
        }

        sb.AppendLine(
            "# HELP zoneserver_frame_span_seconds_total Cumulative time spent inside a region of the "
            + "frame. Unlike the phases these DO contain the phases, so never add the two together: "
            + "a span minus the phases inside it is MonoBehaviour work with no timer on it, and the "
            + "frame interval minus the spans is Unity's own physics step, engine work and 30FPS wait.");
        sb.AppendLine("# TYPE zoneserver_frame_span_seconds_total counter");
        for (int i = 0; i < ZoneFrameSpanInfo.Count; i++)
        {
            double spanSec = Interlocked.Read(ref _frameSpanTicks[i]) / StopwatchFrequency;
            sb.Append("zoneserver_frame_span_seconds_total{span=\"")
                .Append(ZoneFrameSpanInfo.Labels[i])
                .Append("\"} ")
                .Append(spanSec.ToString("G9", inv))
                .AppendLine();
        }

        // GC。スクリプト区間の中で、どの工程にも属さない時間の候補がこれ。
        // 走査するのは /metrics を引かれた時だけなので、フレームには乗らない。
        // Unity の .NET プロファイルには GC.GetTotalAllocatedBytes が無いので、累計確保量は出せない。
        // 代わりに現在のヒープ量と世代別の回収回数を出す。工程で説明できない時間が GC 由来かは、
        // 窓内の gen0 回収回数を見れば足りる。
        sb.AppendLine("# HELP zoneserver_gc_heap_bytes Managed heap in use, from GC.GetTotalMemory.");
        sb.AppendLine("# TYPE zoneserver_gc_heap_bytes gauge");
        sb.Append("zoneserver_gc_heap_bytes ")
            .Append(GC.GetTotalMemory(forceFullCollection: false).ToString(inv))
            .AppendLine();

        sb.AppendLine("# HELP zoneserver_gc_collections_total Garbage collections since process start.");
        sb.AppendLine("# TYPE zoneserver_gc_collections_total counter");
        for (int generation = 0; generation <= GC.MaxGeneration; generation++)
        {
            sb.Append("zoneserver_gc_collections_total{generation=\"")
                .Append(generation.ToString(inv))
                .Append("\"} ")
                .Append(GC.CollectionCount(generation).ToString(inv))
                .AppendLine();
        }

        // Interest
        sb.AppendLine("# HELP zoneserver_interest_refresh_duration_seconds Duration of interest calculation in seconds.");
        sb.AppendLine("# TYPE zoneserver_interest_refresh_duration_seconds gauge");
        sb.Append("zoneserver_interest_refresh_duration_seconds ").Append(interestSec.ToString("G9", inv)).AppendLine();

        sb.AppendLine("# HELP zoneserver_interest_pairs Total number of visible entity pairs evaluated.");
        sb.AppendLine("# TYPE zoneserver_interest_pairs gauge");
        sb.Append("zoneserver_interest_pairs ").Append(Volatile.Read(ref _interestPairs)).AppendLine();

        // Ghost
        sb.AppendLine("# HELP zoneserver_ghost_broadcast_duration_seconds Duration of ghost entity broadcast in seconds.");
        sb.AppendLine("# TYPE zoneserver_ghost_broadcast_duration_seconds gauge");
        sb.Append("zoneserver_ghost_broadcast_duration_seconds ").Append(ghostSec.ToString("G9", inv)).AppendLine();

        sb.AppendLine("# HELP zoneserver_ghost_entities Number of owned entities being broadcast as ghosts.");
        sb.AppendLine("# TYPE zoneserver_ghost_entities gauge");
        sb.Append("zoneserver_ghost_entities{type=\"player\"} ").Append(Volatile.Read(ref _ghostEntitiesPlayer)).AppendLine();
        sb.Append("zoneserver_ghost_entities{type=\"npc\"} ").Append(Volatile.Read(ref _ghostEntitiesNpc)).AppendLine();

        // Physics
        sb.AppendLine("# HELP zoneserver_physics_casts_total Total number of physics queries executed.");
        sb.AppendLine("# TYPE zoneserver_physics_casts_total counter");
        sb.Append("zoneserver_physics_casts_total{type=\"capsule\"} ").Append(Interlocked.Read(ref _physicsCastsCapsule)).AppendLine();
        sb.Append("zoneserver_physics_casts_total{type=\"sphere\"} ").Append(Interlocked.Read(ref _physicsCastsSphere)).AppendLine();
        sb.Append("zoneserver_physics_casts_total{type=\"ray\"} ").Append(Interlocked.Read(ref _physicsCastsRay)).AppendLine();
        sb.Append("zoneserver_physics_casts_total{type=\"check\"} ").Append(Interlocked.Read(ref _physicsCastsCheck)).AppendLine();

        // Gateway Egress
        sb.AppendLine("# HELP zoneserver_gateway_packets_total Total packets sent to Gateways.");
        sb.AppendLine("# TYPE zoneserver_gateway_packets_total counter");
        sb.Append("zoneserver_gateway_packets_total ").Append(Interlocked.Read(ref _gatewayPacketsTotal)).AppendLine();

        sb.AppendLine("# HELP zoneserver_gateway_bytes_total Total bytes sent to Gateways.");
        sb.AppendLine("# TYPE zoneserver_gateway_bytes_total counter");
        sb.Append("zoneserver_gateway_bytes_total ").Append(Interlocked.Read(ref _gatewayBytesTotal)).AppendLine();

        // Server Gauges
        sb.AppendLine("# HELP zoneserver_connected_gateways Number of connected Gateway peers.");
        sb.AppendLine("# TYPE zoneserver_connected_gateways gauge");
        sb.Append("zoneserver_connected_gateways ").Append(Volatile.Read(ref _connectedGateways)).AppendLine();

        sb.AppendLine("# HELP zoneserver_active_players Number of active player sessions in this zone.");
        sb.AppendLine("# TYPE zoneserver_active_players gauge");
        sb.Append("zoneserver_active_players ").Append(Volatile.Read(ref _activePlayers)).AppendLine();

        sb.AppendLine("# HELP zoneserver_active_npcs Number of active NPC entities in this zone.");
        sb.AppendLine("# TYPE zoneserver_active_npcs gauge");
        sb.Append("zoneserver_active_npcs ").Append(Volatile.Read(ref _activeNpcs)).AppendLine();

        sb.AppendLine("# HELP zoneserver_zone_event_assemblies Current and peak bounded channel-3 fragment assemblies.");
        sb.AppendLine("# TYPE zoneserver_zone_event_assemblies gauge");
        sb.Append("zoneserver_zone_event_assemblies{state=\"current\"} ").Append(Volatile.Read(ref _eventAssembliesCurrent)).AppendLine();
        sb.Append("zoneserver_zone_event_assemblies{state=\"peak\"} ").Append(Volatile.Read(ref _eventAssembliesPeak)).AppendLine();

        sb.AppendLine("# HELP zoneserver_zone_event_assembly_bytes Current and peak reserved channel-3 assembly bytes.");
        sb.AppendLine("# TYPE zoneserver_zone_event_assembly_bytes gauge");
        sb.Append("zoneserver_zone_event_assembly_bytes{state=\"current\"} ").Append(Volatile.Read(ref _eventAssemblyBytesCurrent)).AppendLine();
        sb.Append("zoneserver_zone_event_assembly_bytes{state=\"peak\"} ").Append(Volatile.Read(ref _eventAssemblyBytesPeak)).AppendLine();

        sb.AppendLine("# HELP zoneserver_zone_event_reorder_bytes Current and peak reserved channel-3 reorder-window bytes.");
        sb.AppendLine("# TYPE zoneserver_zone_event_reorder_bytes gauge");
        sb.Append("zoneserver_zone_event_reorder_bytes{state=\"current\"} ").Append(Volatile.Read(ref _eventReorderBytesCurrent)).AppendLine();
        sb.Append("zoneserver_zone_event_reorder_bytes{state=\"peak\"} ").Append(Volatile.Read(ref _eventReorderBytesPeak)).AppendLine();

        sb.AppendLine("# HELP zoneserver_zone_event_rejects Channel-3 policy rejects since this Zone process started.");
        sb.AppendLine("# TYPE zoneserver_zone_event_rejects gauge");
        sb.Append("zoneserver_zone_event_rejects ").Append(Volatile.Read(ref _eventRejects)).AppendLine();

        sb.AppendLine("# HELP zoneserver_zone_event_expiries Channel-3 fragment expiries since this Zone process started.");
        sb.AppendLine("# TYPE zoneserver_zone_event_expiries gauge");
        sb.Append("zoneserver_zone_event_expiries ").Append(Volatile.Read(ref _eventExpiries)).AppendLine();

        ZoneSourceRetirementDiagnostics.AppendPrometheus(sb);
        return sb.ToString();
    }

    /// <summary>テスト等でメトリクス値をリセットします。</summary>
    public static void ResetForTesting()
    {
        Interlocked.Exchange(ref _ticksTotal, 0);
        Volatile.Write(ref _lastTickDurationTicks, 0);
        Volatile.Write(ref _maxTickDurationTicks, 0);
        Volatile.Write(ref _interestRefreshDurationTicks, 0);
        Volatile.Write(ref _interestPairs, 0);
        Volatile.Write(ref _ghostBroadcastDurationTicks, 0);
        Volatile.Write(ref _ghostEntitiesPlayer, 0);
        Volatile.Write(ref _ghostEntitiesNpc, 0);
        Interlocked.Exchange(ref _physicsCastsCapsule, 0);
        Interlocked.Exchange(ref _physicsCastsSphere, 0);
        Interlocked.Exchange(ref _physicsCastsRay, 0);
        Interlocked.Exchange(ref _physicsCastsCheck, 0);
        Interlocked.Exchange(ref _gatewayPacketsTotal, 0);
        Interlocked.Exchange(ref _gatewayBytesTotal, 0);
        Volatile.Write(ref _connectedGateways, 0);
        Volatile.Write(ref _activePlayers, 0);
        Volatile.Write(ref _activeNpcs, 0);
        Volatile.Write(ref _eventAssembliesCurrent, 0);
        Volatile.Write(ref _eventAssembliesPeak, 0);
        Volatile.Write(ref _eventAssemblyBytesCurrent, 0);
        Volatile.Write(ref _eventAssemblyBytesPeak, 0);
        Volatile.Write(ref _eventReorderBytesCurrent, 0);
        Volatile.Write(ref _eventReorderBytesPeak, 0);
        Volatile.Write(ref _eventRejects, 0);
        Volatile.Write(ref _eventExpiries, 0);

        for (int i = 0; i < _framePhaseTicks.Length; i++)
            Interlocked.Exchange(ref _framePhaseTicks[i], 0);

        for (int i = 0; i < _frameSpanTicks.Length; i++)
            Interlocked.Exchange(ref _frameSpanTicks[i], 0);
    }
}

/// <summary>物理キャストの種別。</summary>
public enum PhysicsCastType
{
    Capsule,
    Sphere,
    Ray,
    Check,
}
