namespace GatewayServer;

internal static class NetChannels
{
    public const byte Gameplay = 0;
    public const byte Control = 1;
    public const byte MovementSnapshot = 2;
    public const byte ZoneEvent = 3;
    public const byte Count = 3;
    public const byte ZonePeerCount = 4;
}
