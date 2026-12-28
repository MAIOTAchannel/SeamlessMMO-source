extern alias gatewayapp;
using System;
using System.Collections.Generic;
using GatewayServer;

namespace GatewayServer.Tests;

/// <summary>
/// セッション所有権・リース・fencing（#29 / handoff §15 の 1 番目）。
///
/// ここで固定したいのは 4 点。
///   1. 単一 Gateway では従来と同じ「居れば処理、居なければ捨てる」に退化すること。
///   2. リースが切れたセッションは別 Gateway が引き取れること。
///   3. 引き取り後、古い fencing token の書き込みが拒否されること
///      （拒否できないと、分断から復帰した旧所有者が新しい状態を静かに上書きする）。
///   4. 「知らないセッション」と「他 Gateway が所有」が別物として返ること。
/// </summary>
public class SessionOwnershipTests
{
    private const string GatewayA = "gateway-a";
    private const string GatewayB = "gateway-b";
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly DateTime T0 = new(2026, 9, 7, 12, 0, 0, DateTimeKind.Utc);

    private static InMemorySessionOwnershipStore NewStore() => new();

    // ---- 1. 単一 Gateway の回帰固定 -------------------------------------------------

    [Fact]
    public void SingleGateway_AcquireThenLookup_IsOwnedBySelf()
    {
        InMemorySessionOwnershipStore store = NewStore();

        Assert.True(store.TryAcquire("s1", GatewayA, zoneId: 7, T0, Lease, out SessionOwnership owned));
        Assert.Equal(GatewayA, owned.GatewayId);
        Assert.Equal(7, owned.ZoneId);
        Assert.Equal(T0 + Lease, owned.LeaseExpiresUtc);

        SessionOwnershipLookup lookup = store.Lookup("s1", GatewayA, T0);
        Assert.Equal(SessionOwnershipStatus.OwnedBySelf, lookup.Status);
        Assert.Equal(owned, lookup.Ownership);
    }

    [Fact]
    public void SingleGateway_NeverSeesOwnedByOther_AcrossTheSessionLifecycle()
    {
        InMemorySessionOwnershipStore store = NewStore();

        // Hello → 再 Hello（同じ sessionId の取り直し）→ 切断、という Gateway 側の一巡。
        Assert.True(store.TryAcquire("s1", GatewayA, -1, T0, Lease, out SessionOwnership first));
        Assert.True(store.TryAcquire("s1", GatewayA, 3, T0, Lease, out SessionOwnership second));
        Assert.Equal(SessionOwnershipStatus.OwnedBySelf, store.Lookup("s1", GatewayA, T0).Status);

        // 取り直しでも token は前へ進む。旧 token を握ったままの経路を弾けるようにするため。
        Assert.True(second.FencingToken > first.FencingToken);
        Assert.False(store.TryRenew("s1", GatewayA, first.FencingToken, 3, T0, Lease, out _));

        Assert.True(store.TryRelease("s1", GatewayA, second.FencingToken));
        Assert.Equal(SessionOwnershipStatus.Unknown, store.Lookup("s1", GatewayA, T0).Status);
    }

