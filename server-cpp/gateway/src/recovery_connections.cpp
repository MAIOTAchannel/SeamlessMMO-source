#include <seamless/gateway/recovery_connections.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/session.hpp>

namespace seamless::gateway {
void ensure_recovery_connection(Ports &ports, std::string_view manager, std::string_view name,
                                const Endpoint &address) {
    auto &zones = ports.state.zones;
    const auto *registered = zones.find_by_manager(manager);
    if (registered && is_current_zone_registration(ports, *registered) && registered->zone_name == name)
        return;
    const auto *at_address = zones.find_by_address(address);
    if (at_address && is_current_zone_registration(ports, *at_address))
        return;
    if (auto pending = zones.pending.find(address); pending != zones.pending.end()) {
        if (!ports.peer_connection_state || !peer_was_disconnected(ports.peer_connection_state(pending->second)))
            return;
        zones.pending.erase(pending);
    }
    std::optional<PeerKey> peer;
    try {
        peer = ports.connect_zone(address.first, address.second);
    } catch (...) {
        return;
    }
    if (peer) {
        track_outbound_zone(ports, *peer);
        zones.pending[address] = *peer;
    }
}
}
