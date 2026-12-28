#pragma once
#include "types.hpp"
#include <optional>
#include <span>

namespace seamless::zone {
struct Capsule {
    Vec3 end_a, end_b;
    float radius;
};
struct QueryFilter {
    std::uint32_t layer_mask;
    std::optional<ShapeId> ignore{};
    bool hit_triggers{};
};
struct Hit {
    ShapeId shape;
    Vec3 point, normal;
    float distance;
    std::uint32_t face;
    std::uint32_t sdk_face{UINT32_MAX}; // Unmapped PhysX index for diagnostics.
};
class PhysicsQueries {
  public:
    virtual ~PhysicsQueries() = default;
    virtual std::optional<Hit> ray(Vec3 origin, Vec3 unit_dir, float distance, QueryFilter) const = 0;
    virtual std::optional<Hit> sweep(Capsule, Vec3 unit_dir, float distance, QueryFilter) const = 0;
    virtual bool overlaps(Capsule, QueryFilter) const = 0;
    virtual std::size_t sphere_hits(Vec3 center, float radius, Vec3 unit_dir, float distance, QueryFilter,
                                    std::span<Hit> output) const = 0;
    virtual std::size_t oriented_box_overlaps(Vec3 center, Vec3 half_extents, Quat orientation, QueryFilter,
                                              std::span<ShapeId> output) const = 0;
};
} // namespace seamless::zone
