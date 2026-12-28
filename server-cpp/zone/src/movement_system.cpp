#include "seamless/zone/movement_system.hpp"
namespace seamless::zone {
bool MovementSystem::bake_spawn(Vec3 position, float threshold, size_t count,
                                bool reference_in_scene, bool contains_system) {
  if (count != 1 || !reference_in_scene || contains_system ||
      !(position.y >= threshold))
    return false;
  spawn = position;
  fall_threshold = threshold + translation_.y;
  return true;
}
void MovementSystem::apply_coordinate_origin(Vec3 translation) {
  translation_ = translation;
  if (spawn)
    *spawn = *spawn + translation;
  fall_threshold += translation.y;
}
void MovementSystem::receive(MovementActor a, Held v, bool jump, float now) {
  if (!a.movement)
    return;
  if (a.dead) {
    a.movement->set_input(0, 0, false, false);
    if (auto it = states_.find(a.entity); it != states_.end()) {
      it->second.held = {};
      it->second.zero = true;
    }
    return;
  }
  states_[a.entity] = {v, now, v.x == 0 && v.z == 0 && !jump};
  a.movement->set_input(v.x, v.z, jump, v.sprint);
}
void MovementSystem::seed(int entity, Held v, float now) {
  if (std::isfinite(v.x) && std::isfinite(v.z))
    states_[entity] = {v, now, v.x * v.x + v.z * v.z <= .0001f, 0, 0, true};
}
std::optional<MovementSystem::Held> MovementSystem::tracked(int id,
                                                            float now) const {
  if (auto it = states_.find(id);
      it != states_.end() && now - it->second.received < .2f)
    return it->second.held;
  return {};
}
void MovementSystem::update(std::span<const MovementInputActor> actors, float now) {
  const auto epoch = ++input_epoch_;
  for (auto &a : actors) {
    auto it = states_.find(a.entity);
    if (!a.movement || it == states_.end())
      continue;
    auto &s = it->second;
    s.input_epoch = epoch;
    // ServerMovementSystem.cs InputTimeoutSec is 0.2 s. Beyond it: transferred input lasts 0.6 s.
    if (a.dead || now - s.received >= (s.seeded ? .6f : .2f)) {
      s.held = {};
      s.zero = true;
    }
    a.movement->set_input(s.held.x, s.held.z, false, s.held.sprint);
  }
  std::erase_if(states_, [epoch](const auto &entry) {
    return entry.second.input_epoch != epoch;
  });
}
void MovementSystem::late(std::span<const MovementActor> actors,
                          std::vector<MovementEmission> &out) {
  using Kind = MovementEmission::Kind;
  out.clear();
  out.reserve(actors.size() * 3);
  for (auto &a : actors) {
    if (spawn && a.active_player && a.movement &&
        !(a.movement->position.y >= fall_threshold)) {
      a.movement->teleport(*spawn);
      out.push_back(
          {Kind::update, a.entity, *spawn, a.movement->velocity, true});
    }
  }
  for (auto &a : actors)
    if (a.movement && a.active_player && a.current_session && !a.prewarmed &&
        a.full_target)
      out.push_back({Kind::full_tick_position, a.entity, a.movement->position,
                     a.movement->velocity, false, a.player_id, a.session_id});
  const auto epoch = ++publish_epoch_;
  for (auto &a : actors) {
    auto it = states_.find(a.entity);
    if (it == states_.end() || !a.movement)
      continue;
    auto &m = *a.movement;
    bool settled =
        it->second.zero && m.grounded && dot(m.velocity, m.velocity) < .0001f;
    out.push_back({Kind::update, a.entity, m.position, m.velocity, settled});
    if (!settled)
      it->second.publish_epoch = epoch;
  }
  std::erase_if(states_, [epoch](const auto &entry) {
    return entry.second.publish_epoch != epoch;
  });
}
std::vector<MovementEmission>
MovementSystem::late(std::span<const MovementActor> actors) {
  std::vector<MovementEmission> out;
  late(actors, out);
  return out;
}
} // namespace seamless::zone
