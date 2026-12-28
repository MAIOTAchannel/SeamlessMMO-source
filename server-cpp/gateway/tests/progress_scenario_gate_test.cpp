#include <gtest/gtest.h>
#include <seamless/gateway/progress_scenario_gate.hpp>

namespace seamless::gateway {
TEST(ProgressScenarioGate, TwoAuthenticatedUsers) {
    EXPECT_TRUE(development_scenario_command_allowed(true, true, true, 1, 10));
    EXPECT_FALSE(development_scenario_command_allowed(true, true, true, 1, 0));
}
TEST(ProgressScenarioGate, RequiresEveryAuthorityBoundary) {
    EXPECT_FALSE(development_scenario_command_allowed(false, true, true, 2, 10));
    EXPECT_FALSE(development_scenario_command_allowed(true, false, true, 2, 10));
    EXPECT_FALSE(development_scenario_command_allowed(true, true, false, 2, 10));
}
} // namespace seamless::gateway
