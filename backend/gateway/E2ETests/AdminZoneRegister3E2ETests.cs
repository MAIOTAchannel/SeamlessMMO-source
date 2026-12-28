using System.Text.Json;
using Auth.V1;
using Seamless.Admin;

namespace Seamless.E2ETests;

/// <summary>V3 registration の process boot fence が Gateway admin command まで同一値で伝わることを検証します。</summary>
public sealed class AdminZoneRegister3E2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(30));

    [Fact]
    public void ZoneRegister3PublishesExactBootFenceAndReceivesAdminCommand()
    {
        using var cluster = TestCluster.Start();
        (string userId, string token) = Register(cluster);
        cluster.ConfigureAdminUsers(userId);
        using var zone = FakeZoneServer.Start(cluster, useZoneRegister3: true);
        using var client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(cluster, userId, token));
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout));
        Assert.True(zone.IsRegistered);

        var zonesRequest = new AdminRequestPacket { RequestId = Guid.NewGuid().ToString("N"), Operation = AdminOperation.ListZones, PayloadJson = "{}" };
        client.Send(zonesRequest);
        AdminResultPacket? listed = client.WaitForAdminResult(zonesRequest.RequestId, Timeout);
        Assert.True(listed is not null, "ListZones result missing" + Environment.NewLine + cluster.DumpAll());
        Assert.True(listed.Succeeded, listed.ErrorCode);
        AdminZoneListDto zoneList = JsonSerializer.Deserialize<AdminZoneListDto>(listed.PayloadJson, new JsonSerializerOptions { IncludeFields = true })!;
        AdminZoneDto registered = Assert.Single(zoneList.Zones, item => item.ZoneInstanceId == zone.ZoneManagerId);
        Assert.Equal(zone.BootLifecycleId, registered.BootLifecycleId);

        var snapshot = new AdminRequestPacket { RequestId = Guid.NewGuid().ToString("N"), Operation = AdminOperation.GetSnapshot, PayloadJson = "{}" };
        client.Send(snapshot);
        Assert.True(zone.WaitForAdminCommand(snapshot.RequestId, Timeout));
        ZoneAdminCommandPacket command = Assert.Single(zone.AdminCommands, item => item.RequestId == snapshot.RequestId);
        Assert.Equal(zone.BootLifecycleId, command.TargetZoneBootLifecycleId);
        zone.ReplyAdminCommand(command, true, worldId: "world1", worldRevision: 1, payloadJson: "{}");
        AdminResultPacket? result = client.WaitForAdminResult(snapshot.RequestId, Timeout);
        Assert.NotNull(result);
        Assert.True(result.Succeeded, result.ErrorCode);
    }

    [Theory]
    [InlineData(2, null)]
    [InlineData(3, "")]
    public void ZoneRegister3RejectsInvalidProtocolOrBootIdentity(int protocolVersion, string? bootLifecycleId)
    {
        using var cluster = TestCluster.Start();
        using var zone = FakeZoneServer.Start(cluster, useZoneRegister3: true,
            zoneRegister3ProtocolVersion: protocolVersion, zoneRegister3BootLifecycleIdOverride: bootLifecycleId);
        (string userId, string token) = Register(cluster);
        using var client = TestGameClient.Create();
        // 接続要求は Gateway の outbound Zone handshake を起動する。registration が fail-closed
        // なので client session 自体は Accepted にならなくてよい。
        _ = client.StartSession(cluster, userId, token);

        Assert.True(zone.WaitForDisconnect(Timeout));
        Assert.False(zone.IsRegistered);
    }

    private static (string UserId, string Token) Register(TestCluster cluster)
    {
        (var channel, AuthService.AuthServiceClient auth) = cluster.CreateAuthClient();
        using (channel)
        {
            RegisterReply result = auth.Register(new RegisterRequest
            {
                Username = "admin_register3_" + Guid.NewGuid().ToString("N")[..12], Password = "admin-e2e-password",
            });
            Assert.True(result.Success, result.Error);
            return (result.UserId, result.AuthToken);
        }
    }
}
