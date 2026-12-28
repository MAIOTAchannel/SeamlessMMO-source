using System.Text.Json;
using Auth.V1;
using Seamless.Admin;

namespace Seamless.E2ETests;

/// <summary>Gateway 未接続の runtime topology target を、登録後の既存 handoff で移動できることを確認します。</summary>
public sealed class AdminTopologyTransferE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(30));

    [Fact]
    public void AuthorizedAdminDiscoversAndTransfersToUnconnectedRuntimeTopologyZone()
    {
        using var cluster = TestCluster.Start();
        (string userId, string token) = Register(cluster);
        cluster.ConfigureAdminUsers(userId);
        using var source = FakeZoneServer.Start(cluster, zoneName: "Zone_Default", zoneIntId: 1);
        using var destination = FakeZoneServer.Start(cluster, zoneName: "Zone_TopologyTarget", zoneIntId: 2, includeRuntimeTopology: true);
        using var client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(cluster, userId, token));
        Assert.True(source.WaitForJoin(client.SessionId, Timeout));
        Assert.False(destination.IsRegistered);

        // topology refresh は Gateway tick で非同期取得する。対象が endpoint cache に載るまで list を再試行する。
        AdminResultPacket? listed = null;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var list = new AdminRequestPacket { RequestId = Guid.NewGuid().ToString("N"), Operation = AdminOperation.ListZones, PayloadJson = "{}" };
            client.Send(list);
            listed = client.WaitForAdminResult(list.RequestId, Timeout);
            if (listed?.Succeeded == true && listed.PayloadJson.Contains(destination.ZoneManagerId, StringComparison.Ordinal)) break;
            Thread.Sleep(500);
        }
        Assert.NotNull(listed);
        Assert.True(listed.Succeeded, listed.ErrorCode);
        AdminZoneListDto zones = JsonSerializer.Deserialize<AdminZoneListDto>(listed.PayloadJson, new JsonSerializerOptions { IncludeFields = true })!;
        AdminZoneDto selected = Assert.Single(zones.Zones, item => item.ZoneInstanceId == destination.ZoneManagerId);
        Assert.Empty(selected.BootLifecycleId);

        var transfer = new AdminRequestPacket
        {
            RequestId = Guid.NewGuid().ToString("N"), Operation = AdminOperation.TransferPlayer,
            TargetZoneName = selected.ZoneName, TargetZoneInstanceId = selected.ZoneInstanceId,
            // topology entries intentionally have no Gateway-issued boot id until connection/register succeeds.
            TargetZoneBootLifecycleId = selected.BootLifecycleId,
            PayloadJson = JsonSerializer.Serialize(new AdminTransferPlayerRequest { SpawnX = 12.5f, SpawnY = 3f, SpawnZ = -8f, VelocityX = 1f, VelocityY = 2f, VelocityZ = 3f },
                new JsonSerializerOptions { IncludeFields = true }),
        };
        client.Send(transfer);
        AdminResultPacket? moved = client.WaitForAdminResult(transfer.RequestId, Timeout);
        Assert.NotNull(moved);
        Assert.True(moved.Succeeded, moved.ErrorCode);
        Assert.Equal("TransferStarted", moved.Message);
        Assert.True(destination.WaitForJoin(client.SessionId, Timeout));
        FakeZoneServer.JoinNotice join = Assert.Single(destination.Joins, item => item.SessionId == client.SessionId);
        Assert.True(join.IsZoneTransfer);
        Assert.Equal(12.5f, join.SpawnX);
        Assert.Equal(3f, join.VelocityZ);
    }

    private static (string UserId, string Token) Register(TestCluster cluster)
    {
        (var channel, AuthService.AuthServiceClient auth) = cluster.CreateAuthClient();
        using (channel)
        {
            RegisterReply result = auth.Register(new RegisterRequest
            {
                Username = "admin_topology_" + Guid.NewGuid().ToString("N")[..12], Password = "admin-e2e-password",
            });
            Assert.True(result.Success, result.Error);
            return (result.UserId, result.AuthToken);
        }
    }
}
