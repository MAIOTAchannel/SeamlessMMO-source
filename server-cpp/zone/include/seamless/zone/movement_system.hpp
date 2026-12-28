#pragma once
#include "player_movement.hpp"
#include <cstdint>
#include <span>
#include <string>
#include <unordered_map>
#include <vector>

namespace seamless::zone {
struct MovementInputActor {
  int entity;
  PlayerMovement *movement;
  bool dead{};
};
struct MovementActor {
  int entity;
  PlayerMovement *movement;
  bool dead{}, active_player{}, full_target{}, current_session{}, prewarmed{};
  std::string player_id{}, session_id{};
};
struct MovementEmission {
  enum class Kind { update, full_tick_position };
  Kind kind;
  int entity;
  Vec3 position, velocity;
  bool force_send{};
  std::string player_id{}, session_id{};
};
class MovementSystem {
public:
  struct Held {
    float x{}, z{};
    bool sprint{};
  };
  void receive(MovementActor actor, Held value, bool jump, float now);
  void seed(int entity, Held value, float now);
  std::optional<Held> tracked(int entity, float now) const;
  void update(std::span<const MovementInputActor> actors, float now);
  void late(std::span<const MovementActor> actors, std::vector<MovementEmission> &out);
  std::vector<MovementEmission> late(std::span<const MovementActor> actors);
  // Import a referenced spawn marker before runtime origin translation.
  bool bake_spawn(Vec3 position, float threshold, size_t scene_marker_count,
                  bool reference_in_scene, bool contains_system = false);
  void apply_coordinate_origin(Vec3 translation);
  std::optional<Vec3> spawn;
  float fall_threshold{-20};

private:
  Vec3 translation_{};
  struct State {
    Held held;
    float received;
    bool zero;
    std::uint64_t input_epoch{}, publish_epoch{};
    // Set by seed(): input carried over a zone transfer. It stays held a little longer than a normal
    // input because the client's own input only reaches this zone once the Gateway switches routes.
    bool seeded{};
  };
  std::unordered_map<int, State> states_;
  std::uint64_t input_epoch_{}, publish_epoch_{};
};
} // namespace seamless::zone
