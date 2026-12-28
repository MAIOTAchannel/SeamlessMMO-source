using GatewayServer;
using Seamless.Progression;
using Seamless.Gameplay;

namespace Seamless.Progress;

/// <summary>Canonical rows projected into one request-local, long-native progress state.</summary>
internal sealed class CanonicalProgressState
{
    internal const int InventorySlotCount = 24;
    internal const int SkillLoadoutSlotCount = 6;
    internal const int EquipmentSlotCount = 3;
    internal const long MaxEnemyKillCount = 1_000_000_000L;
    internal const int MaxLevel = 1_000_000;
    internal const int MaxUnspentSkillPoints = 1_000_000;

    internal long Gold { get; set; }
    internal CanonicalStatus Status { get; set; } = new();
    internal long ClaimedExperience { get; set; }
    internal List<CanonicalStack> Inventory { get; } = [];
    internal Dictionary<int, CanonicalEquipment> Equipment { get; } = [];
    internal Dictionary<string, CanonicalQuest> Quests { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> LearnedSkills { get; } = new(StringComparer.Ordinal);
    internal string[] SkillLoadout { get; } = new string[SkillLoadoutSlotCount];
    internal Dictionary<string, long> EnemyKills { get; } = new(StringComparer.Ordinal);
    internal List<CanonicalDiscoveredItem> DiscoveredItems { get; } = [];

    internal CanonicalProgressState Clone()
    {
        CanonicalProgressState clone = new() { Gold = Gold, Status = Status with { }, ClaimedExperience = ClaimedExperience };
        clone.Inventory.AddRange(Inventory.Select(stack => stack with { }));
        foreach ((int slot, CanonicalEquipment item) in Equipment) clone.Equipment.Add(slot, item with { });
        foreach ((string id, CanonicalQuest quest) in Quests) clone.Quests.Add(id, quest with { ObjectiveCounts = quest.ObjectiveCounts.ToArray() });
        clone.LearnedSkills.UnionWith(LearnedSkills);
        Array.Copy(SkillLoadout, clone.SkillLoadout, SkillLoadout.Length);
        foreach ((string id, long count) in EnemyKills) clone.EnemyKills.Add(id, count);
        clone.DiscoveredItems.AddRange(DiscoveredItems.Select(item => item with { }));
        return clone;
    }
}

internal sealed record CanonicalStatus
{
    internal int Level { get; init; } = 1;
    internal long ExperienceWithinLevel { get; init; }
    internal int UnspentSkillPoints { get; init; }
    internal int CharacterClass { get; init; }
}

internal sealed record CanonicalStack(Guid StackId, int Slot, string ItemId, int DefinitionVersion, long Quantity);
internal sealed record CanonicalEquipment(Guid StackId, string ItemId, int DefinitionVersion);
internal sealed record CanonicalQuest(string QuestId, int Status, long[] ObjectiveCounts);
internal sealed record CanonicalDiscoveredItem(string ItemId, int DefinitionVersion);
internal sealed record CanonicalOperationResult(string Outcome, bool Changed, string[] ChangedDomains)
{
    internal static CanonicalOperationResult Success(params string[] domains) => new("Ok", true, domains.OrderBy(value => value, StringComparer.Ordinal).ToArray());
    internal static CanonicalOperationResult Fail(string outcome) => new(outcome, false, []);
}

/// <summary>Pure rules over a request-local canonical state. Catalogs are read-only inputs.</summary>
internal static class CanonicalProgressEngine
{
    internal static CanonicalOperationResult ApplyInventory(NormalProgressCommand command, CanonicalProgressState state, ItemCatalog catalog)
    {
        if (command.Operation is "Buy" or "Sell" or "DiscardItem" && command.Count > int.MaxValue)
            return CanonicalOperationResult.Fail("LimitExceeded");
        CanonicalProgressState trial = state.Clone();
        CanonicalOperationResult result = command.Operation switch
        {
            "UseItem" => Use(command, trial, catalog),
            "DiscardItem" => Discard(command, trial),
            "Craft" => Craft(command, trial, catalog),
            "Gather" => Gather(command, trial, catalog),
            "Equip" => Equip(command, trial, catalog),
            "Unequip" => Unequip(command, trial, catalog),
            "Buy" => Buy(command, trial, catalog),
            "Sell" => Sell(command, trial, catalog),
            _ => CanonicalOperationResult.Fail("InvalidInput"),
        };
        if (result.Changed) Copy(state, trial);
        return result;
    }

