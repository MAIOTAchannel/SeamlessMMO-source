using GatewayServer;

namespace GatewayServerTests;

/// <summary>
/// インベントリ・装備・ショップ操作のルール（docs/item-inventory-system-spec.md 4・7 章）を固定するテスト。
/// </summary>
public class InventoryServiceTests
{
    private const string User = "user-1";

    private const string CatalogJson = """
    {
      "startingGold": 100,
      "startingItems": [ { "itemId": "potion", "count": 3 } ],
      "items": [
        { "id": "potion", "name": "薬草", "category": "consumable", "maxStack": 2, "buyPrice": 10, "sellPrice": 3 },
        { "id": "sword", "name": "剣", "category": "equipment", "equipSlot": "weapon", "maxStack": 1, "buyPrice": 50, "sellPrice": 15 },
        { "id": "dagger", "name": "短剣", "category": "equipment", "equipSlot": "weapon", "maxStack": 1, "buyPrice": 40, "sellPrice": 12 },
        { "id": "helmet", "name": "兜", "category": "equipment", "equipSlot": "head", "maxStack": 1, "buyPrice": 30, "sellPrice": 8 },
        { "id": "ore", "name": "鉱石", "category": "material", "maxStack": 99, "buyPrice": 0, "sellPrice": 1 }
      ]
    }
    """;

    private static InventoryService CreateService()
    {
        Assert.True(ItemCatalog.TryParse(CatalogJson, out ItemCatalog catalog, out string error), error);
        return new InventoryService(catalog);
    }

    /// <summary>開始アイテムを持たず所持金も 0 のサービス。Gold 不足を検証するテスト専用。</summary>
    private static InventoryService CreateServiceWithoutStartingItems()
        => CreateServiceWithGold(0);

    /// <summary>開始アイテムを持たず、購入操作を試すのに十分な所持金を持つサービス。</summary>
    private static InventoryService CreateServiceWithGold(int startingGold)
    {
        string json = $$"""
        {
          "startingGold": {{startingGold}},
          "items": [
            { "id": "potion", "name": "薬草", "category": "consumable", "maxStack": 2, "buyPrice": 10, "sellPrice": 3 },
            { "id": "sword", "name": "剣", "category": "equipment", "equipSlot": "weapon", "maxStack": 1, "buyPrice": 50, "sellPrice": 15 },
            { "id": "dagger", "name": "短剣", "category": "equipment", "equipSlot": "weapon", "maxStack": 1, "buyPrice": 40, "sellPrice": 12 },
            { "id": "helmet", "name": "兜", "category": "equipment", "equipSlot": "head", "maxStack": 1, "buyPrice": 30, "sellPrice": 8 }
          ]
        }
        """;
        Assert.True(ItemCatalog.TryParse(json, out ItemCatalog catalog, out string error), error);
        return new InventoryService(catalog);
    }

    private static int FirstSlotOf(InventoryService service, string itemId)
    {
        InventorySlotSnapshot slot = service.GetSlotSnapshots(User).First(s => s.ItemId == itemId);
        return slot.SlotIndex;
    }

    // -------------------------------------------------------------------------
    // カタログ
    // -------------------------------------------------------------------------

    [Fact]
    public void Catalog_RejectsEquipmentWithMaxStackOtherThanOne()
    {
        const string json = """
        { "items": [ { "id": "sword", "category": "equipment", "equipSlot": "weapon", "maxStack": 2 } ] }
        """;

        Assert.False(ItemCatalog.TryParse(json, out ItemCatalog catalog, out string error));
        Assert.Contains("maxStack は 1", error);
        Assert.Empty(catalog.Items);
    }

    [Fact]
    public void Catalog_RejectsEquipSlotOnNonEquipmentItems()
    {
        const string json = """
        { "items": [ { "id": "potion", "category": "consumable", "equipSlot": "weapon", "maxStack": 1 } ] }
        """;

        Assert.False(ItemCatalog.TryParse(json, out _, out string error));
        Assert.Contains("equipment 以外", error);
    }

