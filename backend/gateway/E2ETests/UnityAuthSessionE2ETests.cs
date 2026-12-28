namespace Seamless.E2ETests;

/// <summary>
/// Unity の AuthClient で得た token を、通常クライアントと同じ protocol v2 の
/// SessionHello2 へ渡して remote Gateway から Zone 参加まで確認します。
/// </summary>
[Collection(MultiGatewayE2ECollection.Name)]
public sealed class UnityAuthSessionE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(35));
    private const string Password = "correct-horse-battery";

    [Fact]
    public async Task UnityAuthClient_V2SessionJoinsRemoteZone()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();
        using FakeZoneServer zone = FakeZoneServer.Start(
            cluster, 0, "Zone_Default", zoneIntId: 40, isRemoteMode: true);
        Assert.True(zone.WaitForRegistration(Timeout), cluster.DumpAll());

        string username = "unity-v2-" + Guid.NewGuid().ToString("N").Substring(0, 12);
        AuthClient.LoginResult login = await AuthClient.LoginAsync(
            cluster.AuthAddress, username, Password, autoRegister: true);
        Assert.True(login.Success, login.Error);

        using TestGameClient client = TestGameClient.Create();
        SessionOutcome outcome = client.StartSession(
            "127.0.0.1", cluster.GatewayUdpPorts[0], cluster.ConnectionKey,
            login.UserId, login.AuthToken, zone.ZoneName, Timeout, protocolVersion: 2);

        Assert.Equal(SessionOutcome.Accepted, outcome);
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout), cluster.DumpAll());
    }
}