    /// <summary>catalog 由来の固定経験値を加算する。level 上限や skill point 上限に当たれば何も変えない。</summary>
    internal static CanonicalOperationResult ApplyExperienceGrant(CanonicalProgressState state, long experience)
    {
        if (experience < 0) return CanonicalOperationResult.Fail("InvalidInput");
        if (experience == 0) return CanonicalOperationResult.Fail("NoChange");
        CanonicalProgressState trial = state.Clone();
        if (!TryAddExperience(trial, experience)) return CanonicalOperationResult.Fail("LimitReached");
        Copy(state, trial);
        return CanonicalOperationResult.Success("Status");
    }

    /// <param name="inventoryEvidence">所持品・装備の権威行。aggregate は inventory を持たないため、受注時の目的補正にだけ使う。</param>
    internal static CanonicalOperationResult ApplyNormal(NormalProgressCommand command, CanonicalProgressState state, QuestCatalog quests, SkillCatalog skills, ItemCatalog items, CanonicalProgressState? inventoryEvidence = null)
    {
        CanonicalProgressState trial = state.Clone();
        CanonicalOperationResult result = command.Operation switch
        {
            "SetCharacterClass" => SetCharacterClass(command, trial),
            "AcceptQuest" => AcceptQuest(command, trial, quests, inventoryEvidence ?? trial),
            "AbandonQuest" => AbandonQuest(command, trial, quests),
            "ClaimQuestReward" => ClaimQuestReward(command, trial, quests),
            "UnlockSkill" => UnlockSkill(command, trial, skills),
            "AssignSkillLoadout" => AssignSkillLoadout(command, trial, skills),
            _ => CanonicalOperationResult.Fail("InvalidInput"),
        };
        if (result.Changed) Copy(state, trial);
        return result;
    }

    internal static CanonicalOperationResult ApplyEnemyKilled(CanonicalProgressState state, string enemyId, long experienceGranted, ItemDefinition? discoveredDrop, QuestCatalog quests, ItemCatalog items)
    {
        if (string.IsNullOrWhiteSpace(enemyId) || experienceGranted < 0) return CanonicalOperationResult.Fail("InvalidInput");
        CanonicalProgressState trial = state.Clone();
        long current = trial.EnemyKills.GetValueOrDefault(enemyId);
        if (current < 0 || current >= CanonicalProgressState.MaxEnemyKillCount || !TryAddExperience(trial, experienceGranted)) return CanonicalOperationResult.Fail("LimitReached");
        trial.EnemyKills[enemyId] = checked(current + 1);
        bool questChanged = ApplyQuestEvent(trial, quests, QuestObjectiveKind.Kill, enemyId);
        if (discoveredDrop is not null)
        {
            if (!items.TryGet(discoveredDrop.Id, out ItemDefinition verified) || verified.DefinitionVersion != discoveredDrop.DefinitionVersion) return CanonicalOperationResult.Fail("InvalidState");
            if (!trial.DiscoveredItems.Any(item => item.ItemId == verified.Id && item.DefinitionVersion == verified.DefinitionVersion))
            {
                trial.DiscoveredItems.Add(new CanonicalDiscoveredItem(verified.Id, verified.DefinitionVersion));
            }
        }
        Copy(state, trial);
        List<string> domains = ["Compendium"];
        if (experienceGranted != 0) domains.Add("Status");
        if (questChanged) domains.Add("Quest");
        return CanonicalOperationResult.Success(domains.ToArray());
    }

    /// <summary>
    /// 採取・合成・装備の成功を Active クエストの目的へ反映する。inventory 操作の確定後にだけ呼び、
    /// 変化が無ければ状態を触らない。
    /// </summary>
    internal static CanonicalOperationResult ApplyProgressionEvent(CanonicalProgressState state, QuestObjectiveKind kind, string targetId, QuestCatalog quests)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return CanonicalOperationResult.Fail("InvalidInput");
        CanonicalProgressState trial = state.Clone();
        if (!ApplyQuestEvent(trial, quests, kind, targetId)) return CanonicalOperationResult.Fail("NoChange");
        Copy(state, trial);
        return CanonicalOperationResult.Success("Quest");
    }

