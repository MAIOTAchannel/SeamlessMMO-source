using System.Text.Json;
using GatewayServer;
using StackExchange.Redis;

namespace GatewayServer.Tests;

public sealed class GuildRealtimeTests
{
    private static GuildRealtimeEnvelope Changed(string id = "message-1", long revision = 1)
        => new(id, "gateway-a", GuildRealtimeKind.GuildChanged, "guild-1", revision);

    [Fact]
    public void Router_QueuesUntilDrain_RejectsSelfEchoAndDuplicate_WithoutDroppingReloadHints()
    {
        var hub = new DeterministicGuildRealtimeBusHub();
        using IGuildRealtimeBus senderBus = hub.Connect();
        using IGuildRealtimeBus receiverBus = hub.Connect();
        var sender = new GuildRealtimeRouter("gateway-a", senderBus);
        var receiver = new GuildRealtimeRouter("gateway-b", receiverBus);
        var received = new List<GuildRealtimeEnvelope>();
        senderBus.Publish(Changed(revision: 4));
        senderBus.Publish(Changed(revision: 4));
        senderBus.Publish(Changed("message-2", 3));
        Assert.Empty(received);
        Assert.Equal(3, receiver.Drain(8, received.Add));
        Assert.Equal(new long[] { 4, 3 }, received.Select(x => x.Revision));
        Assert.Equal(3, sender.Drain(8, _ => Assert.Fail("self echo")));
    }

    [Fact]
    public void Router_DoesNotUseGuildRevisionToDiscardDistinctChatsOrInviteGenerations()
    {
        var hub = new DeterministicGuildRealtimeBusHub();
        using IGuildRealtimeBus first = hub.Connect();
        using IGuildRealtimeBus second = hub.Connect();
        var sender = new GuildRealtimeRouter("gateway-a", first);
        var receiver = new GuildRealtimeRouter("gateway-b", second);
        var received = new List<GuildRealtimeEnvelope>();
        sender.PublishChanged("guild-1", 5);
        sender.PublishChat("guild-1", "alice", "first", 5);
        sender.PublishChat("guild-1", "alice", "second", 5);
        sender.PublishInvite("guild-1", "bob", "alice", 2);
        receiver.Drain(8, received.Add);
        Assert.Equal(4, received.Count);
        Assert.Equal(new[] { "first", "second" }, received.Where(x => x.Kind == GuildRealtimeKind.GuildChat).Select(x => x.Text));
        Assert.Equal("bob", received.Last().UserId);
    }

    [Fact]
    public void GuildChat_DisplayNameSurvivesTheRealtimePacketBoundary()
    {
        var hub = new DeterministicGuildRealtimeBusHub();
        using IGuildRealtimeBus first = hub.Connect();
        using IGuildRealtimeBus second = hub.Connect();
        var sender = new GuildRealtimeRouter("gateway-a", first);
        var receiver = new GuildRealtimeRouter("gateway-b", second);
        var received = new List<GuildRealtimeEnvelope>();

        sender.PublishChat("guild-1", "alice", "hello", senderDisplayName: "Alice");
        receiver.Drain(8, received.Add);

        Assert.Equal("Alice", Assert.Single(received).SenderDisplayName);
    }

    [Fact]
    public void Validator_RejectsSnapshotLikeOrNoncanonicalFields_AndRequiresTypedRevisions()
    {
        GuildRealtimeEnvelope valid = Changed();
        Assert.True(GuildRealtimeEnvelopeValidator.IsValid(valid));
        GuildRealtimeEnvelope[] invalid =
        [
            valid with { SourceGatewayId = " gateway-a" }, valid with { GuildId = "" },
            valid with { Revision = 0 }, valid with { Revision = -1 },
            valid with { UserId = "unexpected-member" }, valid with { Text = "unexpected-state" },
            valid with { Kind = (GuildRealtimeKind)99 }, valid with { Text = null! },
            valid with { Kind = GuildRealtimeKind.GuildChat, UserId = "alice", Text = "line\nbreak" },
            valid with { Kind = GuildRealtimeKind.Invite, UserId = "bob", FromUserId = "" },
        ];
        foreach (GuildRealtimeEnvelope value in invalid) Assert.False(GuildRealtimeEnvelopeValidator.IsValid(value));
        Assert.False(GuildRealtimeEnvelopeValidator.IsValid(null));
    }

    [Fact]
    public void Inbox_IsolatesMalformedAndOversizedMessages_AndHonorsDrainBudget()
    {
        var hub = new DeterministicGuildRealtimeBusHub();
        using IGuildRealtimeBus endpoint = hub.Connect();
        hub.PublishRaw("{");
        hub.PublishRaw("null");
        hub.PublishRaw(JsonSerializer.Serialize(Changed() with { Kind = (GuildRealtimeKind)999 }));
        hub.PublishRaw(new string('x', GuildRealtimeInbox.MaxPayloadLength + 1));
        endpoint.Publish(Changed());
        var received = new List<GuildRealtimeEnvelope>();
        Assert.Equal(2, endpoint.Drain(2, received.Add));
        Assert.Empty(received);
        Assert.Equal(2, endpoint.Drain(2, received.Add));
        Assert.Single(received);
        Assert.Equal(4, endpoint.InvalidMessageCount);
    }

