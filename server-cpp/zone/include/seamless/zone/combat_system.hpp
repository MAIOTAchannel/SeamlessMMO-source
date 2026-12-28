#pragma once
#include "types.hpp"
#include <span>

namespace seamless::zone {
inline bool within_melee_arc(Vec3 origin, Vec3 forward, Vec3 target,
                             float range, float half_angle) {
  Vec3 offset = target - origin;
  offset.y = 0;
  if (dot(offset, offset) > range * range)
    return false;
  if (dot(offset, offset) <= .0001f)
    return true;
  forward.y = 0;
  if (dot(forward, forward) <= .0001f)
    return false;
  return angle(normalized(forward), normalized(offset)) <= half_angle;
}
// GatewayConnector.cs:436,3826-3831: 07 supplies _npcEntities.Keys in .NET
// dictionary slot order, including reuse after removal. 11 preserves that
// order.
template <class LivingPosition, class ApplyDamage>
void apply_melee(EntityId attacker, Vec3 origin, Vec3 forward, float range,
                 float half_angle, std::span<const EntityId> npc_ids,
                 LivingPosition living_position, ApplyDamage apply_damage) {
  for (const EntityId id : npc_ids) {
    if (id == attacker)
      continue;
    const auto position = living_position(id);
    if (position &&
        within_melee_arc(origin, forward, *position, range, half_angle))
      apply_damage(id);
  }
}
} // namespace seamless::zone

#include <functional>
#include <optional>
#include <string>
#include <vector>
namespace seamless::zone {
enum class CombatFaction { neutral, player, enemy };
struct AttackOrigin {
  EntityId actor{-1};
  std::string player;
};
struct CombatAuditEntry {
  std::string operation, operation_id, player, subject, outcome;
  EntityId target;
  int amount, remaining, maximum;
};
template <class Append>
void project_combat_audit(bool death, const AttackOrigin &origin,
                          EntityId actor, EntityId target,
                          const std::string &target_player,
                          const std::string &operation_id, int amount,
                          int remaining, int maximum, Append append) {
  if (target.value < 0 || (!death && amount <= 0))
    return;
  const std::string actor_player = origin.actor == actor ? origin.player : "";
  auto write = [&](const std::string &player, const std::string &subject,
                   std::string outcome) {
    try {
      append(CombatAuditEntry{death ? "Combat.Death" : "Combat.Damage",
                              operation_id, player, subject, std::move(outcome),
                              target, amount, remaining, maximum});
    } catch (...) {
    } // An audit sink failure must not interrupt the other subscriber.
  };
  if (!actor_player.empty() && actor_player != target_player)
    write(actor_player, target_player, death ? "killed" : "dealt");
  if (!target_player.empty())
    write(target_player, actor_player, death ? "died" : "received");
}
enum class HealthEventKind {
  damaged,
  died,
  healed,
  pending_death,
  commit,
  cancel
};
struct HealthTicket {
  const void *owner{};
  std::uint64_t token{};
  friend bool operator==(HealthTicket, HealthTicket) = default;
};
struct HealthEvent {
  HealthEventKind kind;
  int amount;
  EntityId attacker;
  HealthTicket ticket;
  std::uint64_t generation;
  AttackOrigin origin;
  int remaining, maximum;
};
class EntityHealth {
public:
  int maximum{30}, current{30};
  CombatFaction faction{CombatFaction::neutral};
  float dodge_until{};
  std::uint64_t generation{};
  bool pending{};
  std::vector<HealthEvent> events;
  using Reserve =
      std::function<std::optional<HealthTicket>(int, EntityId, CombatFaction)>;
  Reserve reserve;
  std::function<int(int, EntityId, CombatFaction)> filter;
  bool fenced() const { return ticket_.has_value() || pending; }
  void initialize(int max_hp, int start = -1) {
    if (fenced())
      return;
    maximum = std::max(1, max_hp);
    current = start < 0 ? maximum : std::clamp(start, 0, maximum);
    observed_ = false;
    ++generation;
  }
  void set_from_server(int hp, int max_hp) {
    if (fenced())
      return;
    maximum = std::max(1, max_hp);
    current = std::clamp(hp, 0, maximum);
  }
  void update_max(int value) {
    if (fenced())
      return;
    int missing = maximum - current;
    maximum = std::max(1, value);
    current = current <= 0 ? 0 : std::clamp(maximum - missing, 1, maximum);
  }
  bool heal(int amount) {
    if (amount <= 0 || current <= 0 || fenced())
      return false;
    const int applied = std::min(amount, maximum - current);
    if (applied <= 0)
      return false;
    current += applied;
    notify(HealthEventKind::healed, applied, {-1});
    return true;
  }
  bool damage(int amount, EntityId attacker, CombatFaction source, float now,
              AttackOrigin origin = {}) {
    if (amount <= 0 || current <= 0 || fenced() || source == faction ||
        source == CombatFaction::neutral || faction == CombatFaction::neutral ||
        now < dodge_until)
      return false;
    if (reserve) {
      ticket_ = reserve(amount, attacker, source);
      if (!ticket_)
        return false;
    }
    origin_ = std::move(origin);
    int final_amount;
    try {
      final_amount = filter ? filter(amount, attacker, source) : amount;
    } catch (...) {
      if (ticket_)
        notify(HealthEventKind::cancel, 0, attacker);
      throw;
    }
    if (ticket_ && final_amount >= current) {
      pending = true;
      observed_ = false;
      cancel_requested_ = false;
      pending_damage_ = current;
      killer_ = attacker;
      notify(HealthEventKind::pending_death, current, attacker);
      notify(HealthEventKind::commit, current, attacker);
      return true;
    }
    if (final_amount > 0) {
      const int applied = std::min(current, final_amount);
      current -= applied;
      notify(HealthEventKind::damaged, applied, attacker);
      if (!current)
        notify(HealthEventKind::died, 0, attacker);
    }
    if (ticket_)
      notify(HealthEventKind::cancel, 0, attacker);
    return true;
  }
  // Queue rejection requests cancellation. An exception during commit is
  // uncertain and retains the pending fence without issuing a second operation.
  void rejected_commit(HealthTicket ticket, bool threw) {
    if (ticket_ == ticket && pending && !threw && !cancel_requested_) {
      cancel_requested_ = true;
      notify(HealthEventKind::cancel, 0, killer_);
    }
  }
  void settled_cancel(HealthTicket ticket, bool settled) {
    if (ticket_ == ticket && settled && !pending)
      ticket_.reset();
  }
  void completed_commit(HealthTicket ticket, std::uint64_t entity_generation,
                        bool durable) {
    if (ticket_ != ticket || generation != entity_generation || !pending ||
        observed_)
      return;
    observed_ = true;
    if (!durable)
      return;
    pending = false;
    current = 0;
    notify(HealthEventKind::damaged, pending_damage_, killer_);
    notify(HealthEventKind::died, 0, killer_);
    ticket_.reset();
  }

private:
  void notify(HealthEventKind kind, int value, EntityId attacker) {
    events.push_back({kind, value, attacker, ticket_.value_or(HealthTicket{}),
                      generation, origin_, current, maximum});
  }
  std::optional<HealthTicket> ticket_;
  AttackOrigin origin_;
  bool observed_{}, cancel_requested_{};
  int pending_damage_{};
  EntityId killer_{-1};
};
} // namespace seamless::zone