    [Fact]
    public void Catalog_RejectsDuplicateItemIdsAndTrailArmorOutsideTheBodySlot()
    {
        const string duplicate = """
        { "items": [
          { "id": "dup", "category": "material", "maxStack": 1 },
          { "id": "dup", "category": "material", "maxStack": 1 }
        ] }
        """;
        const string wrongTrailSlot = """
        { "items": [ { "id": "armor_trail", "category": "equipment", "equipSlot": "head", "maxStack": 1 } ] }
        """;

        Assert.False(ItemCatalog.TryParse(duplicate, out _, out string duplicateError));
        Assert.Contains("重複", duplicateError);
        Assert.False(ItemCatalog.TryParse(wrongTrailSlot, out _, out string slotError));
        Assert.Contains("body 装備", slotError);
    }

    [Fact]
    public void Catalog_RejectsRecipesThatReferenceUnknownItems()
    {
        const string json = """
        { "items": [ { "id": "known", "category": "material", "maxStack": 1 } ],
          "recipes": [ { "id": "bad", "ingredients": [ { "itemId": "missing", "count": 1 } ], "resultItemId": "known", "resultCount": 1 } ] }
        """;

        Assert.False(ItemCatalog.TryParse(json, out _, out string error));
        Assert.Contains("素材が不正", error);
    }

    [Fact]
    public void ShopCatalogAndBuy_ExcludeExplicitlyNonPurchasableItems()
    {
        const string json = """
        { "startingGold": 100, "items": [
          { "id": "shop", "category": "consumable", "maxStack": 1, "canPurchase": true, "buyPrice": 10 },
          { "id": "reward", "category": "material", "maxStack": 1, "canPurchase": false, "buyPrice": 0 }
        ] }
        """;
        Assert.True(ItemCatalog.TryParse(json, out ItemCatalog catalog, out string error), error);
        var service = new InventoryService(catalog);

        Assert.Equal(new[] { "shop" }, service.ShopCatalog.Select(item => item.Id));
        Assert.Equal(new[] { "shop", "reward" }, service.CatalogItems.Select(item => item.Id));
        Assert.Equal(InventoryCommandResult.InvalidState, service.Buy(User, "reward", 1));
        Assert.DoesNotContain(service.GetSlotSnapshots(User), slot => slot.ItemId == "reward");
    }

    // -------------------------------------------------------------------------
    // 初回付与（検証項目 9）
    // -------------------------------------------------------------------------

    [Fact]
    public void FirstAccess_GrantsStartingGoldAndItemsExactlyOnce()
    {
        InventoryService service = CreateService();

        Assert.Equal(100, service.GetGold(User));
        InventorySlotSnapshot potionSlot = service.GetSlotSnapshots(User).First(s => s.ItemId == "potion");
        Assert.Equal(2, potionSlot.Count); // maxStack=2 なので 3 個は 1 枠に収まりきらず溢れる

        // 消費してから再アクセスしても、再付与されない。
        service.Use(User, potionSlot.SlotIndex);
        Assert.Equal(100, service.GetGold(User));
    }

    // -------------------------------------------------------------------------
    // スタックと容量（検証項目 1・2）
    // -------------------------------------------------------------------------

    [Fact]
    public void Buy_OverflowsIntoANewSlotWhenTheStackIsFull()
    {
        InventoryService service = CreateServiceWithGold(1000);

        Assert.Equal(InventoryCommandResult.Changed, service.Buy(User, "potion", 3));

        var potionSlots = service.GetSlotSnapshots(User).Where(s => s.ItemId == "potion").ToList();
        Assert.Equal(2, potionSlots.Count);
        Assert.Equal(3, potionSlots.Sum(s => s.Count));
        Assert.All(potionSlots, s => Assert.True(s.Count <= 2));
    }

