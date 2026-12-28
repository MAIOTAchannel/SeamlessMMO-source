using System;
using System.Collections.Generic;

/// <summary>バッグ格子 1 マス分の表示値。</summary>
public readonly struct FrostBagTileState
{
    public readonly string ItemId;
    public readonly string Name;
    public readonly string IconKey;
    public readonly long TotalCount;
    public readonly int MaxStack;
    public readonly int StackCount;
    public readonly int PrimarySlotIndex;
    public readonly ClientItemCategory? Category;
    public readonly ClientEquipmentSlot? EquipSlot;
    public readonly int FlatDefense;
    public readonly bool IsEquipped;
    public readonly FrostItemCategory TileCategory;

    public FrostBagTileState(
        string itemId,
        string name,
        string iconKey,
        long totalCount,
        int maxStack,
        int stackCount,
        int primarySlotIndex,
        ClientItemCategory? category,
        ClientEquipmentSlot? equipSlot,
        int flatDefense,
        bool isEquipped,
        FrostItemCategory tileCategory)
    {
        ItemId = itemId ?? string.Empty;
        Name = name ?? string.Empty;
        IconKey = iconKey ?? string.Empty;
        TotalCount = totalCount;
        MaxStack = maxStack;
        StackCount = stackCount;
        PrimarySlotIndex = primarySlotIndex;
        Category = category;
        EquipSlot = equipSlot;
        FlatDefense = flatDefense;
        IsEquipped = isEquipped;
        TileCategory = tileCategory;
    }
}

/// <summary>バッグ詳細欄の表示値。</summary>
public readonly struct FrostBagDetailState
{
    public readonly bool HasSelection;
    public readonly string Name;
    public readonly string CategoryAndSlotText;
    public readonly string DefenseDiffText;
    public readonly int DefenseDelta;
    public readonly string StackText;
    public readonly string CurrentEquippedText;
    public readonly string PrimaryActionLabel;
    public readonly bool PrimaryActionEnabled;
    public readonly string LeftOverlayDiffText;

    public FrostBagDetailState(
        bool hasSelection,
        string name,
        string categoryAndSlotText,
        string defenseDiffText,
        int defenseDelta,
        string stackText,
        string currentEquippedText,
        string primaryActionLabel,
        bool primaryActionEnabled,
        string leftOverlayDiffText)
    {
        HasSelection = hasSelection;
        Name = name ?? string.Empty;
        CategoryAndSlotText = categoryAndSlotText ?? string.Empty;
        DefenseDiffText = defenseDiffText ?? string.Empty;
        DefenseDelta = defenseDelta;
        StackText = stackText ?? string.Empty;
        CurrentEquippedText = currentEquippedText ?? string.Empty;
        PrimaryActionLabel = primaryActionLabel ?? string.Empty;
        PrimaryActionEnabled = primaryActionEnabled;
        LeftOverlayDiffText = leftOverlayDiffText ?? string.Empty;
    }
}

/// <summary>バッグ画面の表示値を作る。UnityEngine に依存しない。</summary>
public static class FrostBagViewModel
{
    /// <summary>1 行あたりのアイコン列数。</summary>
    public const int GridColumns = 6;

    /// <summary>所持品を分類・並び替えし、タイル一覧へ変換する。</summary>
    public static List<FrostBagTileState> BuildTiles(
        IReadOnlyList<ClientInventorySlotView> slots,
        IReadOnlyList<ClientItemDisplayView> catalog,
        InventoryFilter filter,
        InventorySortField sortField,
        bool ascending,
        Func<ClientEquipmentSlot, string> equippedResolver)
    {
        IReadOnlyList<GroupedInventoryListEntry> grouped = InventoryListViewModel.BuildGrouped(
            slots ?? Array.Empty<ClientInventorySlotView>(),
            catalog,
            filter,
            sortField,
            ascending);

        var catalogById = new Dictionary<string, ClientItemDisplayView>(StringComparer.Ordinal);
        if (catalog != null)
        {
            for (int i = 0; i < catalog.Count; i++)
            {
                ClientItemDisplayView item = catalog[i];
                if (item != null && !string.IsNullOrEmpty(item.ItemId))
                    catalogById[item.ItemId] = item;
            }
        }

        var result = new List<FrostBagTileState>(grouped.Count);
        for (int i = 0; i < grouped.Count; i++)
        {
            GroupedInventoryListEntry entry = grouped[i];
            catalogById.TryGetValue(entry.ItemId, out ClientItemDisplayView def);
            ClientEquipmentSlot? equipSlot = def?.EquipSlot;
            bool isEquipped = equipSlot.HasValue && equippedResolver != null &&
                              string.Equals(equippedResolver(equipSlot.Value), entry.ItemId, StringComparison.Ordinal);
            string iconKey = FrostItemIcons.ResolveIconKey(entry.ItemId, entry.Category, equipSlot);
            result.Add(new FrostBagTileState(
                entry.ItemId,
                entry.Name,
                iconKey,
                entry.TotalCount,
                entry.MaxStack,
                entry.StackCount,
                entry.PrimarySlotIndex,
                entry.Category,
                equipSlot,
                def?.FlatDefense ?? 0,
                isEquipped,
                ToTileCategory(entry.Category)));
        }

        return result;
    }

