using Seamless.LoadTest;

namespace GatewayServer.Tests;

/// <summary>
/// 共有 tick から Bot の送信時刻を決める部分の検証。
///
/// ここは過去に 2 度壊れている。1 度目は送信周期をループ周期と一体にしていて
/// <c>Math.Max(1, inputHz)</c> が 1Hz 未満を握り潰し、低レートの計測ができなかった。
/// 2 度目は遅れを取り戻すまとめ送りで、指定 Hz を超える山ができていた。
/// どちらも「測定値が静かに歪む」壊れ方で、実行しても気づけない。
/// </summary>
public sealed class LoadBotScheduleTests
{
    private static readonly DateTime Start = new(2026, 9, 7, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TryTakeSend_AtTheInterval_FiresOncePerPeriod()
    {
        var schedule = new LoadBotSchedule(
            Start, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30));

        Assert.True(schedule.TryTakeSend(Start));
        Assert.False(schedule.TryTakeSend(Start + TimeSpan.FromMilliseconds(99)));
        Assert.True(schedule.TryTakeSend(Start + TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void TryTakeSend_AfterFallingBehind_DoesNotBurstToCatchUp()
    {
        var schedule = new LoadBotSchedule(
            Start, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30));

        Assert.True(schedule.TryTakeSend(Start));

        // 1 秒詰まった。10 回ぶん遅れているが、取り戻して撃ってはいけない。
        DateTime late = Start + TimeSpan.FromSeconds(1);
        Assert.True(schedule.TryTakeSend(late));
        Assert.False(schedule.TryTakeSend(late));
        Assert.False(schedule.TryTakeSend(late + TimeSpan.FromMilliseconds(50)));
        Assert.True(schedule.TryTakeSend(late + TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void TryTakeSend_BelowOneHz_StillFires()
    {
        // --input-hz 0.01 は 100 秒に 1 回。周期をループの刻みに丸めると永久に撃たなくなる。
        var schedule = new LoadBotSchedule(
            Start, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(30));

        Assert.True(schedule.TryTakeSend(Start));
        Assert.False(schedule.TryTakeSend(Start + TimeSpan.FromSeconds(99)));
        Assert.True(schedule.TryTakeSend(Start + TimeSpan.FromSeconds(100)));
    }

    [Fact]
    public void TryTakeSend_WhenSendingIsDisabled_NeverFires()
    {
        // --input-hz 0 は「送らない」。
        var schedule = new LoadBotSchedule(Start, Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(30));

        Assert.False(schedule.TryTakeSend(Start));
        Assert.False(schedule.TryTakeSend(Start + TimeSpan.FromHours(1)));
    }

    [Fact]
    public void SkipMissedSends_AfterAPause_DoesNotReleaseABurst()
    {
        var schedule = new LoadBotSchedule(
            Start, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30));

        Assert.True(schedule.TryTakeSend(Start));

        // 観測窓の境界で 5 秒止めた。溜まった期限をそのまま再開すると窓の頭に山が出る。
        DateTime resumed = Start + TimeSpan.FromSeconds(5);
        schedule.SkipMissedSends(resumed);

        Assert.True(schedule.TryTakeSend(resumed));
        Assert.False(schedule.TryTakeSend(resumed + TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public void TryTakeControl_UsesTheIntervalItIsGiven()
    {
        // Combat は 5 秒、HeavyState は 3 秒。同じ期限を共有し、シナリオごとに間隔だけが違う。
        var schedule = new LoadBotSchedule(
            Start, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30));

        Assert.False(schedule.TryTakeControl(Start, TimeSpan.FromSeconds(5)));
        Assert.True(schedule.TryTakeControl(Start + TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3)));
        Assert.False(schedule.TryTakeControl(Start + TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(3)));
        Assert.True(schedule.TryTakeControl(Start + TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void TryTakeReconnect_UsesTheDelayItIsGiven()
    {
        // Bot ごとに間隔をばらすのは呼び出し側の責務。全員が同じ間隔だと
        // Reconnect シナリオが「同時ログインの山」を測ってしまう。
        var schedule = new LoadBotSchedule(
            Start, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(20));

        Assert.False(schedule.TryTakeReconnect(Start + TimeSpan.FromSeconds(19), TimeSpan.FromSeconds(40)));
        Assert.True(schedule.TryTakeReconnect(Start + TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40)));
        Assert.False(schedule.TryTakeReconnect(Start + TimeSpan.FromSeconds(59), TimeSpan.FromSeconds(40)));
        Assert.True(schedule.TryTakeReconnect(Start + TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(40)));
    }
}