    [Fact]
    public void Buy_FailsWithoutPartialSideEffectsWhenInventoryIsFull()
    {
        InventoryService service = CreateServiceWithGold(1000);

        // 24 枠を別アイテムで埋め尽くす（各 1 個、maxStack=1 の sword は使えないので potion を分割購入）。
        for (int i = 0; i < InventoryService.SlotCount; i++)
            Assert.Equal(InventoryCommandResult.Changed, service.Buy(User, "potion", 2));

        int goldBefore = service.GetGold(User);
        Assert.Equal(InventoryCommandResult.SlotFull, service.Buy(User, "sword", 1));
        Assert.Equal(goldBefore, service.GetGold(User)); // 部分購入で Gold だけ減らない
    }

    // -------------------------------------------------------------------------
    // 使用（検証項目 3）
    // -------------------------------------------------------------------------

    [Fact]
    public void Use_DecrementsCountAndClearsSlotAtZero()
    {
        InventoryService service = CreateService();
        int slot = FirstSlotOf(service, "potion"); // 2 個所持

        Assert.Equal(InventoryCommandResult.Changed, service.Use(User, slot));
        Assert.Equal(1, service.GetSlotSnapshots(User)[slot].Count);

        service.Use(User, slot);
        Assert.Equal(string.Empty, service.GetSlotSnapshots(User)[slot].ItemId);
    }

    [Fact]
    public void Use_RejectsMaterialsAndEquipment()
    {
        InventoryService service = CreateService();
        service.Buy(User, "ore", 1);
        int oreSlot = FirstSlotOf(service, "ore");

        Assert.Equal(InventoryCommandResult.InvalidState, service.Use(User, oreSlot));
    }

    // -------------------------------------------------------------------------
    // 装備（検証項目 4・5・6）
    // -------------------------------------------------------------------------

    [Fact]
    public void Equip_MovesItemFromInventoryToEquipmentSlot()
    {
        InventoryService service = CreateServiceWithGold(1000);
        service.Buy(User, "sword", 1);
        int slot = FirstSlotOf(service, "sword");

        Assert.Equal(InventoryCommandResult.Changed, service.Equip(User, slot));

        Assert.Equal(string.Empty, service.GetSlotSnapshots(User)[slot].ItemId);
        EquipmentSlotSnapshot weapon = service.GetEquipmentSnapshots(User).Single(e => e.Slot == EquipmentSlot.Weapon);
        Assert.Equal("sword", weapon.ItemId);
    }

    [Fact]
    public void Equip_SwapsThePreviouslyEquippedItemBackIntoInventory()
    {
        InventoryService service = CreateServiceWithGold(1000);
        service.Buy(User, "sword", 1);
        service.Equip(User, FirstSlotOf(service, "sword"));

        service.Buy(User, "dagger", 1);
        Assert.Equal(InventoryCommandResult.Changed, service.Equip(User, FirstSlotOf(service, "dagger")));

        Assert.Equal("dagger", service.GetEquipmentSnapshots(User).Single(e => e.Slot == EquipmentSlot.Weapon).ItemId);
        InventorySlotSnapshot returnedSword = service.GetSlotSnapshots(User).Single(s => s.ItemId == "sword");
        Assert.Equal(1, returnedSword.Count);
    }

    [Fact]
    public void Unequip_ReturnsTheEquippedItemToAFreeInventorySlot()
    {
        InventoryService service = CreateServiceWithGold(1000);
        service.Buy(User, "sword", 1);
        service.Equip(User, FirstSlotOf(service, "sword"));

        Assert.Equal(InventoryCommandResult.Changed, service.Unequip(User, EquipmentSlot.Weapon));

        InventorySlotSnapshot returned = service.GetSlotSnapshots(User).Single(s => s.ItemId == "sword");
        Assert.Equal(1, returned.Count);
        Assert.Equal(string.Empty, service.GetEquipmentSnapshots(User).Single(e => e.Slot == EquipmentSlot.Weapon).ItemId);
    }

