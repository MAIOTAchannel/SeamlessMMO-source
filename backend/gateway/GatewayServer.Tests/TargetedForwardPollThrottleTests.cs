extern alias gatewayapp;

using Production = gatewayapp::GatewayServer;

namespace GatewayServer.Tests;

public sealed class TargetedForwardPollThrottleTests
{
    [Fact]
    public void IdlePollIsSuppressedUntilTwentyMillisecondBoundary()
    {
        DateTime now = new(2026, 9, 21, 12, 0, 0, DateTimeKind.Utc);
        DateTime next = DateTime.MinValue;

        Assert.True(Production.GateWayServer.TryScheduleTargetedForwardPoll(now, ref next));
        Assert.Equal(now.AddMilliseconds(20), next);
        Assert.False(Production.GateWayServer.TryScheduleTargetedForwardPoll(now.AddMilliseconds(19), ref next));
        Assert.True(Production.GateWayServer.TryScheduleTargetedForwardPoll(now.AddMilliseconds(20), ref next));
    }

    [Fact]
    public void FullBatchCanReopenPollOnNextTransportTick()
    {
        DateTime now = new(2026, 9, 21, 12, 0, 0, DateTimeKind.Utc);
        DateTime next = now.AddMilliseconds(20);

        Production.GateWayServer.CompleteTargetedForwardPoll(128, 128, ref next);

        Assert.Equal(DateTime.MinValue, next);
        Assert.True(Production.GateWayServer.TryScheduleTargetedForwardPoll(now.AddMilliseconds(1), ref next));
    }

    [Fact]
    public void PartialBatchKeepsIdleBackoff()
    {
        DateTime next = new DateTime(2026, 9, 21, 12, 0, 0, DateTimeKind.Utc).AddMilliseconds(20);
        DateTime expected = next;

        Production.GateWayServer.CompleteTargetedForwardPoll(1, 128, ref next);

        Assert.Equal(expected, next);
    }
}
