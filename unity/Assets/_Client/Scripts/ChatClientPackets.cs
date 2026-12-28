// クライアント ↔ Gateway のチャット制御パケット（ガント 57〜58 番 / docs/chat-system-spec.md 第 5 章）。
//
// NetPacketProcessor のハッシュは型の FullName ベースのため、backend 側と同じくグローバル名前空間へ置く。
// backend/gateway/GatewayServer/GatewayControlPackets.cs の同名クラスと必ず同時に変更すること。
// 宛先の決定は Gateway が行い、ゾーンサーバーは関与しないため、定義はここ（Seamless.Client）だけに置く。

/// <summary>クライアントがチャットの送信を要求します。</summary>
public sealed class ChatSendRequestPacket
{
    /// <summary><see cref="ClientChatChannel"/> の数値（0=Say, 1=Party, 2=Global）。</summary>
    public int Channel { get; set; }

    public string Text { get; set; } = string.Empty;
}

/// <summary>Gateway がチャットを配信します。送信者本人にも同じものが届きます。</summary>
public sealed class ChatMessagePacket
{
    /// <summary><see cref="ClientChatChannel"/> の数値（0=Say, 1=Party, 2=Global）。</summary>
    public int Channel { get; set; }

    /// <summary>発言者。システムメッセージの場合は空。</summary>
    public string SenderUserId { get; set; } = string.Empty;

    /// <summary>Auth トークンに署名済みの発言者表示名。旧トークンでは空。</summary>
    public string SenderDisplayName { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;

    /// <summary>発言者がいたゾーン名。Say がどの範囲へ届いたのかを画面で確認できるようにする。</summary>
    public string ZoneName { get; set; } = string.Empty;

    /// <summary>サーバー発の通知（連投制限など）の場合は true。</summary>
    public bool IsSystem { get; set; }
}
