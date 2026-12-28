using GatewayServer;
using System.Diagnostics.CodeAnalysis;

namespace GatewayServerTests;

/// <summary>
/// パーティの編成ルール（docs/party-system-spec.md 3・4 章）を固定するテスト。
/// ガント 51〜52 番の退行検出にあたる。
/// </summary>
public class PartyServiceTests
{
    private static readonly DateTime Now = new(2026, 8, 2, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>テスト内でオンライン扱いにするユーザー。既定では登場人物すべて。</summary>
    private HashSet<string> _online = new(StringComparer.Ordinal) { "a", "b", "c", "d", "e" };

    private bool IsOnline(string userId) => _online.Contains(userId);

    private static string ZoneOf(string userId) => userId == "b" ? "Zone_2" : "Zone_Default";

    /// <summary>
    /// 生存値と職の解決。この一連のテストは編成のルールだけを見るので、
    /// 全員に同じ値を返す固定の解決子で足りる。
    /// </summary>
    private static (VitalsSnapshot Vitals, CharacterClass Class) VitalsOf(string userId)
        => (new VitalsSnapshot(40, 100, 20, 50), CharacterClass.Adventurer);

    private PartySnapshot Snapshot(PartyService service, string partyId)
    {
        PartySnapshot? snapshot = service.GetSnapshot(partyId, ZoneOf, IsOnline, VitalsOf);
        Assert.NotNull(snapshot);
        return snapshot!;
    }

    /// <summary>a をリーダー、b をメンバーとする 2 人パーティを作ります。</summary>
    private PartyService CreatePairParty(out string partyId)
    {
        var service = new PartyService();
        Assert.Equal(PartyCommandResult.Changed, service.Invite("a", "b", Now, out partyId, out bool created));
        Assert.True(created);
        Assert.Equal(PartyCommandResult.Changed, service.RespondToInvite("b", partyId, accept: true, Now, out _, out _));
        return service;
    }

    // -------------------------------------------------------------------------
    // 招待と参加
    // -------------------------------------------------------------------------

    [Fact]
    public void Invite_FromAnUnaffiliatedUserCreatesAPartyWithThemAsLeader()
    {
        var service = new PartyService();

        Assert.Equal(PartyCommandResult.Changed, service.Invite("a", "b", Now, out string partyId, out bool created));

        Assert.True(created);
        PartySnapshot snapshot = Snapshot(service, partyId);
        Assert.Equal("a", snapshot.LeaderUserId);
        Assert.Single(snapshot.Members);
    }

    [Fact]
    public void Invite_RejectsSelfAndAlreadyPartiedTargets()
    {
        PartyService service = CreatePairParty(out _);

        Assert.Equal(PartyCommandResult.InvalidTarget, service.Invite("a", "a", Now, out _, out _));
        Assert.Equal(PartyCommandResult.InvalidState, service.Invite("a", "b", Now, out _, out _));
    }

    [Fact]
    public void Invite_RejectsNonLeaders()
    {
        PartyService service = CreatePairParty(out _);

        Assert.Equal(PartyCommandResult.NotLeader, service.Invite("b", "c", Now, out _, out _));
    }

    [Fact]
    public void RespondToInvite_RejectsExpiredInvites()
    {
        var service = new PartyService();
        service.Invite("a", "b", Now, out string partyId, out _);

        DateTime tooLate = Now + PartyService.InviteLifetime + TimeSpan.FromSeconds(1);

        Assert.Equal(PartyCommandResult.InviteExpired, service.RespondToInvite("b", partyId, accept: true, tooLate, out _, out _));
    }

    [Fact]
    public void RespondToInvite_RejectsAPartyIdThatWasNotInvitedTo()
    {
        var service = new PartyService();
        service.Invite("a", "b", Now, out _, out _);

        Assert.Equal(PartyCommandResult.InviteExpired, service.RespondToInvite("b", "party-999", accept: true, Now, out _, out _));
    }

    [Fact]
    public void Decline_DisbandsThePartyThatOnlyExistedForThatInvite()
    {
        var service = new PartyService();
        service.Invite("a", "b", Now, out string partyId, out _);

        Assert.Equal(PartyCommandResult.Changed, service.RespondToInvite("b", partyId, accept: false, Now, out _, out _));

        // 招待した本人が未所属へ戻り、他の人から招待できる状態になる。
        Assert.Null(service.GetPartyId("a"));
        Assert.Contains("a", service.GetInviteCandidates("c", _online));
    }

    [Fact]
    public void ExpiredInvites_AreSweptAndReleaseTheLoneInviter()
    {
        var service = new PartyService();
        service.Invite("a", "b", Now, out _, out _);

        IReadOnlyList<string> expired = service.SweepExpiredInvites(Now + PartyService.InviteLifetime + TimeSpan.FromSeconds(1));

        Assert.Equal(new[] { "b" }, expired);
        Assert.Null(service.GetPartyId("a"));
    }

    [Fact]
    public void CleanUpAbandonedParty_UsesTheExplicitUtcTimeForInviteLiveness()
    {
        var service = new PartyService();
        Assert.Equal(PartyCommandResult.Changed, service.Invite("a", "b", Now, out string partyId, out _));

        Assert.False(service.CleanUpAbandonedParty(partyId, Now));
        Assert.True(service.CleanUpAbandonedParty(partyId, Now + PartyService.InviteLifetime + TimeSpan.FromSeconds(1)));
        Assert.Null(service.GetPartyId("a"));
    }

    [Fact]
    public void Accept_RejectsWhenThePartyIsFull()
    {
        var service = new PartyService();
        service.Invite("a", "b", Now, out string partyId, out _);
        service.RespondToInvite("b", partyId, accept: true, Now, out _, out _);

        foreach (string userId in new[] { "c", "d" })
        {
            service.Invite("a", userId, Now, out string id, out _);
            Assert.Equal(PartyCommandResult.Changed, service.RespondToInvite(userId, id, accept: true, Now, out _, out _));
        }

        Assert.Equal(PartyService.MaxMembers, Snapshot(service, partyId).Members.Count);

        // 定員に達したあとは招待自体が通らない。
        Assert.Equal(PartyCommandResult.PartyFull, service.Invite("a", "e", Now, out _, out _));
    }

    // -------------------------------------------------------------------------
    // 脱退・追放・リーダー委譲
    // -------------------------------------------------------------------------

    [Fact]
    public void Leave_TransfersLeadershipToTheOldestOnlineMember()
    {
        var service = new PartyService();
        service.Invite("a", "b", Now, out string partyId, out _);
        service.RespondToInvite("b", partyId, accept: true, Now, out _, out _);
        service.Invite("a", "c", Now, out _, out _);
        service.RespondToInvite("c", partyId, accept: true, Now, out _, out _);

        Assert.Equal(PartyCommandResult.Changed, service.Leave("a", IsOnline, out _, out bool disbanded, out _));

        Assert.False(disbanded);
        Assert.Equal("b", Snapshot(service, partyId).LeaderUserId);
    }

    [Fact]
    public void Leave_DisbandsThePartyWhenOnlyOneMemberWouldRemain()
    {
        PartyService service = CreatePairParty(out string partyId);

        Assert.Equal(PartyCommandResult.Changed, service.Leave("b", IsOnline, out _, out bool disbanded, out _));

        Assert.True(disbanded);
        Assert.Null(service.GetPartyId("a"));
        Assert.Null(service.GetPartyId("b"));
        Assert.Null(service.GetSnapshot(partyId, ZoneOf, IsOnline, VitalsOf));
    }

    [Fact]
    public void Leave_RejectsUsersWithoutAParty()
    {
        var service = new PartyService();

        Assert.Equal(PartyCommandResult.InvalidState, service.Leave("a", IsOnline, out _, out _, out _));
    }

    [Fact]
    public void Kick_IsLeaderOnlyAndCannotTargetTheLeaderThemselves()
    {
        var service = new PartyService();
        service.Invite("a", "b", Now, out string partyId, out _);
        service.RespondToInvite("b", partyId, accept: true, Now, out _, out _);
        service.Invite("a", "c", Now, out _, out _);
        service.RespondToInvite("c", partyId, accept: true, Now, out _, out _);

        Assert.Equal(PartyCommandResult.NotLeader, service.Kick("b", "c", IsOnline, out _, out _, out _));
        Assert.Equal(PartyCommandResult.InvalidTarget, service.Kick("a", "a", IsOnline, out _, out _, out _));
        Assert.Equal(PartyCommandResult.InvalidTarget, service.Kick("a", "d", IsOnline, out _, out _, out _));

        Assert.Equal(PartyCommandResult.Changed, service.Kick("a", "c", IsOnline, out _, out _, out _));
        Assert.Null(service.GetPartyId("c"));
    }

    // -------------------------------------------------------------------------
    // 切断
    // -------------------------------------------------------------------------

    [Fact]
    public void Disconnect_KeepsTheMemberButMarksThemOffline()
    {
        PartyService service = CreatePairParty(out string partyId);
        _online.Remove("b");

        Assert.True(service.HandleDisconnect("b", IsOnline, out string reported));

        Assert.Equal(partyId, reported);
        PartySnapshot snapshot = Snapshot(service, partyId);
        Assert.Equal(2, snapshot.Members.Count);
        Assert.False(snapshot.Members.Single(m => m.UserId == "b").IsOnline);
    }

    [Fact]
    public void Disconnect_MovesLeadershipToAnOnlineMember()
    {
        PartyService service = CreatePairParty(out string partyId);
        _online.Remove("a");

        service.HandleDisconnect("a", IsOnline, out _);

        Assert.Equal("b", Snapshot(service, partyId).LeaderUserId);
    }

    [Fact]
    public void Disconnect_KeepsTheLeaderWhenNobodyElseIsOnline()
    {
        PartyService service = CreatePairParty(out string partyId);
        _online = new HashSet<string>(StringComparer.Ordinal);

        service.HandleDisconnect("a", IsOnline, out _);

        Assert.Equal("a", Snapshot(service, partyId).LeaderUserId);
    }

    // -------------------------------------------------------------------------
    // 招待候補と表示情報
    // -------------------------------------------------------------------------

    [Fact]
    public void InviteCandidates_ExcludeSelfAndPartiedUsers()
    {
        PartyService service = CreatePairParty(out _);

        IReadOnlyList<string> candidates = service.GetInviteCandidates("c", _online);

        Assert.DoesNotContain("c", candidates);
        Assert.DoesNotContain("a", candidates);
        Assert.DoesNotContain("b", candidates);
        Assert.Contains("d", candidates);
    }

    /// <summary>
    /// 「別ゾーンにいても関係が切れない」ことを示す要件（仕様 1 章）が、
    /// 配信データとして成立していることを確認します。
    /// </summary>
    [Fact]
    public void Snapshot_CarriesEachMembersCurrentZone()
    {
        PartyService service = CreatePairParty(out string partyId);

        PartySnapshot snapshot = Snapshot(service, partyId);

        Assert.Equal("Zone_Default", snapshot.Members.Single(m => m.UserId == "a").ZoneName);
        Assert.Equal("Zone_2", snapshot.Members.Single(m => m.UserId == "b").ZoneName);
        Assert.True(snapshot.Members.Single(m => m.UserId == "a").IsLeader);
        Assert.False(snapshot.Members.Single(m => m.UserId == "b").IsLeader);
    }

    [Fact]
    public void DisbandedSnapshot_HasNoMembers()
    {
        PartySnapshot snapshot = PartyService.CreateDisbandedSnapshot("party-1");

        Assert.Equal("party-1", snapshot.PartyId);
        Assert.Empty(snapshot.Members);
    }

    // -------------------------------------------------------------------------
    // 解散時の通知先（レビューで見つかった不具合の回帰テスト）
    // -------------------------------------------------------------------------

    /// <summary>
    /// 解散するとサービス側の索引は空になるため、通知先を索引から引くと
    /// 残っていたメンバーへ解散が届かない。変更前の顔ぶれを返すことで防ぐ。
    /// </summary>
    [Fact]
    public void Leave_ReportsEveryoneWhoWasInThePartyBeforeTheChange()
    {
        PartyService service = CreatePairParty(out string partyId);

        service.Leave("b", IsOnline, out _, out bool disbanded, out IReadOnlyList<string> affected);

        Assert.True(disbanded);
        Assert.Equal(new[] { "a", "b" }, affected.OrderBy(x => x).ToArray());
        // 索引側は空になっているので、ここからは通知先を引けない。
        Assert.Empty(service.GetMemberUserIds(partyId));
    }

    [Fact]
    public void Kick_ReportsEveryoneWhoWasInThePartyBeforeTheChange()
    {
        PartyService service = CreatePairParty(out _);

        service.Kick("a", "b", IsOnline, out _, out bool disbanded, out IReadOnlyList<string> affected);

        Assert.True(disbanded);
        Assert.Equal(new[] { "a", "b" }, affected.OrderBy(x => x).ToArray());
    }

    [Fact]
    public void Decline_ReportsTheInviterSoTheyCanBeToldAboutTheDisband()
    {
        var service = new PartyService();
        service.Invite("a", "b", Now, out string partyId, out _);

        service.RespondToInvite("b", partyId, accept: false, Now, out string inviter, out bool disbanded);

        Assert.Equal("a", inviter);
        Assert.True(disbanded);
    }

    [Fact]
    public void Decline_DoesNotDisbandAPartyThatStillHasRealMembers()
    {
        var service = new PartyService();
        service.Invite("a", "b", Now, out string partyId, out _);
        service.RespondToInvite("b", partyId, accept: true, Now, out _, out _);
        service.Invite("a", "c", Now, out _, out _);

        service.RespondToInvite("c", partyId, accept: false, Now, out _, out bool disbanded);

        Assert.False(disbanded);
        Assert.Equal(2, Snapshot(service, partyId).Members.Count);
    }

    [Fact]
    public void SweepExpiredInvites_DoesNotConsumeAnInviteReplacedAfterItsSnapshot()
    {
        var store = new SnapshotHookPartyStore(new InMemoryPartyStore());
        var first = new PartyService(store, new GatewayEntityIdGenerator("first", Now));
        var second = new PartyService(store, new GatewayEntityIdGenerator("second", Now));

        Assert.Equal(PartyCommandResult.Changed, first.Invite("leader-a", "target", Now, out string oldPartyId, out _));
        Assert.Equal(PartyCommandResult.Changed, second.Invite("leader-b", "other", Now, out string replacementPartyId, out _));
        DateTime sweepAt = Now + PartyService.InviteLifetime + TimeSpan.FromSeconds(1);
        store.AfterInviteSnapshot = () =>
        {
            store.AfterInviteSnapshot = null;
            Assert.Equal(PartyCommandResult.Changed, second.Invite("leader-b", "target", sweepAt, out string actualReplacementPartyId, out _));
            Assert.Equal(replacementPartyId, actualReplacementPartyId);
        };

        Assert.Equal(["other"], first.SweepExpiredInvites(sweepAt));
        Assert.True(store.TryGetInvite("target", out PartyInviteData current));
        Assert.Equal(replacementPartyId, current.PartyId);
        Assert.Null(first.GetPartyId("leader-a"));
        Assert.Equal(replacementPartyId, first.GetPartyId("leader-b"));
        Assert.NotEqual(oldPartyId, replacementPartyId);
    }

    /// <summary>
    /// 接続数が数百になる Bot スウォーム検証で配信量が膨らまないよう、候補は頭打ちにする。
    /// </summary>
    [Fact]
    public void InviteCandidates_AreCappedForLargeSessionCounts()
    {
        var service = new PartyService();
        var many = Enumerable.Range(0, 500).Select(i => $"u{i}").ToArray();

        IReadOnlyList<string> candidates = service.GetInviteCandidates("u0", many);

        Assert.Equal(PartyService.MaxInviteCandidates, candidates.Count);
        Assert.DoesNotContain("u0", candidates);
    }

    /// <summary>
    /// パーティ画面は別ゾーンのメンバーの HP も出す。編成の配信に生存値と職が
    /// 載っていることを固定する（載っていないとクライアント側に取得手段が無い）。
    /// </summary>
    [Fact]
    public void Snapshot_CarriesVitalsAndClassForEveryMember()
    {
        PartyService service = CreatePairParty(out string partyId);

        PartySnapshot snapshot = Snapshot(service, partyId);

        Assert.All(snapshot.Members, member =>
        {
            Assert.Equal(40, member.CurrentHealth);
            Assert.Equal(100, member.MaxHealth);
            Assert.Equal(20, member.CurrentMana);
            Assert.Equal(50, member.MaxMana);
            Assert.Equal(CharacterClass.Adventurer, member.Class);
        });
    }

    private sealed class SnapshotHookPartyStore(IPartyStore inner) : IPartyStore
    {
        public Action? AfterInviteSnapshot { get; set; }

        public bool TryGetParty(string partyId, [NotNullWhen(true)] out PartyData? party) => inner.TryGetParty(partyId, out party);
        public bool TryGetPartyIdByUser(string userId, [NotNullWhen(true)] out string? partyId) => inner.TryGetPartyIdByUser(userId, out partyId);
        public PartyWriteResult TryCreateParty(string partyId, string leaderUserId) => inner.TryCreateParty(partyId, leaderUserId);
        public PartyWriteResult TryAddMember(string partyId, long expectedRevision, string userId, int maxMembers) => inner.TryAddMember(partyId, expectedRevision, userId, maxMembers);
        public PartyWriteResult TryRemoveMember(string partyId, long expectedRevision, string userId, string? preferredSuccessorUserId, int disbandWhenAtMost) => inner.TryRemoveMember(partyId, expectedRevision, userId, preferredSuccessorUserId, disbandWhenAtMost);
        public PartyWriteResult TrySetLeader(string partyId, long expectedRevision, string newLeaderUserId) => inner.TrySetLeader(partyId, expectedRevision, newLeaderUserId);
        public PartyWriteResult TryDisband(string partyId, long expectedRevision) => inner.TryDisband(partyId, expectedRevision);
        public bool TryGetInvite(string userId, out PartyInviteData invite) => inner.TryGetInvite(userId, out invite);
        public bool TrySaveInvite(string userId, PartyInviteData invite, long expectedPartyRevision, DateTime nowUtc, out PartyInviteData? replacedInvite) => inner.TrySaveInvite(userId, invite, expectedPartyRevision, nowUtc, out replacedInvite);
        public bool RemoveInvite(string userId) => inner.RemoveInvite(userId);
        public bool TryConsumeInvite(string userId, string expectedPartyId, long expectedRevision, DateTime nowUtc, out PartyInviteData invite) => inner.TryConsumeInvite(userId, expectedPartyId, expectedRevision, nowUtc, out invite);
        public IEnumerable<KeyValuePair<string, PartyInviteData>> GetAllInvites()
        {
            List<KeyValuePair<string, PartyInviteData>> snapshot = inner.GetAllInvites().ToList();
            Action? action = AfterInviteSnapshot;
            action?.Invoke();
            return snapshot;
        }
        public bool TryDisbandAbandonedParty(string partyId, long expectedRevision, DateTime nowUtc) => inner.TryDisbandAbandonedParty(partyId, expectedRevision, nowUtc);
    }
}
