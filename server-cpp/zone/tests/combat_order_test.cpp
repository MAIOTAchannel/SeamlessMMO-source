#include <array>
#include <optional>
#include <seamless/zone/combat_system.hpp>
#include <seamless/zone/enemy_brain.hpp>
#include <vector>

int main() {
  using namespace seamless::zone;
  std::array<EntityId, 2> ids{EntityId{7}, EntityId{3}};
  auto position = [](EntityId) { return std::optional<Vec3>{{0, 0, 1}}; };
  for (int trial = 0; trial < 2; ++trial) {
    if (nearest_attackable({}, 1.f, ids, position) != ids.back())
      return 1;
    std::vector<EntityId> hits;
    apply_melee({9}, {}, {0, 0, 1}, 1.f, 0.f, ids, position,
                [&](EntityId id) { hits.push_back(id); });
    if (hits != std::vector<EntityId>(ids.begin(), ids.end()))
      return 2;
    std::swap(ids[0], ids[1]);
  }
}
