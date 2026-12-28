public sealed class SessionHelloTradePacket
{
    public string AuthToken { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public int InitialZoneId { get; set; } = -1;
    public string InitialZoneName { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; } = 1;
}

public sealed class TradeEnvelopeRequestPacket
{
    public string Json { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
}

public sealed class TradeEnvelopeResponsePacket
{
    public string Json { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
}
