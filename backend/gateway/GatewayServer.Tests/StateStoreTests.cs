using System;
using System.Collections.Generic;
using Xunit;

namespace GatewayServer.Tests;

public class StateStoreTests
{
    [Fact]
    public void InMemoryPartyStore_UnitOperationsMaintainMembershipIndex()
    {
        IPartyStore store = new InMemoryPartyStore();

        PartyWriteResult created = store.TryCreateParty("party-1", "user-1");
        Assert.True(created.Committed);

        Assert.True(store.TryGetParty("party-1", out var afterCreate));
        PartyWriteResult joined = store.TryAddMember("party-1", afterCreate!.Revision, "user-2", 4);
        Assert.True(joined.Committed);

        Assert.True(store.TryGetParty("party-1", out var retrieved));
        Assert.NotNull(retrieved);
        Assert.Equal("user-1", retrieved.LeaderUserId);
        Assert.Equal(2, retrieved.Members.Count);

        // 所属索引は単位操作の中で張られる（呼び出し側に 2 回書かせない）。
        Assert.True(store.TryGetPartyIdByUser("user-1", out var partyId1));
        Assert.Equal("party-1", partyId1);
        Assert.True(store.TryGetPartyIdByUser("user-2", out _));

        PartyWriteResult disbanded = store.TryDisband("party-1", retrieved.Revision);
        Assert.True(disbanded.Committed);
        Assert.False(store.TryGetParty("party-1", out _));
        Assert.False(store.TryGetPartyIdByUser("user-1", out _));
        Assert.False(store.TryGetPartyIdByUser("user-2", out _));
    }

    [Fact]
    public void InMemoryPartyStore_RevisionRisesOnEveryCommit()
    {
        // 版を上げ忘れると CAS が素通りする（＝拒否されるべき後書きが通る）。
        IPartyStore store = new InMemoryPartyStore();
        Assert.True(store.TryCreateParty("party-1", "user-1").Committed);

        Assert.True(store.TryGetParty("party-1", out var v1));
        Assert.True(store.TryAddMember("party-1", v1!.Revision, "user-2", 4).Committed);

        Assert.True(store.TryGetParty("party-1", out var v2));
        Assert.True(v2!.Revision > v1.Revision);

        // 古い版での書き込みは拒否される。
        PartyWriteResult stale = store.TryAddMember("party-1", v1.Revision, "user-3", 4);
        Assert.Equal(StoreWriteOutcome.Stale, stale.Outcome);
        Assert.True(stale.ShouldReloadAndRetry);
        Assert.Equal(2, v2.Members.Count);
    }

    [Fact]
    public void InMemoryPartyStore_ManagesInvites()
    {
        IPartyStore store = new InMemoryPartyStore();
        Assert.True(store.TryCreateParty("party-1", "user-1").Committed);
        Assert.True(store.TryGetParty("party-1", out PartyData? party));
        var invite = new PartyInviteData("party-1", "user-1", DateTime.UtcNow.AddMinutes(1));

        Assert.True(store.TrySaveInvite("user-2", invite, party!.Revision, DateTime.UtcNow, out _));
        Assert.True(store.TryGetInvite("user-2", out var retrieved));
        Assert.Equal("party-1", retrieved.PartyId);
        Assert.Equal("user-1", retrieved.FromUserId);

        Assert.True(store.RemoveInvite("user-2"));
        Assert.False(store.TryGetInvite("user-2", out _));
    }

    [Fact]
    public void InMemoryPartyStore_InviteConsumeDoesNotDeleteANewerInviteAndOnlyOneCallerWins()
    {
        IPartyStore store = new InMemoryPartyStore();
        DateTime now = DateTime.UtcNow;
        Assert.True(store.TryCreateParty("party-old", "leader-a").Committed);
        Assert.True(store.TryCreateParty("party-new", "leader-b").Committed);
        Assert.True(store.TryGetParty("party-old", out PartyData? oldParty));
        Assert.True(store.TryGetParty("party-new", out PartyData? newParty));
        Assert.True(store.TrySaveInvite("user-2", new PartyInviteData("party-old", "leader-a", now.AddMinutes(1)), oldParty!.Revision, now, out _));
        Assert.True(store.TryGetInvite("user-2", out PartyInviteData oldInvite));

        // A が画面を開いた後に B が再招待した場合、A の古い応答は新しいレコードを消せない。
        Assert.True(store.TrySaveInvite("user-2", new PartyInviteData("party-new", "leader-b", now.AddMinutes(1)), newParty!.Revision, now, out _));
        Assert.False(store.TryConsumeInvite("user-2", oldInvite.PartyId, oldInvite.Revision, now, out _));
        Assert.True(store.TryGetInvite("user-2", out PartyInviteData freshInvite));
        Assert.Equal("party-new", freshInvite.PartyId);

        Assert.True(store.TryConsumeInvite("user-2", freshInvite.PartyId, freshInvite.Revision, now, out _));
        Assert.False(store.TryConsumeInvite("user-2", freshInvite.PartyId, freshInvite.Revision, now, out _));
    }

