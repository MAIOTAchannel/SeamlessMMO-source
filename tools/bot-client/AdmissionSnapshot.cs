#nullable enable
namespace Seamless.BotClient;

internal sealed class AdmissionSnapshot
{
    private ProgressStateBatchBeginPacket? _begin;
    private readonly Dictionary<string, int> _remaining = [];
    private readonly HashSet<string> _keys = [];
    private readonly Dictionary<string, int> _quests = [];
    private readonly Dictionary<string, int> _recipes = [];
    private readonly Dictionary<string, HashSet<int>> _objectives = [];
    private readonly Dictionary<string, HashSet<int>> _ingredients = [];
    public bool Complete { get; private set; }
    public long Revision => _begin?.ProgressRevision ?? -1;

    public bool Begin(ProgressStateBatchBeginPacket p)
    {
        if (_begin != null || p.ProtocolVersion != 2 || p.BatchSequence != 1 || p.Kind != 1 || p.Operation != "" || p.CommandEpoch != 0 || p.RequestedSequence != 0 || p.ProgressRevision < 0 || p.ChangedDomainMask != 255 || p.InventorySlotCount != 24 || p.EquipmentSlotCount != 3 || p.CurrencyCount != 1 || p.StatusCount != 1 || p.QuestCount != 6 || p.QuestObjectiveCount != 13 || p.SkillCount != 10 || p.SkillLoadoutCount != 6 || p.CompendiumCount < 18 || p.ShopCatalogCount != 18 || p.RecipeCount != 6 || p.RecipeIngredientCount != 12)
            return false;
        _begin = p;
        _remaining.Clear();
        _remaining.Add(nameof(InventorySlotStatePacket), p.InventorySlotCount);
        _remaining.Add(nameof(EquipmentSlotStatePacket), p.EquipmentSlotCount);
        _remaining.Add(nameof(CurrencyStatePacket), p.CurrencyCount);
        _remaining.Add(nameof(StatusStatePacket), p.StatusCount);
        _remaining.Add(nameof(QuestStatePacket), p.QuestCount);
        _remaining.Add(nameof(QuestObjectiveStatePacket), p.QuestObjectiveCount);
        _remaining.Add(nameof(SkillStatePacket), p.SkillCount);
        _remaining.Add(nameof(SkillLoadoutStatePacket), p.SkillLoadoutCount);
        _remaining.Add(nameof(CompendiumEntryStatePacket), p.CompendiumCount);
        _remaining.Add(nameof(ShopCatalogEntryPacket), p.ShopCatalogCount);
        _remaining.Add(nameof(RecipeStatePacket), p.RecipeCount);
        _remaining.Add(nameof(RecipeIngredientStatePacket), p.RecipeIngredientCount);
        return true;
    }

    public bool Observe(object packet)
    {
        string name = packet.GetType().Name;
        if (_begin == null && name is nameof(InventorySlotStatePacket) or nameof(EquipmentSlotStatePacket) or nameof(CurrencyStatePacket) or nameof(StatusStatePacket) or nameof(QuestStatePacket) or nameof(QuestObjectiveStatePacket) or nameof(SkillStatePacket) or nameof(SkillLoadoutStatePacket) or nameof(CompendiumEntryStatePacket) or nameof(ShopCatalogEntryPacket) or nameof(RecipeStatePacket) or nameof(RecipeIngredientStatePacket))
            return false;
        if (Complete && _remaining.ContainsKey(name))
            return false;
        if (_begin == null || !_remaining.TryGetValue(name, out int count))
            return true;
        if (count <= 0)
            return false;
        if (!ValidateState(packet))
            return false;
        _remaining[packet.GetType().Name] = count - 1;
        return true;
    }

    public bool End(ProgressStateBatchEndPacket end)
    {
        if (_begin == null || Complete || _remaining.Values.Any(v => v != 0) || _quests.Any(pair => _objectives.GetValueOrDefault(pair.Key)?.Count != pair.Value && pair.Value != 0) || _recipes.Any(pair => _ingredients.GetValueOrDefault(pair.Key)?.Count != pair.Value && pair.Value != 0))
            return false;
        foreach (var property in typeof(ProgressStateBatchBeginPacket).GetProperties())
        {
            var other = typeof(ProgressStateBatchEndPacket).GetProperty(property.Name);
            if (other == null || !Equals(property.GetValue(_begin), other.GetValue(end)))
                return false;
        }
        Complete = true;
        return true;
    }

