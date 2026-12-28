using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// アイコン名から Resources 上のテクスチャを引く。アイテム ID からアイコン名への対応は別タスクで足す。
/// 見つからないときは <see langword="false"/> を返し、呼び出し側が漢字1文字で代替する。
/// </summary>
public static class FrostItemIcons
{
    private const string Folder = "FrostUI/Icons/";

    private static readonly Dictionary<string, string> Paths = new(System.StringComparer.Ordinal)
    {
        ["amulet"] = Folder + "amulet",
        ["boots"] = Folder + "boots",
        ["bow"] = Folder + "bow",
        ["cloakNew"] = Folder + "cloakNew",
        ["cloakOld"] = Folder + "cloakOld",
        ["crystal"] = Folder + "crystal",
        ["gauntlet"] = Folder + "gauntlet",
        ["helm"] = Folder + "helm",
        ["herb"] = Folder + "herb",
        ["hide"] = Folder + "hide",
        ["key"] = Folder + "key",
        ["ore"] = Folder + "ore",
        ["potionBlue"] = Folder + "potionBlue",
        ["potionRed"] = Folder + "potionRed",
        ["ring"] = Folder + "ring",
        ["scroll"] = Folder + "scroll",
        ["shield"] = Folder + "shield",
        ["slime_jelly"] = Folder + "slime_jelly",
        ["staff"] = Folder + "staff",
        ["sword"] = Folder + "sword",
    };

    private static readonly Dictionary<string, Texture2D> Cache = new(System.StringComparer.Ordinal);

    /// <summary>アイコンの Resources パスを返す。未登録なら <see langword="null"/>。</summary>
    public static string GetResourcePath(string iconKey)
    {
        return !string.IsNullOrEmpty(iconKey) && Paths.TryGetValue(iconKey, out string path) ? path : null;
    }

    /// <summary>アイコンのテクスチャを取得する。</summary>
    /// <param name="iconKey">アイコン名（ファイル名から拡張子を除いたもの）。</param>
    /// <param name="tex">見つかったテクスチャ。</param>
    /// <returns>見つかったとき true。</returns>
    public static bool TryGetIcon(string iconKey, out Texture2D tex)
    {
        tex = null;
        string path = GetResourcePath(iconKey);
        if (path == null)
            return false;

        if (!Cache.TryGetValue(iconKey, out tex) || tex == null)
        {
            tex = Resources.Load<Texture2D>(path);
            Cache[iconKey] = tex;
        }

        return tex != null;
    }

    /// <summary>アイテム ID・分類・部位から既知のアイコン名を解決する。一致しなければ空文字。</summary>
    public static string ResolveIconKey(string itemId, ClientItemCategory? category = null, ClientEquipmentSlot? slot = null)
    {
        if (!string.IsNullOrEmpty(itemId))
        {
            if (Paths.ContainsKey(itemId))
                return itemId;

            string lower = itemId.ToLowerInvariant();
            if (lower.Contains("bow")) return "bow";
            if (lower.Contains("staff") || lower.Contains("wand")) return "staff";
            if (lower.Contains("sword") || lower.Contains("blade") || lower.Contains("dagger") || lower.Contains("weapon")) return "sword";
            if (lower.Contains("shield")) return "shield";
            if (lower.Contains("helm") || lower.Contains("hat") || lower.Contains("hood") || lower.Contains("head")) return "helm";
            if (lower.Contains("armor_trail") || lower.Contains("cloak_new") || lower.Contains("tunic") || lower.Contains("armor")) return "cloakNew";
            if (lower.Contains("cloak") || lower.Contains("robe") || lower.Contains("coat")) return "cloakOld";
            if (lower.Contains("boot") || lower.Contains("shoe")) return "boots";
            if (lower.Contains("gauntlet") || lower.Contains("glove")) return "gauntlet";
            if (lower.Contains("ring")) return "ring";
            if (lower.Contains("amulet") || lower.Contains("neck")) return "amulet";
            if (lower.Contains("mana") || lower.Contains("mp") || lower.Contains("ether") || lower.Contains("blue")) return "potionBlue";
            if (lower.Contains("potion") || lower.Contains("elixir") || lower.Contains("heal")) return "potionRed";
            if (lower.Contains("herb") || lower.Contains("leaf") || lower.Contains("fiber")) return "herb";
            if (lower.Contains("ore") || lower.Contains("iron") || lower.Contains("stone")) return "ore";
            if (lower.Contains("crystal") || lower.Contains("gem")) return "crystal";
            if (lower.Contains("hide") || lower.Contains("leather") || lower.Contains("pelt") || lower.Contains("wood")) return "hide";
            if (lower.Contains("scroll") || lower.Contains("book")) return "scroll";
            if (lower.Contains("key")) return "key";
        }

        if (slot.HasValue)
        {
            return slot.Value switch
            {
                ClientEquipmentSlot.Weapon => "sword",
                ClientEquipmentSlot.Head => "helm",
                ClientEquipmentSlot.Body => "cloakNew",
                _ => string.Empty,
            };
        }

        if (category == ClientItemCategory.Consumable)
            return "potionRed";

        return string.Empty;
    }
}
