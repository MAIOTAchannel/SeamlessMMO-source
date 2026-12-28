using UnityEngine;

/// <summary>
/// 検証エリア（ガント 39 番で拡大したもの）の正となる寸法。
///
/// サーバー 2 ゾーンとクライアントで床範囲・境界位置が食い違うと、
/// クライアント予測が床の無い場所を歩いたり、境界を跨げなくなったりする。
/// 数値をここ 1 か所に置き、エディタ拡張（適用）とテスト（検証）の両方が同じ値を参照する。
///
/// 仕様は docs/enemy-system-spec.md 10.3 に対応する。
/// </summary>
public static class VerificationAreaLayout
{
    /// <summary>Unity 標準 Plane のスケール 1 あたりの一辺の長さ（m）。</summary>
    public const float PlaneUnitSize = 10f;

    /// <summary>各ゾーンの床の一辺の長さ（m）。</summary>
    public const float GroundSize = 50f;

    /// <summary>床に使う Plane の Transform スケール。</summary>
    public const float GroundPlaneScale = GroundSize / PlaneUnitSize;

    /// <summary>ゾーン 1 の床の中心（ワールド座標）。</summary>
    public static readonly Vector3 Zone1GroundCenter = new(0f, 0f, 0f);

    /// <summary>ゾーン 2 の床の中心（ワールド座標）。</summary>
    public static readonly Vector3 Zone2GroundCenter = new(40f, 0f, 0f);

    /// <summary>ゾーン境界ボリュームの中心（ワールド座標）。</summary>
    public static readonly Vector3 BoundaryCenter = new(20f, 2f, 0f);

    /// <summary>ゾーン境界ボリュームの大きさ（m）。BoxCollider のサイズ 1 に対する Transform スケールと同値。</summary>
    public static readonly Vector3 BoundarySize = new(4f, 4f, 50f);

    /// <summary>プレイヤーの初期スポーン座標。</summary>
    public static readonly Vector3 PlayerSpawnPosition = new(0f, 1.5f, 0f);

    /// <summary>指定した床中心に対する水平範囲（XZ）を返します。</summary>
    /// <param name="groundCenter">床の中心。</param>
    /// <returns>床の水平範囲。</returns>
    public static Bounds GetGroundBounds(Vector3 groundCenter)
        => new(groundCenter, new Vector3(GroundSize, 0f, GroundSize));

    /// <summary>ゾーン境界ボリュームの範囲を返します。</summary>
    public static Bounds GetBoundaryBounds() => new(BoundaryCenter, BoundarySize);

    /// <summary>
    /// 指定座標が、その床の内側（縁から <paramref name="margin"/> だけ内寄り）に収まっているかを判定します。
    /// スポナー配置が床からはみ出していないかの検証に使います。
    /// </summary>
    /// <param name="groundCenter">床の中心。</param>
    /// <param name="position">検証するワールド座標。</param>
    /// <param name="margin">縁から確保したい余白（m）。</param>
    /// <returns>収まっている場合は <c>true</c>。</returns>
    public static bool IsInsideGround(Vector3 groundCenter, Vector3 position, float margin = 0f)
    {
        float half = GroundSize * 0.5f - margin;
        return Mathf.Abs(position.x - groundCenter.x) <= half &&
               Mathf.Abs(position.z - groundCenter.z) <= half;
    }
}
