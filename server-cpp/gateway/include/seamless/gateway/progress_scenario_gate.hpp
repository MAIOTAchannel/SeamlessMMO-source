#pragma once
#include <cstdint>

namespace seamless::gateway {
// DevelopmentScenarioCommandGate.cs:6-12
inline constexpr bool development_scenario_command_allowed(bool enabled, bool authenticated, bool current_zone,
                                                           std::int32_t command, std::int32_t entity_id) {
    return enabled && authenticated && current_zone && entity_id > 0 && (command == 1 || command == 2);
}
} // namespace seamless::gateway
