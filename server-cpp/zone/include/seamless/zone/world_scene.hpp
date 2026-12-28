#pragma once
#include "physx_scene.hpp"
#include "prefab_catalog.hpp"
#include "shape_ids.hpp"

namespace seamless::zone {
struct SceneRegistration {
    ShapeIdTable ids;
    std::map<std::string, std::size_t> counts;
    std::map<std::string, std::string> registered, skipped;
    // Collider poses relative to the entity root for runtime registrations.
    std::map<std::string, Pose> local_poses;
    std::size_t meshes_cooked{};
    std::optional<std::array<Vec3, 2>> bounds;
    std::string error;
    explicit operator bool() const { return error.empty(); }
};
// Select a single scene GUID. Omission is valid for a pack with at most one scene.
SceneRegistration build_scene(const world_pack &, PhysxScene &, std::string_view scene_guid = {});
SceneRegistration register_prefab(const world_pack &, PhysxScene &, std::string_view key, EntityId, Pose);
// AdminWorldRuntime assigns localScale before registering the entity. Replace the authored root scale.
SceneRegistration register_prefab(const world_pack &, PhysxScene &, std::string_view key, EntityId, Pose, Vec3 root_scale);
bool move_prefab(PhysxScene &, const SceneRegistration &, Pose);
void remove_prefab(PhysxScene &, const SceneRegistration &);
} // namespace seamless::zone
