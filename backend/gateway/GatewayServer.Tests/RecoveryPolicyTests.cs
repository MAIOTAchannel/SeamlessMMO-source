using System.Diagnostics;
using GatewayServer;

namespace GatewayServer.Tests;

public sealed class RecoveryPolicyTests
{
    [Fact]
    public void SelectPreferredZoneNameUsesPreviousZoneOnlyForFirstAttempt()
    {
        Assert.Equal("Zone_Load3", RecoveryPolicy.SelectPreferredZoneName("Zone_Load3", retryCount: 0));
        Assert.Null(RecoveryPolicy.SelectPreferredZoneName("Zone_Load3", retryCount: 1));
    }

    [Fact]
    public void HasExceededDeadlineUsesMonotonicElapsedTime()
    {
        long start = Stopwatch.GetTimestamp();
        long beforeDeadline = start + (long)(19.9 * Stopwatch.Frequency);
        long atDeadline = start + (long)(20 * Stopwatch.Frequency);

        Assert.False(RecoveryPolicy.HasExceededDeadline(start, beforeDeadline, TimeSpan.FromSeconds(20)));
        Assert.True(RecoveryPolicy.HasExceededDeadline(start, atDeadline, TimeSpan.FromSeconds(20)));
    }
}
