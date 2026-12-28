#pragma once
#include <algorithm>
#include <cstdint>
#include <map>
#include <set>
#include <string>

namespace seamless::gateway {
class GuildRefreshDeferral {
    std::map<std::string, std::int64_t> pending_;
    std::set<std::string> active_;
    std::int64_t revision(const std::string &guild) const {
        auto it = pending_.find(guild);
        return it == pending_.end() ? 0 : it->second;
    }
  public:
    bool try_start(const std::string &guild, std::int64_t hint, bool saving, std::int64_t &effective) {
        effective = 0;
        if (guild.empty()) return false;
        auto next = std::max(revision(guild), hint);
        if (saving || active_.contains(guild)) {
            pending_[guild] = next;
            return false;
        }
        pending_.erase(guild);
        active_.insert(guild);
        effective = next;
        return true;
    }
    bool finish(const std::string &guild, std::int64_t accepted, std::int64_t &next) {
        active_.erase(guild);
        next = revision(guild);
        pending_.erase(guild);
        if (next > accepted) {
            active_.insert(guild);
            return true;
        }
        next = 0;
        return false;
    }
    bool retry(const std::string &guild, std::int64_t hint, std::int64_t &effective) {
        active_.erase(guild);
        return try_start(guild, hint, false, effective);
    }
    void defer_active(const std::string &guild, std::int64_t hint) {
        active_.erase(guild);
        pending_[guild] = std::max(revision(guild), hint);
    }
    bool try_start_pending(const std::string &guild, std::int64_t &hint) {
        hint = revision(guild);
        if (!pending_.contains(guild) || active_.contains(guild)) return false;
        pending_.erase(guild);
        active_.insert(guild);
        return true;
    }
};
} // namespace seamless::gateway