    internal static CanonicalOperationResult ApplyZoneVisited(CanonicalProgressState state, string zoneId, QuestCatalog quests)
    {
        if (string.IsNullOrWhiteSpace(zoneId)) return CanonicalOperationResult.Fail("InvalidInput");
        CanonicalProgressState trial = state.Clone();
        if (!ApplyQuestEvent(trial, quests, QuestObjectiveKind.VisitZone, zoneId)) return CanonicalOperationResult.Fail("NoChange");
        Copy(state, trial);
        return CanonicalOperationResult.Success("Quest");
    }

    private static CanonicalOperationResult Use(NormalProgressCommand command, CanonicalProgressState state, ItemCatalog catalog)
    {
        CanonicalStack? stack = FindStack(state, command.SlotIndex);
        if (stack is null || !catalog.TryGet(stack.ItemId, out ItemDefinition item) || item.Category != ItemCategory.Consumable) return CanonicalOperationResult.Fail("InvalidState");
        RemoveFromSlot(state, stack, 1);
        return CanonicalOperationResult.Success("Inventory");
    }
    private static CanonicalOperationResult Discard(NormalProgressCommand command, CanonicalProgressState state)
    {
        if (command.Count <= 0) return CanonicalOperationResult.Fail("InvalidState");
        CanonicalStack? stack = FindStack(state, command.SlotIndex);
        if (stack is null) return CanonicalOperationResult.Fail("InvalidState");
        if (stack.Quantity < command.Count) return CanonicalOperationResult.Fail("NotEnoughItems");
        RemoveFromSlot(state, stack, command.Count);
        return CanonicalOperationResult.Success("Inventory");
    }
    private static CanonicalOperationResult Craft(NormalProgressCommand command, CanonicalProgressState state, ItemCatalog catalog)
    {
        if (!catalog.TryGetRecipe(command.RecipeId, out RecipeDefinition recipe)) return CanonicalOperationResult.Fail("UnknownRecipe");
        foreach (IGrouping<string, RecipeIngredient> group in recipe.Ingredients.GroupBy(ingredient => ingredient.ItemId, StringComparer.Ordinal))
            if (CountItem(state, group.Key) < group.Sum(ingredient => (long)ingredient.Count)) return CanonicalOperationResult.Fail("NotEnoughItems");
        foreach (RecipeIngredient ingredient in recipe.Ingredients) RemoveItem(state, ingredient.ItemId, ingredient.Count);
        return TryAdd(state, catalog, recipe.ResultItemId, recipe.ResultCount) ? CanonicalOperationResult.Success("Inventory") : CanonicalOperationResult.Fail("SlotFull");
    }
    private static CanonicalOperationResult Gather(NormalProgressCommand command, CanonicalProgressState state, ItemCatalog catalog)
    {
        if (!TryResolveGatherNode(command.GatherNodeId, out string itemId)) return CanonicalOperationResult.Fail("InvalidState");
        if (!catalog.TryGet(itemId, out _)) return CanonicalOperationResult.Fail("UnknownItem");
        return TryAdd(state, catalog, itemId, 1) ? CanonicalOperationResult.Success("Inventory") : CanonicalOperationResult.Fail("SlotFull");
    }
    private static CanonicalOperationResult Equip(NormalProgressCommand command, CanonicalProgressState state, ItemCatalog catalog)
    {
        CanonicalStack? stack = FindStack(state, command.SlotIndex);
        if (stack is null || !catalog.TryGet(stack.ItemId, out ItemDefinition item) || item.Category != ItemCategory.Equipment || item.EquipSlot is null) return CanonicalOperationResult.Fail("InvalidState");
        int slot = (int)item.EquipSlot.Value;
        CanonicalEquipment? previous = state.Equipment.GetValueOrDefault(slot);
        RemoveFromSlot(state, stack, 1);
        if (previous is not null && !TryAdd(state, catalog, previous.ItemId, 1, previous.StackId)) return CanonicalOperationResult.Fail("SlotFull");
        state.Equipment[slot] = new CanonicalEquipment(stack.StackId, item.Id, item.DefinitionVersion);
        return CanonicalOperationResult.Success("Equipment", "Inventory");
    }
    private static CanonicalOperationResult Unequip(NormalProgressCommand command, CanonicalProgressState state, ItemCatalog catalog)
    {
        if (!state.Equipment.TryGetValue(command.EquipmentSlot, out CanonicalEquipment? item)) return CanonicalOperationResult.Fail("InvalidState");
        if (!TryAdd(state, catalog, item.ItemId, 1, item.StackId)) return CanonicalOperationResult.Fail("SlotFull");
        state.Equipment.Remove(command.EquipmentSlot);
        return CanonicalOperationResult.Success("Equipment", "Inventory");
    }
    private static CanonicalOperationResult Buy(NormalProgressCommand command, CanonicalProgressState state, ItemCatalog catalog)
    {
        if (command.Count <= 0) return CanonicalOperationResult.Fail("InvalidState");
        if (!catalog.TryGet(command.ItemId, out ItemDefinition item)) return CanonicalOperationResult.Fail("UnknownItem");
        // 非売品（合成報酬など）はショップ一覧に無い ID を直接指定しても購入させない。
        if (!item.CanPurchase) return CanonicalOperationResult.Fail("InvalidState");
        long cost;
        try { cost = checked((long)item.BuyPrice * command.Count); }
        catch (OverflowException) { return CanonicalOperationResult.Fail("LimitExceeded"); }
        if (state.Gold < cost) return CanonicalOperationResult.Fail("NotEnoughGold");
        if (!TryAdd(state, catalog, item.Id, command.Count)) return CanonicalOperationResult.Fail("SlotFull");
        state.Gold -= cost;
        return CanonicalOperationResult.Success("Inventory", "Wallet");
    }
    private static CanonicalOperationResult Sell(NormalProgressCommand command, CanonicalProgressState state, ItemCatalog catalog)
    {
        if (command.Count <= 0) return CanonicalOperationResult.Fail("InvalidState");
        CanonicalStack? stack = FindStack(state, command.SlotIndex);
        if (stack is null) return CanonicalOperationResult.Fail("InvalidState");
        if (stack.Quantity < command.Count) return CanonicalOperationResult.Fail("NotEnoughItems");
        if (!catalog.TryGet(stack.ItemId, out ItemDefinition item)) return CanonicalOperationResult.Fail("UnknownItem");
        try { state.Gold = checked(state.Gold + checked((long)item.SellPrice * command.Count)); }
        catch (OverflowException) { return CanonicalOperationResult.Fail("LimitExceeded"); }
        if (state.Gold > ProgressOptions.MaxGold) return CanonicalOperationResult.Fail("LimitExceeded");
        RemoveFromSlot(state, stack, command.Count);
        return CanonicalOperationResult.Success("Inventory", "Wallet");
    }

