namespace GatewayServer;

/// <summary>
/// revision つき単位操作の結果（#29-3）。
///
/// なぜ enum を分けるか: 「失敗した」だけでは呼び出し側が何をすればいいか決められない。
/// 版が食い違っただけなら読み直せば通るし、定員に達していたなら何度やっても通らない。
/// この 2 つを型で区別しておかないと、呼び出し側は「とりあえず無視して先へ進む」か
/// 「無限に再試行する」のどちらかへ倒れる。どちらも静かに壊れる。
/// </summary>
internal enum StoreWriteOutcome
{
    /// <summary>書けた。<c>Party</c> / <c>Guild</c> には書いた後の状態が入る。</summary>
    Committed = 0,

    /// <summary>
    /// 読んだときの版と書くときの版が食い違った（＝別の Gateway が先に書いた）。
    /// **読み直して、同じ判断からやり直すこと。**
    /// 前提が変わっているので、やり直した結果が <see cref="Rejected"/> になることもある
    /// （3 人目として読んだパーティが、読み直したら定員に達している、など）。
    /// </summary>
    Stale = 1,

    /// <summary>
    /// 前提そのものが満たせない（実体が無い／定員／既に所属している）。
    /// 読み直しても結果は変わらないので、**諦めてユーザーへ結果を返すこと。**
    /// </summary>
    Rejected = 2,
}

/// <summary>
/// <see cref="StoreWriteOutcome.Stale"/> を受けたときの読み直し回数の上限（#29-3）。
///
/// 上限が無いと、書き込みの多いパーティで 1 スレッドが延々と回り続けて Gateway の
/// フレームを食い潰す（live-lock）。逆に 1 回では、たまたま 2 台が同時に触っただけで
/// 正当な操作が失敗する。単一 Gateway では 1 回目で必ず成功するので、この値は
/// 共有ストアを差したときにだけ意味を持つ。
/// </summary>
internal static class StoreRetry
{
    /// <summary>1 つの単位操作で許す読み直しの回数。</summary>
    public const int MaxAttempts = 8;
}
