using Auth.V1;
using Grpc.Net.Client;

namespace Seamless.E2ETests;

/// <summary>Phase 6 の cross-shard realtime 経路を実プロセスと実 client で確認します。</summary>
[Collection(MultiGatewayE2ECollection.Name)]
public sealed class Phase6RealtimeE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(30));
    private const string Password = "correct-horse-battery";

    [Fact]
    public async Task ClientsOnTwoGateways_ReceiveScopedRealtimeStateAndTargetedPackets()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();
        using FakeZoneServer sharedZone = FakeZoneServer.Start(
            cluster, zoneManagerIndex: 0, zoneName: "Zone_Phase6_Shared", zoneIntId: 41);
        using FakeZoneServer otherZone = FakeZoneServer.Start(
            cluster, zoneManagerIndex: 1, zoneName: "Zone_Phase6_Other", zoneIntId: 42);

        (string firstUserId, string firstToken) = await RegisterAndLoginAsync(cluster, "phase6-first");
        (string secondUserId, string secondToken) = await RegisterAndLoginAsync(cluster, "phase6-second");
        (string outsideUserId, string outsideToken) = await RegisterAndLoginAsync(cluster, "phase6-outside");
        using TestGameClient first = TestGameClient.Create();
        using TestGameClient second = TestGameClient.Create();
        using TestGameClient outside = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, first.StartSession(
            "127.0.0.1", cluster.GatewayUdpPorts[0], cluster.ConnectionKey,
            firstUserId, firstToken, sharedZone.ZoneName, Timeout));
        Assert.Equal(SessionOutcome.Accepted, second.StartSession(
            "127.0.0.1", cluster.GatewayUdpPorts[1], cluster.ConnectionKey,
            secondUserId, secondToken, sharedZone.ZoneName, Timeout));
        Assert.Equal(SessionOutcome.Accepted, outside.StartSession(
            "127.0.0.1", cluster.GatewayUdpPorts[1], cluster.ConnectionKey,
            outsideUserId, outsideToken, otherZone.ZoneName, Timeout));

        Assert.True(sharedZone.WaitForJoin(first.SessionId, Timeout), cluster.DumpAll());
        Assert.True(sharedZone.WaitForJoin(second.SessionId, Timeout), cluster.DumpAll());
        Assert.True(otherZone.WaitForJoin(outside.SessionId, Timeout), cluster.DumpAll());
        Assert.True(sharedZone.UsesDifferentGatewayPeers(first.SessionId, second.SessionId), cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() =>
            first.HasAuthenticatedZoneBindingFor(sharedZone.ZoneIntId, sharedZone.BootLifecycleId) &&
            second.HasAuthenticatedZoneBindingFor(sharedZone.ZoneIntId, sharedZone.BootLifecycleId), Timeout),
            cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(
            () => first.Level == 1 && second.Level == 1 && outside.Level == 1, Timeout), cluster.DumpAll());

        VerifyGlobalOrderingAndSayScope(first, second, outside, firstUserId, cluster);
        VerifyTargetedReliableForwarding(first, second, outside, sharedZone, cluster);
        VerifyPartyLifecycle(first, second, outside, firstUserId, secondUserId, cluster);
        VerifyGuildLifecycle(first, second, firstUserId, secondUserId, cluster);
    }

    private static void VerifyGlobalOrderingAndSayScope(
        TestGameClient first,
        TestGameClient second,
        TestGameClient outside,
        string firstUserId,
        MultiGatewayTestCluster cluster)
    {
        string firstGlobal = "phase6-global-1-" + Guid.NewGuid().ToString("N");
        string secondGlobal = "phase6-global-2-" + Guid.NewGuid().ToString("N");
        first.Send(new ChatSendRequestPacket { Channel = 2, Text = firstGlobal });
        first.Send(new ChatSendRequestPacket { Channel = 2, Text = secondGlobal });

        Assert.True(TestGameClient.WaitFor(
            () => CountMatching(second.ChatNotices, firstGlobal, secondGlobal) == 2 &&
                  CountMatching(outside.ChatNotices, firstGlobal, secondGlobal) == 2,
            Timeout), cluster.DumpAll());
        Assert.True(WaitForStableCount(
            () => CountMatching(second.ChatNotices, firstGlobal, secondGlobal), 2, Timeout), cluster.DumpAll());
        Assert.True(WaitForStableCount(
            () => CountMatching(outside.ChatNotices, firstGlobal, secondGlobal), 2, Timeout), cluster.DumpAll());
        Assert.Equal(
            new[] { firstGlobal, secondGlobal },
            second.ChatNotices
                .Where(notice => notice.SenderUserId == firstUserId &&
                                 (notice.Text == firstGlobal || notice.Text == secondGlobal))
                .Select(notice => notice.Text)
                .ToArray());
        Assert.Equal(
            new[] { firstGlobal, secondGlobal },
            outside.ChatNotices
                .Where(notice => notice.SenderUserId == firstUserId &&
                                 (notice.Text == firstGlobal || notice.Text == secondGlobal))
                .Select(notice => notice.Text)
                .ToArray());

        string say = "phase6-say-" + Guid.NewGuid().ToString("N");
        first.Send(new ChatSendRequestPacket { Channel = 0, Text = say });
        Assert.True(TestGameClient.WaitFor(
            () => second.ChatNotices.Any(notice =>
                notice.Channel == 0 && notice.SenderUserId == firstUserId && notice.Text == say),
            Timeout), cluster.DumpAll());

        // Sayと同じ送信元・同じrealtime streamへ続けたGlobalをbarrierにし、
        // 固定sleepなしで、先行するSayが別ゾーンへ配送されなかったことを確認する。
        string barrier = "phase6-say-barrier-" + Guid.NewGuid().ToString("N");
        first.Send(new ChatSendRequestPacket { Channel = 2, Text = barrier });
        Assert.True(TestGameClient.WaitFor(
            () => outside.ChatNotices.Any(notice =>
                notice.Channel == 2 && notice.SenderUserId == firstUserId && notice.Text == barrier),
            Timeout), cluster.DumpAll());
        Assert.True(WaitForStableCount(
            () => outside.ChatNotices.Count(notice => notice.Text == say), 0, Timeout), cluster.DumpAll());
        Assert.DoesNotContain(outside.ChatNotices, notice => notice.Text == say);
    }

    private static void VerifyTargetedReliableForwarding(
        TestGameClient first,
        TestGameClient second,
        TestGameClient outside,
        FakeZoneServer zone,
        MultiGatewayTestCluster cluster)
    {
        byte[][] payloads =
        [
            [0x61, 0x01],
            [0x61, 0x02],
            [0x61, 0x03],
        ];
        int transferSequence = zone.TransferSequenceFor(second.SessionId);
        byte[] bindingProbe = [0x60, 0x01];
        // client が binding ACK を送っただけでは target Gateway の受理完了を保証しない。
        // cross-Gateway targeted frame の実受信を確認してから、順序・scope を検証する本 payload を送る。
        DateTime bindingProbeDeadline = DateTime.UtcNow + Timeout;
        bool bindingProbeReceived = false;
        while (!bindingProbeReceived && DateTime.UtcNow < bindingProbeDeadline)
        {
            zone.SendTargetedPayloadVia(first.SessionId, second.SessionId, transferSequence, bindingProbe);
            bindingProbeReceived = TestGameClient.WaitFor(
                () => second.GameplayPayloads.Any(payload => payload.SequenceEqual(bindingProbe)),
                TimeSpan.FromMilliseconds(100));
        }
        Assert.True(bindingProbeReceived, cluster.DumpAll());

        foreach (byte[] payload in payloads)
        {
            zone.SendTargetedPayloadVia(
                first.SessionId, second.SessionId, transferSequence, payload);
        }

        Assert.True(TestGameClient.WaitFor(
            () => second.GameplayPayloads.Count(payload => payloads.Any(expected => expected.SequenceEqual(payload))) == payloads.Length,
            Timeout), cluster.DumpAll());
        Assert.True(WaitForStableCount(
            () => second.GameplayPayloads.Count(payload => payloads.Any(expected => expected.SequenceEqual(payload))), payloads.Length, Timeout), cluster.DumpAll());
        byte[][] received = second.GameplayPayloads
            .Where(payload => payloads.Any(expected => expected.SequenceEqual(payload)))
            .ToArray();
        Assert.Equal(payloads.Length, received.Length);
        Assert.All(second.GameplayPayloads, payload => Assert.True(
            payload.SequenceEqual(bindingProbe) || payloads.Any(expected => expected.SequenceEqual(payload)),
            "target client received a payload outside the binding probe and its three scoped payloads."));
        for (int index = 0; index < payloads.Length; index++)
            Assert.Equal(payloads[index], received[index]);
        Assert.Empty(first.GameplayPayloads);
        Assert.Empty(outside.GameplayPayloads);
    }

    private static void VerifyPartyLifecycle(
        TestGameClient first,
        TestGameClient second,
        TestGameClient outside,
        string firstUserId,
        string secondUserId,
        MultiGatewayTestCluster cluster)
    {
        first.Send(new PartyInviteRequestPacket { TargetUserId = secondUserId });
        Assert.True(TestGameClient.WaitFor(() => second.PartyInvites.Count > 0, Timeout), cluster.DumpAll());
        TestGameClient.PartyInviteNotice invite = second.PartyInvites[^1];
        Assert.Equal(firstUserId, invite.FromUserId);
        Assert.True(invite.ExpiresInSec > 0);

        second.Send(new PartyInviteResponsePacket { PartyId = invite.PartyId, Accept = true });
        Assert.True(TestGameClient.WaitFor(
            () => HasPartyState(first, invite.PartyId, firstUserId, secondUserId) &&
                  HasPartyState(second, invite.PartyId, firstUserId, secondUserId),
            Timeout), cluster.DumpAll());

        string partyChat = "phase6-party-" + Guid.NewGuid().ToString("N");
        second.Send(new ChatSendRequestPacket { Channel = 1, Text = partyChat });
        Assert.True(TestGameClient.WaitFor(
            () => first.ChatNotices.Any(notice => notice.Channel == 1 && notice.Text == partyChat),
            Timeout), cluster.DumpAll());
        Assert.DoesNotContain(outside.ChatNotices, notice => notice.Text == partyChat);

        second.Send(new PartyLeaveRequestPacket());
        Assert.True(TestGameClient.WaitFor(
            () => first.PartyStates.Any(state => state.PartyId == invite.PartyId && state.MemberCount == 0) &&
                  second.PartyStates.Any(state => state.PartyId == invite.PartyId && state.MemberCount == 0),
            Timeout), cluster.DumpAll());
    }

    private static void VerifyGuildLifecycle(
        TestGameClient first,
        TestGameClient second,
        string firstUserId,
        string secondUserId,
        MultiGatewayTestCluster cluster)
    {
        // remote のギルドは protocol v2 の要求（canonical operation ID 付き）で操作する。
        first.Send(new GuildCreateRequest2Packet { CanonicalOperationId = Guid.NewGuid().ToString("D"), Name = "Phase6Guild" });
        Assert.True(TestGameClient.WaitFor(
            () => first.GuildStates.Any(state =>
                state.MasterUserId == firstUserId && state.MemberCount == 1),
            Timeout), cluster.DumpAll());
        TestGameClient.GuildStateNotice created = first.GuildStates.Last(state =>
            state.MasterUserId == firstUserId && state.MemberCount == 1);
        string guildId = created.GuildId;

        first.Send(new GuildInviteRequest2Packet { TargetUserId = secondUserId });
        Assert.True(TestGameClient.WaitFor(
            () => second.GuildInvites.Any(invite => invite.GuildId == guildId),
            Timeout), cluster.DumpAll());
        TestGameClient.GuildInviteNotice invite = second.GuildInvites.Last(item => item.GuildId == guildId);
        Assert.Equal(firstUserId, invite.FromUserId);
        Assert.True(invite.ExpiresInSec > 0);

        second.Send(new GuildAcceptInviteRequest2Packet
        {
            CanonicalOperationId = Guid.NewGuid().ToString("D"),
            GuildId = guildId,
            FromUserId = invite.FromUserId,
            InviteRevision = invite.InviteRevision,
        });
        Assert.True(TestGameClient.WaitFor(
            () => HasGuildState(first, guildId, firstUserId, secondUserId) &&
                  HasGuildState(second, guildId, firstUserId, secondUserId),
            Timeout), cluster.DumpAll());

        // ギルドチャットは remote Gateway が未対応（v2 の宛先の取り決めが無く、送っても捨てる）なので検証しない。

        int firstStateCountBeforeLeave = first.GuildStates.Count;
        second.Send(new GuildLeaveRequest2Packet { CanonicalOperationId = Guid.NewGuid().ToString("D") });
        // 脱退した側には、未所属（GuildId が空）の状態が届く。
        Assert.True(TestGameClient.WaitFor(
            () => second.GuildStates.Any(state => state.GuildId.Length == 0 && state.MemberCount == 0) &&
                  first.GuildStates.Skip(firstStateCountBeforeLeave).Any(state =>
                      state.GuildId == guildId && state.MemberCount == 1),
            Timeout), cluster.DumpAll());
    }

    private static int CountMatching(
        IReadOnlyList<TestGameClient.ChatNotice> notices,
        string firstText,
        string secondText)
        => notices.Count(notice => notice.Text == firstText || notice.Text == secondText);

    private static bool HasPartyState(
        TestGameClient client,
        string partyId,
        string firstUserId,
        string secondUserId)
        => client.PartyStates.Any(state => state.PartyId == partyId && state.MemberCount == 2) &&
           client.PartyMembers.Any(member => member.PartyId == partyId && member.UserId == firstUserId) &&
           client.PartyMembers.Any(member => member.PartyId == partyId && member.UserId == secondUserId);

    private static bool HasGuildState(
        TestGameClient client,
        string guildId,
        string firstUserId,
        string secondUserId)
        => client.GuildStates.Any(state => state.GuildId == guildId && state.MemberCount == 2) &&
           client.GuildMembers.Any(member => member.GuildId == guildId && member.UserId == firstUserId) &&
           client.GuildMembers.Any(member => member.GuildId == guildId && member.UserId == secondUserId);

    private static bool WaitForStableCount(Func<int> readCount, int expected, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        DateTime? stableSince = null;
        TimeSpan stableWindow = TimeSpan.FromMilliseconds(500);
        while (DateTime.UtcNow < deadline)
        {
            int count = readCount();
            if (count > expected)
                return false;
            if (count == expected)
            {
                stableSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - stableSince.Value >= stableWindow)
                    return true;
            }
            else
            {
                stableSince = null;
            }
            Thread.Sleep(25);
        }
        return false;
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

}
