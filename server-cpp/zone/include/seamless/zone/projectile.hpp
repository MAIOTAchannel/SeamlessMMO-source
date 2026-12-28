#pragma once
#include "combat_system.hpp"
#include "physics_queries.hpp"
#include <array>
#include <functional>

namespace seamless::zone {
class Projectile {
public:
  Vec3 position{};
  float speed{15.f}, remaining_lifetime{3.f};
  std::uint32_t hit_mask{~0u};

  int damage{};
  CombatFaction faction{CombatFaction::neutral};
  EntityId owner{-1};
  AttackOrigin audit_origin;
  void launch(Vec3 origin, Vec3 requested, Vec3 fallback, EntityId shooter,
              CombatFaction side, int amount,
              AttackOrigin verified_origin = {}) {
    const auto dir = attack_direction(requested, fallback);
    position = origin + dir * 1.f + up * 1.f;
    initialize(dir);
    audit_origin = std::move(verified_origin);
    owner = shooter;
    faction = side;
    damage = std::max(0, amount);
  }
  struct Target {
    bool has_collider{}, self{};
    EntityId entity{-1};
    EntityHealth *health{};
  };
  template <class Resolve>
  bool update(float delta_time, float unscaled_time,
              const PhysicsQueries &physics, Resolve resolve) {
    return update(delta_time, physics, [&](ShapeId shape) {
      auto target = resolve(shape);
      if (!target.has_collider || target.self ||
          (owner.value >= 0 && target.entity == owner))
        return false;
      return !target.health ||
             target.health->damage(damage, owner, faction, unscaled_time,
                                   audit_origin);
    });
  }
  void initialize(Vec3 launch_direction) {
    direction_ = dot(launch_direction, launch_direction) > .0001f
                     ? normalized(launch_direction)
                     : Vec3{0, 0, 1};
  }
  void initialize_transferred(Vec3 velocity, float remaining) {
    initialize(velocity);
    remaining_lifetime = std::max(0.f, remaining);
  }
  Vec3 velocity() const { return direction_ * speed; }

  // Caller resolves the shape and applies damage. True consumes the arrow
  // (terrain or accepted damage). False skips self, owner, or rejected damage.
  // Return true when the caller must unregister and remove the projectile.
  bool update(float delta_time, const PhysicsQueries &physics,
              const std::function<bool(ShapeId)> &consume_hit) {
    const Vec3 step = velocity() * delta_time;
    const float length = magnitude(step);
    if (length > 0.f) {
      std::array<Hit, 8> hits{};
      const auto count = physics.sphere_hits(
          position, .25f, step / length, length, {hit_mask, {}, false}, hits);
      // Unity's short-array insertion sort preserves order for equal distances.
      for (std::size_t i = 1; i < count; ++i) {
        const Hit hit = hits[i];
        std::size_t j = i;
        while (j && hit.distance < hits[j - 1].distance) {
          hits[j] = hits[j - 1];
          --j;
        }
        hits[j] = hit;
      }
      for (std::size_t i = 0; i < count; ++i)
        if (consume_hit(hits[i].shape))
          return true;
    }
    position = position + step;
    remaining_lifetime -= delta_time;
    return remaining_lifetime <= 0.f;
  }

private:
  Vec3 direction_{0, 0, 1};
};
} // namespace seamless::zone
