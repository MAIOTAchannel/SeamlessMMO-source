using LiteNetLib;
public enum NetworkTargetKind
{
    Broadcast,  // 全てのクライアントに送信
    Peer,       // 特定のクライアントに送信
    ExceptPeer, // 特定のクライアントを除いて全てのクライアントに送信
    Area,       // 特定のエリア内のクライアントに送信（将来的な拡張用）
}

public readonly struct OutgoingPacket
{
    public readonly object Packet;
    public readonly NetworkTargetKind TargetKind;
    public readonly NetPeer Peer;
    public readonly DeliveryMethod DeliveryMethod;

    /// <summary>
    /// OutgoingPacketのコンストラクタ。
    /// </summary>
    /// <param name="packet"></param>
    /// <param name="targetKind"></param>
    /// <param name="peer"></param>
    /// <param name="deliveryMethod"></param>
    public OutgoingPacket(
        object packet,
        NetworkTargetKind targetKind,
        NetPeer peer,
        DeliveryMethod deliveryMethod)
    {
        Packet = packet;
        TargetKind = targetKind;
        Peer = peer;
        DeliveryMethod = deliveryMethod;
    }
}