#pragma once
#include <chrono>
#include <condition_variable>
#include <deque>
#include <functional>
#include <map>
#include <mutex>
#include <optional>
#include <string>
#include <thread>

namespace seamless::progress {
class UserCommandDispatcher {
public:
    using Clock = std::chrono::steady_clock;
    using Now = std::function<Clock::time_point()>;
    struct Limits { unsigned users=32768, pending=1024, running=128, per_user=8; };
    UserCommandDispatcher(Limits limits, Clock::duration timeout, Now now=Clock::now);
    // False means Busy. Exceptions from the action are propagated after releasing capacity.
    bool run(const std::string& user, const std::function<void()>& action);
    bool accept_mutation(const std::string& user, std::string_view operation);
private:
    struct Gate {
        unsigned leases{};
        bool queued{};
        std::thread::id owner;
        Clock::time_point idle{};
        std::optional<Clock::time_point> last_token, last_create;
        double tokens=4;
    };
    void scavenge(Clock::time_point now);
    std::mutex mutex_;
    std::condition_variable_any changed_;
    Limits limits_;
    Clock::duration timeout_;
    Now now_;
    unsigned pending_{}, running_{};
    std::map<std::string,Gate> gates_;
    std::deque<std::string> idle_;
};
}
