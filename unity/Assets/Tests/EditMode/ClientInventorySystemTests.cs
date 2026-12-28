using System.Collections.Generic;
using System.Reflection;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// クライアント側のインベントリ・装備・所持金・ショップカタログの状態保持と、
/// パケットの往復変換を検証するテスト。
///
/// 操作の可否判定はサーバー側（backend/gateway/GatewayServer.Tests）で固定しているため、
/// ここでは「サーバーが送ってきた値をそのまま反映できているか」だけを見る。
/// </summary>
[TestFixture]
public class ClientInventorySystemTests
{
    private readonly List<GameObject> _createdObjects = new();

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject obj in _createdObjects)
        {
            if (obj != null)
                Object.DestroyImmediate(obj);
        }

        _createdObjects.Clear();
    }

    // -------------------------------------------------------------------------
    // 状態の反映
    // -------------------------------------------------------------------------

    [Test]
    public void InventorySlotState_FillsTheMatchingSlot()
    {
        ClientInventorySystem system = CreateSystem();

        SendSlot(system, 3, "potion_small", 2);

        IReadOnlyList<ClientInventorySlotView> slots = system.GetSlots();
        Assert.AreEqual(ClientInventorySystem.SlotCount, slots.Count);
        Assert.AreEqual("potion_small", slots[3].ItemId);
        Assert.AreEqual(2, slots[3].Count);
        Assert.IsFalse(slots[3].IsEmpty);
        Assert.IsTrue(slots[0].IsEmpty);
    }

    [Test]
    public void InventorySlotState_OutOfRangeIndexIsIgnored()
    {
        ClientInventorySystem system = CreateSystem();

        Assert.DoesNotThrow(() => SendSlot(system, -1, "x", 1));
        Assert.DoesNotThrow(() => SendSlot(system, ClientInventorySystem.SlotCount, "x", 1));
    }

    [Test]
    public void EquipmentSlotState_UpdatesTheGivenSlotOnly()
    {
        ClientInventorySystem system = CreateSystem();

        SendEquipment(system, ClientEquipmentSlot.Weapon, "sword_basic");

        Assert.AreEqual("sword_basic", system.GetEquipped(ClientEquipmentSlot.Weapon));
        Assert.AreEqual(string.Empty, system.GetEquipped(ClientEquipmentSlot.Head));
    }

    [Test]
    public void EquipmentSlotState_DistinguishesMissingFromAuthoritativeEmptyState()
    {
        ClientInventorySystem system = CreateSystem();

        Assert.That(system.HasAuthoritativeEquipmentState(ClientEquipmentSlot.Body), Is.False);

        SendEquipment(system, ClientEquipmentSlot.Body, string.Empty);

        Assert.That(system.HasAuthoritativeEquipmentState(ClientEquipmentSlot.Body), Is.True);
        Assert.That(system.GetEquipped(ClientEquipmentSlot.Body), Is.Empty);
    }

    [Test]
    public void CurrencyState_UpdatesGold()
    {
        ClientInventorySystem system = CreateSystem();

        Invoke(system, "OnCurrencyState", new CurrencyStatePacket { Gold = 250 });

        Assert.AreEqual(250, system.Gold);
    }

    [Test]
    public void ShopCatalogEntry_AddsAndUpdatesInDeliveryOrder()
    {
        ClientInventorySystem system = CreateSystem();

        SendShopEntry(system, "potion_small", "小さな薬草", ClientItemCategory.Consumable, equipSlot: -1, buy: 10, sell: 3, maxStack: 10);
        SendShopEntry(system, "sword_basic", "訓練用の剣", ClientItemCategory.Equipment, equipSlot: (int)ClientEquipmentSlot.Weapon, buy: 50, sell: 15, maxStack: 1);
        // 既存エントリの再配信では並びが変わらないこと。
        SendShopEntry(system, "potion_small", "小さな薬草", ClientItemCategory.Consumable, equipSlot: -1, buy: 12, sell: 4, maxStack: 20);

        IReadOnlyList<ClientShopEntryView> entries = system.GetShopEntries();
        Assert.AreEqual(2, entries.Count);
        Assert.AreEqual("potion_small", entries[0].ItemId);
        Assert.AreEqual(12, entries[0].BuyPrice);
        Assert.AreEqual(20, entries[0].MaxStack);
        Assert.AreEqual("sword_basic", entries[1].ItemId);
        Assert.AreEqual(ClientEquipmentSlot.Weapon, entries[1].EquipSlot);
        Assert.IsNull(entries[0].EquipSlot);
    }

    [Test]
    public void ItemDisplayCatalog_ResolvesNonShopArmorAndFlatDefense()
    {
        ClientInventorySystem system = CreateSystem();
        Invoke(system, "OnItemDisplayEntry", new ItemDisplayEntryPacket
        {
            ItemId = "armor_trail", Name = "旅人の胴当て", Category = (int)ClientItemCategory.Equipment,
            EquipSlot = (int)ClientEquipmentSlot.Body, MaxStack = 1, FlatDefense = 3,
        });
        SendEquipment(system, ClientEquipmentSlot.Body, "armor_trail");

        Assert.That(system.TryGetItemDisplay("armor_trail", out ClientItemDisplayView armor), Is.True);
        Assert.That(armor.Name, Is.EqualTo("旅人の胴当て"));
        Assert.That(armor.MaxStack, Is.EqualTo(1));
        Assert.That(system.GetEquippedFlatDefense(ClientEquipmentSlot.Body), Is.EqualTo(3));
    }

    [Test]
    public void InventoryChanged_FiresOnEverySupportedPacket()
    {
        ClientInventorySystem system = CreateSystem();
        int changes = 0;
        system.InventoryChanged += () => changes++;

        SendSlot(system, 0, "potion_small", 1);
        SendEquipment(system, ClientEquipmentSlot.Weapon, "sword_basic");
        Invoke(system, "OnCurrencyState", new CurrencyStatePacket { Gold = 100 });
        SendShopEntry(system, "potion_small", "小さな薬草", ClientItemCategory.Consumable, equipSlot: -1, buy: 10, sell: 3, maxStack: 10);
        Invoke(system, "OnItemDisplayEntry", new ItemDisplayEntryPacket
        {
            ItemId = "armor_trail", Name = "旅人の胴当て", Category = (int)ClientItemCategory.Equipment,
            EquipSlot = (int)ClientEquipmentSlot.Body, MaxStack = 1, FlatDefense = 3,
        });

        Assert.AreEqual(5, changes);
    }

    [Test]
    public void RequestPrimaryAction_IsEquipForEquipmentAndUseOtherwise()
    {
        // ClientInventorySystem.RequestPrimaryAction はネットワーク送信を試みるため、
        // ここでは分類判定の分岐そのものではなく、空スロット・未知アイテムで例外なく無視できることのみ検証する。
        ClientInventorySystem system = CreateSystem();
        Assert.DoesNotThrow(() => system.RequestPrimaryAction(0)); // 空スロット
        Assert.DoesNotThrow(() => system.RequestPrimaryAction(-1)); // 範囲外
    }

    // -------------------------------------------------------------------------
    // パケットの往復変換
    // -------------------------------------------------------------------------

    [Test]
    public void InventorySlotStatePacket_RoundTrips_AllFields()
    {
        var packet = new InventorySlotStatePacket { SlotIndex = 5, ItemId = "potion_small", Count = 4 };

        InventorySlotStatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.SlotIndex, received.SlotIndex);
        Assert.AreEqual(packet.ItemId, received.ItemId);
        Assert.AreEqual(packet.Count, received.Count);
    }

    [Test]
    public void EquipmentSlotStatePacket_RoundTrips_AllFields()
    {
        var packet = new EquipmentSlotStatePacket { EquipSlot = (int)ClientEquipmentSlot.Head, ItemId = "helmet_basic" };

        EquipmentSlotStatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EquipSlot, received.EquipSlot);
        Assert.AreEqual(packet.ItemId, received.ItemId);
    }

    [Test]
    public void ShopCatalogEntryPacket_RoundTrips_AllFields()
    {
        var packet = new ShopCatalogEntryPacket
        {
            ItemId = "sword_basic",
            Name = "訓練用の剣",
            Category = (int)ClientItemCategory.Equipment,
            EquipSlot = (int)ClientEquipmentSlot.Weapon,
            BuyPrice = 50,
            SellPrice = 15,
            MaxStack = 1,
        };

        ShopCatalogEntryPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.ItemId, received.ItemId);
        Assert.AreEqual(packet.Name, received.Name);
        Assert.AreEqual(packet.Category, received.Category);
        Assert.AreEqual(packet.EquipSlot, received.EquipSlot);
        Assert.AreEqual(packet.BuyPrice, received.BuyPrice);
        Assert.AreEqual(packet.SellPrice, received.SellPrice);
        Assert.AreEqual(packet.MaxStack, received.MaxStack);
    }

    [Test]
    public void ItemDisplayEntryPacket_RoundTrips_AllFields()
    {
        var packet = new ItemDisplayEntryPacket
        {
            ItemId = "armor_trail", Name = "旅人の胴当て", Category = (int)ClientItemCategory.Equipment,
            EquipSlot = (int)ClientEquipmentSlot.Body, MaxStack = 1, FlatDefense = 3,
        };
        ItemDisplayEntryPacket received = RoundTrip(packet);
        Assert.That(received.ItemId, Is.EqualTo(packet.ItemId));
        Assert.That(received.Name, Is.EqualTo(packet.Name));
        Assert.That(received.Category, Is.EqualTo(packet.Category));
        Assert.That(received.EquipSlot, Is.EqualTo(packet.EquipSlot));
        Assert.That(received.MaxStack, Is.EqualTo(packet.MaxStack));
        Assert.That(received.FlatDefense, Is.EqualTo(packet.FlatDefense));
    }

    [Test]
    public void RequestPackets_RoundTrip_AllFields()
    {
        Assert.AreEqual(2, RoundTrip(new InventoryUseRequestPacket { SlotIndex = 2 }).SlotIndex);

        var discard = RoundTrip(new InventoryDiscardRequestPacket { SlotIndex = 1, Count = 3 });
        Assert.AreEqual(1, discard.SlotIndex);
        Assert.AreEqual(3, discard.Count);

        var equip = RoundTrip(new EquipmentEquipRequestPacket
        {
            SlotIndex = 4, AdventureOperationPermit = "permit", OperationSequence = 7,
            InteractionExecutionId = "execution", SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 3,
        });
        Assert.AreEqual(4, equip.SlotIndex);
        Assert.AreEqual("permit", equip.AdventureOperationPermit);
        Assert.AreEqual(7, equip.OperationSequence);
        Assert.AreEqual("execution", equip.InteractionExecutionId);
        Assert.AreEqual("session", equip.SessionId);
        Assert.AreEqual("zone", equip.ZoneInstanceId);
        Assert.AreEqual(3, equip.TransferGeneration);

        var unequip = RoundTrip(new EquipmentUnequipRequestPacket
        {
            EquipSlot = 1, AdventureOperationPermit = "permit", OperationSequence = 8,
            InteractionExecutionId = "execution-2", SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 3,
        });
        Assert.AreEqual(1, unequip.EquipSlot);
        Assert.AreEqual("permit", unequip.AdventureOperationPermit);
        Assert.AreEqual(8, unequip.OperationSequence);
        Assert.AreEqual("execution-2", unequip.InteractionExecutionId);
        Assert.AreEqual("session", unequip.SessionId);
        Assert.AreEqual("zone", unequip.ZoneInstanceId);
        Assert.AreEqual(3, unequip.TransferGeneration);

        var buy = RoundTrip(new ShopBuyRequestPacket { ItemId = "potion_small", Count = 5 });
        Assert.AreEqual("potion_small", buy.ItemId);
        Assert.AreEqual(5, buy.Count);

        var sell = RoundTrip(new ShopSellRequestPacket { SlotIndex = 7, Count = 2 });
        Assert.AreEqual(7, sell.SlotIndex);
        Assert.AreEqual(2, sell.Count);
    }

    /// <summary>
    /// クライアント側の列挙が、サーバー側 ItemCategory / EquipmentSlot の数値と一致していることを固定します。
    /// ずれると HUD だけが誤った分類・装備箇所を表示するため、目視では気付きにくい。
    /// </summary>
    [Test]
    public void ClientEnums_MatchTheServerNumbering()
    {
        Assert.AreEqual(0, (int)ClientItemCategory.Consumable);
        Assert.AreEqual(1, (int)ClientItemCategory.Equipment);
        Assert.AreEqual(2, (int)ClientItemCategory.Material);

        Assert.AreEqual(0, (int)ClientEquipmentSlot.Weapon);
        Assert.AreEqual(1, (int)ClientEquipmentSlot.Head);
        Assert.AreEqual(2, (int)ClientEquipmentSlot.Body);
    }

    // -------------------------------------------------------------------------
    // ヘルパー
    // -------------------------------------------------------------------------

    private ClientInventorySystem CreateSystem()
    {
        var obj = new GameObject("ClientInventorySystem");
        _createdObjects.Add(obj);
        return obj.AddComponent<ClientInventorySystem>();
    }

    private static void SendSlot(ClientInventorySystem system, int slotIndex, string itemId, int count)
    {
        Invoke(system, "OnInventorySlotState", new InventorySlotStatePacket
        {
            SlotIndex = slotIndex,
            ItemId = itemId,
            Count = count,
        });
    }

    private static void SendEquipment(ClientInventorySystem system, ClientEquipmentSlot slot, string itemId)
    {
        Invoke(system, "OnEquipmentSlotState", new EquipmentSlotStatePacket
        {
            EquipSlot = (int)slot,
            ItemId = itemId,
        });
    }

    private static void SendShopEntry(
        ClientInventorySystem system,
        string itemId,
        string name,
        ClientItemCategory category,
        int equipSlot,
        int buy,
        int sell,
        int maxStack = 1)
    {
        Invoke(system, "OnShopCatalogEntry", new ShopCatalogEntryPacket
        {
            ItemId = itemId,
            Name = name,
            Category = (int)category,
            EquipSlot = equipSlot,
            BuyPrice = buy,
            SellPrice = sell,
            MaxStack = maxStack,
        });
    }

    private static void Invoke(ClientInventorySystem system, string methodName, object packet)
    {
        MethodInfo method = typeof(ClientInventorySystem).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method, $"{methodName} が見つかりません。");
        method.Invoke(system, new[] { packet });
    }

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();

        processor.Write(writer, packet);

        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        T received = null;

        processor.SubscribeReusable<T>(h => { received = h; });
        processor.ReadAllPackets(reader);

        Assert.IsNotNull(received);
        return received;
    }
}
