#pragma once
#include "ghost_system.hpp"
#include "physics_queries.hpp"
namespace seamless::zone {
struct BoundaryBox {
    Vec3 center{}, size{1, 1, 1}, lossy_scale{1, 1, 1}, direction{1, 0, 0};
    Quat rotation{};
    Matrix4 local_to_world{{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}}, world_to_local{local_to_world};
    float min_exit{.05f};
    bool contains(Vec3) const;
    bool target_exit(Vec3) const;
};
struct BoundaryActor {
    int id;
    std::string session;
    Vec3 position, velocity;
    bool dead{};
};
enum class RouteKind { prewarm, cancel, transfer, npc_transfer };
struct RouteAction {
    RouteKind kind;
    BoundaryActor actor;
    std::string target;
};
class DrainWaves {
    bool active_{};
    float last_{}, interval_{};
    int remaining_{-1};

  public:
    float initial_interval{3}, maximum_interval{15};
    void begin();
    void end() { active_ = false; }
    std::vector<RouteAction>
    tick(float now, const std::string &zone, std::span<const std::string> active_sessions,
         const std::function<std::optional<BoundaryActor>(const std::string &)> &lookup);
};
class ZoneBoundary {
    VisibilityMap<std::string, BoundaryActor> sessions_;
    VisibilityMap<int, BoundaryActor> npcs_;
    VisibilitySet<int> suppressed_npcs_;
    VisibilitySet<std::string> prewarmed_;
    std::vector<ShapeId> hits_ = std::vector<ShapeId>(32);

  public:
    BoundaryBox box;
    std::string target;
    bool allow_npcs{true};
    void suppress_npc(int id, Vec3 p) {
        if (id >= 0 && allow_npcs && box.contains(p))
            suppressed_npcs_.add(id);
    }
    // Session suppression belongs to the scene; pass the same set to every boundary.
    // resolve_hit returns the child collider position with the ancestor's entity/session.
    void
    process_boundary(const PhysicsQueries &, VisibilitySet<std::string> &suppressed,
                     const std::function<std::optional<BoundaryActor>(ShapeId)> &resolve_hit,
                     std::span<const BoundaryActor> npc_order,
                     const std::function<std::optional<BoundaryActor>(const BoundaryActor &)> &resolve_exit,
                     const std::function<bool(const RouteAction &)> &deliver);
};
// Areas of the zones that the given StarterTown zone borders, relative to its origin. Empty for other
// zones: their boundary triggers mark only the crossing points, not the extent of the border.
std::vector<GhostArea> starter_town_neighbour_areas(std::string_view zone, double origin_x, double origin_z);
class StarterTownZoneRouter {
    struct State {
        std::string warm, pending;
        float since{};
        std::uint64_t last_seen{};
    };
    std::unordered_map<std::string, State> sessions_;
    std::uint64_t scan_{};

  public:
    static bool enemy_should_return(std::string_view zone, Vec3 world);
    std::vector<RouteAction> route(std::string_view zone, std::span<const BoundaryActor> active,
                                   float unscaled_time);
};
} // namespace seamless::zone