    private static CanonicalOperationResult SetCharacterClass(NormalProgressCommand command, CanonicalProgressState state)
    {
        if (command.CharacterClass is < 0 or > 3) return CanonicalOperationResult.Fail("InvalidState");
        if (state.Status.CharacterClass == command.CharacterClass) return CanonicalOperationResult.Fail("NoChange");
        state.Status = state.Status with { CharacterClass = command.CharacterClass };
        return CanonicalOperationResult.Success("Status");
    }
    private static CanonicalOperationResult AcceptQuest(NormalProgressCommand command, CanonicalProgressState state, QuestCatalog catalog, CanonicalProgressState inventoryEvidence)
    {
        if (!catalog.TryGet(command.QuestId, out QuestDefinition definition)) return CanonicalOperationResult.Fail("UnknownQuest");
        if (state.Quests.TryGetValue(definition.Id, out CanonicalQuest? existing) && existing.Status != (int)QuestStatus.Available) return CanonicalOperationResult.Fail("InvalidState");
        // 前提クエストは報告（Claimed）まで済んでいる必要がある。Legacy の QuestService.CanAccept と同じ規則。
        if (definition.PrerequisiteQuestId is string prerequisite &&
            (!state.Quests.TryGetValue(prerequisite, out CanonicalQuest? required) || required.Status != (int)QuestStatus.Claimed))
            return CanonicalOperationResult.Fail("InvalidState");
        if (state.Quests.Values.Count(quest => quest.Status == (int)QuestStatus.Active) >= catalog.MaxActiveQuests) return CanonicalOperationResult.Fail("TooManyActive");
        long[] counts = new long[definition.Objectives.Count];
        // 旅支度は再入時に所持素材・胴当て・装備状態から目的を補正する（Legacy の ApplyTrailRecovery と同じ規則）。
        ApplyTrailRecovery(inventoryEvidence, definition, counts);
        bool fulfilled = counts.Length > 0 && !counts.Where((value, index) => value < definition.Objectives[index].RequiredCount).Any();
        state.Quests[definition.Id] = new CanonicalQuest(definition.Id, fulfilled ? (int)QuestStatus.Completed : (int)QuestStatus.Active, counts);
        return CanonicalOperationResult.Success("Quest");
    }
    private static CanonicalOperationResult AbandonQuest(NormalProgressCommand command, CanonicalProgressState state, QuestCatalog catalog)
    {
        if (!catalog.TryGet(command.QuestId, out _)) return CanonicalOperationResult.Fail("UnknownQuest");
        if (!state.Quests.TryGetValue(command.QuestId, out CanonicalQuest? quest) || quest.Status != (int)QuestStatus.Active) return CanonicalOperationResult.Fail("InvalidState");
        state.Quests.Remove(command.QuestId);
        return CanonicalOperationResult.Success("Quest");
    }
    private static CanonicalOperationResult ClaimQuestReward(NormalProgressCommand command, CanonicalProgressState state, QuestCatalog catalog)
    {
        if (!catalog.TryGet(command.QuestId, out QuestDefinition definition)) return CanonicalOperationResult.Fail("UnknownQuest");
        if (!state.Quests.TryGetValue(definition.Id, out CanonicalQuest? quest) || quest.Status != (int)QuestStatus.Completed) return CanonicalOperationResult.Fail("InvalidState");
        try
        {
            if (!TryAddExperience(state, definition.RewardExperience)) return CanonicalOperationResult.Fail("LimitReached");
            state.ClaimedExperience = checked(state.ClaimedExperience + definition.RewardExperience);
        }
        catch (OverflowException) { return CanonicalOperationResult.Fail("LimitReached"); }
        state.Quests[definition.Id] = quest with { Status = (int)QuestStatus.Claimed };
        return CanonicalOperationResult.Success("Quest", "Status");
    }
    private static CanonicalOperationResult UnlockSkill(NormalProgressCommand command, CanonicalProgressState state, SkillCatalog catalog)
    {
        if (!catalog.TryGet(command.SkillId, out SkillDefinition definition)) return CanonicalOperationResult.Fail("UnknownSkill");
        if (state.LearnedSkills.Contains(definition.Id)) return CanonicalOperationResult.Fail("AlreadyLearned");
        if (state.Status.Level < definition.RequiredLevel) return CanonicalOperationResult.Fail("LevelTooLow");
        if (!string.IsNullOrEmpty(definition.ParentSkillId) && !state.LearnedSkills.Contains(definition.ParentSkillId)) return CanonicalOperationResult.Fail("ParentNotLearned");
        if (state.Status.UnspentSkillPoints < definition.PointCost) return CanonicalOperationResult.Fail("NotEnoughPoints");
        state.LearnedSkills.Add(definition.Id);
        state.Status = state.Status with { UnspentSkillPoints = checked(state.Status.UnspentSkillPoints - definition.PointCost) };
        return CanonicalOperationResult.Success("Skill", "Status");
    }
    private static CanonicalOperationResult AssignSkillLoadout(NormalProgressCommand command, CanonicalProgressState state, SkillCatalog catalog)
    {
        if (command.LoadoutSlot is < 0 or >= CanonicalProgressState.SkillLoadoutSlotCount) return CanonicalOperationResult.Fail("InvalidSlot");
        if (string.IsNullOrEmpty(command.SkillId)) { state.SkillLoadout[command.LoadoutSlot] = string.Empty; return CanonicalOperationResult.Success("Skill"); }
        if (!catalog.TryGet(command.SkillId, out SkillDefinition definition)) return CanonicalOperationResult.Fail("UnknownSkill");
        if (state.Status.Level < definition.RequiredLevel || !state.LearnedSkills.Contains(definition.Id)) return CanonicalOperationResult.Fail("Locked");
        for (int index = 0; index < state.SkillLoadout.Length; index++) if (index != command.LoadoutSlot && state.SkillLoadout[index] == definition.Id) state.SkillLoadout[index] = string.Empty;
        state.SkillLoadout[command.LoadoutSlot] = definition.Id;
        return CanonicalOperationResult.Success("Skill");
    }

