#pragma once
#include "send_queue_gateway.hpp"
#include "math.hpp"
#include <charconv>
#include <cmath>

namespace seamless::zone {
// Environment overrides for the visibility bandwidth limits. Values that do not parse are ignored.
// Call after ConnectorSettings has applied the scene.
template <class Read>
void apply_visibility_environment(const Read &env, InterestGrid &grid, GhostSystem &streams,
                                  GhostPresentation &ghosts, float max_distance) {
    auto number = [&]<class T>(const char *name, T fallback) {
        const std::string text = env(name);
        T value{};
        const auto [stop, error] = std::from_chars(text.data(), text.data() + text.size(), value);
        if (text.empty() || error != std::errc{} || stop != text.data() + text.size())
            return fallback;
        if constexpr (std::is_floating_point_v<T>)
            if (!std::isfinite(value))
                return fallback;
        return value;
    };
    auto divisor = [&](const char *name, int &value) {
        if (const int frames = number(name, value); frames >= 1)
            value = frames;
    };
    divisor("ZONE_INTEREST_NEAR_DIVISOR", grid.near_divisor);
    divisor("ZONE_INTEREST_MID_DIVISOR", grid.mid_divisor);
    divisor("ZONE_INTEREST_FAR_DIVISOR", grid.far_divisor);
    grid.max_npcs = number("ZONE_INTEREST_MAX_NPCS", grid.max_npcs);

    streams.interval = clamp(number("ZONE_GHOST_INTERVAL", streams.interval), .02f, 1.f);
    streams.heartbeat = clamp(number("ZONE_GHOST_HEARTBEAT", 1.f), 0.f, streams.timeout / 3.f);
    // Off unless configured: every entity leaving the band is a removal, and a removal makes the Gateway
    // resend all ghosts of the zone. A viewer standing on the border must see as far into this zone as
    // into its own, so a smaller margin is raised to that.
    const float reach = max_distance + max(0.f, grid.hysteresis);
    const float margin = number("ZONE_GHOST_BORDER_MARGIN", -1.f);
    if (margin < 0.f)
        streams.neighbour_areas.clear();
    else
        streams.border_margin = max(margin, reach);
    ghosts.single_gateway = number("ZONE_GHOST_SINGLE_GATEWAY", 0) == 1;
}
} // namespace seamless::zone
