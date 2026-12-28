using GatewayServer;
using Seamless.Progression;

namespace Seamless.Progress;

/// <summary>One request-local canonical aggregate. It never imports legacy service or DTO state.</summary>
internal sealed class PlayerProgressAggregate
{
    private readonly QuestCatalog _quests;
    private readonly SkillCatalog _skills;
    private readonly ItemCatalog _items;
    private readonly CanonicalProgressState _state;

    private PlayerProgressAggregate(QuestCatalog quests, SkillCatalog skills, ItemCatalog items, CanonicalProgressState state)
        => (_quests, _skills, _items, _state) = (quests, skills, items, state);

    internal static bool TryCreate(QuestCatalog quests, SkillCatalog skills, ItemCatalog items, CanonicalProgressState state, out PlayerProgressAggregate? aggregate)
    {
        aggregate = null;
        if (quests is null || skills is null || items is null || !CanonicalProgressValidator.IsValid(quests, skills, items, state)) return false;
        aggregate = new PlayerProgressAggregate(quests, skills, items, state);
        return true;
    }

    internal CanonicalOperationResult ApplyNormal(NormalProgressCommand command, CanonicalProgressState? inventoryEvidence = null) => CanonicalProgressEngine.ApplyNormal(command, _state, _quests, _skills, _items, inventoryEvidence);
    internal CanonicalOperationResult ApplyEnemyKilled(string enemyId, long experienceGranted, ItemDefinition? discoveredDrop) => CanonicalProgressEngine.ApplyEnemyKilled(_state, enemyId, experienceGranted, discoveredDrop, _quests, _items);
    internal CanonicalOperationResult ApplyZoneVisited(string zoneId) => CanonicalProgressEngine.ApplyZoneVisited(_state, zoneId, _quests);
    internal CanonicalOperationResult ApplyProgressionEvent(QuestObjectiveKind kind, string targetId) => CanonicalProgressEngine.ApplyProgressionEvent(_state, kind, targetId, _quests);
    internal CanonicalOperationResult ApplyExperienceGrant(long experience) => CanonicalProgressEngine.ApplyExperienceGrant(_state, experience);
    internal CanonicalProgressState Export() => _state.Clone();
}

internal static class CanonicalProgressValidator
{
    internal static bool IsValid(QuestCatalog quests, SkillCatalog skills, ItemCatalog items, CanonicalProgressState state)
    {
        if (state is null || state.Gold is < 0 or > ProgressOptions.MaxGold || state.Status.Level is < 1 or > CanonicalProgressState.MaxLevel ||
            state.Status.ExperienceWithinLevel < 0 || state.Status.ExperienceWithinLevel >= 100L * state.Status.Level || state.Status.ExperienceWithinLevel > int.MaxValue ||
            state.Status.UnspentSkillPoints is < 0 or > CanonicalProgressState.MaxUnspentSkillPoints || state.Status.CharacterClass is < 0 or > 3 ||
            state.ClaimedExperience < 0 || state.SkillLoadout.Length != CanonicalProgressState.SkillLoadoutSlotCount)
            return false;
        if (state.Inventory.Count > CanonicalProgressState.InventorySlotCount || state.Inventory.Select(stack => stack.Slot).Distinct().Count() != state.Inventory.Count ||
            state.Inventory.Select(stack => stack.StackId).Concat(state.Equipment.Values.Select(item => item.StackId)).Distinct().Count() != state.Inventory.Count + state.Equipment.Count)
            return false;
        if (state.Inventory.Any(stack => stack.Slot is < 0 or >= CanonicalProgressState.InventorySlotCount || !items.TryGet(stack.ItemId, out ItemDefinition definition) || definition.DefinitionVersion != stack.DefinitionVersion || stack.Quantity <= 0 || stack.Quantity > definition.MaxStack)) return false;
        if (state.Equipment.Any(pair => pair.Key is < 0 or >= CanonicalProgressState.EquipmentSlotCount || !items.TryGet(pair.Value.ItemId, out ItemDefinition definition) || definition.Category != ItemCategory.Equipment || definition.DefinitionVersion != pair.Value.DefinitionVersion || definition.EquipSlot is null || (int)definition.EquipSlot.Value != pair.Key)) return false;
        if (state.EnemyKills.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is <= 0 or > CanonicalProgressState.MaxEnemyKillCount)) return false;
        if (state.DiscoveredItems.Any(item => string.IsNullOrWhiteSpace(item.ItemId) || !items.TryGet(item.ItemId, out ItemDefinition definition) || definition.DefinitionVersion != item.DefinitionVersion) || state.DiscoveredItems.Select(item => item.ItemId).Distinct(StringComparer.Ordinal).Count() != state.DiscoveredItems.Count) return false;
        if (!skills.Skills.Where(skill => string.IsNullOrEmpty(skill.ParentSkillId)).All(skill => state.LearnedSkills.Contains(skill.Id)) || state.LearnedSkills.Any(id => !skills.TryGet(id, out SkillDefinition definition) || (!string.IsNullOrEmpty(definition.ParentSkillId) && !state.LearnedSkills.Contains(definition.ParentSkillId)))) return false;
        IEnumerable<string> assigned = state.SkillLoadout.Where(id => !string.IsNullOrEmpty(id));
        if (assigned.Distinct(StringComparer.Ordinal).Count() != assigned.Count() || assigned.Any(id => !state.LearnedSkills.Contains(id))) return false;
        foreach ((string id, CanonicalQuest quest) in state.Quests)
        {
            if (id != quest.QuestId || !quests.TryGet(id, out QuestDefinition definition) || quest.Status is < 0 or > 3 || quest.ObjectiveCounts.Length != definition.Objectives.Count) return false;
            bool fulfilled = true;
            for (int index = 0; index < quest.ObjectiveCounts.Length; index++) { long count = quest.ObjectiveCounts[index]; if (count < 0 || count > definition.Objectives[index].RequiredCount) return false; fulfilled &= count == definition.Objectives[index].RequiredCount; }
            if ((quest.Status == (int)QuestStatus.Active && fulfilled) || ((quest.Status is (int)QuestStatus.Completed or (int)QuestStatus.Claimed) && !fulfilled) || (quest.Status == (int)QuestStatus.Available && quest.ObjectiveCounts.Any(count => count != 0))) return false;
        }
        return true;
    }
}
