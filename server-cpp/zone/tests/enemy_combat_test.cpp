#include <gtest/gtest.h>
#include <seamless/zone/enemy_brain.hpp>
#include <seamless/zone/enemy_field.hpp>
#include <seamless/zone/enemy_spawner.hpp>
#include <seamless/zone/projectile.hpp>
#include <seamless/zone/skill_combat.hpp>
using namespace seamless::zone;
namespace {
struct Floor final : PhysicsQueries {
  mutable int rays{};
  bool ground{true};
  std::optional<Hit> ray(Vec3 p, Vec3, float, QueryFilter) const override {
    ++rays;
    if (!ground)
      return {};
    return Hit{{1}, {p.x, 0, p.z}, up, p.y, 0};
  }
  std::optional<Hit> sweep(Capsule, Vec3, float, QueryFilter) const override {
    return {};
  }
  bool overlaps(Capsule, QueryFilter) const override { return false; }
  size_t sphere_hits(Vec3, float radius, Vec3, float, QueryFilter filter,
                     std::span<Hit> out) const override {
    EXPECT_EQ(radius, .25f);
    EXPECT_FALSE(filter.hit_triggers);
    EXPECT_EQ(out.size(), 8u);
    out[0].shape = {1};
    out[0].distance = .4f;
    out[1].shape = {2};
    out[1].distance = .2f;
    return 2;
  }
  size_t oriented_box_overlaps(Vec3, Vec3, Quat, QueryFilter,
                               std::span<ShapeId>) const override {
    return 0;
  }
};
TEST(ZoneEnemyCombat, FourGraphsTickPositionsAndInterrupt) {
  for (auto graph : {EnemyGraph::slime, EnemyGraph::archer,
                     EnemyGraph::guardian, EnemyGraph::fallback}) {
    Floor floor;
    SeededRandom rng(24);
    PlayerMovement m(floor);
    const auto controller =
        graph == EnemyGraph::guardian ? EnemyController::trail_guardian
        : graph == EnemyGraph::slime  ? EnemyController::melee
                                      : EnemyController::ranged;
    EnemyBrain ai(graph, controller, m, floor, rng);
    ai.configure(0);
    std::array players{EntityId{2}};
    Vec3 pos{0, 0, 20};
    EnemyInputs input{
        {}, players, [&](EntityId) { return EnemyTarget{pos, false}; }};
    auto tick = [&](float seconds) {
      ++input.clock.frame;
      input.clock.time = input.clock.unscaled_time = seconds;
      input.clock.delta = .02f;
      ai.events.clear();
      ai.tick(input);
    };
    tick(0);
    EXPECT_EQ(ai.active(), EnemyBranch::wander);
    pos.z = 1;
    tick(.25f);
    EXPECT_EQ(ai.state, EnemyState::chase);
    EXPECT_EQ(ai.active(), EnemyBranch::wander);
    tick(.26f);
    EXPECT_FALSE(ai.active());
    tick(.27f);
    EXPECT_EQ(ai.state, EnemyState::attack);
    tick(.29f);
    ASSERT_TRUE(ai.active().has_value());
    EXPECT_EQ(ai.active(),
              graph == EnemyGraph::archer || graph == EnemyGraph::fallback
                  ? EnemyBranch::ranged
                  : EnemyBranch::melee);
    EXPECT_TRUE(
        std::any_of(ai.events.begin(), ai.events.end(), [](const auto &e) {
          return e.kind == EnemyEventKind::attack ||
                 e.kind == EnemyEventKind::telegraph;
        }));
    tick(.70f);
    EXPECT_TRUE(
        std::any_of(ai.events.begin(), ai.events.end(), [](const auto &e) {
          return e.kind == EnemyEventKind::impact;
        }));
    ai.die();
    tick(.72f);
    EXPECT_EQ(ai.active(), EnemyBranch::dead);
  }
}
TEST(ZoneEnemyCombat, SpawnRetryAndRespawn) {
  Floor f;
  SeededRandom r(1);
  EnemySpawner s;
  s.max_alive = 1;
  s.start(0);
  EXPECT_FALSE(s.update(.49f, true, f, r));
  f.ground = false;
  EXPECT_FALSE(s.update(.5f, true, f, r));
  EXPECT_EQ(f.rays, 12);
  f.ground = true;
  ASSERT_TRUE(s.update(1.5f, true, f, r));
  EXPECT_EQ(s.alive_count(), 1);
  EXPECT_EQ(s.complete(EntityId{7}, true), 1);
  EXPECT_EQ(s.died({7}, 2), 1);
  EXPECT_FALSE(s.update(2.5f, true, f, r));
  EXPECT_TRUE(s.update(3, true, f, r));
}
TEST(ZoneEnemyCombat, ProjectilePassThroughThenConsume) {
  Floor floor;
  Projectile p;
  p.initialize({0, 0, 1});
  std::vector<uint64_t> ids;
  EXPECT_TRUE(p.update(.1f, floor, [&](ShapeId id) {
    ids.push_back(id.value);
    return id.value == 1;
  }));
  EXPECT_EQ(ids, (std::vector<uint64_t>{2, 1}));
  EXPECT_EQ(p.position.z, 0.f);
  EXPECT_EQ(p.remaining_lifetime, 3.f);
}
TEST(ZoneEnemyCombat, ExactDeathAndReservationFence) {
  EntityHealth h;
  h.initialize(30);
  h.faction = CombatFaction::enemy;
  h.reserve = [&](int, EntityId, CombatFaction) {
    return HealthTicket{&h, 12};
  };
  EXPECT_TRUE(h.damage(100, {3}, CombatFaction::player, 0));
  EXPECT_TRUE(h.pending);
  EXPECT_EQ(h.current, 30);
  h.completed_commit({&h, 13}, h.generation, true);
  EXPECT_TRUE(h.pending);
  h.completed_commit({&h, 12}, h.generation, true);
  EXPECT_EQ(h.current, 0);
  EXPECT_FALSE(h.pending);
  ASSERT_EQ(h.events.size(), 4u);
  EXPECT_EQ(h.events[2].kind, HealthEventKind::damaged);
  EXPECT_EQ(h.events[3].kind, HealthEventKind::died);
  h.completed_commit({&h, 12}, h.generation, true);
  EXPECT_EQ(h.events.size(), 4u);
}
TEST(ZoneEnemyCombat, GuardDefenseBarrierAndCounter) {
  PlayerCombatState s;
  s.attack = 10;
  s.guard_end = 5;
  s.counter_end = 1;
  s.barrier_end = 3;
  s.barrier = 4;
  s.defense = 2;
  EXPECT_TRUE(s.incoming(20, 0).countered);
  EXPECT_EQ(s.barrier, 4);
  auto hit = s.incoming(20, 1);
  EXPECT_EQ(hit.absorbed, 4);
  EXPECT_EQ(hit.mitigated, 7);
  EXPECT_EQ(hit.health, 7);
  EXPECT_EQ(s.damage(1.75f, 1), 18);
}
} // namespace

