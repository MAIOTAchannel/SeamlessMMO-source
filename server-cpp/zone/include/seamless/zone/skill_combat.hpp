#pragma once
#include "combat_system.hpp"
#include "math.hpp"
#include <deque>
#include <optional>
#include <string_view>
namespace seamless::zone {
struct SkillRequest {
  int effect{}, attack{}, max_health{};
  std::int64_t execution{};
  float power{}, range{}, half_angle{}, percent{}, distance{}, duration{};
  bool valid() const {
    auto between = [](float n, float limit) { return n >= 0 && n <= limit; };
    return between(power, 10) && between(range, 50) &&
           between(half_angle, 180) && between(percent, 10) &&
           between(distance, 50) && between(duration, 300);
  }
};
struct IncomingDamage {
  bool countered{};
  int reflected{}, absorbed{}, mitigated{}, health{};
};
struct PlayerCombatState {
  int attack{10}, max_health{100}, defense{}, barrier{}, regen_amount{};
  float guard_end{}, reduction{.5f}, berserk_end{}, multiplier{1.5f},
      counter_end{};
  float barrier_end{}, regen_end{}, next_regen{};
  bool negative{};
  std::deque<std::int64_t> executions;
  bool record(std::int64_t id) {
    if (id <= 0)
      return true;
    if (std::find(executions.begin(), executions.end(), id) != executions.end())
      return false;
    if (executions.size() >= 32)
      executions.pop_front();
    executions.push_back(id);
    return true;
  }
  int damage(float power, float now) const {
    if (attack <= 0)
      return 0;
    float result = static_cast<float>(attack);
    if (power > 0)
      result *= power;
    if (now < berserk_end && multiplier > 0)
      result *= multiplier;
    return std::max(1, to_int(std::round(double(result))));
  }
  int regen(float now) {
    if (now >= regen_end || now < next_regen)
      return 0;
    next_regen += 1.f;
    return regen_amount;
  }
  IncomingDamage incoming(int amount, float now) {
    IncomingDamage result{};
    if (amount <= 0)
      return result;
    if (now < counter_end) {
      result.countered = true;
      result.reflected = std::max(1, attack);
      counter_end = 0;
      return result;
    }
    if (now < barrier_end && barrier > 0) {
      result.absorbed = std::min(amount, barrier);
      barrier -= result.absorbed;
      amount -= result.absorbed;
    }
    if (amount == 0)
      return result;
    const int after_defense = std::max(0, amount - std::max(0, defense));
    const float guard = now < guard_end ? reduction : 0.f;
    result.health = std::max(
        1, round_to_int(static_cast<float>(after_defense) * (1.f - guard)));
    if (guard > 0)
      result.mitigated = std::max(0, after_defense - result.health);
    return result;
  }
};
// Actor adapter applies heal/dash/damage synchronously and records
// notifications in call order. Caller handles session lookup, prewarm, missing
// or dead health before invoking this function.
template <class Actor>
std::string_view
execute_skill(const SkillRequest &r, EntityId entity, PlayerCombatState &s,
              float now, Vec3 origin, Vec3 facing, int health_max,
              std::span<const EntityId> npc_ids,
              std::span<const EntityId> registered, Actor &actor,
              std::function<void(EntityId)> register_effect = {}) {
  if (!r.valid())
    return "InvalidValue";
  if (!s.record(r.execution))
    return "Duplicate";
  if (r.attack > 0)
    s.attack = r.attack;
  if (r.max_health > 0)
    s.max_health = r.max_health;
  facing.y = 0;
  facing = dot(facing, facing) <= .0001f ? forward : normalized(facing);
  const float end = now + std::max(.1f, r.duration);
  if (r.effect == 1 || r.effect == 4) {
    const bool single = r.effect == 1;
    const float range = r.range > 0 ? r.range : (single ? 3.f : 3.5f);
    const float half =
        r.half_angle > 0 ? r.half_angle : (single ? 65.f : 120.f);
    const int damage =
        s.damage(r.power > 0 ? r.power : (single ? 1.75f : 1.f), now);
    actor.action("Attack", facing);
    float best = std::numeric_limits<float>::max();
    std::optional<EntityId> closest;
    for (auto id : npc_ids.empty() ? registered : npc_ids) {
      if (id == entity)
        continue;
      auto position = actor.living_position(id);
      if (!position ||
          !within_melee_arc(origin, facing, *position, range, half))
        continue;
      if (!single) {
        actor.damage(id, damage);
        continue;
      }
      Vec3 offset = *position - origin;
      const float squared = dot(offset, offset);
      if (squared < best) {
        best = squared;
        closest = id;
      }
    }
    if (closest)
      actor.damage(*closest, damage);
    return {};
  }
  switch (r.effect) {
  case 2:
    s.guard_end = end;
    s.reduction = clamp01(r.percent);
    break;
  case 3:
    actor.heal(
        std::max(1, round_to_int(static_cast<float>(health_max) * r.percent)));
    break;
  case 5:
    s.berserk_end = end;
    s.multiplier = std::max(1.f, r.percent);
    break;
  case 6:
    s.counter_end = end;
    break;
  case 7:
    s.barrier =
        std::max(s.barrier, round_to_int(static_cast<float>(s.attack) *
                                         (r.percent > 0 ? r.percent : 2.f)));
    s.barrier_end = std::max(s.barrier_end, end);
    break;
  case 8:
    s.regen_amount =
        std::max(1, round_to_int(static_cast<float>(health_max) *
                                 (r.percent > 0 ? r.percent : .05f)));
    s.regen_end = end;
    s.next_regen = now + 1.f;
    break;
  case 9:
    s.negative = false;
    actor.heal(std::max(1, round_to_int(static_cast<float>(health_max) *
                                        (r.percent > 0 ? r.percent : .20f))));
    break;
  case 10:
    actor.dash(r.distance > 0 ? r.distance : 6.f);
    return {};
  default:
    return "UnknownEffectKind";
  }
  if (r.effect != 3 && r.effect != 9) {
    if (register_effect)
      register_effect(entity);
    else
      actor.register_active(entity);
  }
  actor.action(r.effect == 2   ? "Guard"
               : r.effect == 3 ? "Heal"
                               : "Attack",
               facing);
  return {};
}
} // namespace seamless::zone

