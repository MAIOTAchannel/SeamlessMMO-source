using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>ショップ購入行の表示値。</summary>
public readonly struct FrostShopBuyRowState
{
    public readonly string ItemId;
    public readonly string Title;
    public readonly string SubText;
    public readonly string PriceText;

    public FrostShopBuyRowState(string itemId, string title, string subText, string priceText)
    {
        ItemId = itemId;
        Title = title;
        SubText = subText;
        PriceText = priceText;
    }
}

/// <summary>ショップ売却行の表示値。</summary>
public readonly struct FrostShopSellRowState
{
    public readonly int SlotIndex;
    public readonly string Title;
    public readonly string PriceText;

    public FrostShopSellRowState(int slotIndex, string title, string priceText)
    {
        SlotIndex = slotIndex;
        Title = title;
        PriceText = priceText;
    }
}

/// <summary>合成レシピ行の表示値。</summary>
public readonly struct FrostCraftRecipeRowState
{
    public readonly string RecipeId;
    public readonly string Title;
    public readonly string DetailText;

    public FrostCraftRecipeRowState(string recipeId, string title, string detailText)
    {
        RecipeId = recipeId;
        Title = title;
        DetailText = detailText;
    }
}

/// <summary>ショップ・合成画面の表示値を作る。UnityEngine に依存しない。</summary>
public static class FrostShopViewModel
{
    /// <summary>購入可能な商品行を作る。</summary>
    public static List<FrostShopBuyRowState> BuildBuyRows(IReadOnlyList<ClientShopEntryView> entries)
    {
        var result = new List<FrostShopBuyRowState>(entries?.Count ?? 0);
        if (entries == null)
            return result;

        for (int i = 0; i < entries.Count; i++)
        {
            ClientShopEntryView entry = entries[i];
            if (entry == null || !entry.CanPurchase)
                continue;

            string sub = InventoryListViewModel.CategoryLabel(entry.Category);
            if (entry.FlatDefense > 0)
                sub += $"　防御 {entry.FlatDefense}";
            result.Add(new FrostShopBuyRowState(
                entry.ItemId,
                string.IsNullOrEmpty(entry.Name) ? entry.ItemId : entry.Name,
                sub,
                string.Format(CultureInfo.InvariantCulture, "{0:N0} G", entry.BuyPrice)));
        }

        return result;
    }

    /// <summary>売却可能な所持品行を作る。</summary>
    public static List<FrostShopSellRowState> BuildSellRows(
        IReadOnlyList<ClientInventorySlotView> slots,
        IReadOnlyList<ClientItemDisplayView> catalog,
        IReadOnlyList<ClientShopEntryView> shopEntries)
    {
        IReadOnlyList<InventoryListEntry> inventoryEntries = InventoryListViewModel.Build(
            slots ?? Array.Empty<ClientInventorySlotView>(),
            catalog,
            InventoryFilter.All,
            InventorySortField.Slot,
            ascending: true);

        var sellPriceByItem = new Dictionary<string, int>(StringComparer.Ordinal);
        if (shopEntries != null)
        {
            for (int i = 0; i < shopEntries.Count; i++)
            {
                ClientShopEntryView entry = shopEntries[i];
                if (entry != null && !string.IsNullOrEmpty(entry.ItemId))
                    sellPriceByItem[entry.ItemId] = entry.SellPrice;
            }
        }

        var result = new List<FrostShopSellRowState>();
        for (int i = 0; i < inventoryEntries.Count; i++)
        {
            InventoryListEntry inv = inventoryEntries[i];
            if (inv.IsEmpty)
                continue;

            sellPriceByItem.TryGetValue(inv.ItemId, out int sellPrice);
            result.Add(new FrostShopSellRowState(
                inv.SlotIndex,
                $"{inv.Name} x{inv.Count}",
                string.Format(CultureInfo.InvariantCulture, "売却 {0:N0} G", sellPrice)));
        }

        return result;
    }

    /// <summary>合成レシピ行を作る。</summary>
    public static List<FrostCraftRecipeRowState> BuildCraftRows(
        IReadOnlyList<ClientRecipeView> recipes,
        Func<string, ClientItemDisplayView> displayResolver,
        Func<string, int> ownedCountResolver,
        int equippedBodyDefense,
        string filterRecipeId = null)
    {
        var result = new List<FrostCraftRecipeRowState>(recipes?.Count ?? 0);
        if (recipes == null)
            return result;

        var sb = new StringBuilder();
        for (int i = 0; i < recipes.Count; i++)
        {
            ClientRecipeView recipe = recipes[i];
            if (recipe == null)
                continue;

            if (!string.IsNullOrEmpty(filterRecipeId) &&
                !string.Equals(recipe.RecipeId, filterRecipeId, StringComparison.Ordinal))
                continue;

            ClientItemDisplayView resultDef = displayResolver?.Invoke(recipe.ResultItemId);
            string resultName = !string.IsNullOrEmpty(resultDef?.Name) ? resultDef.Name : recipe.ResultItemId;
            string title = $"{recipe.Name} → {resultName} x{recipe.ResultCount}";

            sb.Clear();
            for (int j = 0; j < recipe.Ingredients.Count; j++)
            {
                ClientRecipeIngredientView ing = recipe.Ingredients[j];
                if (j > 0)
                    sb.Append("　");
                ClientItemDisplayView ingDef = displayResolver?.Invoke(ing.ItemId);
                string ingName = !string.IsNullOrEmpty(ingDef?.Name) ? ingDef.Name : ing.ItemId;
                int owned = ownedCountResolver != null ? ownedCountResolver(ing.ItemId) : 0;
                sb.Append(ingName).Append(' ').Append(owned).Append('/').Append(ing.Count);
            }

            if (resultDef != null && resultDef.FlatDefense > 0)
            {
                if (sb.Length > 0)
                    sb.Append('\n');
                sb.Append("防御 ").Append(equippedBodyDefense).Append(" → ").Append(resultDef.FlatDefense);
            }

            result.Add(new FrostCraftRecipeRowState(recipe.RecipeId, title, sb.ToString()));
        }

        return result;
    }
}
