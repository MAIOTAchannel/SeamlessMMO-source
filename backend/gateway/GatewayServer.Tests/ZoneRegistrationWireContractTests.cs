using LiteNetLib.Utils;

namespace GatewayServer.Tests;

public sealed class ZoneRegistrationWireContractTests
{
    [Fact]
    public void RegistrationVersionsKeepTheirExactWireLayouts()
    {
        AssertLayout<ZoneRegisterPacket>(
            ("ServerSecret", typeof(string)), ("ZoneName", typeof(string)), ("ZoneId", typeof(int)),
            ("ZoneManagerId", typeof(string)), ("BootLifecycleId", typeof(string)), ("IsAdventureMode", typeof(bool)));
        AssertLayout<ZoneRegister2Packet>(
            ("ProtocolVersion", typeof(int)), ("ServerSecret", typeof(string)), ("ZoneName", typeof(string)),
            ("ZoneId", typeof(int)), ("ZoneManagerId", typeof(string)), ("ZoneGeneration", typeof(long)));
        AssertLayout<ZoneRegister3Packet>(
            ("ProtocolVersion", typeof(int)), ("ServerSecret", typeof(string)), ("ZoneName", typeof(string)),
            ("ZoneId", typeof(int)), ("ZoneManagerId", typeof(string)), ("ZoneGeneration", typeof(long)),
            ("BootLifecycleId", typeof(string)), ("IsAdventureMode", typeof(bool)));
        AssertLayout<ZoneRegister4Packet>(
            ("ProtocolVersion", typeof(int)), ("ServerSecret", typeof(string)), ("ZoneName", typeof(string)),
            ("ZoneId", typeof(int)), ("ZoneManagerId", typeof(string)), ("ZoneGeneration", typeof(long)),
            ("BootLifecycleId", typeof(string)), ("IsAdventureMode", typeof(bool)),
            ("CoordinateProtocolVersion", typeof(int)), ("OriginX", typeof(double)), ("OriginY", typeof(double)), ("OriginZ", typeof(double)));
    }

    [Fact]
    public void V4RoundTripsTheNonzeroDoubleOrigin()
    {
        var sent = new ZoneRegister4Packet
        {
            ProtocolVersion = 4, ServerSecret = "secret", ZoneName = "forest", ZoneId = 7,
            ZoneManagerId = "00000000-0000-0000-0000-000000000001", ZoneGeneration = 9,
            BootLifecycleId = "00000000-0000-0000-0000-000000000002", IsAdventureMode = true,
            CoordinateProtocolVersion = 2, OriginX = 12345.6789, OriginY = -9876.5432, OriginZ = 0.125,
        };

        ZoneRegister4Packet received = RoundTrip(sent);

        Assert.Equal((sent.ProtocolVersion, sent.ServerSecret, sent.ZoneName, sent.ZoneId, sent.ZoneManagerId, sent.ZoneGeneration,
            sent.BootLifecycleId, sent.IsAdventureMode, sent.CoordinateProtocolVersion, sent.OriginX, sent.OriginY, sent.OriginZ),
            (received.ProtocolVersion, received.ServerSecret, received.ZoneName, received.ZoneId, received.ZoneManagerId, received.ZoneGeneration,
            received.BootLifecycleId, received.IsAdventureMode, received.CoordinateProtocolVersion, received.OriginX, received.OriginY, received.OriginZ));
        Assert.NotEqual(0d, received.OriginX);
        Assert.NotEqual(0d, received.OriginY);
        Assert.NotEqual(0d, received.OriginZ);
    }

    private static void AssertLayout<T>(params (string Name, Type Type)[] expected)
    {
        var actual = typeof(T).GetProperties().Select(property => (property.Name, property.PropertyType)).ToArray();
        Assert.Equal(expected, actual);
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
