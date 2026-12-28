#include <seamless/progress/runtime_settings.hpp>
#include <seamless/progress/dispatcher.hpp>
#include <gtest/gtest.h>

namespace seamless::progress {
TEST(ProgressRuntimeSettings, AcceptsDeclaredCombinations) {
    const auto canonical = parse_runtime_settings("Canonical", std::nullopt);
    ASSERT_TRUE(canonical);
    EXPECT_EQ(canonical->mode, RuntimeMode::canonical);
    EXPECT_FALSE(canonical->isolated_reward_proof);
    for (std::optional<std::string_view> flag : std::initializer_list<std::optional<std::string_view>>{std::nullopt, "false", "true"}) {
        const auto isolated = parse_runtime_settings("IsolatedProof", flag);
        ASSERT_TRUE(isolated);
        EXPECT_EQ(isolated->mode, RuntimeMode::isolated_proof);
        EXPECT_EQ(isolated->isolated_reward_proof, flag == "true");
    }
}
TEST(ProgressRuntimeSettings, RejectsNonExactModesAndFlags) {
    EXPECT_FALSE(parse_runtime_settings(std::nullopt, std::nullopt));
    for (auto mode : {"", "Proof", "0", "1", " Canonical", "Canonical ", " IsolatedProof", "IsolatedProof ", "canonical", "isolatedproof"})
        EXPECT_FALSE(parse_runtime_settings(mode, std::nullopt)) << mode;
    for (auto flag : {"false", "true"})
        EXPECT_FALSE(parse_runtime_settings("Canonical", flag)) << flag;
    for (auto flag : {"", "True", "FALSE", " false", "true ", "1"})
        EXPECT_FALSE(parse_runtime_settings("IsolatedProof", flag)) << flag;
}
TEST(ProgressRuntimeSettings, ParsesAndBoundsPoolAndConcurrencyLimits) {
    EXPECT_EQ(parse_bounded_positive_int(std::nullopt, 100, 500), 100u);
    EXPECT_EQ(parse_bounded_positive_int("1", 100, 500), 1u);
    EXPECT_EQ(parse_bounded_positive_int("64", 100, 500), 64u);
    EXPECT_EQ(parse_bounded_positive_int("500", 100, 500), 500u);

    EXPECT_EQ(parse_bounded_positive_int(std::nullopt, 128, 512), 128u);
    EXPECT_EQ(parse_bounded_positive_int("1", 128, 512), 1u);
    EXPECT_EQ(parse_bounded_positive_int("512", 128, 512), 512u);
    EXPECT_GE(UserCommandDispatcher::Limits{}.pending, 512u);

    for (auto invalid : {"", "0", "-1", "501", " 64", "64 ", "64a", "+64", "abc"})
        EXPECT_FALSE(parse_bounded_positive_int(invalid, 100, 500)) << invalid;
    EXPECT_FALSE(parse_bounded_positive_int("513", 128, 512));
}
}
