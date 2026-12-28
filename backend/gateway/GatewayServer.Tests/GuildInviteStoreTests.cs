using GatewayServer;
using Seamless.Progression;
using StackExchange.Redis;
using GuildContractMember = Seamless.Progression.GuildMemberSnapshot;

namespace GatewayServer.Tests;

[Collection(RedisCollection.Name)]
public sealed class GuildInviteStoreTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000111";
    private readonly RedisContainerFixture _redis;

    public GuildInviteStoreTests(RedisContainerFixture redis) => _redis = redis;

    [Fact]
    public void InMemory_IssueReplacementExpiryAndSingleConsumeUseRevisionIdentity()
    {
        IGuildInviteStore store = new InMemoryGuildInviteStore();
        DateTime now = DateTime.UtcNow;
        Assert.False(store.TryIssue("expired-on-arrival", "guild-a", "master-a", now, now,
            out _, out _));
        Assert.True(store.TryIssue("target", "guild-a", "master-a", now.AddMinutes(1), now,
            out GuildInviteRecord first, out GuildInviteRecord? replaced));
        Assert.Null(replaced);
        long firstRevision = first.Revision;

        Assert.True(store.TryIssue("target", "guild-b", "master-b", now.AddMinutes(2), now,
            out GuildInviteRecord second, out replaced));
        Assert.NotNull(replaced);
        Assert.Equal(firstRevision, replaced.Value.Revision);
        Assert.True(second.Revision > firstRevision);
        Assert.False(store.TryConsume("target", "guild-a", firstRevision, now, out _));
        Assert.True(store.TryConsume("target", "guild-b", second.Revision, now, out GuildInviteRecord consumed));
        Assert.Equal("guild-b", consumed.GuildId);
        Assert.False(store.TryConsume("target", "guild-b", second.Revision, now, out _));

        Assert.True(store.TryIssue("expiring", "guild-a", "master-a", now.AddSeconds(1), now,
            out GuildInviteRecord expiring, out _));
        Assert.False(store.TryConsume("expiring", "guild-a", expiring.Revision, now.AddSeconds(1), out _));
    }

    [Fact]
    public void InMemory_AcceptanceClaimSurvivesExpiryAndOnlyExactRecordedTerminalDeletes()
    {
        IGuildInviteStore store = new InMemoryGuildInviteStore();
        DateTime now = DateTime.UtcNow;
        string operation = "00000000-0000-0000-0000-000000000123";
        Assert.True(store.TryIssue("target", "guild", "master", now.AddSeconds(1), now, out GuildInviteRecord invite, out _));
        Assert.True(store.TryClaimAcceptance("target", invite.GuildId, invite.FromUserId, invite.Revision, Auth, operation, now, out GuildInviteAcceptanceClaim claim));
        Assert.False(store.TryGet("target", now.AddDays(1), out _));
        Assert.False(store.TryIssue("target", "other", "other-master", now.AddMinutes(1), now, out _, out _));
        Assert.False(store.TryRemove("target", invite.Revision));
        Assert.False(store.TryConsume("target", invite.GuildId, invite.Revision, now, out _));
        Assert.True(store.TryGetPendingAcceptance("target", Auth, operation, out GuildInviteAcceptanceClaim restored));
        Assert.Equal(claim, restored);
        Assert.False(store.TryCompleteAcceptance(claim with { OperationId = "00000000-0000-0000-0000-000000000124" }));
        Assert.True(store.TryCompleteAcceptance(claim));
        Assert.False(store.TryGetPendingAcceptance("target", Auth, operation, out _));
    }

    [Fact]
    public async Task Redis_TwoConnectionsReplaceWithoutStaleDeleteAndOnlyOneConsumerWins()
    {
        if (!DockerAvailability.IsAvailable)
            return;
        string prefix = "redis-guild-invite-it-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer firstConnection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        using ConnectionMultiplexer secondConnection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        IGuildInviteStore firstStore = new RedisGuildInviteStore(firstConnection, prefix);
        IGuildInviteStore secondStore = new RedisGuildInviteStore(secondConnection, prefix);
        IGuildInviteStore isolatedStore = new RedisGuildInviteStore(secondConnection, prefix + "-isolated");
        DateTime now = DateTime.UtcNow;

        Assert.True(firstStore.TryIssue("target", "guild-old", "old-master", now.AddMinutes(1), now,
            out GuildInviteRecord oldInvite, out _));
        Assert.True(secondStore.TryIssue("target", "guild-new", "new-master", now.AddMinutes(2), now,
            out GuildInviteRecord freshInvite, out GuildInviteRecord? replaced));
        Assert.False(isolatedStore.TryGet("target", now, out _));
        Assert.Equal(oldInvite.Revision, replaced!.Value.Revision);
        Assert.False(firstStore.TryRemove("target", oldInvite.Revision));
        Assert.False(firstStore.TryConsume("target", "guild-old", oldInvite.Revision, now, out _));

        long revision = freshInvite.Revision;
        Task<bool> left = Task.Run(() => firstStore.TryConsume("target", "guild-new", revision, now, out _));
        Task<bool> right = Task.Run(() => secondStore.TryConsume("target", "guild-new", revision, now, out _));
        bool[] winners = await Task.WhenAll(left, right);
        Assert.Single(winners, value => value);

        Assert.True(firstStore.TryIssue("expired", "guild", "master", now.AddSeconds(1), now,
            out GuildInviteRecord expiring, out _));
        Assert.False(secondStore.TryConsume("expired", "guild", expiring.Revision, now.AddSeconds(1), out _));
    }

    [Fact]
    public void Redis_AcceptanceClaimPersistsAcrossStoreRestartAndRevisionKeepsExactIntegerText()
    {
        if (!DockerAvailability.IsAvailable) return;
        string prefix = "redis-guild-claim-it-" + Guid.NewGuid().ToString("N");
        DateTime now = DateTime.UtcNow;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        IDatabase database = connection.GetDatabase();
        database.StringSet(prefix + ":{gateway-realtime}:guild:invite:revision", "9007199254740992");
        var first = new RedisGuildInviteStore(connection, prefix);
        Assert.True(first.TryIssue("target", "guild", "master", now.AddMinutes(1), now, out GuildInviteRecord invite, out _));
        Assert.Equal(9007199254740993L, invite.Revision);
        string operation = "00000000-0000-0000-0000-000000000125";
        Assert.True(first.TryClaimAcceptance("target", invite.GuildId, invite.FromUserId, invite.Revision, Auth, operation, now, out GuildInviteAcceptanceClaim claim));
        using ConnectionMultiplexer secondConnection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        var competingGateway = new RedisGuildInviteStore(secondConnection, prefix);
        Assert.False(competingGateway.TryClaimAcceptance("target", invite.GuildId, invite.FromUserId, invite.Revision, Auth, "00000000-0000-0000-0000-000000000126", now, out _));
        Assert.False(competingGateway.TryRemove("target", invite.Revision));
        Assert.Null(database.KeyTimeToLive(prefix + ":{gateway-realtime}:guild:invite:user:target"));
        var restarted = new RedisGuildInviteStore(connection, prefix);
        Assert.True(restarted.TryGetPendingAcceptance("target", Auth, operation, out GuildInviteAcceptanceClaim recovered));
        Assert.Equal(claim, recovered);
        Assert.False(restarted.TryIssue("target", "new-guild", "new-master", now.AddMinutes(2), now, out _, out _));
        Assert.True(restarted.TryCompleteAcceptance(recovered));
    }

    [Fact]
    public void Redis_RevisionOverflowLeavesExistingInviteUntouched()
    {
        if (!DockerAvailability.IsAvailable) return;
        string prefix = "redis-guild-overflow-it-" + Guid.NewGuid().ToString("N");
        DateTime now = DateTime.UtcNow;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        var store = new RedisGuildInviteStore(connection, prefix);
        Assert.True(store.TryIssue("target", "guild", "master", now.AddMinutes(1), now, out GuildInviteRecord initial, out _));
        connection.GetDatabase().StringSet(prefix + ":{gateway-realtime}:guild:invite:revision", long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.False(store.TryIssue("target", "replacement", "other-master", now.AddMinutes(2), now, out _, out _));
        Assert.True(store.TryGet("target", now, out GuildInviteRecord remaining));
        Assert.Equal(initial.GuildId, remaining.GuildId);
        Assert.Equal(initial.FromUserId, remaining.FromUserId);
        Assert.Equal(initial.Revision, remaining.Revision);
    }

    [Fact]
    public void Redis_ExactDeclineOnlyDeletesMatchingOfferedInviteAndProtectsPendingClaim()
    {
        if (!DockerAvailability.IsAvailable) return;
        string prefix = "redis-guild-exact-decline-it-" + Guid.NewGuid().ToString("N");
        DateTime now = DateTime.UtcNow;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        IGuildInviteStore store = new RedisGuildInviteStore(connection, prefix);
        Assert.True(store.TryIssue("target", "guild", "master", now.AddMinutes(1), now, out GuildInviteRecord offered, out _));

        Assert.False(store.TryRemoveExact("target", "wrong-guild", offered.FromUserId, offered.Revision));
        Assert.False(store.TryRemoveExact("target", offered.GuildId, "wrong-master", offered.Revision));
        Assert.False(store.TryRemoveExact("target", offered.GuildId, offered.FromUserId, offered.Revision + 1));
        Assert.True(store.TryGet("target", now, out GuildInviteRecord preserved));
        Assert.Equal(offered.GuildId, preserved.GuildId);
        Assert.Equal(offered.FromUserId, preserved.FromUserId);
        Assert.Equal(offered.Revision, preserved.Revision);

        Assert.True(store.TryRemoveExact("target", offered.GuildId, offered.FromUserId, offered.Revision));
        Assert.False(store.TryGet("target", now, out _));

        Assert.True(store.TryIssue("target", "guild", "master", now.AddMinutes(1), now, out GuildInviteRecord pendingInvite, out _));
        const string operation = "00000000-0000-0000-0000-000000000131";
        Assert.True(store.TryClaimAcceptance("target", pendingInvite.GuildId, pendingInvite.FromUserId, pendingInvite.Revision, Auth, operation, now, out _));
        Assert.False(store.TryRemoveExact("target", pendingInvite.GuildId, pendingInvite.FromUserId, pendingInvite.Revision));
        Assert.True(store.TryGetPendingAcceptance("target", Auth, operation, out _));
    }

    [Fact]
    public async Task Redis_PendingClaimRequiresOriginalAuthAfterCoordinatorRestart()
    {
        if (!DockerAvailability.IsAvailable) return;
        string prefix = "redis-guild-auth-claim-it-" + Guid.NewGuid().ToString("N");
        DateTime now = DateTime.UtcNow;
        string operation = "00000000-0000-0000-0000-000000000127";
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        var store = new RedisGuildInviteStore(connection, prefix);
        Assert.True(store.TryIssue("alice", "guild", "master", now.AddMinutes(1), now, out _, out _));
        var unknownTransport = new ClaimTransport { Accept = _ => new GuildResponse { Outcome = "Unavailable", OperationId = operation } };
        var firstCoordinator = new RemoteGuildCoordinator(unknownTransport);
        Assert.Equal("Unavailable", (await firstCoordinator.AcceptInviteAsync(Consumer(Auth), operation, store, now, default)).Response.Outcome);
        var restartedStore = new RedisGuildInviteStore(connection, prefix);
        string otherAuth = "00000000-0000-0000-0000-000000000128";
        var blockedTransport = new ClaimTransport { Accept = _ => throw new InvalidOperationException("different auth must not send") };
        var restartedCoordinator = new RemoteGuildCoordinator(blockedTransport);
        Assert.Equal("InviteExpired", (await restartedCoordinator.AcceptInviteAsync(Consumer(otherAuth), operation, restartedStore, now, default)).Response.Outcome);
        Assert.Equal(0, blockedTransport.AcceptCalls);
        var retryTransport = new ClaimTransport { Accept = request => Accepted(request.OperationId) };
        var retryCoordinator = new RemoteGuildCoordinator(retryTransport);
        RemoteGuildConsumer readmitted = Consumer(Auth) with { SessionEpoch = 2, ConsumerEpoch = 2, ConsumerClaimId = "00000000-0000-0000-0000-000000000129" };
        Assert.Equal("Changed", (await retryCoordinator.AcceptInviteAsync(readmitted, operation, restartedStore, now, default)).Response.Outcome);
        Assert.Equal(1, retryTransport.AcceptCalls);
        Assert.False(restartedStore.TryGetPendingAcceptance("alice", Auth, operation, out _));
        IDatabase database = connection.GetDatabase();
        database.HashSet(prefix + ":{gateway-realtime}:guild:invite:user:legacy", [
            new HashEntry("g", "guild"), new HashEntry("f", "master"), new HashEntry("e", "1"), new HashEntry("r", "1"), new HashEntry("s", "P"), new HashEntry("o", operation),
        ]);
        Assert.False(restartedStore.TryGetPendingAcceptance("legacy", Auth, operation, out _));
    }

    private static RemoteGuildConsumer Consumer(string auth) => new("alice", auth, 1, 1, "00000000-0000-0000-0000-000000000130", "gateway", 1);
    private static GuildResponse Accepted(string operation) => new()
    {
        Outcome = "Changed", Recorded = true, OperationId = operation, GuildId = "guild", GuildName = "Guild", MasterUserId = "master", Revision = 2,
        Members = [new GuildContractMember { UserId = "master", JoinOrder = 1 }, new GuildContractMember { UserId = "alice", JoinOrder = 2 }],
    };
    private sealed class ClaimTransport : IRemoteGuildTransport
    {
        internal Func<GuildCommandRequest, GuildResponse>? Accept;
        internal int AcceptCalls;
        public Task<GuildResponse> CreateAsync(GuildCommandRequest request, CancellationToken cancellationToken) => Task.FromResult(new GuildResponse { Outcome = "InvalidState", Recorded = true, OperationId = request.OperationId });
        public Task<GuildResponse> AcceptInviteAsync(GuildCommandRequest request, CancellationToken cancellationToken) { AcceptCalls++; return Task.FromResult(Accept!(request)); }
        public Task<GuildResponse> LeaveAsync(GuildCommandRequest request, CancellationToken cancellationToken) => Task.FromResult(new GuildResponse { Outcome = "InvalidState", Recorded = true, OperationId = request.OperationId });
        public Task<GuildResponse> KickAsync(GuildCommandRequest request, CancellationToken cancellationToken) => Task.FromResult(new GuildResponse { Outcome = "InvalidState", Recorded = true, OperationId = request.OperationId });
        public Task<GuildResponse> ReplayRecordedAsync(GuildCommandRequest request, CancellationToken cancellationToken) => Task.FromResult(new GuildResponse { Outcome = "NotRecorded", OperationId = request.OperationId });
        public Task<GuildResponse> OwnSnapshotAsync(GuildReadRequest request, CancellationToken cancellationToken) => Task.FromResult(new GuildResponse { Outcome = "InvalidState" });
        public Task<GuildResponse> InviteEligibilityAsync(GuildReadRequest request, CancellationToken cancellationToken) => Task.FromResult(new GuildResponse { Outcome = "InvalidState" });
    }
}
