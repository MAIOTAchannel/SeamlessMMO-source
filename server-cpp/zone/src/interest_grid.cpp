#include "seamless/zone/interest_grid.hpp"
#include "seamless/zone/math.hpp"
#include <packets.hpp>
#include <utility>

namespace seamless::zone {
namespace {
namespace entity = netpacket::packets::NetworkPackets::Entity;
std::uint64_t key(int x, int z) { return (std::uint64_t(std::uint32_t(x)) << 32) | std::uint32_t(z); }
} // namespace
SpatialGrid::SpatialGrid(float cell) : inverse_cell_(1.f / max(10.f, cell)) {}
void SpatialGrid::clear() {
    for (auto &[cell, ids] : cells_) {
        ids.clear();
        free_cells_.push_back(std::move(ids));
    }
    cells_.clear();
}
void SpatialGrid::insert(int id, Vec3 p) {
    auto [it, fresh] =
        cells_.try_emplace(key(floor_to_int(p.x * inverse_cell_), floor_to_int(p.z * inverse_cell_)));
    if (fresh && !free_cells_.empty()) {
        it->second = std::move(free_cells_.back());
        free_cells_.pop_back();
    }
    it->second.push_back(id);
}
void SpatialGrid::query_radius(Vec3 p, float radius, std::vector<int> &out) const {
    int x0 = floor_to_int((p.x - radius) * inverse_cell_), x1 = floor_to_int((p.x + radius) * inverse_cell_);
    int z0 = floor_to_int((p.z - radius) * inverse_cell_), z1 = floor_to_int((p.z + radius) * inverse_cell_);
    for (std::int64_t x = x0; x <= x1; ++x)
        for (std::int64_t z = z0; z <= z1; ++z) {
            auto it = cells_.find(key(int(x), int(z)));
            if (it != cells_.end())
                out.insert(out.end(), it->second.begin(), it->second.end());
        }
}
std::vector<TargetedPayload> InterestGrid::refresh_interest(std::span<const InterestActor> actors,
                                                            std::span<const InterestViewer> viewers,
                                                            float now) {
    std::vector<TargetedPayload> packets;
    refresh_interest(actors, viewers, now, packets);
    return packets;
}
void InterestGrid::refresh_interest(std::span<const InterestActor> actors,
                                    std::span<const InterestViewer> viewers, float now,
                                    std::vector<TargetedPayload> &out) {
    for (auto &grid : grids_)
        grid.clear();
    lookup_.clear();
    lookup_.reserve(actors.size());
    for (auto &a : actors) {
        grids_[size_t(a.kind)].insert(a.id, a.position);
        lookup_[a.id] = &a;
        registered_[a.id] = true;
    }
    refresh(lookup_, viewers, now, out);
}
std::vector<TargetedPayload> InterestGrid::refresh_session(std::span<const InterestActor> actors,
                                                           const InterestViewer &viewer, float now) {
    Lookup lookup;
    lookup.reserve(actors.size());
    for (auto &a : actors)
        lookup[a.id] = &a;
    std::vector<TargetedPayload> packets;
    refresh(lookup, std::span(&viewer, 1), now, packets);
    return packets;
}
void InterestGrid::select(std::vector<Candidate> &candidates, int count,
                          const VisibilitySet<int> &current) {
    auto &scratch = scratch_;
    scratch.retained.clear();
    for (const auto &candidate : candidates)
        if (current.contains(candidate.id))
            scratch.retained.push_back(candidate);
    if (int(scratch.retained.size()) > count) {
        candidates.swap(scratch.retained);
        scratch.retained.clear();
    }
    std::ranges::sort(scratch.retained, {}, &Candidate::id);
    scratch.used.clear();
    scratch.selected.clear();
    const int selected_count = min(count, int(candidates.size()));
    if (int(scratch.retained.size()) >= selected_count) {
        for (const auto &candidate : scratch.retained)
            scratch.selected.push_back(candidate.id);
        return;
    }
    scratch.nearest.assign(candidates.size(), std::numeric_limits<float>::infinity());
    auto add = [&](const Candidate &candidate) {
        scratch.selected.push_back(candidate.id);
        scratch.used.add(candidate.id);
        for (size_t i = 0; i < candidates.size(); ++i)
            scratch.nearest[i] = min(scratch.nearest[i], sqr_magnitude(candidate.position - candidates[i].position));
    };
    for (const auto &candidate : scratch.retained)
        add(candidate);
    while (int(scratch.selected.size()) < selected_count) {
        size_t best = candidates.size();
        float best_score = -std::numeric_limits<float>::infinity();
        for (size_t i = 0; i < candidates.size(); ++i) {
            if (scratch.used.contains(candidates[i].id))
                continue;
            const float score = scratch.selected.empty() ? -candidates[i].distance : scratch.nearest[i];
            if (best == candidates.size() || score > best_score ||
                (approximately(score, best_score) && candidates[i].id < candidates[best].id)) {
                best = i;
                best_score = score;
            }
        }
        add(candidates[best]);
    }
}
// Keeps the nearest NPCs. One that is already visible ranks as if it were closer by the hysteresis, so
// the set does not flicker, yet an enemy walking up to the viewer always displaces a distant one.
// The selected IDs are left in scratch_.used.
void InterestGrid::select_npcs(const std::vector<Candidate> &candidates, const VisibilitySet<int> &current) {
    auto &scratch = scratch_;
    scratch.used.clear();
    scratch.ranked.clear();
    for (const auto &candidate : candidates)
        scratch.ranked.emplace_back(sqrt(candidate.distance) -
                                        (current.contains(candidate.id) ? max(0.f, hysteresis) : 0.f),
                                    candidate.id);
    const auto kept = scratch.ranked.begin() + min(max_npcs, int(scratch.ranked.size()));
    std::ranges::nth_element(scratch.ranked, kept);
    for (auto it = scratch.ranked.begin(); it != kept; ++it)
        scratch.used.add(it->second);
}
void InterestGrid::refresh(const Lookup &lookup, std::span<const InterestViewer> viewers, float now,
                           std::vector<TargetedPayload> &packets) {
    packets.clear();
    scratch_.snapshots.clear();
    for (auto &viewer : viewers) {
        if (!lookup.contains(viewer.id))
            continue;
        auto &state = states_.try_emplace(viewer.session, viewer.session).first->second;
        Vec3 center = lookup.at(viewer.id)->position;
        float radius = viewer.distance;
        const bool observing = viewer.observation && viewer.observation->expires_at >= now;
        if (observing) {
            center = viewer.observation->center;
            radius = min(500.f, viewer.observation->radius);
        }
        auto &scratch = scratch_;
        scratch.desired.clear();
        scratch.desired.add(viewer.id);
        scratch.distances.clear();
        for (size_t k = 0; k < grids_.size(); ++k) {
            scratch.ids.clear();
            scratch.candidates.clear();
            grids_[k].query_radius(center, radius + max(0.f, hysteresis), scratch.ids);
            for (int id : scratch.ids) {
                const auto found = lookup.find(id);
                if (id == viewer.id || found == lookup.end())
                    continue;
                Vec3 pos = found->second->position;
                float d = sqr_magnitude(center - pos);
                float allowed = radius + (state.current.contains(id) ? max(0.f, hysteresis) : 0.f);
                if (d <= allowed * allowed) {
                    scratch.candidates.push_back({id, pos, d});
                }
            }
            if (k == size_t(VisibleKind::npc)) {
                // Selected NPCs are added in the grid's order, which is the spawn packet order.
                const auto uncapped = [&](const Candidate &c) {
                    const auto &actor = *lookup.at(c.id);
                    return !actor.capped || actor.target == viewer.id;
                };
                auto &all = scratch.candidates;
                const bool limited =
                    !observing && max_npcs >= 0 &&
                    int(all.size() - size_t(std::ranges::count_if(all, uncapped))) > max_npcs;
                if (limited) {
                    scratch.retained.clear();
                    std::ranges::copy_if(all, std::back_inserter(scratch.retained), std::not_fn(uncapped));
                    select_npcs(scratch.retained, state.current);
                }
                for (const auto &candidate : all)
                    if (!limited || scratch.used.contains(candidate.id) || uncapped(candidate))
                        scratch.desired.add(candidate.id), scratch.distances[candidate.id] = candidate.distance;
            } else if (!scratch.candidates.empty()) {
                int cap = k == size_t(VisibleKind::player) ? viewer.other_players : max_ghosts;
                select(scratch.candidates, cap, state.current);
                for (int id : scratch.selected)
                    scratch.desired.add(id);
                for (const auto &candidate : scratch.candidates)
                    if (scratch.desired.contains(candidate.id))
                        scratch.distances[candidate.id] = candidate.distance;
            }
        }
        scratch.gone.clear();
        for (int id : state.current)
            if (!scratch.desired.contains(id))
                scratch.gone.push_back(id);
        for (int id : scratch.gone) {
            state.current.remove(id);
            auto &routes = reverse_.at(id);
            routes.remove(state.session);
            if (routes.count() == 0)
                reverse_.erase(id);
            packets.push_back({viewer.session, encode_gameplay(entity::DespawnEntityPacket{id})});
        }
        for (int id : scratch.desired) {
            float d = scratch.distances[id];
            const int divisor = id == viewer.id                      ? 1
                                : d <= near_distance * near_distance ? near_divisor
                                : d <= mid_distance * mid_distance   ? mid_divisor
                                                                     : far_divisor;
            if (!state.current.add(id)) {
                reverse_.at(id).at(state.session).divisor = divisor;
                continue;
            }
            reverse_[id].add(state.session, {divisor, id != viewer.id});
            if (id == viewer.id)
                continue;
            const auto &actor = *lookup.at(id);
            auto p = actor.position;
            packets.push_back({viewer.session, encode_gameplay(entity::SpawnEntityPacket{
                                                   id, actor.prefab, p.x, p.y, p.z, false})});
            for (auto &extra : actor.spawn_snapshots)
                packets.push_back({viewer.session, extra});
            if (!spawn_snapshot_source)
                continue;
            auto [cached, fresh] = scratch.snapshots.try_emplace(id);
            if (fresh)
                spawn_snapshot_source(actor, cached->second);
            for (auto &extra : cached->second)
                packets.push_back({viewer.session, extra});
        }
    }
}
std::vector<TargetedPayload> InterestGrid::join(const std::string &session, const InterestActor &a,
                                                std::optional<Payload> health) {
    register_entity(a.id);
    auto &state = states_.try_emplace(session, session).first->second;
    auto &routes = reverse_[a.id];
    if (state.current.add(a.id))
        routes.add(state.session, {1, false});
    else
        routes.at(state.session).divisor = 1;
    auto p = a.position;
    std::vector<TargetedPayload> packets{
        {session, encode_gameplay(entity::SpawnEntityPacket{a.id, a.prefab, p.x, p.y, p.z, true})}};
    if (health)
        packets.push_back({session, std::move(*health)});
    return packets;
}
void InterestGrid::leave(const std::string &session) {
    auto it = states_.find(session);
    if (it == states_.end())
        return;
    for (int id : it->second.current) {
        auto &viewers = reverse_.at(id);
        viewers.remove(it->second.session);
        if (!viewers.count())
            reverse_.erase(id);
    }
    states_.erase(it);
}
std::vector<TargetedPayload> InterestGrid::unregister_entity(int id) {
    std::vector<TargetedPayload> out;
    if (auto it = reverse_.find(id); it != reverse_.end()) {
        for (const auto &session : it->second.keys()) {
            auto &s = states_.at(*session);
            s.current.remove(id);
            out.push_back({*session, encode_gameplay(entity::DespawnEntityPacket{id})});
        }
        reverse_.erase(it);
    }
    registered_.erase(id);
    sequences_.erase(id);
    return out;
}
std::uint32_t InterestGrid::sequence(int id) const {
    auto it = sequences_.find(id);
    return it == sequences_.end() ? 0 : it->second;
}
std::vector<TargetedPayload> InterestGrid::to_viewers(int id, const Payload &payload) const {
    std::vector<TargetedPayload> out;
    if (auto it = reverse_.find(id); it != reverse_.end())
        for (const auto &session : it->second.keys())
            out.push_back({*session, payload});
    return out;
}
std::vector<TargetedPayload> InterestGrid::publish(const MovementEmission &e, std::uint32_t frame,
                                                   std::optional<std::uint32_t> prior) {
    std::vector<TargetedPayload> out;
    publish_to(e, frame, [&](const std::string &session, const Payload &payload) {
        out.push_back({session, payload, true});
    }, prior);
    return out;
}
void InterestGrid::publish_to(const MovementEmission &e, std::uint32_t frame, const MovementSend &send,
                              std::optional<std::uint32_t> prior) {
    if (e.kind != MovementEmission::Kind::update || !registered_.contains(e.entity))
        return;
    auto &seq = sequences_[e.entity];
    seq = prior.value_or(seq + 1);
    auto it = reverse_.find(e.entity);
    if (it == reverse_.end())
        return;
    auto p = e.position, v = e.velocity;
    netpacket::packets::NetworkPackets::Movement::MoveUpdatePacket packet{e.entity, seq, p.x, p.y,
                                                                          p.z,      v.x, v.y, v.z};
    Payload payload;
    for (const auto &[session, schedule] : it->second) {
        if (!e.force_send) {
            if (schedule.pending)
                it->second.at(session).pending = false;
            else if (prior) {
                // Ghost updates arrive every few frames, so a fixed frame phase could match none of
                // them. Space them by the frames since the viewer's last update instead.
                if (frame - schedule.last_sent < std::uint32_t(max(1, schedule.divisor)))
                    continue;
            } else if ((frame + std::uint32_t(e.entity)) % std::uint32_t(max(1, schedule.divisor)) != 0)
                continue;
        }
        if (payload.empty())
            payload = encode_gameplay(packet);
        if (prior)
            it->second.at(session).last_sent = frame;
        send(*session, payload);
    }
}
} // namespace seamless::zone