    [Fact]
    public void InMemoryPartyStore_InviteSaveChecksLeaderRevisionMembershipAndTargetAtomically()
    {
        IPartyStore store = new InMemoryPartyStore();
        DateTime now = DateTime.UtcNow;
        Assert.True(store.TryCreateParty("party-a", "leader-a").Committed);
        Assert.True(store.TryCreateParty("party-b", "leader-b").Committed);
        Assert.True(store.TryGetParty("party-a", out PartyData? partyA));
        Assert.True(store.TryGetParty("party-b", out PartyData? partyB));

        Assert.False(store.TrySaveInvite("target", new PartyInviteData("party-a", "leader-a", now), partyA!.Revision, now, out _));
        Assert.False(store.TrySaveInvite("target", new PartyInviteData("party-a", "leader-a", now.AddMinutes(1)), partyA.Revision + 1, now, out _));
        Assert.False(store.TrySaveInvite("target", new PartyInviteData("party-a", "not-leader", now.AddMinutes(1)), partyA.Revision, now, out _));
        Assert.True(store.TrySaveInvite("target", new PartyInviteData("party-a", "leader-a", now.AddMinutes(1)), partyA.Revision, now, out _));

        // 同じ宛先への新招待だけが前の値を置換する。古い party / revision の消費は新値に触れない。
        Assert.True(store.TrySaveInvite("target", new PartyInviteData("party-b", "leader-b", now.AddMinutes(1)), partyB!.Revision, now, out PartyInviteData? replaced));
        Assert.Equal("party-a", replaced!.Value.PartyId);
        Assert.True(store.TryGetInvite("target", out PartyInviteData fresh));
        Assert.Equal("party-b", fresh.PartyId);
        Assert.False(store.TryConsumeInvite("target", "party-a", replaced.Value.Revision, now, out _));
    }

    [Fact]
    public void InMemoryPartyStore_AbandonedDisbandIsRevisionAndLiveInviteGuarded()
    {
        IPartyStore store = new InMemoryPartyStore();
        DateTime now = DateTime.UtcNow;
        Assert.True(store.TryCreateParty("party", "leader").Committed);
        Assert.True(store.TryGetParty("party", out PartyData? beforeInvite));
        Assert.True(store.TrySaveInvite("target", new PartyInviteData("party", "leader", now.AddMinutes(1)), beforeInvite!.Revision, now, out _));

        // 一人 party でも、未期限招待を見落として解散してはいけない。
        Assert.False(store.TryDisbandAbandonedParty("party", beforeInvite.Revision, now));
        Assert.True(store.TryGetInvite("target", out PartyInviteData invite));
        Assert.True(store.TryConsumeInvite("target", "party", invite.Revision, now, out _));
        Assert.True(store.TryDisbandAbandonedParty("party", beforeInvite.Revision, now));

        Assert.True(store.TryCreateParty("race", "leader-2").Committed);
        Assert.True(store.TryGetParty("race", out PartyData? stale));
        Assert.True(store.TryAddMember("race", stale!.Revision, "member", PartyService.MaxMembers).Committed);
        // 解散判定と加入が交差しても、古い版では加入済み party を消せない。
        Assert.False(store.TryDisbandAbandonedParty("race", stale.Revision, now));
        Assert.True(store.TryGetParty("race", out PartyData? current));
        Assert.Equal(2, current!.Members.Count);
    }