    [Fact]
    public void Inbox_IsBounded_AndCanReceiveAgainAfterDrain()
    {
        var inbox = new GuildRealtimeInbox();
        string raw = JsonSerializer.Serialize(Changed());
        for (int i = 0; i < GuildRealtimeInbox.MaxPending + 1; i++) inbox.Enqueue(raw);
        Assert.Equal(1, inbox.DroppedMessageCount);
        Assert.Equal(GuildRealtimeInbox.MaxPending, inbox.Drain(GuildRealtimeInbox.MaxPending, _ => { }));
        inbox.Enqueue(raw);
        Assert.Equal(1, inbox.Drain(1, _ => { }));
    }

    [Fact]
    public void SinkFailure_IsNotCountedAsMalformed_AndDoesNotMarkDuplicateAsHandled()
    {
        var hub = new DeterministicGuildRealtimeBusHub();
        using IGuildRealtimeBus endpoint = hub.Connect();
        var receiver = new GuildRealtimeRouter("gateway-b", endpoint);
        endpoint.Publish(Changed());
        endpoint.Publish(Changed());
        Assert.Throws<JsonException>(() => receiver.Drain(1, _ => throw new JsonException("reload failure")));
        var received = new List<GuildRealtimeEnvelope>();
        receiver.Drain(1, received.Add);
        Assert.Single(received);
        Assert.Equal(0, endpoint.InvalidMessageCount);
    }

    [Fact]
    public void Dispose_UnregistersEndpoint_WithoutAffectingOtherSubscribers()
    {
        var hub = new DeterministicGuildRealtimeBusHub();
        IGuildRealtimeBus disposed = hub.Connect();
        using IGuildRealtimeBus live = hub.Connect();
        disposed.Dispose();
        disposed.Dispose();
        live.Publish(Changed());
        Assert.False(disposed.IsReady);
        Assert.True(live.IsReady);
        Assert.Throws<ObjectDisposedException>(() => disposed.Drain(1, _ => { }));
        Assert.Throws<ObjectDisposedException>(() => disposed.Publish(Changed()));
        Assert.Equal(1, live.Drain(1, _ => { }));
    }
}

[Collection(RedisCollection.Name)]
public sealed class RedisGuildRealtimeTests(RedisContainerFixture fixture)
{
    [Fact]
    public void SeparateConnections_DeliverTypedEvents_ContainInvalidPayloads_AndIsolatePrefixes()
    {
        Assert.True(DockerAvailability.IsAvailable, "Real Redis coverage requires Docker; do not report this test as passed without it.");
        string prefix = "guild-it-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer first = ConnectionMultiplexer.Connect(fixture.ConnectionString);
        using ConnectionMultiplexer second = ConnectionMultiplexer.Connect(fixture.ConnectionString);
        using var senderBus = new RedisGuildRealtimeBus(first, prefix);
        using var receiverBus = new RedisGuildRealtimeBus(second, prefix);
        using var isolatedBus = new RedisGuildRealtimeBus(second, prefix + "-isolated");
        var sender = new GuildRealtimeRouter("gateway-a", senderBus);
        var receiver = new GuildRealtimeRouter("gateway-b", receiverBus);
        var received = new List<GuildRealtimeEnvelope>();
        first.GetSubscriber().Publish(RedisChannel.Literal(prefix + ":realtime:guild"), "{");
        first.GetSubscriber().Publish(RedisChannel.Literal(prefix + ":realtime:guild"), "{\"Kind\":999}");
        sender.PublishChanged("guild-1", 8);
        sender.PublishChat("guild-1", "alice", "hello", 8);
        sender.PublishInvite("guild-1", "bob", "alice", 3);
        WaitUntil(() =>
        {
            receiver.Drain(32, received.Add);
            return received.Count == 3 && receiverBus.InvalidMessageCount == 2;
        });
        Assert.Equal(new[] { GuildRealtimeKind.GuildChanged, GuildRealtimeKind.GuildChat, GuildRealtimeKind.Invite }, received.Select(x => x.Kind));
        Assert.Equal(0, isolatedBus.Drain(32, _ => Assert.Fail("cross-prefix delivery")));
        int ownDrained = 0;
        WaitUntil(() =>
        {
            ownDrained += sender.Drain(32, _ => Assert.Fail("self echo"));
            return ownDrained == 5;
        });
    }

    [Fact]
    public void Dispose_RemovesOnlyItsHandler_WhenMultiplexerAndChannelAreShared()
    {
        Assert.True(DockerAvailability.IsAvailable, "Real Redis coverage requires Docker.");
        string prefix = "guild-dispose-it-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer first = ConnectionMultiplexer.Connect(fixture.ConnectionString);
        using ConnectionMultiplexer second = ConnectionMultiplexer.Connect(fixture.ConnectionString);
        using var sender = new RedisGuildRealtimeBus(first, prefix);
        using var removed = new RedisGuildRealtimeBus(second, prefix);
        using var survivor = new RedisGuildRealtimeBus(second, prefix);
        removed.Dispose();
        Assert.False(removed.IsReady);
        Assert.True(second.IsConnected);
        sender.Publish(new GuildRealtimeEnvelope("m", "a", GuildRealtimeKind.GuildChanged, "g", 1));
        var received = new List<GuildRealtimeEnvelope>();
        WaitUntil(() => { survivor.Drain(8, received.Add); return received.Count == 1; });
        Assert.True(survivor.IsReady);
        Assert.Throws<ObjectDisposedException>(() => removed.Drain(8, _ => { }));
    }

    private static void WaitUntil(Func<bool> condition)
    {
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(5)), "Timed out waiting for the Redis delivery boundary.");
    }
}