#include <seamless/common/dotnet_dictionary.hpp>
namespace seamless::zone {
struct SkillPlayer {
  EntityId id;
  bool exists{}, prewarmed{};
  EntityHealth *health{};
  PlayerCombatState *state{};
  Vec3 position, forward;
};
class SkillCombat {
public:
  void register_active(EntityId e) { active_.add(e.value); }
  void unregister_player(EntityId e, PlayerCombatState *s) {
    active_.remove(e.value);
    if (s)
      reset_effects(*s);
  }
  template <class Lookup, class Snapshot>
  void update(float now, Lookup lookup, Snapshot snapshot) {
    std::vector<int> ids;
    for (int id : active_)
      ids.push_back(id);
    for (int id : ids) {
      SkillPlayer p = lookup(EntityId{id});
      if (!p.exists || !p.state || !p.health) {
        active_.remove(id);
        continue;
      }
      if (p.health->current <= 0) {
        unregister_player({id}, p.state);
        continue;
      }
      const int heal = p.state->regen(now);
      if (heal > 0 && p.health->heal(heal))
        snapshot(p.id);
      const auto &s = *p.state;
      if (!(now < s.guard_end || now < s.berserk_end || now < s.counter_end ||
            (now < s.barrier_end && s.barrier > 0) || now < s.regen_end))
        active_.remove(id);
    }
  }
  template <class Actor>
  std::string_view execute(const SkillRequest *packet, const SkillPlayer &p,
                           float now, std::span<const EntityId> npcs,
                           std::span<const EntityId> registered, Actor &actor) {
    if (!packet)
      return "NullPacket";
    if (p.prewarmed)
      return "Prewarmed";
    if (!packet->valid())
      return "InvalidValue";
    if (!p.exists)
      return "EntityNotFound";
    if (!p.health)
      return "HealthNotFound";
    if (p.health->current <= 0)
      return "Dead";
    // The host attaches a PlayerCombatState for every accepted player.
    return execute_skill(*packet, p.id, *p.state, now, p.position, p.forward,
                         p.health->maximum, npcs, registered, actor,
                         [this](EntityId e) { register_active(e); });
  }

private:
  static void reset_effects(PlayerCombatState &s) {
    s.guard_end = s.berserk_end = s.counter_end = s.barrier_end = s.regen_end =
        s.next_regen = 0;
    s.regen_amount = s.barrier = 0;
    s.negative = false;
    s.executions.clear();
  }
  seamless::common::DotnetHashSet<int,
                                  seamless::common::DotnetRuntime::unity_mono>
      active_;
};
} // namespace seamless::zone
