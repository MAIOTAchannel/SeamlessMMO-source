using System.Reflection;
using System.Text.Json;

namespace StarterTown.RemoteLoad;

/// <summary>Validate the actual wire bundle counts before publishing admission or command completion.</summary>
internal sealed class BatchState
{
    private static readonly Dictionary<string, string> CountFields = new()
    {
        [nameof(InventorySlotStatePacket)] = "InventorySlotCount", [nameof(EquipmentSlotStatePacket)] = "EquipmentSlotCount",
        [nameof(CurrencyStatePacket)] = "CurrencyCount", [nameof(StatusStatePacket)] = "StatusCount",
        [nameof(QuestStatePacket)] = "QuestCount", [nameof(QuestObjectiveStatePacket)] = "QuestObjectiveCount",
        [nameof(SkillStatePacket)] = "SkillCount", [nameof(SkillLoadoutStatePacket)] = "SkillLoadoutCount",
        [nameof(CompendiumEntryStatePacket)] = "CompendiumCount", [nameof(ShopCatalogEntryPacket)] = "ShopCatalogCount",
        [nameof(RecipeStatePacket)] = "RecipeCount", [nameof(RecipeIngredientStatePacket)] = "RecipeIngredientCount"
    };
    private ProgressStateBatchBeginPacket? _begin;
    private readonly Dictionary<string, int> _counts = [];
    private readonly HashSet<string> _keys = [];
    private long _expectedBatchSequence = 1;
    private int? _class;
    internal ProgressStateBatchEndPacket? Completed { get; private set; }
    internal int Class { get; private set; } = -1;
    internal bool Open => _begin != null;
    internal void ResetConnection() { _begin = null; Completed = null; _expectedBatchSequence = 1; _counts.Clear(); _keys.Clear(); }
    internal void ConsumeCompleted() => Completed = null;

    internal void Begin(ProgressStateBatchBeginPacket packet)
    {
        if (_begin != null || Completed is { Kind: 2 } || packet.ProtocolVersion != 2 || packet.BatchSequence != _expectedBatchSequence || packet.BatchSequence == long.MaxValue || packet.ProgressRevision < 0 || packet.Kind is < 1 or > 3)
            throw new ToolFailure("InvalidBatchBegin");
        foreach (var p in typeof(ProgressStateBatchBeginPacket).GetProperties().Where(p => p.Name.EndsWith("Count")))
            if (p.GetValue(packet) is not int n || n < 0 || n > 4096) throw new ToolFailure("BatchBudgetExceeded");
        if (packet.Kind is 1 or 3)
        {
            if (packet.Operation != "" || packet.CommandEpoch != 0 || packet.RequestedSequence != 0 || packet.ChangedDomainMask != (packet.Kind == 1 ? 255 : 127) ||
                packet.InventorySlotCount != 24 || packet.EquipmentSlotCount != 3 || packet.CurrencyCount != 1 || packet.StatusCount != 1 || packet.SkillCount != 10 || packet.SkillLoadoutCount != 6 ||
                packet.QuestCount != 6 || packet.QuestObjectiveCount != 13 || packet.CompendiumCount < 18 ||
                (packet.Kind == 1 && (packet.ShopCatalogCount != 18 || packet.RecipeCount != 6 || packet.RecipeIngredientCount != 12)) ||
                (packet.Kind == 3 && (packet.ShopCatalogCount != 0 || packet.RecipeCount != 0 || packet.RecipeIngredientCount != 0))) throw new ToolFailure("IncompleteSnapshotHeader");
        }
        else if (packet.Operation != "SetCharacterClass" || packet.CommandEpoch <= 0 || packet.RequestedSequence <= 0 || packet.ChangedDomainMask != 8 ||
                 packet.StatusCount != 1 || typeof(ProgressStateBatchBeginPacket).GetProperties().Any(p => p.Name.EndsWith("Count") && p.Name != "StatusCount" && (int)p.GetValue(packet)! != 0))
            throw new ToolFailure("UnsupportedCommandBatch");
        _begin = Copy(packet); _counts.Clear(); _keys.Clear(); _class = null; Completed = null;
    }