    public bool Accept(string userId, SessionAcceptedPacket packet, ClientProgressCommandState state) =>
        Complete && Revision == packet.ProgressRevision && state.ApplyAccepted(new ClientProgressIdentity(userId, packet.SessionId), packet.ProtocolVersion, packet.CommandEpoch, packet.NextSequence, packet.ProgressRevision);

    private bool Unique(string kind, string key) => _keys.Add(kind + ":" + key);

    private static bool Bounded(string? value, bool allowEmpty = false)
    {
        if (value == null || (!allowEmpty && value.Length == 0) || value.Length > 128)
            return false;
        try
        {
            return new System.Text.UTF8Encoding(false, true).GetByteCount(value) <= 128;
        }
        catch (System.Text.EncoderFallbackException)
        {
            return false;
        }
    }

    private bool ValidateState(object packet)
    {
        switch (packet)
        {
            case InventorySlotStatePacket p:
                return p.SlotIndex is >= 0 and < 24 && Bounded(p.ItemId, true) && p.Count >= 0 && Unique("inventory", p.SlotIndex.ToString());
            case EquipmentSlotStatePacket p:
                return p.EquipSlot is >= 0 and < 3 && Bounded(p.ItemId, true) && Unique("equipment", p.EquipSlot.ToString());
            case CurrencyStatePacket p:
                return p.Gold >= 0 && Unique("wallet", "0");
            case StatusStatePacket p:
                return p.Level >= 0 && p.Experience >= 0 && p.ExperienceToNextLevel >= 0 && p.UnspentSkillPoints >= 0 && p.Class is >= 0 and <= 3 && Unique("status", "0");
            case QuestStatePacket p:
                if (!Bounded(p.QuestId) || string.IsNullOrWhiteSpace(p.QuestId) || p.ObjectiveCount is < 0 or > 5 || p.Status is < 0 or > 3 || !_quests.TryAdd(p.QuestId, p.ObjectiveCount))
                    return false;
                return true;
            case QuestObjectiveStatePacket p:
                if (!Bounded(p.QuestId) || !Bounded(p.Description, true) || p.Progress < 0 || p.Required < 0 || !_quests.TryGetValue(p.QuestId, out int questCount) || p.ObjectiveIndex < 0 || p.ObjectiveIndex >= questCount)
                    return false;
                if (!_objectives.TryGetValue(p.QuestId, out var objectives))
                    _objectives[p.QuestId] = objectives = [];
                return objectives.Add(p.ObjectiveIndex);
            case SkillStatePacket p:
                return Bounded(p.SkillId) && !string.IsNullOrWhiteSpace(p.SkillId) && Bounded(p.Name, true) && Bounded(p.Description, true) && Bounded(p.ParentSkillId, true) && p.RequiredLevel >= 0 && p.PointCost >= 0 && Unique("skill", p.SkillId);
            case SkillLoadoutStatePacket p:
                return p.Slot is >= 0 and < 6 && Bounded(p.SkillId, true) && Unique("loadout", p.Slot.ToString());
            case CompendiumEntryStatePacket p:
                return Bounded(p.EntryId) && !string.IsNullOrWhiteSpace(p.EntryId) && Bounded(p.Name, true) && p.KillCount >= 0 && Unique(p.IsEnemy ? "enemy" : "item", p.EntryId);
            case ShopCatalogEntryPacket p:
                return Bounded(p.ItemId) && !string.IsNullOrWhiteSpace(p.ItemId) && Bounded(p.Name, true) && p.Category is >= 0 and <= 2 && p.EquipSlot is >= -1 and < 3 && p.BuyPrice >= 0 && p.SellPrice >= 0 && p.MaxStack > 0 && Unique("shop", p.ItemId);
            case RecipeStatePacket p:
                return Bounded(p.RecipeId) && !string.IsNullOrWhiteSpace(p.RecipeId) && Bounded(p.Name, true) && Bounded(p.ResultItemId) && p.ResultCount > 0 && p.IngredientCount is >= 0 and <= 10 && _recipes.TryAdd(p.RecipeId, p.IngredientCount);
            case RecipeIngredientStatePacket p:
                if (!Bounded(p.RecipeId) || !Bounded(p.ItemId) || p.Count <= 0 || !_recipes.TryGetValue(p.RecipeId, out int ingredientCount) || p.IngredientIndex < 0 || p.IngredientIndex >= ingredientCount)
                    return false;
                if (!_ingredients.TryGetValue(p.RecipeId, out var ingredients))
                    _ingredients[p.RecipeId] = ingredients = [];
                return ingredients.Add(p.IngredientIndex);
            default:
                return true;
        }
    }
}