namespace {
struct EffectsActor {
  int healed{}, dealt{}, active{};
  float dashed{};
  std::string action_name;
  std::vector<EntityId> targets;
  std::optional<Vec3> living_position(EntityId) { return Vec3{0, 0, 1}; }
  void heal(int value) { healed += value; }
  void damage(EntityId id, int value) {
    targets.push_back(id);
    dealt += value;
  }
  void dash(float value) { dashed = value; }
  void register_active(EntityId) { ++active; }
  void action(std::string_view name, Vec3) { action_name = name; }
};
TEST(ZoneEnemyCombat, SkillEffectsAndOrderedFallback) {
  PlayerCombatState state;
  EffectsActor actor;
  std::array ids{EntityId{7}, EntityId{3}};
  SkillRequest r;
  auto execute = [&](int kind) {
    r.effect = kind;
    return execute_skill(r, {100}, state, 0, {}, forward, 100, {}, ids, actor);
  };
  EXPECT_EQ(execute(1), "");
  ASSERT_EQ(actor.targets.size(), 1u);
  EXPECT_EQ(actor.targets[0], ids[0]);
  EXPECT_EQ(actor.dealt, 18);
  std::swap(ids[0], ids[1]);
  EXPECT_EQ(execute(1), "");
  EXPECT_EQ(actor.targets.back(), ids[0]);
  r.duration = 5;
  r.percent = .5f;
  EXPECT_EQ(execute(2), "");
  EXPECT_EQ(state.guard_end, 5);
  r.percent = .35f;
  EXPECT_EQ(execute(3), "");
  EXPECT_EQ(actor.healed, 35);
  EXPECT_EQ(execute(4), "");
  EXPECT_EQ(actor.dealt, 56);
  r.percent = 1.5f;
  EXPECT_EQ(execute(5), "");
  EXPECT_EQ(state.damage(1, 0), 15);
  EXPECT_EQ(execute(6), "");
  EXPECT_EQ(state.incoming(30, 1).reflected, 10);
  r.percent = 2;
  EXPECT_EQ(execute(7), "");
  EXPECT_EQ(state.barrier, 20);
  r.percent = .05f;
  EXPECT_EQ(execute(8), "");
  EXPECT_EQ(state.regen(.9f), 0);
  EXPECT_EQ(state.regen(1), 5);
  state.negative = true;
  r.percent = 0;
  EXPECT_EQ(execute(9), "");
  EXPECT_FALSE(state.negative);
  EXPECT_EQ(actor.healed, 55);
  EXPECT_EQ(execute(10), "");
  EXPECT_EQ(actor.dashed, 6);
  r.execution = 100;
  EXPECT_EQ(execute(99), "UnknownEffectKind");
  EXPECT_EQ(execute(1), "Duplicate");
  r.range = std::numeric_limits<float>::quiet_NaN();
  EXPECT_EQ(execute(1), "InvalidValue");
}
TEST(ZoneEnemyCombat, WindupIdentityCooldownAndDodge) {
  CombatSystem combat;
  EntityHealth health;
  Floor floor;
  PlayerMovement move(floor);
  EXPECT_FALSE(
      combat.attack_request({1}, 3, true, true, &health, forward, forward, 0));
  ASSERT_TRUE(
      combat.attack_request({1}, 3, true, false, &health, forward, forward, 0));
  int applied{};
  auto valid = [](EntityId, std::uint64_t generation) {
    return generation == 3;
  };
  auto apply = [&](EntityId, Vec3) { ++applied; };
  combat.update(.249f, valid, apply);
  EXPECT_EQ(applied, 0);
  combat.update(.25f, valid, apply);
  EXPECT_EQ(applied, 1);
  ASSERT_TRUE(combat.attack_request({1}, 3, true, false, &health, forward,
                                    forward, .3f));
  ASSERT_TRUE(combat.dodge_request({1}, true, &move, health.dodge_until,
                                   forward, forward, .4f));
  EXPECT_EQ(health.dodge_until, .65f);
  combat.update(1, valid, apply);
  EXPECT_EQ(applied, 1);
  EXPECT_FALSE(combat.dodge_request({1}, true, &move, health.dodge_until,
                                    forward, forward, .8f));
  ASSERT_TRUE(
      combat.attack_request({1}, 4, true, false, &health, forward, forward, 1));
  combat.update(1.3f, valid, apply);
  EXPECT_EQ(applied, 1);
}
TEST(ZoneEnemyCombat, DamageAdmissionRejectionCancellationAndUncertainCommit) {
  EntityHealth h;
  h.initialize(10);
  h.faction = CombatFaction::enemy;
  bool admitted = false;
  h.reserve = [&](int, EntityId, CombatFaction) -> std::optional<HealthTicket> {
    if (!admitted)
      return {};
    return HealthTicket{&h, 3};
  };
  int calls{};
  h.filter = [&](int v, EntityId, CombatFaction) {
    ++calls;
    return v;
  };
  EXPECT_FALSE(h.damage(50, {5}, CombatFaction::player, 0));
  EXPECT_EQ(calls, 0);
  admitted = true;
  EXPECT_TRUE(h.damage(1, {5}, CombatFaction::player, 0));
  EXPECT_TRUE(h.fenced());
  EXPECT_EQ(h.current, 9);
  h.initialize(10);
  EXPECT_EQ(h.current, 9);
  h.settled_cancel({nullptr, 3}, true);
  EXPECT_TRUE(h.fenced());
  h.settled_cancel({&h, 3}, true);
  EXPECT_FALSE(h.fenced());
  EXPECT_TRUE(h.damage(20, {5}, CombatFaction::player, 0));
  h.completed_commit({&h, 3}, h.generation, false);
  h.completed_commit({&h, 3}, h.generation, true);
  EXPECT_TRUE(h.pending);
  EXPECT_EQ(h.current, 9);
}
} // namespace

