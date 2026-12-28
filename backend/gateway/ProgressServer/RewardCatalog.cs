using System.Text.Json;

namespace Seamless.Progress;

internal sealed class RewardCatalog
{
    internal const string DefaultFileName = "reward-catalog.json";
    private readonly Dictionary<string, KillRewardDefinition> _rewards;

    private RewardCatalog(Dictionary<string, KillRewardDefinition> rewards) => _rewards = rewards;

    internal static RewardCatalog Load(string path)
    {
        using FileStream stream = File.OpenRead(path);
        RewardCatalogFile file = JsonSerializer.Deserialize<RewardCatalogFile>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Reward catalog is empty.");
        return From(file.Rewards);
    }

    internal static RewardCatalog From(IEnumerable<KillRewardDefinition> definitions)
    {
        var rewards = new Dictionary<string, KillRewardDefinition>(StringComparer.Ordinal);
        foreach (KillRewardDefinition definition in definitions)
        {
            // DropItemId が空の報酬は経験値だけを与える（Adventure Trail の守護者など）。
            bool hasDrop = !string.IsNullOrWhiteSpace(definition.DropItemId);
            if (string.IsNullOrWhiteSpace(definition.EnemyId) || definition.EnemyId.Length > 128 ||
                definition.Experience < 0 || definition.Experience > ProgressOptions.MaxExperiencePerReward ||
                (hasDrop && (definition.DropItemId.Length > 128 ||
                    definition.DropDefinitionVersion < 1 || definition.DropMaxStack < 1 ||
                    definition.DropMaxStack > ProgressOptions.MaxInventoryQuantity)) ||
                !rewards.TryAdd(definition.EnemyId, definition))
            {
                throw new InvalidOperationException("Reward catalog contains an invalid or duplicate definition.");
            }
        }
        if (rewards.Count == 0) throw new InvalidOperationException("Reward catalog has no definitions.");
        return new RewardCatalog(rewards);
    }

    internal bool TryGet(string enemyId, out KillRewardDefinition definition)
        => _rewards.TryGetValue(enemyId, out definition!);

    internal IReadOnlyCollection<KillRewardDefinition> Definitions => _rewards.Values;

    private sealed class RewardCatalogFile
    {
        public KillRewardDefinition[] Rewards { get; set; } = [];
    }
}

internal sealed class KillRewardDefinition
{
    public string EnemyId { get; set; } = string.Empty;
    public long Experience { get; set; }
    public string DropItemId { get; set; } = string.Empty;
    public int DropDefinitionVersion { get; set; } = 1;
    public long DropMaxStack { get; set; }
    public bool HasDrop => !string.IsNullOrWhiteSpace(DropItemId);
}
