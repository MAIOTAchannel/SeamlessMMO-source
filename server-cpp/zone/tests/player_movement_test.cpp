#include "seamless/zone/movement_system.hpp"
#include <gtest/gtest.h>
using namespace seamless::zone;
namespace {
struct Ground final : PhysicsQueries {
  bool floor = true, inside = false;
  Vec3 surface = up;
  std::optional<Hit> obstacle;
  mutable unsigned casts{};
  std::optional<Hit> ray(Vec3, Vec3, float, QueryFilter) const override {
    ++casts;
    return Hit{{1}, {}, surface, 1, 0};
  }
  std::optional<Hit> sweep(Capsule, Vec3 d, float len,
                           QueryFilter) const override {
    ++casts;
    if (floor && d.y == -1 && len == .23f)
      return Hit{{1}, {}, surface, 0, 0};
    return obstacle;
  }
  bool overlaps(Capsule, QueryFilter) const override {
    ++casts;
    return inside;
  }
  size_t sphere_hits(Vec3, float, Vec3, float, QueryFilter,
                     std::span<Hit>) const override {
    return 0;
  }
  size_t oriented_box_overlaps(Vec3, Vec3, Quat, QueryFilter,
                               std::span<ShapeId>) const override {
    return 0;
  }
};
TEST(PlayerMovementGroundRecovery, OverlapAirRest) {
  Ground q;
  PlayerMovement m(q);
  m.config.lossy_scale = {1.4f, 1.4f, 1.4f};
  q.floor = false;
  q.inside = true;
  m.teleport({0, 1.2f, 0});
  EXPECT_TRUE(m.grounded);
  EXPECT_GE(m.position.y, 1.4f);
  q.inside = false;
  m.teleport({0, 6, 0});
  EXPECT_FALSE(m.grounded);
  EXPECT_EQ(m.position.y, 6);
  q.floor = true;
  m.teleport({0, 1.45f, 0});
  EXPECT_TRUE(m.grounded);
}
TEST(PlayerMovementIdleSimulation, RecheckAndWake) {
  Ground q;
  PlayerMovement m(q);
  m.grounded = true;
  q.floor = false;
  for (int i = 0; i < 3; i++)
    m.update(.01f);
  EXPECT_EQ(q.casts, 0u);
  m.update(.01f);
  EXPECT_LT(m.velocity.y, 0);
  for (int event = 0; event < 4; event++) {
    PlayerMovement a(q);
    q.casts = 0;
    a.grounded = true;
    if (event == 0)
      a.set_input(1, 0, false, false);
    if (event == 1)
      a.buffer_remaining = .1f;
    if (event == 2)
      a.set_velocity({1, 0, 0});
    if (event == 3) {
      a.pause(true);
      a.pause(false);
    }
    a.update(.01f);
    EXPECT_GT(q.casts, 0u);
  }
}
TEST(PlayerMovementJumpSprint, BufferedExpiredImmediateCoyoteAndRising) {
  Ground q;
  PlayerMovement m(q);
  q.floor = false;
  m.move(0, 0, true, false, .01f);
  EXPECT_FALSE(m.jump_consumed);
  q.floor = true;
  m.move(0, 0, false, false, .01f);
  EXPECT_TRUE(m.jump_consumed);
  EXPECT_EQ(m.velocity.y, 8);
  m.move(0, 0, false, false, .01f);
  EXPECT_FALSE(m.grounded);
  m.teleport({});
  m.config.coyote = 0;
  m.config.buffer = 0;
  m.move(0, 0, true, false, .01f);
  EXPECT_TRUE(m.jump_consumed);
  PlayerMovement a(q);
  q.floor = false;
  a.coyote_remaining = .09f;
  a.move(0, 0, true, false, .01f);
  EXPECT_TRUE(a.jump_consumed);
  EXPECT_LT(a.velocity.y, 0);
  a.buffer_remaining = .005f;
  q.floor = true;
  a.move(0, 0, false, false, .01f);
  EXPECT_FALSE(a.jump_consumed);
  a.move(1, 0, false, true, .5f);
  EXPECT_EQ(a.velocity.x, 10);
}
TEST(PlayerMovementSlope, TangentHeadingStickAndLimit) {
  Ground q;
  PlayerMovement m(q);
  q.surface = normalized(Vec3{.35f, .8f, .48f});
  m.move(.6f, .8f, false, false, .5f);
  EXPECT_NEAR(magnitude(m.velocity), 6, .001);
  EXPECT_NEAR(dot(m.velocity, q.surface), 0, .001);
  EXPECT_GT(
      dot(normalized(Vec3{m.velocity.x, 0, m.velocity.z}), Vec3{.6f, 0, .8f}),
      .999f);
  q.surface = up;
  m.move(0, 0, false, false, .5f);
  EXPECT_FLOAT_EQ(m.velocity.y, -2);
  q.surface = right;
  m.teleport({});
  EXPECT_FALSE(m.grounded);
}
TEST(ServerMovementSystem, HeldBatchedJumpTimeoutRemovalAndDeath) {
  Ground q;
  PlayerMovement m(q);
  MovementSystem sys;
  MovementActor a{7, &m};
  MovementInputActor input{7, &m};
  std::span actors(&a, 1);
  sys.receive(a, {1, 0, true}, true, 0);
  sys.receive(a, {0, 1, true}, false, .01f);
  sys.update(std::span(&input, 1), .02f);
  EXPECT_TRUE(m.jump_requested);
  EXPECT_EQ(m.input.z, 1);
  m.update(.01f);
  sys.update(std::span(&input, 1), .03f);
  EXPECT_FALSE(m.jump_requested);
  EXPECT_TRUE(m.sprint_requested);
  sys.update(std::span(&input, 1), .22f);
  EXPECT_EQ(m.input.z, 0);
  EXPECT_FALSE(m.sprint_requested);
  sys.seed(7, {1, 0, true}, .3f);
  a.dead = true;
  input.dead = true;
  sys.update(std::span(&input, 1), .31f);
  EXPECT_EQ(m.input.x, 0);
  sys.update({}, .32f);
  EXPECT_FALSE(sys.tracked(7, .32f));
}
TEST(ServerMovementSystem, RecoveryBeforeFullAndSettled) {
  Ground q;
  PlayerMovement m(q);
  MovementSystem sys;
  MovementActor a{3, &m, false, true, true, true, false};
  m.position.y = -21;
  std::span actors(&a, 1);
  EXPECT_EQ(sys.late(actors).size(), 1u);
  EXPECT_EQ(m.position.y, -21);
  sys.spawn = Vec3{1, 2, 3};
  std::vector<MovementEmission> reusable_events;
  sys.late(actors, reusable_events);
  const auto &events = reusable_events;
  ASSERT_EQ(events.size(), 2u);
  EXPECT_TRUE(events[0].force_send);
  EXPECT_EQ(events[1].kind, MovementEmission::Kind::full_tick_position);
  EXPECT_EQ(m.position.y, 2);
  sys.seed(3, {}, 0);
  m.velocity = {};
  m.grounded = true;
  a.prewarmed = true;
  auto settled = sys.late(actors);
  ASSERT_EQ(settled.size(), 1u);
  EXPECT_TRUE(settled[0].force_send);
  EXPECT_TRUE(sys.late(actors).empty());
}
} // namespace
TEST(ServerMovementSystem, InvalidDuplicateAndExternalSpawnKeepBakedValues) {
  MovementSystem system;
  EXPECT_FALSE(system.bake_spawn({}, 10, 1, true));
  EXPECT_FALSE(system.spawn);
  ASSERT_TRUE(system.bake_spawn({8, 7, 6}, -55, 1, true));
  EXPECT_FALSE(system.bake_spawn({}, -20, 2, true));
  EXPECT_FALSE(system.bake_spawn({}, -20, 1, false));
  EXPECT_EQ(system.spawn->y, 7);
  EXPECT_EQ(system.fall_threshold, -55);
  system.apply_coordinate_origin({0, 100, 0});
  EXPECT_EQ(system.spawn->y, 107);
  EXPECT_EQ(system.fall_threshold, 45);
}