    private static void ApplyTrailRecovery(CanonicalProgressState inventory, QuestDefinition definition, long[] counts)
    {
        bool equipped = inventory.Equipment.Values.Any(item => item.ItemId == "armor_trail");
        bool hasArmor = equipped || CountItem(inventory, "armor_trail") > 0;
        Dictionary<(QuestObjectiveKind Kind, string Target), long> evidence = new()
        {
            [(QuestObjectiveKind.Gather, "material_iron_ore")] = hasArmor ? 3 : Math.Max(0, CountItem(inventory, "material_iron_ore")),
            [(QuestObjectiveKind.Gather, "material_fiber")] = hasArmor ? 2 : Math.Max(0, CountItem(inventory, "material_fiber")),
            [(QuestObjectiveKind.Craft, "recipe_trail_armor")] = hasArmor ? 1 : 0,
            [(QuestObjectiveKind.Equip, "armor_trail")] = equipped ? 1 : 0,
        };
        for (int index = 0; index < definition.Objectives.Count; index++)
        {
            QuestObjectiveDefinition objective = definition.Objectives[index];
            if (evidence.TryGetValue((objective.Kind, objective.TargetId), out long inferred))
                counts[index] = Math.Min(objective.RequiredCount, Math.Max(counts[index], inferred));
        }
    }