    [Fact]
    public void SingleGateway_RenewKeepsTheLeaseAliveAndRecordsTheZone()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayA, -1, T0, Lease, out SessionOwnership owned));

        DateTime later = T0 + TimeSpan.FromSeconds(10);
        Assert.True(store.TryRenew("s1", GatewayA, owned.FencingToken, 42, later, Lease, out SessionOwnership renewed));

        // 延長は所有権の移動ではないので token は据え置き。上げると自分の他の経路が弾かれる。
        Assert.Equal(owned.FencingToken, renewed.FencingToken);
        Assert.Equal(42, renewed.ZoneId);
        Assert.Equal(later + Lease, renewed.LeaseExpiresUtc);
        Assert.False(renewed.IsLeaseExpired(later + TimeSpan.FromSeconds(29)));
    }

    [Fact]
    public void PreserveZoneRenewExtendsOnlyTheExactLiveOwnerAndNeverRollsBackItsZone()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayA, 7, T0, Lease, out SessionOwnership acquired));
        DateTime switchedAt = T0 + TimeSpan.FromSeconds(5);
        Assert.True(store.TryRenew("s1", GatewayA, acquired.FencingToken, 42, switchedAt, Lease,
            out SessionOwnership switched));

        DateTime recoveryAt = switchedAt + TimeSpan.FromSeconds(5);
        Assert.False(store.TryRenewPreservingZone("s1", GatewayB, switched.FencingToken,
            recoveryAt, Lease, out SessionOwnership wrongGateway));
        Assert.Equal(switched, wrongGateway);
        Assert.False(store.TryRenewPreservingZone("s1", GatewayA, switched.FencingToken + 1,
            recoveryAt, Lease, out SessionOwnership wrongToken));
        Assert.Equal(switched, wrongToken);
        Assert.True(store.TryRenewPreservingZone("s1", GatewayA, switched.FencingToken, recoveryAt, Lease,
            out SessionOwnership renewed));

        Assert.Equal(42, renewed.ZoneId);
        Assert.Equal(switched.FencingToken, renewed.FencingToken);
        Assert.Equal(recoveryAt + Lease, renewed.LeaseExpiresUtc);
    }

    [Fact]
    public void PreserveZoneRenewAcceptsExactExpiryButNeverRevivesAnExpiredOrReplacedOwner()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayA, 7, T0, Lease, out SessionOwnership first));
        Assert.True(store.TryRenewPreservingZone("s1", GatewayA, first.FencingToken, T0 + Lease, Lease,
            out SessionOwnership boundary));
        Assert.Equal(7, boundary.ZoneId);

        DateTime expired = boundary.LeaseExpiresUtc + TimeSpan.FromMilliseconds(1);
        Assert.False(store.TryRenewPreservingZone("s1", GatewayA, boundary.FencingToken, expired, Lease,
            out SessionOwnership expiredOwner));
        Assert.Equal(boundary, expiredOwner);
        Assert.True(store.TryAcquire("s1", GatewayB, 9, expired, Lease, out SessionOwnership replacement));
        Assert.False(store.TryRenewPreservingZone("s1", GatewayA, boundary.FencingToken, expired, Lease,
            out SessionOwnership current));
        Assert.Equal(replacement, current);
    }

    [Fact]
    public void PreserveZoneRenewRejectsInvalidExpiryWithoutMutatingTheRecord()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayA, 7, T0, Lease, out SessionOwnership acquired));
        Assert.False(store.TryRenewPreservingZone("s1", GatewayA, acquired.FencingToken, T0,
            TimeSpan.FromTicks(1), out _));
        Assert.False(store.TryRenewPreservingZone("s1", GatewayA, acquired.FencingToken, T0,
            TimeSpan.Zero, out _));
        Assert.False(store.TryRenewPreservingZone("s1", GatewayA, acquired.FencingToken,
            DateTime.MaxValue, Lease, out _));
        Assert.Equal(acquired, store.Lookup("s1", GatewayA, T0).Ownership);
    }

    [Fact]
    public async Task PreserveZoneRenewCannotOverwriteAConcurrentNormalZoneAdvance()
    {
        for (int iteration = 0; iteration < 32; iteration++)
        {
            InMemorySessionOwnershipStore store = NewStore();
            Assert.True(store.TryAcquire("s1", GatewayA, 7, T0, Lease, out SessionOwnership acquired));
            using var gate = new Barrier(2);
            Task<bool> preserve = Task.Run(() =>
            {
                gate.SignalAndWait();
                return store.TryRenewPreservingZone("s1", GatewayA, acquired.FencingToken,
                    T0 + TimeSpan.FromSeconds(1), Lease, out _);
            });
            Task<bool> normal = Task.Run(() =>
            {
                gate.SignalAndWait();
                return store.TryRenew("s1", GatewayA, acquired.FencingToken, 99,
                    T0 + TimeSpan.FromSeconds(1), Lease, out _);
            });

            Assert.True(await preserve);
            Assert.True(await normal);
            Assert.Equal(99, store.Lookup("s1", GatewayA,
                T0 + TimeSpan.FromSeconds(1)).Ownership.ZoneId);
        }
    }

    // ---- 2. リース期限切れと引き取り -------------------------------------------------

    [Fact]
    public void LiveLease_CannotBeTakenOverByAnotherGateway()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayA, 7, T0, Lease, out _));

        DateTime beforeExpiry = T0 + TimeSpan.FromSeconds(29);
        Assert.False(store.TryAcquire("s1", GatewayB, 7, beforeExpiry, Lease, out SessionOwnership holder));

        // 失敗時に現在の所有者が返るからこそ、呼び出し側が「どこへ転送すべきか」を決められる。
        Assert.Equal(GatewayA, holder.GatewayId);
    }

    [Fact]
    public void ExpiredLease_CanBeTakenOverByAnotherGateway()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayA, 7, T0, Lease, out SessionOwnership original));

        DateTime afterExpiry = T0 + Lease + TimeSpan.FromSeconds(1);
        Assert.True(store.TryAcquire("s1", GatewayB, 7, afterExpiry, Lease, out SessionOwnership taken));

        Assert.Equal(GatewayB, taken.GatewayId);
        Assert.True(taken.FencingToken > original.FencingToken);
        Assert.Equal(SessionOwnershipStatus.OwnedBySelf, store.Lookup("s1", GatewayB, afterExpiry).Status);
        Assert.Equal(SessionOwnershipStatus.OwnedByOther, store.Lookup("s1", GatewayA, afterExpiry).Status);
    }

    [Fact]
    public void LeaseBoundary_AtExactExpiryIsStillHeld_AndOnlyLaterCanBeTaken()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayA, 7, T0, Lease, out _));

        // IsLeaseExpired は now > expiry のときだけ真。Redis 側だけ >=/ > がずれると、
        // 同じ時刻入力で片方は所有を奪い、片方は拒否する分散境界になる。
        Assert.False(store.TryAcquire("s1", GatewayB, 7, T0 + Lease, Lease, out _));
        Assert.True(store.TryAcquire("s1", GatewayB, 7, T0 + Lease + TimeSpan.FromMilliseconds(1), Lease, out _));
    }

    [Fact]
    public void FencingTokens_IncreaseOnEveryHandover()
    {
        InMemorySessionOwnershipStore store = NewStore();
        var tokens = new List<long>();
        DateTime now = T0;
        string[] owners = [GatewayA, GatewayB, GatewayA, GatewayB];

        foreach (string owner in owners)
        {
            Assert.True(store.TryAcquire("s1", owner, -1, now, Lease, out SessionOwnership ownership));
            tokens.Add(ownership.FencingToken);
            now += Lease + TimeSpan.FromSeconds(1);
        }

        for (int i = 1; i < tokens.Count; i++)
            Assert.True(tokens[i] > tokens[i - 1], $"token {i} was not greater than {i - 1}");
    }

    // ---- 3. 古い fencing token の拒否 ------------------------------------------------

    [Fact]
    public void StaleFencingToken_IsRejectedAfterHandover()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayA, 7, T0, Lease, out SessionOwnership stale));

        DateTime afterExpiry = T0 + Lease + TimeSpan.FromSeconds(1);
        Assert.True(store.TryAcquire("s1", GatewayB, 9, afterExpiry, Lease, out SessionOwnership fresh));

        // 分断から復帰した A の遅れた書き込み。通すと B が入れたゾーン 9 が 7 へ巻き戻る。
        Assert.False(store.TryRenew("s1", GatewayA, stale.FencingToken, 7, afterExpiry, Lease, out SessionOwnership holder));
        Assert.Equal(GatewayB, holder.GatewayId);

        SessionOwnershipLookup lookup = store.Lookup("s1", GatewayB, afterExpiry);
        Assert.Equal(9, lookup.Ownership.ZoneId);
        Assert.Equal(fresh.FencingToken, lookup.Ownership.FencingToken);
    }

    [Fact]
    public void StaleFencingToken_CannotReleaseTheNewOwnersRecord()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayA, 7, T0, Lease, out SessionOwnership stale));

        DateTime afterExpiry = T0 + Lease + TimeSpan.FromSeconds(1);
        Assert.True(store.TryAcquire("s1", GatewayB, 9, afterExpiry, Lease, out _));

        // 旧所有者の切断後始末が新所有者の記録を消すと、生きているセッションの所有者が
        // 突然いなくなり、以後のパケットが「知らないセッション」に戻る。
        Assert.False(store.TryRelease("s1", GatewayA, stale.FencingToken));
        Assert.Equal(SessionOwnershipStatus.OwnedBySelf, store.Lookup("s1", GatewayB, afterExpiry).Status);
    }

    [Fact]
    public void Renew_IsRejectedForAReleasedSession()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayA, 7, T0, Lease, out SessionOwnership owned));
        Assert.True(store.TryRelease("s1", GatewayA, owned.FencingToken));

        // 延長で復活させてしまうと、切断済みの所有権が残り続けて誰も引き取れなくなる。
        Assert.False(store.TryRenew("s1", GatewayA, owned.FencingToken, 7, T0, Lease, out _));
        Assert.Equal(SessionOwnershipStatus.Unknown, store.Lookup("s1", GatewayA, T0).Status);
    }

    // ---- 4. 「知らない」と「他方が所有」の区別 ---------------------------------------

    [Fact]
    public void UnknownSession_AndSessionOwnedElsewhere_AreDistinct()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("owned-by-b", GatewayB, 5, T0, Lease, out _));

        SessionOwnershipLookup unknown = store.Lookup("never-seen", GatewayA, T0);
        Assert.Equal(SessionOwnershipStatus.Unknown, unknown.Status);
        Assert.Equal(default, unknown.Ownership);

        SessionOwnershipLookup elsewhere = store.Lookup("owned-by-b", GatewayA, T0);
        Assert.Equal(SessionOwnershipStatus.OwnedByOther, elsewhere.Status);
        Assert.Equal(GatewayB, elsewhere.Ownership.GatewayId);
        Assert.Equal(5, elsewhere.Ownership.ZoneId);
    }

    [Fact]
    public void ExpiredLease_StillReportsTheOwnerRatherThanUnknown()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("s1", GatewayB, 5, T0, Lease, out _));

        DateTime afterExpiry = T0 + Lease + TimeSpan.FromSeconds(1);
        SessionOwnershipLookup lookup = store.Lookup("s1", GatewayA, afterExpiry);

        // 期限切れを Unknown へ潰すと、また「知らないセッション」と同じ無言破棄に戻る。
        Assert.Equal(SessionOwnershipStatus.OwnedByOther, lookup.Status);
        Assert.True(lookup.Ownership.IsLeaseExpired(afterExpiry));
    }

    [Fact]
    public void ListOwnedBy_ReturnsOnlyLiveLeasesOfThatGateway()
    {
        InMemorySessionOwnershipStore store = NewStore();
        Assert.True(store.TryAcquire("live", GatewayA, 1, T0, Lease, out _));
        Assert.True(store.TryAcquire("other", GatewayB, 2, T0, Lease, out _));
        Assert.True(store.TryAcquire("expired", GatewayA, 3, T0, TimeSpan.FromSeconds(1), out _));

        DateTime later = T0 + TimeSpan.FromSeconds(5);
        IReadOnlyList<SessionOwnership> owned = store.ListOwnedBy(GatewayA, later);

        Assert.Single(owned);
        Assert.Equal("live", owned[0].SessionId);
    }
}

