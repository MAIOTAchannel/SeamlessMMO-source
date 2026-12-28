#include <seamless/gateway/placement_selection.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
TEST(PlacementSelection, ExplicitNameTakesPriorityOverId) {
    EXPECT_FALSE(use_connected_zone_id("HauntedVillage", 2, 1));
    EXPECT_EQ(preferred_zone_name(" HauntedVillage ", 1, 1, "Zone_Default"), "HauntedVillage");
}
TEST(PlacementSelection, EmptyNameUsesLegacyDefaultOrConnectedId) {
    EXPECT_TRUE(use_connected_zone_id("", 23, 1));
    EXPECT_TRUE(use_connected_zone_id("", 2, 1));
    EXPECT_FALSE(use_connected_zone_id("   ", -1, 1));
    EXPECT_FALSE(preferred_zone_name("", 23, 1, "StarterTown"));
    EXPECT_FALSE(preferred_zone_name(std::string_view{}, 2, 1, "Zone_Default"));
    EXPECT_EQ(preferred_zone_name("", 1, 1, "StarterTown"), "StarterTown");
    EXPECT_EQ(preferred_zone_name("", 1, 1, "Zone_Default"), "Zone_Default");
    EXPECT_EQ(preferred_zone_name("StarterTownEast", 1, 1, "StarterTown"), "StarterTownEast");
}
TEST(PlacementRecovery, PreviousZoneOnlyOnFirstAttempt) {
    EXPECT_EQ(preferred_recovery_zone("Zone_Load3", 0), "Zone_Load3");
    EXPECT_FALSE(preferred_recovery_zone("Zone_Load3", 1));
    EXPECT_FALSE(preferred_recovery_zone("   ", 0));
}
TEST(PlacementRecovery, DeadlineUsesMonotonicElapsedTime) {
    using namespace std::chrono_literals;
    auto start = std::chrono::steady_clock::now();
    EXPECT_FALSE(recovery_deadline_passed({}, start, 20s));
    const auto positive_start = start + 1s;
    EXPECT_FALSE(recovery_deadline_passed(positive_start, positive_start - 1ms, 20s));
    EXPECT_FALSE(recovery_deadline_passed(start, start + 19900ms, 20s));
    EXPECT_TRUE(recovery_deadline_passed(start, start + 20s, 20s));
}
}
