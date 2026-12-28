using System.Text.Json;
using GatewayServer;

namespace Seamless.Progress;

/// <summary>Canonical persistence requires explicit metadata and rejects legacy parser defaults.</summary>
internal static class ProgressItemCatalog
{
    internal static ItemCatalog Load(string path) => Parse(File.ReadAllText(path));

    internal static ItemCatalog Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        RequireUniqueProperties(root);
        Require(Integer(root, "catalogVersion") > 0);
        Require(Integer(root, "startingGold") is >= 0 and <= (int)ProgressOptions.MaxGold);
        Require(root.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Array);
        foreach (JsonElement item in items.EnumerateArray())
        {
            Require(Integer(item, "definitionVersion") > 0);
            Require(item.TryGetProperty("tradable", out JsonElement tradable) && tradable.ValueKind is JsonValueKind.True or JsonValueKind.False);
            Require(Integer(item, "maxStack") is > 0 and <= (int)ProgressOptions.MaxInventoryQuantity);
            Require(Integer(item, "buyPrice") >= 0 && Integer(item, "sellPrice") >= 0);
        }
        Require(ItemCatalog.TryParse(json, out ItemCatalog catalog, out _));
        foreach (ItemDefinition item in catalog.Items)
        {
            Require(Enum.IsDefined(item.Category));
            Require(item.EquipSlot is null || Enum.IsDefined(item.EquipSlot.Value));
            Require(item.Category != ItemCategory.Equipment || item.EquipSlot is not null && item.MaxStack == 1);
        }
        Require(root.TryGetProperty("startingItems", out JsonElement starting) && starting.ValueKind == JsonValueKind.Array);
        Require(starting.GetArrayLength() <= ProgressOptions.InventorySlots);
        foreach (JsonElement entry in starting.EnumerateArray())
        {
            Require(entry.TryGetProperty("itemId", out JsonElement id) && id.ValueKind == JsonValueKind.String);
            Require(catalog.TryGet(id.GetString()!, out ItemDefinition definition));
            int count = Integer(entry, "count");
            Require(count > 0 && count <= definition.MaxStack);
        }
        return catalog;
    }

    private static int Integer(JsonElement element, string property)
    {
        Require(element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Number);
        Require(value.TryGetInt32(out int number));
        return number;
    }

    private static void RequireUniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                Require(names.Add(property.Name));
                RequireUniqueProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement element in value.EnumerateArray()) RequireUniqueProperties(element);
        }
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidOperationException("The canonical item catalog has missing metadata or unsupported values.");
    }
}
