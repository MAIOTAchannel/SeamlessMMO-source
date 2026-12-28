using System.Text.Json;
using Auth.V1;
using Seamless.Admin;

namespace Seamless.E2ETests;

/// <summary>Zone 応答の nonce fence と、Gateway が所有する save/load/build 境界を実プロセスで検証します。</summary>
public sealed class AdminPersistenceE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(30));
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };

    [Fact]
    public void AuthorizedAdminRejectsForgedZoneNonceAndPersistsImmutableBuildInput()
    {
        using var cluster = TestCluster.Start();
        (string userId, string token) = Register(cluster);
        cluster.ConfigureAdminUsers(userId);
        using var zone = FakeZoneServer.Start(cluster);
        using var client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(cluster, userId, token));
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout));

        var mutate = new AdminRequestPacket
        {
            RequestId = Guid.NewGuid().ToString("N"), Operation = AdminOperation.SpawnNpc, ExpectedRevision = 8, PayloadJson = "{}",
        };
        client.Send(mutate);
        Assert.True(zone.WaitForAdminCommand(mutate.RequestId, Timeout));
        ZoneAdminCommandPacket command = Assert.Single(zone.AdminCommands, item => item.RequestId == mutate.RequestId);
        zone.ReplyAdminCommand(command, true, worldRevision: 9, commandNonceOverride: Guid.NewGuid().ToString("N"));
        // 偽造 peer/nonce が正規 pending を削除していれば、次の結果は client へ届かない。
        zone.ReplyAdminCommand(command, true, worldRevision: 9);
        AdminResultPacket? mutationResult = client.WaitForAdminResult(mutate.RequestId, Timeout);
        Assert.NotNull(mutationResult);
        Assert.True(mutationResult.Succeeded, mutationResult.ErrorCode);

        const string worldId = "world1";
        var save = new AdminRequestPacket
        {
            RequestId = Guid.NewGuid().ToString("N"), Operation = AdminOperation.SaveWorld, ExpectedRevision = 9,
            PayloadJson = JsonSerializer.Serialize(new AdminWorldSaveRequest { WorldId = worldId }, Json),
        };
        client.Send(save);
        Assert.True(zone.WaitForAdminCommand(save.RequestId, Timeout));
        ZoneAdminCommandPacket saveCommand = Assert.Single(zone.AdminCommands, item => item.RequestId == save.RequestId);
        var snapshot = new AdminWorldDocumentDto
        {
            WorldId = worldId, SourceRevision = 9,
            ZoneSpecifications = [new AdminWorldZoneSpecificationDto { ZoneName = zone.ZoneName, ClientScene = "Client", ServerScene = "Server" }],
        };
        zone.ReplyAdminCommand(saveCommand, true, worldId, 9, JsonSerializer.Serialize(snapshot, Json));
        AdminResultPacket? savedResult = client.WaitForAdminResult(save.RequestId, Timeout);
        Assert.NotNull(savedResult);
        Assert.True(savedResult.Succeeded, savedResult.ErrorCode);
        AdminWorldDocumentDto saved = JsonSerializer.Deserialize<AdminWorldDocumentDto>(savedResult.PayloadJson, Json)!;
        Assert.False(string.IsNullOrEmpty(saved.SaveId));
        Assert.Equal(1, saved.Revision);
        Assert.Equal(9, savedResult.WorldRevision); // live revision is not rewritten to durable save revision.

        var load = new AdminRequestPacket
        {
            RequestId = Guid.NewGuid().ToString("N"), Operation = AdminOperation.LoadWorld, ExpectedRevision = 9,
            PayloadJson = JsonSerializer.Serialize(new AdminWorldLoadRequest { WorldId = worldId, SaveId = saved.SaveId }, Json),
        };
        client.Send(load);
        Assert.True(zone.WaitForAdminCommand(load.RequestId, Timeout));
        ZoneAdminCommandPacket loadCommand = Assert.Single(zone.AdminCommands, item => item.RequestId == load.RequestId);
        AdminWorldDocumentDto forwarded = JsonSerializer.Deserialize<AdminWorldDocumentDto>(loadCommand.PayloadJson, Json)!;
        Assert.Equal(saved.SaveId, forwarded.SaveId);
        zone.ReplyAdminCommand(loadCommand, true, worldId, 10);
        AdminResultPacket? loadedResult = client.WaitForAdminResult(load.RequestId, Timeout);
        Assert.NotNull(loadedResult);
        Assert.True(loadedResult.Succeeded, loadedResult.ErrorCode);
        Assert.Equal(10, loadedResult.WorldRevision);

        var build = new AdminRequestPacket
        {
            RequestId = Guid.NewGuid().ToString("N"), Operation = AdminOperation.BuildWorld,
            PayloadJson = JsonSerializer.Serialize(new AdminBuildWorldRequest { WorldId = worldId, SaveId = saved.SaveId, Target = AdminBuildTarget.Windows }, Json),
        };
        client.Send(build);
        AdminResultPacket? buildResult = client.WaitForAdminResult(build.RequestId, Timeout);
        Assert.NotNull(buildResult);
        Assert.True(buildResult.Succeeded, buildResult.ErrorCode);
        AdminBuildJobSummaryDto summary = JsonSerializer.Deserialize<AdminBuildJobSummaryDto>(buildResult.PayloadJson, Json)!;
        Assert.False(string.IsNullOrEmpty(summary.JobId));
        Assert.Equal(worldId, summary.WorldId);
        Assert.Equal(saved.Revision, summary.Revision);
    }

    private static (string UserId, string Token) Register(TestCluster cluster)
    {
        (var channel, AuthService.AuthServiceClient auth) = cluster.CreateAuthClient();
        using (channel)
        {
            RegisterReply result = auth.Register(new RegisterRequest
            {
                Username = "admin_persistence_" + Guid.NewGuid().ToString("N")[..12], Password = "admin-e2e-password",
            });
            Assert.True(result.Success, result.Error);
            return (result.UserId, result.AuthToken);
        }
    }
}
