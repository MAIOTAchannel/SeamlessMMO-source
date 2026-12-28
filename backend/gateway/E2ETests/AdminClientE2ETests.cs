using Auth.V1;
using Seamless.Admin;

namespace Seamless.E2ETests;

public sealed class AdminClientE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(30));

    [Fact]
    public void AdminCapabilitiesRequireServerAllowlistEvenWhenClientClaimsAdminIdentity()
    {
        using var cluster = TestCluster.Start();
        var (userId, token) = Register(cluster);
        using var zone = FakeZoneServer.Start(cluster);
        using var client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(cluster, userId, token));
        var request = new AdminRequestPacket
        {
            RequestId = Guid.NewGuid().ToString("D"), AdminUserId = userId,
            Operation = AdminOperation.GetCapabilities, PayloadJson = "{}",
        };
        client.Send(request);
        AdminResultPacket? result = client.WaitForAdminResult(request.RequestId, Timeout);
        Assert.NotNull(result);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public void AuthorizedAdminCanListPhysicalInstancesAndMoveThroughExistingTransfer()
    {
        using var cluster = TestCluster.Start();
        var (userId, token) = Register(cluster);
        cluster.ConfigureAdminUsers(userId);
        using var source = FakeZoneServer.Start(cluster, zoneIntId: 1, zoneName: "Zone_Default");
        using var destination = FakeZoneServer.Start(cluster, zoneIntId: 2, zoneName: "Zone_AdminDestination");
        var (destinationUserId, destinationToken) = Register(cluster);
        using var destinationClient = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, destinationClient.StartSession(cluster, destinationUserId, destinationToken, destination.ZoneName));
        Assert.True(destination.WaitForRegistration(Timeout));
        using var client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(cluster, userId, token));
        Assert.True(source.WaitForJoin(client.SessionId, Timeout));
        var list = new AdminRequestPacket
        {
            RequestId = Guid.NewGuid().ToString("D"), Operation = AdminOperation.ListZones, PayloadJson = "{}",
        };
        client.Send(list);
        AdminResultPacket? listed = client.WaitForAdminResult(list.RequestId, Timeout);
        Assert.True(listed is not null, "ListZones result missing" + Environment.NewLine + cluster.DumpAll());
        Assert.True(listed.Succeeded, listed.ErrorCode);
        Assert.Contains(destination.ZoneManagerId, listed.PayloadJson);

        var move = new AdminRequestPacket
        {
            RequestId = Guid.NewGuid().ToString("D"), Operation = AdminOperation.TransferPlayer,
            TargetZoneName = destination.ZoneName, TargetZoneInstanceId = destination.ZoneManagerId,
            TargetZoneBootLifecycleId = destination.BootLifecycleId,
            PayloadJson = "{}",
        };
        client.Send(move);
        AdminResultPacket? moved = client.WaitForAdminResult(move.RequestId, Timeout);
        Assert.NotNull(moved);
        Assert.True(moved.Succeeded, moved.ErrorCode);
        Assert.True(destination.WaitForJoin(client.SessionId, Timeout));
    }

    private static (string UserId, string Token) Register(TestCluster cluster)
    {
        var (channel, auth) = cluster.CreateAuthClient();
        using (channel)
        {
            RegisterReply result = auth.Register(new RegisterRequest
            {
                Username = "admin_e2e_" + Guid.NewGuid().ToString("N")[..12], Password = "admin-e2e-password",
            });
            Assert.True(result.Success, result.Error);
            return (result.UserId, result.AuthToken);
        }
    }
}
