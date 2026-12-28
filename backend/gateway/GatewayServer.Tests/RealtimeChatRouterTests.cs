using GatewayServer;

namespace GatewayServer.Tests;

/// <summary>
/// #29-4 の cross-Gateway chat を、乱数・スレッド・Redis の timing に依存せず検証する。
/// 旧来のローカル配信だけでは receiver の drain が常に 0 になり、この試験が落ちる。
/// </summary>
public sealed class RealtimeChatRouterTests
{
    [Fact]
    public void Global_ReachesTheOtherGateway_AndTheSenderEchoIsNotDuplicated()
    {
        var hub = new DeterministicRealtimeBusHub();
        var sender = new RealtimeChatRouter("gateway-a", hub.Connect());
        var receiver = new RealtimeChatRouter("gateway-b", hub.Connect());
        var senderClient = new List<string> { "local echo" }; // Gateway A の既存ローカル配信
        var receiverClient = new List<RealtimeChatEnvelope>();

        sender.Publish(ChatChannel.Global, "alice", zoneId: 7, "forest", "hello");
        sender.Drain(8, message => senderClient.Add(message.Text));
        receiver.Drain(8, receiverClient.Add);

        Assert.Single(senderClient);
        RealtimeChatEnvelope remote = Assert.Single(receiverClient);
        Assert.Equal(ChatChannel.Global, remote.Channel);
        Assert.Equal("alice", remote.SenderUserId);
        Assert.Equal("hello", remote.Text);
        Assert.Equal("forest", remote.ZoneName);
    }

    [Fact]
    public void Global_DisplayNameSurvivesTheRealtimePacketBoundary()
    {
        var hub = new DeterministicRealtimeBusHub();
        var sender = new RealtimeChatRouter("gateway-a", hub.Connect());
        var receiver = new RealtimeChatRouter("gateway-b", hub.Connect());
        var delivered = new List<ChatMessagePacket>();

        sender.Publish(ChatChannel.Global, "alice-id", 7, "forest", "hello", "manager-7", "Alice");
        RealtimeChatDispatcher.Drain(receiver, 8, new[] { 7 }, static zone => zone,
            (_, message) => delivered.Add(message));

        Assert.Equal("Alice", Assert.Single(delivered).SenderDisplayName);
    }

    [Fact]
    public void Say_RemoteGatewayCanKeepOnlyTheMatchingZone()
    {
        var hub = new DeterministicRealtimeBusHub();
        var sender = new RealtimeChatRouter("gateway-a", hub.Connect());
        var receiver = new RealtimeChatRouter("gateway-b", hub.Connect());
        (int ZoneId, string ManagerId)[] localSessionZones = [(3, "other"), (7, "zone-manager-a"), (7, "zone-manager-a"), (7, "different-manager")];
        var deliveredZones = new List<int>();

        sender.Publish(ChatChannel.Say, "alice", zoneId: 7, "village", "nearby", "zone-manager-a");
        receiver.Drain(8, envelope =>
        {
            foreach ((int zone, string managerId) in localSessionZones)
            {
                if (RealtimeChatRouter.ShouldDeliverToZone(envelope, zone, managerId))
                    deliveredZones.Add(zone);
            }
        });

        Assert.Equal([7, 7], deliveredZones);
    }

    [Fact]
    public void DifferentPrefixEquivalentHub_DoesNotReceiveMessages()
    {
        // Redis の channel 名には prefix が含まれる。別 hub は別 prefix と同じ隔離境界を表す。
        var prefixA = new DeterministicRealtimeBusHub();
        var prefixB = new DeterministicRealtimeBusHub();
        var sender = new RealtimeChatRouter("gateway-a", prefixA.Connect());
        var isolated = new RealtimeChatRouter("gateway-b", prefixB.Connect());
        var received = new List<RealtimeChatEnvelope>();

        sender.Publish(ChatChannel.Global, "alice", 1, "start", "hidden");
        isolated.Drain(8, received.Add);

        Assert.Empty(received);
    }

    [Theory]
    [InlineData(null, "Memory")]
    [InlineData("memory", "Memory")]
    [InlineData("REDIS", "Redis")]
    public void RealtimeOptions_SelectsOnlyExplicitRedis(string? store, string expected)
    {
        RedisRealtimeOptions options = RedisRealtimeOptions.FromValues(store, "localhost:6379", "test-prefix");
        Assert.Equal(expected, options.Kind.ToString());
        Assert.Equal("test-prefix", options.Prefix);
    }

    [Fact]
    public void RealtimeOptions_RejectsRedisWithoutConnectionRatherThanFallingBackToMemory()
    {
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => RedisRealtimeOptions.FromValues("redis", null, null));

        Assert.Contains(RedisRealtimeOptions.ConnectionVariable, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnvelopeValidator_RejectsEachUntrustedBoundaryCase()
    {
        RealtimeChatEnvelope valid = new("message", "gateway-a", ChatChannel.Global, "alice", 1, "zone", "hello");
        Assert.True(RealtimeChatEnvelopeValidator.IsValid(valid));

        RealtimeChatEnvelope[] invalid =
        [
            valid with { MessageId = null! },
            valid with { MessageId = string.Empty },
            valid with { MessageId = " message " },
            valid with { MessageId = "message\u0001" },
            valid with { MessageId = new string('m', RealtimeChatEnvelopeValidator.MaxMessageIdLength + 1) },
            valid with { SourceGatewayId = null! },
            valid with { SourceGatewayId = string.Empty },
            valid with { SourceGatewayId = " gateway-a " },
            valid with { SourceGatewayId = "gateway-\u0001a" },
            valid with { SourceGatewayId = new string('g', RealtimeChatEnvelopeValidator.MaxSourceGatewayIdLength + 1) },
            valid with { SenderUserId = null! },
            valid with { SenderUserId = string.Empty },
            valid with { SenderUserId = " alice " },
            valid with { SenderUserId = "ali\u0001ce" },
            valid with { SenderUserId = new string('u', RealtimeChatEnvelopeValidator.MaxSenderUserIdLength + 1) },
            valid with { ZoneId = -1 },
            valid with { ZoneName = null! },
            valid with { ZoneName = string.Empty },
            valid with { ZoneName = " zone " },
            valid with { ZoneName = "zo\u0001ne" },
            valid with { ZoneName = new string('z', RealtimeChatEnvelopeValidator.MaxZoneNameLength + 1) },
            valid with { Text = null! },
            valid with { Text = string.Empty },
            valid with { Text = " hello " },
            valid with { Text = "line\nfeed" },
            valid with { Text = "hello\u0001" },
            valid with { Text = new string('x', ChatService.MaxTextLength + 1) },
            valid with { Channel = (ChatChannel)99 },
        ];

        Assert.All(invalid, envelope => Assert.False(RealtimeChatEnvelopeValidator.IsValid(envelope)));
    }
}
