using System.Text.Json.Nodes;
using GatewayServer;
using Xunit;

namespace GatewayServer.Tests;

public sealed class ItemCatalogFingerprintTests
{
    private const string CatalogJson = """
        {
          "catalogVersion":1,"startingGold":100,
          "startingItems":[{"itemId":"potion","count":3},{"itemId":"wood","count":2}],
          "items":[
            {"id":"potion","name":"Potion","category":"consumable","definitionVersion":1,"tradable":true,"maxStack":10,"buyPrice":10,"sellPrice":2},
            {"id":"wood","name":"Wood","category":"material","definitionVersion":1,"tradable":false,"maxStack":20,"buyPrice":0,"sellPrice":1},
            {"id":"sword","name":"Sword","category":"equipment","equipSlot":"weapon","definitionVersion":1,"tradable":false,"maxStack":1,"buyPrice":50,"sellPrice":10}
          ],
          "recipes":[
            {"id":"r","name":"Recipe","ingredients":[{"itemId":"wood","count":2},{"itemId":"potion","count":1}],"resultItemId":"potion","resultCount":1},
            {"id":"r2","name":"Other","ingredients":[{"itemId":"wood","count":1}],"resultItemId":"potion","resultCount":1}
          ]
        }
        """;

    [Fact]
    public void DefinitionAndIngredientOrderingDoesNotChangeFingerprint()
    {
        JsonObject reordered = Read();
        Reverse(reordered, "items");
        Reverse(reordered, "recipes");
        Reverse(reordered["recipes"]![1]!.AsObject(), "ingredients");
        Assert.Equal(Parse(Read()).Fingerprint, Parse(reordered).Fingerprint);
    }

    [Theory]
    [InlineData("catalogVersion")]
    [InlineData("startingGold")]
    [InlineData("startingCount")]
    [InlineData("startingItemId")]
    [InlineData("ingredientItemId")]
    [InlineData("startingRemove")]
    [InlineData("startingAdd")]
    [InlineData("itemRemove")]
    [InlineData("itemAdd")]
    [InlineData("recipeRemove")]
    [InlineData("recipeAdd")]
    [InlineData("ingredientRemove")]
    [InlineData("ingredientAdd")]
    [InlineData("startingOrder")]
    [InlineData("itemId")]
    [InlineData("name")]
    [InlineData("category")]
    [InlineData("equipSlot")]
    [InlineData("definitionVersion")]
    [InlineData("tradable")]
    [InlineData("maxStack")]
    [InlineData("buyPrice")]
    [InlineData("sellPrice")]
    [InlineData("recipeId")]
    [InlineData("recipeName")]
    [InlineData("resultItemId")]
    [InlineData("resultCount")]
    [InlineData("ingredientCount")]
    public void EachCanonicalFieldChangeAltersFingerprint(string field)
    {
        JsonObject changed = Read();
        JsonNode firstItem = changed["items"]![0]!;
        JsonNode recipe = changed["recipes"]![0]!;
        switch (field)
        {
            case "catalogVersion": changed[field] = 2; break;
            case "startingGold": changed[field] = 101; break;
            case "startingCount": changed["startingItems"]![0]!["count"] = 4; break;
            case "startingItemId": changed["startingItems"]![0]!["itemId"] = "sword"; break;
            case "ingredientItemId": recipe["ingredients"]![0]!["itemId"] = "sword"; break;
            case "startingRemove": changed["startingItems"]!.AsArray().RemoveAt(0); break;
            case "startingAdd": changed["startingItems"]!.AsArray().Add(JsonNode.Parse("{\"itemId\":\"sword\",\"count\":1}")); break;
            case "itemRemove": changed["items"]!.AsArray().RemoveAt(2); break;
            case "itemAdd":
                JsonObject newItem = firstItem.DeepClone().AsObject(); newItem["id"] = "extra";
                changed["items"]!.AsArray().Add(newItem); break;
            case "recipeRemove": changed["recipes"]!.AsArray().RemoveAt(1); break;
            case "recipeAdd":
                JsonObject newRecipe = recipe.DeepClone().AsObject(); newRecipe["id"] = "extra";
                changed["recipes"]!.AsArray().Add(newRecipe); break;
            case "ingredientRemove": recipe["ingredients"]!.AsArray().RemoveAt(0); break;
            case "ingredientAdd": recipe["ingredients"]!.AsArray().Add(JsonNode.Parse("{\"itemId\":\"sword\",\"count\":1}")); break;
            case "startingOrder": Reverse(changed, "startingItems"); break;
            case "itemId": changed["items"]![2]!["id"] = "axe"; break;
            case "name": firstItem[field] = "Different name"; break;
            case "category": firstItem[field] = "material"; break;
            case "equipSlot": changed["items"]![2]![field] = "head"; break;
            case "definitionVersion": firstItem[field] = 2; break;
            case "tradable": firstItem[field] = false; break;
            case "maxStack": firstItem[field] = 11; break;
            case "buyPrice": firstItem[field] = 11; break;
            case "sellPrice": firstItem[field] = 3; break;
            case "recipeId": recipe["id"] = "renamed"; break;
            case "recipeName": recipe["name"] = "Changed recipe"; break;
            case "resultItemId": recipe[field] = "wood"; break;
            case "resultCount": recipe[field] = 2; break;
            case "ingredientCount": recipe["ingredients"]![0]!["count"] = 3; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
        Assert.NotEqual(Parse(Read()).Fingerprint, Parse(changed).Fingerprint);
    }

    private static JsonObject Read() => JsonNode.Parse(CatalogJson)!.AsObject();

    private static void Reverse(JsonObject source, string field)
        => source[field] = new JsonArray(source[field]!.AsArray().Reverse().Select(node => node!.DeepClone()).ToArray());

    private static ItemCatalog Parse(JsonObject json)
    {
        Assert.True(ItemCatalog.TryParse(json.ToJsonString(), out ItemCatalog catalog, out string error), error);
        return catalog;
    }
}
