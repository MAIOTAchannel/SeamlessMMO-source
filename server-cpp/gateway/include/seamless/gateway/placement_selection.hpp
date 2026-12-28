#pragma once
#include <chrono>
#include <optional>
#include <string>
#include <string_view>

namespace seamless::gateway {
std::string_view trim_zone_name(std::string_view name);
bool use_connected_zone_id(std::string_view name, int requested, int legacy_id);
std::optional<std::string> preferred_zone_name(std::string_view name, int requested, int legacy_id,
                                               std::string_view legacy_name);
std::optional<std::string> preferred_recovery_zone(std::string_view name, int retry);
bool recovery_deadline_passed(std::chrono::steady_clock::time_point start,
    std::chrono::steady_clock::time_point now, std::chrono::steady_clock::duration maximum);
}
