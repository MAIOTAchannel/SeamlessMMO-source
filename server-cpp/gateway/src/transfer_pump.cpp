#include <seamless/gateway/transfer_runtime.hpp>
#include <seamless/gateway/metrics.hpp>
#include <iostream>
namespace seamless::gateway {
using H = HostTransferPhase;
using P = TransferPlacementPhase;
using Op = PlacementOperation;
using namespace std::chrono_literals;
using namespace transfer_wire;
namespace {
bool session_current(Ports &p, const RemoteTransfer &t) {
    const auto &s = *t.session;
    return p.state.sessions.find_by_id(s.session_id) == &s && s.remote_progress_consumer &&
           *s.remote_progress_consumer == t.placement.consumer &&
           s.ownership_fencing_token == t.placement.consumer.routing_owner_fencing_token;
}
bool current(Ports &p, const RemoteTransfer &t) {
    return session_current(p, t) && transfer_zone_current(p, *t.source) &&
           transfer_zone_current(p, *t.destination);
}
void cancel_placement(Ports &p, const std::shared_ptr<RemoteTransfer> &t) {
    if (t->placement.phase != P::prepared && t->placement.phase != P::prepare_retry) {
        transfer_recovery(*t, "PlacementCancellationRejected", true);
        return;
    }
    t->phase = H::CancelInFlight;
    t->placement.phase = P::cancel_in_flight;
    submit_transfer_placement(p, t, Op::cancel);
}
void lost(Ports &p, const std::shared_ptr<RemoteTransfer> &t) {
    switch (t->phase) {
    case H::RecoveryRequired:
    case H::CancelInFlight:
    case H::CancelRetry:
        return;
    case H::ConfirmingRetirement:
        if (session_current(p, *t) && transfer_zone_current(p, *t->destination))
            return;
        break;
    case H::PreparedCancelPending:
        if (!transfer_zone_current(p, *t->destination))
            transfer_recovery(*t, "OwnerLostBeforeCancellation", true);
        return;
    case H::PrepareInFlight:
    case H::PrepareRetry:
    case H::Prepared:
    case H::HandoffSent:
        if (transfer_zone_current(p, *t->destination))
            abort_transfer(p, t);
        else
            transfer_recovery(*t, "OwnerLostBeforeCancellation", true);
        return;
    default:
        break;
    }
    transfer_recovery(*t, "OwnerLostAfterDrain", true);
}
void complete(Ports &p, TransferCompletion result) {
    auto t = result.entry.lock();
    if (!t || p.transfer->ids.get(t->placement.identity.transfer_id) != t ||
        result.operation_generation != t->operation_generation)
        return;
    auto &e = t->placement;
    const auto op = result.operation;
    if ((op == Op::prepare && e.phase != P::prepare_in_flight) ||
        (op == Op::cancel && e.phase != P::cancel_in_flight) ||
        (op == Op::switch_zone && e.phase != P::switch_in_flight))
        return;
    const auto &id = t->placement.identity.destination.placement_id;
    constexpr std::array known{"Ok",
                               "Busy",
                               "Unavailable",
                               "InvalidInput",
                               "PlayerNotRegistered",
                               "SessionExpired",
                               "ConsumerSuperseded",
                               "ZoneIdentityMismatch",
                               "IdempotencyConflict",
                               "InvalidPlacement",
                               "ActivePlacementExists",
                               "FinalSequenceTooLow"};
    auto s = std::move(result.response.outcome);
    // NormalPlacementTransport maps OperationCanceledException to Canceled before this queue.
    if (result.response.placement_id != id || (s != "Canceled" && std::ranges::find(known, s) == known.end()))
        s = "Unavailable";
    const bool ok = s == "Ok", retry = s == "Busy" || s == "Unavailable" || s == "Canceled";
    if (op == Op::prepare)
        e.phase = ok ? P::prepared : retry ? P::prepare_retry : P::aborted;
    if (op == Op::cancel)
        e.phase = ok ? P::aborted : retry ? P::cancel_retry : P::recovery_required;
    if (op == Op::switch_zone)
        e.phase = ok ? P::switched : retry ? P::switch_retry : P::recovery_required;
    if (op != Op::cancel && !current(p, *t)) {
        if (op == Op::prepare)
            t->phase = ok ? H::Prepared : H::PrepareRetry;
        lost(p, t);
        return;
    }
    if (retry) {
        t->phase = op == Op::prepare       ? H::PrepareRetry
                   : op == Op::switch_zone ? H::SwitchRetry
                                           : H::CancelRetry;
        t->next = p.clock.utc() + 100ms;
    } else if ((op == Op::cancel && ok) || (op == Op::prepare && !ok)) {
        p.transfer->skills->release(e.identity.source, e.identity.transfer_id, false);
        remove_transfer(p, t);
    } else if (op == Op::prepare) {
        t->phase = H::Prepared;
        if (t->abort_requested)
            abort_transfer(p, t);
    } else if (op == Op::switch_zone) {
        auto packet = e.commit(p.transfer->key);
        if (!ok || !packet) {
            transfer_recovery(*t, "SwitchCompletionRejected");
            return;
        }
        packet->source_entity_id = t->entity;
        if (t->motion) {
            const auto &m = *t->motion;
            packet->has_motion_state = true;
            packet->spawn_x = m.spawn_x;
            packet->spawn_y = m.spawn_y;
            packet->spawn_z = m.spawn_z;
            packet->velocity_x = m.velocity_x;
            packet->velocity_y = m.velocity_y;
            packet->velocity_z = m.velocity_z;
            packet->has_input_state = m.has_input_state;
            if (m.has_input_state) {
                packet->input_x = m.input_x;
                packet->input_y = m.input_y;
                packet->is_sprinting = m.is_sprinting;
            }
            if (t->motion_time.time_since_epoch().count() > 0) {
                // Beyond GatewayServer.cs: the C# figure only covers the time spent inside the Gateway.
                // Add the one-way trip from the source zone (half its round trip) so the destination
                // also catches up the time the snapshot spent in transit. The wire format is unchanged.
                double transit = 0.;
                if (p.rtt_ms && t->source)
                    if (auto rtt = p.rtt_ms(t->source->peer); rtt && *rtt > 0)
                        transit = std::min(*rtt / 2000., 0.25);
                packet->catch_up_seconds = static_cast<float>(std::clamp(
                    std::chrono::duration<double>(p.clock.monotonic() - t->motion_time).count() + transit, 0.,
                    0.5));
            }
        }
        if (!transfer_reserve(p, *t)) {
            transfer_recovery(*t, "DestinationReservationRejected");
            return;
        }
        set_transfer_retry(*t, *packet);
        t->phase = H::CommitSent;
    }
}
constexpr std::array names{
    "PrepareInFlight", "PrepareRetry", "CancelInFlight", "CancelRetry",          "PreparedCancelPending",
    "Prepared",        "HandoffSent",  "DrainBegun",     "SwitchInFlight",       "SwitchRetry",
    "CommitSent",      "Activated",    "RetireSent",     "ConfirmingRetirement", "RecoveryRequired"};
bool observe_disconnected_transfer(RemoteTransfer &t, std::chrono::steady_clock::time_point now) {
    if (!t.disconnected_at || t.phase == H::RecoveryRequired || now - *t.disconnected_at <= 60s)
        return false;
    if (now >= t.next_disconnect_warning) {
        const auto &id = t.placement.identity;
        const auto elapsed = std::chrono::duration_cast<std::chrono::seconds>(now - *t.disconnected_at).count();
        std::clog << "[WARN] Disconnected transfer still pending: user=" << id.source.user_id
                  << " sourcePlacement=" << id.source.placement_id
                  << " destinationPlacement=" << id.destination.placement_id
                  << " phase=" << names[static_cast<unsigned>(t.phase)] << " elapsedSeconds=" << elapsed
                  << std::endl;
        t.next_disconnect_warning = now + 60s;
    }
    return true;
}
void pump_one(Ports &p, const std::shared_ptr<RemoteTransfer> &t, common::AuthTime now) {
    auto &r = *p.transfer;
    auto &e = t->placement;
    auto &id = e.identity;
    if (auto warning = t->diagnostic.observe(t->source->zone_id, t->destination->zone_id,
                                             names[static_cast<unsigned>(t->phase)], t->ready_received,
                                             t->recovery_reason, now))
        std::cout << *warning << '\n';
    if (!require_transfer_owner(p, t))
        return;
    if (t->phase == H::Prepared) {
        if (!t->join_queued)
            t->join_queued = send_transfer(p, *t->destination, t->join);
        gameshared::ZoneTransferHandoff handoff;
        std::string mac, reason;
        if (!t->handoff &&
            r.skills->freeze(id.source, id.destination, id.transfer_id, p.clock.utc(), handoff, mac, reason)) {
            if (!e.bind(handoff)) {
                transfer_recovery(*t, "HandoffBindRejected");
                return;
            }
            ZoneTransferSkillHandoff2Packet packet;
            packet.protocol_version = 2;
            packet.payload_hash = e.payload_hash;
            packet.payload_base64 = gameshared::encode_handoff_base64(handoff).value();
            packet.mac = mac;
            t->handoff = packet;
            if (t->ready_received)
                e.accept_ready(id.destination);
            set_transfer_retry(*t, packet);
            t->phase = H::HandoffSent;
        }
    }
    if (t->phase == H::HandoffSent && t->ready_received && t->handoff) {
        auto begin = e.drain_begin(t->retirement, t->handoff->payload_base64, t->handoff->mac, r.key);
        if (begin) {
            set_transfer_retry(*t, *begin);
            t->phase = H::DrainBegun;
        }
    }
    if (t->phase == H::Activated && e.phase == P::ready_to_retire) {
        ZoneSourceRetire2Packet retire;
        retire.protocol_version = 2;
        fields(retire) = fields(id.source);
        retire.retirement_id = t->retirement;
        retire.retirement_reason = "Switch";
        retire.final_event_sequence = e.sequence;
        set_transfer_retry(*t, retire);
        t->phase = H::RetireSent;
    }
}
} // namespace
void submit_transfer_placement(Ports &p, const std::shared_ptr<RemoteTransfer> &t, Op op) {
    const auto &e = t->placement;
    auto &d = e.identity.destination;
    PlacementRequest req{};
    if (op == Op::switch_zone)
        req = e.switch_request.value();
    else {
        req.operation = op;
        req.source = {e.consumer, d.placement_id, d.zone_id, d.zone_name};
    }
    auto queue = p.transfer->completions;
    auto generation = p.state.generation;
    auto deliver = [queue, generation, op, attempt = ++t->operation_generation,
                    weak = std::weak_ptr(t)](PlacementResponse response) {
        queue->push(generation, {weak, op, attempt, std::move(response)});
    };
    try {
        p.transfer->submit(req, p.transfer->cancellation.get_token(), p.clock.monotonic(), deliver);
    } catch (...) {
        deliver({"Unavailable", d.placement_id, {}});
    }
}
void transfer_recovery(RemoteTransfer &t, std::string_view reason, bool mark_placement) {
    if (t.recovery_reason.empty())
        t.recovery_reason = reason;
    t.phase = H::RecoveryRequired;
    if (mark_placement && t.placement.phase != P::aborted)
        t.placement.phase = P::recovery_required;
}
void abort_transfer(Ports &p, const std::shared_ptr<RemoteTransfer> &t) {
    t->abort_requested = true;
    if (t->phase == H::PrepareInFlight)
        return;
    if (t->cancel_queued) {
        cancel_placement(p, t);
        return;
    }
    ZoneInitialAdmissionCancel2Packet packet;
    packet.protocol_version = 2;
    packet.reason = "TransferAborted";
    fields(packet) = fields(t->placement.identity.destination);
    set_transfer_retry(*t, packet);
    t->phase = H::PreparedCancelPending;
}
bool require_transfer_owner(Ports &p, const std::shared_ptr<RemoteTransfer> &t) {
    if (current(p, *t))
        return true;
    lost(p, t);
    return false;
}
void on_remote_transfer_peer_lost(Ports &p, PeerKey peer) {
    if (!p.transfer)
        return;
    for (const auto &[key, t] : p.transfer->ids)
        if (t->source->peer == peer || t->destination->peer == peer)
            lost(p, t);
}
void pump_transfers(Ports &p) {
    auto &r = *p.transfer;
    r.completions->drain(p.state.generation, [&](TransferCompletion c) { complete(p, std::move(c)); });
    auto now = p.clock.utc();
    const auto monotonic_now = p.clock.monotonic();
    std::size_t disconnected_waits = 0;
    for (const auto &[key, t] : r.ids) {
        pump_one(p, t, now);
        disconnected_waits += observe_disconnected_transfer(*t, monotonic_now);
    }
    if (p.metrics)
        p.metrics->at("gateway_disconnected_transfer_waits_over_60s").set(static_cast<double>(disconnected_waits));
    now = p.clock.utc();
    bool attempted = false;
    for (const auto &t : r.retries) {
        if (t->phase == H::RecoveryRequired || t->next > now ||
            (!current(p, *t) && t->phase != H::PreparedCancelPending && t->phase != H::CancelRetry))
            continue;
        if (t->phase == H::PrepareRetry || t->phase == H::CancelRetry || t->phase == H::SwitchRetry) {
            Op op = t->phase == H::PrepareRetry  ? Op::prepare
                    : t->phase == H::CancelRetry ? Op::cancel
                                                 : Op::switch_zone;
            t->phase = op == Op::prepare  ? H::PrepareInFlight
                       : op == Op::cancel ? H::CancelInFlight
                                          : H::SwitchInFlight;
            t->placement.phase = op == Op::prepare  ? P::prepare_in_flight
                                 : op == Op::cancel ? P::cancel_in_flight
                                                    : P::switch_in_flight;
            attempted = true;
            submit_transfer_placement(p, t, op);
            continue;
        }
        if (std::holds_alternative<std::monostate>(t->retry))
            continue;
        attempted = true;
        bool accepted = std::visit(
            [&](const auto &packet) {
                using T = std::decay_t<decltype(packet)>;
                if constexpr (std::is_same_v<T, std::monostate>)
                    return false;
                else {
                    constexpr bool src = std::is_same_v<T, ZoneTransferDrainBegin2Packet> ||
                                         std::is_same_v<T, ZoneSourceRetire2Packet> ||
                                         std::is_same_v<T, ZoneSourceRetireConfirm2Packet>;
                    return send_transfer(p, src ? *t->source : *t->destination, packet);
                }
            },
            t->retry);
        if (accepted && t->phase == H::PreparedCancelPending &&
            std::holds_alternative<ZoneInitialAdmissionCancel2Packet>(t->retry)) {
            t->cancel_queued = true;
            t->retry = {};
            cancel_placement(p, t);
            continue;
        }
        t->next = now + std::min(100ms * (1 << t->exponent), 2000ms);
        t->exponent = std::min(t->exponent + 1, 5u);
    }
    if (attempted && r.retries.size() > 1)
        r.retries.splice(r.retries.end(), r.retries, r.retries.begin());
}
} // namespace seamless::gateway

namespace seamless::gateway {
bool has_lost_transfer_session_owner(Ports &p, const GatewaySession &s) {
    auto t = p.transfer ? p.transfer->sessions.get(s.session_id) : nullptr;
    return t && t->session.get() == &s && !session_current(p, *t);
}
} // namespace seamless::gateway