    /// <summary>選択中タイルの詳細欄とアバター横の防御比較表示を作る。</summary>
    public static FrostBagDetailState BuildDetail(
        FrostBagTileState? selected,
        IReadOnlyList<ClientItemDisplayView> catalog,
        Func<ClientEquipmentSlot, string> equippedIdResolver,
        Func<ClientEquipmentSlot, int> equippedDefenseResolver,
        bool adventureEquipAllowed = true)
    {
        if (!selected.HasValue)
        {
            return new FrostBagDetailState(
                hasSelection: false,
                name: FrostText.BagSelectPrompt,
                categoryAndSlotText: string.Empty,
                defenseDiffText: string.Empty,
                defenseDelta: 0,
                stackText: string.Empty,
                currentEquippedText: string.Empty,
                primaryActionLabel: FrostText.BagSelectPrompt,
                primaryActionEnabled: false,
                leftOverlayDiffText: string.Empty);
        }

        FrostBagTileState tile = selected.Value;
        bool equipable = tile.Category == ClientItemCategory.Equipment && tile.EquipSlot.HasValue;
        string categoryText = InventoryListViewModel.CategoryLabel(tile.Category);
        string categoryAndSlot = equipable
            ? $"{categoryText}（{FrostCharacterViewModel.SlotLabel(tile.EquipSlot.Value)}）"
            : categoryText;

        string defenseDiff = string.Empty;
        string leftOverlayDiff = string.Empty;
        int delta = 0;
        string currentEquippedText = string.Empty;

        if (equipable)
        {
            ClientEquipmentSlot slot = tile.EquipSlot.Value;
            string equippedId = equippedIdResolver != null ? equippedIdResolver(slot) : string.Empty;
            int currentDef = !string.IsNullOrEmpty(equippedId) && equippedDefenseResolver != null
                ? equippedDefenseResolver(slot)
                : 0;
            delta = tile.FlatDefense - currentDef;
            defenseDiff = FrostCharacterViewModel.FormatDefenseDiff(slot, currentDef, tile.FlatDefense);
            if (!string.IsNullOrEmpty(defenseDiff))
                leftOverlayDiff = defenseDiff;

            string equippedName = ResolveDisplayName(equippedId, catalog);
            currentEquippedText = string.IsNullOrEmpty(equippedId)
                ? $"現在の装備: {FrostText.EquipNone}"
                : $"現在の装備: {equippedName}";
        }

        string stackText = $"所持 {tile.TotalCount}（最大{tile.MaxStack}/スタック・{tile.StackCount}スタック使用）";
        string actionLabel = equipable ? FrostText.BagActionEquip : FrostText.BagActionUse;
        bool actionEnabled = !equipable || adventureEquipAllowed;

        return new FrostBagDetailState(
            hasSelection: true,
            name: tile.Name,
            categoryAndSlotText: categoryAndSlot,
            defenseDiffText: defenseDiff,
            defenseDelta: delta,
            stackText: stackText,
            currentEquippedText: currentEquippedText,
            primaryActionLabel: actionLabel,
            primaryActionEnabled: actionEnabled,
            leftOverlayDiffText: leftOverlayDiff);
    }

    /// <summary>分類からタイルの配色種別へ変換する。</summary>
    public static FrostItemCategory ToTileCategory(ClientItemCategory? category) => category switch
    {
        ClientItemCategory.Consumable => FrostItemCategory.Consumable,
        ClientItemCategory.Material => FrostItemCategory.Material,
        _ => FrostItemCategory.Equipment,
    };

    private static string ResolveDisplayName(string itemId, IReadOnlyList<ClientItemDisplayView> catalog)
    {
        if (string.IsNullOrEmpty(itemId))
            return string.Empty;

        if (catalog != null)
        {
            for (int i = 0; i < catalog.Count; i++)
            {
                if (catalog[i] != null && string.Equals(catalog[i].ItemId, itemId, StringComparison.Ordinal))
                    return string.IsNullOrEmpty(catalog[i].Name) ? itemId : catalog[i].Name;
            }
        }

        return itemId;
    }
}
