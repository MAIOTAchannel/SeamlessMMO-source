#include <seamless/gateway/session.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/recovery.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/placement_selection.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/topology.hpp>
#include <seamless/gateway/session_auth.hpp>
#include <seamless/common/dotnet_dictionary.hpp>
#include <packets.hpp>
#include <iostream>
#include <set>

namespace seamless::gateway {
using namespace netpacket::packets;

class SessionRuntime {
  public:
    common::DotnetDictionary<std::string, std::shared_ptr<PendingNormalReplacement>> replacements;
    StoreTime next_lease_scan{minimum_utc}; // No lease renewal is due before this.
};

std::shared_ptr<PendingNormalReplacement> pending_normal_replacement(Ports &ports, const std::string &user) {
    std::shared_ptr<PendingNormalReplacement> result;
    if (ports.session)
        ports.session->replacements.try_get_value(user, result);
    return result;
}

std::vector<std::shared_ptr<PendingNormalReplacement>> pending_normal_replacements(Ports &ports) {
    std::vector<std::shared_ptr<PendingNormalReplacement>> snapshot;
    if (ports.session) {
        snapshot.reserve(ports.session->replacements.count());
        for (const auto &replacement : ports.session->replacements.values())
            snapshot.push_back(replacement);
    }
    return snapshot;
}

void for_each_pending_normal_replacement(Ports &ports, const std::function<void(PendingNormalReplacement &)> &visit) {
    if (ports.session)
        for (const auto &replacement : ports.session->replacements.values())
            visit(*replacement);
}

void remove_pending_normal_replacement(Ports &ports, const std::string &user, std::string_view retirement_id) {
    auto pending = pending_normal_replacement(ports, user);
    if (pending && pending->retirement_id == retirement_id)
        ports.session->replacements.remove(user);
}

static std::shared_ptr<GatewaySession> begin_hello(Ports &ports, const FreshAuthIncoming &incoming) {
    auto session = std::make_shared<GatewaySession>();
    session->user_id = incoming.user_id;
    session->session_id = incoming.auth_session_id;
    session->auth_session_id = incoming.auth_session_id;
    session->display_name = incoming.display_name;
    session->client_peer = incoming.peer;
    session->current_zone_id = -1;
    session->remote_initial_zone_id = incoming.initial_zone_id;
    session->remote_initial_zone_name = incoming.initial_zone_name;
    auto catalog = current_progress_catalog(ports);
    if (!catalog || !try_begin_hello(ports, session,
            {incoming.user_id, incoming.auth_session_id, incoming.display_name},
            catalog->first, std::move(catalog->second)))
        return {};
    return session;
}

bool try_start_normal_replacement_admission(Ports &ports, PendingNormalReplacement &pending) {
    if (pending.admission_started)
        return true;
    auto session = begin_hello(ports, pending.incoming);
    if (!session)
        return false;
    pending.staged = std::move(session);
    pending.admission_started = true;
    return true;
}

static void record_failure(Ports &ports, const char *operation) {
    if (ports.metrics)
        ports.metrics->at("gateway_realtime_effect_failures_total").add(1, {operation, "exception"});
}

void schedule_ownership_renewal(GatewaySession &session, StoreTime now, StoreDuration lease) {
    // SplitMix64 of the session and the time: a different share of the interval for each session and renewal.
    auto x = std::hash<std::string>{}(session.session_id) ^ static_cast<std::uint64_t>(now.time_since_epoch().count());
    x = (x + 0x9e3779b97f4a7c15ULL) * 0xbf58476d1ce4e5b9ULL;
    x = (x ^ (x >> 27)) * 0x94d049bb133111ebULL;
    x ^= x >> 31;
    const auto interval = (lease.count() + 1) / 3; // Options::renew_interval
    session.ownership_renew_due_utc = now + StoreDuration{interval * static_cast<std::int64_t>(700 + x % 301) / 1000};
    session.ownership_renew_urgent_utc = now + lease / 2;
}

bool acquire_session_ownership(Ports &ports, GatewaySession &session) {
    SessionOwnership owner;
    const auto now = ports.clock.utc();
    try {
        if (stores(ports).session_owners->try_acquire(session.session_id, ports.config.gateway_id,
                session.current_zone_id, now, ports.config.lease, owner)) {
            session.ownership_fencing_token = owner.fencing_token;
            schedule_ownership_renewal(session, now, ports.config.lease);
            return true;
        }
    } catch (const std::exception &) {
        record_failure(ports, "ownership_acquire");
        session.ownership_fencing_token = 0;
        return false;
    }
    session.ownership_fencing_token = 0;
    std::cout << "[WARN] Session ownership is held elsewhere: session=" << session.session_id
              << ", owner=" << owner.gateway_id << ", zone=" << owner.zone_id << '\n';
    return false;
}

bool redis_lost_during_stop(const Ports &ports) {
    return ports.stop_redis_outages && *ports.stop_redis_outages != store_redis_outages;
}

void release_session_ownership(Ports &ports, GatewaySession &session) {
    const auto fence = session.ownership_fencing_token;
    if (!fence || redis_lost_during_stop(ports))
        return;
    try {
        stores(ports).player_presence->try_remove(session.user_id, session.session_id, ports.config.gateway_id, fence);
    } catch (const std::exception &) {
        record_failure(ports, "presence_remove");
    }
    if (redis_lost_during_stop(ports))
        return; // The lease expires by itself.
    try {
        stores(ports).session_owners->try_release(session.session_id, ports.config.gateway_id, fence);
    } catch (const std::exception &) {
        record_failure(ports, "ownership_release");
    }
    session.ownership_fencing_token = 0;
}

bool try_renew_session_ownership(Ports &ports, std::string_view session_id, std::int64_t fence,
                                 int zone, StoreTime now, SessionOwnership &owner) {
    try {
        return stores(ports).session_owners->try_renew(session_id, ports.config.gateway_id, fence,
                                                      zone, now, ports.config.lease, owner);
    } catch (const std::exception &) {
        owner = {};
        record_failure(ports, "ownership_renew");
        return false;
    }
}

SessionOwnershipLookup lookup_session_ownership_safe(Ports &ports, std::string_view id, StoreTime now) {
    try {
        return stores(ports).session_owners->lookup(id, ports.config.gateway_id, now);
    } catch (const std::exception &) {
        record_failure(ports, "ownership_lookup");
        return {};
    }
}

bool try_get_presence_safe(Ports &ports, std::string_view user, StoreTime now, PlayerPresence &value) {
    if (redis_lost_during_stop(ports)) {
        value = {};
        return false;
    }
    try {
        return stores(ports).player_presence->try_get(user, now, value);
    } catch (const std::exception &) {
        value = {};
        record_failure(ports, "presence_get");
        return false;
    }
}

std::vector<PlayerPresence> list_live_presence_safe(Ports &ports, StoreTime now) {
    try {
        return stores(ports).player_presence->list_live(now);
    } catch (const std::exception &) {
        record_failure(ports, "presence_list");
        return {};
    }
}

bool try_upsert_presence_immediate(Ports &ports, const PlayerPresence &value, StoreTime now) {
    try {
        if (stores(ports).player_presence->try_upsert(value, now, ports.config.lease))
            return true;
        if (ports.metrics)
            ports.metrics->at("gateway_realtime_effect_failures_total").add(1, {"presence", "rejected"});
    } catch (const std::exception &) {
        record_failure(ports, "presence");
    }
    return false;
}

static void terminate_session(Ports &ports, std::shared_ptr<GatewaySession> session, bool client_disconnected) {
    release_fresh_auth_drain_session(ports, *session);
    if (ports.session) {
        std::shared_ptr<PendingNormalReplacement> pending;
        if (ports.session->replacements.try_get_value(session->user_id, pending)) {
            auto &replacement = *pending;
            if (replacement.source == session) {
                if (ports.state.sessions.find_by_client(session->client_peer) == session.get())
                    ports.state.sessions.erase_client(session->client_peer);
                ports.state.peers.unlink_all(session->client_peer);
                return;
            }
        }
    }
    if (is_normal_disconnect_pending(ports, *session) ||
        try_retain_normal_replacement_source(ports, session, client_disconnected))
        return;
    auto pending = pending_normal_replacement(ports, session->user_id);
    if (pending && pending->staged == session) {
        pending->staged.reset();
        pending->admission_started = false;
        pending->successor.reset();
        pending->successor_ready_to_complete = false;
    }
    cancel_session(ports, *session);
    cancel_progress_commands(ports, *session);
    auto &table = ports.state.sessions;
    const auto peer = session->client_peer;
    session->remote_guild_consumer.reset();
    session->remote_guild_snapshot.reset();
    session->remote_guild_post_command.reset();
    session->remote_friend_consumer.reset();
    session->remote_friend_snapshot.reset();
    if (auto *ledger = admission_ledger(ports))
        ledger->pending.erase(session->session_id);
    auto &queries = ports.state.routes.queries;
    if (auto it = queries.find(session->session_id); it != queries.end()) {
        if (it->second.query_version == INT32_MAX)
            throw std::overflow_error("Zone query version overflow");
        if (auto current = table.find_by_id(session->session_id))
            current->last_zone_query_version = std::max(current->last_zone_query_version, it->second.query_version + 1);
        queries.erase(it);
    }
    auto &handoffs = ports.state.routes.handoffs;
    for (auto it = handoffs.begin(); it != handoffs.end();) {
        std::erase_if(it->second, [&](const PendingJoin &join) {
            return join.session_reference.lock() == session;
        });
        if (it->second.empty())
            it = handoffs.erase(it);
        else
            ++it;
    }
    if (table.find_by_client(peer) == session.get())
        table.erase_client(peer);
    table.unregister_id(session->session_id, session.get());
    if (ports.stores && stores(ports).sessions)
        stores(ports).sessions->try_unregister(session->session_id, *session);
    table.gameplay_bindings.erase(session->session_id);
    remove_guild_progress_session(ports, session->session_id);
    revoke_adventure_permit_session(ports, session->session_id);
    forget_remote_adventure_operations(ports, *session);
    remove_last_guild_invite_revision(ports, session->session_id);
    remove_party_reconcile_session(ports, session->session_id);
    remove_skill_execution_session(ports, session->session_id);
    std::vector<PeerKey> notified;
    for (const auto &zone : {session->zone_peer, session->pending_transfer_zone_peer,
                             session->prewarm_zone_peer, session->retiring_zone_peer}) {
        if (zone && std::ranges::find(notified, *zone) == notified.end()) {
            notified.push_back(*zone);
            ports.send_control(*zone, ClientLeavePacket{session->session_id, false});
        }
    }
    ports.state.peers.unlink_all(peer);
    std::string group;
    if (handle_party_disconnect(ports, session->user_id, group))
        broadcast_party_state(ports, group);
    if (redis_lost_during_stop(ports))
        return;
    if (handle_guild_disconnect(ports, session->user_id, group))
        broadcast_guild_state(ports, group);
    forget_chat(ports, session->user_id);
    disconnect_session(ports, session);
    release_session_ownership(ports, *session);
}

void terminate_session(Ports &ports, std::shared_ptr<GatewaySession> session) {
    terminate_session(ports, std::move(session), false);
}

static PlayerPresence create_presence(Ports &ports, const GatewaySession &session, StoreTime now) {
    auto vitals = resolve_vitals(ports, session.user_id);
    return {session.user_id, session.session_id, ports.config.gateway_id,
        session.ownership_fencing_token, session.current_zone_manager_id, session.current_zone_name,
        vitals.current_health, vitals.max_health, vitals.current_mana, vitals.max_mana,
        vitals.character_class, now + ports.config.lease};
}

bool try_upsert_presence_immediate(Ports &ports, const GatewaySession &session, StoreTime now) {
    return is_normal_disconnect_pending(ports, session) ||
           try_upsert_presence_immediate(ports, create_presence(ports, session, now), now);
}



static void remove_peer(Ports &ports, PeerKey peer, bool client_disconnected);

void stop_session_after_ownership_loss(Ports &ports, const GatewaySession &session) {
    auto peer = session.client_peer;
    std::cout << "[DBG-DISCONNECT] StopSessionAfterOwnershipLoss session=" << session.session_id
              << " user=" << session.user_id << '\n';
    remove_peer(ports, peer, false);
    if (ports.disconnect) ports.disconnect(peer);
}

static void stop_after_loss(Ports &ports, const std::shared_ptr<GatewaySession> &session) {
    stop_session_after_ownership_loss(ports, *session);
}

void queue_presence_refresh_after_commit(Ports &ports, const std::shared_ptr<GatewaySession> &session, StoreTime now) {
    if (!ports.state.sends.in_transaction()) {
        if (try_upsert_presence_immediate(ports, *session, now))
            publish_party_presence_changed(ports, session->user_id);
        else
            stop_after_loss(ports, session);
        return;
    }
    ports.state.sends.defer_effect(true, [&ports, id=session->session_id, fence=session->ownership_fencing_token] {
        auto current = ports.state.sessions.retain_by_id(id);
        if (!current || current->ownership_fencing_token != fence)
            return true;
        auto presence = create_presence(ports, *current, ports.clock.utc());
        if (try_upsert_presence_immediate(ports, presence, ports.clock.utc()))
            return true;
        stop_after_loss(ports, current);
        return false;
    });
    ports.state.sends.defer_effect(false, [&ports, user=session->user_id] {
        publish_party_presence_changed(ports, user);
        return true;
    });
}

bool renew_session_ownership_now(Ports &ports, const std::shared_ptr<GatewaySession> &session) {
    SessionOwnership owner;
    if (session->ownership_fencing_token &&
        try_renew_session_ownership(ports, session->session_id, session->ownership_fencing_token,
                                    session->current_zone_id, ports.clock.utc(), owner) &&
        try_upsert_presence_immediate(ports, *session, ports.clock.utc()))
        return true;
    stop_after_loss(ports, session);
    return false;
}

static void remove_zone_peer(Ports &ports, PeerKey peer) {
    auto zone = ports.state.zones.retain_by_peer(peer);
    if (zone) {
        auto *indexed = ports.state.zones.find_by_id(zone->zone_id);
        const bool removed_current_id = indexed && indexed->peer == peer;
        auto endpoint = ports.peer_endpoint ? ports.peer_endpoint(peer) : std::nullopt;
        if (endpoint)
            ports.state.zones.erase(peer, *endpoint);
        else
            ports.state.zones.erase(peer);
        if (removed_current_id)
            remove_zone(ports, zone->zone_id);
        for (auto &session : ports.state.sessions.entries()) {
            if (session.zone_peer == peer) {
                session.zone_peer.reset();
                ActiveAdmissionSnapshot snapshot;
                if (!try_get_frozen_active_admission(ports, session, snapshot))
                    begin_recovery(ports, session, zone.get());
            }
            if (session.pending_transfer_zone_peer == peer &&
                !has_dedicated_remote_transfer_obligation(ports, session)) {
                if (session.is_recovering && !session.zone_peer)
                    schedule_recovery_retry(ports, session, zone->zone_manager_id);
                else {
                    session.is_transfer_pending = false;
                    session.pending_transfer_payloads.clear();
                    clear_pending_transfer(session);
                }
            }
            if (session.prewarm_zone_peer == peer) {
                session.prewarm_zone_peer.reset();
                session.prewarm_zone_id = -1;
                session.prewarm_zone_name.clear();
            }
            if (session.retiring_zone_peer == peer) {
                session.retiring_zone_peer.reset();
                session.retiring_zone_until_utc = minimum_utc;
            }
        }
    }
    remove_pending_gather_recovery_zone(ports, peer);
    auto pending = ports.state.routes.handoffs.extract(peer);
    if (!pending.empty()) {
        for (auto &join : pending.mapped()) {
            auto session = join.session_reference.lock();
            if (!session || is_normal_disconnect_pending(ports, *session) ||
                (!retain_normal_replacement_successor(ports, *session) &&
                 ports.state.sessions.find_by_id(session->session_id) != session.get()) ||
                session->remote_attempt_generation != join.session_generation ||
                join.owner_fencing_token <= 0 || session->ownership_fencing_token != join.owner_fencing_token)
                continue;
            if (join.initial) {
                terminate_session(ports, session);
                ports.send_control(session->client_peer, SessionRejectedPacket{"Zone connection failed."});
            } else if (join.recovery)
                schedule_recovery_retry(ports, *session, session->recovery_attempt_zone_manager_id);
            else
                session->is_transfer_pending = false;
        }
    }
    auto relays = ports.state.routes.npc_relays.extract(peer);
    if (!relays.empty())
        std::cout << "NpcTransfer: zone connection failed while " << relays.mapped().size()
                  << " entity(ies) were queued; dropping.\n";
}

static void remove_peer(Ports &ports, PeerKey peer, bool client_disconnected) {
    on_remote_transfer_peer_lost(ports, peer);
    if (peer.side == SocketSide::zone && ports.invalidate_events)
        ports.invalidate_events(peer);
    for (const auto &target : gather_recovery_target_sessions(ports)) {
        if (target->client_peer == peer) {
            remove_gather_recovery_target(ports, *target);
            disconnect_session(ports, target);
        }
    }
    if (peer.side == SocketSide::zone) {
        remove_zone_peer(ports, peer);
        return;
    }
    if (auto session = ports.state.sessions.retain_by_client(peer))
        terminate_session(ports, std::move(session), client_disconnected);
    else {
        cancel_peer(ports, peer);
        for (const auto &pending : ports.session->replacements.values()) {
            auto &replacement = *pending;
            if (replacement.incoming.peer != peer)
                continue;
            if (replacement.staged) {
                if (replacement.successor)
                    terminate_session(ports, replacement.staged);
                else
                    cancel_session(ports, *replacement.staged);
            }
            replacement.staged.reset();
            replacement.admission_started = false;
            replacement.successor.reset();
            replacement.successor_ready_to_complete = false;
        }
    }
}

void remove_peer(Ports &ports, PeerKey peer) {
    remove_peer(ports, peer, true);
}

bool is_current_zone_registration(Ports &ports, const ZoneConnection &zone) {
    return zone.registration_is_current && zone.zone_generation > 0 && ports.state.generation != 0 &&
           zone.host_generation == static_cast<std::int64_t>(ports.state.generation) &&
           zone.connection_attempt > 0 && !session_blank(zone.zone_name) &&
           std::ranges::any_of(zone.registration_reference, [](std::byte b) { return b != std::byte{}; }) &&
           ports.peer_is_connected && ports.peer_is_connected(zone.peer) &&
           ports.state.zones.find_by_peer(zone.peer) == &zone &&
           ports.state.zones.find_by_id(zone.zone_id) == &zone &&
           ports.state.zones.find_by_manager(zone.zone_manager_id) == &zone;
}

// The leases to renew in this turn. A turn takes at most 16, nearest to expiry first, so that many logins at
// once do not stall the loop with their Redis calls. A lease past half its time is taken whatever the count:
// letting it expire would end the session.
static std::set<const GatewaySession *> take_due_leases(Ports &ports) {
    constexpr std::size_t limit = 16;
    auto &runtime = *ports.session;
    const auto now = ports.clock.utc();
    std::vector<GatewaySession *> due;
    // The pause bounds how late a session that was given a lease elsewhere is noticed.
    auto next = now + ports.config.renew_interval() / 10;
    const auto consider = [&](GatewaySession &session) {
        if (session.ownership_renew_due_utc <= now)
            due.push_back(&session);
        else
            next = std::min(next, session.ownership_renew_due_utc);
    };
    for (auto &session : ports.state.sessions.select([&](const GatewaySession &s) {
             if (!s.ownership_fencing_token)
                 return false;
             if (s.ownership_renew_due_utc <= now)
                 return true;
             next = std::min(next, s.ownership_renew_due_utc);
             return false;
         })) {
        std::shared_ptr<PendingNormalReplacement> replacement;
        if (!is_normal_disconnect_ownership_lost(ports, *session) &&
            !(runtime.replacements.try_get_value(session->user_id, replacement) && replacement->source == session &&
              replacement->same_authentication))
            due.push_back(session.get());
    }
    for (auto &source : retained_normal_replacement_sources(ports)) {
        std::shared_ptr<PendingNormalReplacement> replacement;
        if (source->ownership_fencing_token && !is_normal_disconnect_ownership_lost(ports, *source) &&
            !(runtime.replacements.try_get_value(source->user_id, replacement) && replacement->source == source &&
              replacement->same_authentication))
            consider(*source);
    }
    for (auto &admission : pending_remote_zone_admissions(ports))
        consider(*admission->session);
    for (const auto &pending : runtime.replacements.values())
        if (pending->staged && pending->staged->ownership_fencing_token)
            consider(*pending->staged);
    for (auto &target : gather_recovery_target_sessions(ports)) {
        if (!target->remote_progress_consumer)
            continue;
        // Without a lease there is nothing to renew. Ending the target waits for one interval, as before.
        if (!target->ownership_fencing_token && target->ownership_renew_due_utc == minimum_utc)
            target->ownership_renew_due_utc = now + ports.config.renew_interval();
        consider(*target);
    }
    std::ranges::sort(due);
    due.erase(std::ranges::unique(due).begin(), due.end());
    if (due.size() > limit) {
        std::ranges::sort(due, {}, &GatewaySession::ownership_renew_urgent_utc);
        auto count = limit;
        while (count < due.size() && due[count]->ownership_renew_urgent_utc <= now)
            ++count;
        if (count < due.size()) {
            due.resize(count);
            next = now + std::chrono::milliseconds(1);
        }
    }
    runtime.next_lease_scan = next;
    return {due.begin(), due.end()};
}

void register_session(Ports &ports) {
    ports.session = std::make_shared<SessionRuntime>();
    ports.on(Stop::transient_state, [&ports] { ports.session->replacements.clear(); });
    ports.on(Stop::sessions, [&ports] {
        // Each termination makes several synchronous Redis calls, and the pod is killed 60 s after SIGTERM. No
        // termination starts later than 5 s from here or 45 s after the drain started, and none starts after a
        // Redis connection or timeout error. The deadline is checked between sessions, so the last one can run
        // over it, by one command timeout (5 s by default) if Redis hangs. The ghost leases (1 s, skipped after
        // such an error) and the workers (5 s) follow. The leases of the sessions left over expire by themselves.
        ports.stop_redis_outages = store_redis_outages.load();
        auto deadline = ports.clock.monotonic() + std::chrono::seconds(5);
        if (ports.shutdown_started)
            deadline = std::min(deadline, *ports.shutdown_started + std::chrono::seconds(45));
        std::size_t abandoned = 0;
        for (auto &session : ports.state.sessions.entries()) {
            auto current = ports.state.sessions.retain_by_id(session.session_id);
            if (current.get() != &session)
                continue;
            const auto peer = session.client_peer;
            if (ports.clock.monotonic() < deadline && !redis_lost_during_stop(ports)) {
                try {
                    terminate_session(ports, std::move(current));
                    if (!redis_lost_during_stop(ports))
                        continue;
                } catch (const std::exception &error) {
                    std::cerr << "[ERROR] Session termination failed during stop: " << error.what() << '\n';
                }
            }
            ++abandoned;
            if (ports.disconnect)
                ports.disconnect(peer);
        }
        if (abandoned)
            std::cout << "[WARN] Gateway stop left " << abandoned << " session(s) to lease expiry." << std::endl;
    });
    ports.on(Stage::lease_renewal, [&ports] {
        if (ports.clock.utc() < ports.session->next_lease_scan)
            return;
        const auto due = take_due_leases(ports);
        if (due.empty())
            return;
        std::vector<std::shared_ptr<GatewaySession>> lost;
        std::vector<std::shared_ptr<PendingRemoteZoneAdmission>> staged_losses;
        auto renew = [&](GatewaySession &session, int zone) {
            SessionOwnership owner;
            // Read the time for each lease. A slow Redis can make the previous ones take seconds.
            const auto now = ports.clock.utc();
            const bool renewed = try_renew_session_ownership(ports, session.session_id, session.ownership_fencing_token,
                                                             zone, now, owner);
            if (renewed)
                schedule_ownership_renewal(session, now, ports.config.lease);
            else // The caller ends most of these. Do not try the others again on every turn.
                session.ownership_renew_due_utc = now + ports.config.renew_interval() / 10;
            return renewed;
        };
        // Oldest first, also within a turn: otherwise a session served first in one long turn and last in the
        // next would go two rounds without a renewal.
        auto rows = ports.state.sessions.select([&](const GatewaySession &s) { return due.contains(&s); });
        std::ranges::stable_sort(rows, {}, [](const auto &row) { return row->ownership_renew_urgent_utc; });
        for (auto &row : rows) {
            auto &session = *row;
            if (!session.ownership_fencing_token || is_normal_disconnect_ownership_lost(ports, session))
                continue;
            std::shared_ptr<PendingNormalReplacement> replacement;
            if (ports.session->replacements.try_get_value(session.user_id, replacement) &&
                replacement->source.get() == &session && replacement->same_authentication)
                continue;
            const bool staged = session.remote_progress_consumer && !session.zone_peer;
            if (renew(session, session.current_zone_id)) {
                if (!staged && !try_upsert_presence_immediate(ports, session, ports.clock.utc()))
                    lost.push_back(ports.state.sessions.retain_by_id(session.session_id));
                continue;
            }
            auto admission = staged ? pending_remote_zone_admission(ports, session.session_id) : nullptr;
            if (admission)
                staged_losses.push_back(admission);
            else {
                if (replacement && replacement->source.get() == &session)
                    fail_replacement(ports, session.user_id, replacement->retirement_id);
                lost.push_back(ports.state.sessions.retain_by_id(session.session_id));
            }
        }
        for (auto &source : retained_normal_replacement_sources(ports)) {
            if (!due.contains(source.get()) || is_normal_disconnect_ownership_lost(ports, *source) ||
                !source->ownership_fencing_token)
                continue;
            std::shared_ptr<PendingNormalReplacement> replacement;
            bool pending = ports.session->replacements.try_get_value(source->user_id, replacement) &&
                           replacement->source == source;
            if ((pending && replacement->same_authentication) || renew(*source, source->current_zone_id))
                continue;
            if (pending)
                fail_replacement(ports, source->user_id, replacement->retirement_id);
            if (!record_normal_disconnect_ownership_loss(ports, *source)) {
                remove_retained_normal_replacement_source(ports, *source);
                release_session_ownership(ports, *source);
            }
        }
        for (auto &admission : pending_remote_zone_admissions(ports)) {
            auto &session = *admission->session;
            if (!due.contains(&session) || renew(session, session.current_zone_id))
                continue;
            std::shared_ptr<PendingNormalReplacement> replacement;
            if (ports.session->replacements.try_get_value(session.user_id, replacement) &&
                replacement->staged == admission->session)
                fail_replacement(ports, session.user_id, replacement->retirement_id);
            staged_losses.push_back(admission);
        }
        for (const auto &pending : pending_normal_replacements(ports)) {
            auto &replacement = *pending;
            auto staged = replacement.staged;
            if (!staged || !due.contains(staged.get()) || !staged->ownership_fencing_token ||
                ports.state.sessions.find_by_id(staged->session_id) == staged.get())
                continue;
            auto admission = pending_remote_zone_admission(ports, staged->session_id);
            if (admission && admission->session == staged)
                continue;
            if (!renew(*staged, staged->current_zone_id)) {
                fail_replacement(ports, staged->user_id, replacement.retirement_id);
                lost.push_back(staged);
            }
        }
        for (auto &target : gather_recovery_target_sessions(ports)) {
            if (!due.contains(target.get()) || !target->remote_progress_consumer || ports.state.sessions.find_by_id(target->session_id) == target.get())
                continue;
            auto admission = pending_remote_zone_admission(ports, target->session_id);
            if ((admission && admission->session == target) || (target->ownership_fencing_token && renew(*target, -1)))
                continue;
            remove_gather_recovery_target(ports, *target);
            disconnect_session(ports, target);
            ports.send_control(target->client_peer, SessionRejectedPacket{"RecoveryRequired"});
            ports.disconnect(target->client_peer);
        }
        for (const auto &admission : staged_losses)
            fail_remote_zone_admission(ports, admission, "ProgressUnavailable");
        for (auto &session : lost)
            stop_after_loss(ports, session);
    });
    ports.peer_events.emplace_back([&ports](PeerKey peer, const lnl::Event &event) {
        if (event.type == lnl::EventType::disconnected)
            remove_peer(ports, peer);
    });
    for (auto side : {SocketSide::client, SocketSide::zone}) {
        ports.subscribe<SessionHelloPacket>(side, 1, [&ports](PacketSource src, const SessionHelloPacket &) {
            if (src.peer.side == SocketSide::zone) {
                ports.disconnect(src.peer);
                return;
            }
            ports.send_control(src.peer, SessionRejectedPacket{"ProtocolMismatch"});
        });
        ports.subscribe<SessionHelloTradePacket>(side, 1, [&ports](PacketSource src, const SessionHelloTradePacket &) {
            ports.send_control(src.peer, SessionRejectedPacket{"ProtocolMismatch: trade proof mode is not enabled."});
        });
        ports.subscribe<SessionHello2Packet>(side, 1, [&ports](PacketSource src, const SessionHello2Packet &hello) {
            if (hello.protocol_version != 2) {
                ports.send_control(src.peer, SessionRejectedPacket{"ProtocolMismatch"});
                return;
            }
            if (ports.draining) {
                ports.send_control(src.peer, SessionRejectedPacket{"Remote admission is unavailable."});
                return;
            }
            const auto claims = try_authenticate_remote(ports.config, hello.auth_token, hello.user_id, ports.clock.utc());
            if (!claims) {
                ports.send_control(src.peer, SessionRejectedPacket{"Invalid remote authentication."});
                return;
            }
            if (is_deferred_remote_exhausted_disconnect(ports, src.peer) ||
                (is_normal_disconnect_user_pending(ports, claims->user_id) &&
                 !is_normal_disconnect_handed_to_recovery(ports, claims->user_id))) {
                ports.send_control(src.peer, SessionRejectedPacket{"SessionRetiring"});
                return;
            }
            FreshAuthIncoming incoming{claims->user_id, claims->auth_session_id, claims->display_name,
                                       hello.initial_zone_id, hello.initial_zone_name, src.peer};
            if (try_reauthenticate(ports, incoming))
                return;
            auto desired = preferred_zone_name(hello.initial_zone_name, hello.initial_zone_id, 1,
                                               ports.config.initial_zone).value_or(ports.config.initial_zone);
            std::shared_ptr<PendingNormalReplacement> pending;
            std::string retirement;
            if (ports.session->replacements.try_get_value(incoming.user_id, pending) &&
                try_reauthenticate_incoming(ports, incoming.user_id, incoming.auth_session_id, desired,
                                            src.peer, retirement) && retirement == pending->retirement_id) {
                auto &replacement = *pending;
                if (replacement.staged && replacement.successor)
                    terminate_session(ports, replacement.staged);
                else if (replacement.staged) {
                    cancel_session(ports, *replacement.staged);
                    replacement.staged.reset();
                    replacement.admission_started = false;
                }
                replacement.incoming.peer = incoming.peer;
                replacement.incoming.display_name = incoming.display_name;
                replacement.incoming.auth_session_id = incoming.auth_session_id;
                if (replacement.same_authentication || needs_successor_register(ports, incoming.user_id, retirement))
                    try_start_normal_replacement_admission(ports, replacement);
                return;
            }
            ActiveAdmissionSnapshot source;
            if (has_active(ports, claims->user_id) ||
                (has_active_replacement(ports, claims->user_id) &&
                 !try_retire_recovered_initial_disconnect(ports, claims->user_id, claims->auth_session_id))) {
                ports.send_control(src.peer, SessionRejectedPacket{"RecoveryRequired"});
                return;
            }
            const bool unique = try_get_unique_active_admission_by_user(ports, incoming.user_id, source);
            if (unique) {
                auto *zone = ports.state.zones.find_by_peer(source.zone_peer);
                if (zone && is_current_zone_registration(ports, *zone)) {
                    auto old = try_resolve_normal_replacement_source_session(ports, source);
                    const bool same = source.auth_session_id == incoming.auth_session_id;
                    if (old || !same) {
                        auto previous = ports.state.sessions.retain_by_client(src.peer);
                        if (previous && previous != old)
                            terminate_session(ports, previous);
                        else if (!previous)
                            cancel_peer(ports, src.peer);
                        ReplacementAuthority authority{zone->zone_manager_id, zone->zone_name, zone->zone_generation, zone->peer};
                        if (old) {
                            ReplacementIncoming request{incoming.auth_session_id, incoming.user_id,
                                incoming.auth_session_id, desired, src.peer};
                            if (try_begin(ports, source, authority, request, old, retirement) != ReplacementBeginResult::rejected) {
                                auto replacement = std::make_shared<PendingNormalReplacement>(
                                    PendingNormalReplacement{incoming, retirement, old, {}, same, {}, false});
                                ports.session->replacements.insert_or_assign(incoming.user_id, replacement);
                                if (!same || try_start_normal_replacement_admission(ports, *replacement))
                                    return;
                                fail_replacement(ports, incoming.user_id, retirement);
                            }
                        } else if (try_begin(ports, source, authority, incoming))
                            return;
                        ports.send_control(src.peer, SessionRejectedPacket{"RecoveryRequired"});
                        return;
                    }
                }
            }
            auto active = ports.state.sessions.retain_by_id(claims->auth_session_id);
            if (active && active->remote_progress_consumer && active->zone_peer) {
                ports.send_control(src.peer, SessionRejectedPacket{"RecoveryRequired"});
                return;
            }
            if (has_active_admission_by_user(ports, incoming.user_id) &&
                (!unique || source.auth_session_id != incoming.auth_session_id) &&
                (unique || !try_retire_recovered_initial_disconnect(ports, incoming.user_id, incoming.auth_session_id))) {
                ports.send_control(src.peer, SessionRejectedPacket{"RecoveryRequired"});
                return;
            }
            if (auto previous = ports.state.sessions.retain_by_client(src.peer))
                terminate_session(ports, std::move(previous));
            else
                cancel_peer(ports, src.peer);
            if (active && active->client_peer != src.peer)
                terminate_session(ports, std::move(active));
            cancel_auth_session(ports, claims->auth_session_id);
            if (!begin_hello(ports, incoming))
                ports.send_control(src.peer, SessionRejectedPacket{"Remote admission is unavailable."});
        });
    }
}
} // namespace seamless::gateway
