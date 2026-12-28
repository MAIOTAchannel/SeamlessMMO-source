using System;
using GatewayServer;

namespace GatewayServer.Tests;

/// <summary>
/// セッション所有権リース長の設定（GATEWAY_SESSION_LEASE_SECONDS）。
/// 未設定で従来どおり 30 秒・延長 10 秒・入場 15 秒であることを回帰として固定し、
/// 延長が追いつかない短さや不正値は起動拒否にする。
/// </summary>
public sealed class GatewaySessionLeaseTests
{
    [Fact]
    public void UnsetKeepsTheThirtySecondLeaseAndItsDerivedIntervals()
    {
        Assert.True(GatewaySessionLease.TryParse(null, out TimeSpan duration));

        Assert.Equal(TimeSpan.FromSeconds(30), duration);
        Assert.Equal(TimeSpan.FromSeconds(10), GatewaySessionLease.RenewInterval(duration));
        Assert.Equal(TimeSpan.FromSeconds(15), GatewaySessionLease.AdmissionLease(duration));
    }

    [Theory]
    [InlineData("6", 6)]
    [InlineData("10", 10)]
    [InlineData("300", 300)]
    public void IntegerSecondsWithinTheRangeAreAccepted(string raw, int expectedSeconds)
    {
        Assert.True(GatewaySessionLease.TryParse(raw, out TimeSpan duration));

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), duration);
    }

    [Theory]
    [InlineData("")]
    [InlineData("5")]
    [InlineData("301")]
    [InlineData("-10")]
    [InlineData("10.5")]
    [InlineData(" 10")]
    [InlineData("ten")]
    public void OutOfRangeOrMalformedValuesAreRejected(string raw)
    {
        Assert.False(GatewaySessionLease.TryParse(raw, out _));
    }
}
