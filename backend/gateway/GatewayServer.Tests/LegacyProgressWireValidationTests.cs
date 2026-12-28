extern alias gatewayapp;

using System.Reflection;

namespace GatewayServer.Tests;

public sealed class LegacyProgressWireValidationTests
{
    [Theory]
    [InlineData(0L, false, 0)]
    [InlineData(-1L, false, 0)]
    [InlineData(2147483648L, false, 0)]
    [InlineData(1L, true, 1)]
    [InlineData(2147483647L, true, 2147483647)]
    public void LegacyCountAdapter_RejectsUnrepresentableInputBeforeCasting(long count, bool accepted, int expectedCount)
    {
        MethodInfo method = typeof(gatewayapp::GatewayServer.GateWayServer).GetMethod(
            "TryGetLegacyPositiveCount",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        object[] arguments = { count, null! };

        bool result = Assert.IsType<bool>(method.Invoke(null, arguments));

        Assert.Equal(accepted, result);
        Assert.Equal(expectedCount, Assert.IsType<int>(arguments[1]));
    }
}
