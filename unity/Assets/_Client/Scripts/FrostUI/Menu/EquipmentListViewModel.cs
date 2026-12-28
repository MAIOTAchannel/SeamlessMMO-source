using System;
using System.Collections.Generic;

/// <summary>
/// キャラクター画面で使う、装備部位ごとの表示用データです。
/// サーバーから届いたインベントリとカタログを読むだけで、装備状態を変更しません。
/// </summary>
public sealed class EquipmentSlotListViewModel
{
    public EquipmentSlotListViewModel(
        ClientEquipmentSlot slot,
        string equippedItemId,
        string equippedDisplayName,
        IReadOnlyList<EquipmentCandidateViewModel> candidates)
    {
        Slot = slot;
        EquippedItemId = equippedItemId ?? string.Empty;
        EquippedDisplayName = equippedDisplayName ?? string.Empty;
        Candidates = candidates ?? Array.Empty<EquipmentCandidateViewModel>();
    }

    /// <summary>表示対象の装備部位。</summary>
    public ClientEquipmentSlot Slot { get; }

    /// <summary>サーバー配信済みの装備アイテム ID。未装備は空文字。</summary>
    public string EquippedItemId { get; }

    /// <summary>カタログ名が分かる場合はその名称、そうでなければアイテム ID。</summary>
    public string EquippedDisplayName { get; }

    /// <summary>この部位へ装備できる、所持枠ごとの候補。</summary>
    public IReadOnlyList<EquipmentCandidateViewModel> Candidates { get; }
}

/// <summary>装備候補 1 件の、UI に必要な最小データです。</summary>
public sealed class EquipmentCandidateViewModel
{
    public EquipmentCandidateViewModel(int inventorySlotIndex, string itemId, string displayName, long count, int flatDefense = 0)
    {
        InventorySlotIndex = inventorySlotIndex;
        ItemId = itemId ?? string.Empty;
        DisplayName = displayName ?? string.Empty;
        Count = count;
        FlatDefense = flatDefense;
    }

    /// <summary><see cref="ClientInventorySystem.RequestEquip"/> へ渡す所持枠番号。</summary>
    public int InventorySlotIndex { get; }

    public string ItemId { get; }

    public string DisplayName { get; }

    public long Count { get; }

    public int FlatDefense { get; }
}

/// <summary>
/// インベントリとカタログを、部位別の装備候補リストへ変換します。
/// Unity の状態やネットワークへ依存しないため、フィルタ規則を単体テストできます。
/// </summary>
public static class EquipmentListViewModel
{
    private static readonly ClientEquipmentSlot[] DisplaySlots =
    {
        ClientEquipmentSlot.Weapon,
        ClientEquipmentSlot.Head,
        ClientEquipmentSlot.Body,
    };

    /// <summary>武器・頭・胴の表示モデルを順番どおり作成します。</summary>
    public static IReadOnlyList<EquipmentSlotListViewModel> BuildAll(
        IReadOnlyList<ClientInventorySlotView> inventorySlots,
        IReadOnlyList<ClientItemDisplayView> catalog,
        Func<ClientEquipmentSlot, string> equippedItemIdResolver)
    {
        var result = new List<EquipmentSlotListViewModel>(DisplaySlots.Length);
        for (int i = 0; i < DisplaySlots.Length; i++)
        {
            ClientEquipmentSlot slot = DisplaySlots[i];
            string equippedItemId = equippedItemIdResolver != null ? equippedItemIdResolver(slot) : string.Empty;
            result.Add(Build(slot, equippedItemId, inventorySlots, catalog));
        }

        return result;
    }

    /// <summary>指定部位の現在装備と、所持中の装備候補だけを抽出します。</summary>
    public static EquipmentSlotListViewModel Build(
        ClientEquipmentSlot slot,
        string equippedItemId,
        IReadOnlyList<ClientInventorySlotView> inventorySlots,
        IReadOnlyList<ClientItemDisplayView> catalog)
    {
        var candidates = new List<EquipmentCandidateViewModel>();

        if (inventorySlots != null)
        {
            for (int index = 0; index < inventorySlots.Count; index++)
            {
                ClientInventorySlotView inventorySlot = inventorySlots[index];
                if (inventorySlot == null || inventorySlot.IsEmpty)
                    continue;

                ClientItemDisplayView item = FindCatalogEntry(inventorySlot.ItemId, catalog);
                if (item == null ||
                    item.Category != ClientItemCategory.Equipment ||
                    !item.EquipSlot.HasValue ||
                    item.EquipSlot.Value != slot)
                {
                    continue;
                }

                candidates.Add(new EquipmentCandidateViewModel(
                    inventorySlot.SlotIndex,
                    inventorySlot.ItemId,
                    DisplayName(item, inventorySlot.ItemId),
                    inventorySlot.Count,
                    item.FlatDefense));
            }
        }

        ClientItemDisplayView equippedItem = FindCatalogEntry(equippedItemId, catalog);
        return new EquipmentSlotListViewModel(
            slot,
            equippedItemId,
            DisplayName(equippedItem, equippedItemId),
            candidates);
    }

    private static ClientItemDisplayView FindCatalogEntry(string itemId, IReadOnlyList<ClientItemDisplayView> catalog)
    {
        if (string.IsNullOrEmpty(itemId) || catalog == null)
            return null;

        for (int index = 0; index < catalog.Count; index++)
        {
            ClientItemDisplayView item = catalog[index];
            if (item != null && item.ItemId == itemId)
                return item;
        }

        return null;
    }

    private static string DisplayName(ClientItemDisplayView item, string fallbackItemId)
        => item != null && !string.IsNullOrEmpty(item.Name) ? item.Name : fallbackItemId ?? string.Empty;
}
