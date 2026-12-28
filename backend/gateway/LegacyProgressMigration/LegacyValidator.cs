using GatewayServer;

namespace Seamless.LegacyProgress;

internal sealed record LegacyValidationIssue(string Code, string Path);
internal sealed record LegacyTransformation(string Code, string Path, int From, int To);
internal sealed record LegacyAssetIdentity(string Location, int SourceSlot, int Slot, string ItemId, int Quantity, int Occurrence, Guid AssetId);
internal sealed record LegacyValidationResult(
    IReadOnlyList<LegacyValidationIssue> Issues,
    IReadOnlyList<LegacyTransformation> Transformations,
    IReadOnlyList<LegacyAssetIdentity> Assets)
{
    internal bool IsValid => Issues.Count == 0;
}

internal sealed class LegacyValidator(ItemCatalog itemCatalog, QuestCatalog questCatalog, SkillCatalog skillCatalog)
{
    private const int InventorySlotCount = 24;
    private const int SkillLoadoutCount = 6;
    private const int MaxIssues = 256;

    internal LegacyValidationResult Validate(string userId, long revision, LegacyPlayerProgressSnapshotV1 snapshot)
    {
        var issues = new List<LegacyValidationIssue>();
        var transformations = new List<LegacyTransformation>();
        var assets = new List<LegacyAssetIdentity>();
        AddIf(issues, string.IsNullOrWhiteSpace(userId) || userId.Length > 128, "InvalidUserId", "UserId");
        AddIf(issues, revision < 1, "InvalidRevision", "Revision");
        AddIf(issues, snapshot.SchemaVersion > LegacyPlayerProgressSnapshotV1.CurrentSchemaVersion, "UnsupportedSchemaVersion", "SchemaVersion");

        ValidateStatus(snapshot.Status, issues);
        ValidateInventory(userId, revision, snapshot.Inventory, issues, assets);
        ValidateQuests(snapshot.Quests, issues);
        ValidateSkills(snapshot.Skills, issues, transformations);
        ValidateCompendium(snapshot.Compendium, issues);
        return new LegacyValidationResult(issues, transformations, assets);
    }

    private static void ValidateStatus(LegacyStatusV1? status, List<LegacyValidationIssue> issues)
    {
        if (status is null) { Add(issues, "MissingStatus", "Status"); return; }
        bool levelValid = status.Level >= 1 && status.Level <= 1_000_000;
        AddIf(issues, !levelValid, "InvalidLevel", "Status.Level");
        AddIf(issues, status.Experience < 0 || (levelValid && status.Experience >= 100L * status.Level), "InvalidExperience", "Status.Experience");
        AddIf(issues, status.UnspentSkillPoints < 0 || status.UnspentSkillPoints > 1_000_000, "InvalidSkillPoints", "Status.UnspentSkillPoints");
        AddIf(issues, status.CharacterClass is < 0 or > 3, "InvalidCharacterClass", "Status.CharacterClass");
    }

    private void ValidateInventory(string userId, long revision, LegacyInventoryV1? inventory, List<LegacyValidationIssue> issues, List<LegacyAssetIdentity> assets)
    {
        if (inventory is null) { Add(issues, "MissingInventory", "Inventory"); return; }
        AddIf(issues, !inventory.IsInitialized, "InventoryNotInitialized", "Inventory.IsInitialized");
        AddIf(issues, inventory.Gold < 0 || inventory.Gold > 1_000_000_000, "InvalidGold", "Inventory.Gold");
        if (inventory.Slots is null) Add(issues, "MissingInventorySlots", "Inventory.Slots");
        else
        {
            var slots = new HashSet<int>();
            var validStacks = new List<(LegacyInventorySlotV1 Value, ItemDefinition Definition)>();
            foreach (LegacyInventorySlotV1? value in inventory.Slots)
            {
                if (value is null) { Add(issues, "NullInventorySlot", "Inventory.Slots"); continue; }
                string path = $"Inventory.Slots[{value.SlotIndex}]";
                bool slotValid = value.SlotIndex >= 0 && value.SlotIndex < InventorySlotCount;
                bool slotUnique = slotValid && slots.Add(value.SlotIndex);
                AddIf(issues, !slotValid, "InvalidInventorySlot", path);
                AddIf(issues, slotValid && !slotUnique, "DuplicateInventorySlot", path);
                if (!itemCatalog.TryGet(value.ItemId ?? string.Empty, out ItemDefinition? definition)) Add(issues, "UnknownInventoryItem", path + ".ItemId");
                else
                {
                    AddIf(issues, value.Count < 1, "InvalidInventoryCount", path + ".Count");
                    if (slotUnique && value.Count > 0)
                        validStacks.Add((value, definition));
                }
            }

            BuildInventoryAssetPlan(userId, revision, validStacks, slots, issues, assets);
        }

        if (inventory.Equipment is null) Add(issues, "MissingEquipment", "Inventory.Equipment");
        else
        {
            var equipmentSlots = new HashSet<int>();
            foreach (LegacyEquipmentSlotV1? value in inventory.Equipment)
            {
                if (value is null) { Add(issues, "NullEquipmentSlot", "Inventory.Equipment"); continue; }
                string path = $"Inventory.Equipment[{value.Slot}]";
                AddIf(issues, value.Slot is < 0 or > 2, "InvalidEquipmentSlot", path);
                AddIf(issues, !equipmentSlots.Add(value.Slot), "DuplicateEquipmentSlot", path);
                if (!itemCatalog.TryGet(value.ItemId ?? string.Empty, out ItemDefinition? definition)) Add(issues, "UnknownEquipmentItem", path + ".ItemId");
                else
                {
                    AddIf(issues, definition.Category != ItemCategory.Equipment || (int?)definition.EquipSlot != value.Slot, "EquipmentSlotMismatch", path + ".ItemId");
                    if (value.Slot is >= 0 and <= 2)
                        assets.Add(new LegacyAssetIdentity("equipment", value.Slot, value.Slot, definition.Id, 1, 0, DeterministicAssetId.Create("equipment", userId, revision, value.Slot, definition.Id, 0)));
                }
            }
        }
    }

