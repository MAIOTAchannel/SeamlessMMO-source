/// <summary>
/// Progress Service を使う取引実証へ明示的に参加するためのセッション開始要求です。
/// 通常の <see cref="SessionHelloPacket"/> と同じ接続で使うため、型名は Gateway 側と固定します。
/// </summary>
public sealed class SessionHelloTradePacket
{
    public string AuthToken { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public int InitialZoneId { get; set; } = -1;
    public string InitialZoneName { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; } = 1;
}
