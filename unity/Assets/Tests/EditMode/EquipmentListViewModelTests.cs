using System.Collections.Generic;
using NUnit.Framework;

/// <summary>部位別装備候補の純粋な抽出規則を固定します。</summary>
[TestFixture]
public class EquipmentListViewModelTests
{
    [Test]
    public void Build_FiltersToTheTargetEquipmentSlotAndKeepsInventorySlotIndex()
    {
        var inventory = new List<ClientInventorySlotView>
        {
            new() { SlotIndex = 2, ItemId = "sword_basic", Count = 1 },
            new() { SlotIndex = 4, ItemId = "helmet_basic", Count = 1 },
            new() { SlotIndex = 7, ItemId = "potion_small", Count = 3 },
            new() { SlotIndex = 9, ItemId = "unknown_equipment", Count = 1 },
        };
        var catalog = new List<ClientItemDisplayView>
        {
            Equipment("sword_basic", "訓練用の剣", ClientEquipmentSlot.Weapon),
            Equipment("helmet_basic", "革の帽子", ClientEquipmentSlot.Head),
            new() { ItemId = "potion_small", Name = "薬草", Category = ClientItemCategory.Consumable },
        };

        EquipmentSlotListViewModel weapon = EquipmentListViewModel.Build(
            ClientEquipmentSlot.Weapon, "sword_basic", inventory, catalog);

        Assert.That(weapon.EquippedDisplayName, Is.EqualTo("訓練用の剣"));
        Assert.That(weapon.Candidates, Has.Count.EqualTo(1));
        Assert.That(weapon.Candidates[0].InventorySlotIndex, Is.EqualTo(2));
        Assert.That(weapon.Candidates[0].DisplayName, Is.EqualTo("訓練用の剣"));
    }

    [Test]
    public void BuildAll_AlwaysReturnsWeaponHeadAndBodyWithUnknownEquippedIdFallback()
    {
        IReadOnlyList<EquipmentSlotListViewModel> result = EquipmentListViewModel.BuildAll(
            new List<ClientInventorySlotView>(),
            new List<ClientItemDisplayView>(),
            slot => slot == ClientEquipmentSlot.Body ? "body_from_server" : string.Empty);

        Assert.That(result, Has.Count.EqualTo(3));
        Assert.That(result[0].Slot, Is.EqualTo(ClientEquipmentSlot.Weapon));
        Assert.That(result[1].Slot, Is.EqualTo(ClientEquipmentSlot.Head));
        Assert.That(result[2].Slot, Is.EqualTo(ClientEquipmentSlot.Body));
        Assert.That(result[2].EquippedDisplayName, Is.EqualTo("body_from_server"));
    }

    private static ClientItemDisplayView Equipment(string id, string name, ClientEquipmentSlot slot)
    {
        return new ClientItemDisplayView
        {
            ItemId = id,
            Name = name,
            Category = ClientItemCategory.Equipment,
            EquipSlot = slot,
        };
    }
}
