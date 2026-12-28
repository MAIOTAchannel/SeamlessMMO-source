#pragma once
#include <cstdint>
#include <map>
#include <ostream>
#include <string_view>

namespace seamless::zone {
class ThrottledLog {
    struct Entry { float time; unsigned suppressed; };
    std::map<std::int64_t, Entry> info_, warnings_;
public:
    void emit(bool warning, std::int64_t key, float now, std::string_view message, std::ostream& output) {
        auto& entries = warning ? warnings_ : info_;
        auto [entry, first] = entries.try_emplace(key, Entry{now, 0});
        if (!first && now - entry->second.time < 1.f) {
            ++entry->second.suppressed;
            return;
        }
        output << message;
        if (entry->second.suppressed) output << " (suppressed " << entry->second.suppressed << ")";
        output << '\n';
        entry->second = {now, 0};
    }
};
}
