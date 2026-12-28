using GatewayServer;

namespace GatewayServerTests;

/// <summary>
/// 実際に配布されるカタログ（backend/gateway/GatewayServer/items.json）の整合性を検証するテスト。
/// docs/item-inventory-system-spec.md 4.1 章に対応する。
/// </summary>
public class ItemCatalogFileTests
{
    private static readonly string[] ExpectedItemIds =
    {
        "potion_small", "potion_large", "ether_small", "sword_basic", "bow_basic", "helmet_basic", "helm_iron", "armor_basic", "armor_iron", "armor_trail", "slime_jelly", "archer_feather", "guardian_core", "material_wood", "material_iron_ore", "material_herb", "material_fiber", "material_crystal",
    };

    private static ItemCatalog LoadShippedCatalog()
    {
        string path = Path.Combine(AppContext.BaseDirectory, ItemCatalog.DefaultFileName);
        Assert.True(File.Exists(path), $"検証用カタログが出力先にありません: {path}");
        Assert.True(ItemCatalog.TryLoad(path, out ItemCatalog catalog, out string error), error);
        return catalog;
    }

    [Fact]
    public void ShippedCatalog_LoadsAndContainsAllExpectedItems()
    {
        ItemCatalog catalog = LoadShippedCatalog();

        Assert.Equal(ExpectedItemIds, catalog.Items.Select(item => item.Id).ToArray());
    }

    [Fact]
    public void ShippedCatalog_StartingItemsReferenceOnlyKnownItems()
    {
        ItemCatalog catalog = LoadShippedCatalog();

        foreach (StartingItem starting in catalog.StartingItems)
            Assert.Contains(starting.ItemId, ExpectedItemIds);

        Assert.True(catalog.StartingGold > 0, "検証用に開始所持金は正の値であるべきです。");
    }

    [Fact]
    public void ShippedCatalog_EquipmentItemsAllHaveAnEquipSlotAndUnitStack()
    {
        ItemCatalog catalog = LoadShippedCatalog();

        foreach (ItemDefinition item in catalog.Items.Where(i => i.Category == ItemCategory.Equipment))
        {
            Assert.True(item.EquipSlot.HasValue, $"装備品に equipSlot がありません: {item.Id}");
            Assert.Equal(1, item.MaxStack);
        }
    }

    [Fact]
    public void ShippedCatalog_ContainsTheStackLimitsExposedToClients()
    {
        ItemCatalog catalog = LoadShippedCatalog();
        foreach (ItemDefinition item in catalog.Items)
            Assert.True(item.MaxStack > 0, $"{item.Id} の maxStack が不正です。");
    }

    [Fact]
    public void ShippedCatalog_AdventureArmorIsCraftOnlyBodyEquipmentWithFlatDefense()
    {
        ItemCatalog catalog = LoadShippedCatalog();

        Assert.True(catalog.TryGet("armor_trail", out ItemDefinition armor));
        Assert.Equal(ItemCategory.Equipment, armor.Category);
        Assert.Equal(EquipmentSlot.Body, armor.EquipSlot);
        Assert.Equal(3, armor.FlatDefense);
        Assert.False(armor.CanPurchase);
        Assert.All(catalog.Items.Where(item => item.Id != "armor_trail"), item => Assert.Equal(0, item.FlatDefense));
        Assert.True(catalog.TryGetRecipe("recipe_trail_armor", out RecipeDefinition recipe));
        Assert.Equal("armor_trail", recipe.ResultItemId);
        Assert.Equal(new[] { new RecipeIngredient("material_iron_ore", 3), new RecipeIngredient("material_fiber", 2) }, recipe.Ingredients);
    }

    [Fact]
    public void EquippedBodyFlatDefense_IsDerivedFromTheStaticCatalog()
    {
        var service = new InventoryService(LoadShippedCatalog());
        const string user = "defense-verifier";

        Assert.Equal(0, service.GetEquippedBodyFlatDefense(user));
        Assert.Equal(InventoryCommandResult.Changed, service.Grant(user, "armor_trail", 1));

        int slotIndex = service.GetSlotSnapshots(user).Single(slot => slot.ItemId == "armor_trail").SlotIndex;
        Assert.Equal(InventoryCommandResult.Changed, service.Equip(user, slotIndex));
        Assert.Equal(3, service.GetEquippedBodyFlatDefense(user));

        Assert.Equal(InventoryCommandResult.Changed, service.Unequip(user, EquipmentSlot.Body));
        Assert.Equal(0, service.GetEquippedBodyFlatDefense(user));
    }

