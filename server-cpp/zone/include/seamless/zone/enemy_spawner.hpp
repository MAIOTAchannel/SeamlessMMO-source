#pragma once
#include "physics_queries.hpp"
#include "random.hpp"
#include <map>
#include <seamless/common/dotnet_dictionary.hpp>
#include <vector>

namespace seamless::zone {
class EnemySpawner {
public:
  Vec3 origin{};
  int max_alive{3};
  float radius{6}, initial_delay{.5f}, interval{1}, respawn_delay{1};
  std::uint32_t ground_mask{1};
  void start(float time) { next_spawn_ = time + initial_delay; }
  int alive_count() const {
    return static_cast<int>(alive_.size()) + int(in_flight_);
  }
  std::optional<Vec3> update(float time, bool has_definition,
                             const PhysicsQueries &physics, Random &random) {
    if (destroyed_ || !has_definition || in_flight_ ||
        alive_count() >= max_alive || time < next_spawn_)
      return {};
    auto ready = pending_.end();
    float earliest = std::numeric_limits<float>::max();
    for (auto it = pending_.begin(); it != pending_.end(); ++it) {
      if (*it <= time && *it < earliest) {
        earliest = *it;
        ready = it;
      }
    }
    if (ready == pending_.end() &&
        alive_count() + static_cast<int>(pending_.size()) >= max_alive)
      return {};
    next_spawn_ = time + interval;
    for (int i = 0; i < 12; ++i) {
      Vec2 offset{};
      if (i < 11)
        offset = random.inside_unit_circle();
      const Vec3 probe{origin.x + offset.x * radius, origin.y + 3.f,
                       origin.z + offset.y * radius};
      if (auto hit =
              physics.ray(probe, {0, -1, 0}, 13.f, {ground_mask, {}, false})) {
        if (ready != pending_.end())
          pending_.erase(ready);
        in_flight_ = true;
        return hit->point + Vec3{0, 1.2f, 0};
      }
    }
    next_spawn_ = time + 1.f;
    return {};
  }
  std::optional<std::int64_t> complete(std::optional<EntityId> spawned,
                                       bool has_controller) {
    in_flight_ = false;
    if (destroyed_ || !spawned)
      return {};
    alive_order_.add(spawned->value);
    auto &generation = alive_[spawned->value];
    if (has_controller)
      generation = ++generation_;
    return generation;
  }
  void left(EntityId id) {
    alive_.erase(id.value);
    alive_order_.remove(id.value);
  }
  std::optional<std::int64_t> died(EntityId id, float time) {
    const auto found = alive_.find(id.value);
    if (found == alive_.end())
      return {};
    const auto generation = found->second;
    alive_.erase(found);
    alive_order_.remove(id.value);
    if (alive_count() + static_cast<int>(pending_.size()) < max_alive)
      pending_.push_back(time +
                         (admin_delay >= 0 ? admin_delay : respawn_delay));
    return generation;
  }

  float admin_delay{-1};
  std::vector<EntityId> destroy() {
    destroyed_ = true;
    std::vector<EntityId> ids;
    for (auto id : alive_order_)
      ids.push_back({id});
    alive_.clear();
    alive_order_.clear();
    pending_.clear();
    return ids;
  }

private:
  seamless::common::DotnetHashSet<int,
                                  seamless::common::DotnetRuntime::unity_mono>
      alive_order_;
  bool destroyed_{};
  float next_spawn_{};
  bool in_flight_{};
  std::int64_t generation_{};
  std::map<int, std::optional<std::int64_t>> alive_;
  std::vector<float> pending_;
};
} // namespace seamless::zone