/// <summary>
/// Gateway ID の決め方（#29）。単一 Gateway 構成では未設定のまま起動できることと、
/// 再起動をまたいで同じ ID になることを固定する。
/// </summary>
public class GatewayIdentityTests
{
    private static Func<string, string?> Env(params (string Key, string Value)[] values)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in values)
            map[key] = value;

        return name => map.TryGetValue(name, out string? value) ? value : null;
    }

    [Fact]
    public void ExplicitGatewayId_Wins()
    {
        GatewayIdentity identity = GatewayIdentity.FromEnvironment(
            Env(("GATEWAY_ID", "shard-02"), ("HOSTNAME", "gateway-7f9c")), "some-machine");

        Assert.Equal("shard-02", identity.Id);
        Assert.True(identity.IsExplicit);
    }

    [Fact]
    public void HostnameIsUsedWhenNothingIsConfigured()
    {
        // Kubernetes は HOSTNAME に Pod 名を入れる。replicas > 1 でも衝突せず、
        // 明示設定なしで 2 台目を立てられる。
        GatewayIdentity identity = GatewayIdentity.FromEnvironment(
            Env(("HOSTNAME", "gateway-7f9c")), "some-machine");

        Assert.Equal("gateway-7f9c", identity.Id);
        Assert.False(identity.IsExplicit);
    }

    [Fact]
    public void MachineNameIsTheLastResortBeforeTheFixedFallback()
    {
        Assert.Equal("dev-box", GatewayIdentity.FromEnvironment(Env(), "DEV-BOX").Id);
        Assert.Equal(GatewayIdentity.FallbackId, GatewayIdentity.FromEnvironment(Env(), null).Id);
        Assert.Equal(GatewayIdentity.FallbackId, GatewayIdentity.FromEnvironment(Env(("GATEWAY_ID", "  ")), "  ").Id);
    }

    [Fact]
    public void TheDefaultIdIsStableAcrossRestarts()
    {
        // ランダム既定値だと、再起動のたびに回収されない所有者が共有ストアへ積み上がる。
        Func<string, string?> env = Env(("HOSTNAME", "gateway-7f9c"));
        Assert.Equal(
            GatewayIdentity.FromEnvironment(env, "machine").Id,
            GatewayIdentity.FromEnvironment(env, "machine").Id);
    }

    [Fact]
    public void IdsAreNormalizedSoCasingAndPunctuationDoNotSplitOneGatewayIntoTwo()
    {
        Assert.Equal(
            GatewayIdentity.FromEnvironment(Env(("GATEWAY_ID", "Gateway A")), null).Id,
            GatewayIdentity.FromEnvironment(Env(("GATEWAY_ID", "gateway/a")), null).Id);

        Assert.Equal("gateway-a", GatewayIdentity.FromEnvironment(Env(("GATEWAY_ID", "Gateway A")), null).Id);

        string longId = GatewayIdentity.FromEnvironment(Env(("GATEWAY_ID", new string('x', 200))), null).Id;
        Assert.Equal(GatewayIdentity.MaxIdLength, longId.Length);
    }
}

