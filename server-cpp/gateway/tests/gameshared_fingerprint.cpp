#include <seamless/gameshared/catalogs.hpp>
#include <gtest/gtest.h>
#include <algorithm>

namespace {
using namespace seamless::gameshared;
constexpr std::string_view catalog_json = R"json({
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
        })json";

TEST(GatewayItemCatalogFingerprint, DefinitionAndIngredientOrdering) {
    auto result = parse_items(catalog_json);
    ASSERT_TRUE(result) << result.message;
    auto &c = result.value;
    auto before = c.fingerprint();
    ASSERT_TRUE(before);
    std::ranges::reverse(c.items);
    std::ranges::reverse(c.recipes);
    std::ranges::reverse(c.recipes[1].ingredients);
    EXPECT_EQ(before, c.fingerprint());
}

TEST(GatewayItemCatalogFingerprint, EachCanonicalFieldChangeAltersFingerprint) {
    auto result = parse_items(catalog_json);
    ASSERT_TRUE(result) << result.message;
    const auto before = result.value.fingerprint();
    ASSERT_TRUE(before);
    auto check = [&](std::string_view field, auto modify) {
        SCOPED_TRACE(std::string(field));
        auto changed = result.value;
        modify(changed);
        auto after = changed.fingerprint();
        ASSERT_TRUE(after);
        EXPECT_NE(*before, *after);
    };
    check("catalogVersion", [](auto &c) { c.catalog_version = 2; });
    check("startingGold", [](auto &c) { c.starting_gold = 101; });
    check("startingCount", [](auto &c) { c.starting_items[0].count = 4; });
    check("startingItemId", [](auto &c) { c.starting_items[0].item_id = "sword"; });
    check("ingredientItemId", [](auto &c) { c.recipes[0].ingredients[0].item_id = "sword"; });
    check("startingRemove", [](auto &c) { c.starting_items.pop_back(); });
    check("startingAdd", [](auto &c) { c.starting_items.push_back({"sword", 1}); });
    check("itemRemove", [](auto &c) { c.items.pop_back(); });
    check("itemAdd", [](auto &c) { auto item = c.items[0]; item.id = "extra"; c.items.push_back(item); });
    check("recipeRemove", [](auto &c) { c.recipes.pop_back(); });
    check("recipeAdd", [](auto &c) { auto recipe = c.recipes[0]; recipe.id = "extra"; c.recipes.push_back(recipe); });
    check("ingredientRemove", [](auto &c) { c.recipes[0].ingredients.pop_back(); });
    check("ingredientAdd", [](auto &c) { c.recipes[0].ingredients.push_back({"sword", 1}); });
    check("startingOrder", [](auto &c) { std::ranges::reverse(c.starting_items); });
    check("itemId", [](auto &c) { c.items[2].id = "axe"; });
    check("name", [](auto &c) { c.items[0].name = "Different name"; });
    check("category", [](auto &c) { c.items[0].category = ItemCategory::material; });
    check("equipSlot", [](auto &c) { c.items[2].equip_slot = EquipmentSlot::head; });
    check("definitionVersion", [](auto &c) { c.items[0].definition_version = 2; });
    check("tradable", [](auto &c) { c.items[0].tradable = false; });
    check("maxStack", [](auto &c) { c.items[0].max_stack = 11; });
    check("buyPrice", [](auto &c) { c.items[0].buy_price = 11; });
    check("sellPrice", [](auto &c) { c.items[0].sell_price = 3; });
    check("recipeId", [](auto &c) { c.recipes[0].id = "renamed"; });
    check("recipeName", [](auto &c) { c.recipes[0].name = "Changed recipe"; });
    check("resultItemId", [](auto &c) { c.recipes[0].result_item_id = "wood"; });
    check("resultCount", [](auto &c) { c.recipes[0].result_count = 2; });
    check("ingredientCount", [](auto &c) { c.recipes[0].ingredients[0].count = 3; });
}
}