    private static bool ApplyQuestEvent(CanonicalProgressState state, QuestCatalog catalog, QuestObjectiveKind kind, string targetId)
    {
        bool changed = false;
        foreach ((string id, CanonicalQuest quest) in state.Quests.ToArray())
        {
            if (quest.Status != (int)QuestStatus.Active || !catalog.TryGet(id, out QuestDefinition definition)) continue;
            long[] counts = quest.ObjectiveCounts.ToArray(); bool questChanged = false;
            for (int index = 0; index < definition.Objectives.Count; index++)
            {
                QuestObjectiveDefinition objective = definition.Objectives[index];
                if (objective.Kind != kind || !string.Equals(objective.TargetId, targetId, StringComparison.Ordinal) || counts[index] >= objective.RequiredCount) continue;
                counts[index] = Math.Min((long)objective.RequiredCount, checked(counts[index] + 1)); questChanged = true;
            }
            if (!questChanged) continue;
            state.Quests[id] = quest with { Status = counts.Where((value, index) => value < definition.Objectives[index].RequiredCount).Any() ? (int)QuestStatus.Active : (int)QuestStatus.Completed, ObjectiveCounts = counts };
            changed = true;
        }
        return changed;
    }
    private static bool TryAddExperience(CanonicalProgressState state, long amount)
    {
        try
        {
            long experience = checked(state.Status.ExperienceWithinLevel + amount); int level = state.Status.Level; int points = state.Status.UnspentSkillPoints;
            while (experience >= RequiredExperienceFor(level))
            {
                if (level >= CanonicalProgressState.MaxLevel || points >= CanonicalProgressState.MaxUnspentSkillPoints) return false;
                experience -= RequiredExperienceFor(level); level = checked(level + 1); points = checked(points + 1);
            }
            if (experience > int.MaxValue) return false;
            state.Status = state.Status with { Level = level, ExperienceWithinLevel = experience, UnspentSkillPoints = points };
            return true;
        }
        catch (OverflowException) { return false; }
    }
    private static long RequiredExperienceFor(int level) => checked(100L * level);
    internal static bool TryResolveGatherNode(string nodeId, out string itemId)
    {
        if (StarterTownGameplayCatalog.IsEnabled() && StarterTownGameplayCatalog.TryGetGather(nodeId, out StarterTownGameplayCatalog.Point point))
            return ReturnGather(point.MaterialId, out itemId);
        return (nodeId ?? string.Empty) switch
    {
        "forest-tree" => ReturnGather("material_wood", out itemId),
        "iron-vein" => ReturnGather("material_iron_ore", out itemId),
        "herb-patch" => ReturnGather("material_herb", out itemId),
        "fiber-bush" => ReturnGather("material_fiber", out itemId),
        "crystal-vein" => ReturnGather("material_crystal", out itemId),
        // Adventure Trail の固定採取ノード。Zone が近接/Node 権威を検証した後に Gateway が投入する。
        "trail_grassland_iron_ore_01" => ReturnGather("material_iron_ore", out itemId),
        "trail_grassland_fiber_01" => ReturnGather("material_fiber", out itemId),
        _ => ReturnGather(string.Empty, out itemId),
        };
    }
    private static bool ReturnGather(string value, out string itemId) { itemId = value; return value.Length != 0; }
    private static CanonicalStack? FindStack(CanonicalProgressState state, int slot) => state.Inventory.SingleOrDefault(stack => stack.Slot == slot);
    private static long CountItem(CanonicalProgressState state, string itemId) => state.Inventory.Where(stack => stack.ItemId == itemId).Sum(stack => stack.Quantity);
    private static void RemoveItem(CanonicalProgressState state, string itemId, long count)
    {
        foreach (CanonicalStack stack in state.Inventory.OrderBy(stack => stack.Slot).ToArray()) { if (count == 0) break; if (stack.ItemId != itemId) continue; long take = Math.Min(stack.Quantity, count); RemoveFromSlot(state, stack, take); count -= take; }
    }
    private static void RemoveFromSlot(CanonicalProgressState state, CanonicalStack stack, long count)
    {
        int index = state.Inventory.IndexOf(stack); long remaining = checked(stack.Quantity - count);
        if (remaining == 0) state.Inventory.RemoveAt(index); else state.Inventory[index] = stack with { Quantity = remaining };
    }
    private static bool TryAdd(CanonicalProgressState state, ItemCatalog catalog, string itemId, long count, Guid? firstStackId = null)
    {
        if (count <= 0 || !catalog.TryGet(itemId, out ItemDefinition definition)) return false;
        long remaining = count;
        foreach (CanonicalStack stack in state.Inventory.OrderBy(stack => stack.Slot).ToArray())
        {
            if (remaining == 0) break; if (stack.ItemId != itemId) continue;
            long space = definition.MaxStack - stack.Quantity; if (space <= 0) continue;
            long take = Math.Min(space, remaining); int index = state.Inventory.IndexOf(stack); state.Inventory[index] = stack with { Quantity = checked(stack.Quantity + take) }; remaining -= take;
        }
        for (int slot = 0; slot < CanonicalProgressState.InventorySlotCount && remaining > 0; slot++)
        {
            if (FindStack(state, slot) is not null) continue;
            long take = Math.Min(definition.MaxStack, remaining); state.Inventory.Add(new CanonicalStack(firstStackId ?? Guid.NewGuid(), slot, itemId, definition.DefinitionVersion, take)); firstStackId = null; remaining -= take;
        }
        return remaining == 0;
    }
    private static void Copy(CanonicalProgressState destination, CanonicalProgressState source)
    {
        destination.Gold = source.Gold; destination.Status = source.Status; destination.ClaimedExperience = source.ClaimedExperience;
        destination.Inventory.Clear(); destination.Inventory.AddRange(source.Inventory); destination.Equipment.Clear(); foreach ((int key, CanonicalEquipment value) in source.Equipment) destination.Equipment.Add(key, value);
        destination.Quests.Clear(); foreach ((string key, CanonicalQuest value) in source.Quests) destination.Quests.Add(key, value); destination.LearnedSkills.Clear(); destination.LearnedSkills.UnionWith(source.LearnedSkills); Array.Copy(source.SkillLoadout, destination.SkillLoadout, source.SkillLoadout.Length);
        destination.EnemyKills.Clear(); foreach ((string key, long value) in source.EnemyKills) destination.EnemyKills.Add(key, value); destination.DiscoveredItems.Clear(); destination.DiscoveredItems.AddRange(source.DiscoveredItems);
    }
}
