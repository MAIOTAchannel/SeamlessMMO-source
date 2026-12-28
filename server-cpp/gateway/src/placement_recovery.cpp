#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/placement_selection.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/transfer.hpp>
#include <packets.hpp>
#include <cmath>

namespace seamless::gateway {
using namespace std::chrono_literals;
using namespace netpacket::packets;
void clear_pending_transfer(GatewaySession &s) {
    s.pending_transfer_zone_peer.reset();
    s.pending_transfer_zone_id = -1;
    s.pending_transfer_zone_name.clear();
    s.pending_transfer_started_utc = minimum_utc;
    s.pending_transfer_sequence = 0;
}
namespace {
void invalidate_recovery_join(Ports &p, GatewaySession &s) {
    auto query = p.state.routes.queries.find(s.session_id);
    if (query != p.state.routes.queries.end()) {
        auto &version = query->second.query_version;
        if (version == INT32_MAX) throw std::overflow_error("Zone query version overflow");
        ++version;
        if (auto *current = p.state.sessions.find_by_id(s.session_id))
            current->last_zone_query_version = std::max(current->last_zone_query_version, version);
    }
    for (auto it = p.state.routes.handoffs.begin(); it != p.state.routes.handoffs.end();) {
        std::erase_if(it->second,[&](const PendingJoin &j) {
            return j.recovery && j.session_reference.lock().get() == &s;
        });
        if (it->second.empty()) it = p.state.routes.handoffs.erase(it); else ++it;
    }
}
void leave_destinations(Ports &p, GatewaySession &s) {
    for (auto peer : {s.pending_transfer_zone_peer,s.prewarm_zone_peer})
        if (peer) p.send_control(*peer,ClientLeavePacket{s.session_id,true});
    s.is_transfer_pending = false;
    s.pending_transfer_payloads.clear();
    clear_pending_transfer(s);
    s.prewarm_zone_peer.reset();
    s.prewarm_zone_id = -1;
    s.prewarm_zone_name.clear();
}
void abandon(Ports &p,GatewaySession &s,std::string reason) {
    if (!s.is_recovering) return;
    if (p.metrics) {
        p.metrics->at("gateway_session_recovery_attempts_total").add(1,{"error"});
        if (s.recovery_start_time_ticks > 0) {
            auto elapsed = p.clock.monotonic().time_since_epoch()-std::chrono::nanoseconds(s.recovery_start_time_ticks);
            p.metrics->at("gateway_session_recovery_duration_seconds").observe(std::chrono::duration<double>(elapsed).count());
        }
    }
    s.recovery_start_time_ticks = 0;
    invalidate_recovery_join(p,s);
    leave_destinations(p,s);
    s.is_recovering = false;
    s.recovery_zone_name.clear();
    s.recovery_next_attempt_utc = minimum_utc;
    s.recovery_attempt_started_utc = minimum_utc;
    s.recovery_retry_count = 0;
    s.recovery_attempt_zone_manager_id.clear();
    s.recovery_excluded_zone_manager_ids.clear();
    p.send_control(s.client_peer,SessionRejectedPacket{std::move(reason)});
    s.recovery_disconnect_utc = p.clock.utc()+250ms;
}
}
void begin_recovery(Ports &p, GatewaySession &s, const ZoneConnection *failed) {
    auto now = p.clock.utc();
    s.current_zone_manager_id.clear();
    if (failed && !trim_zone_name(failed->zone_name).empty()) s.current_zone_name = failed->zone_name;
    if (!try_upsert_presence_immediate(p,s,now)) {
        stop_session_after_ownership_loss(p, s);
        return;
    }
    s.is_recovering = true;
    s.recovery_start_time_ticks = std::chrono::duration_cast<std::chrono::nanoseconds>(
        p.clock.monotonic().time_since_epoch()).count();
    s.recovery_zone_name = s.current_zone_name;
    s.recovery_generation = static_cast<std::int32_t>(static_cast<std::uint32_t>(s.recovery_generation)+1U);
    s.recovery_retry_count = 0;
    s.recovery_next_attempt_utc = now;
    s.recovery_attempt_started_utc = s.recovery_disconnect_utc = minimum_utc;
    s.recovery_attempt_zone_manager_id.clear();
    if (failed && !trim_zone_name(failed->zone_manager_id).empty())
        s.recovery_excluded_zone_manager_ids[failed->zone_manager_id] = now+20s;
    if (trim_zone_name(s.current_zone_name).empty())
        return abandon(p,s,"Zone recovery cannot determine the previous zone. Please reconnect.");
    invalidate_recovery_join(p,s);
    leave_destinations(p,s);
    s.is_awaiting_zone_binding_acknowledgement = false;
    s.pending_zone_binding_zone_id = -1;
    s.pending_zone_binding_boot_lifecycle_id.clear();
    s.pending_zone_binding_nonce.clear();
    s.current_zone_binding_nonce.clear();
    s.pending_zone_binding_deadline_utc = minimum_utc;
}
void schedule_recovery_retry(Ports &p, GatewaySession &s, std::string_view manager) {
    if (!s.is_recovering || s.zone_peer) return;
    auto now = p.clock.utc();
    if (!trim_zone_name(manager).empty()) s.recovery_excluded_zone_manager_ids[std::string(manager)] = now+20s;
    invalidate_recovery_join(p,s);
    s.is_transfer_pending = false;
    s.pending_transfer_payloads.clear();
    clear_pending_transfer(s);
    s.recovery_attempt_started_utc = minimum_utc;
    s.recovery_attempt_zone_manager_id.clear();
    auto delay = std::min(0.5*std::pow(2.,s.recovery_retry_count),10.);
    s.recovery_retry_count = std::min(s.recovery_retry_count+1,5);
    s.recovery_next_attempt_utc = now+std::chrono::duration_cast<common::AuthTime::duration>(
        std::chrono::duration<double>(delay));
}
void register_recovery_sweeps(Ports &p) {
    p.on(Stage::transfer_timeout,[&p] {
        auto now = p.clock.utc();
        const auto waiting = p.state.sessions.select([](const GatewaySession &s) {
            return s.retiring_zone_peer || s.is_awaiting_zone_binding_acknowledgement || s.pending_transfer_zone_peer;
        });
        for (auto &session : waiting) {
            auto &s = *session;
            if (s.retiring_zone_peer && now > s.retiring_zone_until_utc) {
                s.retiring_zone_peer.reset();
                s.retiring_zone_until_utc = minimum_utc;
            }
            if (s.is_awaiting_zone_binding_acknowledgement && now >= s.pending_zone_binding_deadline_utc) {
                expire_binding(s, now, p.disconnect);
                continue;
            }
            if (!s.pending_transfer_zone_peer || now-s.pending_transfer_started_utc < 8s ||
                has_dedicated_remote_transfer_obligation(p,s)) continue;
            auto peer = *s.pending_transfer_zone_peer;
            if (p.metrics) p.metrics->at("gateway_zone_transfers_total").add(1,{"timeout"});
            s.transfer_start_time_ticks = 0;
            p.send_control(peer,ClientLeavePacket{s.session_id,true});
            if (s.prewarm_zone_peer == peer) {
                s.prewarm_zone_peer.reset();
                s.prewarm_zone_id = -1;
                s.prewarm_zone_name.clear();
            }
            if (s.is_recovering && !s.zone_peer) schedule_recovery_retry(p,s,s.recovery_attempt_zone_manager_id);
            else {
                s.is_transfer_pending = false;
                s.pending_transfer_payloads.clear();
                clear_pending_transfer(s);
            }
        }
    });
    p.on(Stage::recovery_attempt,[&p] {
        auto now = p.clock.utc();
        auto timestamp = p.clock.monotonic();
        const auto recovering = p.state.sessions.select(
            [](const GatewaySession &s) { return s.is_recovering && !s.zone_peer; });
        for (auto &session : recovering) {
            auto &s = *session;
            if (!s.is_recovering || s.zone_peer) continue;
            if (recovery_deadline_passed(std::chrono::steady_clock::time_point(std::chrono::nanoseconds(s.recovery_start_time_ticks)),
                                         timestamp,20s)) {
                abandon(p,s,"Zone recovery timed out. Please reconnect.");
                continue;
            }
            std::vector<std::string> expired;
            for (const auto &[manager, expires] : s.recovery_excluded_zone_manager_ids)
                if (expires <= now) expired.push_back(manager);
            for (const auto &manager : expired) s.recovery_excluded_zone_manager_ids.remove(manager);
            if (s.pending_transfer_zone_peer) continue;
            if (s.recovery_attempt_started_utc != minimum_utc) {
                if (now-s.recovery_attempt_started_utc >= 8s) {
                    if (p.metrics) p.metrics->at("gateway_session_recovery_attempts_total").add(1,{"timeout"});
                    schedule_recovery_retry(p,s,s.recovery_attempt_zone_manager_id);
                }
            } else if (now >= s.recovery_next_attempt_utc && !trim_zone_name(s.recovery_zone_name).empty()) {
                s.recovery_attempt_started_utc = now;
                s.recovery_attempt_zone_manager_id.clear();
                query_recovery_zone(p,s);
            }
        }
    });
    p.on(Stage::recovery_disconnect,[&p] {
        auto now = p.clock.utc();
        const auto closing = p.state.sessions.select([now](const GatewaySession &s) {
            return s.recovery_disconnect_utc != minimum_utc && now >= s.recovery_disconnect_utc;
        });
        for (auto &session : closing) {
            auto &s = *session;
            if (s.recovery_disconnect_utc == minimum_utc || now < s.recovery_disconnect_utc) continue;
            s.recovery_disconnect_utc = minimum_utc;
            p.disconnect(s.client_peer);
        }
    });
}
}
