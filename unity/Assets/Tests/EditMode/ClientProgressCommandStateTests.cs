using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;

/// <summary>v2 の exact command bytes、再接続、terminal の Client 接続順を固定する EditMode 検証。</summary>
[TestFixture]
public class ClientProgressCommandStateTests
{
    private readonly List<GameObject> _createdObjects = new();

    [TearDown]
    public void TearDown()
    {
        SetPrepareFailureHook(0, false);
        foreach (GameObject gameObject in _createdObjects)
        {
            if (gameObject != null)
                UnityEngine.Object.DestroyImmediate(gameObject);
        }

        _createdObjects.Clear();
    }

    [Test]
    public void FourteenCommands_FreezeMetadataAndExactNetPacketProcessorBytes()
    {
        const long boundary = (long)int.MaxValue + 1;
        var identity = new ClientProgressIdentity("alice", "11111111-1111-1111-1111-111111111111");

        foreach ((string operation, IClientProgressCommandPacket packet) in Commands(boundary))
        {
            var state = new ClientProgressCommandState();
            Assert.IsTrue(state.ApplyAccepted(identity, 2, boundary, boundary + 1, boundary + 2));
            Assert.IsTrue(state.TryGetNextMetadata(identity, out ClientProgressCommandMetadata metadata));

            packet.ProtocolVersion = metadata.ProtocolVersion;
            packet.CommandEpoch = metadata.CommandEpoch;
            packet.Sequence = metadata.Sequence;
            packet.ExpectedProgressRevision = metadata.ExpectedProgressRevision;
            byte[] exactBytes = Serialize(packet);

            Assert.IsTrue(state.TryFreezePending(identity, operation, metadata, exactBytes, out ClientProgressPendingCommand frozen));
            CollectionAssert.AreEqual(exactBytes, frozen.SerializedBytes, operation);
            Assert.AreEqual(boundary, frozen.Metadata.CommandEpoch, operation);
            Assert.AreEqual(boundary + 1, frozen.Metadata.Sequence, operation);
            Assert.AreEqual(boundary + 2, frozen.Metadata.ExpectedProgressRevision, operation);

            // 再接続では DTO を組み直さず、保存済みの同じ wire bytes だけを送る。
            Assert.IsTrue(state.ApplyAccepted(identity, 2, boundary + 10, boundary + 11, boundary + 12));
            Assert.IsTrue(state.TryGetPendingForResume(identity, out byte[] retry));
            CollectionAssert.AreEqual(exactBytes, retry, operation);
        }
    }

    [Test]
    public void Pending_BlocksDifferentIdentityAndMismatchedOrUnknownTerminalWithoutClearing()
    {
        var alice = new ClientProgressIdentity("alice", "11111111-1111-1111-1111-111111111111");
        var bob = new ClientProgressIdentity("bob", "22222222-2222-2222-2222-222222222222");
        var state = new ClientProgressCommandState();
        Assert.IsTrue(state.ApplyAccepted(alice, 2, 7, 9, 3));
        Assert.IsTrue(state.TryGetNextMetadata(alice, out ClientProgressCommandMetadata metadata));
        Assert.IsTrue(state.TryFreezePending(alice, "UseItem", metadata, new byte[] { 1, 2, 3 }, out _));

        Assert.IsTrue(state.ApplyAccepted(bob, 2, 8, 1, 4));
        Assert.IsFalse(state.TryGetPendingForResume(bob, out _), "別 account/auth へ旧 command を送らない。");
        Assert.IsFalse(state.TryGetNextMetadata(bob, out _), "pending が残る間に別 command を作らない。");
        Assert.IsFalse(state.TryCompleteTerminal(bob, Terminal("UseItem", 7, 9, "Ok", true, 10, 4), out _));
        Assert.IsTrue(state.HasPendingCommand);

        Assert.IsTrue(state.ApplyAccepted(alice, 2, 8, 1, 4));
        Assert.IsFalse(state.TryCompleteTerminal(alice, Terminal("UseItem", 7, 10, "Ok", true, 10, 4), out _));
        Assert.IsFalse(state.TryCompleteTerminal(alice, Terminal("UseItem", 7, 9, "Unknown", false, 10, 4), out _));
        Assert.IsFalse(state.TryCompleteTerminal(alice, Terminal("UseItem", 7, 9, "Unavailable", false, 10, 4), out _));
        Assert.IsTrue(state.HasPendingCommand);
    }

    [Test]
    public void RecordedReplay_ClearsFrozenPendingWithoutRollingCommittedRevisionBack()
    {
        var identity = new ClientProgressIdentity("alice", "11111111-1111-1111-1111-111111111111");
        var state = new ClientProgressCommandState();
        Assert.IsTrue(state.ApplyAccepted(identity, 2, 5, 9, 10));
        Assert.IsTrue(state.TryGetNextMetadata(identity, out ClientProgressCommandMetadata metadata));
        Assert.IsTrue(state.TryFreezePending(identity, "UseItem", metadata, new byte[] { 1 }, out ClientProgressPendingCommand frozen));

        Assert.IsTrue(state.TryMatchTerminal(identity, Terminal("UseItem", 5, 9, "Ok", true, 10, 9), out ClientProgressPendingCommand matched));
        Assert.AreEqual(frozen.Operation, matched.Operation);
        Assert.IsTrue(state.CompleteMatchedTerminal(matched, Terminal("UseItem", 5, 9, "Ok", true, 10, 9)));
        Assert.IsFalse(state.HasPendingCommand);
        Assert.AreEqual(10, state.ProgressRevision, "older recorded replay must not roll a committed invalidation back.");
    }

    [Test]
    public void AcceptedIdentityAndMetadata_RequireCanonicalSessionAndBoundedSequence()
    {
        var state = new ClientProgressCommandState();
        Assert.IsFalse(state.ApplyAccepted(new ClientProgressIdentity("alice", "11111111-1111-1111-1111-111111111111"), 2, 1, long.MaxValue, 0));
        Assert.IsFalse(state.ApplyAccepted(new ClientProgressIdentity(new string('u', 129), "11111111-1111-1111-1111-111111111111"), 2, 1, 1, 0));
        Assert.IsFalse(state.ApplyAccepted(new ClientProgressIdentity("alice", "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa".ToUpperInvariant()), 2, 1, 1, 0));
        Assert.IsTrue(state.ApplyAccepted(new ClientProgressIdentity("alice", "11111111-1111-1111-1111-111111111111"), 2, 1, 1, 0));
    }

    [Test]
    public void AcceptedSameIdentityCannotRollAppliedRevisionBackAndTerminalRejectsMaxSequence()
    {
        var alice = new ClientProgressIdentity("alice", "11111111-1111-1111-1111-111111111111");
        var bob = new ClientProgressIdentity("bob", "22222222-2222-2222-2222-222222222222");
        var state = new ClientProgressCommandState();
        Assert.IsTrue(state.ApplyAccepted(alice, 2, 4, 8, 9));
        Assert.IsFalse(state.ApplyAccepted(alice, 2, 5, 9, 8));
        Assert.IsTrue(state.ApplyAccepted(bob, 2, 5, 9, 8), "different identity starts a new login baseline.");
        Assert.IsTrue(state.TryGetNextMetadata(bob, out ClientProgressCommandMetadata metadata));
        Assert.IsTrue(state.TryFreezePending(bob, "UseItem", metadata, new byte[] { 1 }, out _));
        Assert.IsFalse(state.TryMatchTerminal(bob, Terminal("UseItem", 5, 9, "Ok", true, long.MaxValue, 9), out _));
    }

