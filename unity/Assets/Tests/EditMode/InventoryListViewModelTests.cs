using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

[TestFixture]
public class InventoryListViewModelTests
{
    private static readonly IReadOnlyList<ClientItemDisplayView> Catalog = new[]
    {
        new ClientItemDisplayView { ItemId = "potion", Name = "薬草", Category = ClientItemCategory.Consumable, MaxStack = 10 },
        new ClientItemDisplayView { ItemId = "sword", Name = "剣", Category = ClientItemCategory.Equipment, MaxStack = 1 },
        new ClientItemDisplayView { ItemId = "ore", Name = "鉄鉱石", Category = ClientItemCategory.Material, MaxStack = 20 },
    };

    [Test]
    public void All_IncludesEmptySlots()
    {
        IReadOnlyList<InventoryListEntry> entries = InventoryListViewModel.Build(
            Slots((0, "potion", 2), (1, "", 0), (2, "sword", 1)), Catalog,
            InventoryFilter.All, InventorySortField.Slot, ascending: true);

        Assert.That(entries.Count, Is.EqualTo(3));
        Assert.That(entries[1].IsEmpty, Is.True);
    }

    [Test]
    public void CategoryFilter_OnlyReturnsOwnedItemsOfThatCategory()
    {
        IReadOnlyList<InventoryListEntry> entries = InventoryListViewModel.Build(
            Slots((0, "potion", 2), (1, "", 0), (2, "sword", 1), (3, "ore", 4)), Catalog,
            InventoryFilter.Equipment, InventorySortField.Slot, ascending: true);

        Assert.That(entries.Count, Is.EqualTo(1));
        Assert.That(entries[0].ItemId, Is.EqualTo("sword"));
    }

    [Test]
    public void NameSort_UsesCatalogNameAndBreaksTiesBySlot()
    {
        var alphabeticCatalog = new[]
        {
            new ClientItemDisplayView { ItemId = "potion", Name = "alpha", Category = ClientItemCategory.Consumable },
            new ClientItemDisplayView { ItemId = "ore", Name = "zulu", Category = ClientItemCategory.Material },
        };
        IReadOnlyList<InventoryListEntry> entries = InventoryListViewModel.Build(
            Slots((4, "ore", 1), (2, "potion", 1), (1, "potion", 9)), alphabeticCatalog,
            InventoryFilter.All, InventorySortField.Name, ascending: true);

        Assert.That(entries[0].ItemId, Is.EqualTo("potion"));
        Assert.That(entries[0].SlotIndex, Is.EqualTo(1));
        Assert.That(entries[1].SlotIndex, Is.EqualTo(2));
        Assert.That(entries[2].ItemId, Is.EqualTo("ore"));
    }

    [Test]
    public void DescendingCount_StillKeepsEmptySlotsAtTheEnd()
    {
        IReadOnlyList<InventoryListEntry> entries = InventoryListViewModel.Build(
            Slots((0, "potion", 2), (1, "", 0), (2, "ore", 8)), Catalog,
            InventoryFilter.All, InventorySortField.Count, ascending: false);

        Assert.That(entries[0].ItemId, Is.EqualTo("ore"));
        Assert.That(entries[2].IsEmpty, Is.True);
    }

    [Test]
    public void Grouped_CombinesStacksAndUsesTheLowestSlotForActions()
    {
        IReadOnlyList<GroupedInventoryListEntry> entries = InventoryListViewModel.BuildGrouped(
            Slots((5, "potion", 4), (2, "potion", 6), (7, "sword", 1), (9, "", 0)), Catalog,
            InventoryFilter.All, InventorySortField.Name, ascending: true);

        Assert.That(entries.Count, Is.EqualTo(2));
        GroupedInventoryListEntry potion = entries.Single(entry => entry.ItemId == "potion");
        Assert.That(potion.Name, Is.EqualTo("薬草"));
        Assert.That(potion.TotalCount, Is.EqualTo(10));
        Assert.That(potion.MaxStack, Is.EqualTo(10));
        Assert.That(potion.StackCount, Is.EqualTo(2));
        Assert.That(potion.PrimarySlotIndex, Is.EqualTo(2));
    }

    [Test]
    public void Grouped_CategoryFilter_ExcludesOtherItemTypesAndEmptySlots()
    {
        IReadOnlyList<GroupedInventoryListEntry> entries = InventoryListViewModel.BuildGrouped(
            Slots((0, "potion", 2), (1, "ore", 4), (2, "ore", 3), (3, "", 0)), Catalog,
            InventoryFilter.Material, InventorySortField.Count, ascending: false);

        Assert.That(entries.Count, Is.EqualTo(1));
        Assert.That(entries[0].ItemId, Is.EqualTo("ore"));
        Assert.That(entries[0].TotalCount, Is.EqualTo(7));
        Assert.That(entries[0].StackCount, Is.EqualTo(2));
    }

    private static IReadOnlyList<ClientInventorySlotView> Slots(params (int slot, string item, int count)[] values)
    {
        var slots = new List<ClientInventorySlotView>();
        foreach ((int slot, string item, int count) in values)
            slots.Add(new ClientInventorySlotView { SlotIndex = slot, ItemId = item, Count = count });
        return slots;
    }
}
