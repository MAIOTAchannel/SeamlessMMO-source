#pragma once
#include "types.hpp"
#include <optional>
#include <span>

namespace seamless::zone {
// 07 supplies 11 with GatewayConnector.cs:3837-3860 dictionary enumeration:
// active session values followed by player ghost keys, preserving reused slots.
template <class PositionOfLivingEntity>
EntityId nearest_attackable(Vec3 origin, float range,
                            std::span<const EntityId> candidates,
                            PositionOfLivingEntity position_of) {
  float best = std::max(0.f, range);
  best *= best;
  EntityId result{-1};
  for (const EntityId id : candidates) {
    const std::optional<Vec3> position = position_of(id);
    if (!position)
      continue;
    const Vec3 offset = *position - origin;
    const float squared = dot(offset, offset);
    if (squared <= best) {
      best = squared;
      result = id;
    }
  }
  return result;
}
} // namespace seamless::zone

namespace seamless::zone {
enum class EnemyGraph { none, slime, archer, guardian, fallback };
enum class EnemyBranch {
  dead,
  fallen,
  returning,
  melee,
  ranged,
  chase,
  acquire,
  wander
};
enum class BranchStatus {
  uninitialized,
  running,
  success,
  failure,
  waiting,
  interrupted
};

class EnemyGraphRunner {
public:
  explicit EnemyGraphRunner(EnemyGraph graph) : graph_(graph) {}
  std::optional<EnemyBranch> active() const { return active_; }

  const std::array<BranchStatus, 7> &node_states() const {
    return node_states_;
  }
  // The four serialized graphs contain only synchronous leaves or Running
  // actions. Start calls OnUpdate, then the package queues Running for update.
  template <class Eligible, class Update, class Started, class Ended>
  void tick(int frame, Eligible eligible, Update update, Started started,
            Ended ended) {
    if (graph_ == EnemyGraph::none)
      return;
    const EnemyBranch attack =
        graph_ == EnemyGraph::archer || graph_ == EnemyGraph::fallback
            ? EnemyBranch::ranged
            : EnemyBranch::melee;
    const std::array priorities{EnemyBranch::dead,      EnemyBranch::fallen,
                                EnemyBranch::returning, attack,
                                EnemyBranch::chase,     EnemyBranch::acquire,
                                EnemyBranch::wander};
    if (terminal_selected_) {
      if (defer_ != frame) {
        active_.reset();
        terminal_selected_ = false;
        defer_ = frame;
      }
      return;
    }
    if (defer_ != frame) {
      for (const auto branch : priorities) {
        if (active_ == branch)
          break;
        if (!eligible(branch))
          continue;
        started(branch);
        const auto status = update(branch);
        save_status(branch, status);
        if (status == BranchStatus::running) {
          if (active_) {
            save_status(*active_, BranchStatus::interrupted);
            ended(*active_);
          }
          active_ = branch;
          break;
        }
        ended(branch);
        defer_ = frame;
        if (status == BranchStatus::success)
          break;
      }
    }
    if (active_) {
      auto status = update(*active_);
      save_status(*active_, status);
      if (status == BranchStatus::running)
        return;
      ended(*active_);
      if (defer_ == frame) {
        terminal_selected_ = true;
        return;
      }
      active_.reset();
      defer_ = frame;
    }
  }

private:
  std::array<BranchStatus, 7> node_states_{};
  void save_status(EnemyBranch branch, BranchStatus status) {
    auto index = static_cast<unsigned>(branch);
    node_states_[index >= 4 ? index - 1 : index] = status;
  }
  EnemyGraph graph_;
  std::optional<EnemyBranch> active_;
  bool terminal_selected_{};
  int defer_{-1};
};
} // namespace seamless::zone

#include "frame_time.hpp"
#include "guardian_ai.hpp"
#include "player_movement.hpp"
#include "random.hpp"
#include <functional>
#include <vector>

