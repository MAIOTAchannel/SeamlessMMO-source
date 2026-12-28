#pragma once
#include <seamless/common/crypto.hpp>
#include <seamless/common/http.hpp>
#include <seamless/common/metrics.hpp>
#include <seamless/zonemanager/redis.hpp>

namespace seamless::zonemanager {
class Service {
public:
    Service(Registry& registry, Redis* redis = nullptr, bool require_runtime = false,
            common::RandomSource random = common::secure_random, Clock clock = utc_ms);
    void routes(common::HttpServer& server);
    void sweep();
    void refresh_metrics();

private:
    Registry& registry_;
    Redis* redis_;
    bool require_runtime_;
    common::RandomSource random_;
    Clock clock_;
    std::atomic<std::shared_ptr<const std::vector<Zone>>> observed_zones_;
    common::Metrics metrics_;
    common::Metrics::Metric zone_names_, servers_, players_, registered_, heartbeats_, expired_, query_duration_, query_wait_;
    std::optional<common::Metrics::Metric> redis_operations_, redis_connected_;
    std::string new_id() const;
};
}
