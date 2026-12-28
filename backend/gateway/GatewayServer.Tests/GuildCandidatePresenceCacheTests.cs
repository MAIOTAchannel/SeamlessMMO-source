using GatewayServer;

namespace GatewayServer.Tests;

public sealed class GuildCandidatePresenceCacheTests
{
    private static readonly DateTime T0 = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class CountingPresenceStore(IReadOnlyList<PlayerPresence> live) : IPlayerPresenceStore
    {
        public int ListLiveCalls;
        public IReadOnlyList<PlayerPresence> Live { get; set; } = live;
        public bool TryUpsert(PlayerPresence presence, DateTime nowUtc, TimeSpan ttl) => throw new NotSupportedException();
        public bool TryRemove(string userId, string sessionId, string gatewayId, long fencingToken) => throw new NotSupportedException();
        public bool TryGet(string userId, DateTime nowUtc, out PlayerPresence presence) => throw new NotSupportedException();
        public IReadOnlyList<PlayerPresence> ListLive(DateTime nowUtc) { ListLiveCalls++; return Live; }
    }

    private static PlayerPresence User(string id, DateTime? expires = null) =>
        new(id, "s-" + id, "gw", 1, "zm", "zone-" + id, 1, 1, 1, 1, CharacterClass.Adventurer, expires ?? T0.AddMinutes(1));

    private static PlayerPresence[] Users(int count) =>
        Enumerable.Range(0, count).Select(i => User($"user-{i:D4}")).ToArray();

    [Fact]
    public void BroadcastReadsThePresenceListOnceForEveryRecipient()
    {
        PlayerPresence[] users = Users(150);
        var store = new CountingPresenceStore(users);
        var cache = new GuildCandidatePresenceCache(() => store, () => T0);

        GuildCandidatePresenceCache.Snapshot snapshot = cache.GetSnapshot();
        foreach (PlayerPresence recipient in users) snapshot.SelectFor(recipient.UserId);

        Assert.Equal(1, store.ListLiveCalls);
    }

    [Fact]
    public void RepeatedSingleSendsWithinTheTtlShareOneRead()
    {
        var store = new CountingPresenceStore(Users(20));
        DateTime now = T0;
        var cache = new GuildCandidatePresenceCache(() => store, () => now, TimeSpan.FromSeconds(2));

        for (int i = 0; i < 50; i++)
        {
            now = T0.AddMilliseconds(i * 30);
            cache.GetSnapshot().SelectFor("user-0001");
        }
        Assert.Equal(1, store.ListLiveCalls);
    }

    [Fact]
    public void ListIsReadAgainOnceTheTtlHasExpired()
    {
        var store = new CountingPresenceStore([User("a"), User("b")]);
        DateTime now = T0;
        var cache = new GuildCandidatePresenceCache(() => store, () => now, TimeSpan.FromSeconds(2));

        cache.GetSnapshot();
        now = T0.AddMilliseconds(1999);
        cache.GetSnapshot();
        Assert.Equal(1, store.ListLiveCalls);

        store.Live = [User("a"), User("b"), User("c")];
        now = T0.AddSeconds(2);
        PlayerPresence[] candidates = cache.GetSnapshot().SelectFor("a");
        Assert.Equal(2, store.ListLiveCalls);
        Assert.Equal(["b", "c"], candidates.Select(x => x.UserId));
    }

    [Fact]
    public void ListIsReadAgainWhenTheClockMovesBackOrTheStoreIsReplaced()
    {
        var first = new CountingPresenceStore([User("a")]);
        var second = new CountingPresenceStore([User("b")]);
        IPlayerPresenceStore current = first;
        DateTime now = T0;
        var cache = new GuildCandidatePresenceCache(() => current, () => now, TimeSpan.FromSeconds(2));

        cache.GetSnapshot();
        now = T0.AddSeconds(-5);
        cache.GetSnapshot();
        Assert.Equal(2, first.ListLiveCalls);

        current = second;
        Assert.Equal(["b"], cache.GetSnapshot().SelectFor("zzz").Select(x => x.UserId));
        Assert.Equal(1, second.ListLiveCalls);
    }

    [Fact]
    public void CandidatesExcludeTheRecipientAreOrderedByUserIdAndLimitedToEight()
    {
        // Deliberately unordered input; ordinal order puts upper-case before lower-case.
        PlayerPresence[] input = new[] { "m", "b", "Z", "a", "k", "d", "h", "c", "x", "f", "B" }.Select(id => User(id)).ToArray();
        var store = new CountingPresenceStore(input);
        var cache = new GuildCandidatePresenceCache(() => store, () => T0);

        PlayerPresence[] forOther = cache.GetSnapshot().SelectFor("m");
        string[] expectedForOther = input.Select(x => x.UserId).Where(x => x != "m")
            .OrderBy(x => x, StringComparer.Ordinal).Take(8).ToArray();
        Assert.Equal(expectedForOther, forOther.Select(x => x.UserId));
        Assert.Equal(8, forOther.Length);
        Assert.Equal(["B", "Z", "a", "b", "c", "d", "f", "h"], forOther.Select(x => x.UserId));

        // The recipient is excluded even when it would sort into the first eight.
        Assert.DoesNotContain(cache.GetSnapshot().SelectFor("a"), x => x.UserId == "a");
        Assert.Equal(["B", "Z", "b", "c", "d", "f", "h", "k"], cache.GetSnapshot().SelectFor("a").Select(x => x.UserId));
        Assert.Empty(new GuildCandidatePresenceCache(() => new CountingPresenceStore([]), () => T0).GetSnapshot().SelectFor("a"));
    }

    [Fact]
    public void AnEntryThatExpiredAfterTheReadIsNotOffered()
    {
        var store = new CountingPresenceStore([User("a", T0.AddSeconds(1)), User("b"), User("c")]);
        DateTime now = T0;
        var cache = new GuildCandidatePresenceCache(() => store, () => now, TimeSpan.FromSeconds(2));
        Assert.Equal(["a", "b"], cache.GetSnapshot().SelectFor("c").Select(x => x.UserId));

        now = T0.AddMilliseconds(1500);
        Assert.Equal(["b"], cache.GetSnapshot().SelectFor("c").Select(x => x.UserId));
        Assert.Equal(1, store.ListLiveCalls);
    }

    [Fact]
    public void AFailedReadIsNotCached()
    {
        var store = new ThrowingOnceStore();
        var cache = new GuildCandidatePresenceCache(() => store, () => T0);
        Assert.Throws<InvalidOperationException>(() => cache.GetSnapshot());
        Assert.Equal(["a"], cache.GetSnapshot().SelectFor("x").Select(p => p.UserId));
        Assert.Equal(2, store.Calls);
    }

    private sealed class ThrowingOnceStore : IPlayerPresenceStore
    {
        public int Calls;
        public bool TryUpsert(PlayerPresence presence, DateTime nowUtc, TimeSpan ttl) => throw new NotSupportedException();
        public bool TryRemove(string userId, string sessionId, string gatewayId, long fencingToken) => throw new NotSupportedException();
        public bool TryGet(string userId, DateTime nowUtc, out PlayerPresence presence) => throw new NotSupportedException();
        public IReadOnlyList<PlayerPresence> ListLive(DateTime nowUtc)
        {
            if (++Calls == 1) throw new InvalidOperationException("redis down");
            return [User("a")];
        }
    }
}
