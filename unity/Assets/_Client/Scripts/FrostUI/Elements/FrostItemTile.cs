using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>アイテムの分類。タイルの色味を決める。</summary>
public enum FrostItemCategory
{
    /// <summary>装備。</summary>
    Equipment,

    /// <summary>消耗品。</summary>
    Consumable,

    /// <summary>素材。</summary>
    Material,
}

/// <summary>装備・アイテムの暗いタイル。アイコン、なければ品名の頭1文字を出す。</summary>
[UxmlElement]
public partial class FrostItemTile : VisualElement
{
    private readonly VisualElement _icon;
    private readonly Label _glyph;
    private readonly Label _count;
    private readonly Label _badge;

    /// <summary>タイルを作成する。</summary>
    public FrostItemTile()
    {
        AddToClassList("frost-tile");
        focusable = true;
        _icon = new VisualElement { name = "icon", pickingMode = PickingMode.Ignore };
        _icon.AddToClassList("frost-tile__icon");
        _glyph = new Label { name = "glyph", pickingMode = PickingMode.Ignore };
        _glyph.AddToClassList("frost-tile__glyph");
        _count = new Label { name = "count", pickingMode = PickingMode.Ignore };
        _count.AddToClassList("frost-tile__count");
        _badge = new Label(FrostText.EquippedBadge) { name = "badge", pickingMode = PickingMode.Ignore };
        _badge.AddToClassList("frost-tile__badge");
        Add(_icon);
        Add(_glyph);
        Add(_count);
        Add(_badge);
        SetEmpty();
    }

    /// <summary>空きマスにする。</summary>
    public void SetEmpty()
    {
        ApplyCategoryClass(null);
        EnableInClassList("frost-tile--empty", true);
        SetShown(_icon, false);
        SetShown(_glyph, false);
        SetShown(_count, false);
        SetShown(_badge, false);
    }

    /// <summary>品を表示する。</summary>
    /// <param name="itemName">品名。アイコンがないとき頭1文字を出す。</param>
    /// <param name="iconKey">アイコン名。</param>
    /// <param name="count">個数。1 以下は表示しない。</param>
    /// <param name="equipped">装備中なら E のバッジを出す。</param>
    /// <param name="category">分類。</param>
    public void SetItem(string itemName, string iconKey, int count, bool equipped, FrostItemCategory category)
    {
        EnableInClassList("frost-tile--empty", false);
        ApplyCategoryClass(category);
        bool hasIcon = FrostItemIcons.TryGetIcon(iconKey, out Texture2D texture);
        _icon.style.backgroundImage = hasIcon ? new StyleBackground(texture) : new StyleBackground(StyleKeyword.None);  // 画像は実行時に決まるため例外
        SetShown(_icon, hasIcon);
        _glyph.text = hasIcon ? string.Empty : FirstGlyph(itemName);
        SetShown(_glyph, !hasIcon);
        _count.text = count > 1 ? count.ToString(CultureInfo.InvariantCulture) : string.Empty;
        SetShown(_count, count > 1);
        SetShown(_badge, equipped);
    }

    /// <summary>選択状態を切り替える。</summary>
    public void SetSelected(bool selected) => EnableInClassList("frost-tile--selected", selected);

    /// <summary>品名の先頭1文字（サロゲートペアは1文字として扱う）。</summary>
    public static string FirstGlyph(string itemName)
    {
        if (string.IsNullOrEmpty(itemName))
            return string.Empty;

        return new StringInfo(itemName).SubstringByTextElements(0, 1);
    }

    /// <summary>分類に対応する USS クラス。装備は基本の色なので <see langword="null"/>。</summary>
    public static string CategoryClass(FrostItemCategory category) => category switch
    {
        FrostItemCategory.Consumable => "frost-tile--consumable",
        FrostItemCategory.Material => "frost-tile--material",
        _ => null,
    };

    private static void SetShown(VisualElement element, bool shown)
    {
        element.EnableInClassList("frost-hidden", !shown);
    }

    private void ApplyCategoryClass(FrostItemCategory? category)
    {
        RemoveFromClassList("frost-tile--consumable");
        RemoveFromClassList("frost-tile--material");
        string name = category.HasValue ? CategoryClass(category.Value) : null;
        if (name != null)
            AddToClassList(name);
    }
}
