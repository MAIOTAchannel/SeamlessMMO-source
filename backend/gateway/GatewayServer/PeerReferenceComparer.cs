using System.Collections.Generic;
using System.Runtime.CompilerServices;
using LiteNetLib;

namespace GatewayServer;

/// <summary>
/// <see cref="NetPeer"/> を**オブジェクトの同一性だけ**で比較する比較子。
///
/// LiteNetLib の <c>LiteNetPeer</c> は <c>GetHashCode</c> を上書きしていて、接続先アドレスから
/// 作った <c>_cachedHashCode</c> を返します。そして NAT リバインドで
/// <c>AllowPeerAddressChange</c> が働くと <c>FinishEndPointChange</c> がこの値を
/// **書き換えます**（LiteNetLib 2.1.4 の IL で確認）。
///
/// Gateway のルーティング表はほぼ全部 NetPeer をキーにした辞書なので、既定の比較子のままだと
/// アドレスが変わった瞬間にハッシュ値が動き、登録済みのセッションも中継リンクも引けなくなります。
/// <c>Equals</c> は上書きされていない（＝参照比較）ため、上書きも削除もされず、
/// **エントリだけが取り残されて漏れる**という分かりにくい壊れ方をします。
///
/// ハッシュを <see cref="RuntimeHelpers.GetHashCode"/> に固定すれば、アドレスが変わっても
/// キーは動きません。NetPeer をキーにする辞書・集合は必ずこの比較子を使うこと。
/// </summary>
internal sealed class PeerReferenceComparer : IEqualityComparer<NetPeer>
{
    public static readonly PeerReferenceComparer Instance = new();

    private PeerReferenceComparer()
    {
    }

    public bool Equals(NetPeer? x, NetPeer? y) => ReferenceEquals(x, y);

    public int GetHashCode(NetPeer obj) => RuntimeHelpers.GetHashCode(obj);
}