TEST(PlayerMovementSlope, GroundStickAgainstSlopeProducesNoDownhillSlide) {
  Ground q;
  q.surface = {0, .8660254f, -.5f};
  q.obstacle = Hit{{1}, {}, q.surface, .03f, 0};
  PlayerMovement m(q);
  m.move(0, 0, false, false, .03f);
  EXPECT_EQ(m.position.z, 0);
  EXPECT_EQ(m.position.y, 0);
  EXPECT_EQ(m.velocity.y, 0);
}
TEST(PlayerMovementGroundRecovery, RejectsRemoteFloorAndLimitsDodgeAtWall) {
  Ground q;
  PlayerMovement m(q);
  m.position.y = 10;
  EXPECT_FALSE(m.snap(.25f, 10));
  EXPECT_EQ(m.position.y, 10);
  m.set_velocity({1, 1, 0});
  q.obstacle = Hit{{2}, {}, {-1, 0, 0}, 1.03f, 0};
  EXPECT_NEAR(m.dodge(right, 20), 1.f, .00001f);
  EXPECT_EQ(m.velocity.x, 0);
  EXPECT_EQ(m.velocity.y, 1);
  q.obstacle = Hit{{3}, {}, down, 0, 0};
  m.move(0, 0, false, false, .01f);
  EXPECT_EQ(m.velocity.y, 0);
}
