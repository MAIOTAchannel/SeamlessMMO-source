#include <seamless/gateway/social_guild_refresh.hpp>
#include <gtest/gtest.h>
using seamless::gateway::GuildRefreshDeferral;

TEST(GuildRefreshDeferralTest, HoldsSameGuildDuringSaveWithoutBlockingAnotherGuild) {
    GuildRefreshDeferral deferral;
    std::int64_t revision{};
    EXPECT_FALSE(deferral.try_start("guild-a", 5, true, revision));
    ASSERT_TRUE(deferral.try_start("guild-b", 3, false, revision));
    EXPECT_EQ(3, revision);
    ASSERT_TRUE(deferral.try_start("guild-a", 6, false, revision));
    EXPECT_EQ(6, revision);
    EXPECT_FALSE(deferral.try_start("guild-a", 8, false, revision));
    ASSERT_TRUE(deferral.finish("guild-a", 6, revision));
    EXPECT_EQ(8, revision);
    EXPECT_FALSE(deferral.finish("guild-a", 8, revision));
}

TEST(GuildRefreshDeferralTest, RefreshThatRacesWithSaveReturnsToPending) {
    GuildRefreshDeferral deferral;
    std::int64_t revision{};
    ASSERT_TRUE(deferral.try_start("guild-a", 7, false, revision));
    deferral.defer_active("guild-a", 7);
    EXPECT_FALSE(deferral.try_start("guild-a", 8, true, revision));
    ASSERT_TRUE(deferral.try_start_pending("guild-a", revision));
    EXPECT_EQ(8, revision);
    EXPECT_FALSE(deferral.finish("guild-a", 8, revision));
}
