#include <gtest/gtest.h>
#include <seamless/gameshared/catalogs.hpp>
#include <seamless/gateway/progress_probe.hpp>

namespace seamless::gateway {
TEST(DevelopmentProgressProbe, ProjectsEveryClientSlotAndCatalogQuestInCanonicalOrder) {
    gameshared::QuestCatalog catalog;
    for (auto id : {"q_b","q_a"}) {
        gameshared::QuestDefinition quest;
        quest.id=id;
        gameshared::QuestObjective objective;
        objective.required_count=quest.id=="q_b"?3:2;
        quest.objectives.push_back(objective);
        catalog.quests.push_back(quest);
    }
    PlayerSnapshot snapshot{boost::json::parse(R"({"Inventory":[{"Slot":23,"ItemId":"tail","Quantity":4},{"Slot":0,"ItemId":"potion","Quantity":2}],"Quests":[{"QuestId":"q_b","Status":1,"ObjectiveCounts":[3]}]})").as_object()};
    auto probe=development_progress_probe(&snapshot,catalog);
    ASSERT_TRUE(probe);
    std::string inventory="0:potion:2";
    for(int i=1;i<=22;++i) inventory+="|"+std::to_string(i)+"::0";
    EXPECT_EQ(probe->inventory_digest,inventory+"|23:tail:4");
    EXPECT_EQ(probe->quest_digest,"q_a:0:0:2|q_b:1:3:3");
    EXPECT_TRUE(probe->has_non_empty_inventory);
    EXPECT_TRUE(probe->has_quest_progress);
    EXPECT_FALSE(development_progress_probe(nullptr,catalog));
    snapshot.fields["Inventory"]=boost::json::array{nullptr};
    EXPECT_FALSE(development_progress_probe(&snapshot,catalog));
}
}