    private static void BuildInventoryAssetPlan(
        string userId,
        long revision,
        IReadOnlyList<(LegacyInventorySlotV1 Value, ItemDefinition Definition)> stacks,
        HashSet<int> occupiedSlots,
        List<LegacyValidationIssue> issues,
        List<LegacyAssetIdentity> assets)
    {
        foreach ((LegacyInventorySlotV1 value, ItemDefinition definition) in stacks.OrderBy(static stack => stack.Value.SlotIndex))
        {
            int remaining = value.Count;
            int occurrence = 0;
            AddAsset(value.SlotIndex);
            while (remaining > 0)
            {
                int targetSlot = Enumerable.Range(0, InventorySlotCount).FirstOrDefault(slot => !occupiedSlots.Contains(slot), -1);
                if (targetSlot < 0)
                {
                    Add(issues, "InventoryCapacityExceeded", $"Inventory.Slots[{value.SlotIndex}].Count");
                    break;
                }

                occupiedSlots.Add(targetSlot);
                AddAsset(targetSlot);
            }

            void AddAsset(int targetSlot)
            {
                int quantity = Math.Min(remaining, definition.MaxStack);
                assets.Add(new LegacyAssetIdentity(
                    "inventory",
                    value.SlotIndex,
                    targetSlot,
                    definition.Id,
                    quantity,
                    occurrence,
                    DeterministicAssetId.Create("inventory", userId, revision, value.SlotIndex, definition.Id, occurrence)));
                remaining -= quantity;
                occurrence++;
            }
        }
    }

    private void ValidateQuests(LegacyQuestStateV1? state, List<LegacyValidationIssue> issues)
    {
        if (state is null) { Add(issues, "MissingQuests", "Quests"); return; }
        AddIf(issues, state.ClaimedExperience < 0, "InvalidClaimedExperience", "Quests.ClaimedExperience");
        if (state.Quests is null) { Add(issues, "MissingQuestEntries", "Quests.Quests"); return; }
        var questIds = new HashSet<string>(StringComparer.Ordinal);
        int activeCount = 0;
        for (int questIndex = 0; questIndex < state.Quests.Count; questIndex++)
        {
            LegacyQuestProgressV1? value = state.Quests[questIndex];
            string path = $"Quests.Quests[{questIndex}]";
            if (value is null) { Add(issues, "NullQuest", path); continue; }
            string questId = value.QuestId ?? string.Empty;
            AddIf(issues, !questIds.Add(questId), "DuplicateQuest", path);
            AddIf(issues, value.Status is < 0 or > 3, "InvalidQuestStatus", path + ".Status");
            if (!questCatalog.TryGet(questId, out QuestDefinition? definition)) { Add(issues, "UnknownQuest", path + ".QuestId"); continue; }
            if (value.ObjectiveCounts is null) { Add(issues, "MissingQuestObjectives", path + ".ObjectiveCounts"); continue; }
            AddIf(issues, value.ObjectiveCounts.Count != definition.Objectives.Count, "QuestObjectiveCountMismatch", path + ".ObjectiveCounts");
            int count = Math.Min(value.ObjectiveCounts.Count, definition.Objectives.Count);
            bool fulfilled = value.ObjectiveCounts.Count == definition.Objectives.Count;
            for (int index = 0; index < count; index++)
            {
                int objectiveCount = value.ObjectiveCounts[index];
                AddIf(issues, objectiveCount < 0 || objectiveCount > definition.Objectives[index].RequiredCount, "InvalidQuestObjectiveValue", path + $".ObjectiveCounts[{index}]");
                fulfilled &= objectiveCount == definition.Objectives[index].RequiredCount;
            }
            if (value.Status == 1) activeCount++;
            AddIf(issues, value.Status == 0 && value.ObjectiveCounts.Any(static value => value != 0), "AvailableQuestHasProgress", path);
            AddIf(issues, value.Status == 1 && fulfilled, "ActiveQuestAlreadyFulfilled", path);
            AddIf(issues, value.Status is 2 or 3 && !fulfilled, "FinishedQuestNotFulfilled", path);
        }
        AddIf(issues, activeCount > questCatalog.MaxActiveQuests, "TooManyActiveQuests", "Quests.Quests");
    }

