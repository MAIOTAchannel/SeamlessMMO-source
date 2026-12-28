#include "seamless/zone/zone_router.hpp"
#include "seamless/zone/math.hpp"
#include <seamless/gameshared/starter_town.hpp>

namespace seamless::zone {
namespace {
Vec3 point(const Matrix4 &m, Vec3 p) {
    return multiply_vector(m, p) + Vec3{m.columns[12], m.columns[13], m.columns[14]};
}
bool neighbors(const gameshared::StarterTownZone &a, const gameshared::StarterTownZone &b) {
    // Of the four catalog zones, West (22) and East (23) have no shared boundary.
    return a.id != b.id && !(min(a.id, b.id) == 22 && max(a.id, b.id) == 23);
}
float seam_distance(const gameshared::StarterTownZone &a, const gameshared::StarterTownZone &b, Vec3 p) {
    bool vertical = a.min_x == b.max_x || a.max_x == b.min_x;
    float seam = vertical ? float(a.min_x == b.max_x ? a.min_x : a.max_x)
                          : float(a.min_z == b.max_z ? a.min_z : a.max_z);
    float lo = vertical ? float(max(a.min_z, b.min_z)) : float(max(a.min_x, b.min_x));
    float hi = vertical ? float(min(a.max_z, b.max_z)) : float(min(a.max_x, b.max_x));
    float along = vertical ? p.z : p.x;
    return sqrt(pow((vertical ? p.x : p.z) - seam, 2.f) +
                pow(max(lo - along, 0.f) + max(along - hi, 0.f), 2.f));
}
template <class S> void intersect(S &values, const S &keep) {
    std::vector<typename std::decay_t<decltype(*values.begin())>> gone;
    for (auto &v : values)
        if (!keep.contains(v))
            gone.push_back(v);
    for (auto &v : gone)
        values.remove(v);
}
} // namespace
bool BoundaryBox::contains(Vec3 p) const {
    auto s = lossy_scale;
    if (abs(s.x) <= 1e-6f || abs(s.y) <= 1e-6f || abs(s.z) <= 1e-6f)
        return false;
    auto d = point(world_to_local, p) - center;
    Vec3 half = size * .5f + Vec3{.05f / abs(s.x), .05f / abs(s.y), .05f / abs(s.z)};
    return abs(d.x) <= half.x && abs(d.y) <= half.y && abs(d.z) <= half.z;
}
void DrainWaves::begin() {
    if (active_)
        return;
    active_ = true;
    last_ = -std::numeric_limits<float>::infinity();
    interval_ = initial_interval;
    remaining_ = -1;
}
std::vector<RouteAction>
DrainWaves::tick(float now, const std::string &zone, std::span<const std::string> sessions,
                 const std::function<std::optional<BoundaryActor>(const std::string &)> &lookup) {
    std::vector<RouteAction> actions;
    if (!active_ || now - last_ < interval_)
        return actions;
    last_ = now;
    for (auto &session : sessions)
        if (auto actor = lookup(session))
            actions.push_back({RouteKind::transfer, *actor, zone});
    int remaining = static_cast<int>(sessions.size());
    if (remaining > 0) {
        interval_ = remaining_ < 0 || remaining < remaining_
                        ? initial_interval
                        : min(interval_ * 2.f, max(initial_interval, maximum_interval));
        remaining_ = remaining;
    }
    return actions;
}
bool BoundaryBox::target_exit(Vec3 p) const {
    auto dir = normalized(sqr_magnitude(direction) > .0001f ? direction : rotation * right);
    auto h = size * .5f;
    float support = abs(dot(dir, multiply_vector(local_to_world, right * h.x))) +
                    abs(dot(dir, multiply_vector(local_to_world, up * h.y))) +
                    abs(dot(dir, multiply_vector(local_to_world, forward * h.z)));
    return dot(p - (point(local_to_world, center) + dir * support), dir) >= min_exit;
}
void ZoneBoundary::process_boundary(
    const PhysicsQueries &physics, VisibilitySet<std::string> &suppressed,
    const std::function<std::optional<BoundaryActor>(ShapeId)> &resolve_hit,
    std::span<const BoundaryActor> npc_order,
    const std::function<std::optional<BoundaryActor>(const BoundaryActor &)> &resolve_exit,
    const std::function<bool(const RouteAction &)> &deliver) {
    size_t n;
    while ((n = physics.oriented_box_overlaps(point(box.local_to_world, box.center),
                                              scale(box.size, box.lossy_scale) * .5f, box.rotation,
                                              {UINT32_MAX, {}, false}, hits_)) >= hits_.size())
        hits_.resize(hits_.size() * 2);
    VisibilitySet<std::string> current, still_suppressed;
    VisibilitySet<int> current_npc, still_suppressed_npc;
    for (size_t i = 0; i < n; ++i) {
        auto a = resolve_hit(hits_[i]);
        if (!a || a->session.empty() || a->id < 0)
            continue;
        if (suppressed.contains(a->session)) {
            still_suppressed.add(a->session);
            continue;
        }
        bool was = sessions_.contains_key(a->session);
        current.add(a->session);
        sessions_.insert_or_assign(a->session, *a);
        if (!was && prewarmed_.add(a->session))
            deliver({RouteKind::prewarm, *a, target});
    }
    if (allow_npcs) {
        for (auto &a : npc_order)
            if (box.contains(a.position)) {
                if (suppressed_npcs_.contains(a.id))
                    still_suppressed_npc.add(a.id);
                else {
                    current_npc.add(a.id);
                    npcs_.insert_or_assign(a.id, a);
                }
            }
    } else
        npcs_.clear();
    intersect(suppressed, still_suppressed);
    intersect(suppressed_npcs_, still_suppressed_npc);
    std::vector<BoundaryActor> exits;
    for (auto &[sid, a] : sessions_)
        if (!current.contains(sid))
            exits.push_back(a);
    for (auto &a : exits) {
        sessions_.remove(a.session);
        auto live = resolve_exit(a);
        if (!live)
            continue;
        prewarmed_.remove(a.session);
        deliver({!live->dead && box.target_exit(live->position) ? RouteKind::transfer : RouteKind::cancel,
                 *live, target});
    }
    exits.clear();
    for (auto &[id, a] : npcs_)
        if (!current_npc.contains(id))
            exits.push_back(a);
    for (auto &a : exits) {
        npcs_.remove(a.id);
        auto live = resolve_exit(a);
        if (live && box.target_exit(live->position) && !deliver({RouteKind::npc_transfer, *live, target}))
            npcs_.insert_or_assign(a.id, a);
    }
}
std::vector<GhostArea> starter_town_neighbour_areas(std::string_view zone, double x, double z) {
    std::vector<GhostArea> areas;
    const auto zones = gameshared::starter_town_zones();
    const auto own = std::ranges::find(zones, zone, &gameshared::StarterTownZone::name);
    if (own == zones.end())
        return areas;
    for (const auto &other : zones)
        if (neighbors(*own, other))
            areas.push_back({float(other.min_x - x), float(other.max_x - x), float(other.min_z - z),
                             float(other.max_z - z)});
    return areas;
}
bool StarterTownZoneRouter::enemy_should_return(std::string_view zone, Vec3 world) {
    if (!gameshared::is_starter_town_zone(zone))
        return false;
    auto owner = gameshared::resolve_starter_town_zone(world.x, world.z);
    return !owner || owner->name != zone;
}
std::vector<RouteAction> StarterTownZoneRouter::route(std::string_view zone,
                                                      std::span<const BoundaryActor> active, float now) {
    std::vector<RouteAction> out;
    auto zones = gameshared::starter_town_zones();
    auto src = std::ranges::find(zones, zone, &gameshared::StarterTownZone::name);
    if (src == zones.end())
        return out;
    ++scan_;
    for (auto &a : active) {
        auto &state = sessions_[a.session];
        state.last_seen = scan_;
        auto p = a.position;
        auto owner = gameshared::resolve_starter_town_zone(p.x, p.z);
        auto cancel = [&] {
            if (!state.warm.empty())
                out.push_back({RouteKind::cancel, a, state.warm});
            state.warm.clear();
        };
        if (owner && neighbors(*src, *owner)) {
            if (state.warm == owner->name)
                state.warm.clear();
            else
                cancel();
            if (state.pending.empty() || now - state.since >= 3.f) {
                state.pending = owner->name;
                state.since = now;
                out.push_back({RouteKind::transfer, a, state.pending});
            }
            continue;
        }
        if (!state.pending.empty() && now - state.since < 3.f)
            continue;
        state.pending.clear();
        std::string next;
        if (owner == &*src) {
            auto aim = p + normalized(a.velocity) * 30.f;
            auto projected = gameshared::resolve_starter_town_zone(aim.x, aim.z);
            if (sqr_magnitude(a.velocity) > .0001f && projected && neighbors(*src, *projected))
                next = projected->name;
            else {
                float nearest = std::numeric_limits<float>::infinity();
                for (auto &z : zones)
                    if (neighbors(*src, z)) {
                        float d = seam_distance(*src, z, p);
                        if (d <= 30.f && (d < nearest || (d == nearest && z.name < next))) {
                            nearest = d;
                            next = z.name;
                        }
                    }
            }
        }
        if (state.warm == next)
            continue;
        cancel();
        state.warm = next;
        if (!next.empty())
            out.push_back({RouteKind::prewarm, a, next});
    }
    std::erase_if(sessions_, [&](const auto &kv) { return kv.second.last_seen != scan_; });
    return out;
}
} // namespace seamless::zone
