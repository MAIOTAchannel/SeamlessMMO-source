#include <seamless/gameshared/canonical.hpp>
#include "wire.hpp"

namespace seamless::gameshared {
std::optional<std::string> normal_progress_command_bytes(const NormalProgressCommand& command) {
    const auto operation = wire::replace_utf16_surrogates(command.operation);
    const auto item = wire::replace_utf16_surrogates(command.item_id);
    const auto recipe = wire::replace_utf16_surrogates(command.recipe_id);
    const auto quest = wire::replace_utf16_surrogates(command.quest_id);
    const auto skill = wire::replace_utf16_surrogates(command.skill_id);
    const auto node = wire::replace_utf16_surrogates(command.gather_node_id);
    if (!operation || !item || !recipe || !quest || !skill || !node) return std::nullopt;

    wire::Writer writer;
    writer.text("normal-progress-command-v1");
    writer.text(*operation);
    writer.integer(command.command_epoch);
    writer.integer(command.sequence);
    writer.integer(command.expected_progress_revision);
    writer.integer(command.slot_index);
    writer.integer(command.count);
    writer.text(*item);
    writer.text(*recipe);
    writer.integer(command.equipment_slot);
    writer.text(*quest);
    writer.text(*skill);
    writer.integer(command.loadout_slot);
    writer.integer(command.character_class);
    writer.text(*node);
    return writer.bytes;
}

std::optional<std::string> normal_progress_command_hash(const NormalProgressCommand& command) {
    auto bytes = normal_progress_command_bytes(command);
    return bytes ? wire::sha256(*bytes, true) : std::nullopt;
}

namespace {
bool write_placement(wire::Writer& writer, const ZonePlacementRequest& placement) {
    for (auto field : {&placement.user_id, &placement.auth_session_id, &placement.consumer_claim_id,
                       &placement.gateway_instance_id, &placement.placement_id, &placement.zone_id,
                       &placement.zone_name})
        if (!wire::can_write(*field)) return false;

    writer.integer(placement.protocol_version);
    writer.text(placement.user_id);
    writer.integer(placement.session_epoch);
    writer.text(placement.auth_session_id);
    writer.integer(placement.consumer_epoch);
    writer.text(placement.consumer_claim_id);
    writer.text(placement.gateway_instance_id);
    writer.integer(placement.routing_owner_fencing_token);
    writer.text(placement.placement_id);
    writer.text(placement.zone_id);
    writer.text(placement.zone_name);
    return true;
}
}

std::optional<std::string> zone_placement_switch_bytes(const ZonePlacementSwitchRequest& request) {
    wire::Writer writer;
    writer.text("seamless-zone-placement-switch-v1");
    if (!write_placement(writer, request.source) || !write_placement(writer, request.destination))
        return std::nullopt;
    writer.integer(request.source_final_sequence);
    for (auto field : {&request.transfer_id, &request.handoff_id, &request.handoff_payload_hash}) {
        if (!wire::can_write(*field)) return std::nullopt;
        writer.text(*field);
    }
    return writer.bytes;
}

std::optional<std::string> zone_placement_switch_hash(const ZonePlacementSwitchRequest& request) {
    auto bytes = zone_placement_switch_bytes(request);
    return bytes ? wire::sha256(*bytes) : std::nullopt;
}

bool is_lower_hex_sha256(std::string_view value) {
    return wire::lower_hex(value, 64);
}
}