    [Fact]
    public void Unequip_RejectsWhenInventoryHasNoFreeSlot()
    {
        InventoryService service = CreateServiceWithGold(1000);
        service.Buy(User, "sword", 1);
        service.Equip(User, FirstSlotOf(service, "sword"));

        for (int i = 0; i < InventoryService.SlotCount; i++)
            service.Buy(User, "potion", 2);

        Assert.Equal(InventoryCommandResult.SlotFull, service.Unequip(User, EquipmentSlot.Weapon));
        // 拒否されているので装備は外れたままにならない。
        Assert.Equal("sword", service.GetEquipmentSnapshots(User).Single(e => e.Slot == EquipmentSlot.Weapon).ItemId);
    }

    // -------------------------------------------------------------------------
    // 購入・売却（検証項目 7・8）
    // -------------------------------------------------------------------------

    [Fact]
    public void Buy_RejectsWhenGoldIsInsufficientAndLeavesGoldUnchanged()
    {
        InventoryService service = CreateServiceWithoutStartingItems();

        Assert.Equal(InventoryCommandResult.NotEnoughGold, service.Buy(User, "sword", 3)); // 150 > 0 所持金
        Assert.Equal(0, service.GetGold(User));
        Assert.DoesNotContain(service.GetSlotSnapshots(User), s => s.ItemId == "sword");
    }

    [Fact]
    public void Sell_RemovesItemsAndGrantsGold()
    {
        InventoryService service = CreateService(); // potion x2 所持、Gold 100
        int slot = FirstSlotOf(service, "potion");

        Assert.Equal(InventoryCommandResult.Changed, service.Sell(User, slot, 2));

        Assert.Equal(106, service.GetGold(User)); // 100 + 3*2
        Assert.Equal(string.Empty, service.GetSlotSnapshots(User)[slot].ItemId);
    }

    [Fact]
    public void Sell_RejectsWhenSlotDoesNotHaveEnoughItems()
    {
        InventoryService service = CreateService();
        int slot = FirstSlotOf(service, "potion"); // 2 個

        Assert.Equal(InventoryCommandResult.NotEnoughItems, service.Sell(User, slot, 5));
        Assert.Equal(100, service.GetGold(User));
    }

    // -------------------------------------------------------------------------
    // 無効化
    // -------------------------------------------------------------------------

    [Fact]
    public void EmptyCatalog_DisablesTheInventorySystem()
    {
        var service = new InventoryService(ItemCatalog.Empty);

        Assert.False(service.IsEnabled);
        Assert.Equal(InventoryCommandResult.UnknownItem, service.Buy(User, "potion", 1));
    }

    [Fact]
    public void Craft_IsAtomicWhenMaterialsAreMissingOrResultFits()
    {
        const string json = """
        { "startingItems": [{ "itemId": "jelly", "count": 2 }], "items": [
          { "id": "jelly", "category": "material", "maxStack": 10 },
          { "id": "potion", "category": "consumable", "maxStack": 10 }
        ], "recipes": [{ "id": "mix", "ingredients": [{ "itemId": "jelly", "count": 2 }], "resultItemId": "potion", "resultCount": 1 }] }
        """;
        Assert.True(ItemCatalog.TryParse(json, out ItemCatalog catalog, out string error), error);
        var service = new InventoryService(catalog);

        Assert.Equal(InventoryCommandResult.Changed, service.Craft(User, "mix"));
        Assert.Contains(service.GetSlotSnapshots(User), slot => slot.ItemId == "potion" && slot.Count == 1);
        Assert.Equal(InventoryCommandResult.NotEnoughItems, service.Craft(User, "mix"));
        Assert.Contains(service.GetSlotSnapshots(User), slot => slot.ItemId == "potion" && slot.Count == 1);
    }
}
