using GatewayServer;

namespace GatewayServerTests;

/// <summary>
/// ギルドの所属と勧誘のルール（docs/guild-system-spec.md 3・7 章）を固定するテスト。
///
/// とくに**パーティとの差異**（1 人でも解散しない／切断でマスターを移譲しない）は、
/// 取り違えると恒久的な所属という前提そのものが壊れるため、明示的に固定する。
/// </summary>
public class GuildServiceTests
{
    private const string Master = "user-1";
    private const string Member = "user-2";

    private static readonly DateTime Now = new(2026, 8, 11, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>全員オンライン扱い。オンライン依存の挙動は個別のテストで上書きする。</summary>
    private static bool AllOnline(string userId) => true;

    private static string ZoneOf(string userId) => "Zone_Default";

    /// <summary>マスター 1 人のギルドを作る。</summary>
    private static GuildService CreateWithGuild(out string guildId)
    {
        var service = new GuildService();
        Assert.Equal(GuildCommandResult.Changed, service.Create(Master, "テスト団", out guildId));
        return service;
    }

    /// <summary>マスター + メンバー 1 人のギルドを作る。</summary>
    private static GuildService CreateWithTwoMembers(out string guildId)
    {
        GuildService service = CreateWithGuild(out guildId);
        Assert.Equal(GuildCommandResult.Changed, service.Invite(Master, Member, Now, out _, out _));
        Assert.Equal(GuildCommandResult.Changed, service.RespondToInvite(Member, guildId, accept: true, Now, out _));
        return service;
    }

    private static GuildSnapshot Snapshot(GuildService service, string guildId)
    {
        GuildSnapshot? snapshot = service.GetSnapshot(guildId, ZoneOf, AllOnline);
        Assert.NotNull(snapshot);
        return snapshot!;
    }

    private static GuildData StoredGuild(string guildId, string masterUserId, params string[] members)
        => new()
        {
            GuildId = guildId,
            Name = $"{guildId}-name",
            MasterUserId = masterUserId,
            Members = members,
            // ImportGuild は受信元の runtime revision を採用しない。値はその確認用に意図的に大きい。
            Revision = 999,
        };

    // -------------------------------------------------------------------------
    // 設立（検証項目 1〜3）
    // -------------------------------------------------------------------------

    [Fact]
    public void Create_MakesTheFounderMasterAndKeepsTheGuildWithASingleMember()
    {
        GuildService service = CreateWithGuild(out string guildId);

        GuildSnapshot snapshot = Snapshot(service, guildId);
        Assert.Equal("テスト団", snapshot.Name);
        Assert.Equal(Master, snapshot.MasterUserId);
        Assert.Single(snapshot.Members);
        Assert.True(snapshot.Members[0].IsMaster);
        Assert.Equal(guildId, service.GetGuildId(Master));
    }

    [Fact]
    public void Create_RejectsASecondGuildWhileAlreadyInOne()
    {
        GuildService service = CreateWithGuild(out _);

        Assert.Equal(GuildCommandResult.InvalidState, service.Create(Master, "二個目", out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("あいうえおかきくけこさしすせそたちつてとなにぬねのは")] // 25 文字
    public void Create_RejectsInvalidNames(string name)
    {
        var service = new GuildService();

        Assert.Equal(GuildCommandResult.NameInvalid, service.Create(Master, name, out _));
        Assert.Null(service.GetGuildId(Master));
    }

    [Fact]
    public void Create_TrimsSurroundingWhitespaceFromTheName()
    {
        var service = new GuildService();
        service.Create(Master, "  余白の団  ", out string guildId);

        Assert.Equal("余白の団", Snapshot(service, guildId).Name);
    }

    // -------------------------------------------------------------------------
    // 勧誘（検証項目 4〜7）
    // -------------------------------------------------------------------------

    [Fact]
    public void Invite_RequiresMasterAndAGuild()
    {
        var service = new GuildService();

        // 未所属では勧誘できない。
        Assert.Equal(GuildCommandResult.InvalidState, service.Invite(Master, Member, Now, out _, out _));

        GuildService withGuild = CreateWithTwoMembers(out _);
        // 一般メンバーは勧誘できない。
        Assert.Equal(GuildCommandResult.NotMaster, withGuild.Invite(Member, "user-3", Now, out _, out _));
    }

    [Fact]
    public void Invite_RejectsSelfAndAlreadyAffiliatedTargets()
    {
        GuildService service = CreateWithTwoMembers(out _);

        Assert.Equal(GuildCommandResult.InvalidTarget, service.Invite(Master, Master, Now, out _, out _));
        Assert.Equal(GuildCommandResult.InvalidState, service.Invite(Master, Member, Now, out _, out _));
    }

    [Fact]
    public void RespondToInvite_AcceptJoinsAndDeclineDoesNot()
    {
        GuildService service = CreateWithGuild(out string guildId);
        service.Invite(Master, Member, Now, out _, out _);

        Assert.Equal(GuildCommandResult.Changed, service.RespondToInvite(Member, guildId, false, Now, out string inviter));
        Assert.Equal(Master, inviter);
        Assert.Null(service.GetGuildId(Member));

        service.Invite(Master, Member, Now, out _, out _);
        Assert.Equal(GuildCommandResult.Changed, service.RespondToInvite(Member, guildId, true, Now, out _));
        Assert.Equal(guildId, service.GetGuildId(Member));
        Assert.Equal(2, Snapshot(service, guildId).Members.Count);
    }

    [Fact]
    public void RespondToInvite_RejectsExpiredInvites()
    {
        GuildService service = CreateWithGuild(out string guildId);
        service.Invite(Master, Member, Now, out _, out _);

        DateTime tooLate = Now + GuildService.InviteLifetime + TimeSpan.FromSeconds(1);
        Assert.Equal(GuildCommandResult.InviteExpired, service.RespondToInvite(Member, guildId, true, tooLate, out _));
        Assert.Null(service.GetGuildId(Member));
    }

    [Fact]
    public void SweepExpiredInvites_DropsOnlyTheExpiredOnes()
    {
        GuildService service = CreateWithGuild(out string guildId);
        service.Invite(Master, Member, Now, out _, out _);

        Assert.Empty(service.SweepExpiredInvites(Now));

        IReadOnlyList<string> expired = service.SweepExpiredInvites(Now + GuildService.InviteLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(new[] { Member }, expired);

        // 掃除したあとは応答できない。ギルド自体は残る（パーティとの違い）。
        Assert.Equal(GuildCommandResult.InviteExpired, service.RespondToInvite(Member, guildId, true, Now, out _));
        Assert.NotNull(service.GetSnapshot(guildId, ZoneOf, AllOnline));
    }

    [Fact]
    public void GetInviteCandidates_ExcludesSelfAndAffiliatedUsers()
    {
        GuildService service = CreateWithTwoMembers(out _);

        IReadOnlyList<string> candidates =
            service.GetInviteCandidates(Master, new[] { Master, Member, "user-3", "user-4" });

        Assert.Equal(new[] { "user-3", "user-4" }, candidates);
    }

    // -------------------------------------------------------------------------
    // 脱退・除名・解散（検証項目 8〜10・12）
    // -------------------------------------------------------------------------

    [Fact]
    public void Leave_KeepsTheGuildAliveWithOneRemainingMember()
    {
        // パーティは 1 人になると解散するが、ギルドは残る。ここが両者の分岐点。
        GuildService service = CreateWithTwoMembers(out string guildId);

        Assert.Equal(GuildCommandResult.Changed, service.Leave(Member, out _, out bool disbanded, out _));

        Assert.False(disbanded);
        Assert.Single(Snapshot(service, guildId).Members);
        Assert.Equal(guildId, service.GetGuildId(Master));
    }

    [Fact]
    public void Leave_TransfersMasterToTheOldestRemainingMember()
    {
        GuildService service = CreateWithTwoMembers(out string guildId);

        service.Leave(Master, out _, out bool disbanded, out _);

        Assert.False(disbanded);
        Assert.Equal(Member, Snapshot(service, guildId).MasterUserId);
        Assert.Null(service.GetGuildId(Master));
    }

    [Fact]
    public void Leave_DisbandsOnlyWhenTheLastMemberLeaves()
    {
        GuildService service = CreateWithGuild(out string guildId);

        Assert.Equal(GuildCommandResult.Changed, service.Leave(Master, out _, out bool disbanded, out IReadOnlyList<string> affected));

        Assert.True(disbanded);
        Assert.Equal(new[] { Master }, affected);
        Assert.Null(service.GetSnapshot(guildId, ZoneOf, AllOnline));
    }

    [Fact]
    public void Leave_RejectsUsersWithoutAGuild()
    {
        var service = new GuildService();

        Assert.Equal(GuildCommandResult.InvalidState, service.Leave(Master, out _, out _, out _));
    }

    [Fact]
    public void Kick_RemovesTheTargetAndRequiresMaster()
    {
        GuildService service = CreateWithTwoMembers(out string guildId);

        // 一般メンバーは除名できない（所属はしているのでマスター判定で弾かれる）。
        Assert.Equal(GuildCommandResult.NotMaster, service.Kick(Member, Master, out _, out _, out _));

        Assert.Equal(GuildCommandResult.Changed, service.Kick(Master, Member, out _, out bool disbanded, out _));
        Assert.False(disbanded);
        Assert.Null(service.GetGuildId(Member));
        Assert.Single(Snapshot(service, guildId).Members);
    }

    [Fact]
    public void Kick_RejectsSelfAndNonMembers()
    {
        GuildService service = CreateWithTwoMembers(out _);

        Assert.Equal(GuildCommandResult.InvalidTarget, service.Kick(Master, Master, out _, out _, out _));
        Assert.Equal(GuildCommandResult.InvalidTarget, service.Kick(Master, "stranger", out _, out _, out _));
    }

    // -------------------------------------------------------------------------
    // 切断（検証項目 11）
    // -------------------------------------------------------------------------

    [Fact]
    public void HandleDisconnect_KeepsMembershipAndDoesNotTransferMaster()
    {
        // パーティは切断でリーダーが移るが、ギルドは移らない。ここが両者の分岐点。
        GuildService service = CreateWithTwoMembers(out string guildId);

        Assert.True(service.HandleDisconnect(Master, out string reportedGuildId));

        Assert.Equal(guildId, reportedGuildId);
        Assert.Equal(guildId, service.GetGuildId(Master));

        GuildSnapshot snapshot = Snapshot(service, guildId);
        Assert.Equal(2, snapshot.Members.Count);
        Assert.Equal(Master, snapshot.MasterUserId);
    }

    [Fact]
    public void HandleDisconnect_ShowsTheMemberAsOfflineWithoutRemovingThem()
    {
        GuildService service = CreateWithTwoMembers(out string guildId);
        service.HandleDisconnect(Member, out _);

        GuildSnapshot? snapshot = service.GetSnapshot(
            guildId,
            ZoneOf,
            userId => !string.Equals(userId, Member, StringComparison.Ordinal));

        Assert.NotNull(snapshot);
        GuildMemberSnapshot offline = snapshot!.Members.Single(m => m.UserId == Member);
        Assert.False(offline.IsOnline);
    }

    [Fact]
    public void HandleDisconnect_DropsPendingInvitesForThatUser()
    {
        GuildService service = CreateWithGuild(out string guildId);
        service.Invite(Master, Member, Now, out _, out _);

        service.HandleDisconnect(Member, out _);

        Assert.Equal(GuildCommandResult.InviteExpired, service.RespondToInvite(Member, guildId, true, Now, out _));
    }

    [Fact]
    public void HandleDisconnect_ReportsNothingForUsersWithoutAGuild()
    {
        var service = new GuildService();

        Assert.False(service.HandleDisconnect("stranger", out string guildId));
        Assert.Empty(guildId);
    }

    // -------------------------------------------------------------------------
    // 定員（検証項目 5）
    // -------------------------------------------------------------------------

    [Fact]
    public void Invite_RejectsOnceTheGuildIsFull()
    {
        GuildService service = CreateWithGuild(out string guildId);

        // マスターを含めて定員まで埋める。
        for (int i = 1; i < GuildService.MaxMembers; i++)
        {
            string userId = $"filler-{i}";
            Assert.Equal(GuildCommandResult.Changed, service.Invite(Master, userId, Now, out _, out _));
            Assert.Equal(GuildCommandResult.Changed, service.RespondToInvite(userId, guildId, true, Now, out _));
        }

        Assert.Equal(GuildService.MaxMembers, Snapshot(service, guildId).Members.Count);
        Assert.Equal(GuildCommandResult.GuildFull, service.Invite(Master, "one-too-many", Now, out _, out _));
    }

    // -------------------------------------------------------------------------
    // Gateway 間のギルド再読込（#29-4c）
    // -------------------------------------------------------------------------

    [Fact]
    public void ImportGuild_ReplacesOnlyTheTargetGuildAndPreservesOtherGuilds()
    {
        var service = new GuildService();
        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", "a-master", "a-master", "a-old"), 1)));
        Assert.True(service.ImportGuild("guild-b", new GuildRefreshSnapshot(
            StoredGuild("guild-b", "b-master", "b-master", "b-member"), 1)));

        GuildRefreshSnapshot beforeB = service.ExportGuild("guild-b");
        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", "a-master", "a-master", "a-new"), 2)));

        GuildRefreshSnapshot afterB = service.ExportGuild("guild-b");
        Assert.Equal(beforeB.SourceRevision, afterB.SourceRevision);
        Assert.NotNull(afterB.Guild);
        Assert.Equal(beforeB.Guild!.Members, afterB.Guild!.Members);
        Assert.Equal("guild-b", service.GetGuildId("b-member"));
        Assert.Equal("guild-a", service.GetGuildId("a-new"));
        Assert.Null(service.GetGuildId("a-old"));
    }

    [Fact]
    public void ImportGuild_CleansOnlyItsOldIndexAndDoesNotRemoveAMemberMovedToAnotherGuild()
    {
        var service = new GuildService();
        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", "a-master", "a-master", "moved"), 1)));
        Assert.True(service.ImportGuild("guild-b", new GuildRefreshSnapshot(
            StoredGuild("guild-b", "b-master", "b-master", "moved"), 1)));

        // A の新しい DB 行には moved がいない。索引は既に B を指すので、A の後片付けで消してはならない。
        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", "a-master", "a-master"), 2)));

        Assert.Equal("guild-b", service.GetGuildId("moved"));
        Assert.Equal(new[] { "b-master", "moved" }, service.GetMemberUserIds("guild-b"));
    }

    [Fact]
    public void ImportGuild_DeleteLeavesATombstoneAndRejectsAnOlderSnapshot()
    {
        var service = new GuildService();
        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", "a-master", "a-master"), 4)));

        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(null, 5)));
        Assert.Null(service.GetGuildId("a-master"));
        Assert.Equal(0, service.GetRevision("guild-a"));
        Assert.Equal(5, service.ExportGuild("guild-a").SourceRevision);

        Assert.False(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", "a-master", "a-master"), 4)));
        Assert.Null(service.ExportGuild("guild-a").Guild);
    }

    [Fact]
    public void ImportGuild_RejectsStaleRefreshAndKeepsRuntimeRevisionMonotonic()
    {
        var service = new GuildService();
        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", "first-master", "first-master"), 1)));
        long firstRuntimeRevision = service.GetRevision("guild-a");

        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", "second-master", "second-master"), 2)));
        long secondRuntimeRevision = service.GetRevision("guild-a");
        Assert.True(secondRuntimeRevision > firstRuntimeRevision);

        Assert.False(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", "stale-master", "stale-master"), 1)));
        Assert.Equal("second-master", Snapshot(service, "guild-a").MasterUserId);

        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(null, 3)));
        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", "third-master", "third-master"), 4)));
        Assert.True(service.GetRevision("guild-a") > secondRuntimeRevision);
    }

    [Fact]
    public void ImportGuild_DoesNotChangePendingInvites()
    {
        var service = new GuildService();
        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", Master, Master), 1)));
        Assert.Equal(GuildCommandResult.Changed, service.Invite(Master, Member, Now, out _, out _));

        Assert.True(service.ImportGuild("guild-a", new GuildRefreshSnapshot(
            StoredGuild("guild-a", Master, Master), 2)));

        Assert.Equal(GuildCommandResult.Changed,
            service.RespondToInvite(Member, "guild-a", accept: false, Now, out string inviter));
        Assert.Equal(Master, inviter);
    }
}
