using Xunit;

namespace Seamless.E2ETests;

internal sealed class WindowsTcpOwnershipFactAttribute : FactAttribute
{
    public WindowsTcpOwnershipFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "TCP listener ownership is only implemented on Windows.";
    }
}

/// <summary>
/// サーバーのポートを別のプロセスに取られた状況の検証。
/// テストのクラスタは、番号を先に選んでからサーバーを起動する。その間に別のプロセスがその番号で
/// 待ち受けると、起動待ちが「起動した」と誤認し、テストが別のサーバーにつながる。
/// </summary>
public sealed class PortOwnershipE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(30));

    [WindowsTcpOwnershipFact]
    public void WaitForTcpPort_RefusesAPortThatAnotherProcessAnswers()
    {
        using NotFoundHttpServer other = NotFoundHttpServer.Start();
        using ServerProcess zoneManager = ServerProcess.Start(
            "ZoneManagerServer", "ZoneManagerServerDll", new Dictionary<string, string>
            {
                ["ZONEMANAGER_GRPC_PORT"] = other.Port.ToString(),
                ["ZONE_OUTBOX_LEASE_ACTIVE_SECRET"] = "port-ownership-active-" + Guid.NewGuid().ToString("N"),
                ["ZONE_OUTBOX_LEASE_RECOVERY_SECRET"] = "port-ownership-recovery-" + Guid.NewGuid().ToString("N"),
                ["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"] = "port-ownership-validator-" + Guid.NewGuid().ToString("N"),
            });

        PortTakenException error = Assert.Throws<PortTakenException>(() => zoneManager.WaitForTcpPort(other.Port, Timeout));

        Assert.Contains(other.Port.ToString(), error.Message, StringComparison.Ordinal);
        Assert.Contains("ZoneManagerServer", error.Message, StringComparison.Ordinal);
    }

    [WindowsTcpOwnershipFact]
    public void Cluster_StartsOnAnotherPortWhenTheZoneManagerPortIsTaken()
    {
        using NotFoundHttpServer other = NotFoundHttpServer.Start();
        using TestCluster cluster = TestCluster.Start(zoneManagerPortForTest: other.Port);

        // ZoneManager への登録が通ること。ポートを取られたまま進むと、ここが gRPC Unimplemented で落ちる。
        using FakeZoneServer zone = FakeZoneServer.Start(cluster, "Zone_Default", zoneIntId: 1);

        Assert.NotEqual(other.Port, cluster.ZoneManagerPort);
        // やり直しは 1 回だけで、記録に残る（黙って取り直さない）。
        string note = Assert.Single(cluster.StartupNotes);
        Assert.Contains("ZoneManagerServer", note, StringComparison.Ordinal);
        Assert.Contains(other.Port.ToString(), note, StringComparison.Ordinal);
        Assert.Contains(note, cluster.DumpAll(), StringComparison.Ordinal);
        Assert.False(cluster.ZoneManager.HasExited, cluster.DumpAll());
        Assert.Equal(0, other.Requests);
    }

    [WindowsTcpOwnershipFact]
    public async Task Cluster_StartsOnAnotherPortWhenTheGatewayMetricsPortIsTaken()
    {
        using NotFoundHttpServer other = NotFoundHttpServer.Start();
        using TestCluster cluster = TestCluster.Start(gatewayMetricsPortForTest: other.Port);

        Assert.NotEqual(other.Port, cluster.GatewayMetricsPort);
        Assert.False(cluster.Gateway.HasExited, cluster.DumpAll());
        using var http = new HttpClient { Timeout = Timeout };
        using HttpResponseMessage response = await http.GetAsync($"http://127.0.0.1:{cluster.GatewayMetricsPort}/metrics");
        response.EnsureSuccessStatusCode();

        string note = Assert.Single(cluster.StartupNotes, note => note.Contains("GatewayServer", StringComparison.Ordinal));
        Assert.Contains(other.Port.ToString(), note, StringComparison.Ordinal);
        Assert.Contains(note, cluster.DumpAll(), StringComparison.Ordinal);
        Assert.Equal(0, other.Requests);
    }
}