    [Test]
    public void ProgressRequestValidationRejectsGenericTypeAndInvalidScalarsBeforeSerialization()
    {
        MethodInfo validate = typeof(Client).GetMethod("IsValidProgressRequest", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.IsFalse((bool)validate.Invoke(null, new object[] { "UseItem", new ShopBuyRequestPacket { ItemId = "potion", Count = 1 } }));
        Assert.IsFalse((bool)validate.Invoke(null, new object[] { "UseItem", new InventoryUseRequestPacket { SlotIndex = 24 } }));
        Assert.IsFalse((bool)validate.Invoke(null, new object[] { "Buy", new ShopBuyRequestPacket { ItemId = new string('x', 129), Count = 1 } }));
        Assert.IsFalse((bool)validate.Invoke(null, new object[] { "Buy", new ShopBuyRequestPacket { ItemId = new string('\u00e9', 65), Count = 1 } }), "UTF-8 byte bound applies before serialization.");
        Assert.IsFalse((bool)validate.Invoke(null, new object[] { "Buy", new ShopBuyRequestPacket { ItemId = "bad\ud800", Count = 1 } }), "unpaired surrogate must not be serialized or frozen.");
        Assert.IsTrue((bool)validate.Invoke(null, new object[] { "UseItem", new InventoryUseRequestPacket { SlotIndex = 23 } }));
    }

    [Test]
    public void CanonicalStatePackets_AreExplicitlyMarkedForProgressBatchRouting()
    {
        Assert.IsInstanceOf<IClientInventoryProgressStatePacket>(new InventorySlotStatePacket());
        Assert.IsInstanceOf<IClientStatusProgressStatePacket>(new StatusStatePacket());
        Assert.IsInstanceOf<IClientQuestProgressStatePacket>(new QuestStatePacket());
        Assert.IsInstanceOf<IClientSkillProgressStatePacket>(new SkillStatePacket());
    }

    [Test]
    public void FourteenCommands_UseOnlyTheirContractualChangedDomainMasks()
    {
        (string operation, int mask)[] expected =
        {
            ("UseItem", 1), ("DiscardItem", 1), ("Craft", 1), ("Craft", 65), ("Craft", 17), ("Craft", 81),
            ("Gather", 1), ("Gather", 65), ("Gather", 17), ("Gather", 81),
            ("Equip", 3), ("Equip", 19), ("Unequip", 3), ("Buy", 5), ("Sell", 5), ("SetCharacterClass", 8),
            ("AcceptQuest", 16), ("AbandonQuest", 16), ("ClaimQuestReward", 24), ("UnlockSkill", 40), ("AssignSkillLoadout", 32),
        };
        MethodInfo isExpected = typeof(Client).GetMethod("IsExpectedCommandMask", BindingFlags.Static | BindingFlags.NonPublic);
        foreach ((string operation, int mask) in expected)
            Assert.IsTrue((bool)isExpected.Invoke(null, new object[] { operation, mask }), operation + "/" + mask);
        Assert.IsFalse((bool)isExpected.Invoke(null, new object[] { "UseItem", 3 }));
        Assert.IsFalse((bool)isExpected.Invoke(null, new object[] { "ClaimQuestReward", 16 }));
        Assert.IsFalse((bool)isExpected.Invoke(null, new object[] { "AssignSkillLoadout", 40 }));
    }

    [TestCase(17)]
    [TestCase(81)]
    public void GatherQuestBatch_AtomicallyPublishesInventoryQuestAndOptionalCompendiumBeforeOneTerminal(int mask)
    {
        AtomicFixture fixture = CreateAtomicFixture();
        ProgressStateBatchBeginPacket batch = CreatePendingCommandHeader(fixture.Client, "Gather", mask, 1);
        Type attemptType = typeof(Client).GetNestedType("ProgressReconnectAttempt", BindingFlags.NonPublic);
        object attempt = Activator.CreateInstance(attemptType, nonPublic: true);
        SetPrivateField(attempt, "Generation", 1);
        SetPrivateField(fixture.Client, "_progressConnectionGeneration", 1);
        SetPrivateField(fixture.Client, "_progressAcceptedGeneration", 1);
        SetPrivateField(fixture.Client, "_progressReconnect", attempt);
        fixture.Client.GetType().GetProperty("CurrentSessionState", BindingFlags.Instance | BindingFlags.Public)
            ?.SetValue(fixture.Client, Client.SessionState.Connected);

        int inventoryEvents = 0, questEvents = 0, completions = 0;
        bool firstObserverSawCompleteState = false, terminalSawCompleteState = false;
        bool CompleteState() => fixture.Inventory.GetSlots()[0].ItemId == "material_herb" &&
            fixture.Inventory.GetSlots()[0].Count == 1 &&
            fixture.Quest.GetOrderedQuests().Count == Client.CatalogQuestCount &&
            fixture.Quest.GetOrderedQuests()[5].Objectives[0].Progress == 1 &&
            (mask == 17 || fixture.Inventory.GetCompendiumEntries().Count == Client.CatalogItemCount);
        fixture.Inventory.InventoryChanged += () =>
        {
            inventoryEvents++;
            firstObserverSawCompleteState = CompleteState();
        };
        fixture.Quest.QuestsChanged += () => questEvents++;
        fixture.Client.ProgressCommandCompleted += (_, _) =>
        {
            completions++;
            terminalSawCompleteState = CompleteState();
        };

        InvokePrivate(fixture.Client, "OnProgressBatchBegin", batch, null);
        Assert.IsFalse(fixture.Client.RecoveryRequired);
        for (int slot = 0; slot < ClientInventorySystem.SlotCount; slot++)
            InvokePrivate(fixture.Inventory, "OnInventorySlotStateFromPeer", new InventorySlotStatePacket
            {
                SlotIndex = slot, ItemId = slot == 0 ? "material_herb" : string.Empty,
                Count = slot == 0 ? 1 : 0,
            }, null);
        int[] objectiveCounts = { 2, 1, 1, 3, 3, 3 };
        for (int quest = 0; quest < objectiveCounts.Length; quest++)
        {
            string questId = quest == 5 ? "q_startertown_exploration" : "q" + quest;
            InvokePrivate(fixture.Quest, "OnQuestStateFromPeer", new QuestStatePacket
            {
                QuestId = questId, Title = quest == 5 ? "exploration" : "quest",
                ObjectiveCount = objectiveCounts[quest], Status = quest == 5 ? 1 : 0,
            }, null);
            for (int objective = 0; objective < objectiveCounts[quest]; objective++)
                InvokePrivate(fixture.Quest, "OnQuestObjectiveStateFromPeer", new QuestObjectiveStatePacket
                {
                    QuestId = questId, ObjectiveIndex = objective, Description = "objective",
                    Progress = quest == 5 && objective == 0 ? 1 : 0, Required = 1,
                }, null);
        }
        if (mask == 81)
            for (int item = 0; item < Client.CatalogItemCount; item++)
                InvokePrivate(fixture.Inventory, "OnCompendiumEntryStateFromPeer", new CompendiumEntryStatePacket
                {
                    EntryId = "item" + item, Name = "item", IsDiscovered = item == 0,
                }, null);
        MethodInfo validateStages = typeof(Client).GetMethod("ValidateProgressStages", BindingFlags.Instance | BindingFlags.NonPublic);
        SetPrivateField(fixture.Quest, "_stageQuest", false);
        Assert.IsFalse((bool)validateStages.Invoke(fixture.Client, new object[] { batch, null }),
            "a counted Quest packet set must still mark its domain as staged");
        SetPrivateField(fixture.Quest, "_stageQuest", true);
        if (mask == 81)
        {
            SetPrivateField(fixture.Inventory, "_stageCompendium", false);
            Assert.IsFalse((bool)validateStages.Invoke(fixture.Client, new object[] { batch, null }),
                "a counted Compendium packet set must still mark its domain as staged");
            SetPrivateField(fixture.Inventory, "_stageCompendium", true);
        }
        Assert.AreEqual(0, inventoryEvents);
        Assert.AreEqual(0, questEvents);
        InvokePrivate(fixture.Client, "OnProgressBatchEnd", End(batch), null);
        Assert.IsFalse(fixture.Client.RecoveryRequired, "all changed domains must stage before the terminal");
        Assert.AreEqual(0, inventoryEvents);
        Assert.AreEqual(0, questEvents);
        ProgressTerminalPacket terminal = Terminal("Gather", batch.CommandEpoch, batch.RequestedSequence,
            "Ok", true, batch.RequestedSequence + 1, batch.ProgressRevision);
        InvokePrivate(fixture.Client, "OnProgressTerminal", terminal, null);
        InvokePrivate(fixture.Client, "OnProgressTerminal", terminal, null);

        Assert.IsTrue(firstObserverSawCompleteState, "the first publish observer sees both live roots");
        Assert.IsTrue(terminalSawCompleteState, "the completion sees the same committed state");
        Assert.AreEqual(1, inventoryEvents);
        Assert.AreEqual(1, questEvents);
        Assert.AreEqual(1, completions);
        Assert.IsNull(fixture.Client.PendingProgressCommand);
        Assert.IsFalse(fixture.Client.RecoveryRequired);
    }

    [Test]
    public void BatchCountMatrix_AcceptsOnlyFullCommandAndInvalidationContracts()
    {
        MethodInfo validate = typeof(Client).GetMethod("ValidateBatchCounts", BindingFlags.Static | BindingFlags.NonPublic);
        var stage = new CountingStage();
        var stages = new List<IClientProgressStateStage> { stage };

        ProgressStateBatchBeginPacket full = Batch(1, string.Empty, 255, 24, 3, 1, 1, Client.CatalogQuestCount, Client.CatalogQuestObjectiveCount, Client.CatalogSkillCount, 6, Client.CatalogItemCount, Client.CatalogItemCount, Client.CatalogRecipeCount, Client.CatalogRecipeIngredientCount);
        stage.Set(full);
        Assert.IsTrue(ValidateCounts(validate, stages, full));

        ProgressStateBatchBeginPacket command = Batch(2, "UseItem", 1, 24, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        stage.Set(command);
        Assert.IsTrue(ValidateCounts(validate, stages, command));
        command.InventorySlotCount = 1;
        stage.Set(command);
        Assert.IsFalse(ValidateCounts(validate, stages, command), "UseItem の差分 1 件は whole-state contract ではない。");
        command.InventorySlotCount = 24;
        command.EquipmentSlotCount = 1;
        stage.Set(command);
        Assert.IsFalse(ValidateCounts(validate, stages, command), "non-target count must reject the batch.");

        ProgressStateBatchBeginPacket invalidation = Batch(3, string.Empty, 127, 24, 3, 1, 1, Client.CatalogQuestCount, Client.CatalogQuestObjectiveCount, Client.CatalogSkillCount, 6, Client.CatalogItemCount, 0, 0, 0);
        stage.Set(invalidation);
        Assert.IsTrue(ValidateCounts(validate, stages, invalidation));
        invalidation.ShopCatalogCount = 1;
        stage.Set(invalidation);
        Assert.IsFalse(ValidateCounts(validate, stages, invalidation));
    }

    [Test]
    public void InventoryStage_DuplicateAndMalformedPacketsRejectWithoutMutatingLiveSlots()
    {
        GameObject objectWithInventory = new("Inventory");
        _createdObjects.Add(objectWithInventory);
        ClientInventorySystem inventory = objectWithInventory.AddComponent<ClientInventorySystem>();
        InvokeLifecycle(inventory, "Awake");
        long liveCount = inventory.GetSlots()[0].Count;

        inventory.BeginProgressStage(null, 1, false);
        InvokePrivate(inventory, "OnInventorySlotStateFromPeer", new InventorySlotStatePacket { SlotIndex = 0, ItemId = "potion", Count = 4L }, null);
        InvokePrivate(inventory, "OnInventorySlotStateFromPeer", new InventorySlotStatePacket { SlotIndex = 0, ItemId = "potion", Count = 5L }, null);
        Assert.IsFalse(inventory.ValidateProgressStage(false, out _), "duplicate state packet must invalidate the open batch.");
        Assert.AreEqual(liveCount, inventory.GetSlots()[0].Count, "open batch cannot mutate live UI state.");

        inventory.BeginProgressStage(null, 2, false);
        Assert.DoesNotThrow(() => InvokePrivate(inventory, "OnCompendiumEntryStateFromPeer", null, null));
        Assert.IsFalse(inventory.ValidateProgressStage(false, out _), "malformed state packet must latch the stage instead of throwing.");
    }

    [Test]
    public void ProgressPacketValidation_AcceptsFiveQuestObjectivesAndRejectsSix()
    {
        MethodInfo validate = typeof(Client).GetMethod("IsValidProgressStatePacket", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.IsNotNull(validate);

        bool IsValid(IClientProgressStatePacket packet) => (bool)validate.Invoke(null, new object[] { packet });

        Assert.IsTrue(IsValid(new QuestStatePacket { QuestId = "quest-five", ObjectiveCount = 5, Status = 0 }));
        Assert.IsTrue(IsValid(new QuestObjectiveStatePacket { QuestId = "quest-five", ObjectiveIndex = 4, Description = "objective", Required = 1 }));
        Assert.IsFalse(IsValid(new QuestStatePacket { QuestId = "quest-six", ObjectiveCount = 6, Status = 0 }));
        Assert.IsFalse(IsValid(new QuestObjectiveStatePacket { QuestId = "quest-six", ObjectiveIndex = 5, Description = "objective", Required = 1 }));
    }

    [Test]
    public void QuestProgressStage_UsesTheSharedFiveObjectiveLimit()
    {
        Assert.IsTrue(ClientQuestSystem.IsValidQuestObjectiveCount(Client.MaxQuestObjectivesPerQuest));
        Assert.IsFalse(ClientQuestSystem.IsValidQuestObjectiveCount(Client.MaxQuestObjectivesPerQuest + 1));
    }

    [Test]
    public void KnownTerminalOutcomes_RequireRecordedOperationSpecificOrExplicitUnrecordedResults()
    {
        foreach (var command in Commands(1))
        {
            string operation = command.Operation;
            Assert.IsTrue(ClientProgressCommandState.IsKnownTerminal(Terminal(operation, 1, 1, "Ok", true, 2, 1)), operation);
            Assert.IsFalse(ClientProgressCommandState.IsKnownTerminal(Terminal(operation, 1, 1, "Unknown", false, 1, 0)), operation);
        }
        Assert.IsTrue(ClientProgressCommandState.IsKnownTerminal(Terminal("Gather", 1, 1, "Cooldown", true, 2, 1)));
        Assert.IsFalse(ClientProgressCommandState.IsKnownTerminal(Terminal("UseItem", 1, 1, "Cooldown", true, 2, 1)));
        Assert.IsTrue(ClientProgressCommandState.IsKnownTerminal(Terminal("UseItem", 1, 1, "SequenceOutOfOrder", false, 1, 0)));
    }

    [Test]
    public void ClientPacketRouting_PreservesPendingAcrossAcceptedAndPublishesSuccessAfterCanonicalState()
    {
        GameObject clientObject = new("Client");
        _createdObjects.Add(clientObject);
        Client client = clientObject.AddComponent<Client>();
        InvokeLifecycle(client, "Awake");
        SetPrivateField(client, "_userId", "alice");

        // Runtime installer と同じく Client の scene-lifetime に state system を置く。
        ClientInventorySystem inventory = clientObject.GetComponent<ClientInventorySystem>() ?? clientObject.AddComponent<ClientInventorySystem>();
        ClientStatusSystem status = clientObject.GetComponent<ClientStatusSystem>() ?? clientObject.AddComponent<ClientStatusSystem>();
        ClientQuestSystem quest = clientObject.GetComponent<ClientQuestSystem>() ?? clientObject.AddComponent<ClientQuestSystem>();
        ClientSkillSystem skill = clientObject.GetComponent<ClientSkillSystem>() ?? clientObject.AddComponent<ClientSkillSystem>();

        ClientProgressCommandState state = (ClientProgressCommandState)GetPrivateField(client, "_progressCommands");
        var identity = new ClientProgressIdentity("alice", "11111111-1111-1111-1111-111111111111");
        Assert.IsTrue(state.ApplyAccepted(identity, 2, 5, 9, 2));
        Assert.IsTrue(state.TryGetNextMetadata(identity, out ClientProgressCommandMetadata metadata));
        Assert.IsTrue(state.TryFreezePending(identity, "UseItem", metadata, Serialize(new InventoryUseRequestPacket
        {
            SlotIndex = 3,
            ProtocolVersion = metadata.ProtocolVersion,
            CommandEpoch = metadata.CommandEpoch,
            Sequence = metadata.Sequence,
            ExpectedProgressRevision = metadata.ExpectedProgressRevision,
        }), out _));

        // この unit test は gateway の full snapshot を模擬しない。accepted 済み identity と
        // command stage だけを作り、terminal の state-before-success 順を検証する。
        SetPrivateField(client, "<SessionId>k__BackingField", identity.AuthSessionId);
        Type attemptType = typeof(Client).GetNestedType("ProgressReconnectAttempt", BindingFlags.NonPublic);
        object attempt = Activator.CreateInstance(attemptType, nonPublic: true);
        SetPrivateField(attempt, "Generation", 1);
        SetPrivateField(client, "_progressConnectionGeneration", 1);
        SetPrivateField(client, "_progressAcceptedGeneration", 1);
        SetPrivateField(client, "_progressReconnect", attempt);
        client.GetType().GetProperty("CurrentSessionState", BindingFlags.Instance | BindingFlags.Public)?.SetValue(client, Client.SessionState.Connected);
        var batch = new ProgressStateBatchBeginPacket
        {
            ProtocolVersion = 2, BatchSequence = 1, Kind = 2,
            Operation = "UseItem", CommandEpoch = 5, RequestedSequence = 9, ProgressRevision = 3,
            ChangedDomainMask = 1, InventorySlotCount = 24,
        };
        InvokePrivate(client, "OnProgressBatchBegin", batch, null);
        Assert.IsFalse(client.RecoveryRequired, "matching command batch must admit all four concrete progress systems.");
        Assert.IsNotNull(GetPrivateField(client, "_openProgressBatch"), "matching command batch は stage を開始する。");
        Assert.AreSame(inventory, client.GetComponent<ClientInventorySystem>());
        Assert.IsNotNull(GetPrivateField(inventory, "_stagedSlots"), "Begin marker が inventory stage を初期化する。");

        bool successAfterState = false;
        int successCount = 0;
        client.ProgressCommandCompleted += (_, _) =>
        {
            successCount++;
            successAfterState = inventory.GetSlots()[3].Count == (long)int.MaxValue + 1;
        };

        for (int slot = 0; slot < ClientInventorySystem.SlotCount; slot++)
            InvokePrivate(inventory, "OnInventorySlotStateFromPeer", new InventorySlotStatePacket
            {
                SlotIndex = slot,
                ItemId = slot == 3 ? "potion" : string.Empty,
                Count = slot == 3 ? (long)int.MaxValue + 1 : 0,
            }, null);
        InvokePrivate(client, "OnProgressBatchEnd", new ProgressStateBatchEndPacket
        {
            ProtocolVersion = batch.ProtocolVersion, BatchSequence = batch.BatchSequence, Kind = batch.Kind, Operation = batch.Operation,
            CommandEpoch = batch.CommandEpoch, RequestedSequence = batch.RequestedSequence, ProgressRevision = batch.ProgressRevision,
            ChangedDomainMask = batch.ChangedDomainMask, InventorySlotCount = batch.InventorySlotCount,
        }, null);
        InvokePrivate(client, "OnProgressTerminal", Terminal("UseItem", 5, 9, "Ok", true, 10, 3), null);
        InvokePrivate(client, "OnProgressTerminal", Terminal("UseItem", 5, 9, "Ok", true, 10, 3), null);

        Assert.IsTrue(successAfterState, "canonical state handler が success より先に反映される。");
        Assert.AreEqual(1, successCount, "matching terminal は一度だけ完了を通知する。");
        Assert.IsNull(client.PendingProgressCommand);
    }

    [TestCase(2, false)]
    [TestCase(4, true)]
    public void AtomicCommit_PrepareFailureOrExceptionLeavesAllLiveRootsPendingAndEventsUntouched(int failureOrdinal, bool throws)
    {
        AtomicFixture fixture = CreateAtomicFixture();
        object inventorySlots = GetPrivateField(fixture.Inventory, "_slots");
        object questRoot = GetPrivateField(fixture.Quest, "_questsById");
        object skillRoot = GetPrivateField(fixture.Skill, "_skillsById");
        int eventCount = 0;
        fixture.Inventory.InventoryChanged += () => eventCount++;
        fixture.Status.StatusChanged += () => eventCount++;
        fixture.Quest.QuestsChanged += () => eventCount++;
        fixture.Skill.SkillsChanged += () => eventCount++;

        SeedPendingTerminal(fixture.Client, out _, out _);
        SeedFourConcreteStages(fixture);
        SetPrepareFailureHook(failureOrdinal, throws);

        Assert.IsFalse(InvokeCommit(fixture.Client));
        InvokePrivate(fixture.Client, "LatchProgressRecovery", new object[] { null });

        Assert.AreSame(inventorySlots, GetPrivateField(fixture.Inventory, "_slots"));
        Assert.AreSame(questRoot, GetPrivateField(fixture.Quest, "_questsById"));
        Assert.AreSame(skillRoot, GetPrivateField(fixture.Skill, "_skillsById"));
        Assert.AreEqual(0L, fixture.Inventory.Gold);
        Assert.AreEqual(1, fixture.Status.Level);
        Assert.AreEqual(0, eventCount);
        Assert.IsNotNull(fixture.Client.PendingProgressCommand);
        Assert.IsTrue(fixture.Client.RecoveryRequired);
    }

    [Test]
    public void AtomicCommit_AllConcreteSystemsSwapBeforeFirstObserverAndTerminalClearsPending()
    {
        AtomicFixture fixture = CreateAtomicFixture();
        SeedPendingTerminal(fixture.Client, out ProgressStateBatchBeginPacket batch, out ProgressTerminalPacket terminal);
        SeedFourConcreteStages(fixture);
        bool firstObserverSawCompleteSwap = false;
        int stateEventCount = 0;
        int successCount = 0;
        fixture.Inventory.InventoryChanged += () =>
        {
            firstObserverSawCompleteSwap = fixture.Inventory.Gold == 99 && fixture.Status.Level == 7 &&
                fixture.Quest.GetOrderedQuests()[0].Title == "atomic quest" && fixture.Skill.GetOrderedSkills()[0].Name == "atomic skill";
            stateEventCount++;
        };
        fixture.Status.StatusChanged += () => stateEventCount++;
        fixture.Quest.QuestsChanged += () => stateEventCount++;
        fixture.Skill.SkillsChanged += () => stateEventCount++;
        fixture.Skill.LoadoutChanged += () => stateEventCount++;
        fixture.Client.ProgressCommandCompleted += (_, _) => successCount++;

        SetPrivateField(fixture.Client, "_completedProgressBatch", batch);
        InvokePrivate(fixture.Client, "OnProgressTerminal", terminal, null);

        Assert.IsTrue(firstObserverSawCompleteSwap);
        Assert.AreEqual(5, stateEventCount);
        Assert.AreEqual(1, successCount);
        Assert.IsNull(fixture.Client.PendingProgressCommand);
        Assert.IsFalse(fixture.Client.RecoveryRequired);
    }

    [Test]
    public void AtomicCommit_PublishSubscriberThrowKeepsNewRootsAndPendingThenLatchesRecovery()
    {
        AtomicFixture fixture = CreateAtomicFixture();
        SeedPendingTerminal(fixture.Client, out ProgressStateBatchBeginPacket batch, out ProgressTerminalPacket terminal);
        SeedFourConcreteStages(fixture);
        int successCount = 0;
        fixture.Inventory.InventoryChanged += () => throw new InvalidOperationException("test publish failure");
        fixture.Client.ProgressCommandCompleted += (_, _) => successCount++;
        SetPrivateField(fixture.Client, "_completedProgressBatch", batch);

        InvokePrivate(fixture.Client, "OnProgressTerminal", terminal, null);

        Assert.AreEqual(99L, fixture.Inventory.Gold);
        Assert.AreEqual(7, fixture.Status.Level);
        Assert.AreEqual("atomic quest", fixture.Quest.GetOrderedQuests()[0].Title);
        Assert.AreEqual("atomic skill", fixture.Skill.GetOrderedSkills()[0].Name);
        Assert.IsNotNull(fixture.Client.PendingProgressCommand);
        Assert.AreEqual(0, successCount);
        Assert.IsTrue(fixture.Client.RecoveryRequired);
    }

    [Test]
    public void AtomicCommit_IClientProgressStateStageCannotJoinClosedCommitOrInjectApplyFailure()
    {
        AtomicFixture fixture = CreateAtomicFixture();
        ThrowingClientProgressStateStage fake = fixture.Client.gameObject.AddComponent<ThrowingClientProgressStateStage>();
        SeedPendingTerminal(fixture.Client, out ProgressStateBatchBeginPacket batch, out ProgressTerminalPacket terminal);
        SeedFourConcreteStages(fixture);
        int successCount = 0;
        fixture.Client.ProgressCommandCompleted += (_, _) => successCount++;
        SetPrivateField(fixture.Client, "_completedProgressBatch", batch);

        InvokePrivate(fixture.Client, "OnProgressTerminal", terminal, null);

        Assert.IsNull(typeof(IClientProgressStateStage).GetMethod("ApplyPreparedProgressStage"));
        Assert.IsFalse(fake.ApplyCalled);
        Assert.AreEqual(1, successCount);
        Assert.IsNull(fixture.Client.PendingProgressCommand);
    }

    [Test]
    public void AttemptOwnership_OldPeerBeginEndStateTerminalAndRejectLeaveCurrentAttemptUntouched()
    {
        AtomicFixture fixture = CreateAtomicFixture();
        NetPeer currentPeer = CreatePeerSentinel();
        NetPeer oldPeer = CreatePeerSentinel();
        TaskCompletionSource<string> completion = ConfigureOwnedAttempt(fixture.Client, currentPeer, 3);
        SeedOwnedPending(fixture.Client);
        var currentBatch = new ProgressStateBatchBeginPacket { ProtocolVersion = 2, BatchSequence = 4, Kind = 1, ChangedDomainMask = 255 };
        SetPrivateField(fixture.Client, "_openProgressBatch", currentBatch);
        int completionEvents = 0;
        fixture.Client.ProgressCommandCompleted += (_, _) => completionEvents++;

        InvokePrivate(fixture.Client, "OnProgressBatchBegin", new ProgressStateBatchBeginPacket { ProtocolVersion = 2, BatchSequence = 1, Kind = 1, ChangedDomainMask = 255 }, oldPeer);
        InvokePrivate(fixture.Client, "OnProgressBatchEnd", new ProgressStateBatchEndPacket { ProtocolVersion = 2, BatchSequence = 1, Kind = 1, ChangedDomainMask = 255 }, oldPeer);
        Assert.IsFalse(fixture.Client.TryAcceptProgressStatePacket(oldPeer, new InventorySlotStatePacket { SlotIndex = 0, ItemId = "old", Count = 1 }));
        InvokePrivate(fixture.Client, "OnProgressTerminal", Terminal("UseItem", 2, 5, "Ok", true, 6, 2), oldPeer);
        InvokeSessionRejected(fixture.Client, oldPeer, "old peer reject");

        Assert.AreSame(currentBatch, GetPrivateField(fixture.Client, "_openProgressBatch"));
        Assert.AreSame(currentPeer, GetPrivateField(fixture.Client, "serverPeer"));
        Assert.AreEqual(3, GetPrivateField(fixture.Client, "_progressConnectionGeneration"));
        Assert.IsFalse(fixture.Client.RecoveryRequired);
        Assert.IsNotNull(fixture.Client.PendingProgressCommand);
        Assert.IsFalse(completion.Task.IsCompleted);
        Assert.AreEqual(0, completionEvents);
    }

    [Test]
    public void AttemptOwnership_CurrentRejectCompletesAndRetiresTheOwnedAttemptImmediately()
    {
        AtomicFixture fixture = CreateAtomicFixture();
        TaskCompletionSource<string> completion = ConfigureOwnedAttempt(fixture.Client, null, 7);
        SetPrivateField(fixture.Client, "_sessionHandshake", null); // reconnect owns only attempt.Completion.

        InvokeSessionRejected(fixture.Client, null, "current peer reject");

        Assert.IsTrue(completion.Task.IsCompleted, "current rejection must not wait for the ten-second timeout.");
        Assert.IsNotNull(completion.Task.Result);
        Assert.IsNull(GetPrivateField(fixture.Client, "_progressReconnect"));
        Assert.IsNull(GetPrivateField(fixture.Client, "serverPeer"));
        Assert.AreEqual(Client.SessionState.Failed, fixture.Client.CurrentSessionState);
    }

    [Test]
    public void AttemptOwnership_InjectedTimeoutThenLatePeerCallbacksCannotAffectNewAttempt()
    {
        AtomicFixture fixture = CreateAtomicFixture();
        TaskCompletionSource<string> timedOutCompletion = ConfigureOwnedAttempt(fixture.Client, null, 11);
        InvokePrivate(fixture.Client, "RetireProgressAttempt", timedOutCompletion == null ? null : GetPrivateField(fixture.Client, "_progressReconnect"));

        NetPeer timedOutPeer = CreatePeerSentinel();
        NetPeer currentPeer = CreatePeerSentinel();
        TaskCompletionSource<string> currentCompletion = ConfigureOwnedAttempt(fixture.Client, currentPeer, 12);
        var currentBatch = new ProgressStateBatchBeginPacket { ProtocolVersion = 2, BatchSequence = 9, Kind = 1, ChangedDomainMask = 255 };
        SetPrivateField(fixture.Client, "_openProgressBatch", currentBatch);
        SetPrivateField(fixture.Client, "_sessionHandshake", currentCompletion);

        InvokePrivate(fixture.Client, "OnProgressBatchBegin", new ProgressStateBatchBeginPacket { ProtocolVersion = 2, BatchSequence = 1, Kind = 1, ChangedDomainMask = 255 }, timedOutPeer);
        InvokePrivate(fixture.Client, "OnProgressBatchEnd", new ProgressStateBatchEndPacket { ProtocolVersion = 2, BatchSequence = 1, Kind = 1, ChangedDomainMask = 255 }, timedOutPeer);
        InvokePrivate(fixture.Client, "OnSessionAccepted", new SessionAcceptedPacket { ProtocolVersion = 2, SessionId = "44444444-4444-4444-4444-444444444444", CommandEpoch = 1, NextSequence = 1 }, timedOutPeer);
        InvokePrivate(fixture.Client, "OnProgressTerminal", Terminal("UseItem", 2, 5, "Ok", true, 6, 2), timedOutPeer);
        InvokeSessionRejected(fixture.Client, timedOutPeer, "late reject");

        Assert.AreSame(currentBatch, GetPrivateField(fixture.Client, "_openProgressBatch"));
        Assert.AreSame(currentPeer, GetPrivateField(fixture.Client, "serverPeer"));
        Assert.AreEqual(12, GetPrivateField(fixture.Client, "_progressConnectionGeneration"));
        Assert.IsFalse(fixture.Client.RecoveryRequired);
        Assert.IsFalse(currentCompletion.Task.IsCompleted);
    }

    [Test]
    public void AttemptOwnership_NormalCommandRemainsBlockedUntilCurrentGenerationIsAccepted()
    {
        AtomicFixture fixture = CreateAtomicFixture();
        ConfigureOwnedAttempt(fixture.Client, null, 13);
        SetPrivateField(fixture.Client, "_userId", "ownership");
        SetPrivateField(fixture.Client, "<SessionId>k__BackingField", "66666666-6666-6666-6666-666666666666");

        Assert.IsFalse(fixture.Client.TrySendProgressCommand("UseItem", new InventoryUseRequestPacket { SlotIndex = 0 }));
        fixture.Client.GetType().GetProperty("CurrentSessionState", BindingFlags.Instance | BindingFlags.Public)?.SetValue(fixture.Client, Client.SessionState.Connected);
        Assert.IsFalse(fixture.Client.TrySendProgressCommand("UseItem", new InventoryUseRequestPacket { SlotIndex = 0 }));
        Assert.IsNull(fixture.Client.PendingProgressCommand, "no command may be frozen or sent before the current generation is accepted.");
    }

    [Test]
    public void HeaderAdmission_NullOperationOversizedAndOffByOneHeadersLatchBeforeStagesAllocate()
    {
        AssertHeaderRejectedBeforeStageAllocation(new ProgressStateBatchBeginPacket
        {
            ProtocolVersion = 2, BatchSequence = 1, Kind = 1, Operation = null, ChangedDomainMask = 255,
            InventorySlotCount = 24, EquipmentSlotCount = 3, CurrencyCount = 1, StatusCount = 1, QuestCount = Client.CatalogQuestCount, QuestObjectiveCount = Client.CatalogQuestObjectiveCount,
            SkillCount = Client.CatalogSkillCount, SkillLoadoutCount = 6, CompendiumCount = Client.CatalogItemCount, ShopCatalogCount = Client.CatalogItemCount, RecipeCount = Client.CatalogRecipeCount, RecipeIngredientCount = Client.CatalogRecipeIngredientCount,
        });
        AssertHeaderRejectedBeforeStageAllocation(new ProgressStateBatchBeginPacket
        {
            ProtocolVersion = 2, BatchSequence = 1, Kind = 1, Operation = string.Empty, ChangedDomainMask = 255,
            InventorySlotCount = 24, EquipmentSlotCount = 3, CurrencyCount = 1, StatusCount = 1, QuestCount = Client.CatalogQuestCount, QuestObjectiveCount = Client.CatalogQuestObjectiveCount,
            SkillCount = Client.CatalogSkillCount, SkillLoadoutCount = 6, CompendiumCount = Client.CatalogItemCount, ShopCatalogCount = int.MaxValue, RecipeCount = Client.CatalogRecipeCount, RecipeIngredientCount = Client.CatalogRecipeIngredientCount,
        });
        AssertHeaderRejectedBeforeStageAllocation(new ProgressStateBatchBeginPacket
        {
            ProtocolVersion = 2, BatchSequence = 1, Kind = 3, Operation = string.Empty, ChangedDomainMask = 127, ProgressRevision = 1,
            InventorySlotCount = 24, EquipmentSlotCount = 3, CurrencyCount = 1, StatusCount = 2, QuestCount = Client.CatalogQuestCount, QuestObjectiveCount = Client.CatalogQuestObjectiveCount,
            SkillCount = Client.CatalogSkillCount, SkillLoadoutCount = 6, CompendiumCount = Client.CatalogItemCount,
        });
    }

    [Test]
    public void HeaderAdmission_ThreeKindsAndEveryCommandOperationUseRuntimeExactCounts()
    {
        AtomicFixture admission = CreateAtomicFixture();
        ConfigureOwnedAttempt(admission.Client, null, 30);
        InvokePrivate(admission.Client, "OnProgressBatchBegin", FullHeader(1, 1, 0), null);
        Assert.IsFalse(admission.Client.RecoveryRequired, "admission header must reach the real four-system stage boundary.");
        Assert.IsNotNull(GetPrivateField(admission.Client, "_openProgressBatch"));

        AtomicFixture invalidation = CreateAtomicFixture();
        ConfigureOwnedAttempt(invalidation.Client, null, 31);
        SeedProgressIdentity(invalidation.Client, 1);
        InvokePrivate(invalidation.Client, "OnProgressBatchBegin", FullHeader(3, 1, 2), null);
        Assert.IsFalse(invalidation.Client.RecoveryRequired, "invalidation header must reach the real four-system stage boundary.");
        Assert.IsNotNull(GetPrivateField(invalidation.Client, "_openProgressBatch"));

        foreach ((string operation, int mask) in CommandMasks())
        {
            AtomicFixture fixture = CreateAtomicFixture();
            ConfigureOwnedAttempt(fixture.Client, null, 32);
            ProgressStateBatchBeginPacket header = CreatePendingCommandHeader(fixture.Client, operation, mask, 1);
            InvokePrivate(fixture.Client, "OnProgressBatchBegin", header, null);
            Assert.IsFalse(fixture.Client.RecoveryRequired, operation + " valid Begin must create the concrete stages.");
            Assert.IsNotNull(GetPrivateField(fixture.Client, "_openProgressBatch"), operation);
        }
    }

    [Test]
    public void HeaderAdmission_EveryCommandOffByOneAndNonTargetCountLatchesBeforeConcreteStageAllocation()
    {
        foreach ((string operation, int mask) in CommandMasks())
        {
            AtomicFixture offByOne = CreateAtomicFixture();
            ConfigureOwnedAttempt(offByOne.Client, null, 33);
            ProgressStateBatchBeginPacket offByOneHeader = CreatePendingCommandHeader(offByOne.Client, operation, mask, 1);
            ChangeOneTargetCount(offByOneHeader, mask);
            AssertHeaderRejectedBeforeStageAllocation(offByOne, offByOneHeader, operation + " target off-by-one");

            AtomicFixture nonTarget = CreateAtomicFixture();
            ConfigureOwnedAttempt(nonTarget.Client, null, 34);
            ProgressStateBatchBeginPacket nonTargetHeader = CreatePendingCommandHeader(nonTarget.Client, operation, mask, 1);
            nonTargetHeader.ShopCatalogCount = 1;
            AssertHeaderRejectedBeforeStageAllocation(nonTarget, nonTargetHeader, operation + " non-target catalog");
        }
    }

    [Test]
    public void HeaderAdmission_DuplicateOldGapAndExhaustedSequenceLatchAndNewAttemptResetsExpectedSequence()
    {
        foreach (long invalidSequence in new[] { 1L, 3L })
        {
            AtomicFixture fixture = CreateAtomicFixture();
            ConfigureOwnedAttempt(fixture.Client, null, 35);
            SetPrivateField(fixture.Client, "_progressExpectedBatchSequence", 2L);
            InvokePrivate(fixture.Client, "OnProgressBatchBegin", FullHeader(1, invalidSequence, 0), null);
            Assert.IsTrue(fixture.Client.RecoveryRequired, "duplicate/old/gap Begin must latch: " + invalidSequence);
            Assert.IsNull(GetPrivateField(fixture.Inventory, "_stagedSlots"));
        }

        AtomicFixture finalSequence = CreateAtomicFixture();
        ConfigureOwnedAttempt(finalSequence.Client, null, 35);
        SetPrivateField(finalSequence.Client, "_progressExpectedBatchSequence", long.MaxValue);
        InvokePrivate(finalSequence.Client, "OnProgressBatchBegin", FullHeader(1, long.MaxValue, 0), null);
        Assert.IsFalse(finalSequence.Client.RecoveryRequired, "the inclusive final BatchSequence is accepted before End exhausts it.");

        AtomicFixture reset = CreateAtomicFixture();
        SetPrivateField(reset.Client, "_progressExpectedBatchSequence", 99L);
        InvokePrivate(reset.Client, "BeginProgressAttempt", "reset-user", "reset-auth", new TaskCompletionSource<string>());
        Assert.AreEqual(1L, GetPrivateField(reset.Client, "_progressExpectedBatchSequence"), "a new peer/generation restarts batch sequencing at one.");
    }

    [Test]
    public void HeaderAdmission_CurrentAuxiliaryPacketsLatchButOldPeerAuxiliaryPacketsAreIgnored()
    {
        NetPeer current = null;
        NetPeer old = CreatePeerSentinel();
        AtomicFixture currentFixture = CreateAtomicFixture();
        ConfigureOwnedAttempt(currentFixture.Client, current, 36);
        InvokePrivate(currentFixture.Client, "OnProgressBatchBegin", FullHeader(1, 1, 0), current);
        InvokePrivate(currentFixture.Inventory, "OnGatherResultFromPeer", new GatherResultPacket(), current);
        Assert.IsTrue(currentFixture.Client.RecoveryRequired, "v2 GatherResult is outside canonical batches.");

        AtomicFixture questFixture = CreateAtomicFixture();
        ConfigureOwnedAttempt(questFixture.Client, current, 37);
        InvokePrivate(questFixture.Client, "OnProgressBatchBegin", FullHeader(1, 1, 0), current);
        InvokePrivate(questFixture.Quest, "OnQuestRewardGrantedFromPeer", new QuestRewardGrantedPacket(), current);
        Assert.IsTrue(questFixture.Client.RecoveryRequired, "v2 QuestReward is outside canonical batches.");

        AtomicFixture oldFixture = CreateAtomicFixture();
        ConfigureOwnedAttempt(oldFixture.Client, current, 38);
        InvokePrivate(oldFixture.Client, "OnProgressBatchBegin", FullHeader(1, 1, 0), current);
        InvokePrivate(oldFixture.Inventory, "OnGatherResultFromPeer", new GatherResultPacket(), old);
        InvokePrivate(oldFixture.Quest, "OnQuestRewardGrantedFromPeer", new QuestRewardGrantedPacket(), old);
        Assert.IsFalse(oldFixture.Client.RecoveryRequired, "old peer auxiliary traffic must be ignored.");
        Assert.IsNotNull(GetPrivateField(oldFixture.Client, "_openProgressBatch"));
    }

    [Test]
    public void BatchSequenceMaximum_CommandBundleThenTerminalCommitsOnceRetiresAndBlocksNewSend()
    {
        AtomicFixture fixture = CreateAtomicFixture();
        ConfigureOwnedAttempt(fixture.Client, null, 39);
        SetPrivateField(fixture.Client, "_progressExpectedBatchSequence", long.MaxValue);
        ProgressStateBatchBeginPacket begin = CreatePendingCommandHeader(fixture.Client, "SetCharacterClass", 8, long.MaxValue);
        SetPrivateField(fixture.Client, "_progressAcceptedGeneration", 39);
        fixture.Client.GetType().GetProperty("CurrentSessionState", BindingFlags.Instance | BindingFlags.Public)?.SetValue(fixture.Client, Client.SessionState.Connected);
        int stateEvents = 0, terminalEvents = 0;
        fixture.Status.StatusChanged += () => stateEvents++;
        fixture.Client.ProgressCommandCompleted += (_, _) => terminalEvents++;

        InvokePrivate(fixture.Client, "OnProgressBatchBegin", begin, null);
        InvokePrivate(fixture.Status, "OnStatusStateFromPeer", new StatusStatePacket { Level = 2, ExperienceToNextLevel = 100, MaxHealth = 100, CurrentHealth = 100, MaxMana = 40, CurrentMana = 40, Attack = 10, Class = 1 }, null);
        InvokePrivate(fixture.Client, "OnProgressBatchEnd", End(begin), null);
        Assert.IsTrue((bool)GetPrivateField(fixture.Client, "_progressBatchSequenceExhausted"));
        Assert.IsNotNull(GetPrivateField(fixture.Client, "_completedProgressBatch"));

        InvokePrivate(fixture.Client, "OnProgressTerminal", Terminal("SetCharacterClass", begin.CommandEpoch, begin.RequestedSequence, "Ok", true, begin.RequestedSequence + 1, begin.ProgressRevision), null);
        Assert.AreEqual(1, stateEvents, "the max command commits its concrete status replacement once.");
        Assert.AreEqual(1, terminalEvents);
        Assert.IsNull(fixture.Client.PendingProgressCommand);
        Assert.IsNull(GetPrivateField(fixture.Client, "_progressReconnect"));
        Assert.IsFalse(fixture.Client.TrySendProgressCommand("UseItem", new InventoryUseRequestPacket { SlotIndex = 0 }));
        Assert.IsNull(GetPrivateField(fixture.Client, "_openProgressBatch"), "retired generation rejects a later Begin.");
    }

    [Test]
    public void BatchSequenceMaximum_InvalidationAppliesThenWaitsForServerDisconnectBeforeReadmission()
    {
        AtomicFixture fixture = CreateAtomicFixture();
        ConfigureOwnedAttempt(fixture.Client, null, 40);
        fixture.Client.GetType().GetProperty("CurrentSessionState", BindingFlags.Instance | BindingFlags.Public)?.SetValue(fixture.Client, Client.SessionState.Connected);
        SeedProgressIdentity(fixture.Client, 0);
        SetPrivateField(fixture.Client, "_progressExpectedBatchSequence", long.MaxValue);
        ProgressStateBatchBeginPacket begin = FullHeader(3, long.MaxValue, 1);
        int stateEvents = 0;
        fixture.Inventory.InventoryChanged += () => stateEvents++;
        InvokePrivate(fixture.Client, "OnProgressBatchBegin", begin, null);
        FeedFullInvalidationState(fixture);
        InvokePrivate(fixture.Client, "OnProgressBatchEnd", End(begin), null);

        Assert.IsTrue((bool)GetPrivateField(fixture.Client, "_progressBatchSequenceExhausted"));
        Assert.AreEqual(1, stateEvents, "the final invalidation applies once before its server ACK/disconnect.");
        Assert.IsNotNull(GetPrivateField(fixture.Client, "_progressReconnect"), "client-owned attempt remains until the Gateway disconnects after its final ACK.");
        Assert.AreEqual(Client.SessionState.Connected, fixture.Client.CurrentSessionState);
        Assert.IsFalse(fixture.Client.TryAcceptProgressStatePacket(null, new InventorySlotStatePacket { SlotIndex = 0, ItemId = "late", Count = 1 }));
        Assert.IsFalse(fixture.Client.RecoveryRequired, "post-exhaust state is rejected without tearing down the ACK peer.");
    }

    [Test]
    public void BatchSequenceMaximum_InvalidationReplayClearsPendingWithoutRetiringAckAttempt()
    {
        AtomicFixture fixture = CreateAtomicFixture();
        SeedPendingTerminal(fixture.Client, out _, out ProgressTerminalPacket replay);
        SetPrivateField(fixture.Client, "_progressExpectedBatchSequence", long.MaxValue);
        ProgressStateBatchBeginPacket begin = FullHeader(3, long.MaxValue, 2);
        InvokePrivate(fixture.Client, "OnProgressBatchBegin", begin, null);
        FeedFullInvalidationState(fixture);
        InvokePrivate(fixture.Client, "OnProgressBatchEnd", End(begin), null);
        Assert.IsTrue((bool)GetPrivateField(fixture.Client, "_progressBatchSequenceExhausted"));

        InvokePrivate(fixture.Client, "OnProgressTerminal", replay, null);
        Assert.IsNull(fixture.Client.PendingProgressCommand, "older recorded replay remains a legal terminal after invalidation.");
        Assert.IsNotNull(GetPrivateField(fixture.Client, "_progressReconnect"), "invalidation exhaustion must retain its ACK attempt after replay completion.");
        Assert.AreEqual(Client.SessionState.Connected, fixture.Client.CurrentSessionState);
    }

    [Test]
    public void ProgressRequests_AllFourteenUseExactTypesAndMaximumLegalPayloadsRemainBelowWireLimit()
    {
        MethodInfo validate = typeof(Client).GetMethod("IsValidProgressRequest", BindingFlags.Static | BindingFlags.NonPublic);
        const long positive = long.MaxValue;
        foreach ((string operation, IClientProgressCommandPacket packet) in MaximumLegalCommands(positive))
        {
            Assert.IsTrue((bool)validate.Invoke(null, new object[] { operation, packet }), operation);
            Assert.LessOrEqual(Serialize(packet).Length, 4096, operation + " maximum valid payload must remain under the wire cap.");
        }

        foreach ((string operation, _) in CommandMasks())
            Assert.IsFalse((bool)validate.Invoke(null, new object[] { operation, MismatchedPacket(operation) }), operation + " rejects an exact-type mismatch.");
    }

    private AtomicFixture CreateAtomicFixture()
    {
        GameObject clientObject = new("Atomic Client");
        _createdObjects.Add(clientObject);
        Client client = clientObject.AddComponent<Client>();
        InvokeLifecycle(client, "Awake");
        return new AtomicFixture
        {
            Client = client,
            Inventory = clientObject.GetComponent<ClientInventorySystem>() ?? clientObject.AddComponent<ClientInventorySystem>(),
            Status = clientObject.GetComponent<ClientStatusSystem>() ?? clientObject.AddComponent<ClientStatusSystem>(),
            Quest = clientObject.GetComponent<ClientQuestSystem>() ?? clientObject.AddComponent<ClientQuestSystem>(),
            Skill = clientObject.GetComponent<ClientSkillSystem>() ?? clientObject.AddComponent<ClientSkillSystem>(),
        };
    }

    private static void SeedPendingTerminal(Client client, out ProgressStateBatchBeginPacket batch, out ProgressTerminalPacket terminal)
    {
        SetPrivateField(client, "_userId", "atomic");
        const string sessionId = "33333333-3333-3333-3333-333333333333";
        SetPrivateField(client, "<SessionId>k__BackingField", sessionId);
        var identity = new ClientProgressIdentity("atomic", sessionId);
        ClientProgressCommandState state = (ClientProgressCommandState)GetPrivateField(client, "_progressCommands");
        Assert.IsTrue(state.ApplyAccepted(identity, 2, 4, 8, 1));
        Assert.IsTrue(state.TryGetNextMetadata(identity, out ClientProgressCommandMetadata metadata));
        Assert.IsTrue(state.TryFreezePending(identity, "UnlockSkill", metadata, new byte[] { 1, 2, 3 }, out _));
        Type attemptType = typeof(Client).GetNestedType("ProgressReconnectAttempt", BindingFlags.NonPublic);
        object attempt = Activator.CreateInstance(attemptType, nonPublic: true);
        SetPrivateField(attempt, "Generation", 1);
        SetPrivateField(client, "_progressConnectionGeneration", 1);
        SetPrivateField(client, "_progressAcceptedGeneration", 1);
        SetPrivateField(client, "_progressReconnect", attempt);
        client.GetType().GetProperty("CurrentSessionState", BindingFlags.Instance | BindingFlags.Public)?.SetValue(client, Client.SessionState.Connected);
        batch = new ProgressStateBatchBeginPacket
        {
            ProtocolVersion = 2, BatchSequence = 1, Kind = 2, Operation = "UnlockSkill", CommandEpoch = metadata.CommandEpoch,
            RequestedSequence = metadata.Sequence, ProgressRevision = 2, ChangedDomainMask = 40, StatusCount = 1, SkillCount = Client.CatalogSkillCount, SkillLoadoutCount = 6,
        };
        terminal = Terminal("UnlockSkill", metadata.CommandEpoch, metadata.Sequence, "Ok", true, metadata.Sequence + 1, 2);
    }

    private static void SeedFourConcreteStages(AtomicFixture fixture)
    {
        InvokePrivate(fixture.Client, "BeginProgressStages", null, false);
        var slots = new ClientInventorySlotView[ClientInventorySystem.SlotCount];
        for (int i = 0; i < slots.Length; i++)
            slots[i] = new ClientInventorySlotView { SlotIndex = i, ItemId = i == 0 ? "atomic item" : string.Empty, Count = i == 0 ? 3 : 0 };
        SetPrivateField(fixture.Inventory, "_stagedSlots", slots);
        SetPrivateField(fixture.Inventory, "_stageInventory", true);
        SetPrivateField(fixture.Inventory, "_stagedGold", 99L);
        SetPrivateField(fixture.Inventory, "_stagedCurrency", true);
        SetPrivateField(fixture.Inventory, "_stageWallet", true);
        SetPrivateField(fixture.Status, "_stagedStatus", new StatusStatePacket { Level = 7, Experience = 70, ExperienceToNextLevel = 100, MaxHealth = 120, CurrentHealth = 120, MaxMana = 60, CurrentMana = 60, Attack = 17, Class = 1 });
        SetPrivateField(fixture.Status, "_stageHasStatus", true);
        Dictionary<string, ClientQuestView> stagedQuests = (Dictionary<string, ClientQuestView>)GetPrivateField(fixture.Quest, "_stagedQuests");
        List<string> stagedQuestOrder = (List<string>)GetPrivateField(fixture.Quest, "_stagedOrder");
        var quest = new ClientQuestView { QuestId = "atomic-quest", Title = "atomic quest", Summary = "atomic", RewardExperience = 4 };
        stagedQuests.Add(quest.QuestId, quest);
        stagedQuestOrder.Add(quest.QuestId);
        SetPrivateField(fixture.Quest, "_stageQuest", true);
        Dictionary<string, ClientSkillView> stagedSkills = (Dictionary<string, ClientSkillView>)GetPrivateField(fixture.Skill, "_stagedSkills");
        List<string> stagedSkillOrder = (List<string>)GetPrivateField(fixture.Skill, "_stagedOrder");
        var skill = new ClientSkillView { SkillId = "atomic-skill", Name = "atomic skill", IsUnlocked = true };
        stagedSkills.Add(skill.SkillId, skill);
        stagedSkillOrder.Add(skill.SkillId);
        SetPrivateField(fixture.Skill, "_stageSkill", true);
        SetPrivateField(fixture.Skill, "_stagedLoadout", new[] { "atomic-skill", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty });
        SetPrivateField(fixture.Skill, "_stageLoadout", true);
    }

    private static bool InvokeCommit(Client client)
        => (bool)client.GetType().GetMethod("CommitProgressStages", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(client, null);

    private static void SetPrepareFailureHook(int ordinal, bool throws)
    {
        typeof(Client).GetField("ProgressPrepareFailureOrdinalForTests", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, ordinal);
        typeof(Client).GetField("ProgressPrepareFailureThrowsForTests", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, throws);
    }

    private static NetPeer CreatePeerSentinel()
        => (NetPeer)FormatterServices.GetUninitializedObject(typeof(NetPeer));

    private static TaskCompletionSource<string> ConfigureOwnedAttempt(Client client, NetPeer peer, int generation)
    {
        Type attemptType = typeof(Client).GetNestedType("ProgressReconnectAttempt", BindingFlags.NonPublic);
        object attempt = Activator.CreateInstance(attemptType, nonPublic: true);
        var completion = new TaskCompletionSource<string>();
        SetPrivateField(attempt, "Generation", generation);
        SetPrivateField(attempt, "Peer", peer);
        SetPrivateField(attempt, "Completion", completion);
        SetPrivateField(client, "_progressConnectionGeneration", generation);
        SetPrivateField(client, "_progressAcceptedGeneration", 0);
        SetPrivateField(client, "_progressRecoveryRequired", false);
        SetPrivateField(client, "_progressReconnect", attempt);
        SetPrivateField(client, "serverPeer", peer);
        client.GetType().GetProperty("CurrentSessionState", BindingFlags.Instance | BindingFlags.Public)?.SetValue(client, Client.SessionState.Connecting);
        return completion;
    }

    private static void SeedOwnedPending(Client client)
    {
        SetPrivateField(client, "_userId", "ownership");
        const string sessionId = "55555555-5555-5555-5555-555555555555";
        SetPrivateField(client, "<SessionId>k__BackingField", sessionId);
        ClientProgressCommandState state = (ClientProgressCommandState)GetPrivateField(client, "_progressCommands");
        Assert.IsTrue(state.ApplyAccepted(new ClientProgressIdentity("ownership", sessionId), 2, 2, 5, 1));
        Assert.IsTrue(state.TryGetNextMetadata(new ClientProgressIdentity("ownership", sessionId), out ClientProgressCommandMetadata metadata));
        Assert.IsTrue(state.TryFreezePending(new ClientProgressIdentity("ownership", sessionId), "UseItem", metadata, new byte[] { 4, 5, 6 }, out _));
    }

    private static void InvokeSessionRejected(Client client, NetPeer peer, string reason)
    {
        MethodInfo handler = client.GetType().GetMethod("OnSessionRejected", BindingFlags.Instance | BindingFlags.NonPublic);
        var packet = new SessionRejectedPacket { Reason = reason };
        if (handler.GetParameters().Length == 1)
            handler.Invoke(client, new object[] { packet });
        else
            handler.Invoke(client, new object[] { packet, peer });
    }

    private static ProgressStateBatchEndPacket End(ProgressStateBatchBeginPacket begin)
        => new()
        {
            ProtocolVersion = begin.ProtocolVersion, BatchSequence = begin.BatchSequence, Kind = begin.Kind, Operation = begin.Operation,
            CommandEpoch = begin.CommandEpoch, RequestedSequence = begin.RequestedSequence, ProgressRevision = begin.ProgressRevision,
            ChangedDomainMask = begin.ChangedDomainMask, InventorySlotCount = begin.InventorySlotCount, EquipmentSlotCount = begin.EquipmentSlotCount,
            CurrencyCount = begin.CurrencyCount, StatusCount = begin.StatusCount, QuestCount = begin.QuestCount, QuestObjectiveCount = begin.QuestObjectiveCount,
            SkillCount = begin.SkillCount, SkillLoadoutCount = begin.SkillLoadoutCount, CompendiumCount = begin.CompendiumCount,
            ShopCatalogCount = begin.ShopCatalogCount, RecipeCount = begin.RecipeCount, RecipeIngredientCount = begin.RecipeIngredientCount,
        };

    private static void FeedFullInvalidationState(AtomicFixture fixture)
    {
        for (int index = 0; index < 24; index++)
            InvokePrivate(fixture.Inventory, "OnInventorySlotStateFromPeer", new InventorySlotStatePacket { SlotIndex = index, ItemId = index == 0 ? "potion" : string.Empty, Count = index == 0 ? 3 : 0 }, null);
        for (int index = 0; index < 3; index++)
            InvokePrivate(fixture.Inventory, "OnEquipmentSlotStateFromPeer", new EquipmentSlotStatePacket { EquipSlot = index, ItemId = string.Empty }, null);
        InvokePrivate(fixture.Inventory, "OnCurrencyStateFromPeer", new CurrencyStatePacket { Gold = 10 }, null);
        InvokePrivate(fixture.Status, "OnStatusStateFromPeer", new StatusStatePacket { Level = 2, ExperienceToNextLevel = 100, MaxHealth = 100, CurrentHealth = 100, MaxMana = 40, CurrentMana = 40, Attack = 10, Class = 1 }, null);
        // catalog 相当の 6 クエスト / 13 目的（Client の固定件数と一致させる）。
        int[] objectiveCounts = { 2, 1, 1, 3, 3, 3 };
        for (int quest = 0; quest < objectiveCounts.Length; quest++)
        {
            InvokePrivate(fixture.Quest, "OnQuestStateFromPeer", new QuestStatePacket { QuestId = "q" + quest, Status = 0, Title = "Q", Summary = "S", ObjectiveCount = objectiveCounts[quest] }, null);
            int objectiveCount = objectiveCounts[quest];
            for (int objective = 0; objective < objectiveCount; objective++)
                InvokePrivate(fixture.Quest, "OnQuestObjectiveStateFromPeer", new QuestObjectiveStatePacket { QuestId = "q" + quest, ObjectiveIndex = objective, Description = "D", Required = 1 }, null);
        }
        for (int index = 0; index < 10; index++)
            InvokePrivate(fixture.Skill, "OnSkillStateFromPeer", new SkillStatePacket { SkillId = "s" + index, Name = "S", Description = "D" }, null);
        for (int index = 0; index < 6; index++)
            InvokePrivate(fixture.Skill, "OnSkillLoadoutStateFromPeer", new SkillLoadoutStatePacket { Slot = index, SkillId = string.Empty }, null);
        for (int index = 0; index < Client.CatalogItemCount; index++)
            InvokePrivate(fixture.Inventory, "OnCompendiumEntryStateFromPeer", new CompendiumEntryStatePacket { EntryId = "c" + index, Name = "C" }, null);
    }

    private static IEnumerable<(string Operation, int Mask)> CommandMasks()
    {
        yield return ("UseItem", 1); yield return ("DiscardItem", 1); yield return ("Craft", 1); yield return ("Craft", 65); yield return ("Craft", 17); yield return ("Craft", 81);
        yield return ("Gather", 1); yield return ("Gather", 65); yield return ("Gather", 17); yield return ("Gather", 81); yield return ("Equip", 3); yield return ("Equip", 19); yield return ("Unequip", 3); yield return ("Buy", 5); yield return ("Sell", 5);
        yield return ("SetCharacterClass", 8); yield return ("AcceptQuest", 16); yield return ("AbandonQuest", 16);
        yield return ("ClaimQuestReward", 24); yield return ("UnlockSkill", 40); yield return ("AssignSkillLoadout", 32);
    }

    private static ProgressStateBatchBeginPacket FullHeader(int kind, long sequence, long revision)
        => new()
        {
            ProtocolVersion = 2, BatchSequence = sequence, Kind = kind, Operation = string.Empty, CommandEpoch = 0, RequestedSequence = 0,
            ProgressRevision = revision, ChangedDomainMask = kind == 1 ? 255 : 127,
            InventorySlotCount = 24, EquipmentSlotCount = 3, CurrencyCount = 1, StatusCount = 1, QuestCount = Client.CatalogQuestCount, QuestObjectiveCount = Client.CatalogQuestObjectiveCount,
            SkillCount = Client.CatalogSkillCount, SkillLoadoutCount = 6, CompendiumCount = Client.CatalogItemCount, ShopCatalogCount = kind == 1 ? Client.CatalogItemCount : 0,
            RecipeCount = kind == 1 ? Client.CatalogRecipeCount : 0, RecipeIngredientCount = kind == 1 ? Client.CatalogRecipeIngredientCount : 0,
        };

    private static void SeedProgressIdentity(Client client, long revision)
    {
        const string user = "header-user";
        const string session = "77777777-7777-7777-7777-777777777777";
        SetPrivateField(client, "_userId", user);
        SetPrivateField(client, "<SessionId>k__BackingField", session);
        ClientProgressCommandState state = (ClientProgressCommandState)GetPrivateField(client, "_progressCommands");
        Assert.IsTrue(state.ApplyAccepted(new ClientProgressIdentity(user, session), 2, 40, 50, revision));
    }

    private static ProgressStateBatchBeginPacket CreatePendingCommandHeader(Client client, string operation, int mask, long sequence)
    {
        SeedProgressIdentity(client, 1);
        ClientProgressCommandState state = (ClientProgressCommandState)GetPrivateField(client, "_progressCommands");
        ClientProgressIdentity identity = new("header-user", "77777777-7777-7777-7777-777777777777");
        Assert.IsTrue(state.TryGetNextMetadata(identity, out ClientProgressCommandMetadata metadata));
        Assert.IsTrue(state.TryFreezePending(identity, operation, metadata, new byte[] { 1 }, out _));
        var header = new ProgressStateBatchBeginPacket
        {
            ProtocolVersion = 2, BatchSequence = sequence, Kind = 2, Operation = operation, CommandEpoch = metadata.CommandEpoch,
            RequestedSequence = metadata.Sequence, ProgressRevision = 2, ChangedDomainMask = mask,
        };
        SetCommandCounts(header, mask);
        return header;
    }

    private static void SetCommandCounts(ProgressStateBatchBeginPacket packet, int mask)
    {
        packet.InventorySlotCount = (mask & 1) != 0 ? 24 : 0;
        packet.EquipmentSlotCount = (mask & 2) != 0 ? 3 : 0;
        packet.CurrencyCount = (mask & 4) != 0 ? 1 : 0;
        packet.StatusCount = (mask & 8) != 0 ? 1 : 0;
        packet.QuestCount = (mask & 16) != 0 ? Client.CatalogQuestCount : 0;
        packet.QuestObjectiveCount = (mask & 16) != 0 ? Client.CatalogQuestObjectiveCount : 0;
        packet.SkillCount = (mask & 32) != 0 ? 10 : 0;
        packet.SkillLoadoutCount = (mask & 32) != 0 ? 6 : 0;
        packet.CompendiumCount = (mask & 64) != 0 ? Client.CatalogItemCount : 0;
        packet.ShopCatalogCount = packet.RecipeCount = packet.RecipeIngredientCount = 0;
    }

    private static void ChangeOneTargetCount(ProgressStateBatchBeginPacket packet, int mask)
    {
        if ((mask & 1) != 0) { packet.InventorySlotCount--; return; }
        if ((mask & 2) != 0) { packet.EquipmentSlotCount--; return; }
        if ((mask & 4) != 0) { packet.CurrencyCount--; return; }
        if ((mask & 8) != 0) { packet.StatusCount--; return; }
        if ((mask & 16) != 0) { packet.QuestCount--; return; }
        if ((mask & 32) != 0) { packet.SkillCount--; return; }
        packet.CompendiumCount--;
    }

    private void AssertHeaderRejectedBeforeStageAllocation(AtomicFixture fixture, ProgressStateBatchBeginPacket packet, string label)
    {
        int eventCount = 0;
        fixture.Inventory.InventoryChanged += () => eventCount++;
        Assert.DoesNotThrow(() => InvokePrivate(fixture.Client, "OnProgressBatchBegin", packet, null), label);
        Assert.IsTrue(fixture.Client.RecoveryRequired, label);
        Assert.IsNull(GetPrivateField(fixture.Inventory, "_stagedSlots"), label);
        Assert.IsNull(GetPrivateField(fixture.Status, "_stagedStatus"), label);
        Assert.AreEqual(0, eventCount, label);
        Assert.IsNotNull(fixture.Client.PendingProgressCommand, label + " preserves matching pending command.");
    }

    private static IClientProgressCommandPacket MismatchedPacket(string operation)
        => operation == "Buy"
            ? new InventoryUseRequestPacket { SlotIndex = 0 }
            : new ShopBuyRequestPacket { ItemId = "potion", Count = 1 };

    private static IEnumerable<(string Operation, IClientProgressCommandPacket Packet)> MaximumLegalCommands(long count)
    {
        string id = new string('x', 128);
        yield return ("UseItem", new InventoryUseRequestPacket { SlotIndex = 23 });
        yield return ("DiscardItem", new InventoryDiscardRequestPacket { SlotIndex = 23, Count = count });
        yield return ("Equip", new EquipmentEquipRequestPacket { SlotIndex = 23 });
        yield return ("Unequip", new EquipmentUnequipRequestPacket { EquipSlot = 2 });
        yield return ("Buy", new ShopBuyRequestPacket { ItemId = id, Count = count });
        yield return ("Sell", new ShopSellRequestPacket { SlotIndex = 23, Count = count });
        yield return ("Craft", new CraftRequestPacket { RecipeId = id });
        yield return ("Gather", new GatherRequestPacket { GatherNodeId = id });
        yield return ("SetCharacterClass", new CharacterClassChangeRequestPacket { Class = 3 });
        yield return ("AcceptQuest", new QuestAcceptRequestPacket { QuestId = id });
        yield return ("AbandonQuest", new QuestAbandonRequestPacket { QuestId = id });
        yield return ("ClaimQuestReward", new QuestClaimRequestPacket { QuestId = id });
        yield return ("UnlockSkill", new SkillUnlockRequestPacket { SkillId = id });
        yield return ("AssignSkillLoadout", new SkillLoadoutAssignRequestPacket { Slot = 5, SkillId = id });
    }

    private void AssertHeaderRejectedBeforeStageAllocation(ProgressStateBatchBeginPacket packet)
    {
        AtomicFixture fixture = CreateAtomicFixture();
        ConfigureOwnedAttempt(fixture.Client, null, 17);
        int eventCount = 0;
        fixture.Inventory.InventoryChanged += () => eventCount++;
        Assert.DoesNotThrow(() => InvokePrivate(fixture.Client, "OnProgressBatchBegin", packet, null));
        Assert.IsTrue(fixture.Client.RecoveryRequired);
        Assert.IsNull(GetPrivateField(fixture.Inventory, "_stagedSlots"));
        Assert.IsNull(GetPrivateField(fixture.Status, "_stagedStatus"));
        Assert.AreEqual(0, eventCount);
        Assert.IsNull(fixture.Client.PendingProgressCommand);
    }

    private sealed class AtomicFixture
    {
        internal Client Client;
        internal ClientInventorySystem Inventory;
        internal ClientStatusSystem Status;
        internal ClientQuestSystem Quest;
        internal ClientSkillSystem Skill;
    }

    private sealed class ThrowingClientProgressStateStage : MonoBehaviour, IClientProgressStateStage
    {
        public bool ApplyCalled;
        public void BeginProgressStage(LiteNetLib.NetPeer peer, int generation, bool fullSnapshot) { }
        public void DiscardProgressStage() { }
        public bool ValidateProgressStage(bool fullSnapshot, out string error) { error = string.Empty; return true; }
        public bool HasStagedDomain(string domain) => false;
        public int GetStagedCount(string packetKind) => 0;
        public void ApplyPreparedProgressStage() { ApplyCalled = true; throw new InvalidOperationException("must not be called"); }
    }

    private static IEnumerable<(string Operation, IClientProgressCommandPacket Packet)> Commands(long boundary)
    {
        yield return ("UseItem", new InventoryUseRequestPacket { SlotIndex = 1 });
        yield return ("DiscardItem", new InventoryDiscardRequestPacket { SlotIndex = 2, Count = boundary });
        yield return ("Equip", new EquipmentEquipRequestPacket { SlotIndex = 3 });
        yield return ("Unequip", new EquipmentUnequipRequestPacket { EquipSlot = 1 });
        yield return ("Buy", new ShopBuyRequestPacket { ItemId = "potion", Count = boundary });
        yield return ("Sell", new ShopSellRequestPacket { SlotIndex = 4, Count = boundary });
        yield return ("Craft", new CraftRequestPacket { RecipeId = "recipe" });
        yield return ("Gather", new GatherRequestPacket { GatherNodeId = "node" });
        yield return ("SetCharacterClass", new CharacterClassChangeRequestPacket { Class = 2 });
        yield return ("AcceptQuest", new QuestAcceptRequestPacket { QuestId = "quest" });
        yield return ("AbandonQuest", new QuestAbandonRequestPacket { QuestId = "quest" });
        yield return ("ClaimQuestReward", new QuestClaimRequestPacket { QuestId = "quest" });
        yield return ("UnlockSkill", new SkillUnlockRequestPacket { SkillId = "skill" });
        yield return ("AssignSkillLoadout", new SkillLoadoutAssignRequestPacket { Slot = 1, SkillId = "skill" });
    }

    private static ProgressTerminalPacket Terminal(string operation, long epoch, long requestedSequence, string outcome, bool recorded, long nextSequence, long revision)
        => new()
        {
            ProtocolVersion = 2,
            Operation = operation,
            Outcome = outcome,
            Recorded = recorded,
            CommandEpoch = epoch,
            RequestedSequence = requestedSequence,
            NextSequence = nextSequence,
            ProgressRevision = revision,
        };

    private static ProgressStateBatchBeginPacket Batch(int kind, string operation, int mask, int inventory, int equipment, int currency, int status, int quest, int objectives, int skill, int loadout, int compendium, int catalog, int recipe, int ingredients)
        => new()
        {
            Kind = kind, Operation = operation, ChangedDomainMask = mask, InventorySlotCount = inventory, EquipmentSlotCount = equipment,
            CurrencyCount = currency, StatusCount = status, QuestCount = quest, QuestObjectiveCount = objectives, SkillCount = skill,
            SkillLoadoutCount = loadout, CompendiumCount = compendium, ShopCatalogCount = catalog, RecipeCount = recipe, RecipeIngredientCount = ingredients,
        };

    private static bool ValidateCounts(MethodInfo method, List<IClientProgressStateStage> stages, ProgressStateBatchBeginPacket batch)
    {
        object[] arguments = { stages, batch, null };
        return (bool)method.Invoke(null, arguments);
    }

    private sealed class CountingStage : IClientProgressStateStage
    {
        private readonly Dictionary<string, int> _counts = new();
        public void Set(ProgressStateBatchBeginPacket packet)
        {
            _counts["Inventory"] = packet.InventorySlotCount; _counts["Equipment"] = packet.EquipmentSlotCount; _counts["Wallet"] = packet.CurrencyCount;
            _counts["Status"] = packet.StatusCount; _counts["Quest"] = packet.QuestCount; _counts["QuestObjective"] = packet.QuestObjectiveCount;
            _counts["Skill"] = packet.SkillCount; _counts["SkillLoadout"] = packet.SkillLoadoutCount; _counts["Compendium"] = packet.CompendiumCount;
            _counts["Catalog"] = packet.ShopCatalogCount; _counts["Recipe"] = packet.RecipeCount; _counts["RecipeIngredient"] = packet.RecipeIngredientCount;
        }
        public void BeginProgressStage(LiteNetLib.NetPeer peer, int generation, bool fullSnapshot) { }
        public void DiscardProgressStage() { }
        public bool ValidateProgressStage(bool fullSnapshot, out string error) { error = string.Empty; return true; }
        public bool HasStagedDomain(string domain) => false;
        public int GetStagedCount(string packetKind) => _counts.TryGetValue(packetKind, out int value) ? value : 0;
    }

    private static byte[] Serialize(IClientProgressCommandPacket packet) => packet switch
    {
        InventoryUseRequestPacket value => SerializePacket(value),
        InventoryDiscardRequestPacket value => SerializePacket(value),
        EquipmentEquipRequestPacket value => SerializePacket(value),
        EquipmentUnequipRequestPacket value => SerializePacket(value),
        ShopBuyRequestPacket value => SerializePacket(value),
        ShopSellRequestPacket value => SerializePacket(value),
        CraftRequestPacket value => SerializePacket(value),
        GatherRequestPacket value => SerializePacket(value),
        CharacterClassChangeRequestPacket value => SerializePacket(value),
        QuestAcceptRequestPacket value => SerializePacket(value),
        QuestAbandonRequestPacket value => SerializePacket(value),
        QuestClaimRequestPacket value => SerializePacket(value),
        SkillUnlockRequestPacket value => SerializePacket(value),
        SkillLoadoutAssignRequestPacket value => SerializePacket(value),
        _ => throw new ArgumentOutOfRangeException(nameof(packet)),
    };

    private static byte[] SerializePacket<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        byte[] bytes = new byte[writer.Length];
        Buffer.BlockCopy(writer.Data, 0, bytes, 0, writer.Length);
        return bytes;
    }

    private static void Dispatch<T>(Client client, T packet) where T : class, new()
    {
        byte[] bytes = SerializePacket(packet);
        client.Processor.ReadAllPackets(new NetDataReader(bytes, 0, bytes.Length));
    }

    private static object GetPrivateField(object instance, string name)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(instance);

    private static void SetPrivateField(object instance, string name, object value)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.SetValue(instance, value);

    private static void InvokeLifecycle(object instance, string methodName)
        => instance.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(instance, null);

    private static void InvokePrivate(object instance, string methodName, params object[] arguments)
        => instance.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(instance, arguments);
}
