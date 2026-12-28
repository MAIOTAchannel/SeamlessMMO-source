#pragma once
#include "ports.hpp"
#include "event_policy.hpp"
#include <set>

namespace seamless::netpacket::packets { struct PlayerEntityBinding2Packet; }
namespace seamless::gateway {
void on_player_entity_binding2(Ports &, PeerKey, const netpacket::packets::PlayerEntityBinding2Packet &);
bool resolve_gameplay_entity(Ports &, const GatewaySession &, std::int32_t entity, std::int32_t &target);
bool is_current_gameplay_entity(Ports &, const GatewaySession &, std::int32_t entity);
class Transport final : public SendPort {
    std::shared_ptr<EventPolicy> policy_;
    lnl::NetManager client_, zone_;
    std::string key_;
    std::map<std::pair<SocketSide, lnl::NetPeer>, PeerKey> peers_;
    std::uint64_t incarnation_{};
    std::set<PeerKey> connected_;
    std::size_t client_connections_{};
    GatewayMetrics *metrics_{};
    bool client_pending_{}, zone_pending_{};
    lnl::NetManager &manager(SocketSide side);
    PeerKey track(SocketSide, lnl::NetPeer);
    struct NoRouteLog { common::AuthTime last; std::uint32_t suppressed{}; };
    std::map<std::uint32_t, NoRouteLog> no_route_logs_;
    netpacket::NetDataWriter canonical_, translated_; // Buffers of relay_gameplay, reused by every packet.
    void relay_gameplay(Ports &, PacketSource, lnl::View);

  public:
    explicit Transport(std::string connection_key, std::shared_ptr<EventPolicy> policy = {});
    std::size_t connected_count() const { return connected_.size(); }
    void start(std::uint16_t client_port, std::uint16_t zone_port);
    std::uint16_t local_port(SocketSide side) { return manager(side).local_port(); }
    void stop();
    void bind(Ports &);
    bool disconnect(PeerKey);
    bool activate_events(PeerKey);
    void invalidate_events(PeerKey);
    std::optional<std::size_t> reliable_queue(PeerKey, unsigned channel, bool ordered = true);
    std::optional<int> rtt_ms(PeerKey);
    void poll(SocketSide, Ports &);
    std::optional<PeerKey> connect_zone(const std::string &host, std::uint16_t port);
    std::function<void(PeerKey, const lnl::Event &)> peer_event;
    bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override;
    void flush() override;
    lnl::Statistics statistics(SocketSide side) { return manager(side).statistics(); }
};
} // namespace seamless::gateway
