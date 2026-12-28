using System.Reflection;
using LiteNetLib;
using Xunit;

namespace GatewayServer.Tests;

/// <summary>
/// Gateway のルーティング表（<c>SessionsByClient</c>、<c>PeerManager</c>、<c>ZonesByPeer</c> など）は
/// すべて <see cref="NetPeer"/> をキーにした辞書です。
///
/// LiteNetLib の <c>LiteNetPeer</c> は <c>GetHashCode</c> を上書きしており、アドレスから作った
/// キャッシュ値を返します。しかも NAT リバインド時（<c>AllowPeerAddressChange</c>）に
/// <c>FinishEndPointChange</c> がその値を書き換えます。<c>Equals</c> は上書きされていない（参照比較）ので、
/// 既定の比較子のままだと**エントリが上書きも削除もされず取り残される**という壊れ方をします。
/// セッションは生きているのに、どこからも引けなくなる。
///
/// そのため Gateway 側の表は <see cref="PeerReferenceComparer"/> を使います。ここではその根拠——
/// 「ハッシュは上書きされていて、アドレス変更で書き換わる」——が LiteNetLib 側で今も成り立つかを
/// 確かめます。将来の更新でこれが変わったら落ちるので、そのとき比較子の要不要を見直せます。
/// </summary>
public class NetPeerIdentityTests
{
    [Fact]
    public void LiteNetPeer_HashIsAddressDerivedAndMutable()
    {
        System.Type peerBase = typeof(NetPeer).BaseType!;

        // 上書きが消えたなら、既定の比較子でも安全になった可能性がある（根拠の再確認が必要）。
        Assert.NotNull(peerBase.GetMethod(
            "GetHashCode", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));

        // ハッシュのキャッシュを書き換えるのはアドレス変更の完了処理。
        Assert.NotNull(peerBase.GetField(
            "_cachedHashCode", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(peerBase.GetMethod(
            "FinishEndPointChange", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance));
    }

    [Fact]
    public void PeerReferenceComparer_TreatsNullsConsistently()
    {
        // NetPeer は公開コンストラクタを持たないので、実インスタンスでの比較は結合テスト側に任せる。
        // ここは辞書が null キーに触れたときに例外を出さないことだけを保証する。
        Assert.True(PeerReferenceComparer.Instance.Equals(null, null));
    }
}
