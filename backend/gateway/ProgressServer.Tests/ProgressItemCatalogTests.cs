using System.Text.Json.Nodes;
using Seamless.Progress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressItemCatalogTests
{
    private static JsonObject Shipped() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "items.json")))!.AsObject();

    [Fact]
    public void ShippedCatalogIsAccepted() => Assert.NotEmpty(ProgressItemCatalog.Parse(Shipped().ToJsonString()).Items);

    [Theory]
    [InlineData("catalogVersion", "CatalogVersion", "2")]
    [InlineData("catalogVersion", "catalogVersion", "2")]
    [InlineData("maxStack", "MaxStack", "99")]
    [InlineData("maxStack", "maxStack", "99")]
    [InlineData("count", "Count", "99")]
    public void DuplicatePropertiesCannotSubstituteValidatedValues(string property, string alias, string replacement)
    {
        string json = Shipped().ToJsonString();
        string pattern = "\\\"" + property + "\\\":\\d+";
        json = new System.Text.RegularExpressions.Regex(pattern).Replace(json,
            match => match.Value + ",\"" + alias + "\":" + replacement, 1);
        Assert.Throws<InvalidOperationException>(() => ProgressItemCatalog.Parse(json));
    }

    [Theory]
    [InlineData("goldAboveLimit")]
    [InlineData("goldNegative")]
    [InlineData("overStack")]
    [InlineData("tooManySlots")]
    [InlineData("undefinedCategory")]
    [InlineData("undefinedEquipmentSlot")]
    [InlineData("negativeBuy")]
    [InlineData("negativeSell")]
    [InlineData("missingVersion")]
    [InlineData("missingTradable")]
    [InlineData("negativeStartingCount")]
    public void InvalidCanonicalCatalogFailsBeforeAnyDatabaseWrite(string corruption)
    {
        JsonObject json = Shipped();
        JsonObject item = json["items"]![0]!.AsObject();
        switch (corruption)
        {
            case "goldAboveLimit": json["startingGold"] = 1_000_000_001; break;
            case "goldNegative": json["startingGold"] = -1; break;
            case "overStack": json["startingItems"]![0]!["count"] = 11; break;
            case "tooManySlots": json["startingItems"] = new JsonArray(Enumerable.Range(0, 25).Select(_ => json["startingItems"]![0]!.DeepClone()).ToArray()); break;
            case "undefinedCategory": item["category"] = "999"; break;
            case "undefinedEquipmentSlot": json["items"]![3]!["equipSlot"] = "999"; break;
            case "negativeBuy": item["buyPrice"] = -1; break;
            case "negativeSell": item["sellPrice"] = -1; break;
            case "missingVersion": item.Remove("definitionVersion"); break;
            case "missingTradable": item.Remove("tradable"); break;
            case "negativeStartingCount": json["startingItems"]![0]!["count"] = -1; break;
        }
        Assert.Throws<InvalidOperationException>(() => ProgressItemCatalog.Parse(json.ToJsonString()));
    }
}
