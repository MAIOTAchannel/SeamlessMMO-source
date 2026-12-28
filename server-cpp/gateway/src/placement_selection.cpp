#include <seamless/gateway/placement_selection.hpp>
#include <seamless/gameshared/dotnet_text.hpp>

namespace seamless::gateway {
std::string_view trim_zone_name(std::string_view name) {
    return gameshared::trim(name);
}
bool use_connected_zone_id(std::string_view name, int requested, int legacy_id) {
    return trim_zone_name(name).empty() && requested >= 0 && requested != legacy_id;
}
std::optional<std::string> preferred_zone_name(std::string_view name, int requested, int legacy_id,
                                               std::string_view legacy_name) {
    name = trim_zone_name(name);
    if (!name.empty()) return std::string(name);
    if (requested == legacy_id) return std::string(legacy_name);
    return {};
}
std::optional<std::string> preferred_recovery_zone(std::string_view name, int retry) {
    if (!retry && !trim_zone_name(name).empty()) return std::string(name);
    return {};
}
bool recovery_deadline_passed(std::chrono::steady_clock::time_point start,
    std::chrono::steady_clock::time_point now, std::chrono::steady_clock::duration maximum) {
    return start.time_since_epoch().count() > 0 && now >= start && now - start >= maximum;
}
}
