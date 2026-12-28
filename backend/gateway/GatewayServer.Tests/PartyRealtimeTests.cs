using GatewayServer;

namespace GatewayServer.Tests;

public sealed class PartyRealtimeTests
{
    [Fact]
    public void Router_DrainsOnOwnerThread_AndRejectsEchoDuplicateOutOfOrderAndInvalid()
    {
        var hub = new DeterministicPartyRealtimeBusHub();
        IPartyRealtimeBus senderBus = hub.Connect();
        var sender = new PartyRealtimeRouter("gateway-a", senderBus);
        var receiver = new PartyRealtimeRouter("gateway-b", hub.Connect());
        var received = new List<PartyRealtimeEnvelope>();

        PartyRealtimeEnvelope revision2 = Valid("m2", revision: 2);
        PartyRealtimeEnvelope revision1 = Valid("m1", revision: 1);
        senderBus.Publish(revision2);
        senderBus.Publish(revision2); // duplicate message id
        senderBus.Publish(revision1); // older party revision
        senderBus.Publish(revision2 with { MessageId = "bad", Text = " line break\n" });

        Assert.Equal(4, receiver.Drain(16, received.Add));
        Assert.Single(received);
        Assert.Equal(2, received[0].Revision);
        Assert.Equal(4, sender.Drain(16, _ => throw new InvalidOperationException("self echo")));
    }

    [Fact]
    public void Validator_RequiresCanonicalTypedPayload()
    {
        PartyRealtimeEnvelope valid = Valid("m", revision: 1);
        Assert.True(PartyRealtimeEnvelopeValidator.IsValid(valid));
        Assert.False(PartyRealtimeEnvelopeValidator.IsValid(valid with { SourceGatewayId = " gateway-a " }));
        Assert.False(PartyRealtimeEnvelopeValidator.IsValid(valid with { AffectedUserIds = [""] }));
        Assert.False(PartyRealtimeEnvelopeValidator.IsValid(valid with { Text = new string('x', ChatService.MaxTextLength + 1) }));
        Assert.False(PartyRealtimeEnvelopeValidator.IsValid(valid with { Kind = (PartyRealtimeKind)999 }));
    }

    [Fact]
    public void PartyChat_DisplayNameSurvivesTheRealtimePacketBoundary()
    {
        var hub = new DeterministicPartyRealtimeBusHub();
        var sender = new PartyRealtimeRouter("gateway-a", hub.Connect());
        var receiver = new PartyRealtimeRouter("gateway-b", hub.Connect());
        var received = new List<PartyRealtimeEnvelope>();

        sender.Publish(PartyRealtimeKind.PartyChat, "party-1", userId: "alice", text: "hello", senderDisplayName: "Alice");
        receiver.Drain(8, received.Add);

        Assert.Equal("Alice", Assert.Single(received).SenderDisplayName);
    }

    [Fact]
    public void Say_UsesStableManagerId_NotProcessLocalIntegerOrName()
    {
        var value = new RealtimeChatEnvelope("m", "gateway-a", ChatChannel.Say, "alice", 7, "same-name", "hello", "manager-a");
        Assert.True(RealtimeChatRouter.ShouldDeliverToZone(value, 7, "manager-a"));
        Assert.False(RealtimeChatRouter.ShouldDeliverToZone(value, 7, "manager-b"));
        Assert.False(RealtimeChatRouter.ShouldDeliverToZone(value with { ZoneManagerId = "" }, 7, ""));
    }

    [Fact]
    public void ReconcileTracker_RecoversMissedNotification_AndSuppressesAlreadyDeliveredState()
    {
        var tracker = new PartyReconcileTracker();

        Assert.True(tracker.NeedsPartyDelivery("session-a", "state-v1"));
        tracker.MarkPartyDelivered("session-a", "state-v1");
        Assert.False(tracker.NeedsPartyDelivery("session-a", "state-v1"));

        // pub/sub 通知を受け取らなくても、次の正本 fingerprint が変われば再配送する。
        Assert.True(tracker.NeedsPartyDelivery("session-a", "state-v2"));
        tracker.MarkPartyDelivered("session-a", "state-v2");
        Assert.False(tracker.NeedsPartyDelivery("session-a", "state-v2"));

        Assert.True(tracker.NeedsInviteDelivery("session-a", 7));
        tracker.MarkInviteDelivered("session-a", 7);
        Assert.False(tracker.NeedsInviteDelivery("session-a", 7));
        Assert.True(tracker.NeedsInviteDelivery("session-a", 8));
    }

