using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>バッグの分類タブ。</summary>
public enum InventoryFilter
{
    All,
    Consumable,
    Equipment,
    Material,
}

/// <summary>バッグ一覧で選べる並び替え列。</summary>
public enum InventorySortField
{
    Slot,
    Name,
    Count,
    Category,
}

/// <summary>描画用にカタログ情報を結合した所持品 1 行。</summary>
public sealed class InventoryListEntry
{
    public int SlotIndex { get; set; }
    public string ItemId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long Count { get; set; }
    public ClientItemCategory? Category { get; set; }
    public bool IsEmpty => string.IsNullOrEmpty(ItemId);
}

/// <summary>
/// 同一 ItemId の物理スロットを集約した、バッグ専用の表示行。
/// 操作は <see cref="PrimarySlotIndex"/> を使い、サーバーの既存スロット要求へ戻す。
/// </summary>
public sealed class GroupedInventoryListEntry
{
    public string ItemId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ClientItemCategory? Category { get; set; }
    public long TotalCount { get; set; }
    public int MaxStack { get; set; }
    public int StackCount { get; set; }
    public int PrimarySlotIndex { get; set; } = int.MaxValue;
}

/// <summary>
/// バッグのフィルタリングと安定ソートを担う、Unity に依存しない表示モデル。
/// サーバー配信済みのスロットとカタログを読むだけで、所持品状態は変更しない。
/// </summary>
public static class InventoryListViewModel
{
    /// <summary>
    /// 同一アイテムを 1 行にまとめたバッグ表示用の一覧を作る。
    /// 空きスロットは常に除外し、個数とスタック数は全物理スロットを合算する。
    /// </summary>
    public static IReadOnlyList<GroupedInventoryListEntry> BuildGrouped(
        IReadOnlyList<ClientInventorySlotView> slots,
        IReadOnlyList<ClientItemDisplayView> catalog,
        InventoryFilter filter,
        InventorySortField sortField,
        bool ascending)
    {
        var catalogById = BuildCatalogIndex(catalog);
        var groupedByItemId = new Dictionary<string, GroupedInventoryListEntry>(StringComparer.Ordinal);

        foreach (ClientInventorySlotView slot in slots)
        {
            if (slot.IsEmpty)
                continue;

            if (!groupedByItemId.TryGetValue(slot.ItemId, out GroupedInventoryListEntry entry))
            {
                catalogById.TryGetValue(slot.ItemId, out ClientItemDisplayView definition);
                entry = new GroupedInventoryListEntry
                {
                    ItemId = slot.ItemId,
                    Name = string.IsNullOrEmpty(definition?.Name) ? slot.ItemId : definition.Name,
                    Category = definition?.Category,
                    MaxStack = definition != null && definition.MaxStack > 0 ? definition.MaxStack : 1,
                    PrimarySlotIndex = slot.SlotIndex,
                };
                groupedByItemId.Add(slot.ItemId, entry);
            }

            entry.TotalCount += slot.Count;
            entry.StackCount++;
            entry.PrimarySlotIndex = Math.Min(entry.PrimarySlotIndex, slot.SlotIndex);
        }

        IEnumerable<GroupedInventoryListEntry> filtered = groupedByItemId.Values.Where(entry =>
            filter == InventoryFilter.All || entry.Category == ToCategory(filter));
        return SortGrouped(filtered, sortField, ascending).ToList();
    }

