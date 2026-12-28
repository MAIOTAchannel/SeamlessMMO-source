extern alias gatewayapp;

using Production = gatewayapp::GatewayServer;

namespace GatewayServer.Tests;

public sealed class GatewayEventNetworkCapacityValidationTests
{
    [Fact]
    public void RemoteRequiresBothPositiveAndCheckedCapacityInputs()
    {
        Create(2, 3).ValidateEventCapacity(Production.GatewayProgressStartupPath.Remote);

        Assert.Throws<InvalidOperationException>(() => Create(0, 3).ValidateEventCapacity(Production.GatewayProgressStartupPath.Remote));
        Assert.Throws<InvalidOperationException>(() => Create(2, 0).ValidateEventCapacity(Production.GatewayProgressStartupPath.Remote));
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(int.MaxValue, int.MaxValue).ValidateEventCapacity(Production.GatewayProgressStartupPath.Remote));
    }

    [Fact]
    public void NonRemoteRequiresBothCapacityInputsToBeZero()
    {
        Create(0, 0).ValidateEventCapacity(Production.GatewayProgressStartupPath.Reject);

        Assert.Throws<InvalidOperationException>(() => Create(1, 0).ValidateEventCapacity(Production.GatewayProgressStartupPath.Reject));
        Assert.Throws<InvalidOperationException>(() => Create(0, 1).ValidateEventCapacity(Production.GatewayProgressStartupPath.Reject));
    }

    private static Production.GatewayStartupOptions Create(int maximumActivePlacements, int maximumRegisteredZones) => new(
        Security: null!,
        Identity: null!,
        RealtimeOptions: null!,
        BootUtc: default,
        ZoneManagerAddress: null!,
        StartupPath: Production.GatewayProgressStartupPath.Remote,
        ClientPort: 0,
        ZonePort: 0,
        ClientProtocol: 2,
        ZoneOutboxMaximumActivePlacements: maximumActivePlacements,
        GatewayMaximumRegisteredZones: maximumRegisteredZones);
}
