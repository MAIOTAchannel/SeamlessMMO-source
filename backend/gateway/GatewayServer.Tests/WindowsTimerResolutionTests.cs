using Seamless.Shared;

namespace GatewayServer.Tests;

/// <summary>
/// 待ちの粒度が上がったかどうかの判定の検証。
///
/// **この判定が要る理由**: <c>timeBeginPeriod(1)</c> は粒度が上がっていなくても
/// <c>TIMERR_NOERROR</c> を返す。2026-09-07 に、戻り値が成功・<c>NtQueryTimerResolution</c> が
/// システム粒度 1.000ms を報告・それでも <c>Sleep(1)</c> は 15.63ms、という状態を実際に踏んだ
/// （Windows 11 の電力スロットリングがタイマー解決要求を無視していた）。
/// そのあいだ relay RTT には hop あたり 15.6ms の床が乗り、Gateway 側の数値は
/// 「直したはず」の記録と 5 倍ずれていた。
///
/// 上がったかどうかは**実測でしか分からない**ので、判定は実測値に対して行う。
/// 実際に上げられるかはホストの状態に依るためここでは試さない
/// （ハーネスは起動時に測って表示し、床が残っていれば結果にそう書く）。
/// </summary>
public sealed class WindowsTimerResolutionTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.99)]
    [InlineData(4.0)]
    public void IsFineGrained_AtOrUnderTheThreshold_IsTrue(double measured)
    {
        var result = new WindowsTimerResolution.Result(
            Raised: true, LeftPowerThrottling: true, MeasuredSleepMilliseconds: measured);

        Assert.True(result.IsFineGrained);
    }

    [Theory]
    [InlineData(4.01)]
    [InlineData(15.63)]
    public void IsFineGrained_AboveTheThreshold_IsFalse(double measured)
    {
        var result = new WindowsTimerResolution.Result(
            Raised: true, LeftPowerThrottling: true, MeasuredSleepMilliseconds: measured);

        Assert.False(result.IsFineGrained);
    }

    [Fact]
    public void IsFineGrained_IgnoresTheReturnValuesAndLooksOnlyAtTheMeasurement()
    {
        // 実際に踏んだ形。両方とも成功を返しているのに粒度は 15.63ms のままだった。
        var lyingSuccess = new WindowsTimerResolution.Result(
            Raised: true, LeftPowerThrottling: true, MeasuredSleepMilliseconds: 15.63);

        Assert.False(lyingSuccess.IsFineGrained);

        // 逆に、要求が通らなくても粒度が細かければ計測器としては使える
        // （別プロセスがシステムのタイマーを保持している場合など）。
        var raisedByChance = new WindowsTimerResolution.Result(
            Raised: false, LeftPowerThrottling: false, MeasuredSleepMilliseconds: 1.0);

        Assert.True(raisedByChance.IsFineGrained);
    }

    [Fact]
    public void MeasureSleepMilliseconds_ReturnsAPlausibleDuration()
    {
        double measured = WindowsTimerResolution.MeasureSleepMilliseconds();

        // 1ms 未満で返るなら測れていない（Sleep(1) が 1ms を下回ることはない）。
        Assert.InRange(measured, 0.9, 100.0);
    }
}
