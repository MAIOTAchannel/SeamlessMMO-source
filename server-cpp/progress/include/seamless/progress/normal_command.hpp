#pragma once
#include <cstdint>
#include <optional>
#include <string>

namespace seamless::progress {
struct NormalProgressCommand {
    std::string operation;
    std::int64_t command_epoch{}, sequence{}, expected_progress_revision{};
    std::int32_t slot_index{-1};
    std::int64_t count{};
    std::string item_id, recipe_id;
    std::int32_t equipment_slot{-1};
    std::string quest_id, skill_id;
    std::int32_t loadout_slot{-1}, character_class{-1};
    std::string gather_node_id;
};
std::optional<std::string> normal_command_hash(const NormalProgressCommand& command);
bool normal_gather_owner(const std::string& node,std::int64_t expected_session,std::int64_t active_session,const std::string& zone);
}
