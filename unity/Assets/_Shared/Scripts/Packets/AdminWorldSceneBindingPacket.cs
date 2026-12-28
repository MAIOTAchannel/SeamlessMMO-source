namespace NetworkPackets.Zone
{
    /// <summary>
    /// 現在のゾーン実行体が選んだクライアント表示シーンを、Gateway の既存 targeted relay で通知します。
    /// ZoneId 単独からの推測を避け、転送先の登録済み実行体だけが発行します。
    /// </summary>
    public sealed class AdminWorldSceneBindingPacket
    {
        public int ZoneId { get; set; }
        public string ZoneName { get; set; } = string.Empty;
        public string ClientScene { get; set; } = string.Empty;
        public string BootLifecycleId { get; set; } = string.Empty;
    }
}