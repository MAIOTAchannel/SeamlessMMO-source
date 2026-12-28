#pragma once
#include <seamless/common/http.hpp>
#include <seamless/progress/catalogs.hpp>
#include <seamless/progress/dispatcher.hpp>
#include <seamless/progress/progress_metrics.hpp>

namespace seamless::progress {
struct Services {
    Pool& pool;
    const Catalogs& catalogs;
    std::string fingerprint;
    UserCommandDispatcher& dispatcher;
    ProgressMetrics& metrics;
    bool proof;
    std::string generation;
    bool isolated_reward_proof;
    const std::string& service_secret;
};
void register_normal_api(common::HttpServer& server, Services& services);
void register_trade_api(common::HttpServer& server, Services& services);
void register_lifecycle_recovery_api(common::HttpServer& server, Services& services);
void register_placements_api(common::HttpServer& server, Services& services);
void register_guild_friends_api(common::HttpServer& server, Services& services);
void register_pending_post(common::HttpServer& server, std::string path);
}