    [Fact]
    public void ReconcileTracker_MarksNeitherPartyNorInviteUntilWholeDeliverySucceeds()
    {
        var tracker = new PartyReconcileTracker();
        const string sessionId = "session-a";
        const string fingerprint = "state-v1";
        const long inviteRevision = 9;

        bool partyDelivered = DeliveryBatchBoundary.TryDeliver(
            ["state", "member-1", "member-2"], packet => packet != "member-1");
        if (partyDelivered) tracker.MarkPartyDelivered(sessionId, fingerprint);
        bool inviteDelivered = DeliveryBatchBoundary.TryDeliver(["invite"], _ => false);
        if (inviteDelivered) tracker.MarkInviteDelivered(sessionId, inviteRevision);

        Assert.True(tracker.NeedsPartyDelivery(sessionId, fingerprint));
        Assert.True(tracker.NeedsInviteDelivery(sessionId, inviteRevision));

        partyDelivered = DeliveryBatchBoundary.TryDeliver(["state", "member-1", "member-2"], _ => true);
        if (partyDelivered) tracker.MarkPartyDelivered(sessionId, fingerprint);
        inviteDelivered = DeliveryBatchBoundary.TryDeliver(["invite"], _ => true);
        if (inviteDelivered) tracker.MarkInviteDelivered(sessionId, inviteRevision);

        Assert.False(tracker.NeedsPartyDelivery(sessionId, fingerprint));
        Assert.False(tracker.NeedsInviteDelivery(sessionId, inviteRevision));
    }

    [Fact]
    public void PartyFingerprint_IncludesClassVitalsZoneAndPresenceExpiryResult()
    {
        var party = new PartyData
        {
            PartyId = "party-1",
            LeaderUserId = "leader",
            Members = ["leader", "member"],
            Revision = 4,
        };
        var online = new PartySnapshot("party-1", "leader",
        [
            new PartyMemberSnapshot(0, "leader", "town", true, true, 100, 100, 50, 50, CharacterClass.Adventurer),
            new PartyMemberSnapshot(1, "member", "field", false, true, 70, 100, 20, 50, CharacterClass.Mage),
        ]);
        string baseline = PartyStateFingerprint.Create(party, online, ["manager-a", "manager-b"]);

        PartySnapshot classChanged = online with
        {
            Members = online.Members.Select(x => x.UserId == "member" ? x with { Class = CharacterClass.Warrior } : x).ToArray(),
        };
        PartySnapshot vitalsChanged = online with
        {
            Members = online.Members.Select(x => x.UserId == "member" ? x with { CurrentHealth = 69 } : x).ToArray(),
        };
        PartySnapshot expiredPresence = online with
        {
            Members = online.Members.Select(x => x.UserId == "member"
                ? x with { IsOnline = false, ZoneName = "", CurrentHealth = 0, MaxHealth = 0, CurrentMana = 0, MaxMana = 0, Class = CharacterClass.Adventurer }
                : x).ToArray(),
        };

        Assert.NotEqual(baseline, PartyStateFingerprint.Create(party, classChanged, ["manager-a", "manager-b"]));
        Assert.NotEqual(baseline, PartyStateFingerprint.Create(party, vitalsChanged, ["manager-a", "manager-b"]));
        Assert.NotEqual(baseline, PartyStateFingerprint.Create(party, online, ["manager-a", "manager-c"]));
        Assert.NotEqual(baseline, PartyStateFingerprint.Create(party, expiredPresence, ["manager-a", ""]));
    }

    [Fact]
    public void RemoteStateDelivery_MarksExactFingerprint_WhileMissedChangeStillReconciles()
    {
        var hub = new DeterministicPartyRealtimeBusHub();
        var sender = new PartyRealtimeRouter("gateway-a", hub.Connect());
        var receiver = new PartyRealtimeRouter("gateway-b", hub.Connect());
        var parties = new PartyService();
        DateTime now = DateTime.UtcNow;
        Assert.Equal(PartyCommandResult.Changed, parties.Invite("leader", "member", now, out string partyId, out _));
        Assert.Equal(PartyCommandResult.Changed, parties.RespondToInvite("member", partyId, true, now, out _, out _));
        Assert.True(parties.TryGetParty(partyId, out PartyData? party));
        var tracker = new PartyReconcileTracker();
        string[] localUsers = ["leader"];

        sender.Publish(PartyRealtimeKind.PartyChanged, partyId, revision: party!.Revision, affected: ["leader", "member"]);
        PartyRealtimeDispatcher.Drain(
            receiver,
            8,
            parties,
            now,
            localUsers,
            static userId => userId,
            id => new PartyRealtimeState(
                parties.GetSnapshot(id, _ => "field", _ => true,
                    _ => (new VitalsSnapshot(100, 100, 50, 50), CharacterClass.Mage))!,
                "delivered-v1"),
            _ => "field",
            static (_, _) => { },
            (userId, state) => tracker.MarkPartyDelivered("session-" + userId, state.Fingerprint),
            static (_, _) => { });

        Assert.False(tracker.NeedsPartyDelivery("session-leader", "delivered-v1"));
        Assert.True(tracker.NeedsPartyDelivery("session-leader", "missed-v2"));
    }

    private static PartyRealtimeEnvelope Valid(string id, long revision)
        => new(id, "gateway-a", PartyRealtimeKind.PartyChat, "party-1", "alice", "", revision, "hello", ["alice", "bob"]);
}
