#pragma once
#include "physics_queries.hpp"
#include <memory>
#include <vector>
#include <variant>

namespace seamless::zone {
struct Pose {
    Vec3 position{};
    Quat rotation{};
};
struct Box {
    Vec3 half_extents;
};
struct Sphere {
    float radius;
};
struct LocalCapsule {
    float radius, segment_half_length;
    unsigned axis{1};
};
struct CookingRecipe {
    bool clean{true}, weld{true};
    bool fast_midphase{true}, favor_simulation{true};
    float weld_tolerance{0.0001f};
};
struct Mesh {
    std::vector<Vec3> vertices;
    std::vector<std::uint32_t> triangles;
    bool convex{};
    CookingRecipe recipe{};
};
struct Heightfield {
    static constexpr float height_intervals = 32766.f;
    static float sample_code(float h) { return std::round(h * height_intervals); }
    unsigned resolution;
    Vec3 size;
    std::vector<float> heights;                  // Unity order [z,x], normalized.
    std::vector<unsigned char> holes, diagonals; // Per cell, [z,x].
};
struct MeshInstance {
    std::shared_ptr<const Mesh> asset;
    std::array<Vec3, 3> columns;
};
struct Collider {
    ShapeId id;
    Pose pose;
    Vec3 scale{1, 1, 1};
    unsigned layer{};
    bool trigger{}, enabled{true};
    std::variant<Box, Sphere, LocalCapsule, Mesh, Heightfield, MeshInstance> geometry;
    float contact_offset{.01f};
    bool terrain_mesh{}; // TerrainCollider represented by triangles under shear/reflection.
};
class PhysxScene final : public PhysicsQueries {
  public:
    PhysxScene();
    ~PhysxScene() override;
    bool add(const Collider &);
    std::size_t mesh_cooks() const;
    std::optional<std::array<Vec3, 2>> bounds(ShapeId) const;
    bool set_enabled(ShapeId, bool);
    bool remove(ShapeId);
    bool stage_pose(ShapeId, Pose);
    bool stage_poses(std::span<const std::pair<ShapeId, Pose>> changes);
    void sync_transforms();
    void fixed_boundary() { sync_transforms(); }
    std::optional<Hit> ray(Vec3, Vec3, float, QueryFilter) const override;
    std::optional<Hit> sweep(Capsule, Vec3, float, QueryFilter) const override;
    bool overlaps(Capsule, QueryFilter) const override;
    std::size_t sphere_hits(Vec3, float, Vec3, float, QueryFilter, std::span<Hit>) const override;
    std::size_t oriented_box_overlaps(Vec3, Vec3, Quat, QueryFilter, std::span<ShapeId>) const override;

  private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};
} // namespace seamless::zone
