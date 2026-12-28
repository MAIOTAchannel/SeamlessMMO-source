using Xunit;

namespace Seamless.E2ETests;

/// <summary>
/// remote 構成の Gateway が、Progress への 3 つの期限を、それぞれの環境変数から読み、
/// 実際に使う値を起動時に 1 行で出すことを検証します。
///   clientRequest    … 1 回の要求の期限（GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS、既定 3 秒）
///   clientQueue      … 全体の同時数の枠の待ち（GATEWAY_PROGRESS_CLIENT_QUEUE_TIMEOUT_SECONDS、既定 1 秒）
///   coordinatorQueue … 利用者ごとの待ち（GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS、既定 1 秒）
/// 要求の期限は、読むコードがないまま k8s に設定されていた（設定が効いていなかった）。
/// </summary>
public sealed class GatewayProgressTimeoutE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(30));

    [Fact]
    public async Task RemoteGateway_LogsTheDefaultProgressTimeoutsWhenUnset()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();

        cluster.Gateway(0).WaitForOutput(
            "Gateway progress timeouts: clientQueue=1s clientRequest=3s coordinatorQueue=1s", Timeout);
    }

    /// <summary>
    /// k8s と同じ形の設定。要求の期限と、利用者ごとの待ちだけを設定する。
    /// 利用者ごとの待ちの変数は、同時数の枠の待ちには効かない（既定の 1 秒のまま）。
    /// </summary>
    [Fact]
    public async Task RemoteGateway_UsesTheRequestAndCoordinatorQueueTimeoutsWithoutChangingTheClientQueue()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync(
            new Dictionary<string, string>
            {
                ["GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS"] = "7",
                ["GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS"] = "2",
            });

        cluster.Gateway(0).WaitForOutput(
            "Gateway progress timeouts: clientQueue=1s clientRequest=7s coordinatorQueue=2s", Timeout);
        cluster.Gateway(1).WaitForOutput(
            "Gateway progress timeouts: clientQueue=1s clientRequest=7s coordinatorQueue=2s", Timeout);
    }

    /// <summary>同時数の枠の待ちだけを設定する。利用者ごとの待ちと要求の期限は、既定値のまま。</summary>
    [Fact]
    public async Task RemoteGateway_UsesTheClientQueueTimeoutWithoutChangingTheOtherTwo()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync(
            new Dictionary<string, string> { ["GATEWAY_PROGRESS_CLIENT_QUEUE_TIMEOUT_SECONDS"] = "4" });

        cluster.Gateway(0).WaitForOutput(
            "Gateway progress timeouts: clientQueue=4s clientRequest=3s coordinatorQueue=1s", Timeout);
    }
}
