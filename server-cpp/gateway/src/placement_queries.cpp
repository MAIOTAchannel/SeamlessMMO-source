#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/admin.hpp>
#include <seamless/gateway/placement_rpc.hpp>
#include <seamless/gateway/placement_releases.hpp>
#include <seamless/gateway/placement_selection.hpp>
#include <seamless/gateway/placement_fence.hpp>
#include <seamless/gateway/progress_snapshot.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/placement_progress.hpp>
#include <seamless/gateway/recovery.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/topology.hpp>
#include <packets.hpp>
#include <cmath>
#include <iostream>
#include <set>

namespace seamless::gateway {
using namespace netpacket::packets;
struct PlayerZoneResult {
    PendingJoin join;
    std::optional<PeerKey> source;
    QueryFence fence;
    std::optional<zone_rpc::ZoneInfo> info;
};
class PlacementRuntime {
public:
    std::shared_ptr<CompletionQueue<PlayerZoneResult>> completed = std::make_shared<CompletionQueue<PlayerZoneResult>>();
    std::shared_ptr<PlacementReleases> releases;
    // Each C# GetZoneAsync starts at dispatch. A blocked NPC lookup cannot hold up a login.
    struct Call {
        std::promise<void> done;
        std::future<void> exited{done.get_future()};
        std::jthread worker;
    };
    std::list<Call> calls;
    bool accepting{};
    bool reap(JoinDeadline deadline) {
        calls.remove_if([deadline](Call &call) {
            if (call.exited.wait_until(deadline) != std::future_status::ready) return false;
            call.exited.get();
            return true;
        });
        return calls.empty();
    }
    std::stop_source cancellation;
    std::shared_ptr<NormalPlacementTransport> progress_transport;
    std::set<PeerKey> outbound, connected, hello_sent;
    common::DotnetDictionary<PeerKey, common::AuthTime, common::DotnetRuntime::net10, IndexHash> activation;

};
std::shared_ptr<NormalPlacementTransport> create_progress_placement_transport(Ports &,NormalProgressHttp &client) {
    return std::make_shared<NormalPlacementTransport>(client);
}
void create_progress_placements(Ports &p,const std::shared_ptr<NormalPlacementTransport> &transport) {
    p.placement->progress_transport=transport;
    open_progress_placement_bridge(p,transport);
}
void dispose_progress_placements(Ports &p) noexcept {
    close_progress_placement_bridge(p);
    if (p.placement) p.placement->progress_transport.reset();
}
void submit_zone_query(Ports &p, std::function<void(std::stop_token)> work) {
    auto &runtime = *p.placement;
    if (!runtime.accepting) return;
    auto &call = runtime.calls.emplace_back();
    try {
        call.worker = std::jthread([&call, work = std::move(work), token = runtime.cancellation.get_token()]() {
            try {
                work(token);
                call.done.set_value_at_thread_exit();
            } catch (...) {
                call.done.set_exception_at_thread_exit(std::current_exception());
            }
        });
    } catch (...) {
        runtime.calls.pop_back();
        throw;
    }
}
namespace {
void error(Ports &p) {
    if (p.metrics) p.metrics->at("gateway_zone_transfers_total").add(1, {"error"});
}
void reject(Ports &p, std::shared_ptr<GatewaySession> s, std::string reason) {
    terminate_session(p, s);
    p.send_control(s->client_peer, SessionRejectedPacket{std::move(reason)});
}
void start_query(Ports &p, GatewaySession &s, PendingJoin pending, std::optional<PeerKey> source,
                 std::string preferred, std::string excluded) {
    pending.session = {s.session_id, s.auth_session_id, s.user_id};
    auto indexed = p.state.sessions.retain_by_id(s.session_id);
    pending.session_reference = indexed.get() == &s ? indexed : retain_normal_replacement_successor(p,s);
    pending.session_generation = s.remote_attempt_generation;
    pending.owner_fencing_token = s.ownership_fencing_token;
    if (s.last_zone_query_version == INT32_MAX) throw std::overflow_error("Zone query version overflow");
    QueryFence fence{s.ownership_fencing_token, ++s.last_zone_query_version};
    p.state.routes.queries[s.session_id] = fence;
    submit_zone_query(p, [metric = p.metrics ? std::optional(p.metrics->at("gateway_zonemanager_getzone_duration_seconds")) : std::nullopt, queue = p.placement->completed, address = p.config.zone_manager_address,
                      generation = p.state.generation, pending = std::move(pending), preferred = std::move(preferred),
                      excluded = std::move(excluded), source, fence](std::stop_token stop) mutable {
        if (stop.stop_requested()) return;
        auto started = std::chrono::steady_clock::now();
        PlayerZoneResult result{std::move(pending), source, fence, {}};
        zone_rpc::GetZoneRequest request;
        request.set_preferred_zone_name(std::move(preferred));
        request.set_excluded_zone_name(std::move(excluded));
        try {
            auto reply = placement_get_zone(address, request, result.join.session.session_id, fence,
                                            result.join.failed_manager_ids, result.join.recovery, stop);
            if (reply.found() && reply.has_zone()) result.info = reply.zone();
        } catch (const std::exception &) {}
        if (metric) metric->observe(std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count(), {"async"});
        queue->push(generation, std::move(result));
    });
}
bool current(Ports &p, const PendingJoin &j, const GatewaySession &s) {
    if (j.session_reference.lock().get() != &s ||
        (p.state.sessions.find_by_id(s.session_id) != &s && retain_normal_replacement_successor(p, s).get() != &s)) return false;
    return j.session.auth_session_id == s.auth_session_id && j.session.user_id == s.user_id &&
        j.session_generation == s.remote_attempt_generation && j.owner_fencing_token == s.ownership_fencing_token &&
        j.owner_fencing_token > 0 && !is_normal_disconnect_pending(p,s);
}
void complete(Ports &p, const PendingJoin &j, GatewaySession &s, const ZoneConnection &zone) {
    if (j.initial) {
        if (s.zone_peer || pending_remote_zone_admission(p,s.session_id)) return;
        if (remote_initial_cleanup_slots_used(p) >= 32) {
            if (auto original = j.session_reference.lock()) reject(p,original,"ProgressUnavailable");
            return;
        }
        dispatch_remote_initial_placement(p,s,zone);
        return;
    }
    if (j.prewarm) return; // GatewayServer.cs:8227-8233, Remote skips legacy ClientJoin prewarm.
    if (j.recovery) {
        if (!s.is_recovering || s.zone_peer || s.recovery_generation != j.recovery_generation ||
        s.recovery_excluded_zone_manager_ids.contains_key(zone.zone_manager_id)) return;
        s.is_transfer_pending = true;
        s.pending_transfer_zone_peer = zone.peer;
        s.pending_transfer_zone_id = zone.zone_id;
        s.pending_transfer_zone_name = zone.zone_name;
        s.pending_transfer_started_utc = p.clock.utc();
        s.next_transfer_sequence = static_cast<std::int32_t>(static_cast<std::uint32_t>(s.next_transfer_sequence)+1U);
        s.pending_transfer_sequence = s.next_transfer_sequence;
        s.recovery_attempt_zone_manager_id = zone.zone_manager_id;
        s.pending_transfer_payloads.clear();
        if (!s.remote_progress_snapshot) return;
        auto *status = s.remote_progress_snapshot->fields.if_contains("Status");
        auto *level = status && status->is_object() ? status->as_object().if_contains("Level") : nullptr;
        if (!level || !level->is_int64()) return;
        auto n = level->as_int64();
        if (n <= 0 || n > (INT32_MAX-100)/20+1) return;
        ClientJoinPacket packet;
        packet.session_id = s.session_id;
        packet.user_id = s.user_id;
        packet.transfer_sequence = s.pending_transfer_sequence;
        packet.is_zone_transfer = true;
        packet.max_health = static_cast<int>(100+(n-1)*20);
        packet.attack = static_cast<int>(10+(n-1)*2);
        packet.current_health = s.remote_current_health < 0 ? packet.max_health :
            std::clamp(s.remote_current_health,0,packet.max_health);
        s.remote_current_health = packet.current_health;
        s.remote_maximum_health = packet.max_health;
        // Recovery queries originate in the replacement frame (no source frame).
        packet.spawn_x = j.spawn[0]; packet.spawn_y = j.spawn[1]; packet.spawn_z = j.spawn[2];
        packet.velocity_x = j.velocity[0]; packet.velocity_y = j.velocity[1]; packet.velocity_z = j.velocity[2];
        p.send_control(zone.peer,packet);
        return;
    }
    if (!try_begin_remote_transfer(p,s,j,zone)) {
        s.is_transfer_pending = false;
        clear_pending_transfer(s);
        error(p);
    }
}
bool connect(Ports &p, const Endpoint &addr, const PendingJoin &j) {
    auto &routes = p.state.routes;
    auto &pending = p.state.zones.pending;
    if (auto it = pending.find(addr); it != pending.end()) {
        if (has_pending_zone_connection_work(p, it->second)) {
            routes.handoffs[it->second].push_back(j);
            return true;
        }
        pending.erase(it);
    }
    auto peer = p.connect_zone(addr.first, addr.second);
    if (!peer) return false;
    track_outbound_zone(p,*peer);
    pending[addr] = *peer;
    routes.handoffs[*peer] = {j};
    return true;
}
// A stopping zone asks to move each player to another instance of itself. When none exists, the player is
// logged out through the ordinary disconnect path while the zone is still up, so the placement is retired
// normally instead of being left to lifecycle recovery once the zone exits.
void drain_logout(Ports &p, GatewaySession &s) {
    const auto peer = s.client_peer;
    std::cout << "Drain logout: session=" << s.session_id << ", zone=" << s.current_zone_name << std::endl;
    p.send_control(peer, SessionRejectedPacket{"Zone is restarting."});
    remove_peer(p, peer);
    if (p.disconnect) p.disconnect(peer);
}
void apply(Ports &p, PlayerZoneResult result) {
    auto &j = result.join;
    auto s = j.session_reference.lock();
    if (!s || !p.state.routes.is_current(j.session, result.fence) || !current(p,j,*s) ||
        s->zone_peer != result.source || (j.recovery &&
        (!s->is_recovering || s->recovery_generation != j.recovery_generation))) return;
    p.state.routes.queries.erase(s->session_id);
    if (!result.info) {
        if (j.initial) reject(p,s,"No available zone.");
        else if (j.recovery) schedule_recovery_retry(p,*s,s->recovery_attempt_zone_manager_id);
        else if (j.drain_logout) { s->is_transfer_pending = false; drain_logout(p,*s); }
        else if (!j.prewarm) { s->is_transfer_pending = false; error(p); }
        return;
    }
    auto now = p.clock.utc();
    if (!try_apply_zone_response([&] { return stores(p).session_owners->lookup(s->session_id, p.config.gateway_id, now); },
        s->session_id, p.config.gateway_id, result.fence.owner_fencing_token, now, [&] {
            s->zone_reservation_owner_fencing_token = result.fence.owner_fencing_token;
            s->zone_reservation_query_version = result.fence.query_version;
            const auto &info = *result.info;
            if (j.recovery) s->recovery_attempt_zone_manager_id = info.zone_id();
            auto *zone = p.state.zones.find_by_manager(info.zone_id());
            if (zone && is_current_zone_registration(p, *zone)) return complete(p,j,*s,*zone);
            if (info.port() >= 0 && info.port() <= 65535) {
                Endpoint addr{info.ip(),static_cast<std::uint16_t>(info.port())};
                zone = p.state.zones.find_by_address(addr);
                if (zone && is_current_zone_registration(p, *zone)) return complete(p,j,*s,*zone);
                if (connect(p,addr,j)) return;
            }
            if (j.initial && j.failed_manager_ids.empty() && !trim_zone_name(info.zone_id()).empty()) {
                j.failed_manager_ids.push_back(info.zone_id());
                start_query(p,*s,j,{},{},{});
            } else if (j.initial) reject(p,s,"Failed to connect to zone.");
            else if (j.recovery) schedule_recovery_retry(p,*s,s->recovery_attempt_zone_manager_id);
            else if (!j.prewarm) { s->is_transfer_pending = false; error(p); }
        })) {
        stop_session_after_ownership_loss(p, *s);
    }
}
void transfer(Ports &p, PacketSource src, const ZoneTransferRequestPacket &packet) {
    auto *zone = p.state.zones.find_by_peer(src.peer);
    auto *s = p.state.sessions.find_by_id(packet.session_id);
    if (!zone || !s || is_normal_disconnect_pending(p,*s) || s->zone_peer != src.peer) return;
    PendingJoin j;
    j.session = {s->session_id,s->auth_session_id,s->user_id};
    j.owner_fencing_token = s->ownership_fencing_token;
    j.session_generation = s->remote_attempt_generation;
    j.session_reference = p.state.sessions.retain_by_id(s->session_id);
    j.spawn = {packet.spawn_x,packet.spawn_y,packet.spawn_z};
    j.velocity = {packet.velocity_x,packet.velocity_y,packet.velocity_z};
    j.source_frame = zone->coordinate_frame;
    j.prewarm = packet.is_prewarm;
    auto finite = [](float v) { return std::isfinite(v); };
    if (!std::ranges::all_of(j.spawn,finite) || !std::ranges::all_of(j.velocity,finite)) return;
    bool named = !trim_zone_name(packet.target_zone_name).empty();
    j.drain_logout = !j.prewarm && named && packet.target_zone_name == zone->zone_name;
    if (!j.prewarm) {
        if (named && !named_starter_town_transfer_allowed(p, zone->zone_name, packet.target_zone_name)) {
            if (j.drain_logout && !s->is_transfer_pending) drain_logout(p,*s);
            return;
        }
        if (s->is_transfer_pending) { try_defer_remote_transfer(p,*s,src.peer,packet); return; }
        s->is_transfer_pending = true;
        s->transfer_start_time_ticks = std::chrono::duration_cast<std::chrono::nanoseconds>(
            p.clock.monotonic().time_since_epoch()).count();
        if (s->prewarm_zone_peer && (!named || s->prewarm_zone_name == packet.target_zone_name)) {
            if (auto *next = p.state.zones.find_by_peer(*s->prewarm_zone_peer)) {
                complete(p,j,*s,*next);
                const auto submitted=p.placement->releases->submit(p,*s);
                if (submitted==PlacementReleases::Submission::full || submitted==PlacementReleases::Submission::closed)
                    std::fputs("[WARN] ZoneManager ReleaseZone was not queued; relying on reservation TTL.\n",stderr);
                return;
            }
        }
    }
    start_query(p,*s,j,src.peer,named ? packet.target_zone_name : "",named ? "" : s->current_zone_name);
}
}
void dispatch_deferred_transfer_request(Ports &ports, PeerKey peer, const ZoneTransferRequestPacket &packet) {
    transfer(ports, PacketSource{peer, 1, lnl::DeliveryMethod::reliable_ordered}, packet);
}
bool ensure_zone_connection(Ports &ports, const Endpoint &endpoint, const PendingJoin &pending) {
    return connect(ports, endpoint, pending);
}
void complete_handoff(Ports &ports, const PendingJoin &pending, GatewaySession &session, const ZoneConnection &zone) {
    complete(ports, pending, session, zone);
}
bool has_pending_zone_connection_work(Ports &p, PeerKey peer) {
    return p.state.routes.handoffs.contains(peer) || p.state.routes.npc_relays.contains(peer) ||
           has_pending_gather_recovery_zone(p, peer);
}
void complete_waiting_zone_joins(Ports &p, const ZoneConnection &zone) {
    auto pending = p.state.routes.handoffs.extract(zone.peer);
    if (pending.empty()) return;
    for (const auto &j : pending.mapped()) {
        auto s = j.session_reference.lock();
        if (!accept_pending_admin_topology_transfer(p, j, zone)) continue;
        bool started = s && current(p, j, *s);
        if (started) complete(p, j, *s, zone);
        complete_pending_admin_topology_transfer(p, j, started);
    }
}
void query_recovery_zone(Ports &p, GatewaySession &s) {
    PendingJoin j;
    j.recovery = true;
    j.recovery_generation = s.recovery_generation;
    j.spawn[1] = 1.5f;
    for (const auto &entry : s.recovery_excluded_zone_manager_ids) j.failed_manager_ids.push_back(entry.first);
    start_query(p,s,std::move(j),{},preferred_recovery_zone(s.recovery_zone_name,s.recovery_retry_count).value_or(""),{});
}
void query_initial_zone(Ports &p, GatewaySession &s) {
    PendingJoin j;
    j.initial = true;
    auto preferred = preferred_zone_name(s.remote_initial_zone_name,s.remote_initial_zone_id,1,p.config.initial_zone);
    start_query(p,s,j,{},preferred.value_or(""),{});
}
namespace {
void send_zone_hello(Ports &p, PeerKey peer) {
    auto &r = *p.placement;
    if (r.connected.contains(peer) && r.outbound.contains(peer) && r.hello_sent.insert(peer).second &&
        !p.send_control(peer, GatewayHelloPacket{p.config.server_secret})) r.hello_sent.erase(peer);
}
}
std::stop_source placement_cancellation(Ports &p) { return p.placement->cancellation; }
void track_outbound_zone(Ports &p, PeerKey peer) {
    p.placement->outbound.insert(peer);
    if (p.peer_is_connected && p.peer_is_connected(peer)) p.placement->connected.insert(peer);
    send_zone_hello(p,peer);
}
void zone_registration_published(Ports &p, PeerKey peer) {
    auto &r = *p.placement;
    r.outbound.erase(peer);
    r.hello_sent.erase(peer);
    if (p.activate_events && !p.activate_events(peer)) {
        auto deadline = p.clock.utc() + std::chrono::seconds(5);
        r.activation[peer] = deadline;
    }
}
std::size_t process_completed_zone_queries(Ports &p) {
    std::size_t processed = 0;
    p.placement->reap(std::chrono::steady_clock::now());
    p.placement->completed->drain(p.state.generation,[&](PlayerZoneResult r) {
        ++processed;
        apply(p, std::move(r));
    });
    return processed;
}
void register_player_zone_queries(Ports &p) {
    p.placement = std::make_shared<PlacementRuntime>();
    register_recovery_sweeps(p);
    auto query_runtime = p.placement;
    p.register_executor("ZoneManager GetZone", {
        [query_runtime] { query_runtime->accepting = false; },
        [query_runtime] { query_runtime->cancellation.request_stop(); },
        [query_runtime](JoinDeadline deadline) { return query_runtime->reap(deadline); }
    });
    p.on(Start::zone_manager, [&p] {
        auto &runtime = *p.placement;
        runtime.cancellation.request_stop();
        runtime.cancellation = std::stop_source{};
        runtime.accepting = true;
        runtime.outbound.clear();
        runtime.connected.clear();
        runtime.hello_sent.clear();
        runtime.activation.clear();
    });
    p.on(Stop::zone_manager,[&p] { p.placement->cancellation.request_stop(); });
    p.peer_events.push_back([&p](PeerKey peer,const lnl::Event &event) {
        if (peer.side != SocketSide::zone) return;
        auto &r = *p.placement;
        if (event.type == lnl::EventType::connected) {
            r.connected.insert(peer);
            send_zone_hello(p,peer);
        } else if (event.type == lnl::EventType::disconnected) {
            r.activation.remove(peer);
            r.connected.erase(peer);
            r.outbound.erase(peer);
            r.hello_sent.erase(peer);
            p.state.zones.erase(peer);
            p.state.routes.npc_relays.erase(peer);
            std::erase_if(p.state.zones.pending,[&](const auto &entry){ return entry.second == peer; });
        }
    });
    p.on(Stage::channel_activation,[&p] {
        auto now = p.clock.utc();
        auto &activation = p.placement->activation;
        std::vector<std::pair<PeerKey, common::AuthTime>> snapshot;
        for (const auto &entry : activation) snapshot.push_back(entry);
        for (auto [peer, deadline] : snapshot) {
            auto *zone = p.state.zones.find_by_peer(peer);
            if (!zone || !is_current_zone_registration(p, *zone) || p.activate_events(peer)) {
                activation.remove(peer);
                continue;
            }
            if (now >= deadline) {
                activation.remove(peer);
                zone->registration_is_current = false;
                remove_peer(p, peer);
                p.disconnect(peer);
            }
        }
    });
    p.placement->releases = register_placement_releases(p);
    p.on(Stage::player_query,[&p] {
        (void)process_completed_zone_queries(p);
    });
    for (auto side : {SocketSide::client,SocketSide::zone})
        p.subscribe<ZoneTransferRequestPacket>(side,1,[&p](PacketSource src,const auto &packet) { transfer(p,src,packet); });
}
}
