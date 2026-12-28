#pragma once
#include "combat_system.hpp"
#include <optional>
#include <string>
namespace seamless::zone {
struct GuardianAction {
  EntityId entity;
  std::string boot;
  int generation;
  std::int64_t action_id;
  float started, planned_release, duration, remaining;
  Vec3 origin, direction;
  float range, half_angle;
};
class GuardianAI {
public:
  std::optional<GuardianAction> active;
  bool recovering(float now) const { return !active && now < recovery_end_; }
  bool start(float now, float windup, EntityId entity, std::string boot,
             int generation, Vec3 origin, Vec3 direction, float range,
             float half_angle) {
    if (active || now < next_start_ || now < recovery_end_ || windup < 0)
      return false;
    direction.y = 0;
    direction = normalized(direction);
    if (dot(direction, direction) <= .0001f)
      direction = {0, 0, 1};
    active = GuardianAction{entity, std::move(boot), generation, ++next_id_,
                            now,    now + windup,    windup,     windup,
                            origin, direction,       range,      half_angle};
    return true;
  }
  std::optional<GuardianAction> release(float now, float cooldown,
                                        float recovery) {
    if (!active || now < active->planned_release || cooldown < 0 ||
        recovery < 0)
      return {};
    next_start_ = now + cooldown;
    recovery_end_ = now + recovery;
    return cancel();
  }
  std::optional<GuardianAction> cancel() {
    auto result = std::move(active);
    active.reset();
    return result;
  }
  std::optional<GuardianAction> snapshot(float now) const {
    auto result = active;
    if (result)
      result->remaining = std::max(0.f, result->planned_release - now);
    return result;
  }

private:
  std::int64_t next_id_{};
  float next_start_{}, recovery_end_{};
};
} // namespace seamless::zone
