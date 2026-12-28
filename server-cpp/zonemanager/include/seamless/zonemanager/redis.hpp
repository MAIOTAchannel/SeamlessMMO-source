#pragma once
#include <seamless/zonemanager/registry.hpp>
#include <boost/json/value.hpp>
#include <atomic>
#include <chrono>
#include <initializer_list>

struct redisContext;
namespace seamless::zonemanager {
class RedisError : public std::runtime_error {
public:
    RedisError() : std::runtime_error("Redis operation failed") {}
};

class RedisStartupError : public std::runtime_error {
public:
    using std::runtime_error::runtime_error;
};

class Redis {
public:
    Redis(std::string connection, std::string prefix, unsigned connections = 8);
    ~Redis();
    Redis(const Redis&) = delete;
    // Validate the dependency before any request or timer can use this client.
    void verify_startup();
    boost::json::value eval(std::string_view script, std::initializer_list<std::string_view> keys,
                            std::initializer_list<std::string> args = {});
    Number operations() const { return operations_.load(); }
    bool connected() const { return connected_.load() != 0; }
private:
    struct Slot;
    void connect(Slot& slot, std::chrono::steady_clock::time_point deadline);
    void disconnect(Slot& slot);
    boost::json::value command(Slot& slot, const std::vector<std::string>& arguments);
    std::string host_, user_, password_, root_;
    int port_ = 6379, database_ = 0, sync_timeout_ms_ = 5000, connect_timeout_ms_ = 5000, connect_retries_ = 3;
    bool abort_connect_ = true;
    std::vector<std::unique_ptr<Slot>> slots_;
    std::atomic<Number> operations_{};
    std::atomic<unsigned> connected_{};
};

std::optional<Number> decimal(std::string_view text);
std::unique_ptr<Registry> make_redis_registry(Redis& redis, Number generation_limit = maximum_generation,
    Number retention = expired_retention);
}