namespace seamless::zone {
enum class EnemyController { melee, ranged, trail_guardian };
enum class EnemyState { wander, chase, attack, returning, dead };
struct EnemyTuning {
  float move_speed{2}, chase_multiplier{1.5f}, wander_radius{6},
      min_retarget{2}, max_retarget{5};
  float arrival{.5f}, detection{12}, deaggro{18}, leash{25}, range{2},
      cooldown{1.5f}, recovery{}, windup{.4f}, half_angle{60}, fall_y{-10};
  unsigned ground_mask{~0u};
  int damage{5};
  std::string projectile_key{"Entity/Arrow"};
};
struct EnemyRuntimeTuning {
  int max_health{-1}, damage{-1}, experience{-1};
  float speed{-1}, detection{-1}, cooldown{-1}, respawn{-1};
  void clamp_values() {
    max_health = std::clamp(max_health, -1, 1000000);
    damage = std::clamp(damage, -1, 1000000);
    experience = std::clamp(experience, -1, 1000000);
    speed = clamp(speed, -1.f, 1000.f);
    detection = clamp(detection, -1.f, 10000.f);
    cooldown = clamp(cooldown, -1.f, 300.f);
    respawn = clamp(respawn, -1.f, 86400.f);
  }
};
struct EnemyTarget {
  Vec3 position;
  bool dead;
};
struct EnemyInputs {
  FrameTime clock;
  std::span<const EntityId> players;
  std::function<std::optional<EnemyTarget>(EntityId)> lookup;
};
enum class EnemyEventKind {
  start,
  end,
  attack,
  impact,
  telegraph,
  release,
  cancel
};
struct EnemyEvent {
  EnemyEventKind kind;
  EnemyBranch branch;
  EntityId target;
  Vec3 direction;
  std::optional<GuardianAction> action;
  int damage;
};
class EnemyBrain {
public:
  EnemyBrain(EnemyGraph graph, EnemyController controller,
             PlayerMovement &movement, const PhysicsQueries &physics,
             Random &random)
      : controller_(controller), runner_(graph), movement_(movement),
        physics_(physics), random_(random) {
    if (controller == EnemyController::trail_guardian)
      generation = std::bit_cast<int>(++next_guardian_generation_);
  }
  EnemyTuning tuning;
  EnemyRuntimeTuning admin;
  void apply_admin(EnemyRuntimeTuning value, EntityHealth *health,
                   int definition_max) {
    value.clamp_values();
    admin = value;
    if (health) {
      const int max_hp =
          admin.max_health >= 1 ? admin.max_health : definition_max;
      health->initialize(max_hp, std::min(health->current, max_hp));
    }
    applied_speed = std::numeric_limits<float>::quiet_NaN();
    speed(false);
  }
  EnemyState state{EnemyState::wander};
  EntityId id{-1}, target{-1};
  std::string boot;
  int generation{};
  Vec3 anchor{}, wander_target{};
  float next_search{}, next_retarget{}, next_attack{}, attack_release{};
  float applied_speed{std::numeric_limits<float>::quiet_NaN()};
  bool windup{}, pending{};
  GuardianAI guardian;
  std::vector<EnemyEvent> events;
  void configure(float time, const EntityHealth *health = nullptr) {
    if (health && health->fenced())
      return;
    anchor = movement_.position;
    applied_speed = std::numeric_limits<float>::quiet_NaN();
    speed(false);
    pick(time);
  }
  std::optional<EnemyBranch> active() const { return runner_.active(); }
  bool is_guardian() const { return controller_ == EnemyController::trail_guardian; }
  const auto &node_states() const { return runner_.node_states(); }
  void start_pending_death() {
    pending = true;
    stop();
    target = {-1};
    windup = false;
  }
  struct DeathReceipt {
    EntityId entity, killer;
    std::string definition_id;
    int experience, guardian_generation;
    bool report_reward;
  };
  std::optional<DeathReceipt> finish_death(EntityId killer,
                                           std::string definition_id,
                                           int experience,
                                           bool suppress_reward) {
    if (state == EnemyState::dead && !pending)
      return {};
    const bool report = !pending && !suppress_reward && !definition_id.empty();
    die();
    return DeathReceipt{
        id,
        killer,
        std::move(definition_id),
        admin.experience >= 0 ? admin.experience : experience,
        controller_ == EnemyController::trail_guardian ? generation : 0,
        report};
  }
  void die() {
    pending = false;
    state = EnemyState::dead;
    cancel();
    stop();
    target = {-1};
    windup = false;
  }
  void cancel() {
    if (auto action = guardian.cancel())
      emit(EnemyEventKind::cancel, EnemyBranch::melee, action);
    windup = false;
  }
  void tick(const EnemyInputs &in) {
    if (pending)
      return;
    runner_.tick(
        static_cast<int>(in.clock.frame),
        [&](EnemyBranch b) { return eligible(b, in); },
        [&](EnemyBranch b) { return update(b, in); },
        [&](EnemyBranch b) { emit(EnemyEventKind::start, b); },
        [&](EnemyBranch b) {
          if (b == EnemyBranch::melee || b == EnemyBranch::ranged)
            cancel();
          emit(EnemyEventKind::end, b);
        });
  }

private:
  inline static std::uint32_t next_guardian_generation_{};
  EnemyController controller_;
  EnemyGraphRunner runner_;
  PlayerMovement &movement_;
  const PhysicsQueries &physics_;
  Random &random_;
  Vec3 horizontal(Vec3 p) const {
    p = p - movement_.position;
    p.y = 0;
    return p;
  }
  void emit(EnemyEventKind kind, EnemyBranch branch,
            std::optional<GuardianAction> action = {}) {
    events.push_back({kind, branch, target, movement_.rotation * forward,
                      std::move(action),
                      admin.damage >= 0 ? admin.damage : tuning.damage});
  }
  void speed(bool chasing) {
    const float walk = admin.speed >= 0 ? admin.speed : tuning.move_speed;
    const float desired = chasing ? walk * tuning.chase_multiplier : walk;
    if (!approximately(desired, applied_speed)) {
      applied_speed = desired;
      movement_.set_move_speed(desired);
    }
  }
  void stop() { movement_.set_input(0, 0, false, false); }
  void move(Vec3 delta, float arrival, bool chasing) {
    speed(chasing);
    const float d = magnitude(delta);
    if (d < arrival) {
      stop();
      return;
    }
    const Vec3 dir = delta / d;
    movement_.set_input(dir.x, dir.z, false, false);
  }
  void face(Vec3 delta, float dt) {
    if (dot(delta, delta) >= .0001f)
      movement_.rotation =
          rotate_towards(movement_.rotation, look_rotation(delta), 720.f * dt);
  }
  void pick(float time) {
    wander_target = anchor;
    for (int i = 0; i < 8; ++i) {
      const auto offset = random_.inside_unit_circle();
      const Vec3 p = anchor + Vec3{offset.x * tuning.wander_radius, 0,
                                   offset.y * tuning.wander_radius};
      if (physics_.ray(p + up * 2.f, down, 8.f,
                       {tuning.ground_mask, {}, false})) {
        wander_target = p;
        break;
      }
    }
    next_retarget =
        time + random_.range(tuning.min_retarget, tuning.max_retarget);
  }
  bool eligible(EnemyBranch b, const EnemyInputs &in) {
    switch (b) {
    case EnemyBranch::dead:
      return state == EnemyState::dead;
    case EnemyBranch::fallen:
      return movement_.position.y < tuning.fall_y;
    case EnemyBranch::returning:
      return state == EnemyState::returning;
    case EnemyBranch::melee:
      return state == EnemyState::attack &&
             controller_ != EnemyController::ranged;
    case EnemyBranch::ranged:
      return state == EnemyState::attack &&
             controller_ == EnemyController::ranged;
    case EnemyBranch::chase:
      return state == EnemyState::chase;
    case EnemyBranch::wander:
      return state == EnemyState::wander;
    case EnemyBranch::acquire:
      if (state != EnemyState::wander)
        return false;
      if (target.value >= 0 && in.lookup(target))
        return true;
      if (in.clock.unscaled_time < next_search)
        return false;
      next_search = in.clock.unscaled_time + .25f;
      target = nearest_attackable(
          movement_.position,
          admin.detection >= 0 ? admin.detection : tuning.detection, in.players,
          [&](EntityId e) -> std::optional<Vec3> {
            auto t = in.lookup(e);
            if (t && !t->dead)
              return t->position;
            return {};
          });
      return target.value >= 0;
    }
    return false;
  }
  BranchStatus update(EnemyBranch b, const EnemyInputs &in) {
    using enum BranchStatus;
    const auto t = in.clock;
    if (b == EnemyBranch::acquire) {
      if (state != EnemyState::wander || target.value < 0)
        return failure;
      state = EnemyState::chase;
      return success;
    }
    if (!eligible(b, in))
      return failure;
    if (b == EnemyBranch::dead) {
      stop();
      return running;
    }
    if (b == EnemyBranch::wander) {
      if (magnitude(horizontal(wander_target)) < tuning.arrival ||
          t.time >= next_retarget)
        pick(t.time);
      move(horizontal(wander_target), tuning.arrival, false);
      return running;
    }
    if (b == EnemyBranch::fallen || b == EnemyBranch::returning) {
      auto delta = horizontal(anchor);
      if (b == EnemyBranch::fallen)
        movement_.teleport(anchor);
      else if (magnitude(delta) >= tuning.arrival) {
        face(delta, t.delta);
        move(delta, tuning.arrival, true);
        return running;
      }
      state = EnemyState::wander;
      target = {-1};
      windup = false;
      pick(t.time);
      return success;
    }
    const bool boss = controller_ == EnemyController::trail_guardian &&
                      b == EnemyBranch::melee;
    if (boss && guardian.recovering(t.unscaled_time)) {
      stop();
      return running;
    }
    const auto victim = target.value >= 0 ? in.lookup(target) : std::nullopt;
    const Vec3 to_anchor = horizontal(anchor);
    const bool beyond = dot(to_anchor, to_anchor) > tuning.leash * tuning.leash;
    if (!victim || victim->dead || beyond ||
        (b == EnemyBranch::chase &&
         magnitude(horizontal(victim->position)) > tuning.deaggro)) {
      cancel();
      state = EnemyState::returning;
      target = {-1};
      return success;
    }
    const Vec3 delta = horizontal(victim->position);
    const float distance = magnitude(delta);
    if (b == EnemyBranch::chase) {
      if (distance <= tuning.range) {
        state = EnemyState::attack;
        windup = false;
        stop();
        return success;
      }
      face(delta, t.delta);
      move(delta, tuning.range * .9f, true);
      return running;
    }
    if ((!boss || !guardian.active) && distance > tuning.range) {
      windup = false;
      state = EnemyState::chase;
      return success;
    }
    stop();
    if (!boss || !guardian.active)
      face(delta, t.delta);
    if (boss) {
      if (!guardian.active) {
        if (!guardian.start(t.unscaled_time, tuning.windup, id, boot,
                            generation, movement_.position,
                            movement_.rotation * forward, tuning.range,
                            tuning.half_angle)) {
          state = EnemyState::chase;
          return success;
        }
        emit(EnemyEventKind::telegraph, b, guardian.active);
        return running;
      }
      if (auto action = guardian.release(t.unscaled_time, tuning.cooldown,
                                         tuning.recovery)) {
        if (within_melee_arc(action->origin, action->direction,
                             victim->position, action->range,
                             action->half_angle))
          emit(EnemyEventKind::impact, b, action);
        emit(EnemyEventKind::release, b, action);
      }
      return running;
    }
    if (t.unscaled_time < next_attack)
      return running;
    if (!windup) {
      windup = true;
      attack_release = t.unscaled_time + tuning.windup;
      emit(EnemyEventKind::attack, b);
    } else if (t.unscaled_time >= attack_release) {
      windup = false;
      next_attack = t.unscaled_time +
                    (admin.cooldown >= 0 ? admin.cooldown : tuning.cooldown);
      const float reach = tuning.range + .5f;
      if (b == EnemyBranch::ranged && tuning.projectile_key.find_first_not_of(
                                          " \t\r\n") == std::string::npos)
        return running;
      if (b == EnemyBranch::ranged ||
          (dot(delta, delta) <= reach * reach &&
           (dot(delta, delta) < .0001f ||
            angle(movement_.rotation * forward, normalized(delta)) <=
                tuning.half_angle))) {
        emit(EnemyEventKind::impact, b);
        if (b == EnemyBranch::ranged)
          events.back().direction = victim->position - movement_.position;
      }
    }
    return running;
  }
};
} // namespace seamless::zone
