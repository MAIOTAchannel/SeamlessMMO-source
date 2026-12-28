namespace GatewayServer.Tests;

public sealed class GuildRealtimeCoordinationTests
{
    [Fact]
    public void RefreshDeferral_HoldsSameGuildDuringSaveWithoutBlockingAnotherGuild()
    {
        var deferral = new GuildRefreshDeferral();

        Assert.False(deferral.TryStart("guild-a", 5, guildSaveInFlight: true, out _));
        Assert.True(deferral.TryStart("guild-b", 3, guildSaveInFlight: false, out long guildBRevision));
        Assert.Equal(3, guildBRevision);
        Assert.True(deferral.TryStart("guild-a", 6, guildSaveInFlight: false, out long guildARevision));
        Assert.Equal(6, guildARevision);

        Assert.False(deferral.TryStart("guild-a", 8, guildSaveInFlight: false, out _));
        Assert.True(deferral.Finish("guild-a", acceptedRevision: 6, out long nextRevision));
        Assert.Equal(8, nextRevision);
        Assert.False(deferral.Finish("guild-a", acceptedRevision: 8, out _));
    }

    [Fact]
    public void RefreshResultThatRacesWithSaveReturnsToPendingWithoutConsumingRetry()
    {
        var deferral = new GuildRefreshDeferral();
        Assert.True(deferral.TryStart("guild-a", 7, guildSaveInFlight: false, out _));

        // worker result が戻る前に同guild saveが始まった場合のmain-loop処理。
        deferral.DeferActive("guild-a", 7);
        Assert.False(deferral.TryStart("guild-a", 8, guildSaveInFlight: true, out _));
        Assert.True(deferral.TryStartPending("guild-a", out long revisionAfterSave));
        Assert.Equal(8, revisionAfterSave);
        Assert.False(deferral.Finish("guild-a", acceptedRevision: 8, out _));
    }

    [Fact]
    public void RemoteGuildChatAudience_UsesMembershipAfterRefreshForSenderAndRecipients()
    {
        var guilds = new GuildService();
        Assert.True(guilds.ImportGuild("guild-a", Refresh("guild-a", 1, "master", "sender", "recipient")));
        var chat = new GuildRealtimeEnvelope(
            "message", "gateway-a", GuildRealtimeKind.GuildChat, "guild-a", 1, "sender", Text: "hello");

        Assert.Equal(
            new[] { "recipient" },
            GuildChatAudience.Resolve(chat, guilds, new[] { "recipient", "outsider" }));

        Assert.True(guilds.ImportGuild("guild-a", Refresh("guild-a", 2, "master", "sender")));
        Assert.Empty(GuildChatAudience.Resolve(chat, guilds, new[] { "recipient", "outsider" }));
        Assert.True(guilds.ImportGuild("guild-a", Refresh("guild-a", 3, "master")));
        Assert.Empty(GuildChatAudience.Resolve(chat, guilds, new[] { "master" }));
    }

    [Fact]
    public void SharedInviteCanBeReconciledWithoutPubSubAndConsumedOnlyOnce()
    {
        DateTime now = new(2026, 9, 9, 0, 0, 0, DateTimeKind.Utc);
        var guildStore = new InMemoryGuildStore();
        var inviteStore = new InMemoryGuildInviteStore();
        var issuer = new GuildService(guildStore, invites: inviteStore);
        var receiver = new GuildService(guildStore, invites: inviteStore);
        Assert.Equal(GuildCommandResult.Changed, issuer.Create("master", "guild", out string guildId));
        Assert.Equal(GuildCommandResult.Changed,
            issuer.Invite("master", "target", now, out _, out _, out long revision));

        // pub/sub を一切 drain しなくても、定期 reconciliation と同じ store 再読込で見つかる。
        Assert.True(receiver.TryGetInvite("target", now, out GuildInviteRecord reloaded));
        Assert.Equal(revision, reloaded.Revision);
        Assert.Equal(GuildCommandResult.Changed,
            receiver.RespondToInvite("target", guildId, accept: true, now, out _));
        Assert.Equal(GuildCommandResult.InviteExpired,
            issuer.RespondToInvite("target", guildId, accept: true, now, out _));
        Assert.Equal(guildId, issuer.GetGuildId("target"));
    }

    [Fact]
    public void InviteDeliveryWaitsForGuildRefreshThenRevalidatesExactSharedRevision()
    {
        DateTime now = new(2026, 9, 9, 0, 0, 0, DateTimeKind.Utc);
        var invites = new InMemoryGuildInviteStore();
        var receiverGuilds = new GuildService();
        Assert.True(invites.TryIssue(
            "target", "guild-a", "remote-master", now.AddMinutes(1), now,
            out GuildInviteRecord issued, out _));

        Assert.Equal(
            GuildInviteDeliveryDecision.NeedsGuildRefresh,
            GuildInviteDeliveryValidator.Evaluate(
                invites, receiverGuilds, "target", "guild-a", "remote-master", issued.Revision, now, out _));

        Assert.True(receiverGuilds.ImportGuild(
            "guild-a", Refresh("guild-a", 3, "remote-master")));
        Assert.Equal(
            GuildInviteDeliveryDecision.Ready,
            GuildInviteDeliveryValidator.Evaluate(
                invites, receiverGuilds, "target", "guild-a", "remote-master", issued.Revision, now, out _));

        Assert.True(invites.TryIssue(
            "target", "guild-a", "remote-master", now.AddMinutes(1), now,
            out GuildInviteRecord replacement, out _));
        Assert.True(replacement.Revision > issued.Revision);
        Assert.Equal(
            GuildInviteDeliveryDecision.Reject,
            GuildInviteDeliveryValidator.Evaluate(
                invites, receiverGuilds, "target", "guild-a", "remote-master", issued.Revision, now, out _));
    }

    private static GuildRefreshSnapshot Refresh(
        string guildId, long sourceRevision, string master, params string[] additionalMembers)
        => new(
            new GuildData
            {
                GuildId = guildId,
                Name = guildId,
                MasterUserId = master,
                Members = new[] { master }.Concat(additionalMembers).ToArray(),
            },
            sourceRevision);
}