    internal void Observe(object packet)
    {
        if (!CountFields.TryGetValue(packet.GetType().Name, out var count)) return;
        if (_begin == null) throw new ToolFailure("UnframedCanonicalState");
        if (_counts.GetValueOrDefault(count) >= (int)typeof(ProgressStateBatchBeginPacket).GetProperty(count)!.GetValue(_begin)!) throw new ToolFailure("BatchBodyExceedsBudget");
        string identity = packet switch
        {
            InventorySlotStatePacket p when p.SlotIndex is >= 0 and < 24 && p.Count >= 0 && p.ItemId != null && (p.Count == 0) == (p.ItemId.Length == 0) => p.SlotIndex.ToString(),
            EquipmentSlotStatePacket p when p.EquipSlot is >= 0 and < 3 && p.ItemId != null => p.EquipSlot.ToString(),
            CurrencyStatePacket p when p.Gold >= 0 => "singleton",
            StatusStatePacket => "singleton",
            QuestStatePacket p when !string.IsNullOrEmpty(p.QuestId) && p.Status is >= 0 and <= 3 && p.ObjectiveCount is >= 0 and <= 4096 => p.QuestId,
            QuestObjectiveStatePacket p when !string.IsNullOrEmpty(p.QuestId) && p.ObjectiveIndex >= 0 && p.Progress >= 0 && p.Required > 0 => p.QuestId + ":" + p.ObjectiveIndex,
            SkillStatePacket p when !string.IsNullOrEmpty(p.SkillId) && p.SkillId.Length <= 128 => p.SkillId,
            SkillLoadoutStatePacket p when p.Slot is >= 0 and < 6 && p.SkillId != null => p.Slot.ToString(),
            CompendiumEntryStatePacket p when !string.IsNullOrEmpty(p.EntryId) && p.KillCount >= 0 => p.EntryId,
            ShopCatalogEntryPacket p when !string.IsNullOrEmpty(p.ItemId) && p.MaxStack > 0 && p.BuyPrice >= 0 && p.SellPrice >= 0 => p.ItemId,
            RecipeStatePacket p when !string.IsNullOrEmpty(p.RecipeId) && !string.IsNullOrEmpty(p.ResultItemId) && p.ResultCount > 0 && p.IngredientCount is >= 0 and <= 10 => p.RecipeId,
            RecipeIngredientStatePacket p when !string.IsNullOrEmpty(p.RecipeId) && !string.IsNullOrEmpty(p.ItemId) && p.IngredientIndex is >= 0 and < 10 && p.Count > 0 => p.RecipeId + ":" + p.IngredientIndex,
            InventorySlotStatePacket or EquipmentSlotStatePacket or CurrencyStatePacket or QuestStatePacket or QuestObjectiveStatePacket or SkillLoadoutStatePacket or SkillStatePacket or CompendiumEntryStatePacket or ShopCatalogEntryPacket or RecipeStatePacket or RecipeIngredientStatePacket => throw new ToolFailure("InvalidBatchState"),
            _ => JsonSerializer.Serialize(packet, packet.GetType())
        };
        if (identity == null || !_keys.Add(packet.GetType().Name + ":" + identity)) throw new ToolFailure("InvalidOrDuplicateBatchState");
        _counts[count] = _counts.GetValueOrDefault(count) + 1;
        if (packet is StatusStatePacket status)
        {
            if (status.Class is < 0 or > 3 || status.Level < 1 || status.CurrentHealth < 0 || status.CurrentHealth > status.MaxHealth)
                throw new ToolFailure("InvalidStatusState");
            _class = status.Class;
        }
    }

    internal void End(ProgressStateBatchEndPacket end)
    {
        if (_begin == null) throw new ToolFailure("BatchEndWithoutBegin");
        foreach (PropertyInfo p in typeof(ProgressStateBatchBeginPacket).GetProperties())
        {
            object? begin = p.GetValue(_begin), last = typeof(ProgressStateBatchEndPacket).GetProperty(p.Name)!.GetValue(end);
            if (!Equals(begin, last)) throw new ToolFailure("BatchIdentityMismatch");
            if (p.Name.EndsWith("Count", StringComparison.Ordinal) && (begin is not int n || n < 0 || n > 4096 || n != _counts.GetValueOrDefault(p.Name)))
                throw new ToolFailure("BatchCountMismatch");
        }
        if (_begin.Kind == 1 && (_class == null || _begin.StatusCount != 1 || _begin.InventorySlotCount < 1)) throw new ToolFailure("IncompleteFullSnapshot");
        if (_class.HasValue) Class = _class.Value;
        Completed = Copy(end); _begin = null; _expectedBatchSequence++;
    }

    internal static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
}