public class GatewayRealtimeStoreExceptionContainmentTests
{
    private static readonly DateTime NowUtc = new(2026, 11, 14, 6, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private sealed class ThrowingOwnershipStore : gatewayapp::GatewayServer.ISessionOwnershipStore
    {
        public bool TryAcquire(string sessionId, string gatewayId, int zoneId, DateTime nowUtc, TimeSpan leaseDuration,
            out gatewayapp::GatewayServer.SessionOwnership ownership) =>
            throw new TimeoutException("redis timeout");

        public bool TryRenew(string sessionId, string gatewayId, long fencingToken, int zoneId, DateTime nowUtc,
            TimeSpan leaseDuration, out gatewayapp::GatewayServer.SessionOwnership ownership) =>
            throw new TimeoutException("redis timeout");

        public bool TryRenewPreservingZone(string sessionId, string gatewayId, long fencingToken, DateTime nowUtc,
            TimeSpan leaseDuration, out gatewayapp::GatewayServer.SessionOwnership ownership) =>
            throw new TimeoutException("redis timeout");

        public gatewayapp::GatewayServer.SessionOwnershipLookup Lookup(string sessionId, string gatewayId, DateTime nowUtc) =>
            throw new TimeoutException("redis timeout");

        public bool TryRelease(string sessionId, string gatewayId, long fencingToken) =>
            throw new TimeoutException("redis timeout");

        public IReadOnlyList<gatewayapp::GatewayServer.SessionOwnership> ListOwnedBy(string gatewayId, DateTime nowUtc) =>
            throw new TimeoutException("redis timeout");
    }

    private sealed class ThrowingPresenceStore : gatewayapp::GatewayServer.IPlayerPresenceStore
    {
        public bool TryUpsert(gatewayapp::GatewayServer.PlayerPresence presence, DateTime nowUtc, TimeSpan ttl) =>
            throw new TimeoutException("redis timeout");

        public bool TryRemove(string userId, string sessionId, string gatewayId, long fencingToken) =>
            throw new TimeoutException("redis timeout");

        public bool TryGet(string userId, DateTime nowUtc, out gatewayapp::GatewayServer.PlayerPresence presence) =>
            throw new TimeoutException("redis timeout");

        public IReadOnlyList<gatewayapp::GatewayServer.PlayerPresence> ListLive(DateTime nowUtc) =>
            throw new TimeoutException("redis timeout");
    }

    [Fact]
    public void TryRenewSessionOwnership_WhenStoreThrows_ReturnsFalseAndRecordsFailureMetric()
    {
        var counter = gatewayapp::GatewayServer.GatewayMetrics.RealtimeEffectFailures.WithLabels("ownership_renew", "exception");
        double before = counter.Value;

        bool renewed = gatewayapp::GatewayServer.GateWayServer.TryRenewSessionOwnership(
            new ThrowingOwnershipStore(),
            "session-1",
            "gateway-a",
            fencingToken: 7,
            zoneId: 21,
            NowUtc,
            Lease,
            out gatewayapp::GatewayServer.SessionOwnership ownership);

        Assert.False(renewed);
        Assert.Equal(default, ownership);
        Assert.Equal(before + 1.0, counter.Value);
    }

    [Fact]
    public void LookupSessionOwnershipSafe_WhenStoreThrows_ReturnsUnknownAndRecordsFailureMetric()
    {
        var counter = gatewayapp::GatewayServer.GatewayMetrics.RealtimeEffectFailures.WithLabels("ownership_lookup", "exception");
        double before = counter.Value;

        gatewayapp::GatewayServer.SessionOwnershipLookup lookup =
            gatewayapp::GatewayServer.GateWayServer.LookupSessionOwnershipSafe(
                new ThrowingOwnershipStore(),
                "session-1",
                "gateway-a",
                NowUtc);

        Assert.Equal(gatewayapp::GatewayServer.SessionOwnershipStatus.Unknown, lookup.Status);
        Assert.Equal(default, lookup.Ownership);
        Assert.Equal(before + 1.0, counter.Value);
    }

    [Fact]
    public void PresenceReadHelpers_WhenStoreThrows_ContainExceptionsAndRecordFailureMetrics()
    {
        var getCounter = gatewayapp::GatewayServer.GatewayMetrics.RealtimeEffectFailures.WithLabels("presence_get", "exception");
        var listCounter = gatewayapp::GatewayServer.GatewayMetrics.RealtimeEffectFailures.WithLabels("presence_list", "exception");
        double getBefore = getCounter.Value;
        double listBefore = listCounter.Value;

        var store = new ThrowingPresenceStore();
        Assert.False(gatewayapp::GatewayServer.GateWayServer.TryGetPresenceSafe(
            store,
            "user-1",
            NowUtc,
            out gatewayapp::GatewayServer.PlayerPresence presence));
        Assert.Equal(default, presence);
        Assert.Equal(getBefore + 1.0, getCounter.Value);

        IReadOnlyList<gatewayapp::GatewayServer.PlayerPresence> live =
            gatewayapp::GatewayServer.GateWayServer.ListLivePresenceSafe(store, NowUtc);
        Assert.Empty(live);
        Assert.Equal(listBefore + 1.0, listCounter.Value);

        var cache = new gatewayapp::GatewayServer.GuildCandidatePresenceCache(() => store, () => NowUtc);
        gatewayapp::GatewayServer.GuildCandidatePresenceCache.Snapshot snapshot =
            gatewayapp::GatewayServer.GateWayServer.TryGetGuildCandidatePresenceSnapshot(cache);
        Assert.Empty(snapshot.SelectFor("user-1"));
        Assert.Equal(listBefore + 2.0, listCounter.Value);
    }

    [Fact]
    public void TrySweepExpiredInvites_WhenSweepThrows_ReturnsEmptyAndRecordsFailureMetric()
    {
        var partyCounter = gatewayapp::GatewayServer.GatewayMetrics.RealtimeEffectFailures.WithLabels("party_sweep", "exception");
        var guildCounter = gatewayapp::GatewayServer.GatewayMetrics.RealtimeEffectFailures.WithLabels("guild_sweep", "exception");
        double partyBefore = partyCounter.Value;
        double guildBefore = guildCounter.Value;

        IReadOnlyList<string> partyExpired = gatewayapp::GatewayServer.GateWayServer.TrySweepExpiredInvites(
            _ => throw new TimeoutException("redis timeout"),
            NowUtc,
            "party_sweep");
        IReadOnlyList<string> guildExpired = gatewayapp::GatewayServer.GateWayServer.TrySweepExpiredInvites(
            _ => throw new TimeoutException("redis timeout"),
            NowUtc,
            "guild_sweep");

        Assert.Empty(partyExpired);
        Assert.Empty(guildExpired);
        Assert.Equal(partyBefore + 1.0, partyCounter.Value);
        Assert.Equal(guildBefore + 1.0, guildCounter.Value);
    }
}