    public static IReadOnlyList<InventoryListEntry> Build(
        IReadOnlyList<ClientInventorySlotView> slots,
        IReadOnlyList<ClientItemDisplayView> catalog,
        InventoryFilter filter,
        InventorySortField sortField,
        bool ascending)
    {
        Dictionary<string, ClientItemDisplayView> catalogById = BuildCatalogIndex(catalog);

        var entries = new List<InventoryListEntry>(slots.Count);
        foreach (ClientInventorySlotView slot in slots)
        {
            catalogById.TryGetValue(slot.ItemId ?? string.Empty, out ClientItemDisplayView definition);
            var entry = new InventoryListEntry
            {
                SlotIndex = slot.SlotIndex,
                ItemId = slot.ItemId ?? string.Empty,
                Name = slot.IsEmpty ? string.Empty : string.IsNullOrEmpty(definition?.Name) ? slot.ItemId : definition.Name,
                Count = slot.Count,
                Category = definition?.Category,
            };

            // 「すべて」だけは空き枠を含める。分類タブは実際に所持している物だけ。
            if (filter == InventoryFilter.All ||
                (!entry.IsEmpty && entry.Category == ToCategory(filter)))
                entries.Add(entry);
        }

        IOrderedEnumerable<InventoryListEntry> ordered = sortField switch
        {
            InventorySortField.Name => entries.OrderBy(entry => entry.IsEmpty).ThenBy(entry => entry.Name, StringComparer.CurrentCulture),
            InventorySortField.Count => entries.OrderBy(entry => entry.IsEmpty).ThenBy(entry => entry.Count),
            InventorySortField.Category => entries.OrderBy(entry => entry.IsEmpty).ThenBy(entry => entry.Category),
            _ => entries.OrderBy(entry => entry.SlotIndex),
        };

        // 同値時は必ず元スロット順。配信順や Dictionary の順に依存しない安定した表示にする。
        IEnumerable<InventoryListEntry> stable = sortField == InventorySortField.Slot
            ? ordered
            : ordered.ThenBy(entry => entry.SlotIndex);
        if (!ascending)
        {
            // 降順でも空き枠は末尾へ固定し、同値のスロット順は昇順のまま維持する。
            stable = stable.OrderBy(entry => entry.IsEmpty).ThenByDescending(SortValue(sortField)).ThenBy(entry => entry.SlotIndex);
        }

        return stable.ToList();
    }

    public static string CategoryLabel(ClientItemCategory? category) => category switch
    {
        ClientItemCategory.Consumable => "消耗品",
        ClientItemCategory.Equipment => "装備",
        ClientItemCategory.Material => "素材",
        _ => "未分類",
    };

    private static ClientItemCategory? ToCategory(InventoryFilter filter) => filter switch
    {
        InventoryFilter.Consumable => ClientItemCategory.Consumable,
        InventoryFilter.Equipment => ClientItemCategory.Equipment,
        InventoryFilter.Material => ClientItemCategory.Material,
        _ => null,
    };

    private static Func<InventoryListEntry, IComparable> SortValue(InventorySortField field) => field switch
    {
        InventorySortField.Name => entry => entry.Name,
        InventorySortField.Count => entry => entry.Count,
        InventorySortField.Category => entry => (int?)entry.Category ?? int.MaxValue,
        _ => entry => entry.SlotIndex,
    };

    private static Dictionary<string, ClientItemDisplayView> BuildCatalogIndex(IReadOnlyList<ClientItemDisplayView> catalog)
    {
        var catalogById = new Dictionary<string, ClientItemDisplayView>(StringComparer.Ordinal);
        if (catalog == null)
            return catalogById;
        foreach (ClientItemDisplayView item in catalog)
            if (!string.IsNullOrEmpty(item.ItemId))
                catalogById[item.ItemId] = item;
        return catalogById;
    }

    private static IOrderedEnumerable<GroupedInventoryListEntry> SortGrouped(
        IEnumerable<GroupedInventoryListEntry> entries,
        InventorySortField sortField,
        bool ascending)
    {
        return sortField switch
        {
            InventorySortField.Count => ascending
                ? entries.OrderBy(entry => entry.TotalCount).ThenBy(entry => entry.PrimarySlotIndex)
                : entries.OrderByDescending(entry => entry.TotalCount).ThenBy(entry => entry.PrimarySlotIndex),
            InventorySortField.Category => ascending
                ? entries.OrderBy(entry => entry.Category).ThenBy(entry => entry.PrimarySlotIndex)
                : entries.OrderByDescending(entry => entry.Category).ThenBy(entry => entry.PrimarySlotIndex),
            _ => ascending
                ? entries.OrderBy(entry => entry.Name, StringComparer.CurrentCulture).ThenBy(entry => entry.PrimarySlotIndex)
                : entries.OrderByDescending(entry => entry.Name, StringComparer.CurrentCulture).ThenBy(entry => entry.PrimarySlotIndex),
        };
    }
}
