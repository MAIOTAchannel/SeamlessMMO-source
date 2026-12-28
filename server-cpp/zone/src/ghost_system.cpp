#include "seamless/zone/ghost_system.hpp"
#include "seamless/zone/math.hpp"
namespace seamless::zone {
namespace {
bool same_pose(const GhostUpdate &a, const GhostUpdate &b) {
    constexpr float epsilon = 1e-4f;
    return abs(a.x - b.x) <= epsilon && abs(a.y - b.y) <= epsilon && abs(a.z - b.z) <= epsilon &&
           abs(a.velocity_x - b.velocity_x) <= epsilon && abs(a.velocity_y - b.velocity_y) <= epsilon &&
           abs(a.velocity_z - b.velocity_z) <= epsilon && a.session_id == b.session_id &&
           a.entity_type == b.entity_type;
}
} // namespace
bool GhostSystem::near_border(const GhostUpdate &p, bool published) const {
    if (neighbour_areas.empty())
        return true;
    const float reach = border_margin + (published ? border_retention : 0.f);
    return std::ranges::any_of(neighbour_areas, [&](const GhostArea &area) {
        const float x = max(max(area.min_x - p.x, p.x - area.max_x), 0.f);
        const float z = max(max(area.min_z - p.z, p.z - area.max_z), 0.f);
        return x * x + z * z <= reach * reach;
    });
}
void GhostSystem::republish() {
    for (auto &[id, owned] : owned_)
        owned.published_at = -std::numeric_limits<float>::infinity();
}
bool GhostSystem::accept_source(int zone, const GhostEpoch &source) {
    if (zone < 0 || source.manager.empty() || source.generation <= 0 || retired_.contains(source.manager))
        return false;
    auto it = active_.find(zone);
    if (it != active_.end() && it->second != source) {
        if (it->second.manager != source.manager)
            retired_.add(it->second.manager);
        else if (source.generation <= it->second.generation)
            return false;
    }
    active_[zone] = source;
    return true;
}
GhostDecision GhostSystem::accept_update(const GhostUpdate &p) {
    GhostEpoch source{p.source_zone_manager_id, p.source_zone_generation};
    if (!accept_source(p.source_zone_id, source))
        return GhostDecision::reject;
    Version v{p.source_zone_id, source, p.stream_generation, p.stream_sequence, false};
    auto [it, inserted] = versions_.try_emplace(p.entity_id, v);
    if (inserted)
        return GhostDecision::apply;
    auto &old = it->second;
    if (old.zone != v.zone)
        return GhostDecision::reject;
    if (old.source != v.source || old.generation != v.generation) {
        if (old.source == v.source && !newer(v.generation, old.generation))
            return GhostDecision::reject;
        old = v;
        return GhostDecision::replace;
    }
    if (old.removed)
        return GhostDecision::reject;
    if (old.sequence == v.sequence)
        return GhostDecision::heartbeat;
    if (!newer(v.sequence, old.sequence))
        return GhostDecision::reject;
    old.sequence = v.sequence;
    return GhostDecision::apply;
}
void GhostSystem::erase_object(int id) {
    if (!ghosts_.contains_key(id))
        return;
    sessions_.erase(ghosts_.at(id).packet.session_id);
    ghosts_.remove(id);
}
void GhostSystem::remove_session(const std::string &sid) {
    auto it = sessions_.find(sid);
    if (it == sessions_.end())
        return;
    int id = it->second;
    retire(id);
}
void GhostSystem::retire(int id) {
    if (versions_.contains(id))
        versions_.at(id).removed = true;
    erase_object(id);
}
std::optional<int> GhostSystem::session_entity(const std::string &session) const {
    auto it = sessions_.find(session);
    if (it == sessions_.end())
        return {};
    return it->second;
}
GhostEpoch GhostSystem::observe_source(const std::string &manager, std::int64_t utc_ticks) {
    if (manager.empty())
        return {};
    if (manager != local_epoch_.manager) {
        local_epoch_.manager = manager;
        local_epoch_.generation =
            utc_ticks > local_epoch_.generation
                ? utc_ticks
                : std::bit_cast<std::int64_t>(std::uint64_t(local_epoch_.generation) + 1);
    }
    return local_epoch_;
}
// Whether an accepted new stream generation still describes the displayed ghost. The Gateway restarts the
// stream of every ghost of a zone whenever one of them is removed. A restarted zone may reuse the ID, and
// so may a new entity of the same zone, whose snapshot sequence then starts over.
bool GhostSystem::continues(const GhostUpdate &p) const {
    if (!ghosts_.contains_key(p.entity_id))
        return false;
    const auto &last = ghosts_.at(p.entity_id).packet;
    return last.source_zone_id == p.source_zone_id && last.source_zone_manager_id == p.source_zone_manager_id &&
           last.source_zone_generation == p.source_zone_generation && last.entity_type == p.entity_type &&
           last.session_id == p.session_id &&
           p.snapshot_sequence - last.snapshot_sequence < (UINT32_C(1) << 31);
}
GhostDecision GhostSystem::receive(const GhostUpdate &p, bool gateway, int own_zone, bool local_session,
                                   float now) {
    if (!gateway || own_zone == p.source_zone_id)
        return GhostDecision::reject;
    if (!p.session_id.empty() && local_session) {
        remove_session(p.session_id);
        return GhostDecision::reject;
    }
    auto decision = accept_update(p);
    if (decision == GhostDecision::reject)
        return decision;
    if (decision == GhostDecision::replace) {
        if (continues(p))
            decision = GhostDecision::apply;
        else
            erase_object(p.entity_id);
    }
    if (decision == GhostDecision::heartbeat) {
        if (ghosts_.contains_key(p.entity_id)) {
            auto r = ghosts_.at(p.entity_id);
            r.last_update = now;
            ghosts_.insert_or_assign(p.entity_id, r);
        }
    } else {
        auto updated = p;
        if (ghosts_.contains_key(p.entity_id)) {
            auto &previous = ghosts_.at(p.entity_id).packet;
            updated.session_id = previous.session_id;
            updated.entity_type = previous.entity_type;
        } else if (!p.session_id.empty())
            sessions_[p.session_id] = p.entity_id;
        ghosts_.insert_or_assign(p.entity_id, {updated, now});
    }
    return decision;
}
bool GhostSystem::receive(const GhostRemove &p, bool gateway) {
    if (!gateway || !versions_.contains(p.entity_id))
        return false;
    auto &v = versions_.at(p.entity_id);
    GhostEpoch source{p.source_zone_manager_id, p.source_zone_generation};
    if (v.removed || v.zone != p.source_zone_id || active_.at(v.zone) != source || v.source != source ||
        v.generation != p.stream_generation ||
        (v.sequence != p.stream_sequence && !newer(p.stream_sequence, v.sequence)))
        return false;
    v.removed = true;
    v.sequence = p.stream_sequence;
    erase_object(p.entity_id);
    return true;
}
std::optional<GhostUpdate> GhostSystem::display(int id) const {
    if (ghosts_.contains_key(id))
        return ghosts_.at(id).packet;
    return {};
}
bool GhostSystem::comes_to_rest(const GhostUpdate &p) const {
    const auto still = [](const GhostUpdate &g) {
        const Vec3 v{g.velocity_x, g.velocity_y, g.velocity_z};
        return dot(v, v) < .0001f;
    };
    if (!still(p) || !ghosts_.contains_key(p.entity_id))
        return false;
    const auto &last = ghosts_.at(p.entity_id).packet;
    return !still(last) || last.x != p.x || last.y != p.y || last.z != p.z;
}
std::vector<int> GhostSystem::sweep(float now) {
    std::vector<int> gone;
    for (auto &[id, r] : ghosts_)
        if (now - r.last_update > timeout)
            gone.push_back(id);
    for (int id : gone) {
        versions_.at(id).removed = true;
        erase_object(id);
    }
    return gone;
}
std::vector<GhostControl> GhostSystem::publish(float now, bool connected, int zone, const GhostEpoch &source,
                                               std::span<const OwnedGhost> actors) {
    std::vector<GhostControl> out;
    if (!connected || now < next_broadcast_)
        return out;
    next_broadcast_ = now + interval;
    if (source.manager.empty() || source.generation <= 0)
        return out;
    if (source != published_source_) {
        republish();
        published_source_ = source;
    }
    const float quiet = min(heartbeat, timeout / 3.f);
    VisibilitySet<int> current;
    for (auto &a : actors) {
        if (!near_border(a.pose, last_.contains(a.pose.entity_id)))
            continue;
        auto p = a.pose;
        auto it = owned_.find(p.entity_id);
        const bool fresh =
            it == owned_.end() || it->second.lifecycle != a.lifecycle || it->second.sequence == UINT64_MAX;
        if (fresh)
            owned_[p.entity_id] = {a.lifecycle, ++next_generation_, 0, {}, 0};
        auto &v = owned_.at(p.entity_id);
        if (!fresh && now - v.published_at < quiet && same_pose(p, v.published)) {
            current.add(p.entity_id);
            continue;
        }
        v.published = p;
        v.published_at = now;
        p.source_zone_id = zone;
        p.source_zone_manager_id = source.manager;
        p.source_zone_generation = source.generation;
        p.stream_generation = v.generation;
        p.stream_sequence = ++v.sequence;
        current.add(p.entity_id);
        out.emplace_back(std::move(p));
    }
    for (int id : last_)
        if (!current.contains(id)) {
            GhostRemove p;
            p.entity_id = id;
            p.source_zone_id = zone;
            p.source_zone_manager_id = source.manager;
            p.source_zone_generation = source.generation;
            auto v = owned_.at(id);
            p.stream_generation = v.generation;
            p.stream_sequence = v.sequence == UINT64_MAX ? v.sequence : v.sequence + 1;
            owned_.erase(id);
            out.emplace_back(std::move(p));
        }
    last_ = std::move(current);
    return out;
}
} // namespace seamless::zone
