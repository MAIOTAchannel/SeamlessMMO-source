#pragma once
#include "enemy_spawner.hpp"
#include "world_pack.hpp"

namespace seamless::zone {
struct EnemyPlacement {
  std::string label, definition_id;
  EnemySpawner spawner;
};

inline std::vector<EnemyPlacement>
load_enemy_placements(const world_pack &pack, std::string_view layout_id,
                      int zone_id, Vec3 origin) {
  std::vector<EnemyPlacement> placements;
  if (layout_id.empty())
    return placements;
  const auto &fields = pack.assets.at(layout_id).at("fields").as_object();
  const int count = fields.at("placements.Array.size").to_number<int>();
  for (int i = 0; i < count; ++i) {
    const std::string prefix =
        "placements.Array.data[" + std::to_string(i) + "].";
    if (fields.at(prefix + "zoneIntId").to_number<int>() != zone_id)
      continue;
    const auto &definition = fields.at(prefix + "definition");
    if (definition.is_null())
      continue;
    const auto &xyz = fields.at(prefix + "position").as_array();
    EnemyPlacement placement;
    placement.definition_id =
        std::string(definition.at("reference").as_string());
    placement.label = std::string(fields.at(prefix + "label").as_string());
    placement.spawner.origin =
        Vec3{xyz.at(0).to_number<float>(), xyz.at(1).to_number<float>(),
             xyz.at(2).to_number<float>()} -
        origin;
    placement.spawner.max_alive =
        std::max(0, fields.at(prefix + "maxAlive").to_number<int>());
    placement.spawner.radius =
        std::max(0.f, fields.at(prefix + "spawnRadius").to_number<float>());
    placement.spawner.respawn_delay = pack.assets.at(placement.definition_id)
                                          .at("fields")
                                          .at("respawnDelaySec")
                                          .to_number<float>();
    placements.push_back(std::move(placement));
  }
  return placements;
}
} // namespace seamless::zone

#include "enemy_brain.hpp"
namespace seamless::zone {
inline EnemyGraph load_enemy_graph(const world_pack &pack,
                                   std::string_view definition_id) {
  const auto &value =
      pack.assets.at(definition_id).at("fields").at("behaviorGraph");
  if (value.is_null())
    return EnemyGraph::none;
  const std::string_view id = value.at("reference").as_string();
  const auto guid = id.substr(0, id.find('/'));
  if (guid == "606b8e3bf336a5b4e967afcc6f128eda")
    return EnemyGraph::slime;
  if (guid == "8ee1caf07d9b6524e98e1afea6b5143e")
    return EnemyGraph::archer;
  if (guid == "3d21a12abb6fe8e4fa40e2117d500b14")
    return EnemyGraph::guardian;
  if (guid == "1e1ee644c5cd5514581f57828612a545")
    return EnemyGraph::fallback;
  throw std::runtime_error("unsupported enemy behavior graph: " +
                           std::string(id));
}
} // namespace seamless::zone

namespace seamless::zone {
inline EnemyTuning load_enemy_tuning(const world_pack &pack,
                                     std::string_view definition_id) {
  const auto &fields = pack.assets.at(definition_id).at("fields").as_object();
  auto read = [&](std::string_view name) {
    return fields.at(name).to_number<float>();
  };
  EnemyTuning t;
  t.move_speed = read("moveSpeed");
  t.chase_multiplier = read("chaseSpeedMultiplier");
  t.wander_radius = read("wanderRadius");
  t.min_retarget = read("minRetargetIntervalSec");
  t.max_retarget = std::max(t.min_retarget, read("maxRetargetIntervalSec"));
  t.arrival = read("arrivalDistance");
  t.detection = read("detectionRadius");
  t.deaggro = std::max(t.detection, read("deaggroRadius"));
  t.leash = std::max(t.deaggro, read("leashRadius"));
  t.range = read("attackRange");
  t.cooldown = read("attackCooldownSec");
  t.windup = read("attackWindupSec");
  t.recovery = std::min(t.cooldown, read("attackRecoverySec"));
  t.half_angle = read("meleeHalfAngleDeg");
  t.damage = fields.at("attackDamage").to_number<int>();
  return t;
}
} // namespace seamless::zone

namespace seamless::zone {
class EnemyField {
public:
  std::vector<EnemyPlacement> placements;
  bool suppresses_legacy_fallback() const {
    return resolved_layout_.has_value();
  }
  void build(const world_pack &pack, std::optional<std::string> assigned,
             int zone_id, Vec3 local_origin) {
    if (!placements.empty())
      return;
    resolved_layout_ = std::move(assigned);
    if (!resolved_layout_) {
      const auto *value = pack.manifest.if_contains("defaultEnemyLayout");
      if (value && !value->is_null())
        resolved_layout_ = std::string(value->as_string());
    }
    if (resolved_layout_)
      placements =
          load_enemy_placements(pack, *resolved_layout_, zone_id, local_origin);
  }

private:
  std::optional<std::string> resolved_layout_;
};
} // namespace seamless::zone

namespace seamless::zone {
struct PackedEnemyDefinition {
  EnemyGraph graph;
  std::optional<EnemyController> controller;
  EnemyTuning tuning;
  std::string enemy_id, prefab, projectile;
  int max_health, experience;
};
inline PackedEnemyDefinition
load_enemy_definition(const world_pack &pack, std::string_view definition_id) {
  const auto &f = pack.assets.at(definition_id).at("fields");
  PackedEnemyDefinition d{
      load_enemy_graph(pack, definition_id),
      {},
      load_enemy_tuning(pack, definition_id),
      std::string(f.at("enemyId").as_string()),
      std::string(f.at("prefabKey").as_string()),
      (f.at("projectileKey").is_null()
           ? std::string{}
           : std::string(f.at("projectileKey").as_string())),
      f.at("maxHealth").to_number<int>(),
      f.at("experienceReward").to_number<int>()};
  const auto &root = pack.nodes.at(pack.prefabs.at(d.prefab));
  unsigned controllers{};
  if (auto scripts = root.properties.if_contains("scripts"))
    for (const auto &script : scripts->as_array()) {
      const auto &type = script.at("type").as_string();
      std::optional<EnemyController> found;
      if (type == "MeleeEnemy")
        found = EnemyController::melee;
      if (type == "RangedEnemy")
        found = EnemyController::ranged;
      if (type == "TrailGuardianEnemy")
        found = EnemyController::trail_guardian;
      if (!found)
        continue;
      ++controllers;
      if (d.controller)
        continue;
      d.controller = found;
      const auto &fields = script.at("fields").as_object();
      if (auto mask = fields.if_contains("groundMask"))
        d.tuning.ground_mask = static_cast<unsigned>(mask->to_number<int>());
      if (auto y = fields.if_contains("fallRecoveryY"))
        d.tuning.fall_y = y->to_number<float>();
    }
  if (d.enemy_id == "enemy_trail_guardian") {
    if (controllers != 1 || d.controller != EnemyController::trail_guardian)
      d.controller.reset();
  } else if (!d.controller) {
    d.controller = f.at("attackKind").to_number<int>() == 1
                       ? EnemyController::ranged
                       : EnemyController::melee;
  }
  d.tuning.projectile_key = d.projectile;
  return d;
}
} // namespace seamless::zone
