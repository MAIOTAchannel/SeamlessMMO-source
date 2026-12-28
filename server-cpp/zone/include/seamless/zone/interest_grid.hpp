#pragma once
#include "movement_system.hpp"
#include "send_queue.hpp"
#include <seamless/common/dotnet_dictionary.hpp>
#include <functional>
#include <memory>
#include <unordered_map>

namespace seamless::zone {
template <class K> using VisibilitySet = common::DotnetHashSet<K, common::DotnetRuntime::unity_mono>;
template <class K, class V>
using VisibilityMap = common::DotnetDictionary<K, V, common::DotnetRuntime::unity_mono>;
class SpatialGrid {
    float inverse_cell_;
    std::unordered_map<std::uint64_t, std::vector<int>> cells_;
    std::vector<std::vector<int>> free_cells_;

  public:
    explicit SpatialGrid(float cell_size = 50);
    void clear();
    void insert(int, Vec3);
    void query_radius(Vec3, float, std::vector<int> &) const;
};
enum class VisibleKind { player, npc, ghost };
struct InterestActor {
    int id{};
    VisibleKind kind{};
    Vec3 position{};
    std::string prefab;
    // Optional admin, health and guardian packets, in that order.
    std::vector<Payload> spawn_snapshots;
    // Only meaningful for VisibleKind::npc. Scenery, projectiles and guardians opt out of
    // InterestGrid::max_npcs. An NPC is also exempt for the viewer whose entity it targets.
    bool capped{true};
    int target{-1};
};
struct Observation {
    Vec3 center;
    float radius, expires_at;
};
struct InterestViewer {
    std::string session;
    int id;
    float distance;
    int other_players;
    std::optional<Observation> observation{};
};
struct TargetedPayload {
    std::string session;
    Payload payload;
    bool snapshot{};
};
class InterestGrid {
    struct Candidate {
        int id;
        Vec3 position;
        float distance;
    };
    struct MovementSchedule {
        // Updating the schedule does not change the ordered viewer membership.
        mutable int divisor{};
        mutable bool pending{};
        mutable std::uint32_t last_sent{};
    };
    struct ViewerState {
        explicit ViewerState(const std::string &id) : session(std::make_shared<const std::string>(id)) {}
        std::shared_ptr<const std::string> session;
        VisibilitySet<int> current;
    };
    struct RefreshScratch {
        VisibilitySet<int> desired, used;
        std::unordered_map<int, float> distances;
        std::vector<int> ids, selected, gone;
        std::vector<Candidate> candidates, retained;
        std::vector<float> nearest;
        std::vector<std::pair<float, int>> ranked;
        std::unordered_map<int, std::vector<Payload>> snapshots;
    };
    std::unordered_map<std::string, ViewerState> states_;
    // Reuse the reverse viewer order for the per-entity movement schedule.
    std::unordered_map<int, VisibilityMap<std::shared_ptr<const std::string>, MovementSchedule>> reverse_;
    std::unordered_map<int, std::uint32_t> sequences_;
    std::unordered_map<int, bool> registered_;
    std::array<SpatialGrid, 3> grids_;
    using Lookup = std::unordered_map<int, const InterestActor *>;
    Lookup lookup_;
    RefreshScratch scratch_;
    float last_fixed_refresh_{-std::numeric_limits<float>::infinity()};

  public:
    float refresh_interval{.5f};
    bool fixed_refresh_due(float now) {
        if (now - last_fixed_refresh_ < refresh_interval)
            return false;
        last_fixed_refresh_ = now;
        return true;
    }
    // Called after binding, before refreshing other viewers; health is the owner's health snapshot.
    std::vector<TargetedPayload> join(const std::string &, const InterestActor &,
                                      std::optional<Payload> health = {});
    void register_entity(int id) { registered_[id] = true; }
    float hysteresis{10}, near_distance{15}, mid_distance{30};
    // Frames between movement updates per distance tier: 15, 7.5 and 3 Hz at 30 frames per second.
    // The viewer's own entity ignores the tiers and is always sent every frame.
    int near_divisor{2}, mid_divisor{4}, far_divisor{10}, max_ghosts{30};
    // Capped NPCs visible to one viewer, except during an admin observation. Zero shows none of them; a negative value removes the limit.
    static constexpr int unlimited_npcs = -1;
    int max_npcs{30};
    // Appends the actor's spawn snapshots, after any InterestActor::spawn_snapshots. A refresh calls it
    // only for actors that become visible to some viewer, at most once per actor.
    std::function<void(const InterestActor &, std::vector<Payload> &)> spawn_snapshot_source;
    // Actors and viewers are supplied in GatewayEntities dictionary order, excluding prewarms.
    std::vector<TargetedPayload> refresh_interest(std::span<const InterestActor>,
                                                  std::span<const InterestViewer>, float unscaled_time);
    void refresh_interest(std::span<const InterestActor>, std::span<const InterestViewer>, float unscaled_time,
                          std::vector<TargetedPayload> &out);
    std::vector<TargetedPayload> refresh_session(std::span<const InterestActor>, const InterestViewer &,
                                                 float unscaled_time);
    std::vector<TargetedPayload> to_viewers(int, const Payload &) const;
    std::vector<TargetedPayload> publish(const MovementEmission &, std::uint32_t frame,
                                         std::optional<std::uint32_t> ghost_sequence = {});
    using MovementSend = std::function<void(const std::string &, const Payload &)>;
    void publish_to(const MovementEmission &, std::uint32_t frame, const MovementSend &,
                    std::optional<std::uint32_t> ghost_sequence = {});
    std::size_t visible_count(const std::string &session) const {
        const auto it = states_.find(session);
        return it == states_.end() ? 0 : it->second.current.count();
    }
    std::vector<int> visible_entities(const std::string &session) const {
        std::vector<int> ids;
        if (const auto it = states_.find(session); it != states_.end())
            for (int id : it->second.current) ids.push_back(id);
        return ids;
    }
    void leave(const std::string &);
    std::vector<TargetedPayload> unregister_entity(int);
    std::uint32_t sequence(int) const;

  private:
    void select(std::vector<Candidate> &, int, const VisibilitySet<int> &);
    void select_npcs(const std::vector<Candidate> &, const VisibilitySet<int> &);
    void refresh(const Lookup &, std::span<const InterestViewer>, float, std::vector<TargetedPayload> &);
};
} // namespace seamless::zone
