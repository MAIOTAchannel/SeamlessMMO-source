#include <seamless/gateway/gameshared_skills.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;

constexpr std::string_view fixture = R"json({
      "skills": [
        { "id": "strike", "name": "強撃", "description": "一撃", "requiredLevel": 1, "cooldownSeconds": 5, "effectKind": "PowerStrike", "powerMultiplier": 1.75, "range": 3.0, "halfAngleDeg": 65.0 },
        { "id": "guard",  "name": "防御", "description": "守り", "requiredLevel": 2, "cooldownSeconds": 10, "effectKind": "Guard", "durationSeconds": 5.0, "valuePercent": 0.50 },
        { "id": "ult",    "name": "奥義", "description": "大技", "requiredLevel": 5, "cooldownSeconds": 30, "effectKind": "Cleave", "powerMultiplier": 2.0, "range": 4.0, "halfAngleDeg": 120.0 }
      ]
    })json";

TEST(GatewaySkillService, CooldownAndRequiredLevel) {
    auto catalog = gameshared::parse_skills(fixture);
    ASSERT_TRUE(catalog) << catalog.message;
    SkillService skills(catalog.value);
    std::chrono::sys_seconds now{};
    EXPECT_EQ(skills.use("user-1", "unknown", 2, now), SkillUse::unknown);
    EXPECT_EQ(skills.use("user-1", "guard", 1, now), SkillUse::locked);
    EXPECT_EQ(skills.use("user-1", "strike", 1, now), SkillUse::changed);
    EXPECT_EQ(skills.use("user-1", "guard", 2, now), SkillUse::changed);
    EXPECT_EQ(skills.use("user-2", "strike", 1, now), SkillUse::changed);
    EXPECT_EQ(skills.use("user-1", "strike", 1, now + 4900ms), SkillUse::cooldown);
    EXPECT_EQ(skills.remaining("user-1", *catalog.value.find("strike"), now + 2s), 3.0);
    EXPECT_EQ(skills.use("user-1", "strike", 1, now + 5s), SkillUse::changed);
}

TEST(GatewaySkillService, LoadoutStartsEmptyForEveryUser) {
    auto catalog = gameshared::parse_skills(fixture);
    ASSERT_TRUE(catalog) << catalog.message;
    SkillService skills(catalog.value);
    const std::array<std::string, 6> empty{};
    EXPECT_EQ(skills.loadout("user-1"), empty);
    EXPECT_EQ(skills.loadout("user-2"), empty);
}
}
}

