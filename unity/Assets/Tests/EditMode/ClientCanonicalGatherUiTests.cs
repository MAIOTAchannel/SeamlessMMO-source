using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using LiteNetLib;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public sealed class ClientCanonicalGatherUiTests
{
    private readonly List<GameObject> _createdObjects = new();

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject gameObject in _createdObjects)
            if (gameObject != null)
                UnityEngine.Object.DestroyImmediate(gameObject);
        _createdObjects.Clear();
    }

    [Test]
    public void Kind3CanonicalStateThenTerminal_CompletesGatherUiOnceAfterCommittedState()
    {
        Fixture fixture = CreateFixture(withPresenter: true);
        ProgressStateBatchBeginPacket batch = FreezeGather(fixture.Client, revision: 1);
        SetPrivateField(fixture.Presenter, "_gathering", true);
        int completionCount = 0;
        ClientGatherResultView completion = null;
        fixture.Inventory.GatherCompleted += result => { completionCount++; completion = result; };

        ProgressStateBatchBeginPacket invalidation = FullInvalidation(batch.BatchSequence, 2);
        InvokePrivate(fixture.Client, "OnProgressBatchBegin", invalidation, null);
        FeedFullInvalidationState(fixture);
        InvokePrivate(fixture.Client, "OnProgressBatchEnd", End(invalidation), null);
        Assert.AreEqual(3L, fixture.Inventory.GetSlots()[0].Count, "Kind 3 state is committed before its terminal.");

        ProgressTerminalPacket terminal = Terminal(batch, "Ok", recorded: true, nextSequence: batch.RequestedSequence + 1, revision: 2);
        InvokePrivate(fixture.Client, "OnProgressTerminal", terminal, null);
        InvokePrivate(fixture.Client, "OnProgressTerminal", terminal, null);

        Assert.AreEqual(1, completionCount);
        Assert.IsTrue(completion.IsCanonicalV2);
        Assert.IsTrue(completion.Recorded);
        Assert.AreEqual("Ok", completion.Outcome);
        Assert.IsFalse(completion.QuantityKnown);
        Assert.IsTrue(completion.IsGranted);
        Assert.IsFalse((bool)GetPrivateField(fixture.Presenter, "_gathering"));
        Assert.AreEqual("採取が完了しました。", GetPrivateField(fixture.Presenter, "_feedback"));
        Assert.IsNull(fixture.Client.PendingProgressCommand);
    }

    [Test]
    public void WrongOldAndDuplicateTerminal_HaveNoGatherUiEffect()
    {
        Fixture fixture = CreateFixture(withPresenter: true);
        ProgressStateBatchBeginPacket batch = FreezeGather(fixture.Client, revision: 5);
        SetPrivateField(fixture.Presenter, "_gathering", true);
        int completionCount = 0;
        fixture.Inventory.GatherCompleted += _ => completionCount++;
        long beforeCount = fixture.Inventory.GetSlots()[0].Count;

        InvokePrivate(fixture.Client, "OnProgressTerminal", Terminal(batch, "Ok", true, batch.RequestedSequence + 1, 5, operation: "UseItem"), null);
        InvokePrivate(fixture.Client, "OnProgressTerminal", Terminal(batch, "Ok", true, batch.RequestedSequence + 2, 5), null);
        InvokePrivate(fixture.Client, "OnProgressTerminal", Terminal(batch, "Ok", true, batch.RequestedSequence + 1, 5), CreatePeerSentinel());
        Assert.AreEqual(0, completionCount);
        Assert.IsTrue((bool)GetPrivateField(fixture.Presenter, "_gathering"));
        Assert.AreEqual(beforeCount, fixture.Inventory.GetSlots()[0].Count);

        ProgressTerminalPacket exactReplay = Terminal(batch, "Ok", true, batch.RequestedSequence + 1, 5);
        InvokePrivate(fixture.Client, "OnProgressTerminal", exactReplay, null);
        InvokePrivate(fixture.Client, "OnProgressTerminal", exactReplay, null);

        Assert.AreEqual(1, completionCount);
        Assert.IsFalse((bool)GetPrivateField(fixture.Presenter, "_gathering"));
        Assert.AreEqual(beforeCount, fixture.Inventory.GetSlots()[0].Count);
    }

    [TestCase("Cooldown", true)]
    [TestCase("ConsumerSuperseded", false)]
    public void AuthoritativeFailure_ClearsGatherWaitWithoutInventingGain(string outcome, bool recorded)
    {
        Fixture fixture = CreateFixture(withPresenter: true);
        ProgressStateBatchBeginPacket batch = FreezeGather(fixture.Client, revision: 4);
        SetPrivateField(fixture.Presenter, "_gathering", true);
        ClientGatherResultView completion = null;
        fixture.Inventory.GatherCompleted += result => completion = result;
        long beforeCount = fixture.Inventory.GetSlots()[0].Count;

        InvokePrivate(fixture.Client, "OnProgressTerminal", Terminal(batch, outcome, recorded,
            recorded ? batch.RequestedSequence + 1 : batch.RequestedSequence, 4), null);

        Assert.IsNotNull(completion);
        Assert.IsTrue(completion.IsCanonicalV2);
        Assert.AreEqual(recorded, completion.Recorded);
        Assert.AreEqual(outcome, completion.Outcome);
        Assert.IsFalse(completion.QuantityKnown);
        Assert.IsFalse(completion.IsGranted);
        Assert.AreEqual(beforeCount, fixture.Inventory.GetSlots()[0].Count);
        Assert.IsFalse((bool)GetPrivateField(fixture.Presenter, "_gathering"));
        Assert.AreEqual("採取できませんでした。", GetPrivateField(fixture.Presenter, "_feedback"));
    }

    [Test]
    public void GatherCompletionListenerThrow_PreservesPendingAndLatchesRecovery()
    {
        Fixture fixture = CreateFixture(withPresenter: false);
        ProgressStateBatchBeginPacket batch = FreezeGather(fixture.Client, revision: 3);
        fixture.Inventory.GatherCompleted += _ => throw new InvalidOperationException("test listener failure");

        Assert.DoesNotThrow(() => InvokePrivate(fixture.Client, "OnProgressTerminal",
            Terminal(batch, "Cooldown", true, batch.RequestedSequence + 1, 3), null));

        Assert.IsTrue(fixture.Client.RecoveryRequired);
        Assert.IsNotNull(fixture.Client.PendingProgressCommand);
    }

    [Test]
    public void LegacyGatherResult_KeepsMaterialAndQuantityPresentation()
    {
        Fixture fixture = CreateFixture(withPresenter: true);
        SetPrivateField(fixture.Presenter, "_gathering", true);
        ClientGatherResultView completion = null;
        fixture.Inventory.GatherCompleted += result => completion = result;

        InvokePrivate(fixture.Inventory, "OnGatherResult", new GatherResultPacket
        {
            MaterialId = "material_wood", Result = 0, GrantedCount = 0,
        });

        Assert.IsFalse((bool)GetPrivateField(fixture.Presenter, "_gathering"));
        Assert.AreEqual("採取成功: 木材 x1", GetPrivateField(fixture.Presenter, "_feedback"));
        Assert.IsTrue(completion.QuantityKnown);
        Assert.IsTrue(completion.IsGranted);
    }

    [Test]
    public void InventorySubscription_RebindsOnceAndDetachesWhenDestroyed()
    {
        GameObject firstClientObject = new("First Client");
        GameObject inventoryObject = new("Detached Inventory");
        _createdObjects.Add(firstClientObject);
        _createdObjects.Add(inventoryObject);
        Client first = firstClientObject.AddComponent<Client>();
        ClientInventorySystem inventory = inventoryObject.AddComponent<ClientInventorySystem>();
        InvokeLifecycle(inventory, "Awake");
        InvokeLifecycle(inventory, "Start");
        Assert.AreEqual(1, ProgressCompletionListenerCount(first));

        UnityEngine.Object.DestroyImmediate(firstClientObject);
        GameObject secondClientObject = new("Second Client");
        _createdObjects.Add(secondClientObject);
        Client second = secondClientObject.AddComponent<Client>();
        InvokeLifecycle(inventory, "Start");

        Assert.AreSame(second, GetPrivateField(inventory, "_commandClient"));
        Assert.AreEqual(0, ProgressCompletionListenerCount(first));
        Assert.AreEqual(1, ProgressCompletionListenerCount(second));

        InvokeLifecycle(inventory, "OnDestroy");
        UnityEngine.Object.DestroyImmediate(inventoryObject);
        Assert.AreEqual(0, ProgressCompletionListenerCount(second));
    }

    private Fixture CreateFixture(bool withPresenter)
    {
        GameObject gameObject = new("Canonical Gather UI Client");
        _createdObjects.Add(gameObject);
        Client client = gameObject.AddComponent<Client>();
        InvokeLifecycle(client, "Awake");
        ClientInventorySystem inventory = gameObject.GetComponent<ClientInventorySystem>() ?? gameObject.AddComponent<ClientInventorySystem>();
        ClientStatusSystem status = gameObject.GetComponent<ClientStatusSystem>() ?? gameObject.AddComponent<ClientStatusSystem>();
        ClientQuestSystem quest = gameObject.GetComponent<ClientQuestSystem>() ?? gameObject.AddComponent<ClientQuestSystem>();
        ClientSkillSystem skill = gameObject.GetComponent<ClientSkillSystem>() ?? gameObject.AddComponent<ClientSkillSystem>();
        InvokeLifecycle(inventory, "Awake");
        InvokeLifecycle(inventory, "Start");

        WorldInteractionPresenter presenter = null;
        if (withPresenter)
        {
            presenter = gameObject.AddComponent<WorldInteractionPresenter>();
            InvokeLifecycle(presenter, "Awake");
        }
        return new Fixture { Client = client, Inventory = inventory, Status = status, Quest = quest, Skill = skill, Presenter = presenter };
    }

    private static ProgressStateBatchBeginPacket FreezeGather(Client client, long revision)
    {
        const string userId = "gather-ui";
        const string sessionId = "99999999-9999-9999-9999-999999999999";
        SetPrivateField(client, "_userId", userId);
        SetPrivateField(client, "<SessionId>k__BackingField", sessionId);
        ClientProgressCommandState state = (ClientProgressCommandState)GetPrivateField(client, "_progressCommands");
        ClientProgressIdentity identity = new(userId, sessionId);
        Assert.IsTrue(state.ApplyAccepted(identity, 2, 7, 11, revision));
        Assert.IsTrue(state.TryGetNextMetadata(identity, out ClientProgressCommandMetadata metadata));
        Assert.IsTrue(state.TryFreezePending(identity, "Gather", metadata, new byte[] { 1 }, out _));
        Type attemptType = typeof(Client).GetNestedType("ProgressReconnectAttempt", BindingFlags.NonPublic);
        object attempt = Activator.CreateInstance(attemptType, nonPublic: true);
        SetPrivateField(attempt, "Generation", 1);
        SetPrivateField(client, "_progressConnectionGeneration", 1);
        SetPrivateField(client, "_progressAcceptedGeneration", 1);
        SetPrivateField(client, "_progressReconnect", attempt);
        client.GetType().GetProperty("CurrentSessionState", BindingFlags.Instance | BindingFlags.Public)?.SetValue(client, Client.SessionState.Connected);
        return new ProgressStateBatchBeginPacket { BatchSequence = 1, CommandEpoch = metadata.CommandEpoch, RequestedSequence = metadata.Sequence };
    }

    private static ProgressStateBatchBeginPacket FullInvalidation(long sequence, long revision) => new()
    {
        ProtocolVersion = 2, BatchSequence = sequence, Kind = 3, ProgressRevision = revision, ChangedDomainMask = 127,
        InventorySlotCount = 24, EquipmentSlotCount = 3, CurrencyCount = 1, StatusCount = 1, QuestCount = Client.CatalogQuestCount, QuestObjectiveCount = Client.CatalogQuestObjectiveCount,
        SkillCount = Client.CatalogSkillCount, SkillLoadoutCount = 6, CompendiumCount = Client.CatalogItemCount,
    };

    private static ProgressStateBatchEndPacket End(ProgressStateBatchBeginPacket begin) => new()
    {
        ProtocolVersion = begin.ProtocolVersion, BatchSequence = begin.BatchSequence, Kind = begin.Kind, Operation = begin.Operation,
        CommandEpoch = begin.CommandEpoch, RequestedSequence = begin.RequestedSequence, ProgressRevision = begin.ProgressRevision,
        ChangedDomainMask = begin.ChangedDomainMask, InventorySlotCount = begin.InventorySlotCount, EquipmentSlotCount = begin.EquipmentSlotCount,
        CurrencyCount = begin.CurrencyCount, StatusCount = begin.StatusCount, QuestCount = begin.QuestCount, QuestObjectiveCount = begin.QuestObjectiveCount,
        SkillCount = begin.SkillCount, SkillLoadoutCount = begin.SkillLoadoutCount, CompendiumCount = begin.CompendiumCount,
        ShopCatalogCount = begin.ShopCatalogCount, RecipeCount = begin.RecipeCount, RecipeIngredientCount = begin.RecipeIngredientCount,
    };

    private static ProgressTerminalPacket Terminal(ProgressStateBatchBeginPacket batch, string outcome, bool recorded, long nextSequence, long revision, string operation = "Gather") => new()
    {
        ProtocolVersion = 2, Operation = operation, Outcome = outcome, Recorded = recorded, CommandEpoch = batch.CommandEpoch,
        RequestedSequence = batch.RequestedSequence, NextSequence = nextSequence, ProgressRevision = revision,
    };

    private static void FeedFullInvalidationState(Fixture fixture)
    {
        for (int index = 0; index < 24; index++)
            InvokePrivate(fixture.Inventory, "OnInventorySlotStateFromPeer", new InventorySlotStatePacket { SlotIndex = index, ItemId = index == 0 ? "material_wood" : string.Empty, Count = index == 0 ? 3 : 0 }, null);
        for (int index = 0; index < 3; index++)
            InvokePrivate(fixture.Inventory, "OnEquipmentSlotStateFromPeer", new EquipmentSlotStatePacket { EquipSlot = index, ItemId = string.Empty }, null);
        InvokePrivate(fixture.Inventory, "OnCurrencyStateFromPeer", new CurrencyStatePacket { Gold = 10 }, null);
        InvokePrivate(fixture.Status, "OnStatusStateFromPeer", new StatusStatePacket { Level = 2, ExperienceToNextLevel = 100, MaxHealth = 100, CurrentHealth = 100, MaxMana = 40, CurrentMana = 40, Attack = 10, Class = 1 }, null);
        int[] objectiveCounts = { 2, 1, 1, 3, 3, 3 };
        for (int quest = 0; quest < objectiveCounts.Length; quest++)
        {
            InvokePrivate(fixture.Quest, "OnQuestStateFromPeer", new QuestStatePacket { QuestId = "q" + quest, Status = 0, Title = "Q", Summary = "S", ObjectiveCount = objectiveCounts[quest] }, null);
            for (int objective = 0; objective < objectiveCounts[quest]; objective++)
                InvokePrivate(fixture.Quest, "OnQuestObjectiveStateFromPeer", new QuestObjectiveStatePacket { QuestId = "q" + quest, ObjectiveIndex = objective, Description = "D", Required = 1 }, null);
        }
        for (int index = 0; index < 10; index++)
            InvokePrivate(fixture.Skill, "OnSkillStateFromPeer", new SkillStatePacket { SkillId = "s" + index, Name = "S", Description = "D" }, null);
        for (int index = 0; index < 6; index++)
            InvokePrivate(fixture.Skill, "OnSkillLoadoutStateFromPeer", new SkillLoadoutStatePacket { Slot = index, SkillId = string.Empty }, null);
        for (int index = 0; index < Client.CatalogItemCount; index++)
            InvokePrivate(fixture.Inventory, "OnCompendiumEntryStateFromPeer", new CompendiumEntryStatePacket { EntryId = "c" + index, Name = "C" }, null);
    }

    private static NetPeer CreatePeerSentinel() => (NetPeer)FormatterServices.GetUninitializedObject(typeof(NetPeer));
    private static int ProgressCompletionListenerCount(Client client)
    {
        Delegate listeners = (Delegate)typeof(Client).GetField("ProgressCommandCompleted", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(client);
        return listeners?.GetInvocationList().Length ?? 0;
    }
    private static object GetPrivateField(object instance, string name) => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(instance);
    private static void SetPrivateField(object instance, string name, object value) => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.SetValue(instance, value);
    private static void InvokeLifecycle(object instance, string methodName) => instance.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(instance, null);
    private static void InvokePrivate(object instance, string methodName, params object[] arguments) => instance.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(instance, arguments);

    private sealed class Fixture { internal Client Client; internal ClientInventorySystem Inventory; internal ClientStatusSystem Status; internal ClientQuestSystem Quest; internal ClientSkillSystem Skill; internal WorldInteractionPresenter Presenter; }
}
