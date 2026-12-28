#pragma once
#include "gateway_session.hpp"
#include "ghost_system.hpp"
#include "entity_registry.hpp"
#include "zone_router.hpp"
namespace seamless::zone {
void send_targeted(GatewaySession &, std::span<const TargetedPayload>);
void send_ghost_controls(GatewaySession &, std::span<const lnl::NetPeer>, std::span<const GhostControl>);
// The longest connected Gateway. Another one joining does not change the choice.
std::optional<lnl::NetPeer> primary_gateway(std::span<const lnl::NetPeer>);
void dispatch_gameplay(GatewaySession &, std::span<const lnl::NetPeer> connected_in_order,
                       const OutgoingPacket &);
class GatewayInterest {
    struct Settings {
        float distance;
        int cap;
    };
    GatewaySession &gateway_;
    InterestGrid &grid_;
    std::unordered_map<std::string, Settings> settings_;
    std::unordered_map<std::string, Observation> observations_;
    std::vector<InterestActor> actors_;
    std::vector<InterestViewer> viewers_;
    std::vector<TargetedPayload> packets_;

  public:
    // Returns pose and the currently available admin/health/telegraph snapshots in C# order.
    using Lookup = std::function<std::optional<InterestActor>(int)>;
    int max_players{30};
    float max_distance{50};
    GatewayInterest(GatewaySession &gateway, InterestGrid &grid) : gateway_(gateway), grid_(grid) {}
    void refresh_interest(const Lookup &, float now);
    void set_settings(const wire::NetworkPackets::Entity::PlayerInterestSettingsPacket &, const Lookup &,
                      float now);
    void observe(const std::string &, Vec3, float radius, float now);
    void leave(const std::string &, int id);

  private:
    void actors(const Lookup &, std::vector<InterestActor> &);
    std::optional<InterestViewer> viewer(const std::string &, int, float now);
};
struct BoundaryVitals {
    std::optional<std::pair<int, int>> player_health;
    int npc_health{-1}, damage{}, faction{};
    float remaining{-1};
};
bool dispatch_route(GatewaySession &, const RouteAction &, const BoundaryVitals & = {});
// Ghosts have a registry pose only, with no simulation, AI or collider membership.
class GhostPresentation {
    GatewaySession &gateway_;
    InterestGrid &interest_;
    EntityRegistry &registry_;
    GhostSystem &streams_;
    std::function<bool(const std::string&)> prefab_available_;
    std::unordered_map<int, std::uint64_t> display_generations_;
    std::vector<lnl::NetPeer> publish_targets_;
    void erase(int);

  public:
    // Publishes to primary_gateway() alone instead of every Gateway. Off by default because a Gateway
    // relays only the ghosts it receives itself, and only while it holds the zone's relay lease. The Zone
    // cannot see who holds it, so enable this only with Gateways that move the lease to the receiver.
    bool single_gateway{};
    GhostPresentation(GatewaySession &gateway, InterestGrid &interest, EntityRegistry &registry,
                      GhostSystem &streams, std::function<bool(const std::string&)> prefab_available = {})
        : gateway_(gateway), interest_(interest), registry_(registry), streams_(streams),
          prefab_available_(std::move(prefab_available)) {}
    void receive(lnl::NetPeer, const GhostUpdate &, int own_zone, float unscaled_time, std::uint32_t frame);
    void receive(lnl::NetPeer, const GhostRemove &);
    void remove_session(const std::string &);
    void sweep(float unscaled_time);
    using OwnedPose = std::function<std::optional<OwnedGhost>(int)>;
    void publish(float now, int zone, const GhostEpoch &, const OwnedPose &);
};
} // namespace seamless::zone
