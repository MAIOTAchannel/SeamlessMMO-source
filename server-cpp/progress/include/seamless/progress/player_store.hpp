#pragma once
#include <seamless/progress/database.hpp>
#include <array>
#include <functional>
#include <map>
#include <set>
#include <cstdint>
namespace seamless::progress {
struct QuestProgress {
    int status{};
    std::vector<int> objectives;
};
struct PlayerProgress {
    int level{}, skill_points{}, character_class{};
    std::int64_t experience{}, claimed_experience{};
    std::map<std::string,QuestProgress> quests;
    std::set<std::string> learned;
    std::array<std::optional<std::string>,6> loadout;
    std::set<std::pair<std::string,int>> discoveries;
    std::map<std::string,int> kills;
};
using PlayerValidator = std::function<bool(const PlayerProgress&)>;
void seed_player(PGconn*, const std::string&, const std::vector<std::string>& root_skills);
std::optional<PlayerProgress> load_player(PGconn*,const std::string&,const PlayerValidator&, bool lock_rows = true);
void save_player(PGconn*,const std::string&,const PlayerProgress&,const PlayerValidator&);
}
