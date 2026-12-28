#include "seamless/zone/player_movement.hpp"

namespace seamless::zone {
namespace {
Vec3 plane(Vec3 v, Vec3 n) {
  float d = dot(n, n);
  if (d < std::numeric_limits<float>::denorm_min())
    return v;
  float p = dot(v, n);
  return {v.x - n.x * p / d, v.y - n.y * p / d, v.z - n.z * p / d};
}
Vec3 slope_velocity(Vec3 v, Vec3 n) {
  Vec3 planar{v.x, 0, v.z};
  float speed = magnitude(planar);
  if (speed <= .0001f)
    return {};
  if (n.y <= .0001f)
    return plane(v, n);
  planar.y = -dot(planar, n) / n.y;
  return normalized(planar) *
         (abs(dot(normalized(v), n)) <= .001f ? magnitude(v) : speed);
}
} // namespace
Capsule PlayerMovement::capsule(Vec3 at) const {
  auto &c = config;
  Vec3 center = at + rotation * scale(c.center, c.lossy_scale);
  Vec3 s{abs(c.lossy_scale.x), abs(c.lossy_scale.y), abs(c.lossy_scale.z)};
  Vec3 axis = rotation * (c.axis == 0 ? right : c.axis == 2 ? forward : up);
  float height = c.height * (c.axis == 0 ? s.x : c.axis == 2 ? s.z : s.y);
  float r = c.radius * (c.axis == 0   ? max(s.y, s.z)
                        : c.axis == 2 ? max(s.x, s.y)
                                      : max(s.x, s.z));
  auto segment = axis * max(height * .5f - r, 0.f);
  return {center + segment, center - segment, r};
}
bool PlayerMovement::snap(float distance, std::optional<float> reference) {
  if (reference &&
      (!std::isfinite(*reference) || !std::isfinite(distance) || distance <= 0))
    return false;
  auto c = capsule(position);
  float top = max(c.end_a.y, c.end_b.y) + c.radius,
        bottom = min(c.end_a.y, c.end_b.y) - c.radius;
  float padding = max(distance, 0.f);
  Vec3 origin{(c.end_a.x + c.end_b.x) * .5f, top + padding,
              (c.end_a.z + c.end_b.z) * .5f};
  float length = (top - bottom) + padding * 2;
  if (reference) {
    origin.y = bottom + *reference - position.y + padding;
    length = padding * 2;
    if (!std::isfinite(origin.x) || !std::isfinite(origin.y) ||
        !std::isfinite(origin.z) || !std::isfinite(length) ||
        !std::isfinite(c.radius) || c.radius <= 0)
      return false;
  }
  auto hit = physics_.ray(origin, down, length, config.filter);
  if (!hit || angle(hit->normal, up) > config.slope)
    return false;
  float correction = hit->point.y + config.skin - bottom;
  if (reference && abs(position.y + correction - *reference) > padding)
    return false;
  position = position + up * correction;
  velocity.y = config.stick;
  grounded = true;
  normal = hit->normal;
  return true;
}
void PlayerMovement::update_ground() {
  grounded = false;
  normal = up;
  if (velocity.y > 0)
    return;
  auto c = capsule(position);
  auto hit = physics_.sweep(c, down, config.probe + config.skin, config.filter);
  if (!hit) {
    if (physics_.overlaps(c, config.filter))
      snap();
  } else if (angle(hit->normal, up) <= config.slope) {
    normal = hit->normal;
    grounded = true;
  }
}
Vec3 PlayerMovement::slide(Vec3 at, Vec3 movement) {
  if (dot(movement, movement) <= .000001f)
    return at;
  for (int i = 0; i < config.slides; ++i) {
    float length = magnitude(movement);
    if (length <= .0001f)
      break;
    auto dir = movement / length;
    auto hit =
        physics_.sweep(capsule(at), dir, length + config.skin, config.filter);
    if (!hit)
      return at + movement;
    float step = max(hit->distance - config.skin, 0.f);
    at = at + dir * step;
    auto n = hit->normal;
    if ((n.y < -.1f && velocity.y > 0) || (n.y > .1f && velocity.y < 0))
      velocity.y = 0;
    auto rest = dir * max(length - step, 0.f);
    movement =
        angle(n, up) <= config.slope ? slope_velocity(rest, n) : plane(rest, n);
  }
  return at;
}
Vec3 PlayerMovement::prepare_input(float x, float z) {
  Vec3 v{x, 0, z};
  if (dot(v, v) > 1)
    v = normalized(v);
  if (dot(v, v) > .0001f)
    last_input = normalized(v);
  return v;
}
void PlayerMovement::set_input(float x, float z, bool jump, bool sprint) {
  input = prepare_input(x, z);
  jump_requested |= jump;
  sprint_requested = sprint;
}
void PlayerMovement::move(float x, float z, bool jump, bool sprint, float dt) {
  simulate(prepare_input(x, z), jump, sprint, dt);
}
void PlayerMovement::simulate(Vec3 wish, bool jump, bool sprint, float dt) {
  jump_consumed = false;
  if (dt <= 0)
    return;
  update_ground();
  buffer_remaining = jump ? config.buffer : max(buffer_remaining - dt, 0.f);
  coyote_remaining = grounded ? config.coyote : max(coyote_remaining - dt, 0.f);
  jump_consumed =
      (jump || buffer_remaining > 0) && (grounded || coyote_remaining > 0);
  if (jump_consumed)
    buffer_remaining = coyote_remaining = 0;
  auto target = wish * (sprint ? config.sprint_speed : config.move_speed);
  auto diff = target - horizontal;
  float delta = (dot(target, target) > .0001f ? config.acceleration
                                              : config.deceleration) *
                dt;
  float sq = dot(diff, diff);
  horizontal = sq == 0 || (delta >= 0 && sq <= delta * delta)
                   ? target
                   : horizontal + diff / sqrt(sq) * delta;
  velocity.x = horizontal.x;
  velocity.z = horizontal.z;
  if (!grounded)
    velocity.y += config.gravity * dt;
  else if (jump_consumed) {
    velocity.y = config.jump_speed;
    grounded = false;
    normal = up;
  } else if (dot(horizontal, horizontal) > .0001f && angle(normal, up) > .1f)
    velocity = slope_velocity(horizontal, normal);
  else
    velocity.y = config.stick;
  auto movement = velocity * dt;
  if (dot(movement, movement) > .000001f) {
    position = slide(position, movement);
    update_ground();
  }
}
void PlayerMovement::update(float dt) {
  jump_consumed = false;
  if (!paused) {
    bool settled = grounded && dot(velocity, velocity) < .0001f &&
                   input.x == 0 && input.z == 0 && !jump_requested &&
                   !(buffer_remaining > 0);
    if (!settled || ++idle_frames >= 4) {
      idle_frames = 0;
      simulate(input, jump_requested, sprint_requested, dt);
    }
  }
  input = {};
  jump_requested = sprint_requested = false;
}
void PlayerMovement::pause(bool value) {
  if (paused && !value)
    idle_frames = 3;
  paused = value;
  input = {};
  jump_requested = sprint_requested = false;
  buffer_remaining = coyote_remaining = 0;
}
void PlayerMovement::teleport(Vec3 target, bool preserve_horizontal) {
  position = target;
  input = {};
  if (!preserve_horizontal)
    horizontal = {};
  velocity = horizontal;
  jump_requested = sprint_requested = false;
  buffer_remaining = coyote_remaining = 0;
  update_ground();
  if (grounded && velocity.y > config.stick)
    velocity.y = config.stick;
}
void PlayerMovement::set_velocity(Vec3 v) {
  velocity = v;
  horizontal = {v.x, 0, v.z};
  if (grounded && v.y <= 0)
    velocity.y = min(v.y, config.stick);
}
Vec3 PlayerMovement::latest_input_or_forward() const {
  if (dot(last_input, last_input) > .0001f)
    return normalized(last_input);
  auto v = rotation * forward;
  v.y = 0;
  return dot(v, v) > .0001f ? normalized(v) : forward;
}
float PlayerMovement::dodge(Vec3 v, float length) {
  v.y = 0;
  length = std::isfinite(length) ? clamp(length, 0.f, 12.f) : 0.f;
  if (dot(v, v) <= .0001f || length <= 0)
    return 0;
  auto before = position;
  position = slide(position, normalized(v) * length);
  horizontal = {};
  velocity.x = velocity.z = 0;
  update_ground();
  return distance(before, position);
}
} // namespace seamless::zone
