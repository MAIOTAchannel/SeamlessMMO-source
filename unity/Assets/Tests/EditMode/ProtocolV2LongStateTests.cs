using System.Reflection;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public sealed class ProtocolV2LongStateTests
{
    private const long Boundary = (long)int.MaxValue + 1L;
    private GameObject _inventoryObject;
    private GameObject _statusObject;
    private GameObject _questObject;

    [TearDown]
    public void TearDown()
    {
        Object.DestroyImmediate(_inventoryObject);
        Object.DestroyImmediate(_statusObject);
        Object.DestroyImmediate(_questObject);
    }

    [Test]
    public void InventoryPacket_PropagatesLongCountThroughStateAndViewModel()
    {
        _inventoryObject = new GameObject("inventory");
        ClientInventorySystem inventory = _inventoryObject.AddComponent<ClientInventorySystem>();
        Invoke(inventory, "OnInventorySlotState", new InventorySlotStatePacket { SlotIndex = 0, ItemId = "potion_small", Count = Boundary });
        Invoke(inventory, "OnCurrencyState", new CurrencyStatePacket { Gold = Boundary });

        var catalog = new[] { new ClientItemDisplayView { ItemId = "potion_small", Name = "Potion", Category = ClientItemCategory.Consumable, MaxStack = 10 } };
        GroupedInventoryListEntry entry = InventoryListViewModel.BuildGrouped(inventory.GetSlots(), catalog, InventoryFilter.All, InventorySortField.Slot, true)[0];

        Assert.AreEqual(Boundary, inventory.GetSlots()[0].Count);
        Assert.AreEqual(Boundary, inventory.Gold);
        Assert.AreEqual(Boundary, entry.TotalCount);
    }

    [Test]
    public void StatusPacket_PreservesLongValuesAndHudRatio()
    {
        _statusObject = new GameObject("status");
        ClientStatusSystem status = _statusObject.AddComponent<ClientStatusSystem>();
        Invoke(status, "OnStatusState", new StatusStatePacket { Experience = Boundary, ExperienceToNextLevel = Boundary * 2L });

        var bar = new FrostBar();
        bar.SetValue(status.Experience, status.ExperienceToNextLevel);

        Assert.AreEqual(Boundary, status.Experience);
        Assert.AreEqual(0.5f, FrostStatusHudViewModel.Ratio(status.Experience, status.ExperienceToNextLevel), 0.0001f);
        Assert.AreEqual(0.5f, bar.Ratio, 0.0001f);
    }

    [Test]
    public void QuestPackets_PropagateLongObjectiveAndClaimedRewardValues()
    {
        _questObject = new GameObject("quest");
        ClientQuestSystem quests = _questObject.AddComponent<ClientQuestSystem>();
        Invoke(quests, "OnQuestState", new QuestStatePacket { QuestId = "q", ObjectiveCount = 1, RewardExperience = Boundary });
        Invoke(quests, "OnQuestObjectiveState", new QuestObjectiveStatePacket { QuestId = "q", ObjectiveIndex = 0, Progress = Boundary, Required = Boundary + 1L });

        long granted = 0;
        quests.RewardGranted += (_, experience) => granted = experience;
        Invoke(quests, "OnQuestRewardGranted", new QuestRewardGrantedPacket { QuestId = "q", Experience = Boundary, TotalExperience = Boundary + 2L });

        ClientQuestView.Objective objective = quests.GetOrderedQuests()[0].Objectives[0];
        Assert.AreEqual(Boundary, objective.Progress);
        Assert.AreEqual(Boundary + 1L, objective.Required);
        Assert.AreEqual(Boundary, granted);
        Assert.AreEqual(Boundary + 2L, quests.TotalExperience);
    }

    private static void Invoke(object target, string methodName, object packet)
    {
        MethodInfo method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method, methodName);
        method.Invoke(target, new[] { packet });
    }
}
