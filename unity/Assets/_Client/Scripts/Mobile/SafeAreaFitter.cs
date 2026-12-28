using UnityEngine;

/// <summary>
/// 画面のセーフエリア（ノッチ・角丸・ホームバー）に合わせて、この RectTransform の領域を追従させます。
/// uGUI の ScreenSpaceOverlay キャンバス直下に置き、HUD などの内容をこの子にぶら下げて使います。
/// セーフエリアが画面全体と同じ環境（デスクトップなど）では余白が 0 なので、見た目は変わりません。
/// 回転・折りたたみ端末のサイズ変更には、毎フレームの比較だけで追従します。
/// </summary>
public sealed class SafeAreaFitter : MonoBehaviour
{
    private Rect _lastSafeArea;
    private Vector2Int _lastScreen;

    /// <summary>
    /// <paramref name="parent"/> の子としてセーフエリア領域を作ります。内容はこの戻り値の子にしてください。
    /// </summary>
    public static RectTransform Create(Transform parent)
    {
        var go = new GameObject("SafeArea", typeof(RectTransform), typeof(SafeAreaFitter));
        go.transform.SetParent(parent, worldPositionStays: false);
        return (RectTransform)go.transform;
    }

    private void OnEnable() => Apply(force: true);

    private void Update() => Apply(force: false);

    private void Apply(bool force)
    {
        Rect safe = Screen.safeArea;
        var size = new Vector2Int(Screen.width, Screen.height);
        if (!force && safe == _lastSafeArea && size == _lastScreen)
            return;

        _lastSafeArea = safe;
        _lastScreen = size;

        var inset = MobileTouchMath.ComputeSafeAreaInset(new Rect(0f, 0f, size.x, size.y), safe);
        var rect = (RectTransform)transform;
        rect.anchorMin = new Vector2(inset.Left, inset.Bottom);
        rect.anchorMax = new Vector2(1f - inset.Right, 1f - inset.Top);
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }
}
