namespace Seamless.LegacyProgress;

internal sealed record LegacyPlayerProgressSnapshotV1
{
    internal const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public LegacyStatusV1? Status { get; init; } = new();
    public LegacyInventoryV1? Inventory { get; init; } = new();
    public LegacyQuestStateV1? Quests { get; init; } = new();
    public LegacySkillStateV1? Skills { get; init; } = new();
    public LegacyCompendiumV1? Compendium { get; init; } = new();
}

internal sealed record LegacyStatusV1
{
    public int Level { get; init; } = 1;
    public int Experience { get; init; }
    public int UnspentSkillPoints { get; init; }
    public int CharacterClass { get; init; }
}

internal sealed record LegacyInventoryV1
{
    public IReadOnlyList<LegacyInventorySlotV1?>? Slots { get; init; } = Array.Empty<LegacyInventorySlotV1?>();
    public IReadOnlyList<LegacyEquipmentSlotV1?>? Equipment { get; init; } = Array.Empty<LegacyEquipmentSlotV1?>();
    public int Gold { get; init; }
    public bool IsInitialized { get; init; }
}

internal sealed record LegacyInventorySlotV1
{
    public int SlotIndex { get; init; }
    public string? ItemId { get; init; } = string.Empty;
    public int Count { get; init; }
}

internal sealed record LegacyEquipmentSlotV1
{
    public int Slot { get; init; }
    public string? ItemId { get; init; } = string.Empty;
}

internal sealed record LegacyQuestStateV1
{
    public IReadOnlyList<LegacyQuestProgressV1?>? Quests { get; init; } = Array.Empty<LegacyQuestProgressV1?>();
    public int ClaimedExperience { get; init; }
}

internal sealed record LegacyQuestProgressV1
{
    public string? QuestId { get; init; } = string.Empty;
    public int Status { get; init; }
    public IReadOnlyList<int>? ObjectiveCounts { get; init; } = Array.Empty<int>();
}

internal sealed record LegacySkillStateV1
{
    public IReadOnlyList<string?>? LearnedSkillIds { get; init; } = Array.Empty<string?>();
    public IReadOnlyList<string?>? Loadout { get; init; } = Array.Empty<string?>();
}

internal sealed record LegacyCompendiumV1
{
    public IReadOnlyList<string?>? DiscoveredItemIds { get; init; } = Array.Empty<string?>();
    public IReadOnlyList<LegacyEnemyKillCountV1?>? Kills { get; init; } = Array.Empty<LegacyEnemyKillCountV1?>();
}

internal sealed record LegacyEnemyKillCountV1
{
    public string? EnemyId { get; init; } = string.Empty;
    public int Count { get; init; }
}
