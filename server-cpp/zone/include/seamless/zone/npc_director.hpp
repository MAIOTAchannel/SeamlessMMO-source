#pragma once
#include "movement_system.hpp"
#include "random.hpp"
#include <seamless/common/dotnet_dictionary.hpp>
#include <functional>

namespace seamless::zone {
struct NpcGroundBounds {
    Vec3 center, size;
    bool enabled{true}, active{true}, trigger{};
};
struct NpcSpawnArea {
    Vec3 center{8, 1.5f, 8};
    float radius{5};
};
struct NpcPose {
    Vec3 position{}, velocity{};
    bool has_movement{}, grounded{};
};
struct NpcFrame {
    std::vector<MovementEmission> movement;
    std::vector<int> unregister_owned;
};
class NpcDirector {
    using Set = common::DotnetHashSet<int, common::DotnetRuntime::unity_mono>;
    common::DotnetDictionary<int, bool, common::DotnetRuntime::unity_mono> managed_;
    Set owned_, settled_;

  public:
    static NpcSpawnArea resolve_spawn_area(std::span<const NpcGroundBounds>, NpcSpawnArea fallback = {});
    static bool should_spawn_legacy(bool field_spawner, bool suppresses_fallback) {
        return !field_spawner && !suppresses_fallback;
    }
    static Vec3 next_legacy_spawn(NpcSpawnArea area, Random &random);
    void spawn_legacy(NpcSpawnArea area, Random &random,
                      const std::function<std::optional<int>(std::string_view, Vec3)> &allocate_and_register,
                      int count = 3);
    void register_managed(int id, bool owned = false);
    void unregister_managed(int id);
    NpcFrame late(const std::function<std::optional<NpcPose>(int)> &lookup);
    std::vector<int> destroy();
};
} // namespace seamless::zone