    private void ValidateSkills(
        LegacySkillStateV1? state,
        List<LegacyValidationIssue> issues,
        List<LegacyTransformation> transformations)
    {
        if (state is null) { Add(issues, "MissingSkills", "Skills"); return; }
        if (state.LearnedSkillIds is null) { Add(issues, "MissingLearnedSkills", "Skills.LearnedSkillIds"); return; }
        var learned = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? value in state.LearnedSkillIds)
        {
            string id = value ?? string.Empty;
            AddIf(issues, !learned.Add(id), "DuplicateLearnedSkill", "Skills.LearnedSkillIds");
            AddIf(issues, !skillCatalog.TryGet(id, out _), "UnknownLearnedSkill", "Skills.LearnedSkillIds");
        }

        foreach (SkillDefinition definition in skillCatalog.Skills)
        {
            if (string.IsNullOrEmpty(definition.ParentSkillId))
                AddIf(issues, !learned.Contains(definition.Id), "MissingRootSkill", "Skills.LearnedSkillIds");
            else if (learned.Contains(definition.Id))
                AddIf(issues, !learned.Contains(definition.ParentSkillId), "MissingParentSkill", "Skills.LearnedSkillIds");
        }

        if (state.Loadout is null) { Add(issues, "MissingSkillLoadout", "Skills.Loadout"); return; }
        AddIf(issues, state.Loadout.Count > SkillLoadoutCount, "SkillLoadoutTooLong", "Skills.Loadout");
        if (state.Loadout.Count < SkillLoadoutCount)
            transformations.Add(new LegacyTransformation("PadSkillLoadout", "Skills.Loadout", state.Loadout.Count, SkillLoadoutCount));
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < state.Loadout.Count; index++)
        {
            string id = state.Loadout[index] ?? string.Empty;
            if (id.Length == 0) continue;
            AddIf(issues, !assigned.Add(id), "DuplicateLoadoutSkill", $"Skills.Loadout[{index}]");
            AddIf(issues, !skillCatalog.TryGet(id, out _), "UnknownLoadoutSkill", $"Skills.Loadout[{index}]");
            AddIf(issues, !learned.Contains(id), "UnlearnedLoadoutSkill", $"Skills.Loadout[{index}]");
        }
    }

    private void ValidateCompendium(LegacyCompendiumV1? state, List<LegacyValidationIssue> issues)
    {
        if (state is null) { Add(issues, "MissingCompendium", "Compendium"); return; }
        if (state.DiscoveredItemIds is null) Add(issues, "MissingDiscoveredItems", "Compendium.DiscoveredItemIds");
        else
        {
            var discovered = new HashSet<string>(StringComparer.Ordinal);
            foreach (string? value in state.DiscoveredItemIds)
            {
                string id = value ?? string.Empty;
                AddIf(issues, !discovered.Add(id), "DuplicateDiscoveredItem", "Compendium.DiscoveredItemIds");
                AddIf(issues, !itemCatalog.TryGet(id, out _), "UnknownDiscoveredItem", "Compendium.DiscoveredItemIds");
            }
        }

        if (state.Kills is null) Add(issues, "MissingKillCounts", "Compendium.Kills");
        else
        {
            var enemies = new HashSet<string>(StringComparer.Ordinal);
            foreach (LegacyEnemyKillCountV1? value in state.Kills)
            {
                if (value is null) { Add(issues, "NullKillCount", "Compendium.Kills"); continue; }
                string id = value.EnemyId ?? string.Empty;
                AddIf(issues, string.IsNullOrWhiteSpace(id), "InvalidEnemyId", "Compendium.Kills.EnemyId");
                AddIf(issues, !enemies.Add(id), "DuplicateEnemyKillCount", "Compendium.Kills.EnemyId");
                AddIf(issues, value.Count < 1 || value.Count > 1_000_000_000, "InvalidEnemyKillCount", "Compendium.Kills.Count");
            }
        }
    }

    private static void AddIf(List<LegacyValidationIssue> issues, bool condition, string code, string path)
    {
        if (condition) Add(issues, code, path);
    }

    private static void Add(List<LegacyValidationIssue> issues, string code, string path)
    {
        if (issues.Count < MaxIssues) issues.Add(new LegacyValidationIssue(code, path));
    }
}
