#include <seamless/gateway/placement_npc.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/placement_selection.hpp>
#include <seamless/gateway/placement_rpc.hpp>
#include <packets.hpp>
#include <seamless/gameshared/zone_geometry.hpp>
#include <cmath>
#include <limits>

namespace seamless::gateway {
namespace {
using netpacket::packets::NpcTransferPacket;
struct Result {
    PendingNpcRelay relay;
    std::optional<Endpoint> address;
};
bool finite(const NpcTransferPacket &p) {
    return std::isfinite(p.spawn_x) && std::isfinite(p.spawn_y) && std::isfinite(p.spawn_z) &&
           std::isfinite(p.velocity_x) && std::isfinite(p.velocity_y) && std::isfinite(p.velocity_z) &&
           std::isfinite(p.remaining_lifetime_sec);
}
void relay_packet(Ports &ports, const PendingNpcRelay &relay, const ZoneConnection &zone) {
    auto p = *relay.packet;
    const auto a = relay.source_frame, b = zone.coordinate_frame;
    const gameshared::ZoneCoordinateFrame source{{a.origin_x,a.origin_y,a.origin_z}};
    const gameshared::ZoneCoordinateFrame target{{b.origin_x,b.origin_y,b.origin_z}};
    const auto position = source.translate_to(target,{p.spawn_x,p.spawn_y,p.spawn_z});
    if (!position) return;
    p.spawn_x = (*position)[0];
    p.spawn_y = (*position)[1];
    p.spawn_z = (*position)[2];
    ports.send_control(zone.peer, p);
}
void resolve(Ports &ports, Result r) {
    auto &zones = ports.state.zones;
    const auto &name = r.relay.packet->target_zone_name;
    if (auto *zone = zones.find_by_name(name)) return relay_packet(ports, r.relay, *zone);
    if (!r.address) return;
    if (auto *zone = zones.cache_name_from_address(name, *r.address)) return relay_packet(ports, r.relay, *zone);
    auto &routes = ports.state.routes;
    if (auto it = zones.pending.find(*r.address); it != zones.pending.end()) {
        const auto peer = it->second;
        if (has_pending_zone_connection_work(ports, peer)) {
            routes.npc_relays[peer].push_back(std::move(r.relay));
            return;
        }
        zones.pending.erase(it);
    }
    if (auto peer = ports.connect_zone(r.address->first, r.address->second)) {
        track_outbound_zone(ports,*peer);
        zones.pending[*r.address] = *peer;
        routes.npc_relays[*peer] = {std::move(r.relay)};
    }
}
}
void flush_pending_npcs(Ports &ports, const ZoneConnection &zone) {
    auto pending = ports.state.routes.npc_relays.extract(zone.peer);
    if (!pending.empty())
        for (auto &relay : pending.mapped()) relay_packet(ports, relay, zone);
}
void register_placement_npc(Ports &ports) {
    auto queue = std::make_shared<CompletionQueue<Result>>();
    auto handle = [&ports, queue](PacketSource src, const NpcTransferPacket &packet) {
        auto *source = ports.state.zones.find_by_peer(src.peer);
        if (!source || !finite(packet) || trim_zone_name(packet.target_zone_name).empty())
            return;
        PendingNpcRelay relay{std::make_shared<NpcTransferPacket>(packet), source->coordinate_frame};
        if (auto *zone = ports.state.zones.find_by_name(packet.target_zone_name))
            return relay_packet(ports, relay, *zone);
        submit_zone_query(ports, [metric = ports.metrics ? std::optional(ports.metrics->at("gateway_zonemanager_getzone_duration_seconds")) : std::nullopt, queue, relay, address = ports.config.zone_manager_address,
                              generation = ports.state.generation](std::stop_token stop) mutable {
            if (stop.stop_requested()) return;
            auto started = std::chrono::steady_clock::now();
            Result result{relay, {}};
            try {
                zone_rpc::GetZoneRequest request;
                request.set_preferred_zone_name(relay.packet->target_zone_name);
                auto reply = placement_get_zone(address, request, "", {}, {}, false, stop);
                if (reply.found() && reply.has_zone() && reply.zone().port() >= 0 && reply.zone().port() <= 65535)
                    result.address.emplace(reply.zone().ip(), static_cast<std::uint16_t>(reply.zone().port()));
            } catch (const std::exception &) {}
            if (metric) metric->observe(std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count(), {"async"});
            queue->push(generation, std::move(result));
        });
    };
    for (auto side : {SocketSide::client, SocketSide::zone}) ports.subscribe<NpcTransferPacket>(side, 1, handle);
    ports.on(Stage::npc_query, [queue, &ports] {
        queue->drain(ports.state.generation, [&ports](Result result) { resolve(ports, std::move(result)); });
    });
}
}

