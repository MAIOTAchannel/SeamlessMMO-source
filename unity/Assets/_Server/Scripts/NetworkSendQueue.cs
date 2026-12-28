using LiteNetLib;
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

public class NetworkSendQueue : MonoBehaviour
{
    private readonly Queue<OutgoingPacket> queue = new();
    public static NetworkSendQueue Instance;

    /// <summary>
    /// ゲームロジックから共通の送信キューへアクセスできるよう、シーン上のインスタンスを公開します。
    /// </summary>
    private void Awake()
    {
        Instance = this;
    }

    /// <summary>
    /// 全てのクライアントにパケットを送信します。
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="packet"></param>
    /// <param name="method"></param>
    public void Broadcast<T>(
        T packet,
        DeliveryMethod method = DeliveryMethod.ReliableOrdered)
    {
        queue.Enqueue(new OutgoingPacket(
            packet,
            NetworkTargetKind.Broadcast,
            null,
            method));
    }

    /// <summary>
    /// 特定のクライアントにパケットを送信します。
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="peer"></param>
    /// <param name="packet"></param>
    /// <param name="method"></param>
    public void SendTo<T>(
        NetPeer peer,
        T packet,
        DeliveryMethod method = DeliveryMethod.ReliableOrdered)
    {
        queue.Enqueue(new OutgoingPacket(
            packet,
            NetworkTargetKind.Peer,
            peer,
            method));
    }

    /// <summary>
    /// 指定したクライアントを除く全てのクライアントにパケットを送信します。
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="except"></param>
    /// <param name="packet"></param>
    /// <param name="method"></param>
    public void SendExcept<T>(
        NetPeer except,
        T packet,
        DeliveryMethod method = DeliveryMethod.ReliableOrdered)
    {
        queue.Enqueue(new OutgoingPacket(
            packet,
            NetworkTargetKind.ExceptPeer,
            except,
            method));
    }

    /// <summary>
    /// LateUpdateでキューに溜まったパケットを送信します。
    /// </summary>
    private void LateUpdate()
    {
        if (queue.Count == 0)
            return;

        using var phase = ZoneServerMetrics.MeasureFramePhase(ZoneFramePhase.SendFlush);

        while (queue.Count > 0)
        {
            OutgoingPacket item = queue.Dequeue();

            switch (item.TargetKind)
            {
                case NetworkTargetKind.Broadcast:
                    Server.Instance.BroadcastObject(item.Packet, item.DeliveryMethod);
                    break;

                case NetworkTargetKind.Peer:
                    Server.Instance.SendObject(item.Peer, item.Packet, item.DeliveryMethod);
                    break;

                case NetworkTargetKind.ExceptPeer:
                    Server.Instance.BroadcastObjectExcept(item.Peer, item.Packet, item.DeliveryMethod);
                    break;

                default:
                    // Area は宛先の決め方がまだ無い（NetworkTargetKind の定義だけがある）。
                    // 黙って落とすと「送ったのに届かない」になるので、必ず声を上げる。
                    Debug.LogError(
                        $"[NetworkSendQueue] 未対応の送信先 {item.TargetKind} が指定されました。"
                        + $"パケット {item.Packet?.GetType().Name} を破棄します。");
                    break;
            }
        }
    }
}
