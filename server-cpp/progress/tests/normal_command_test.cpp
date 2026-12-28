#include <seamless/progress/normal_command.hpp>
#include <gtest/gtest.h>
#include <functional>
#include "../src/normal_domain.hpp"

namespace seamless::progress {
namespace {
Catalogs aggregate_catalogs() {
    Catalogs catalogs;
    catalogs.quests=boost::json::parse(R"({"maxActiveQuests":2,"quests":[{"id":"q_kill","rewardExperience":25,"objectives":[{"kind":"kill","targetId":"slime","requiredCount":1}]},{"id":"q_visit","rewardExperience":1,"objectives":[{"kind":"visitZone","targetId":"forest","requiredCount":1}]}]})").as_object();
    catalogs.item_catalog.items.push_back(gameshared::ItemDefinition{});
    catalogs.item_catalog.items.back().id="slime_gem";
    catalogs.skills=boost::json::parse(R"({"skills":[{"id":"root","requiredLevel":1,"pointCost":0},{"id":"advanced","requiredLevel":2,"pointCost":1,"parentSkillId":"root"}]})").as_object();
    return catalogs;
}
}
TEST(ProgressNormalDomain, QuestRewardClassAndSkillLoadout) {
    const auto catalogs=aggregate_catalogs();
    PlayerProgress state;
    state.level=1;
    state.learned.insert("root");
    normal_domain::Assets assets({{"Gold",0},{"Inventory",boost::json::array{}},{"Equipment",boost::json::array{}}});
    NormalProgressCommand cmd{};
    auto run=[&](const char* op) {
        cmd.operation=op;
        return normal_domain::apply(cmd,assets,state,catalogs).outcome;
    };
    cmd.character_class=1;
    ASSERT_EQ(run("SetCharacterClass"),"Ok");
    cmd.quest_id="q_kill";
    ASSERT_EQ(run("AcceptQuest"),"Ok");
    ASSERT_EQ(run("AbandonQuest"),"Ok");
    ASSERT_EQ(run("AcceptQuest"),"Ok");
    ASSERT_EQ(normal_domain::enemy_killed(state,catalogs,"slime",100,nullptr).outcome,"Ok");
    ASSERT_EQ(run("ClaimQuestReward"),"Ok");
    cmd.skill_id="advanced";
    ASSERT_EQ(run("UnlockSkill"),"Ok");
    cmd.loadout_slot=2;
    ASSERT_EQ(run("AssignSkillLoadout"),"Ok");
    cmd.loadout_slot=4;
    ASSERT_EQ(run("AssignSkillLoadout"),"Ok");
    EXPECT_EQ(state.level,2);
    EXPECT_EQ(state.experience,25);
    EXPECT_EQ(state.claimed_experience,25);
    EXPECT_EQ(state.quests.at("q_kill").status,3);
    EXPECT_FALSE(state.loadout[2]);
    EXPECT_EQ(state.loadout[4],"advanced");
    EXPECT_TRUE(normal_valid_progress(state,catalogs));
}
TEST(ProgressNormalDomain, KillLimitsAndInvalidDropPreserveState) {
    const auto catalogs=aggregate_catalogs();
    PlayerProgress state;
    state.level=1;
    state.experience=1;
    state.learned.insert("root");
    state.kills["slime"]=1000000000;
    EXPECT_EQ(normal_domain::enemy_killed(state,catalogs,"slime",1,nullptr).outcome,"LimitReached");
    EXPECT_EQ(state.kills.at("slime"),1000000000);
    EXPECT_EQ(state.experience,1);
    state.kills.clear();
    EXPECT_EQ(normal_domain::enemy_killed(state,catalogs,"slime",INT64_MAX,nullptr).outcome,"LimitReached");
    gameshared::ItemDefinition unknown;
    unknown.id="missing";
    EXPECT_EQ(normal_domain::enemy_killed(state,catalogs,"slime",100,&unknown).outcome,"InvalidState");
    EXPECT_EQ(state.experience,1);
    EXPECT_EQ(state.level,1);
    EXPECT_EQ(state.skill_points,0);
    EXPECT_TRUE(state.kills.empty());
    EXPECT_TRUE(state.discoveries.empty());
    normal_domain::Assets assets({{"Gold",0},{"Inventory",boost::json::array{}},{"Equipment",boost::json::array{}}});
    NormalProgressCommand command{};
    command.operation="UnlockSkill";
    command.skill_id="missing";
    EXPECT_EQ(normal_domain::apply(command,assets,state,catalogs).outcome,"UnknownSkill");
    EXPECT_EQ(state.learned,(std::set<std::string>{"root"}));
    EXPECT_EQ(state.experience,1);
}
TEST(ProgressNormalDomain, VisitKillQuestAndCompendium) {
    const auto catalogs=aggregate_catalogs();
    PlayerProgress state;
    state.level=1;
    state.quests["q_visit"]={1,{0}};
    EXPECT_FALSE(normal_quest_event(state,catalogs,"visitZone","other-zone"));
    EXPECT_TRUE(normal_quest_event(state,catalogs,"visitZone","forest"));
    EXPECT_EQ(state.quests.at("q_visit").status,2);
    state.quests["q_kill"]={1,{0}};
    auto item=catalogs.item_catalog.find("slime_gem");
    ASSERT_NE(item,nullptr);
    auto result=normal_domain::enemy_killed(state,catalogs,"slime",50,item);
    EXPECT_EQ(result.outcome,"Ok");
    EXPECT_EQ(result.domains,(std::set<std::string>{"Compendium","Quest","Status"}));
    EXPECT_EQ(state.kills.at("slime"),1);
    EXPECT_TRUE(state.discoveries.contains({"slime_gem",1}));
}
TEST(ProgressNormalDomain, RejectsMalformedCanonicalState) {
    const auto catalogs=aggregate_catalogs();
    PlayerProgress original;
    original.level=1;
    original.learned.insert("root");
    ASSERT_TRUE(normal_valid_progress(original,catalogs));
    const std::function<void(PlayerProgress&)> corrupt[] {
        [](auto& p){p.quests["q_kill"]={99,{0}};},[](auto& p){p.quests["q_kill"]={1,{2}};},
        [](auto& p){p.quests["q_kill"]={1,{}};},[](auto& p){p.learned.insert("missing");},
        [](auto& p){p.learned.clear();},[](auto& p){p.loadout[0]=p.loadout[1]="root";},
        [](auto& p){p.discoveries.emplace("missing",1);},
        [](auto& p){p.kills.emplace("\u3000\u00a0",1);}
    };
    for(const auto& change:corrupt){auto state=original;change(state);EXPECT_FALSE(normal_valid_progress(state,catalogs));}
}
TEST(ProgressNormalCommand, StarterTownActivePlacementMustOwnNode) {
    EXPECT_TRUE(normal_gather_owner("startertown-forest-tree-01",7,7,"StarterTown"));
    EXPECT_FALSE(normal_gather_owner("startertown-forest-tree-01",7,8,"StarterTown"));
    EXPECT_FALSE(normal_gather_owner("startertown-forest-tree-01",7,7,"StarterTownWest"));
    EXPECT_FALSE(normal_gather_owner("startertown-forest-tree-01",7,7,"Zone_Default"));
    EXPECT_FALSE(normal_gather_owner("forest-tree",7,7,"StarterTown"));
    EXPECT_TRUE(normal_gather_owner("forest-tree",7,7,"Zone_Default"));
}
TEST(ProgressNormalCommand, MatchesFrozenCSharpVector) {
    NormalProgressCommand command{
        "Gather", 0x0102030405060708LL, 0x1122334455667788LL, 0, -1, -2,
        "猫", "", -2, std::string("a\0b", 3), "é", -3, -4, "木"
    };
    EXPECT_EQ(normal_command_hash(command),
              "DFB41D14CA937199284252E77FF35954D44C57C1FA91EF80F62B6DD5423BADF7");
}
TEST(ProgressNormalCommand, IncludesEveryCommandField) {
    const NormalProgressCommand original{"Gather",0x0102030405060708LL,0x1122334455667788LL,0,-1,-2,
        "猫","",-2,std::string("a\0b",3),"é",-3,-4,"木"};
    const auto baseline=normal_command_hash(original);
    ASSERT_TRUE(baseline);
    const std::function<void(NormalProgressCommand&)> changes[]{
        [](auto& c){c.operation="Gather2";},[](auto& c){++c.command_epoch;},[](auto& c){++c.sequence;},
        [](auto& c){++c.expected_progress_revision;},[](auto& c){++c.slot_index;},[](auto& c){++c.count;},
        [](auto& c){c.item_id="犬";},[](auto& c){c.recipe_id="recipe";},[](auto& c){++c.equipment_slot;},
        [](auto& c){c.quest_id="quest";},[](auto& c){c.skill_id="skill";},[](auto& c){++c.loadout_slot;},
        [](auto& c){++c.character_class;},[](auto& c){c.gather_node_id="node";}};
    for(const auto& change:changes) {
        auto command=original;
        change(command);
        auto hash=normal_command_hash(command);
        ASSERT_TRUE(hash);
        EXPECT_NE(hash,baseline);
    }
}
}
