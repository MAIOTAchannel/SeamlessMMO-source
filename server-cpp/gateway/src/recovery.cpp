#include <seamless/gateway/recovery_lease.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/recovery_lifecycle.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/recovery.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress_snapshot.hpp>

namespace seamless::gateway {
void pump_gather_requests(Ports &);
void notify_gather_authorities(Ports &);
void notify_normal_authority(Ports &, const ZoneConnection &);
void register_gather_handlers(Ports &);
void register_recovery(Ports &ports) {
    register_admissions(ports);
    register_outbox_validation(ports);
    register_recovered_gather(ports);
    register_lifecycle_recovery(ports);
    ports.on(Stage::replacement_diagnostic,[&ports]{pump_replacement_diagnostics(ports);});
    ports.on(Stage::replacement_successor,[&ports]{pump_replacement_successors(ports);});
    ports.on(Stage::replacement_tick,[&ports]{pump_normal_replacements(ports);});
    ports.on(Stage::replacement_disconnect,[&ports]{pump_normal_disconnects(ports);});
    register_event_bridge(ports);
    ports.on(Stage::gather_authority,[&ports]{notify_gather_authorities(ports);});
    ports.on(Stage::gather_permit, [&ports] { pump_gather_requests(ports); });
    ports.on(Start::packets, [&ports] { register_gather_handlers(ports); });
    register_fresh_drains(ports);
}
std::shared_ptr<GatewaySession> try_resolve_normal_replacement_source_session(Ports &ports, const ActiveAdmissionSnapshot &s) {
    auto matches = [&](const std::shared_ptr<GatewaySession> &session) {
        if (!session || !session->remote_progress_consumer) return false;
        const auto &c = *session->remote_progress_consumer;
        return session->session_id == s.session_id && session->user_id == s.user_id &&
               c.auth_session_id == s.auth_session_id && c.session_epoch == s.session_epoch &&
               c.consumer_epoch == s.consumer_epoch && c.consumer_claim_id == s.consumer_claim_id &&
               c.gateway_instance_id == s.gateway_instance_id && c.routing_owner_fencing_token == s.routing_owner_fencing_token &&
               session->ownership_fencing_token == s.routing_owner_fencing_token &&
               session->current_zone_manager_id == s.zone_id && session->current_zone_name == s.zone_name;
    };
    if (auto live = ports.state.sessions.retain_by_id(s.session_id); matches(live)) return live;
    for (const auto &retained : retained_normal_replacement_sources(ports))
        if (matches(retained)) return retained;
    return {};
}

bool handle_initial_join_recovery(Ports &p, const std::shared_ptr<GatewaySession> &s) {
    if(complete_fresh_auth(p,*s)) {
        if(complete_staged_replacement(p,s)) return true;
        if(!s->remote_recovery_placement_hint) return false;
        if(!register_recovery_target(p,s)) {
            terminate_session(p,s);
            p.send_control(s->client_peer,netpacket::packets::SessionRejectedPacket{"RecoveryRequired"});
        }
        return true;
    }
    cancel_session(p,*s);
    p.send_control(s->client_peer,netpacket::packets::SessionRejectedPacket{"RecoveryRequired"});
    p.disconnect(s->client_peer);
    return true;
}
void notify_recovery_registration(Ports &p, const ZoneConnection &zone) {notify_normal_authority(p,zone);notify_fresh_authority(p,zone);}
void notify_gather_recovery_and_pump_cleanup(Ports &p, const ZoneConnection &z) {notify_recovered_gather(p,z);pump_initial_cleanup(p);}
}
