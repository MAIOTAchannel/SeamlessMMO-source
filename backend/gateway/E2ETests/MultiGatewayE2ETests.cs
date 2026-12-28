using Auth.V1;
using Grpc.Net.Client;

namespace Seamless.E2ETests;

/// <summary>
/// 実コンテナを伴う multi-Gateway シナリオは、同じテストプロセス内で同時起動しない。
/// それぞれのクラスタは動的ポート・ランダムRedis prefix で隔離済みだが、Docker Desktop 上で
/// 起動競合を起こして原因不明のタイムアウトにしないためです。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MultiGatewayE2ECollection
{
    public const string Name = "multi-gateway-e2e";
}

/// <summary>
/// #29 の実プロセス multi-Gateway ハーネスを直接使う最小の検証。
///
/// Party/Guild relay、Redis障害、Ghost所有権のシナリオは各機能の統合後にこのクラスタへ追加する。
/// ここでは未実装の機能を成功扱いにせず、現在すでに存在する境界（2 台起動、UDP flow 固定、
/// 個別再起動）だけを確認します。
/// </summary>
[Collection(MultiGatewayE2ECollection.Name)]
public sealed class MultiGatewayE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(30));
    private const string Password = "correct-horse-battery";

    [Fact]
    public async Task TwoGatewaysAndTwoZoneManagers_StartWithSharedExternalStores()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();

        Assert.False(cluster.Gateway(0).HasExited, cluster.DumpAll());
        Assert.False(cluster.Gateway(1).HasExited, cluster.DumpAll());
        Assert.False(cluster.ZoneManager(0).HasExited, cluster.DumpAll());
        Assert.False(cluster.ZoneManager(1).HasExited, cluster.DumpAll());
        Assert.NotEqual(cluster.GatewayUdpPorts[0], cluster.GatewayUdpPorts[1]);
        Assert.NotEqual(cluster.GatewayMetricsPorts[0], cluster.GatewayMetricsPorts[1]);
    }

    [Fact]
    public async Task StickyUdpFlowsAreDistributedAndEachSessionReachesItsSelectedGateway()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();
        using FakeZoneServer firstZone = FakeZoneServer.Start(cluster, 0, "Zone_Gateway_0", zoneIntId: 1);
        using FakeZoneServer secondZone = FakeZoneServer.Start(cluster, 1, "Zone_Gateway_1", zoneIntId: 2);
        using StickyUdpProxy proxy = StickyUdpProxy.Start(cluster.GatewayUdpPorts);

        (string firstUserId, string firstToken) = await RegisterAndLoginAsync(cluster, "multi-flow-a");
        (string secondUserId, string secondToken) = await RegisterAndLoginAsync(cluster, "multi-flow-b");
        using TestGameClient firstClient = TestGameClient.Create();
        using TestGameClient secondClient = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, firstClient.StartSession(
            "127.0.0.1", proxy.Port, cluster.ConnectionKey, firstUserId, firstToken, "Zone_Gateway_0", Timeout));
        Assert.Equal(SessionOutcome.Accepted, secondClient.StartSession(
            "127.0.0.1", proxy.Port, cluster.ConnectionKey, secondUserId, secondToken, "Zone_Gateway_1", Timeout));

        Assert.True(firstZone.WaitForJoin(firstClient.SessionId, Timeout), cluster.DumpAll());
        Assert.True(secondZone.WaitForJoin(secondClient.SessionId, Timeout), cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => firstClient.Level == 1 && secondClient.Level == 1, Timeout), cluster.DumpAll());

        // selector は flow 作成時だけ選ばれる。接続確立には複数の UDP datagram があるので、
        // ここが 2 を超えると同じ client endpoint の flow が途中で作り直されている。
        Assert.Equal(2, proxy.FlowCount);
        Assert.Equal(new[] { 0, 1 }, proxy.FlowGatewayIndices.Values.OrderBy(index => index).ToArray());
    }

    [Fact]
    public async Task IndividuallyRestartedGatewayAndZoneManagerReceiveNewProcesses()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();
        int originalGatewayProcessId = cluster.Gateway(0).ProcessId;
        int originalZoneManagerProcessId = cluster.ZoneManager(1).ProcessId;

        cluster.RestartGateway(0);
        cluster.RestartZoneManager(1);

        Assert.NotEqual(originalGatewayProcessId, cluster.Gateway(0).ProcessId);
        Assert.NotEqual(originalZoneManagerProcessId, cluster.ZoneManager(1).ProcessId);
        Assert.False(cluster.Gateway(0).HasExited, cluster.DumpAll());
        Assert.False(cluster.ZoneManager(1).HasExited, cluster.DumpAll());
    }

    [Fact]
    public async Task GhostUpdateAndRemoveCrossGatewaysWhenEachZoneIsLocalToOnlyOneGateway()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();
        using FakeZoneServer sourceZone = FakeZoneServer.Start(cluster, 0, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer targetZone = FakeZoneServer.Start(cluster, 1, "Zone_HauntedVillage", zoneIntId: 2);
        (string sourceUserId, string sourceToken) = await RegisterAndLoginAsync(cluster, "ghost-source");
        (string targetUserId, string targetToken) = await RegisterAndLoginAsync(cluster, "ghost-target");
        using TestGameClient sourceClient = TestGameClient.Create();
        using TestGameClient targetClient = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, sourceClient.StartSession("127.0.0.1", cluster.GatewayUdpPorts[0],
            cluster.ConnectionKey, sourceUserId, sourceToken, sourceZone.ZoneName, Timeout));
        Assert.Equal(SessionOutcome.Accepted, targetClient.StartSession("127.0.0.1", cluster.GatewayUdpPorts[1],
            cluster.ConnectionKey, targetUserId, targetToken, targetZone.ZoneName, Timeout));
        Assert.True(sourceZone.WaitForJoin(sourceClient.SessionId, Timeout), cluster.DumpAll());
        Assert.True(targetZone.WaitForJoin(targetClient.SessionId, Timeout), cluster.DumpAll());
        Assert.True(sourceZone.WaitForRegistration(Timeout), cluster.DumpAll());
        Assert.True(targetZone.WaitForRegistration(Timeout), cluster.DumpAll());
        // remote Gateway は lifecycle recovery のため、ZoneManager が列挙する全 Zone へ接続を張る
        // （GatewayServer.EnsureLifecycleRecoveryConnections、2 秒周期）。各 session は片方の Gateway に
        // しか居ないが、Zone 側の接続は最終的に両 Gateway になる。接続が揃う前後で結果が変わらないよう、
        // 両 Gateway が揃った状態まで待ってから、ghost が delivery lease によって 1 回だけ届くことを確かめる。
        Assert.True(TestGameClient.WaitFor(() => sourceZone.GatewayPeerCount == 2 && targetZone.GatewayPeerCount == 2, Timeout),
            $"source={sourceZone.GatewayPeerCount} target={targetZone.GatewayPeerCount}\n{cluster.DumpAll()}");

        await Task.Delay(TimeSpan.FromSeconds(3));
        const int entityId = 44001;
        sourceZone.SendGhostUpdate(sourceClient.SessionId, entityId);
        Assert.True(targetZone.WaitForGhostUpdate(entityId, Timeout), cluster.DumpAll());
        EntityGhostUpdatePacket update = Assert.Single(targetZone.GhostUpdates, packet => packet.EntityId == entityId);
        Assert.Equal(sourceZone.ZoneIntId, update.SourceZoneId);
        Assert.Equal(sourceZone.ZoneManagerId, update.SourceZoneManagerId);
        Assert.True(update.SourceZoneGeneration > 0);
        Assert.True(update.StreamGeneration > 0);
        Assert.True(update.StreamSequence > 0);

        sourceZone.SendGhostRemove(sourceClient.SessionId, entityId);
        Assert.True(targetZone.WaitForGhostRemove(entityId, Timeout), cluster.DumpAll());
        EntityGhostRemovePacket remove = Assert.Single(targetZone.GhostRemoves, packet => packet.EntityId == entityId);
        Assert.Equal(sourceZone.ZoneManagerId, remove.SourceZoneManagerId);
        Assert.True(remove.StreamGeneration > update.StreamGeneration ||
            (remove.StreamGeneration == update.StreamGeneration && remove.StreamSequence > update.StreamSequence));
    }

    [Fact]
    public async Task ConcurrentSameUserAdventureRequestAcrossGateways_RejectsSecondOwnerAndResyncsOneCommittedReward()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();
        using FakeZoneServer zone = FakeZoneServer.Start(cluster, 0, "AdventureTrailGrassland", zoneIntId: 12,
            isAdventureMode: true);
        (string userId, string token) = await RegisterAndLoginAsync(cluster, "multi-adventure-owner");

        TestGameClient primary = TestGameClient.Create();
        try
        {
            Assert.Equal(SessionOutcome.Accepted, primary.StartSession("127.0.0.1", cluster.GatewayUdpPorts[0],
                cluster.ConnectionKey, userId, token, zone.ZoneName, Timeout));
            Assert.True(zone.WaitForJoin(primary.SessionId, Timeout), cluster.DumpAll());
            Assert.True(TestGameClient.WaitFor(() => primary.AdventurePermits.Count == 1, Timeout), cluster.DumpAll());
            AdventureOperationPermitPacket permit = Assert.Single(primary.AdventurePermits);
            var operation = new AdventureInteractionRequestPacket
            {
                NodeId = "trail_grassland_iron_ore_01",
                InteractionKind = 3,
                InteractionExecutionId = Guid.NewGuid().ToString("N"),
                AdventureOperationPermit = permit.AdventureOperationPermit,
                OperationSequence = 1,
                SessionId = primary.SessionId,
                ZoneInstanceId = zone.ZoneManagerId,
                TransferGeneration = 0,
                Operation = "Gather",
            };

            // 同一 user を Gateway 1 に同時接続して同じ Adventure 操作を送り込もうとしても、
            // shared ownership/presence の admission で第 2 session は業務 handler の前に拒否される。
            // これにより二 Gateway が同じ保存スナップショットへ二重付与する経路を作らない。
            using TestGameClient contender = TestGameClient.Create();
            Task<SessionOutcome> contenderAdmission = Task.Run(() => contender.StartSession(
                "127.0.0.1", cluster.GatewayUdpPorts[1], cluster.ConnectionKey, userId, token, zone.ZoneName, Timeout));
            // remote Gateway は protocol v2 の command metadata を要求する。
            _ = primary.SendProgressCommand(operation);

            // セッション ID は認証セッションから決まるので、同じ利用者の第 2 session は入場の開始時点で拒否される。
            Assert.Equal(SessionOutcome.Rejected, await contenderAdmission);
            Assert.Contains("Remote admission is unavailable", contender.RejectionReason, StringComparison.Ordinal);
            Assert.True(TestGameClient.WaitFor(() => primary.AdventureResults.Count == 1, Timeout), cluster.DumpAll());
            AdventureOperationResultPacket committed = Assert.Single(primary.AdventureResults);
            Assert.True(committed.Succeeded);
            Assert.True(committed.SequenceConsumed);
            Assert.Equal("Gathered", committed.ResultCode);
            Assert.Equal(operation.InteractionExecutionId, committed.InteractionExecutionId);
            Assert.Equal(operation.OperationSequence, committed.OperationSequence);
            Assert.True(TestGameClient.WaitFor(() => primary.GetInventoryItemCount("material_iron_ore") == 1, Timeout),
                cluster.DumpAll());

            // UDP再送を同じ fencing fields/sequence/fingerprint で直接再現する。終端結果は再送されるが、
            // callback は再実行されず共有 snapshot の報酬数は1件のままに保たなければならない。
            primary.Send(operation);
            Assert.True(TestGameClient.WaitFor(() => primary.AdventureResults.Count >= 2, Timeout), cluster.DumpAll());
            AdventureOperationResultPacket[] results = primary.AdventureResults.ToArray();
            Assert.Equal(2, results.Length);
            Assert.All(results, result =>
            {
                Assert.True(result.Succeeded);
                Assert.True(result.SequenceConsumed);
                Assert.Equal("Gathered", result.ResultCode);
                Assert.Equal(operation.InteractionExecutionId, result.InteractionExecutionId);
                Assert.Equal(operation.OperationSequence, result.OperationSequence);
            });
            Assert.Equal(1, primary.GetInventoryItemCount("material_iron_ore"));
        }
        finally
        {
            primary.Dispose();
        }

        // Gateway 0 の session release 後、Gateway 1 は同じ PostgreSQL snapshot を復元する。
        // commit 結果は一つだけで、Gateway をまたいでも reward が増殖していないことを確認する。
        using TestGameClient? resynchronized = ReconnectToZone(cluster, 1, userId, token, zone.ZoneName, Timeout);
        Assert.NotNull(resynchronized);
        Assert.True(zone.WaitForJoin(resynchronized!.SessionId, Timeout), cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => resynchronized.GetInventoryItemCount("material_iron_ore") == 1, Timeout),
            cluster.DumpAll());
    }

    private static async Task<(string UserId, string Token)> RegisterAndLoginAsync(
        MultiGatewayTestCluster cluster,
        string prefix)
    {
        (GrpcChannel channel, AuthService.AuthServiceClient client) = cluster.CreateAuthClient();
        using (channel)
        {
            string username = prefix + "-" + Guid.NewGuid().ToString("N")[..10];
            RegisterReply registration = await client.RegisterAsync(
                new RegisterRequest { Username = username, Password = Password });
            Assert.True(registration.Success, registration.Error);

            LoginReply login = await client.LoginAsync(
                new LoginRequest { Username = username, Password = Password });
            Assert.True(login.Success, login.Error);
            return (login.UserId, login.AuthToken);
        }
    }

    private static TestGameClient? ReconnectToZone(
        MultiGatewayTestCluster cluster,
        int gatewayIndex,
        string userId,
        string token,
        string zoneName,
        TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            TestGameClient candidate = TestGameClient.Create();
            if (candidate.StartSession("127.0.0.1", cluster.GatewayUdpPorts[gatewayIndex], cluster.ConnectionKey,
                    userId, token, zoneName, TimeSpan.FromSeconds(3)) == SessionOutcome.Accepted)
                return candidate;

            candidate.Dispose();
            Thread.Sleep(200);
        }

        return null;
    }
}
