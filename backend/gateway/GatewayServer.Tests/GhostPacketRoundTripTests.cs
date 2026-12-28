using LiteNetLib.Utils;

public sealed class GhostPacketRoundTripTests
{
    [Fact]
    public void UpdateAndRemove_RoundTripIndependentStreamMetadata()
    {
        var update = new EntityGhostUpdatePacket
        {
            SourceZoneId = 2,
            SourceZoneManagerId = "manager-a",
            SourceZoneGeneration = 3,
            StreamGeneration = 4,
            StreamSequence = 5,
            EntityId = 42,
            SnapshotSequence = uint.MaxValue,
            SessionId = "session",
            EntityType = "Entity/Player",
            X = 1,
            Y = 2,
            Z = 3,
            VelocityX = 4,
            VelocityY = 5,
            VelocityZ = 6,
        };

        EntityGhostUpdatePacket receivedUpdate = RoundTrip(update);
        Assert.Equal(update.SourceZoneId, receivedUpdate.SourceZoneId);
        Assert.Equal(update.SourceZoneManagerId, receivedUpdate.SourceZoneManagerId);
        Assert.Equal(update.SourceZoneGeneration, receivedUpdate.SourceZoneGeneration);
        Assert.Equal(update.StreamGeneration, receivedUpdate.StreamGeneration);
        Assert.Equal(update.StreamSequence, receivedUpdate.StreamSequence);
        Assert.Equal(update.EntityId, receivedUpdate.EntityId);
        Assert.Equal(update.SnapshotSequence, receivedUpdate.SnapshotSequence);
        Assert.Equal(update.SessionId, receivedUpdate.SessionId);
        Assert.Equal(update.EntityType, receivedUpdate.EntityType);
        Assert.Equal(update.X, receivedUpdate.X);
        Assert.Equal(update.Y, receivedUpdate.Y);
        Assert.Equal(update.Z, receivedUpdate.Z);
        Assert.Equal(update.VelocityX, receivedUpdate.VelocityX);
        Assert.Equal(update.VelocityY, receivedUpdate.VelocityY);
        Assert.Equal(update.VelocityZ, receivedUpdate.VelocityZ);

        var remove = new EntityGhostRemovePacket
        {
            SourceZoneId = 2,
            SourceZoneManagerId = "manager-a",
            SourceZoneGeneration = 3,
            StreamGeneration = 4,
            StreamSequence = 6,
            EntityId = 42,
        };

        EntityGhostRemovePacket receivedRemove = RoundTrip(remove);
        Assert.Equal(remove.SourceZoneId, receivedRemove.SourceZoneId);
        Assert.Equal(remove.SourceZoneManagerId, receivedRemove.SourceZoneManagerId);
        Assert.Equal(remove.SourceZoneGeneration, receivedRemove.SourceZoneGeneration);
        Assert.Equal(remove.StreamGeneration, receivedRemove.StreamGeneration);
        Assert.Equal(remove.StreamSequence, receivedRemove.StreamSequence);
        Assert.Equal(remove.EntityId, receivedRemove.EntityId);
    }

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        processor.Write(writer, packet);

        T? received = null;
        processor.SubscribeReusable<T>(value => received = value);
        processor.ReadAllPackets(new NetDataReader(writer.Data, 0, writer.Length));

        return Assert.IsType<T>(received);
    }
}
