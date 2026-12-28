#include <seamless/gateway/recovery_ready.hpp>
#include <seamless/gateway/progress.hpp>

namespace seamless::gateway {
ReadyAdmissionResult publish_ready_admission(Ports &ports, GatewaySession &session, const ZoneConnection &zone,
    const PreparedAdmissionProjection &projection, const ReadyAdmissionActions &actions, const common::LogSink &log) {
    const auto client = session.client_peer;
    if (!actions.upsert_presence(projection) || !actions.still_current() || session.client_peer != client)
        return ReadyAdmissionResult::rejected;
    session.current_zone_id = zone.zone_id;
    session.current_zone_name = zone.zone_name;
    session.current_zone_manager_id = zone.zone_manager_id;
    session.zone_peer = zone.peer;
    session.remote_batch_sequence = projection.batch_sequence;
    session.remote_current_health = projection.current_health;
    session.remote_maximum_health = projection.maximum_health;
    if (!actions.renew_ownership() || !projection.send_packets(ports, session) || !actions.mark_ready() ||
        !actions.reservation_current() || !actions.send_accepted())
        return ReadyAdmissionResult::rejected;
    if (!actions.activate_reserved())
        return ReadyAdmissionResult::activation_failed;
    actions.remove_pending_and_publish_successor();
    ports.state.peers.link(session.client_peer, zone.peer);
    record_zone_join_event(ports, session, zone, log);
    std::uint64_t hash = 14695981039346656037ULL;
    for (unsigned char c : session.session_id) { hash ^= c; hash *= 1099511628211ULL; }
    const auto interval_ms = std::chrono::duration_cast<std::chrono::milliseconds>(ports.config.progress_poll_interval).count();
    const auto jitter_ms = interval_ms > 0 ? hash % static_cast<std::uint64_t>(interval_ms) : 0;
    session.remote_next_invalidation_poll_utc = ports.clock.utc() + ports.config.progress_poll_interval +
        std::chrono::milliseconds(jitter_ms);
    return ReadyAdmissionResult::joined;
}
}
