using GatewayServer;

public sealed class DevelopmentScenarioCommandGateTests
{
    [Fact]
    public void TwoAuthenticatedUsers_AllowAtoAAndRejectAtoBAtTypedGatewayBoundary()
    {
        Assert.True(DevelopmentScenarioCommandGate.IsAllowed(true, authenticatedClient: true, hasCurrentZone: true,
            DevelopmentScenarioCommandGate.SelfDeath, entityId: 10));
        Assert.False(DevelopmentScenarioCommandGate.IsAllowed(true, authenticatedClient: true, hasCurrentZone: true,
            DevelopmentScenarioCommandGate.SelfDeath, entityId: 0));
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void GatewayGate_FailsClosedWithoutEveryAuthorityBoundary(bool enabled, bool authenticated, bool currentZone)
    {
        Assert.False(DevelopmentScenarioCommandGate.IsAllowed(enabled, authenticated, currentZone,
            DevelopmentScenarioCommandGate.Probe, entityId: 10));
    }
}
