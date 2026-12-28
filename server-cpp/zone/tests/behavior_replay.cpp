#include <boost/json.hpp>
#include <fstream>
#include <iostream>
#include <iterator>
#include <map>
#include <seamless/zone/enemy_brain.hpp>
#include <seamless/zone/projectile.hpp>
using namespace seamless::zone;
namespace json = boost::json;
namespace {
struct Floor final : PhysicsQueries {
  std::optional<Hit> ray(Vec3 p, Vec3, float, QueryFilter) const override {
    return Hit{{1}, {p.x, 0, p.z}, up, p.y, 0};
  }
  std::optional<Hit> sweep(Capsule, Vec3, float, QueryFilter) const override {
    return {};
  }
  bool overlaps(Capsule, QueryFilter) const override { return false; }
  size_t sphere_hits(Vec3, float, Vec3, float, QueryFilter,
                     std::span<Hit>) const override {
    return 0;
  }
  size_t oriented_box_overlaps(Vec3, Vec3, Quat, QueryFilter,
                               std::span<ShapeId>) const override {
    return 0;
  }
};
Vec3 vec(const json::value &v) {
  auto &a = v.as_array();
  return {a.at(0).to_number<float>(), a.at(1).to_number<float>(),
          a.at(2).to_number<float>()};
}
int branch(std::optional<EnemyBranch> b) {
  if (!b)
    return -1;
  int index = static_cast<int>(*b);
  return index >= 4 ? index - 1 : index;
}
int compare(const json::object &record) {
  const int version = record.at("version").to_number<int>();
  if (version != 1 && version != 2)
    throw std::runtime_error("unsupported version");
  const std::map<std::string, EnemyGraph> graphs{
      {"Enemy01_Slime", EnemyGraph::slime},
      {"Enemy02_Archer", EnemyGraph::archer},
      {"Enemy03_Guardian", EnemyGraph::guardian},
      {"EnemyTrailGuardian", EnemyGraph::guardian},
      {"EnemyDefault", EnemyGraph::fallback}};
  const std::map<std::string, EnemyController> controllers{
      {"melee", EnemyController::melee},
      {"ranged", EnemyController::ranged},
      {"guardian", EnemyController::trail_guardian}};
  Floor floor;
  PlayerMovement movement(floor);
  SeededRandom random(1);
  EnemyBrain brain(
      graphs.at(std::string(record.at("definition").as_string())),
      controllers.at(std::string(record.at("controller").as_string())),
      movement, floor, random);
  auto read = [&](std::string_view k) {
    return record.at(k).to_number<float>();
  };
  auto &t = brain.tuning;
  if (version == 1)
    t.projectile_key.clear();
  else
    t.damage = record.at("damage").to_number<int>();
  t.wander_radius = 0;
  t.min_retarget = t.max_retarget = 3;
  t.move_speed = read("move");
  t.chase_multiplier = read("chase");
  t.arrival = read("arrival");
  t.detection = read("detect");
  t.deaggro = read("deaggro");
  t.leash = read("leash");
  t.range = read("range");
  t.cooldown = read("cooldown");
  t.recovery = read("recovery");
  t.windup = read("windup");
  t.half_angle = read("angle");
  brain.id = {810002};
  brain.configure(read("configured"));
  std::array ids{EntityId{810001}};
  const auto &frames = record.at("frames").as_array();
  if (frames.empty())
    throw std::runtime_error("empty trace");
  std::string previous_phase;
  EntityHealth health;
  health.initialize(30);
  health.faction = CombatFaction::enemy;
  for (const auto &f : frames) {
    FrameTime clock;
    clock.frame = f.at("frame").to_number<unsigned>();
    clock.time = f.at("time").to_number<float>();
    clock.delta = f.at("delta").to_number<float>();
    clock.unscaled_time = f.at("unscaled").to_number<float>();
    const auto pos = vec(f.at("player"));
    brain.events.clear();
    health.events.clear();
    bool killed = false;
    if (version == 2) {
      const std::string phase(f.at("phase").as_string());
      if (phase == "return" && previous_phase != "return")
        movement.position = {0, 0, 3};
      if (distance(movement.position, vec(f.at("before"))) > 1e-5f) {
        std::cerr << "frame " << clock.frame << " differs in initial pose\n";
        return 1;
      }
      previous_phase = phase;
      killed = f.at("kill").as_bool();
      if (killed) {
        health.damage(health.current, {810001}, CombatFaction::player,
                      clock.unscaled_time);
        if (std::any_of(health.events.begin(), health.events.end(),
                        [](const HealthEvent &e) {
                          return e.kind == HealthEventKind::died;
                        }))
          brain.die();
      }
    }
    brain.tick({clock, ids, [&](EntityId) { return EnemyTarget{pos, false}; }});
    auto fail = [&](const char *field) {
      std::cerr << "frame " << clock.frame << " differs in " << field << "\n";
      return 1;
    };
    if (static_cast<int>(brain.state) != f.at("state").to_number<int>())
      return fail("state");
    if (branch(brain.active()) != f.at("active").to_number<int>())
      return fail("active");
    const auto &nodes = f.at("nodes").as_array();
    if (nodes.size() != 7)
      return fail("nodes length");
    for (std::size_t i = 0; i < nodes.size(); ++i)
      if (nodes[i].to_number<int>() != static_cast<int>(brain.node_states()[i]))
        return fail("node status");
    if (brain.target.value != f.at("target").to_number<int>())
      return fail("target");
    if (brain.windup != f.at("windup").as_bool())
      return fail("windup");
    if (distance(brain.anchor, vec(f.at("anchor"))) > 1e-5f ||
        distance(brain.wander_target, vec(f.at("wander"))) > 1e-5f)
      return fail("anchor/wander");
    for (auto [key, value] : {std::pair{"ready", brain.next_attack},
                              {"release", brain.attack_release},
                              {"speed", brain.applied_speed},
                              {"search", brain.next_search},
                              {"retarget", brain.next_retarget}})
      if (std::abs(f.at(key).to_number<float>() - value) > 1e-5f)
        return fail(key);
    if (version == 2) {
      if (distance(movement.input, vec(f.at("input"))) > 1e-5f)
        return fail("movement input");
      movement.position = movement.position +
                          movement.input * (brain.applied_speed * clock.delta);
      if (distance(movement.position, vec(f.at("after"))) > 1e-5f)
        return fail("final pose");
    }
    json::array notices;
    for (const auto &event : health.events)
      if (event.kind == HealthEventKind::damaged)
        notices.emplace_back("damaged");
    int victim_damage = 0;
    std::size_t spawned = 0;
    for (const auto &e : brain.events) {
      switch (e.kind) {
      case EnemyEventKind::impact:
        if (version == 2 && e.branch == EnemyBranch::ranged) {
          const auto &arrows = f.at("arrows").as_array();
          if (spawned >= arrows.size())
            return fail("missing registered projectile");
          const auto &arrow = arrows.at(spawned++);
          Projectile projectile;
          projectile.launch(vec(f.at("before")), e.direction,
                            movement.rotation * forward, brain.id,
                            CombatFaction::enemy, e.damage);
          if (arrow.at("owner").to_number<int>() != projectile.owner.value ||
              arrow.at("damage").to_number<int>() != projectile.damage ||
              distance(projectile.position, vec(arrow.at("position"))) >
                  1e-5f ||
              distance(projectile.velocity(), vec(arrow.at("velocity"))) >
                  1e-5f)
            return fail("projectile");
        } else
          victim_damage += e.damage;
        break;
      case EnemyEventKind::attack:
        notices.emplace_back("attack");
        break;
      case EnemyEventKind::telegraph:
        notices.emplace_back("telegraph");
        break;
      case EnemyEventKind::release:
        notices.emplace_back("release");
        break;
      case EnemyEventKind::cancel:
        notices.emplace_back("cancel");
        break;
      default:
        break;
      }
    }
    for (const auto &event : health.events)
      if (event.kind == HealthEventKind::died)
        notices.emplace_back("died");
    if (version == 2 &&
        (spawned != f.at("arrows").as_array().size() ||
         victim_damage != f.at("victimDamage").to_number<int>()))
      return fail("impact");
    if (notices != f.at("notifications").as_array())
      return fail("notifications");
  }
  if (version == 2 &&
      (!frames.back().at("kill").as_bool() || brain.state != EnemyState::dead))
    throw std::runtime_error("incomplete scenario");
  std::cout << frames.size() << " frames matched\n";
  return 0;
}
} // namespace
int main(int argc, char **argv) {
  if (argc != 2)
    return 2;
  try {
    std::ifstream file(argv[1]);
    if (!file)
      throw std::runtime_error("cannot open recording");
    std::string data(std::istreambuf_iterator<char>{file}, {});
    return compare(json::parse(data).as_object());
  } catch (const std::exception &e) {
    std::cerr << e.what() << "\n";
    return 2;
  }
}
