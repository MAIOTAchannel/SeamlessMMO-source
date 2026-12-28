using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>F7: Frost バッグページ・ショップ／合成オーバーレイの EditMode テスト。</summary>
public class FrostBagAndShopTests
{
    private readonly List<GameObject> _created = new();

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject go in _created)
        {
            if (go != null)
                UnityEngine.Object.DestroyImmediate(go);
        }

        _created.Clear();
        if (FrostUiRoot.Instance != null)
            UnityEngine.Object.DestroyImmediate(FrostUiRoot.Instance.gameObject);
        HudInputGate.IsModalOpen = false;
        HudInputGate.IsComposingText = false;
    }

    [Test]
    public void BagViewModel_GroupsFiltersSortsAndMarksEquipped()
    {
        var catalog = new List<ClientItemDisplayView>
        {
            new() { ItemId = "potion_red", Name = "回復薬", Category = ClientItemCategory.Consumable, MaxStack = 10 },
            new() { ItemId = "armor_old", Name = "古い外套", Category = ClientItemCategory.Equipment, EquipSlot = ClientEquipmentSlot.Body, FlatDefense = 12, MaxStack = 1 },
            new() { ItemId = "armor_new", Name = "開拓外套", Category = ClientItemCategory.Equipment, EquipSlot = ClientEquipmentSlot.Body, FlatDefense = 20, MaxStack = 1 },
            new() { ItemId = "herb", Name = "薬草", Category = ClientItemCategory.Material, MaxStack = 20 },
        };
        var slots = new List<ClientInventorySlotView>
        {
            new() { SlotIndex = 0, ItemId = "potion_red", Count = 3 },
            new() { SlotIndex = 1, ItemId = "potion_red", Count = 2 },
            new() { SlotIndex = 2, ItemId = "armor_old", Count = 1 },
            new() { SlotIndex = 3, ItemId = "armor_new", Count = 1 },
            new() { SlotIndex = 4, ItemId = "herb", Count = 8 },
        };

        List<FrostBagTileState> all = FrostBagViewModel.BuildTiles(
            slots, catalog, InventoryFilter.All, InventorySortField.Count, ascending: false,
            slot => slot == ClientEquipmentSlot.Body ? "armor_old" : string.Empty);

        Assert.AreEqual(4, all.Count);
        Assert.AreEqual("herb", all[0].ItemId);
        Assert.AreEqual(8, all[0].TotalCount);
        Assert.AreEqual("potion_red", all[1].ItemId);
        Assert.AreEqual(5, all[1].TotalCount);
        Assert.AreEqual(2, all[1].StackCount);

        List<FrostBagTileState> equipOnly = FrostBagViewModel.BuildTiles(
            slots, catalog, InventoryFilter.Equipment, InventorySortField.Name, ascending: true,
            slot => slot == ClientEquipmentSlot.Body ? "armor_old" : string.Empty);

        Assert.AreEqual(2, equipOnly.Count);
        FrostBagTileState oldArmor = equipOnly.Find(t => t.ItemId == "armor_old");
        FrostBagTileState newArmor = equipOnly.Find(t => t.ItemId == "armor_new");
        Assert.IsTrue(oldArmor.IsEquipped);
        Assert.IsFalse(newArmor.IsEquipped);

        FrostBagDetailState detail = FrostBagViewModel.BuildDetail(
            newArmor, catalog,
            slot => slot == ClientEquipmentSlot.Body ? "armor_old" : string.Empty,
            slot => slot == ClientEquipmentSlot.Body ? 12 : 0);

        Assert.IsTrue(detail.HasSelection);
        Assert.AreEqual("防御 12 → 20", detail.DefenseDiffText);
        Assert.AreEqual("防御 12 → 20", detail.LeftOverlayDiffText);
        Assert.AreEqual(8, detail.DefenseDelta);
        Assert.AreEqual(FrostText.BagActionEquip, detail.PrimaryActionLabel);
        Assert.AreEqual("現在の装備: 古い外套", detail.CurrentEquippedText);
    }

    [Test]
    public void BagViewModel_ConsumableHasUseActionAndNoLeftOverlayDiff()
    {
        var tile = new FrostBagTileState(
            "potion_red", "回復薬", "potionRed", 3, 10, 1, 0,
            ClientItemCategory.Consumable, null, 0, false, FrostItemCategory.Consumable);

        FrostBagDetailState detail = FrostBagViewModel.BuildDetail(tile, null, _ => string.Empty, _ => 0);
        Assert.AreEqual(FrostText.BagActionUse, detail.PrimaryActionLabel);
        Assert.AreEqual(string.Empty, detail.LeftOverlayDiffText);
        Assert.IsTrue(detail.PrimaryActionEnabled);
    }

    [Test]
    public void ShopViewModel_BuildsBuySellAndCraftRows()
    {
        var shopEntries = new List<ClientShopEntryView>
        {
            new() { ItemId = "potion_red", Name = "回復薬", Category = ClientItemCategory.Consumable, BuyPrice = 50, SellPrice = 20, CanPurchase = true },
            new() { ItemId = "quest_only", Name = "非売品", Category = ClientItemCategory.Material, BuyPrice = 0, SellPrice = 10, CanPurchase = false },
        };
        var catalog = new List<ClientItemDisplayView>
        {
            new() { ItemId = "potion_red", Name = "回復薬", Category = ClientItemCategory.Consumable },
            new() { ItemId = "herb", Name = "薬草", Category = ClientItemCategory.Material },
            new() { ItemId = "armor_trail", Name = "旅人の胴当て", Category = ClientItemCategory.Equipment, EquipSlot = ClientEquipmentSlot.Body, FlatDefense = 20 },
        };
        var slots = new List<ClientInventorySlotView>
        {
            new() { SlotIndex = 0, ItemId = "potion_red", Count = 2 },
            new() { SlotIndex = 1, ItemId = string.Empty, Count = 0 },
        };

        List<FrostShopBuyRowState> buys = FrostShopViewModel.BuildBuyRows(shopEntries);
        Assert.AreEqual(1, buys.Count);
        Assert.AreEqual("50 G", buys[0].PriceText);

        List<FrostShopSellRowState> sells = FrostShopViewModel.BuildSellRows(slots, catalog, shopEntries);
        Assert.AreEqual(1, sells.Count);
        Assert.AreEqual("回復薬 x2", sells[0].Title);
        Assert.AreEqual("売却 20 G", sells[0].PriceText);

        var recipe = new ClientRecipeView
        {
            RecipeId = "r_trail",
            Name = "胴当て仕立て",
            ResultItemId = "armor_trail",
            ResultCount = 1,
        };
        recipe.Ingredients.Add(new ClientRecipeIngredientView { Index = 0, ItemId = "herb", Count = 3 });

        List<FrostCraftRecipeRowState> crafts = FrostShopViewModel.BuildCraftRows(
            new[] { recipe },
            id => catalog.Find(c => c.ItemId == id),
            id => id == "herb" ? 2 : 0,
            equippedBodyDefense: 12);

        Assert.AreEqual(1, crafts.Count);
        StringAssert.Contains("薬草 2/3", crafts[0].DetailText);
        StringAssert.Contains("防御 12 → 20", crafts[0].DetailText);
    }

    [Test]
    public void BagPage_OpensWithCloseUpCameraAndFilterControls()
    {
        var host = new GameObject("BagPageHost");
        _created.Add(host);
        host.AddComponent<ClientInventorySystem>();
        host.AddComponent<FrostCharacterPage>();
        FrostBagPage bag = host.AddComponent<FrostBagPage>();
        FrostMenuShellPresenter shell = host.AddComponent<FrostMenuShellPresenter>();

        Assert.IsTrue(shell.TryOpenPage("bag"));
        Assert.AreEqual(1, shell.SelectedTabIndex);
        Assert.AreEqual(FrostAvatarCameraMode.CloseUp, shell.AvatarView.Rig.CameraMode);
        Assert.AreEqual(FrostText.BagKeyHint, shell.RootElement.Q<Label>("key-hint").text);
        Assert.AreEqual(4, shell.RootElement.Q<VisualElement>("filter-row").childCount);
        Assert.AreEqual(3, shell.RootElement.Q<VisualElement>("sort-row").childCount);
        Assert.IsNotNull(shell.RootElement.Q<Label>("bag-left-diff"));
    }

    [Test]
    public void ShopOverlay_OpensOnOverlayLayerAndRestoresStackOnClose()
    {
        var host = new GameObject("ShopOverlayHost");
        _created.Add(host);
        host.AddComponent<ClientInventorySystem>();
        FrostShopOverlayPresenter shop = host.AddComponent<FrostShopOverlayPresenter>();

        bool closedNotified = false;
        shop.OpenShop(onClosed: () => closedNotified = true);

        Assert.IsTrue(shop.IsOpen);
        Assert.AreEqual(FrostShopOverlayPresenter.Mode.Shop, shop.CurrentMode);
        Assert.AreEqual(FrostShopOverlayPresenter.ScreenName, FrostUiRoot.Instance.Stack.TopName);
        Assert.IsTrue(HudInputGate.IsModalOpen);
        Assert.AreEqual(FrostText.ShopTitle, shop.RootElement.Q<Label>("overlay-title").text);

        shop.OpenCrafting(adventureMode: true);
        Assert.AreEqual(FrostShopOverlayPresenter.Mode.Crafting, shop.CurrentMode);
        Assert.AreEqual(FrostText.CraftingTitle, shop.RootElement.Q<Label>("overlay-title").text);

        shop.Close();
        Assert.IsFalse(shop.IsOpen);
        Assert.IsFalse(HudInputGate.IsModalOpen);
        Assert.AreEqual(0, FrostUiRoot.Instance.Stack.Count);
        Assert.IsFalse(closedNotified); // OpenCrafting replaced callback
    }
}
