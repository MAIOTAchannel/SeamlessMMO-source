/// <summary>
/// フレームの中の「区間」。<see cref="ZoneFramePhase"/> と違い、**工程を入れ子に含む**。
///
/// 工程の合計とフレーム間隔の差（残差）が、340 人で 13.6ms＝フレームの 4 割に達していた。
/// これが「計器を入れていない MonoBehaviour の処理」なのか「Unity 自身のフレーム処理」なのかを
/// 分けるには、スクリプトが回っている区間そのものを測って工程の合計と比べるしかない。
///
/// - 区間の中で工程が説明できていない分 → 計器を入れていない MonoBehaviour
/// - フレーム間隔から区間を引いた分 → Unity の物理ステップ・エンジン処理・30FPS 待ち
/// </summary>
public enum ZoneFrameSpan
{
    /// <summary>
    /// そのフレームの最初の <c>Update</c> から最後の <c>LateUpdate</c> まで。
    /// スクリプトの処理はほぼここに収まる（<c>FixedUpdate</c> を除く）。
    /// </summary>
    UpdateToLateUpdate = 0,

    /// <summary>最初の <c>Update</c> から最後の <c>Update</c> まで。</summary>
    Update = 2,

    /// <summary>
    /// 最後の <c>Update</c> から最初の <c>LateUpdate</c> まで。
    /// ここにスクリプトは無い。**Unity がこの間に何をしているか**を出すための区間で、
    /// <see cref="UpdateToLateUpdate"/> から工程を引いた残りが自前の処理なのか
    /// エンジンの処理なのかは、これを見ないと分けられない。
    /// </summary>
    BetweenUpdateAndLateUpdate = 3,

    /// <summary>最初の <c>LateUpdate</c> から最後の <c>LateUpdate</c> まで。</summary>
    LateUpdate = 4,

    /// <summary>
    /// <c>FixedUpdate</c> の最初から最後まで。1 フレームに 0 回以上走るので、そのぶんを合算する。
    /// Unity の物理ステップは全 <c>FixedUpdate</c> の**後**に走るため、ここには入らない。
    /// </summary>
    FixedUpdate = 1,
}

/// <summary><see cref="ZoneFrameSpan"/> の件数と /metrics 上のラベル。</summary>
public static class ZoneFrameSpanInfo
{
    /// <summary>/metrics の <c>span</c> ラベル。<see cref="ZoneFrameSpan"/> と同じ並び。</summary>
    public static readonly string[] Labels =
    {
        "update_to_lateupdate",
        "fixedupdate",
        "update",
        "between_update_and_lateupdate",
        "lateupdate",
    };

    /// <summary>区間の総数。</summary>
    public static int Count => Labels.Length;
}
