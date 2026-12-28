#pragma once
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <string>
#include <unordered_map>

namespace seamless::gateway {
// Rate-limits diagnostic lines for lifecycle recovery offers that do not start a new entry.
// A key is logged at most once per interval. The table is bounded and only affects logging.
class OfferDropLimiter {
public:
    static constexpr auto interval = std::chrono::seconds(30);
    static constexpr std::size_t max_keys = 1024;

    bool allow(std::string key, std::chrono::steady_clock::time_point now) {
        if (auto it = last_.find(key); it != last_.end()) {
            if (now - it->second < interval) {
                ++suppressed_;
                return false;
            }
            it->second = now;
            return true;
        }
        if (last_.size() >= max_keys) last_.clear();
        last_.emplace(std::move(key), now);
        return true;
    }
    // Lines suppressed since the previous logged line, for any key.
    std::uint64_t take_suppressed() {
        const auto n = suppressed_;
        suppressed_ = 0;
        return n;
    }

private:
    std::unordered_map<std::string, std::chrono::steady_clock::time_point> last_;
    std::uint64_t suppressed_{};
};
}
