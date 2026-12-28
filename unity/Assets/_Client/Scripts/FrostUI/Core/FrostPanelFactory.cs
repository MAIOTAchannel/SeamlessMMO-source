using UnityEngine;
using UnityEngine.UIElements;

/// <summary>Frost UI が使う PanelSettings をランタイムで生成する。</summary>
public static class FrostPanelFactory
{
    /// <summary>パネルの描画順。</summary>
    public const int SortingOrder = 100;

    /// <summary>基準解像度。</summary>
    public static readonly Vector2Int ReferenceResolution = new(1920, 1080);

    private const string ThemeResourcePath = "FrostUI/FrostTheme";

    /// <summary>1920×1080 基準で拡縮する PanelSettings を作成する。</summary>
    /// <param name="name">生成するアセットの名前。</param>
    /// <param name="sortingOrder">描画順。</param>
    /// <returns>作成した PanelSettings。呼び出し側が破棄する。</returns>
    public static PanelSettings CreatePanelSettings(string name, int sortingOrder = SortingOrder)
    {
        var settings = ScriptableObject.CreateInstance<PanelSettings>();
        settings.name = name;
        settings.hideFlags = HideFlags.DontSave;
        settings.scaleMode = PanelScaleMode.ScaleWithScreenSize;
        settings.referenceResolution = ReferenceResolution;
        settings.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
        settings.match = 0.5f;
        settings.sortingOrder = sortingOrder;
        settings.themeStyleSheet = Resources.Load<ThemeStyleSheet>(ThemeResourcePath);
        if (settings.themeStyleSheet == null)
            Debug.LogError("Frost UI のテーマを読み込めませんでした。");

        return settings;
    }

    /// <summary>実行中か EditMode かに応じて Unity オブジェクトを破棄する。</summary>
    public static void DestroyRuntimeObject(Object target)
    {
        if (target == null)
            return;

        if (Application.isPlaying)
            Object.Destroy(target);
        else
            Object.DestroyImmediate(target);
    }
}
