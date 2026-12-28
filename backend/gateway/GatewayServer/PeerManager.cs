using LiteNetLib;
using System.Collections.Generic;

namespace GatewayServer
{
    /// <summary>
    /// クライアント peer とゾーンサーバー peer の双方向ゲームプレイ中継リンクを管理します。
    /// </summary>
    public class PeerManager
    {
        // 比較子は必須。既定のままだと NAT リバインドでハッシュが動き、リンクを引けなくなる
        // （理由は PeerReferenceComparer を参照）。
        private readonly Dictionary<NetPeer, HashSet<NetPeer>> sourceToDests = new(PeerReferenceComparer.Instance);
        private readonly Dictionary<NetPeer, HashSet<NetPeer>> destToSources = new(PeerReferenceComparer.Instance);

        /// <summary>
        /// ゲームプレイパケットを双方向に中継できるよう、クライアント peer とゾーンサーバー peer を紐付けます。
        /// </summary>
        /// <param name="clientPeer">クライアント側の peer。</param>
        /// <param name="serverPeer">ゾーンサーバー側の peer。</param>
        public void Link(NetPeer clientPeer, NetPeer serverPeer)
        {
            if (!sourceToDests.TryGetValue(clientPeer, out var dests))
            {
                dests = new HashSet<NetPeer>(PeerReferenceComparer.Instance);
                sourceToDests[clientPeer] = dests;
            }

            if (dests.Count >= 4 && !dests.Contains(serverPeer))
            {
                return;
            }

            if (!destToSources.TryGetValue(serverPeer, out var sources))
            {
                sources = new HashSet<NetPeer>(PeerReferenceComparer.Instance);
                destToSources[serverPeer] = sources;
            }

            dests.Add(serverPeer);
            sources.Add(clientPeer);
        }

        /// <summary>
        /// クライアントとゾーン間の中継リンクを 1 件削除します。
        /// </summary>
        /// <param name="clientPeer">クライアント側の peer。</param>
        /// <param name="serverPeer">ゾーンサーバー側の peer。</param>
        public void Unlink(NetPeer clientPeer, NetPeer serverPeer)
        {
            if (sourceToDests.TryGetValue(clientPeer, out var dests))
            {
                dests.Remove(serverPeer);
                if (dests.Count == 0)
                {
                    sourceToDests.Remove(clientPeer);
                }
            }

            if (destToSources.TryGetValue(serverPeer, out var sources))
            {
                sources.Remove(clientPeer);
                if (sources.Count == 0)
                {
                    destToSources.Remove(serverPeer);
                }
            }
        }

        /// <summary>
        /// 指定した peer を含むすべての中継リンクを削除します。
        /// </summary>
        /// <param name="peer">すべてのルーティング表から削除する peer。</param>
        public void UnlinkAll(NetPeer peer)
        {
            if (sourceToDests.TryGetValue(peer, out var dests))
            {
                foreach (var dest in dests.ToArray())
                {
                    Unlink(peer, dest);
                }
            }

            if (destToSources.TryGetValue(peer, out var sources))
            {
                foreach (var source in sources.ToArray())
                {
                    Unlink(source, peer);
                }
            }
        }

        /// <summary>
        /// 指定した peer に紐付くすべての peer を取得します。
        /// </summary>
        /// <param name="peer">反対側の経路終端を検索する peer。</param>
        /// <returns>ゲームプレイ中継の送信先となるすべての peer。</returns>
        public IEnumerable<NetPeer> GetPeers(NetPeer peer)
        {
            if (sourceToDests.TryGetValue(peer, out var dests))
            {
                foreach (var dest in dests)
                {
                    yield return dest;
                }
            }

            if (destToSources.TryGetValue(peer, out var sources))
            {
                foreach (var source in sources)
                {
                    yield return source;
                }
            }
        }
    }
}
