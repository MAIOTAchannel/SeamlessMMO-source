#include <seamless/gameshared/contracts.hpp>
#include "wire.hpp"
#include <algorithm>
#include <cmath>
#include <unordered_set>

namespace seamless::gameshared {
namespace {
bool ascii_alnum(char value) {
    return (value >= 'a' && value <= 'z') || (value >= 'A' && value <= 'Z') ||
        (value >= '0' && value <= '9');
}

bool bounded_text(std::string_view value, std::size_t maximum) {
    const auto length = wire::text_length(value);
    return length && length->nonblank && length->utf16_units <= maximum;
}

bool valid_placement(const AdminWorldPlacementDto& p) {
    if (!p.persistent || !is_admin_identifier(p.object_id) ||
        p.spawn_max_alive < 0 || p.spawn_max_alive > 10000 || p.spawn_radius < 0 ||
        p.scale_x <= 0 || p.scale_y <= 0 || p.scale_z <= 0) return false;
    for (float value : {p.spawn_radius, p.position_x, p.position_y, p.position_z,
                        p.rotation_x, p.rotation_y, p.rotation_z, p.rotation_w,
                        p.scale_x, p.scale_y, p.scale_z})
        if (!std::isfinite(value)) return false;
    const float squared = p.rotation_x * p.rotation_x + p.rotation_y * p.rotation_y +
        p.rotation_z * p.rotation_z + p.rotation_w * p.rotation_w;
    const auto metadata = wire::text_length(p.metadata_json);
    if (!(squared > 0.999F && squared < 1.001F) || !metadata ||
        metadata->utf16_units > maximum_admin_payload_json_length) return false;
    switch (p.kind) {
        case AdminWorldPlacementKind::object: return is_admin_catalog_key(p.prefab_id);
        case AdminWorldPlacementKind::spawner: return is_admin_catalog_key(p.enemy_definition_id);
        case AdminWorldPlacementKind::npc: return false;
    }
    return false;
}

bool valid_tuning(const AdminEnemyTuningOverrideDto& t) {
    const auto within = [](float value, float minimum, float maximum) {
        return value >= minimum && value <= maximum;
    };
    return is_admin_catalog_key(t.enemy_definition_id) &&
        t.experience_reward >= 0 && t.experience_reward <= 1'000'000 &&
        within(t.max_health, 1, 1'000'000) && within(t.attack_damage, 0, 1'000'000) &&
        within(t.move_speed, 0, 1'000) && within(t.detection_radius, 0, 10'000) &&
        within(t.attack_cooldown_sec, 0, 300) && within(t.respawn_delay_sec, 0, 86'400) &&
        (t.scope == "Type" || (t.scope == "Spawner" && is_admin_identifier(t.target_id)));
}
}

bool is_admin_identifier(std::string_view value) {
    return !value.empty() && value.size() <= 80 && ascii_alnum(value.front()) &&
        std::ranges::all_of(value, [](char c) { return ascii_alnum(c) || c == '_' || c == '-'; });
}

bool is_admin_catalog_key(std::string_view value) {
    return bounded_text(value, maximum_admin_identifier_length) &&
        value.find_first_of(std::string_view{"\0\\\r\n", 4}) == value.npos && value.find("..") == value.npos;
}

bool is_admin_request_id(std::string_view value) {
    return bounded_text(value, maximum_admin_request_id_length) &&
        value.find_first_of(std::string_view{"\0\r\n", 3}) == value.npos;
}

bool is_admin_payload_json(std::optional<std::string_view> value) {
    return value && value->size() <= maximum_admin_payload_json_length && wire::text_length(*value).has_value();
}

std::string_view validate_admin_world_document(const AdminWorldDocumentDto* document) {
    if (!document || document->schema_version != 1 || !is_admin_identifier(document->world_id))
        return "InvalidWorld";
    if (document->zone_specifications.empty() || document->zone_specifications.size() > 256 ||
        document->placements.size() > 100000 || document->enemy_tuning_overrides.size() > 100000)
        return "WorldLimit";
    std::unordered_set<std::string_view> zones;
    for (const auto& zone : document->zone_specifications) {
        if (!is_admin_identifier(zone.zone_name) || !zones.insert(zone.zone_name).second ||
            !bounded_text(zone.client_scene, std::string_view::npos) ||
            !bounded_text(zone.server_scene, std::string_view::npos))
            return "InvalidZoneSpecification";
    }
    std::unordered_set<std::string_view> ids;
    for (const auto& placement : document->placements) {
        if (!valid_placement(placement) || !ids.insert(placement.object_id).second ||
            !zones.contains(placement.zone_name)) return "InvalidPlacement";
    }
    for (const auto& tuning : document->enemy_tuning_overrides) {
        if (!zones.contains(tuning.zone_name) || !valid_tuning(tuning)) return "InvalidEnemyTuning";
    }
    return {};
}
}
