using System.Net.Sockets;

namespace Seamless.E2ETests;

/// <summary>Remote production Gateway rejects every legacy database selector before binding a listener.</summary>
public sealed class GatewayRemoteArtifactStartupE2ETests
{
    [Theory]
    [InlineData("PROGRESS_STORE")]
    [InlineData("PROGRESS_DB_PATH")]
    [InlineData("PROGRESS_POSTGRES_CONNECTION_STRING")]
    public void LegacyDatabaseEnvironment_IsRejectedBeforeListen_WithoutLoggingItsValue(string variable)
    {
        string marker = $"do-not-log-{Guid.NewGuid():N}";
        int clientPort = TestPaths.FreeUdpPort();
        int zonePort = FreeUdpPortExcept(clientPort);
        int metricsPort = TestPaths.FreeTcpPort();
        var environment = new Dictionary<string, string>
        {
            ["GATEWAY_ENVIRONMENT"] = "Development",
            ["AUTH_TOKEN_SECRET"] = $"auth-{Guid.NewGuid():N}",
            ["GATEWAY_SERVER_SECRET"] = $"server-{Guid.NewGuid():N}",
            ["GATEWAY_CONNECTION_KEY"] = $"connection-{Guid.NewGuid():N}",
            ["GATEWAY_PROGRESS_MODE"] = "remote",
            ["PROGRESS_SERVICE_ADDRESS"] = "http://127.0.0.1:1",
            ["PROGRESS_SERVICE_SECRET"] = $"progress-{Guid.NewGuid():N}",
            ["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"] = $"validator-{Guid.NewGuid():N}",
            // Remote startup requires a distinct 32-byte handoff secret before the legacy database checks can run.
            ["ZONE_TRANSFER_HANDOFF_SECRET"] = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            ["GATEWAY_REALTIME_STORE"] = "redis",
            ["GATEWAY_REDIS_CONNECTION_STRING"] = "127.0.0.1:1",
            ["GATEWAY_UDP_PORT"] = clientPort.ToString(),
            ["GATEWAY_ZONE_UDP_PORT"] = zonePort.ToString(),
            ["GATEWAY_METRICS_PORT"] = metricsPort.ToString(),
            [variable] = marker,
        };

        using ServerProcess gateway = ServerProcess.Start(
            "GatewayServer-remote-rejection",
            "GatewayRemoteServerDll",
            environment);

        Assert.True(gateway.WaitForExit(TimeSpan.FromSeconds(10)), gateway.DumpOutput());
        Assert.Equal(78, gateway.ExitCode);
        string output = gateway.DumpOutput();
        Assert.Contains($"GatewayServer rejects legacy database configuration ({variable}).", output, StringComparison.Ordinal);
        Assert.DoesNotContain(marker, output, StringComparison.Ordinal);
        Assert.DoesNotContain("Gateway listening on UDP", output, StringComparison.Ordinal);
        AssertPortIsClosed(metricsPort);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("legacy")]
    [InlineData("tradeproof")]
    public void NonRemoteMode_IsRejectedBeforeListen(string? mode)
    {
        int clientPort = TestPaths.FreeUdpPort();
        int zonePort = FreeUdpPortExcept(clientPort);
        int metricsPort = TestPaths.FreeTcpPort();
        var environment = new Dictionary<string, string>
        {
            ["GATEWAY_ENVIRONMENT"] = "Development",
            ["AUTH_TOKEN_SECRET"] = $"auth-{Guid.NewGuid():N}",
            ["GATEWAY_SERVER_SECRET"] = $"server-{Guid.NewGuid():N}",
            ["GATEWAY_CONNECTION_KEY"] = $"connection-{Guid.NewGuid():N}",
            ["GATEWAY_UDP_PORT"] = clientPort.ToString(),
            ["GATEWAY_ZONE_UDP_PORT"] = zonePort.ToString(),
            ["GATEWAY_METRICS_PORT"] = metricsPort.ToString(),
        };
        if (mode is not null) environment["GATEWAY_PROGRESS_MODE"] = mode;

        using ServerProcess gateway = ServerProcess.Start(
            "GatewayServer-mode-rejection",
            "GatewayRemoteServerDll",
            environment);

        Assert.True(gateway.WaitForExit(TimeSpan.FromSeconds(10)), gateway.DumpOutput());
        Assert.Equal(78, gateway.ExitCode);
        string output = gateway.DumpOutput();
        Assert.Contains("GatewayServer requires GATEWAY_PROGRESS_MODE=remote.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Gateway listening on UDP", output, StringComparison.Ordinal);
        AssertPortIsClosed(metricsPort);
    }

    private static int FreeUdpPortExcept(int usedPort)
    {
        int port;
        do port = TestPaths.FreeUdpPort(); while (port == usedPort);
        return port;
    }

    private static void AssertPortIsClosed(int port)
    {
        using var client = new TcpClient();
        Assert.Throws<SocketException>(() => client.Connect("127.0.0.1", port));
    }
}