    [Fact]
    public void PlayerCombatStatsProjection_RecomputesLatestDefenseWhenTransferCommitsAfterPrewarm()
    {
        var inventories = new InventoryService(LoadShippedCatalog());
        const string user = "transfer-defense-verifier";
        StatusSnapshot status = new StatusService().GetSnapshot(user);

        PlayerCombatStatsProjection prewarmedProjection = PlayerCombatStatsProjection.Resolve(status, inventories, user);
        Assert.Equal(0, prewarmedProjection.FlatDefense);

        Assert.Equal(InventoryCommandResult.Changed, inventories.Grant(user, "armor_trail", 1));
        int slotIndex = inventories.GetSlotSnapshots(user).Single(slot => slot.ItemId == "armor_trail").SlotIndex;
        Assert.Equal(InventoryCommandResult.Changed, inventories.Equip(user, slotIndex));

        PlayerCombatStatsProjection committedProjection = PlayerCombatStatsProjection.Resolve(status, inventories, user);
        Assert.Equal(status.MaxHealth, committedProjection.MaxHealth);
        Assert.Equal(status.Attack, committedProjection.Attack);
        Assert.Equal(3, committedProjection.FlatDefense);
    }

    [Fact]
    public void ShippedCatalog_ShopAndBuyBothExcludeCraftOnlyArmor()
    {
        var service = new InventoryService(LoadShippedCatalog());
        const string user = "shop-verifier";
        int goldBefore = service.GetGold(user);

        Assert.DoesNotContain(service.ShopCatalog, item => item.Id == "armor_trail");
        Assert.Equal(InventoryCommandResult.InvalidState, service.Buy(user, "armor_trail", 1));
        Assert.Equal(goldBefore, service.GetGold(user));
        Assert.DoesNotContain(service.GetSlotSnapshots(user), slot => slot.ItemId == "armor_trail");
    }

    [Fact]
    public void ShippedCatalog_GatheredMaterialsAreUsedByRecipes()
    {
        ItemCatalog catalog = LoadShippedCatalog();
        string[] gatheredMaterials =
        {
            "material_wood", "material_iron_ore", "material_herb", "material_fiber", "material_crystal",
        };

        string[] recipeIngredients = catalog.Recipes
            .SelectMany(recipe => recipe.Ingredients)
            .Select(ingredient => ingredient.ItemId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        foreach (string materialId in gatheredMaterials)
            Assert.Contains(materialId, recipeIngredients);
    }

    [Fact]
    public void ShippedCatalog_NonEquipmentItemsHaveNoEquipSlot()
    {
        ItemCatalog catalog = LoadShippedCatalog();

        foreach (ItemDefinition item in catalog.Items.Where(i => i.Category != ItemCategory.Equipment))
            Assert.False(item.EquipSlot.HasValue, $"非装備品に equipSlot があります: {item.Id}");
    }

    /// <summary>
    /// カタログを実際に走らせて、購入→装備→解除→売却まで一巡できることを確認します。
    /// </summary>
    [Fact]
    public void ShippedCatalog_CompletesBuyEquipUnequipSellEndToEnd()
    {
        var service = new InventoryService(LoadShippedCatalog());
        const string user = "verifier";

        int goldAfterStart = service.GetGold(user);
        Assert.Equal(InventoryCommandResult.Changed, service.Buy(user, "sword_basic", 1));

        int slot = service.GetSlotSnapshots(user).First(s => s.ItemId == "sword_basic").SlotIndex;
        Assert.Equal(InventoryCommandResult.Changed, service.Equip(user, slot));
        Assert.Equal("sword_basic", service.GetEquipmentSnapshots(user).Single(e => e.Slot == EquipmentSlot.Weapon).ItemId);

        Assert.Equal(InventoryCommandResult.Changed, service.Unequip(user, EquipmentSlot.Weapon));
        int returnedSlot = service.GetSlotSnapshots(user).First(s => s.ItemId == "sword_basic").SlotIndex;
        Assert.Equal(InventoryCommandResult.Changed, service.Sell(user, returnedSlot, 1));

        Assert.True(service.GetGold(user) < goldAfterStart, "剣を買って売った以上、開始時より所持金は減っているはずです（sellPrice < buyPrice）。");
    }
}
