#pragma once
#include <seamless/gameshared/catalogs.hpp>
#include <array>
#include <chrono>
#include <map>
#include <set>

namespace seamless::gateway {
enum class SkillUse { changed, unknown, locked, cooldown };

class SkillService {
    using Time = std::chrono::sys_time<std::chrono::duration<std::int64_t, std::ratio<1, 10000000>>>;
    const gameshared::SkillCatalog &catalog_;
    struct Player {
        std::set<std::string> learned;
        std::array<std::string, 6> loadout;
        std::map<std::string, Time> used;
    };
    std::map<std::string, Player> players_;
    Player &player(const std::string &user) {
        auto [it, inserted] = players_.try_emplace(user);
        if (inserted)
            for (const auto &skill : catalog_.skills)
                if (skill.parent_skill_id.empty()) it->second.learned.insert(skill.id);
        return it->second;
    }
public:
    explicit SkillService(const gameshared::SkillCatalog &catalog) : catalog_(catalog) {}
    bool learned(const std::string &user, std::string_view id) {
        return player(user).learned.contains(std::string(id));
    }
    double remaining(const std::string &user, const gameshared::SkillDefinition &skill, Time now) const {
        auto p = players_.find(user);
        if (p == players_.end()) return 0;
        auto used = p->second.used.find(skill.id);
        if (used == p->second.used.end()) return 0;
        return std::max(0.0, skill.cooldown_seconds - std::chrono::duration<double>(now - used->second).count());
    }
    SkillUse can_use(const std::string &user, std::string_view id, int level, Time now) {
        auto skill = catalog_.find(id);
        if (!skill) return SkillUse::unknown;
        if (level < skill->required_level || !learned(user, skill->id)) return SkillUse::locked;
        return remaining(user, *skill, now) > 0 ? SkillUse::cooldown : SkillUse::changed;
    }
    SkillUse use(const std::string &user, std::string_view id, int level, Time now) {
        auto result = can_use(user, id, level, now);
        if (result == SkillUse::changed) player(user).used[catalog_.find(id)->id] = now;
        return result;
    }
    auto loadout(const std::string &user) { return player(user).loadout; }
    void forget(const std::string &user) { players_.erase(user); }
};
}
