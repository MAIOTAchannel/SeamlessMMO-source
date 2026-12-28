using LiteNetLib.Utils;

namespace GatewayServer.Tests;

public sealed class ChatActivityPacketTests
{
    [Fact]
    public void ChatMessage_RoundTripsTheAuthenticatedDisplayName()
    {
        ChatMessagePacket packet = RoundTrip(new ChatMessagePacket
        {
            Channel = (int)ChatChannel.Global,
            SenderUserId = "user-42",
            SenderDisplayName = "Alice",
            Text = "hello",
            ZoneName = "field",
            IsSystem = false,
        });

        Assert.Equal("user-42", packet.SenderUserId);
        Assert.Equal("Alice", packet.SenderDisplayName);
    }

    [Fact]
    public void ActivityLog_RoundTripsWithoutUsingInventoryStateDiffs()
    {
        ActivityLogPacket packet = RoundTrip(new ActivityLogPacket
        {
            Kind = (int)ActivityLogKind.Item,
            Label = "スライムゼリー",
            ItemName = "スライムゼリー",
            Amount = 3,
        });

        Assert.Equal((int)ActivityLogKind.Item, packet.Kind);
        Assert.Equal("スライムゼリー", packet.Label);
        Assert.Equal(3, packet.Amount);
    }

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        T? received = null;
        processor.SubscribeReusable<T>(value => received = value);
        processor.ReadAllPackets(reader);
        return Assert.IsType<T>(received);
    }
}