    [Fact]
    public void InMemoryGuildStore_UnitOperationsMaintainMembershipIndex()
    {
        IGuildStore store = new InMemoryGuildStore();

        Assert.True(store.TryCreateGuild("guild-1", "Knights", "master-1").Committed);

        Assert.True(store.TryGetGuild("guild-1", out var retrieved));
        Assert.Equal("Knights", retrieved!.Name);

        Assert.True(store.TryGetGuildIdByUser("master-1", out string? byUser));
        Assert.Equal("guild-1", byUser);

        Assert.Single(store.GetAllGuilds());

        // 最後の 1 人が抜けたときだけ畳む（パーティとの違い）。
        GuildWriteResult removed = store.TryRemoveMember("guild-1", retrieved.Revision, "master-1");
        Assert.True(removed.Committed);
        Assert.True(removed.Disbanded);
        Assert.False(store.TryGetGuild("guild-1", out _));
        Assert.False(store.TryGetGuildIdByUser("master-1", out _));
        Assert.Empty(store.GetAllGuilds());
    }

    [Fact]
    public void InMemoryGuildStore_RejectsWriteFromAnOlderRevision()
    {
        IGuildStore store = new InMemoryGuildStore();
        Assert.True(store.TryCreateGuild("guild-1", "Knights", "master-1").Committed);

        Assert.True(store.TryGetGuild("guild-1", out var v1));
        Assert.True(store.TryAddMember("guild-1", v1!.Revision, "member-1", 50).Committed);

        GuildWriteResult stale = store.TryAddMember("guild-1", v1.Revision, "member-2", 50);
        Assert.Equal(StoreWriteOutcome.Stale, stale.Outcome);

        Assert.True(store.TryGetGuild("guild-1", out var current));
        Assert.Equal(2, current!.Members.Count);
        Assert.False(store.TryGetGuildIdByUser("member-2", out _));
    }

    [Fact]
    public void InMemoryGuildStore_ReplaceAllDropsEverythingElse()
    {
        IGuildStore store = new InMemoryGuildStore();
        Assert.True(store.TryCreateGuild("guild-1", "Knights", "master-1").Committed);
        store.SaveInvite("recruit-1", new GuildInviteData("guild-1", "master-1", DateTime.UtcNow.AddMinutes(1)));

        // 読み込みは 1 操作。Clear と個別保存に分けると「1 件も無い」一瞬が他 Gateway に見える。
        store.ReplaceAll(new List<GuildData>
        {
            new()
            {
                GuildId = "guild-9",
                Name = "Restored",
                MasterUserId = "master-9",
                Members = new List<string> { "master-9" },
            },
        });

        Assert.Single(store.GetAllGuilds());
        Assert.Empty(store.GetAllInvites());
        Assert.False(store.TryGetGuildIdByUser("master-1", out _));
        Assert.True(store.TryGetGuildIdByUser("master-9", out string? restored));
        Assert.Equal("guild-9", restored);
    }

    [Fact]
    public void InMemorySessionDirectory_AllSessionsIsASnapshot()
    {
        // 掃除処理は反復しながら Unregister する。複製でないとここで例外になる。
        ISessionDirectory directory = new InMemorySessionDirectory();
        // ClientPeer は LiteNetLib の接続オブジェクトで、公開コンストラクタが無いため作れない。
        // 索引そのものは触らないので null で通す。
        directory.Register(new GatewaySession { SessionId = "s-1", UserId = "u-1", ClientPeer = null! });
        directory.Register(new GatewaySession { SessionId = "s-2", UserId = "u-2", ClientPeer = null! });

        foreach (GatewaySession session in directory.AllSessions)
            directory.Unregister(session.SessionId);

        Assert.Empty(directory.AllSessions);
        Assert.False(directory.TryGetSession("s-1", out _));
    }

    [Fact]
    public void InMemoryGuildStore_ManagesInvites()
    {
        IGuildStore store = new InMemoryGuildStore();
        var invite = new GuildInviteData("guild-1", "master-1", DateTime.UtcNow.AddMinutes(1));

        store.SaveInvite("recruit-1", invite);
        Assert.True(store.TryGetInvite("recruit-1", out var retrieved));
        Assert.Equal("guild-1", retrieved.GuildId);

        Assert.True(store.RemoveInvite("recruit-1"));
        Assert.False(store.TryGetInvite("recruit-1", out _));
    }
}
