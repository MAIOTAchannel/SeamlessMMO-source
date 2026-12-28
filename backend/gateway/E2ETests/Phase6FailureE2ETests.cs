using Auth.V1;
using Grpc.Net.Client;

namespace Seamless.E2ETests;

/// <summary>
/// Phase 6 の障害境界を、所有プロセスとTestcontainersだけで検証する。
/// stale fenceとsnapshot境界はRedisGhostTopology/GhostRelayRouterの直接テストで覆い、ここでは
/// 観測可能なprocess failover・停止・復旧を検証する。
/// </summary>
[Collection(MultiGatewayE2ECollection.Name)]
public sealed class Phase6FailureE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(35));
    private const string Password = "correct-horse-battery";

    [Fact]
    public async Task RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();
        using FakeZoneServer sourceZone = FakeZoneServer.Start(cluster, 0, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer targetZone = FakeZoneServer.Start(cluster, 1, "Zone_HauntedVillage", zoneIntId: 2);
        await using GhostRoute route = await OpenGhostRouteAsync(cluster, sourceZone, targetZone, "redis-outage");

        const int baselineEntity = 71001;
        Assert.True(PublishUntilDelivered(sourceZone, route.SourceClient.SessionId, targetZone, baselineEntity, Timeout), cluster.DumpAll());

        string redisEndpointBeforeOutage = cluster.RedisConnectionString;
        await cluster.StopRedisAsync();
        const int outageEntity = 71002;
        sourceZone.BroadcastGhostUpdate(route.SourceClient.SessionId, outageEntity);
        Assert.False(targetZone.WaitForGhostUpdate(outageEntity, TimeSpan.FromSeconds(2)), cluster.DumpAll());
        Assert.False(cluster.Gateway(0).HasExited, cluster.DumpAll());
        Assert.False(cluster.Gateway(1).HasExited, cluster.DumpAll());
        // ZoneManager の期限掃除 Timer は Redis 断中も例外でプロセスを落としてはならない（d0152d1e で修正済み）。
        // ここで直接確認しないと、回帰時は 120 秒の再接続タイムアウトでしか失敗が見えず原因の特定が難しくなる。
        Assert.False(cluster.ZoneManager(0).HasExited, cluster.DumpAll());
        Assert.False(cluster.ZoneManager(1).HasExited, cluster.DumpAll());

        await cluster.StartRedisAsync();
        Assert.Equal(redisEndpointBeforeOutage, cluster.RedisConnectionString);
        // Redis停止中に生き残ったUDP peerは古いpresence/ownershipを持ち得る。
        // 復旧後に明示切断してから再接続し、release・再claim・zone joinを順に確認する。
        route.DisposeSourceClient();
        route.DisposeTargetClient();
        // Redis コンテナの再開 + ownership lease の失効を待つ。hosted runner では 50 秒を超えることがある。
        using TestGameClient? recoveredSource = ReconnectToZone(cluster, 0, route.SourceUserId, route.SourceToken,
            sourceZone.ZoneName, TimeSpan.FromSeconds(120));
        Assert.True(recoveredSource is not null,
            $"Redis endpoint={cluster.RedisConnectionString}{Environment.NewLine}{cluster.DumpAll()}");
        Assert.True(sourceZone.WaitForJoin(recoveredSource.SessionId, Timeout), cluster.DumpAll());
        using TestGameClient? recoveredTarget = ReconnectToZone(cluster, 1, route.TargetUserId, route.TargetToken,
            targetZone.ZoneName, Timeout);
        Assert.True(recoveredTarget is not null, cluster.DumpAll());
        Assert.True(targetZone.WaitForJoin(recoveredTarget.SessionId, Timeout), cluster.DumpAll());
        const int recoveredEntity = 71003;
        Assert.True(PublishUntilDelivered(sourceZone, recoveredSource.SessionId, targetZone, recoveredEntity, Timeout), cluster.DumpAll());
    }

    [Fact]
    public async Task RestartedZoneManagerRetainsSharedRegistryAndGhostTopologyContinuity()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();
        using FakeZoneServer sourceZone = FakeZoneServer.Start(cluster, 0, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer targetZone = FakeZoneServer.Start(cluster, 1, "Zone_HauntedVillage", zoneIntId: 2);
        await using GhostRoute route = await OpenGhostRouteAsync(cluster, sourceZone, targetZone, "zonemanager-restart");

        Assert.True(PublishUntilDelivered(sourceZone, route.SourceClient.SessionId, targetZone, 72001, Timeout), cluster.DumpAll());
        int oldProcessId = cluster.ZoneManager(1).ProcessId;
        cluster.RestartZoneManager(1);
        Assert.NotEqual(oldProcessId, cluster.ZoneManager(1).ProcessId);
        Assert.False(cluster.ZoneManager(1).HasExited, cluster.DumpAll());
        Assert.True(PublishUntilDelivered(sourceZone, route.SourceClient.SessionId, targetZone, 72002, Timeout), cluster.DumpAll());
    }

    private static bool PublishUntilDelivered(FakeZoneServer sourceZone, string sourceSessionId,
        FakeZoneServer targetZone, int entityId, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            sourceZone.BroadcastGhostUpdate(sourceSessionId, entityId);
            if (targetZone.WaitForGhostUpdate(entityId, TimeSpan.FromMilliseconds(300)))
                return true;
        }
        return targetZone.WaitForGhostUpdate(entityId, TimeSpan.Zero);
    }

    private static TestGameClient? ReconnectToZone(MultiGatewayTestCluster cluster, int gatewayIndex,
        string userId, string authToken, string zoneName, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            TestGameClient candidate = TestGameClient.Create();
            if (candidate.StartSession("127.0.0.1", cluster.GatewayUdpPorts[gatewayIndex], cluster.ConnectionKey,
                    userId, authToken, zoneName, TimeSpan.FromSeconds(5)) == SessionOutcome.Accepted)
                return candidate;

            candidate.Dispose();
            Thread.Sleep(200);
        }

        return null;
    }

    private static async Task<GhostRoute> OpenGhostRouteAsync(MultiGatewayTestCluster cluster,
        FakeZoneServer sourceZone, FakeZoneServer targetZone, string usernamePrefix)
    {
        (string sourceUserId, string sourceToken) = await RegisterAndLoginAsync(cluster, usernamePrefix + "-source");
        (string targetUserId, string targetToken) = await RegisterAndLoginAsync(cluster, usernamePrefix + "-target");
        var sourceClient = TestGameClient.Create();
        var targetClient = TestGameClient.Create();
        try
        {
            Assert.Equal(SessionOutcome.Accepted, sourceClient.StartSession("127.0.0.1", cluster.GatewayUdpPorts[0],
                cluster.ConnectionKey, sourceUserId, sourceToken, sourceZone.ZoneName, Timeout));
            Assert.Equal(SessionOutcome.Accepted, targetClient.StartSession("127.0.0.1", cluster.GatewayUdpPorts[1],
                cluster.ConnectionKey, targetUserId, targetToken, targetZone.ZoneName, Timeout));
            Assert.True(sourceZone.WaitForJoin(sourceClient.SessionId, Timeout), cluster.DumpAll());
            Assert.True(targetZone.WaitForJoin(targetClient.SessionId, Timeout), cluster.DumpAll());
            Assert.True(sourceZone.WaitForRegistration(Timeout), cluster.DumpAll());
            Assert.True(targetZone.WaitForRegistration(Timeout), cluster.DumpAll());
            return new GhostRoute(sourceClient, targetClient, sourceUserId, sourceToken, targetUserId, targetToken);
        }
        catch
        {
            sourceClient.Dispose();
            targetClient.Dispose();
            throw;
        }
    }

    private static async Task<(string UserId, string Token)> RegisterAndLoginAsync(MultiGatewayTestCluster cluster,
        string usernamePrefix)
    {
        (GrpcChannel channel, AuthService.AuthServiceClient client) = cluster.CreateAuthClient();
        using (channel)
        {
            string username = "p6-" + Guid.NewGuid().ToString("N")[..12];
            RegisterReply registration = await client.RegisterAsync(new RegisterRequest { Username = username, Password = Password });
            Assert.True(registration.Success, registration.Error);
            LoginReply login = await client.LoginAsync(new LoginRequest { Username = username, Password = Password });
            Assert.True(login.Success, login.Error);
            return (login.UserId, login.AuthToken);
        }
    }

    private sealed class GhostRoute(TestGameClient sourceClient, TestGameClient targetClient, string sourceUserId,
        string sourceToken, string targetUserId, string targetToken) : IAsyncDisposable
    {
        private bool _sourceDisposed;
        private bool _targetDisposed;

        public TestGameClient SourceClient { get; } = sourceClient;
        public TestGameClient TargetClient { get; } = targetClient;
        public string SourceUserId { get; } = sourceUserId;
        public string SourceToken { get; } = sourceToken;
        public string TargetUserId { get; } = targetUserId;
        public string TargetToken { get; } = targetToken;

        public void DisposeSourceClient()
        {
            if (_sourceDisposed) return;
            SourceClient.Dispose();
            _sourceDisposed = true;
        }

        public void DisposeTargetClient()
        {
            if (_targetDisposed) return;
            TargetClient.Dispose();
            _targetDisposed = true;
        }

        public ValueTask DisposeAsync()
        {
            DisposeSourceClient();
            DisposeTargetClient();
            return ValueTask.CompletedTask;
        }
    }
}
