using Auth.V1;
using Seamless.Admin;

namespace Seamless.E2ETests;

/// <summary>build queue を未設定にしても Gateway 全体が起動し、build だけ fail-closed になることを確認します。</summary>
public sealed class AdminBuildConfigurationE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(30));

    [Fact]
    public void GatewayStartsWithoutBuildQueueAndReturnsBuildUnavailable()
    {
        using var cluster = TestCluster.Start(configureAdminBuildQueue: false);
        (string userId, string token) = Register(cluster);
        cluster.ConfigureAdminUsers(userId);
        using var zone = FakeZoneServer.Start(cluster);
        using var client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(cluster, userId, token));
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout));

        var build = new AdminRequestPacket
        {
            RequestId = Guid.NewGuid().ToString("N"), Operation = AdminOperation.BuildWorld, PayloadJson = "{}",
        };
        client.Send(build);
        AdminResultPacket? result = client.WaitForAdminResult(build.RequestId, Timeout);
        Assert.NotNull(result);
        Assert.False(result.Succeeded);
        Assert.Equal("BuildUnavailable", result.ErrorCode);
        Assert.False(cluster.Gateway.HasExited);
    }

    private static (string UserId, string Token) Register(TestCluster cluster)
    {
        (var channel, AuthService.AuthServiceClient auth) = cluster.CreateAuthClient();
        using (channel)
        {
            RegisterReply result = auth.Register(new RegisterRequest
            {
                Username = "admin_noqueue_" + Guid.NewGuid().ToString("N")[..12], Password = "admin-e2e-password",
            });
            Assert.True(result.Success, result.Error);
            return (result.UserId, result.AuthToken);
        }
    }
}