TEST(ZoneEnemyCombat, SkillPlayerValidationAndExpiredEffects) {
  SkillCombat system;
  PlayerCombatState state;
  EntityHealth health;
  EffectsActor actor;
  SkillPlayer player{{9}, true, true, &health, &state, {}, forward};
  SkillRequest r;
  r.effect = 8;
  r.duration = 2;
  EXPECT_EQ(system.execute(&r, player, 0, {}, {}, actor), "Prewarmed");
  player.prewarmed = false;
  health.set_from_server(0, 100);
  EXPECT_EQ(system.execute(&r, player, 0, {}, {}, actor), "Dead");
  health.set_from_server(10, 100);
  EXPECT_EQ(system.execute(&r, player, 0, {}, {}, actor), "");

  int healed{};
  auto update = [&](float now) {
    system.update(
        now, [&](EntityId) { return player; }, [&](EntityId) { ++healed; });
  };
  update(1);
  EXPECT_EQ(health.current, 15);
  EXPECT_EQ(healed, 1);
  update(2);
  EXPECT_EQ(health.current, 15);
  system.unregister_player(player.id, &state);
  EXPECT_EQ(state.regen_amount, 0);
}
TEST(ZoneEnemyCombat, HealClampDefenseAndDeath) {
  EntityHealth health;
  health.faction = CombatFaction::player;
  health.initialize(100, 50);
  EXPECT_TRUE(health.heal(30));
  EXPECT_EQ(health.current, 80);
  EXPECT_TRUE(health.heal(100));
  EXPECT_EQ(health.current, 100);
  EXPECT_FALSE(health.damage(20, {2}, CombatFaction::player, 0));
  EXPECT_FALSE(health.damage(20, {2}, CombatFaction::neutral, 0));
  EXPECT_TRUE(health.damage(40, {2}, CombatFaction::enemy, 0));
  health.update_max(150);
  EXPECT_EQ(health.current, 110);
  EXPECT_TRUE(health.damage(200, {2}, CombatFaction::enemy, 0));
  EXPECT_FALSE(health.heal(1));
  EXPECT_FALSE(health.damage(1, {2}, CombatFaction::enemy, 0));
  EXPECT_EQ(health.events.back().kind, HealthEventKind::died);
  health.set_from_server(200, 30);
  EXPECT_EQ(health.current, 30);
}
TEST(ZoneEnemyCombat, RejectedFilterAndFailedCommit) {
  EntityHealth h;
  h.faction = CombatFaction::enemy;
  h.initialize(10);
  HealthTicket t{&h, 1};
  h.reserve = [t](int, EntityId, CombatFaction) { return t; };
  h.filter = [](int, EntityId, CombatFaction) -> int { throw 1; };
  EXPECT_THROW(h.damage(6, {3}, CombatFaction::player, 0), int);
  EXPECT_TRUE(h.fenced());
  ASSERT_EQ(h.events.back().kind, HealthEventKind::cancel);
  h.settled_cancel(t, false);
  EXPECT_TRUE(h.fenced());
  h.settled_cancel(t, true);
  h.filter = [](int, EntityId, CombatFaction) { return 0; };
  EXPECT_TRUE(h.damage(6, {3}, CombatFaction::player, 0));
  EXPECT_EQ(h.current, 10);
  h.settled_cancel(t, true);
  h.filter = {};
  ASSERT_TRUE(h.damage(10, {3}, CombatFaction::player, 0));
  auto count = h.events.size();
  h.rejected_commit(t, true);
  EXPECT_EQ(h.events.size(), count);
  EXPECT_TRUE(h.pending);
}
TEST(ZoneEnemyCombat, PerEnemyBlackboardAndMissingGraph) {
  Floor floor;
  SeededRandom random(1);
  PlayerMovement a(floor), b(floor);
  EnemyBrain first(EnemyGraph::slime, EnemyController::melee, a, floor, random);
  EnemyBrain second(EnemyGraph::none, EnemyController::ranged, b, floor,
                    random);
  first.configure(0);
  second.configure(0);
  first.target = {31};
  EXPECT_EQ(second.target.value, -1);
  second.tick(
      {{}, {}, [](EntityId) -> std::optional<EnemyTarget> { throw 1; }});
  EXPECT_FALSE(second.active());
  EXPECT_TRUE(second.events.empty());
}
TEST(ZoneEnemyCombat, GuardianLocksPoseAndKeepsRecoveryAcrossCancel) {
  GuardianAI g;
  EXPECT_TRUE(g.start(0, .5f, {2}, "boot", 5, {1, 0, 1}, forward, 3, 60));
  EXPECT_EQ(g.snapshot(.25f)->remaining, .25f);
  EXPECT_FALSE(g.release(.49f, 2, 1));
  ASSERT_TRUE(g.release(.5f, 2, 1));
  EXPECT_TRUE(g.recovering(1));
  EXPECT_FALSE(g.start(1, 0, {2}, "boot", 5, {}, forward, 3, 60));
  ASSERT_TRUE(g.start(2.5f, 1, {2}, "boot", 5, {}, forward, 3, 60));
  ASSERT_TRUE(g.cancel());
  EXPECT_FALSE(g.snapshot(3));
}
TEST(ZoneEnemyCombat, ReactiveFailureAndWrongSubclass) {
  EnemyGraphRunner r(EnemyGraph::slime);
  std::vector<EnemyBranch> entered;
  auto start = [&](EnemyBranch b) { entered.push_back(b); };
  r.tick(
      1, [](EnemyBranch) { return true; },
      [](EnemyBranch b) {
        return b == EnemyBranch::returning ? BranchStatus::running
                                           : BranchStatus::failure;
      },
      start, [](EnemyBranch) {});
  EXPECT_EQ(entered, (std::vector{EnemyBranch::dead, EnemyBranch::fallen,
                                  EnemyBranch::returning}));
  Floor floor;
  SeededRandom random(1);
  PlayerMovement movement(floor);
  EnemyBrain wrong(EnemyGraph::slime, EnemyController::ranged, movement, floor,
                   random);
  wrong.state = EnemyState::attack;
  wrong.tick({{}, {}, [](EntityId) { return std::optional<EnemyTarget>{}; }});
  EXPECT_TRUE(wrong.events.empty());
  EXPECT_FALSE(wrong.active());
}

