#pragma once
#include "send_queue_gateway.hpp"
#include "zone_router.hpp"
#include <boost/json.hpp>

namespace seamless::zone {
// References a GatewayConnector.fields object for the lifetime of the loaded pack.
class ConnectorSettings {
    const boost::json::object& fields_;
public:
    explicit ConnectorSettings(const boost::json::object& fields) : fields_(fields) {}
    template<class T> T read(std::string_view name, T fallback) const {
        const auto* value = fields_.if_contains(name);
        return value ? value->to_number<T>() : fallback;
    }
    bool configured(std::string_view name) const {
        const auto* value = fields_.if_contains(name);
        return value && value->as_bool();
    }
    bool has_limits() const {
        for (auto name : {"zoneOutboxMaximumActivePlacements", "zoneOutboxMaximumPendingEvents",
                "zoneOutboxMaximumPendingPayloadBytes", "zoneOutboxMaximumOldestAgeSeconds",
                "zoneOutboxMaximumJournalBytes"})
            if (read<std::int64_t>(name, 0) > 0) return true;
        return false;
    }
    std::int64_t limit(std::string_view name, std::int64_t environment) const {
        const auto scene = read<std::int64_t>(name, 0);
        return scene > 0 ? scene : (environment > 0 ? environment : scene);
    }
    void apply(InterestGrid& grid) const {
        grid.hysteresis = read("visibilityHysteresis", grid.hysteresis);
        grid.max_ghosts = read("maximumVisibleGhosts", grid.max_ghosts);
        grid.refresh_interval = read("interestRefreshIntervalSec", grid.refresh_interval);
        grid.near_distance = read("nearTierMaxDistance", grid.near_distance);
        grid.mid_distance = read("midTierMaxDistance", grid.mid_distance);
        // Every scene serializes the C# defaults 1/3/10. They do not mean that the scene was tuned, so
        // they leave the grid's own defaults in place.
        auto divisor = [&](std::string_view name, int serialized, int& value) {
            if (const auto scene = read(name, serialized); scene != serialized) value = scene;
        };
        divisor("nearTierDivisor", 1, grid.near_divisor);
        divisor("midTierDivisor", 3, grid.mid_divisor);
        divisor("farTierDivisor", 10, grid.far_divisor);
    }
    void apply(GatewayInterest& interest) const {
        interest.max_distance = read("maximumPlayerVisibilityDistance", interest.max_distance);
        interest.max_players = read("maximumVisibleOtherPlayers", interest.max_players);
    }
    void apply(DrainWaves& waves) const {
        waves.initial_interval = read("drainWaveIntervalSec", waves.initial_interval);
        waves.maximum_interval = read("drainWaveMaxIntervalSec", waves.maximum_interval);
    }
};
}
