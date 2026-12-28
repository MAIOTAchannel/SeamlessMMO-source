using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Seamless.Shared;

/// <summary>
/// Windows のスリープ粒度を 1ms へ上げ、**実際に上がったかを測って返す**小さなラッパー。
///
/// 既定の粒度は 15.6ms で、<c>Task.Delay(1)</c> も <c>Thread.Sleep(1)</c> も次の 15.6ms 刻みまで
/// 起きません。ポーリングループを 1ms 間隔で回しているつもりでも実際には 15.6ms 間隔になり、
/// 往復で 4 hop を跨ぐ relay RTT には 60ms 前後が計測器由来で乗ります。
///
/// 上げる要求は 2 段階ある。どちらか片方でも欠けると効きません。
///
/// 1. <c>timeBeginPeriod(1)</c>。Windows 10 2004 以降、この設定は**呼び出したプロセスにだけ**効きます。
/// 2. **電力スロットリング（EcoQoS）から抜けること。** Windows 11 は、前面に無いプロセスの
///    タイマー解決要求を既定で無視します。この状態だと <c>timeBeginPeriod</c> は
///    <c>TIMERR_NOERROR</c> を返しますが、待ちは 15.6ms 刻みのままです。
///
/// 実際にそれで嵌まっている（2026-09-07）。`timeBeginPeriod(1)` は成功を返し、
/// `NtQueryTimerResolution` はシステム粒度 1.000ms を報告し、それでも `Sleep(1)` は 15.63ms だった。
/// **戻り値が成功であることは、粒度が上がった証拠にならない。**
/// だから <see cref="TryRaise"/> は測った値を返し、呼び出し側はそれを表示・記録します。
/// </summary>
public static class WindowsTimerResolution
{
    /// <summary>粒度を上げようとした結果。</summary>
    /// <param name="Raised"><c>timeBeginPeriod(1)</c> が成功したか。</param>
    /// <param name="LeftPowerThrottling">
    /// タイマー解決要求を無視する電力スロットリングから抜けられたか。
    /// Windows 11 未満では API が無いため <c>false</c> になるが、その場合は元々無視されない。
    /// </param>
    /// <param name="MeasuredSleepMilliseconds">
    /// <c>Thread.Sleep(1)</c> の実測中央値（ミリ秒）。**これが唯一の証拠。**
    /// 1〜2ms なら効いている。15ms 前後なら効いていない。
    /// </param>
    public readonly record struct Result(
        bool Raised,
        bool LeftPowerThrottling,
        double MeasuredSleepMilliseconds)
    {
        /// <summary>計測器の床として使える粒度が得られたか。</summary>
        public bool IsFineGrained => MeasuredSleepMilliseconds <= AcceptableSleepMilliseconds;

        /// <summary>人が読む 1 行。</summary>
        /// <returns>状態を説明する文字列。</returns>
        public override string ToString()
            => $"timeBeginPeriod={(Raised ? "成功" : "失敗")} / "
               + $"電力スロットリング離脱={(LeftPowerThrottling ? "成功" : "未適用")} / "
               + $"実測 Sleep(1)={MeasuredSleepMilliseconds:F2}ms";
    }

    /// <summary>
    /// ここを超えていたら「粒度が上がっていない」とみなす閾値。
    /// 上がっていれば 1〜2ms、上がっていなければ 15.6ms なので、間のどこでもよい。
    /// </summary>
    public const double AcceptableSleepMilliseconds = 4.0;

    private const uint TimerrNoError = 0;
    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingCurrentVersion = 1;
    private const uint IgnoreTimerResolution = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr process,
        int informationClass,
        ref ProcessPowerThrottlingState information,
        uint informationSize);

    /// <summary>
    /// 粒度を 1ms へ上げ、上がったかどうかを実測して返します。
    /// </summary>
    /// <returns>
    /// 実測値を含む結果。Windows 以外では
    /// <see cref="Result.MeasuredSleepMilliseconds"/> だけが埋まります。
    /// </returns>
    /// <remarks>
    /// 失敗しても待ちが粗くなるだけなので、呼び出し側は続行してかまいません。
    /// ただし **その実行の relay RTT は計測器の床を含む**ので、結果にそう書き残すこと。
    /// </remarks>
    public static Result TryRaise()
    {
        if (!OperatingSystem.IsWindows())
            return new Result(false, false, MeasureSleepMilliseconds());

        bool leftThrottling = TryLeaveTimerResolutionThrottling();
        bool raised = TryBeginPeriod();

        return new Result(raised, leftThrottling, MeasureSleepMilliseconds());
    }

    /// <summary>
    /// タイマー解決要求を無視する電力スロットリングから抜けます。
    /// </summary>
    /// <returns>抜けられた場合は <c>true</c>。</returns>
    /// <remarks>
    /// <c>ControlMask</c> に <c>IGNORE_TIMER_RESOLUTION</c> を立て <c>StateMask</c> を 0 にすると、
    /// 「タイマー解決要求を常に尊重する」の意味になります（既定の「システムに任せる」から明示的に外す）。
    /// Windows 11 より前には無い情報クラスなので、失敗しても構いません。
    /// </remarks>
    private static bool TryLeaveTimerResolutionThrottling()
    {
        var state = new ProcessPowerThrottlingState
        {
            Version = PowerThrottlingCurrentVersion,
            ControlMask = IgnoreTimerResolution,
            StateMask = 0,
        };

        try
        {
            return SetProcessInformation(
                GetCurrentProcess(),
                ProcessPowerThrottling,
                ref state,
                (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool TryBeginPeriod()
    {
        try
        {
            return TimeBeginPeriod(1) == TimerrNoError;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// <c>Thread.Sleep(1)</c> が実際に何ミリ秒かかるかを測ります。
    /// </summary>
    /// <returns>中央値（ミリ秒）。</returns>
    /// <remarks>
    /// 平均ではなく中央値を返すのは、他プロセスに割り込まれた 1 回で全体が歪まないようにするため。
    /// 15 回で 20ms 程度しかかからない（粒度が粗いときで 230ms 程度）ので、起動時に 1 回測って構いません。
    /// </remarks>
    public static double MeasureSleepMilliseconds()
    {
        const int samples = 15;
        var observed = new double[samples];

        for (int i = 0; i < samples; i++)
        {
            long start = Stopwatch.GetTimestamp();
            Thread.Sleep(1);
            observed[i] = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        }

        Array.Sort(observed);
        return observed[samples / 2];
    }

    /// <summary>上げた粒度を戻します。<see cref="TryRaise"/> が成功したときだけ呼びます。</summary>
    public static void Release()
    {
        try
        {
            TimeEndPeriod(1);
        }
        catch (DllNotFoundException)
        {
            // 上げられた以上は存在するが、戻せなくてもプロセス終了で解放される。
        }
        catch (EntryPointNotFoundException)
        {
            // 同上。
        }
    }
}