TEST(ZoneEnemyCombat, FieldPlacementCoordinatesNullAndIdempotence) {
  world_pack p;
  boost::json::object fields;
  fields["placements.Array.size"] = 2;
  for (int i = 0; i < 2; ++i) {
    std::string key = "placements.Array.data[" + std::to_string(i) + "].";
    fields[key + "zoneIntId"] = 1;
    fields[key + "definition"] = nullptr;
  }
  const std::string key = "placements.Array.data[1].";
  fields[key + "definition"] = boost::json::object{{"reference", "d"}};
  fields[key + "label"] = "A";
  fields[key + "position"] = boost::json::array{21, 2, 13};
  fields[key + "maxAlive"] = 2;
  fields[key + "spawnRadius"] = 6;
  p.assets["d"] = boost::json::object{
      {"fields", boost::json::object{{"respawnDelaySec", 12}}}};
  p.assets["layout"] = boost::json::object{{"fields", fields}};
  p.manifest["defaultEnemyLayout"] = "layout";
  EnemyField field;
  field.build(p, {}, 1, {20, 0, 10});
  field.build(p, {}, 1, {});
  ASSERT_EQ(field.placements.size(), 1u);
  const auto &s = field.placements.front().spawner;
  EXPECT_EQ(s.origin.x, 1);
  EXPECT_EQ(s.origin.z, 3);
  EXPECT_EQ(s.respawn_delay, 12);
  EXPECT_TRUE(field.suppresses_legacy_fallback());
}
TEST(ZoneEnemyCombat, ReusedDictionarySlotIsTheFallbackSkillOrder) {
  EntityHealth h[4];
  CombatSystem s;
  s.register_health({4}, h);
  s.register_health({7}, h + 1);
  s.register_health({8}, h + 2);
  s.unregister_health({7});
  s.register_health({2}, h + 3);
  EXPECT_EQ(s.registered_ids(), (std::vector<EntityId>{{4}, {2}, {8}}));
}
TEST(ZoneEnemyCombat, ProjectileAdmissionRejectionAndDurableLethalHit) {
  Floor floor;
  EntityHealth front, back;
  front.faction = back.faction = CombatFaction::enemy;
  front.reserve = [](int, EntityId,
                     CombatFaction) -> std::optional<HealthTicket> {
    return {};
  };
  back.reserve = [&](int, EntityId, CombatFaction) {
    return HealthTicket{&back, 2};
  };
  Projectile p;
  p.launch({}, forward, forward, {1}, CombatFaction::player, 100,
           {{1}, "attacker"});
  EXPECT_TRUE(p.update(.1f, 0, floor, [&](ShapeId id) {
    return Projectile::Target{true, false, {4}, id.value == 2 ? &front : &back};
  }));
  EXPECT_EQ(front.current, 30);
  EXPECT_TRUE(back.pending);
  back.completed_commit({&back, 2}, back.generation, true);
  ASSERT_EQ(back.events.back().kind, HealthEventKind::died);
  EXPECT_EQ(back.events.back().origin.player, "attacker");
}
TEST(ZoneEnemyCombat, KillRewardOnlyForLegacyDeath) {
  Floor f;
  SeededRandom r(1);
  PlayerMovement m(f);
  EnemyBrain b(EnemyGraph::guardian, EnemyController::trail_guardian, m, f, r);
  b.generation = 12;
  auto receipt = b.finish_death({31}, "boss", 8, false);
  ASSERT_TRUE(receipt);
  EXPECT_TRUE(receipt->report_reward);
  EXPECT_EQ(receipt->guardian_generation, 12);
  EXPECT_FALSE(b.finish_death({31}, "boss", 8, false));
  EnemyBrain other(EnemyGraph::guardian, EnemyController::trail_guardian, m, f,
                   r);
  other.start_pending_death();
  auto admitted = other.finish_death({31}, "boss", 8, false);
  ASSERT_TRUE(admitted);
  EXPECT_FALSE(admitted->report_reward);
}