#include "player_movement.hpp"
#include <map>
#include <seamless/common/dotnet_dictionary.hpp>
namespace seamless::zone {
inline Vec3 attack_direction(Vec3 requested, Vec3 fallback) {
  if (dot(requested, requested) > .0001f)
    return normalized(requested);
  return dot(fallback, fallback) > .0001f ? normalized(fallback) : forward;
}
struct MeleeImpact {
  EntityId id;
  std::uint64_t generation;
  Vec3 direction;
  float due;
  std::uint64_t sequence;
};
class CombatSystem {
public:
  void register_health(EntityId id, EntityHealth *health) {
    if (id.value < 0 || !health)
      return;
    EntityHealth *old{};
    if (health_by_id_.try_get_value(id.value, old)) {
      if (old == health)
        return;
      unregister_health(id);
    }
    health_by_id_.insert_or_assign(id.value, health);
  }
  void unregister_health(EntityId id) {
    cancel(id);
    health_by_id_.remove(id.value);
  }
  std::vector<EntityId> registered_ids() const {
    std::vector<EntityId> ids;
    for (auto key : health_by_id_.keys())
      ids.push_back({key});
    return ids;
  }
  // 07 resolves aliases and supplies the current generation for the session
  // player.
  std::optional<Vec3> attack_request(EntityId id, std::uint64_t generation,
                                     bool session, bool prewarmed,
                                     const EntityHealth *health, Vec3 requested,
                                     Vec3 facing, float now) {
    if (!session || prewarmed || !health || health->current <= 0)
      return {};
    auto last = attack_times_.find(id.value);
    if (last != attack_times_.end() && now - last->second < .3f)
      return {};
    attack_times_[id.value] = now;
    const auto direction = attack_direction(requested, facing);
    pending_.push_back({id, generation, direction, now + .25f, ++sequence_});
    return direction;
  }
  void cancel(EntityId id) {
    std::erase_if(pending_, [&](const auto &p) { return p.id == id; });
  }
  void disable() { pending_.clear(); }
  template <class IsCurrent, class Apply>
  void update(float now, IsCurrent is_current, Apply apply) {
    std::vector<MeleeImpact> due;
    for (const auto &p : pending_)
      if (now >= p.due)
        due.push_back(p);
    for (const auto &p : due) {
      auto it =
          std::find_if(pending_.begin(), pending_.end(),
                       [&](const auto &q) { return q.sequence == p.sequence; });
      if (it == pending_.end())
        continue;
      pending_.erase(it);
      if (is_current(p.id, p.generation))
        apply(p.id, p.direction);
    }
  }
  std::optional<Vec3> dodge_request(EntityId id, bool session,
                                    PlayerMovement *movement,
                                    float &invulnerable_until, Vec3 requested,
                                    Vec3 facing, float now) {
    if (!session || !std::isfinite(requested.x) ||
        !std::isfinite(requested.y) || !std::isfinite(requested.z) ||
        std::abs(requested.y) > .1f || dot(requested, requested) > 1.21f)
      return {};
    requested.y = 0;
    if (dot(requested, requested) <= .0001f)
      requested = {facing.x, 0, facing.z};
    if (dot(requested, requested) <= .0001f)
      return {};
    auto last = dodge_times_.find(id.value);
    if (last != dodge_times_.end() && now - last->second < .75f)
      return {};
    if (!movement)
      return {};
    const auto dir = normalized(requested);
    dodge_times_[id.value] = now;
    cancel(id);
    movement->dodge(dir, 4.f);
    invulnerable_until = std::max(invulnerable_until, now + .25f);
    return dir;
  }

private:
  seamless::common::DotnetDictionary<
      int, EntityHealth *, seamless::common::DotnetRuntime::unity_mono>
      health_by_id_;
  std::map<int, float> attack_times_, dodge_times_;
  std::vector<MeleeImpact> pending_;
  std::uint64_t sequence_{};
};
} // namespace seamless::zone
