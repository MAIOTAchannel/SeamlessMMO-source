#pragma once
#include "interest_grid.hpp"
#include <packets.hpp>
#include <variant>
namespace seamless::zone {
using GhostUpdate = netpacket::packets::EntityGhostUpdatePacket;
using GhostRemove = netpacket::packets::EntityGhostRemovePacket;
using GhostControl = std::variant<GhostUpdate, GhostRemove>;
struct GhostEpoch {
    std::string manager;
    std::int64_t generation{};
    bool operator==(const GhostEpoch &) const = default;
};
enum class GhostDecision { reject, apply, heartbeat, replace };
struct OwnedGhost {
    GhostUpdate pose;        // id, type, session, snapshot and local pose filled by caller
    std::uint64_t lifecycle; // stable per entity allocation, independent of entity ID
};
// XZ rectangle in the zone's local coordinates.
struct GhostArea {
    float min_x, max_x, min_z, max_z;
};
class GhostSystem {
    struct Version {
        int zone;
        GhostEpoch source;
        std::uint64_t generation, sequence;
        bool removed;
    };
    struct Owned {
        std::uint64_t lifecycle, generation, sequence;
        GhostUpdate published; // last pose sent
        float published_at;
    };
    struct Record {
        GhostUpdate packet;
        float last_update;
    };
    std::unordered_map<int, Version> versions_;
    std::unordered_map<int, GhostEpoch> active_;
    VisibilitySet<std::string> retired_;
    VisibilityMap<int, Record> ghosts_;
    std::unordered_map<std::string, int> sessions_;
    std::unordered_map<int, Owned> owned_;
    VisibilitySet<int> last_;
    std::uint64_t next_generation_;
    float next_broadcast_{};
    GhostEpoch local_epoch_, published_source_;
    bool near_border(const GhostUpdate &, bool published) const;
    bool accept_source(int zone, const GhostEpoch &);
    bool continues(const GhostUpdate &) const;
    void erase_object(int id);

  public:
    explicit GhostSystem(std::uint64_t utc_ticks)
        : next_generation_(utc_ticks), local_epoch_{"", static_cast<std::int64_t>(utc_ticks)} {}
    float interval{.1f}, timeout{3};
    // An entity whose pose has not changed is repeated only this often. Zero repeats it every interval.
    // publish() never waits longer than a third of the timeout, which the receiving zones share.
    float heartbeat{};
    // Areas of the neighbouring zones. When set, only entities within border_margin of one of them are
    // published. A published entity is kept for a few metres more so that it does not flicker.
    std::vector<GhostArea> neighbour_areas;
    float border_margin{80};
    static constexpr float border_retention = 10;
    // Sends every current pose on the next publish, for a Gateway that has not seen them.
    void republish();
    bool broadcast_due(float now) const { return now >= next_broadcast_; }
    static bool newer(std::uint64_t a, std::uint64_t b) { return a != b && a - b < (UINT64_C(1) << 63); }
    GhostDecision accept_update(const GhostUpdate &);
    GhostDecision receive(const GhostUpdate &, bool gateway, int own_zone, bool local_session, float now);
    bool receive(const GhostRemove &, bool gateway);
    void remove_session(const std::string &);
    void retire(int);
    std::optional<int> session_entity(const std::string &) const;
    GhostEpoch observe_source(const std::string &manager, std::int64_t utc_ticks);
    std::optional<GhostUpdate> display(int) const;
    // Whether this update brings a displayed ghost to rest. Call before receive() stores it.
    bool comes_to_rest(const GhostUpdate &) const;
    std::vector<int> sweep(float now);
    std::vector<GhostControl> publish(float now, bool connected, int zone, const GhostEpoch &,
                                      std::span<const OwnedGhost>);
};
} // namespace seamless::zone
