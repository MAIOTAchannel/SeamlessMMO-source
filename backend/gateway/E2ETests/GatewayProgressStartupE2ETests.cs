using System.Net.Sockets;

namespace Seamless.E2ETests;

/// <summary>remote Gateway が不正な Progress の期限設定を黙って既定値に戻さず、待ち受け前に停止することを検証します。</summary>
public sealed class GatewayProgressStartupE2ETests
{
    /// <summary>
    /// Progress への期限の 3 つの変数（要求の期限、同時数の枠の待ち、利用者ごとの待ち）は、どれも 1〜30 の整数で
    /// なければ起動を拒否する（黙って既定値に戻さない）。正しい値で起動できることは
    /// <see cref="GatewayProgressTimeoutE2ETests"/> が確かめる。
    /// </summary>
    [Theory]
    [InlineData("GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS", "abc")]
    [InlineData("GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS", "0")]
    [InlineData("GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS", "31")]
    [InlineData("GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS", "-5")]
    [InlineData("GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS", "1.5")]
    [InlineData("GATEWAY_PROGRESS_CLIENT_QUEUE_TIMEOUT_SECONDS", "abc")]
    [InlineData("GATEWAY_PROGRESS_CLIENT_QUEUE_TIMEOUT_SECONDS", "0")]
    [InlineData("GATEWAY_PROGRESS_CLIENT_QUEUE_TIMEOUT_SECONDS", "31")]
    [InlineData("GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS", "abc")]
    [InlineData("GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS", "31")]
    public void InvalidProgressTimeout_ExitsBeforeListening(string variable, string value)
    {
        int clientPort = TestPaths.FreeUdpPort();
        int zonePort = FreeUdpPortExcept(clientPort);
        int metricsPort = TestPaths.FreeTcpPort();

        using ServerProcess gateway = StartRemoteGateway(
            clientPort, zonePort, metricsPort, new Dictionary<string, string> { [variable] = value });

        Assert.True(gateway.WaitForExit(TimeSpan.FromSeconds(10)), gateway.DumpOutput());
        Assert.Equal(78, gateway.ExitCode);
        string output = gateway.DumpOutput();
        Assert.Contains("[FATAL] Gateway startup failed: InvalidOperationException", output);
        Assert.DoesNotContain("Gateway listening on UDP", output, StringComparison.Ordinal);
        AssertPortIsClosed(metricsPort);
    }

    /// <summary>
    /// 期限の設定は起動の最初に検査されるので、Redis と ProgressServer は起動しない。
    /// 接続先には誰も待ち受けていない loopback の番号を渡す。
    /// </summary>
    private static ServerProcess StartRemoteGateway(
        int clientPort, int zonePort, int metricsPort, IReadOnlyDictionary<string, string> extraEnvironment)
        => ServerProcess.Start(
            "GatewayServer",
            "GatewayRemoteServerDll",
            new Dictionary<string, string>(extraEnvironment)
            {
                ["GATEWAY_ENVIRONMENT"] = "Production",
                ["GATEWAY_PROGRESS_MODE"] = "remote",
                ["AUTH_TOKEN_SECRET"] = $"auth-{Guid.NewGuid():N}",
                ["GATEWAY_SERVER_SECRET"] = $"server-{Guid.NewGuid():N}",
                ["GATEWAY_CONNECTION_KEY"] = $"connection-{Guid.NewGuid():N}",
                ["GATEWAY_ID"] = $"progress-startup-{Guid.NewGuid():N}",
                ["GATEWAY_REALTIME_STORE"] = "redis",
                ["GATEWAY_REDIS_CONNECTION_STRING"] = $"127.0.0.1:{TestPaths.FreeTcpPort()}",
                ["GATEWAY_REDIS_PREFIX"] = $"progress-startup-{Guid.NewGuid():N}",
                ["PROGRESS_SERVICE_ADDRESS"] = $"http://127.0.0.1:{TestPaths.FreeTcpPort()}",
                ["PROGRESS_SERVICE_SECRET"] = $"progress-{Guid.NewGuid():N}",
                ["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"] = $"validator-{Guid.NewGuid():N}",
                ["ZONE_TRANSFER_HANDOFF_SECRET"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                ["GATEWAY_UDP_PORT"] = clientPort.ToString(),
                ["GATEWAY_ZONE_UDP_PORT"] = zonePort.ToString(),
                ["GATEWAY_METRICS_PORT"] = metricsPort.ToString(),
            });

    private static int FreeUdpPortExcept(int usedPort)
    {
        int port;
        do
        {
            port = TestPaths.FreeUdpPort();
        }
        while (port == usedPort);

        return port;
    }

    private static void AssertPortIsClosed(int port)
    {
        using var client = new TcpClient();
        Assert.Throws<SocketException>(() => client.Connect("127.0.0.1", port));
    }
}
