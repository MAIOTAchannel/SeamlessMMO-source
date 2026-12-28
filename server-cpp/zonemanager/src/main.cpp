#include <seamless/common/config.hpp>
#include <seamless/common/log.hpp>
#include <seamless/common/shutdown.hpp>
#include <seamless/zonemanager/lease.hpp>
#include <seamless/zonemanager/service.hpp>
#include <algorithm>
#include <cctype>
#include <condition_variable>
#include <iostream>
#include <thread>

namespace seamless::zonemanager {
namespace {
void validate_runtime_control() {
    const auto pipe = common::env_raw("SEAMLESS_RUNTIME_CONTROL_PIPE");
    const auto token = common::env_raw("SEAMLESS_RUNTIME_CONTROL_TOKEN");
    const auto id = common::env_raw("SEAMLESS_RUNTIME_CONTROL_ID");
    if (!pipe && !token && !id) return;
    const auto safe = [](const std::optional<std::string>& name) {
        return name && !name->empty() && name->size() <= 128 && std::ranges::all_of(*name, [](unsigned char c) {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
        });
    };
    if (!safe(pipe) || !safe(id) || !token || token->size() < 32 || token->size() > 256)
        throw common::ConfigurationError("PrivateRuntimeControlConfigurationInvalid");
    throw common::ConfigurationError("PrivateRuntimeControlRequiresWindows");
}
}
int run() {
    constexpr unsigned request_workers = 4;
    validate_runtime_control();
    auto store = common::env_raw("ZONE_REGISTRY_STORE").value_or("");
    std::ranges::transform(store, store.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
    std::unique_ptr<Registry> registry;
    std::unique_ptr<Redis> redis;
    std::optional<LeaseCredentials> credentials;
    if (store == "redis") {
        const auto connection = common::env_raw("ZONE_REGISTRY_REDIS_CONNECTION");
        if (!connection) throw common::ConfigurationError("ZONE_REGISTRY_REDIS_CONNECTION is required for Redis registry.");
        credentials = LeaseCredentials::from_environment();
        redis = std::make_unique<Redis>(*connection, common::env_raw("ZONE_REGISTRY_PREFIX").value_or("seamlessmmo"),
                                       request_workers + 1);
        redis->verify_startup();
        registry = make_redis_registry(*redis);
    } else {
        registry = make_memory_registry();
    }

    const int port = common::env_integer("ZONEMANAGER_GRPC_PORT").value_or(7060);
    if (port < 0 || port > 65535) throw common::ConfigurationError("ZONEMANAGER_GRPC_PORT is out of range.");
    common::ShutdownSignal shutdown;
    common::HttpServerOptions options;
    options.address = "::";
    options.port = static_cast<unsigned short>(port);
    options.handler_workers = request_workers;
    Service service(*registry, redis.get(), common::env_boolean("ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID"));
    common::HttpServer server(options);
    service.routes(server);
    if (credentials) register_lease_routes(server, *redis, std::move(*credentials));
    std::mutex mutex;
    std::condition_variable_any timer;
    std::jthread sweep([&](std::stop_token stop) {
        std::unique_lock lock(mutex);
        const auto refresh_metrics = [&] {
            try {
                service.refresh_metrics();
            } catch (const std::exception&) {
                common::plain_log("WARN", "Metrics snapshot failed: Redis operation failed");
            }
        };
        refresh_metrics();
        while (!stop.stop_requested()) {
            timer.wait_for(lock, stop, std::chrono::milliseconds(online_ttl / 3), [] { return false; });
            if (stop.stop_requested()) break;
            try {
                service.sweep();
            } catch (const std::exception&) {
                common::plain_log("WARN", "Expiry sweep failed: Redis operation failed");
                continue;
            }
            refresh_metrics();
        }
    });
    const auto bound_port = server.start();
    std::cout << "Now listening on: http://[::]:" << bound_port << std::endl;
    shutdown.wait();
    sweep.request_stop();
    server.stop();
    server.wait_for_handlers();
    sweep.join();
    return 0;
}
}
int main() {
    try {
        return seamless::zonemanager::run();
    } catch (const seamless::common::ConfigurationError& error) {
        return seamless::common::configuration_failure(error);
    } catch (const seamless::zonemanager::RedisStartupError& error) {
        std::cerr << error.what() << '\n';
        return 134;
    } catch (const std::exception&) {
        seamless::common::plain_log("ERROR", "ZoneManagerServer startup failed.");
        return 1;
    }
}
