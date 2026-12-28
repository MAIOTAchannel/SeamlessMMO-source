using UnityEngine;

/// <summary>
/// タッチ操作の入力変換を、Unity の実行環境に依存しない純粋関数として提供します。
/// エディタの EditMode テストから同じ計算を検証できるようにするための分離です。
/// </summary>
public static class MobileTouchMath
{
    /// <summary>スティック中央の遊び。これを下回る入力は 0 として扱います。</summary>
    public const float DefaultDeadZone = 0.15f;

    /// <summary>画面のセーフエリア（ノッチ・ホームインジケータ回避）の正規化された余白。</summary>
    public readonly struct SafeAreaInset
    {
        public SafeAreaInset(float left, float top, float right, float bottom)
        {
            Left = Mathf.Clamp01(left);
            Top = Mathf.Clamp01(top);
            Right = Mathf.Clamp01(right);
            Bottom = Mathf.Clamp01(bottom);
        }

        public float Left { get; }
        public float Top { get; }
        public float Right { get; }
        public float Bottom { get; }

        public bool Approximately(SafeAreaInset other)
        {
            return Mathf.Abs(Left - other.Left) < 0.0005f
                && Mathf.Abs(Top - other.Top) < 0.0005f
                && Mathf.Abs(Right - other.Right) < 0.0005f
                && Mathf.Abs(Bottom - other.Bottom) < 0.0005f;
        }

        public override string ToString()
        {
            return $"L={Left:F3} T={Top:F3} R={Right:F3} B={Bottom:F3}";
        }
    }

    /// <summary>
    /// スティックのつまみ位置（中心からのピクセル差分）を移動入力へ変換します。
    /// 遊びを除いた半径で正規化し、長さは 1 を超えません。
    /// </summary>
    /// <param name="offset">スティック中心からの差分。</param>
    /// <param name="radius">スティックの有効半径。</param>
    /// <param name="deadZone">中央の遊び（0..1）。</param>
    /// <returns>移動入力。<c>x</c> が右、<c>y</c> が前方向です。</returns>
    public static Vector2 ResolveJoystick(Vector2 offset, float radius, float deadZone = DefaultDeadZone)
    {
        if (radius <= 0f || offset.sqrMagnitude <= 0f)
            return Vector2.zero;

        float magnitude = offset.magnitude / radius;
        float clampedDeadZone = Mathf.Clamp(deadZone, 0f, 0.95f);
        if (magnitude <= clampedDeadZone)
            return Vector2.zero;

        float normalized = Mathf.Clamp01((magnitude - clampedDeadZone) / (1f - clampedDeadZone));
        Vector2 direction = offset.normalized;
        return new Vector2(direction.x * normalized, direction.y * normalized);
    }

    /// <summary>
    /// 画面ドラッグ量をカメラ回転量へ変換します。カメラ側の基準速度へ掛ける倍率を返すため、
    /// 端末の解像度に依存しない一定の操作感になります。
    /// </summary>
    /// <param name="dragDelta">ドラッグ差分（パネル座標）。</param>
    /// <param name="sensitivity">設定画面の感度倍率。</param>
    /// <param name="pixelsPerDegree">1 度あたりのドラッグ量。</param>
    /// <returns>カメラの yaw/pitch へ渡す回転量。</returns>
    public static Vector2 ResolveLookDelta(Vector2 dragDelta, float sensitivity, float pixelsPerDegree = 1f)
    {
        if (dragDelta.sqrMagnitude <= 0f)
            return Vector2.zero;

        float scale = Mathf.Max(0.01f, pixelsPerDegree) * Mathf.Max(0f, sensitivity);
        return dragDelta / scale;
    }

    /// <summary>
    /// 画面全体とセーフエリアから、正規化した余白を求めます。画面外の値は 0 に丸めます。
    /// </summary>
    /// <param name="screen">画面全体の矩形。</param>
    /// <param name="safeArea">セーフエリアの矩形。</param>
    /// <returns>正規化された余白。</returns>
    public static SafeAreaInset ComputeSafeAreaInset(Rect screen, Rect safeArea)
    {
        if (screen.width <= 0f || screen.height <= 0f)
            return default;

        float left = Mathf.Clamp01((safeArea.xMin - screen.xMin) / screen.width);
        float right = Mathf.Clamp01((screen.xMax - safeArea.xMax) / screen.width);
        float bottom = Mathf.Clamp01((safeArea.yMin - screen.yMin) / screen.height);
        float top = Mathf.Clamp01((screen.yMax - safeArea.yMax) / screen.height);
        return new SafeAreaInset(left, top, right, bottom);
    }

    /// <summary>セーフエリアを考慮した画面矩形（パネル座標系）を返します。</summary>
    public static Rect ApplySafeArea(Rect panelRect, SafeAreaInset inset)
    {
        float x = panelRect.x + panelRect.width * inset.Left;
        float y = panelRect.y + panelRect.height * inset.Top;
        float width = panelRect.width * Mathf.Max(0f, 1f - inset.Left - inset.Right);
        float height = panelRect.height * Mathf.Max(0f, 1f - inset.Top - inset.Bottom);
        return new Rect(x, y, width, height);
    }
}
