namespace NetworkPackets.Zone
{
    /// <summary>
    /// ゾーン移動が完了したことをサーバーからクライアントへ通知します。
    /// クライアントはこれを受けて現在ゾーン ID を更新します。
    /// </summary>
    public sealed class ZoneTransferredPacket
    {
        public int ZoneId { get; set; }
        /// <summary>現在認証済み Zone process の不透明 boot identity。</summary>
        public string BootLifecycleId { get; set; } = string.Empty;
        public string BindingNonce { get; set; } = string.Empty;
        /// <summary>Zone 固有原点を読む client wire の版です。</summary>
        public int CoordinateProtocolVersion { get; set; }
        public double OriginX { get; set; }
        public double OriginY { get; set; }
        public double OriginZ { get; set; }
    }

    /// <summary>Gateway 専用 control binding を Client が適用済みだと返す確認です。</summary>
    public sealed class ZoneBindingAcknowledgedPacket
    {
        public int ZoneId { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public string BindingNonce { get; set; } = string.Empty;
    }

    /// <summary>Gateway が current binding nonce を付けて Zone gameplay を包む専用 envelope です。</summary>
    public sealed class ZoneFramePayloadPacket
    {
        public string BindingNonce { get; set; } = string.Empty;
        public byte[] Payload { get; set; } = System.Array.Empty<byte>();
    }
}
