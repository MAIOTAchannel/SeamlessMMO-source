#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/transfer_runtime.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/progress_placement.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/metrics.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/gameshared/zone_geometry.hpp>
#include <cmath>
namespace seamless::gateway {
using H = HostTransferPhase;
using P = TransferPlacementPhase;
using namespace transfer_wire;
using Kind = gameshared::OrchestrationKind;
namespace {
void skill_ack(Ports &p, PeerKey peer, const ZoneTransferSkillHandoffAck2Packet &packet) {
    if (!gameshared::valid_gateway_control_packet(packet))
        return;
    auto t = p.transfer->ids.get(packet.transfer_id);
    if (!t || !require_transfer_owner(p, t) || t->phase != H::HandoffSent || !t->handoff ||
        !std::holds_alternative<ZoneTransferSkillHandoff2Packet>(t->retry) || t->destination->peer != peer ||
        packet.payload_base64 != t->handoff->payload_base64 ||
        packet.payload_hash != t->handoff->payload_hash ||
        packet.acknowledgement != packet.payload_base64 + "." + packet.payload_hash ||
        !t->placement.accept_ack(packet.handoff_id, packet.payload_hash))
        return;
    set_transfer_retry(*t, {});
}
void drain(Ports &p, PeerKey peer, const ZoneTransferDrainReady2Packet &packet) {
    auto t = p.transfer->ids.get(packet.transfer_id);
    if (!t || !require_transfer_owner(p, t) || t->source->peer != peer ||
        !t->placement.drain_ready(packet, p.transfer->key) || !t->placement.begin_switch(t->placement.consumer))
        return;
    if (packet.source_entity_id >= 0)
        t->entity = packet.source_entity_id;
    else if (auto it = p.state.sessions.gameplay_bindings.find(t->session->session_id);
             it != p.state.sessions.gameplay_bindings.end())
        t->entity = it->second.entity_id;
    if (packet.has_motion_state && std::isfinite(packet.velocity_x) && std::isfinite(packet.velocity_y) &&
        std::isfinite(packet.velocity_z)) {
        auto frame = [](const ZoneCoordinateFrame &f) {
            return gameshared::ZoneCoordinateFrame{{f.origin_x, f.origin_y, f.origin_z}};
        };
        auto spawn = frame(t->source->coordinate_frame)
                         .translate_to(frame(t->destination->coordinate_frame),
                                       {packet.spawn_x, packet.spawn_y, packet.spawn_z});
        if (spawn) {
            t->motion = packet;
            auto &m = *t->motion;
            m.spawn_x = (*spawn)[0];
            m.spawn_y = (*spawn)[1];
            m.spawn_z = (*spawn)[2];
            m.has_input_state =
                packet.has_input_state && std::isfinite(packet.input_x) && std::isfinite(packet.input_y);
            t->motion_time = p.clock.monotonic();
        }
    }
    t->retry = {};
    t->phase = H::SwitchInFlight;
    submit_transfer_placement(p, t, PlacementOperation::switch_zone);
}
void activated(Ports &p, PeerKey peer, const ZoneTransferActivated2Packet &packet) {
    auto t = p.transfer->ids.get(packet.transfer_id);
    if (!t || !require_transfer_owner(p, t) || t->destination->peer != peer ||
        !t->placement.activate(packet, p.transfer->key))
        return;
    if (!t->activated) {
        if (!transfer_activate(p, *t)) {
            transfer_recovery(*t, "DestinationActivationRejected");
            return;
        }
        ZoneAdmissionCommitted2Packet src, dst;
        src.protocol_version = dst.protocol_version = 2;
        fields(src) = fields(t->placement.identity.source);
        fields(dst) = fields(t->placement.identity.destination);
        if (!progress_placements(p).adopt_transferred_active(t->placement.consumer, src, dst)) {
            transfer_recovery(*t, "PlacementAdoptionRejected");
            return;
        }
        auto &s = *t->session;
        auto &z = *t->destination;
        s.zone_peer = z.peer;
        s.current_zone_id = z.zone_id;
        s.current_zone_name = z.zone_name;
        s.current_zone_manager_id = z.zone_manager_id;
        s.last_transfer_utc = p.clock.utc();
        const bool client_connected = p.state.sessions.find_by_client(s.client_peer) == &s;
        if (client_connected) {
            p.state.peers.link(s.client_peer, z.peer);
            p.state.peers.unlink(s.client_peer, t->source->peer);
        }
        t->activated = true;
        s.current_transfer_sequence = 0;
        clear_pending_transfer(s);
        forget_remote_adventure_operations(p, s);
        SessionOwnership owner;
        if (!s.ownership_fencing_token ||
            !try_renew_session_ownership(p, s.session_id, s.ownership_fencing_token, s.current_zone_id,
                                         p.clock.utc(), owner)) {
            transfer_recovery(*t, "OwnershipRenewalFailed");
            stop_session_after_ownership_loss(p, s);
            return;
        }
        if (client_connected)
            send_binding(s, z, p.entropy, p.clock, p.send);
    }
    if (t->phase == H::CommitSent) {
        t->retry = {};
        t->phase = H::Activated;
    }
}
void applied(Ports &p, PeerKey peer, const ZoneTransferRetirementApplied2Packet &packet) {
    auto request = read(packet, Kind::retirement_applied);
    if (!gameshared::verify_orchestration(request, packet.mac, p.transfer->key))
        return;
    auto &id = request.identity;
    auto zone = p.state.zones.retain_by_peer(peer);
    if (!zone || !transfer_zone_current(p, *zone) || zone->zone_manager_id != id.source.zone_id ||
        zone->zone_name != id.source.zone_name || zone->zone_generation != id.source.zone_generation)
        return;
    if (auto t = p.transfer->ids.get(id.transfer_id)) {
        if (!require_transfer_owner(p, t) || t->phase != H::ConfirmingRetirement)
            return;
        auto &e = t->placement;
        const auto *confirm = std::get_if<ZoneSourceRetireConfirm2Packet>(&t->retry);
        if (e.identity.handoff_id != id.handoff_id || e.identity.source != id.source ||
            e.identity.destination != id.destination || e.payload_hash != packet.handoff_payload_hash ||
            !confirm || packet.final_event_sequence != confirm->final_event_sequence ||
            packet.retirement_id != confirm->retirement_id ||
            packet.source_retire_receipt_id != confirm->receipt_id)
            return;
        if (e.phase != P::ready_to_retire || !p.transfer->skills->release(id.source, id.transfer_id, true)) {
            transfer_recovery(*t, "RetirementCompletionRejected");
            return;
        }
        if (p.metrics)
            p.metrics->at("gateway_zone_transfers_total").add(1, {"success"});
        if (t->session->transfer_start_time_ticks > 0) {
            auto elapsed = p.clock.monotonic().time_since_epoch() -
                           std::chrono::nanoseconds(t->session->transfer_start_time_ticks);
            if (p.metrics)
                p.metrics->at("gateway_zone_transfer_duration_seconds")
                    .observe(std::chrono::duration<double>(elapsed).count());
            t->session->transfer_start_time_ticks = 0;
        }
        remove_transfer(p, t);
        transfer_replay(p, *t);
    }
    ZoneTransferRetirementAppliedReceipt2Packet receipt;
    populate(receipt, id, packet.handoff_payload_hash);
    receipt.final_event_sequence = packet.final_event_sequence;
    receipt.retirement_id = packet.retirement_id;
    receipt.source_retire_receipt_id = packet.source_retire_receipt_id;
    receipt.applied_id = packet.applied_id;
    receipt.mac =
        gameshared::sign_orchestration(read(receipt, Kind::retirement_applied_receipt), p.transfer->key)
            .value();
    send_transfer(p, *zone, receipt);
}
} // namespace
void transfer_replay(Ports &p, const RemoteTransfer &t) {
    auto &s = *t.session;
    if (t.deferred && p.state.sessions.find_by_client(s.client_peer) == &s &&
        p.state.sessions.find_by_id(s.session_id) == &s && !s.is_transfer_pending &&
        s.zone_peer == t.destination->peer && transfer_zone_current(p, *t.destination) &&
        s.remote_progress_consumer && *s.remote_progress_consumer == t.placement.consumer &&
        s.ownership_fencing_token == t.placement.consumer.routing_owner_fencing_token &&
        p.current_active_admission) {
        auto active = p.current_active_admission(s, *t.destination);
        if (active && fields(*active) == fields(t.placement.identity.destination))
            dispatch_deferred_transfer_request(p, t.destination->peer, *t.deferred);
    }
}
bool try_handle_transfer_ready(Ports &p, PeerKey peer, const ZoneInitialAdmissionResult2Packet &packet) {
    auto t = p.transfer ? p.transfer->sessions.get(packet.session_id) : nullptr;
    if (!t)
        return false;
    if (!t->join_queued || t->destination->peer != peer || !transfer_zone_current(p, *t->destination) ||
        packet.protocol_version != 2 || fields(packet) != fields(t->placement.identity.destination) ||
        !require_transfer_owner(p, t))
        return true;
    if (packet.outcome == "Ready") {
        t->ready_received = true;
        if (t->handoff)
            t->placement.accept_ready(t->placement.identity.destination);
    } else {
        switch (t->phase) {
        case H::PrepareInFlight:
        case H::PrepareRetry:
        case H::Prepared:
        case H::HandoffSent:
            abort_transfer(p, t);
            break;
        case H::PreparedCancelPending:
        case H::CancelInFlight:
        case H::CancelRetry:
        case H::RecoveryRequired:
            break;
        default:
            transfer_recovery(*t, "DestinationAdmissionFailedAfterDrain", true);
        }
    }
    return true;
}
bool try_handle_transfer_source_retire_receipt(Ports &p, PeerKey peer,
                                               const ZoneSourceRetireReceipt2Packet &packet) {
    auto t = p.transfer ? p.transfer->retirements.get(packet.retirement_id) : nullptr;
    if (!t)
        return false;
    if (!gameshared::valid_gateway_control_packet(packet) || !require_transfer_owner(p, t) ||
        peer != t->source->peer || t->phase != H::RetireSent)
        return true;
    auto req = std::get_if<ZoneSourceRetire2Packet>(&t->retry);
    if (!req || fields(*req) != fields(packet) || req->retirement_id != packet.retirement_id ||
        req->retirement_reason != packet.retirement_reason ||
        req->final_event_sequence != packet.final_event_sequence)
        return true;
    ZoneSourceRetireConfirm2Packet confirm;
    confirm.protocol_version = packet.protocol_version;
    fields(confirm) = fields(packet);
    confirm.final_event_sequence = packet.final_event_sequence;
    confirm.retirement_reason = packet.retirement_reason;
    confirm.retirement_id = packet.retirement_id;
    confirm.receipt_id = packet.receipt_id;
    if (!t->retired && !transfer_retire(p, *t))
        return true;
    t->retired = true;
    set_transfer_retry(*t, confirm);
    t->phase = H::ConfirmingRetirement;
    return true;
}
void register_transfer_receivers(Ports &p) {
    auto bind = [&]<class T>(void (*fn)(Ports &, PeerKey, const T &)) {
        for (auto side : {SocketSide::client, SocketSide::zone})
            p.subscribe<T>(side, 1, [&p, fn](PacketSource src, const T &packet) {
                if (p.transfer)
                    fn(p, src.peer, packet);
            });
    };
    bind(skill_ack);
    bind(drain);
    bind(activated);
    bind(applied);
}
} // namespace seamless::gateway
