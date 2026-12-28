#pragma once
#include "math.hpp"
#include "physics_queries.hpp"

namespace seamless::zone {
struct MovementConfig {
  float move_speed{6}, sprint_speed{10}, acceleration{40}, deceleration{55};
  float gravity{-25}, jump_speed{8}, stick{-2}, buffer{.12f}, coyote{.1f};
  float skin{.03f}, probe{.2f}, slope{60};
  int slides{3};
  QueryFilter filter{~54u};
  Vec3 center{}, lossy_scale{one};
  float height{2}, radius{.5f};
  int axis{1};
};

class PlayerMovement {
public:
  explicit PlayerMovement(const PhysicsQueries &physics) : physics_(physics) {}
  MovementConfig config{};
  Vec3 position{}, velocity{}, horizontal{}, normal{up}, input{}, last_input{};
  Quat rotation{};
  bool grounded{}, paused{}, jump_requested{}, sprint_requested{},
      jump_consumed{};
  float buffer_remaining{}, coyote_remaining{};
  int idle_frames{};
  void set_move_speed(float value) { config.move_speed = max(0.f, value); }
  void set_input(float x, float z, bool jump, bool sprint);
  void move(float x, float z, bool jump, bool sprint, float dt);
  void update(float dt);
  void pause(bool value);
  void teleport(Vec3 target, bool preserve_horizontal = false);
  void set_velocity(Vec3 value);
  bool snap(float distance = 2, std::optional<float> reference = {});
  float dodge(Vec3 direction, float distance);
  Vec3 latest_input_or_forward() const;
  Capsule capsule(Vec3 at) const;

private:
  const PhysicsQueries &physics_;
  Vec3 prepare_input(float x, float z);
  void simulate(Vec3 wish, bool jump, bool sprint, float dt);
  void update_ground();
  Vec3 slide(Vec3 at, Vec3 movement);
};
} // namespace seamless::zone
