#pragma once
#include "progress_http_gate.hpp"
#include <atomic>
#include <future>
#include <deque>
#include <seamless/common/http.hpp>
#include <stop_token>
namespace seamless::gateway {
class Ports;
class NormalProgressHttp {
    using Clock = std::chrono::steady_clock;
    using Completion = std::function<void(NormalHttpResult)>;
    struct Pending {
        common::HttpCall call;
        Clock::time_point expires;
        Completion complete;
        std::string path;
        Clock::time_point started;
    };
    using Transport = std::function<void(common::HttpCall, std::function<void(common::HttpResult)>)>;
    std::string origin_, secret_;
    std::chrono::milliseconds queue_timeout_, timeout_;
    const unsigned concurrency_, capacity_;
    // Shared with in-flight completions. A completion starts the next waiter from the HTTP
    // worker thread, as SemaphoreSlim.WaitAsync does in NormalProgressClient.cs:389, so the
    // queue keeps moving while the gateway loop is busy.
    struct Lifetime {
        std::atomic_uint active{};
        std::mutex mutex;
        std::condition_variable done;
        std::stop_source stop;
        std::atomic_bool accepting{true};
        std::function<void(std::string_view,double)> record_route;
        std::future<void> pool_stopped;
        std::mutex pool_mutex;
        std::shared_ptr<common::HttpClientPool> pool;
        Transport transport;
        unsigned concurrency{};
        std::chrono::milliseconds queue_timeout{};
        std::mutex queue_mutex;
        std::deque<Pending> pending;
        bool advancing{};
    };
    std::shared_ptr<Lifetime> life_{std::make_shared<Lifetime>()};
    static void send(const std::shared_ptr<Lifetime> &life, Pending request);
    static void advance(const std::shared_ptr<Lifetime> &life);

  public:
    NormalProgressHttp(std::string origin, std::string secret, std::chrono::milliseconds queue_timeout,
                       std::chrono::milliseconds request_timeout, unsigned concurrency = 16,
                       unsigned waiting = 32, Transport transport = {});
    void post(std::string_view path, std::string payload, std::stop_token cancellation, Clock::time_point now,
              Completion complete, std::optional<std::string> zone = {},
              std::optional<std::string> destination = {});
    void pump(Clock::time_point now);
    void cancel_waiters();
    void register_executor(Ports &, std::string name = "normal-progress-http");
};
} // namespace seamless::gateway
