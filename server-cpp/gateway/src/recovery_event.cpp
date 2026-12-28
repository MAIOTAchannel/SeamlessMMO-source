#include <seamless/gateway/recovery_event.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/gameshared/zone_geometry.hpp>
#include <packets.hpp>

namespace seamless::gateway {
bool send_zone_event(Ports &ports, PeerKey peer, const netpacket::packets::ZoneProgressEventTerminal2Packet &packet) {
    if (!ports.zone_event_capability_current || !ports.zone_event_capability_current(peer) || !gameshared::valid_gateway_control_packet(packet))
        return false;
    try {
        const auto queued = ports.reliable_queue(peer, 3, true);
        if (!queued || *queued >= 64)
            return false;
        netpacket::NetDataWriter writer;
        write_packet_or_throw(writer, packet);
        if (writer.bytes().size() > gameshared::BoundedEventChannelCapacity::maximum_serialized_bytes)
            return false;
        return ports.send.enqueue(peer, writer.bytes(), 3, lnl::DeliveryMethod::reliable_ordered);
    } catch (...) {
        ports.invalidate_events(peer);
        try { ports.disconnect(peer); } catch (...) {}
        return false;
    }
}
}
