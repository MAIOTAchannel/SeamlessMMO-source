using System.Text.Json;

// Emit the actual Redis ghost payload using the C# Gateway packet declarations.
Console.WriteLine(JsonSerializer.Serialize(new EntityGhostUpdatePacket {
    CoordinateProtocolVersion = 1, OriginX = 1e16, OriginY = 1e17, OriginZ = -0.0,
    SourceZoneId = 1, SourceZoneManagerId = "雪<&+", SourceZoneGeneration = long.MaxValue,
    StreamGeneration = ulong.MaxValue, StreamSequence = 2, EntityId = 5, SnapshotSequence = uint.MaxValue,
    SessionId = "s", EntityType = "😀", X = 0.1f, Y = -1e-5f, Z = 16777216f,
    VelocityX = 1e8f, VelocityY = 1e9f, VelocityZ = float.Epsilon
}));
Console.WriteLine(JsonSerializer.Serialize(new EntityGhostRemovePacket {
    SourceZoneManagerId = "雪", StreamGeneration = 1, StreamSequence = ulong.MaxValue
}));
