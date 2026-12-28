#include <seamless/progress/normal_command.hpp>
#include <seamless/gameshared/canonical.hpp>

namespace seamless::progress {
std::optional<std::string> normal_command_hash(const NormalProgressCommand& command) {
    return gameshared::normal_progress_command_hash({
        command.operation, command.command_epoch, command.sequence, command.expected_progress_revision,
        command.slot_index, command.count, command.item_id, command.recipe_id, command.equipment_slot,
        command.quest_id, command.skill_id, command.loadout_slot, command.character_class, command.gather_node_id
    });
}
}
