#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/recovery.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/placement_releases.hpp>
#include <seamless/gateway/placement_npc.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/topology.hpp>
#include <seamless/common/crypto.hpp>
#include <packets.hpp>
#include <cmath>
#include <iostream>

namespace seamless::gateway {
namespace {
using namespace netpacket::packets;

bool canonical_boot_id(std::string_view value) {
    return value.size() == 32 && value.find_first_not_of("0123456789abcdef") == value.npos &&
           value.find_first_not_of('0') != value.npos;
}

template<int Version, class Packet>
void subscribe_registration(Ports &ports, SocketSide side, std::shared_ptr<std::int64_t> attempt, ZoneRegistrationAuthority verify) {
    ports.subscribe<Packet>(side, 1, [&ports, attempt, verify](PacketSource source, const Packet &packet) {
        auto disconnect = [&] {
            if (ports.disconnect) ports.disconnect(source.peer);
        };
        auto reject = [&](std::string reason) {
            ports.send_control(source.peer, ZoneRegisterAckPacket{packet.zone_id, false, std::move(reason)});
            disconnect();
        };
        // GatewaySecurityOptions requires remote progress for the executable.
        if constexpr (Version == 1) {
            reject("ZoneRegister3 or newer is required for remote progress.");
        } else {
            if (source.peer.side != SocketSide::zone) return disconnect();
            if (!common::fixed_time_equal(packet.server_secret, ports.config.server_secret))
                return reject("Invalid server secret.");
            if (packet.protocol_version != Version)
                return reject("ZoneRegister" + std::to_string(Version) + " protocol version is invalid.");
            auto zone = std::make_shared<ZoneConnection>();
            if constexpr (Version >= 3) {
                if (!canonical_boot_id(packet.boot_lifecycle_id))
                    return reject("ZoneRegister" + std::to_string(Version) + " requires a canonical boot lifecycle id.");
                zone->boot_lifecycle_id = packet.boot_lifecycle_id;
                zone->is_adventure_mode = packet.is_adventure_mode;
            }
            if constexpr (Version == 4) {
                if (packet.coordinate_protocol_version != 1 || !std::isfinite(packet.origin_x) ||
                    !std::isfinite(packet.origin_y) || !std::isfinite(packet.origin_z))
                    return reject("Invalid coordinate frame.");
                zone->coordinate_frame = {packet.origin_x, packet.origin_y, packet.origin_z};
            }
            if (!dotnet_is_null_or_whitespace(packet.zone_name)) {
                if (auto old = ports.state.zones.find_by_name(packet.zone_name); old && is_current_zone_registration(ports, *old)) {
                    auto a = old->coordinate_frame, b = zone->coordinate_frame;
                    if (a.origin_x != b.origin_x || a.origin_y != b.origin_y || a.origin_z != b.origin_z)
                        return reject("Coordinate origin conflicts with logical zone.");
                }
            }
            if (packet.zone_generation <= 0) return reject("Zone generation is required.");
            if constexpr (Version == 2) return reject("Boot lifecycle identity is required.");
            if (!verify(ports, packet.zone_id, packet.zone_manager_id, packet.zone_name,
                                          packet.zone_generation))
                return reject("Zone authority could not be verified.");
            const auto endpoint = ports.peer_endpoint(source.peer);
            if (!endpoint) return disconnect();
            zone->zone_id = packet.zone_id;
            zone->zone_manager_id = packet.zone_manager_id;
            zone->zone_generation = packet.zone_generation;
            zone->zone_name = packet.zone_name;
            zone->is_adventure_mode |= packet.zone_name.starts_with("AdventureTrail");
            zone->peer = source.peer;
            zone->connection_attempt = *attempt = static_cast<std::int64_t>(static_cast<std::uint64_t>(*attempt) + 1);
            ports.entropy.fill(zone->registration_reference);
            // Guid.NewGuid().ToByteArray() uses the little-endian layout of the first three fields.
            auto &guid = zone->registration_reference;
            guid[7] = (guid[7] & std::byte{0x0f}) | std::byte{0x40};
            guid[8] = (guid[8] & std::byte{0x3f}) | std::byte{0x80};
            zone->host_generation = static_cast<std::int64_t>(ports.state.generation);
            ports.state.zones.publish_registration(*endpoint, zone, ports.invalidate_events);
            remove_pending_gather_recovery_zone(ports, source.peer);
            zone_registration_published(ports, source.peer);
            ports.send_control(source.peer, ZoneRegisterAckPacket{packet.zone_id, true, {}});
            request_initial_cleanup_ack_retry_for_zone(ports, *zone);
            notify_zone_event_registration(ports, *zone);
            notify_recovery_registration(ports, *zone);
            notify_remote_transfer_authority(ports, *zone);
            notify_gather_recovery_and_pump_cleanup(ports, *zone);
            complete_waiting_zone_joins(ports, *zone);
            flush_pending_npcs(ports, *zone);
        }
    });
}
}

void register_placement(Ports &ports) { register_placement(ports, verify_zone_registration); }
void register_placement(Ports &ports, ZoneRegistrationAuthority verify) {
    register_player_zone_queries(ports);
    register_placement_npc(ports);
    auto attempt = std::make_shared<std::int64_t>(0);
    for (auto side : {SocketSide::client, SocketSide::zone}) {
        // GatewayServer.cs:8102-8108: the published Remote configuration ignores legacy readiness.
        ports.subscribe<TransferReadyPacket>(side, 1, [](PacketSource, const TransferReadyPacket &packet) {
            std::cout << "TransferReady ignored in remote progress mode: session=" << packet.session_id << std::endl;
        });
        ports.subscribe<ZonePrewarmCancelPacket>(side, 1, [&ports](PacketSource source, const ZonePrewarmCancelPacket &packet) {
            auto *s = ports.state.sessions.find_by_id(packet.session_id);
            if (!s || s->zone_peer != source.peer || s->is_transfer_pending) return;
            auto &queries = ports.state.routes.queries;
            if (auto it = queries.find(s->session_id); it != queries.end()) {
                auto &version = it->second.query_version;
                if (version == std::numeric_limits<std::int32_t>::max())
                    throw std::overflow_error("Zone query version overflow");
                s->last_zone_query_version = std::max(s->last_zone_query_version, ++version);
            }
            if (!s->prewarm_zone_peer) return;
            ports.send_control(*s->prewarm_zone_peer, ClientLeavePacket{s->session_id, true});
            s->prewarm_zone_peer.reset();
            s->prewarm_zone_id = -1;
            s->prewarm_zone_name.clear();
        });
        subscribe_registration<4, ZoneRegister4Packet>(ports, side, attempt, verify);
        subscribe_registration<3, ZoneRegister3Packet>(ports, side, attempt, verify);
        subscribe_registration<2, ZoneRegister2Packet>(ports, side, attempt, verify);
        subscribe_registration<1, ZoneRegisterPacket>(ports, side, attempt, verify);
    }
}
}

namespace seamless::gateway {
void start_remote_initial_zone_join(Ports &ports, std::shared_ptr<GatewaySession> session) {
    const auto consumer = session->remote_progress_consumer;
    auto reject = [&](const char *reason) {
        terminate_session(ports, session);
        ports.send_control(session->client_peer, netpacket::packets::SessionRejectedPacket{reason});
    };
    if (!consumer || consumer->user_id != session->user_id ||
        consumer->routing_owner_fencing_token != session->ownership_fencing_token) {
        release_fresh_auth_drain_session(ports,*session);
        return reject("ProgressUnavailable");
    }
    if (handle_initial_join_recovery(ports,session)) return;
    if (session->remote_recovery_placement_hint || has_active_admission_by_user(ports,session->user_id))
        return reject("RecoveryRequired");
    session->remote_guild_consumer = std::make_shared<RemoteGuildConsumer>(RemoteGuildConsumer{*consumer});
    session->remote_friend_consumer = std::make_shared<RemoteFriendConsumer>(RemoteFriendConsumer{*consumer});
    ports.state.sessions.publish_session(session);
    if (!stage_initial_cleanup_if_needed(ports,session)) query_initial_zone(ports,*session);
}
}
