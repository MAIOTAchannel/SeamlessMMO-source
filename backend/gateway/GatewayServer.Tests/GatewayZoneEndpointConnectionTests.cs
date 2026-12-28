extern alias gatewayapp;

using System.Runtime.CompilerServices;
using Production = gatewayapp::GatewayServer;
using Xunit;

namespace GatewayServer.Tests;

public sealed class GatewayZoneEndpointConnectionTests
{
    private static readonly (string Ip, int Port) Endpoint = ("192.0.2.10", 7777);

    [Fact]
    public void CurrentRegisteredEndpointSuppressesAdditionalConnectionAttempt()
    {
        Production.ZoneConnection current = Registration();
        var registrations = new Dictionary<(string Ip, int Port), Production.ZoneConnection>
        {
            [Endpoint] = current,
        };

        Assert.False(Production.GateWayServer.ShouldAttemptZoneEndpointConnection(
            registrations, Endpoint, registration => ReferenceEquals(registration, current)));
    }

    [Fact]
    public void MissingRegisteredEndpointAllowsConnectionAttempt()
    {
        var registrations = new Dictionary<(string Ip, int Port), Production.ZoneConnection>();

        Assert.True(Production.GateWayServer.ShouldAttemptZoneEndpointConnection(
            registrations, Endpoint, _ => throw new InvalidOperationException("No registration should be inspected.")));
    }

    [Fact]
    public void StaleRegisteredEndpointAllowsReplacementConnectionAttempt()
    {
        var registrations = new Dictionary<(string Ip, int Port), Production.ZoneConnection>
        {
            [Endpoint] = Registration(),
        };

        Assert.True(Production.GateWayServer.ShouldAttemptZoneEndpointConnection(
            registrations, Endpoint, _ => false));
    }

    private static Production.ZoneConnection Registration() =>
        (Production.ZoneConnection)RuntimeHelpers.GetUninitializedObject(typeof(Production.ZoneConnection));
}
