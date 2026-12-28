#include <seamless/zone/outbox_transfer_drain.hpp>
#include <seamless/zone/transfer_control.hpp>
#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/common/crypto.hpp>
namespace seamless::zone {
using namespace gameshared;
namespace {
using Drain = TransferDrainCoordinator;
using Kind = OrchestrationKind;
template <class P> OrchestrationRequest evidence(const P &p) {
    OrchestrationRequest r;
    r.protocol_version = p.protocol_version;
    r.identity = transfer_identity(p);
    r.handoff_payload_hash = p.handoff_payload_hash;
    if constexpr (std::is_same_v<P, Drain::Begin>) {
        r.kind = Kind::drain_begin;
        r.retirement_id = p.retirement_id;
        r.handoff_mac = p.handoff_mac;
        r.handoff_payload_base64 = p.handoff_payload_base64;
    }
    if constexpr (std::is_same_v<P, Drain::Ready>) {
        r.kind = Kind::drain_ready;
        r.final_event_sequence = p.final_event_sequence;
    }
    if constexpr (std::is_same_v<P, Drain::Abort>) {
        r.kind = Kind::drain_abort;
    }
    if constexpr (std::is_same_v<P, Drain::AbortAck>) {
        r.kind = Kind::drain_abort_ack;
        r.receipt_id = p.abort_receipt_id;
        r.outcome = p.outcome;
    }
    if constexpr (std::is_same_v<P, Drain::Applied> || std::is_same_v<P, Drain::AppliedReceipt>) {
        r.kind =
            std::is_same_v<P, Drain::Applied> ? Kind::retirement_applied : Kind::retirement_applied_receipt;
        r.final_event_sequence = p.final_event_sequence;
        r.retirement_id = p.retirement_id;
        r.source_retire_receipt_id = p.source_retire_receipt_id;
        r.applied_id = p.applied_id;
    }
    return r;
}
template <class P, class Q> bool exact_identity(const P &p, const Q &q) {
    auto a = transfer_identity(p), b = transfer_identity(q);
    return p.protocol_version == q.protocol_version && p.handoff_payload_hash == q.handoff_payload_hash &&
           a.source == b.source && a.destination == b.destination && a.handoff_id == b.handoff_id &&
           a.transfer_id == b.transfer_id;
}
bool bind_peer(OutboxConnection &old, const OutboxConnection &peer) {
    if (!peer || !peer->current() || (old != peer && old && old->current()))
        return false;
    old = peer;
    return true;
}
} // namespace
PlacementTransferDrainCoordinator::PlacementTransferDrainCoordinator(PlacementOutboxRuntime &r,
                                                                     OutboxLifecycleRegistry &l,
                                                                     std::string key, std::size_t maximum)
    : key_(std::move(key)), maximum_(maximum), runtime_(r), registry_(l) {
    if (key_.size() != 32 || !maximum_)
        throw std::invalid_argument("invalid transfer drain configuration");
}
PlacementTransferDrainCoordinator::Handle
PlacementTransferDrainCoordinator::lookup(std::string_view id) const {
    auto i = entries_.find(id);
    return i == entries_.end() ? nullptr : i->second;
}
bool PlacementTransferDrainCoordinator::current(const Entry &e) const {
    return e.peer && e.peer->current() && registry_.session(e.source.session_id) == e.source;
}
bool PlacementTransferDrainCoordinator::matches(const Entry &e, const AuthorityRecord &r, Phase phase) {
    if (r.original_c2 != e.source || r.role != ZoneLifecycleAuthorityRole::main || r.phase != phase ||
        r.receipt || r.recovery_action != ZoneLifecycleRecoveryAction::none)
        return false;
    if (phase == Phase::active)
        return r.operation_intent == ZoneLifecycleOperationIntent::none && !r.handoff &&
               r.correlations == ZoneLifecycleCorrelations{};
    return r.operation_intent == ZoneLifecycleOperationIntent::switch_ && r.correlations == e.correlations &&
           r.handoff == e.handoff &&
           (phase != Phase::lifecycle_intent ||
            (r.outbox.seal_state == ZoneLifecycleOutboxSealState::sealed &&
             r.outbox.final_sequence == e.final));
}
bool PlacementTransferDrainCoordinator::persist(const Handle &e, Phase target) {
    const auto expected = e->phase;
    e->busy = runtime_.post(
        e->source.placement_id,
        [e, expected, target](PlacementStorage &s) {
            auto r = s.sidecar->checkpoint().current.value();
            if (!matches(*e, r, expected) || r.generation == INT64_MAX)
                throw std::runtime_error("transfer authority changed");
            ++r.generation;
            r.phase = target;
            r.operation_intent = ZoneLifecycleOperationIntent::switch_;
            r.handoff = e->handoff;
            r.correlations = e->correlations;
            // ZonePlacementOutboxRuntime.NextTransferDrainRecord retains the previous
            // Active snapshot on the edge that first introduces the outgoing handoff.
            if(target!=Phase::drain_intent)r.outbox=s.journal->lifecycle_snapshot();
            s.sidecar->persist(encode_authority(r, s.identity));
            if (target == Phase::drain_intent)
                s.transfer_production_fenced = true;
        },
        [e, target](const auto &c) {
            e->busy = false;
            if (!c.success || !c.checkpoint.current || !matches(*e, *c.checkpoint.current, target))
                e->failed = true;
            else
                e->persisted = target;
        });
    return e->busy;
}
bool PlacementTransferDrainCoordinator::begin(const Begin &p, const OutboxConnection &peer) {
    if (disposed_ || !peer || !peer->current() ||
        p.handoff_payload_base64.size() > maximum_handoff_encoded_length ||
        !verify_orchestration(evidence(p), p.mac, key_))
        return false;
    auto h = decode_handoff_base64(p.handoff_payload_base64);
    auto id = transfer_identity(p);
    if (!h || h->source != id.source || h->destination != id.destination ||
        h->transfer_id != id.transfer_id || h->handoff_id != id.handoff_id ||
        handoff_hash(*h) != p.handoff_payload_hash || !verify_handoff(*h, p.handoff_mac, key_) ||
        registry_.session(id.source.session_id) != id.source)
        return false;
    if (auto old = lookup(id.transfer_id)) {
        if (!exact_identity(old->begin, p) || old->begin.retirement_id != p.retirement_id ||
            old->begin.handoff_payload_base64 != p.handoff_payload_base64 ||
            old->begin.handoff_mac != p.handoff_mac || !bind_peer(old->peer, peer))
            return false;
        schedule(old);
        return true;
    }
    if (entries_.size() >= maximum_)
        return false;
    auto e = std::make_shared<Entry>();
    e->begin = p;
    e->source = id.source;
    e->peer = peer;
    e->handoff = {*handoff_bytes(*h), p.handoff_mac};
    e->correlations = {"", p.retirement_id, id.transfer_id, id.handoff_id, p.handoff_payload_hash};
    auto v = runtime_.current(e->source.placement_id);
    if (!v || !v->maintenance.empty() || !v->authority.current ||
        v->authority.current->generation == INT64_MAX || !matches(*e, *v->authority.current, Phase::active))
        return false;
    entries_.emplace(id.transfer_id, e);
    if (v->authority.current->permit_phase != ZoneLifecyclePermitPhase::grant_intent &&
        !runtime_.pending_control(e->source.placement_id))
        persist(e, Phase::drain_intent);
    return true;
}
void PlacementTransferDrainCoordinator::drain_main_loop() {
    for (const auto &[id, e] : entries_) {
        if (e->busy || e->failed || e->abort || e->ready || !current(*e))
            continue;
        auto v = runtime_.current(e->source.placement_id);
        if (!v || !v->authority.current)
            continue;
        const auto &r = *v->authority.current;
        if (e->persisted) {
            e->phase = *e->persisted;
            e->persisted.reset();
        }
        if (!matches(*e, r, e->phase)) {
            e->failed = true;
            continue;
        }
        switch (e->phase) {
        case Phase::active:
            if (v->maintenance.empty() && r.permit_phase != ZoneLifecyclePermitPhase::grant_intent &&
                !runtime_.pending_control(e->source.placement_id))
                persist(e, Phase::drain_intent);
            break;
        case Phase::drain_intent:
            if (!e->fenced)
                e->fenced = true;
            else
                persist(e, Phase::draining);
            break;
        case Phase::draining:
            if (v->outstanding_data || (r.permit_phase != ZoneLifecyclePermitPhase::none &&
                                        r.permit_phase != ZoneLifecyclePermitPhase::released))
                break;
            if (!e->sealed) {
                e->busy = runtime_.post(
                    e->source.placement_id, [](auto &s) { s.journal->seal(); },
                    [e](const auto &c) {
                        e->busy = false;
                        e->sealed = c.success;
                        e->failed = !c.success;
                    });
            } else if (v->journal.seal_state == ZoneLifecycleOutboxSealState::sealed &&
                       v->journal.last_acknowledged_sequence == v->journal.final_sequence) {
                e->final = v->journal.final_sequence;
                persist(e, Phase::drain_ready);
            }
            break;
        case Phase::drain_ready:
            persist(e, Phase::lifecycle_intent);
            break;
        case Phase::lifecycle_intent: {
            auto p = transfer_packet<Ready>(transfer_identity(e->begin), e->begin.handoff_payload_hash);
            p.final_event_sequence = e->final;
            p.source_entity_id = -1;
            if (auto mac = sign_orchestration(evidence(p), key_)) {
                p.mac = *mac;
                e->ready = p;
                schedule(e);
            } else
                e->failed = true;
            break;
        }
        default:
            e->failed = true;
            break;
        }
    }
}
void PlacementTransferDrainCoordinator::schedule(const Handle &e) {
    if (!e->queued && (e->abort || e->ready)) {
        e->queued = true;
        outbound_.push_back(e);
    }
}
bool PlacementTransferDrainCoordinator::abort(const Abort &p, const OutboxConnection &peer,
                                              std::optional<AbortAck> &out) {
    out.reset();
    auto e = lookup(p.transfer_id);
    if (!e || !verify_orchestration(evidence(p), p.mac, key_) || !exact_identity(e->begin, p) ||
        !bind_peer(e->peer, peer))
        return false;
    if (!e->abort) {
        auto v = runtime_.current(e->source.placement_id);
        if (e->busy || e->failed || e->persisted || e->phase != Phase::active || !v ||
            !v->maintenance.empty() || !v->authority.current ||
            !matches(*e, *v->authority.current, Phase::active))
            return false;
        auto ack = transfer_packet<AbortAck>(transfer_identity(e->begin), e->begin.handoff_payload_hash);
        ack.outcome = "Aborted";
        auto id = common::make_guid();
        if (!id)
            return false;
        ack.abort_receipt_id = *id;
        auto mac = sign_orchestration(evidence(ack), key_);
        if (!mac)
            return false;
        ack.mac = *mac;
        e->abort = ack;
    }
    out = e->abort;
    schedule(e);
    return true;
}
std::optional<TransferDrainCoordinator::Outbound> PlacementTransferDrainCoordinator::dequeue() {
    while (!outbound_.empty()) {
        auto e = outbound_.front();
        outbound_.pop_front();
        e->queued = false;
        if (lookup(e->begin.transfer_id) != e || !current(*e))
            continue;
        if (e->abort)
            return *e->abort;
        if (e->ready)
            return *e->ready;
    }
    return {};
}
bool PlacementTransferDrainCoordinator::authorize_control(const Outbound &out,
                                                          const OutboxConnection &peer) const {
    return std::visit(
        [&](const auto &p) {
            auto e = lookup(p.transfer_id);
            if (!e || !peer || !peer->current() || peer != e->peer || !exact_identity(e->begin, p) ||
                !verify_orchestration(evidence(p), p.mac, key_))
                return false;
            using P = std::decay_t<decltype(p)>;
            if constexpr (std::is_same_v<P, Ready>)
                return e->ready && e->ready->mac == p.mac;
            else if constexpr (std::is_same_v<P, AbortAck>)
                return e->abort && e->abort->mac == p.mac;
            else
                return e->applied && e->applied->mac == p.mac;
        },
        out);
}
bool PlacementTransferDrainCoordinator::complete_abort_ack(const AbortAck &p) {
    auto e = lookup(p.transfer_id);
    return e && e->abort && e->abort->mac == p.mac && exact_identity(e->begin, p) &&
           verify_orchestration(evidence(p), p.mac, key_) && complete(p.transfer_id);
}
bool PlacementTransferDrainCoordinator::resolve_switch_retirement(
    const progress_wire::ZoneSourceRetire2Packet &p, std::string &id) const {
    id.clear();
    if (p.retirement_reason != "Switch")
        return false;
    for (auto &[transfer, e] : entries_)
        if (e->ready && e->source == outbox_tuple(p) && e->final == p.final_event_sequence &&
            e->begin.retirement_id == p.retirement_id) {
            id = transfer;
            return true;
        }
    return false;
}
bool PlacementTransferDrainCoordinator::apply_retirement(
    const progress_wire::ZoneSourceRetireConfirm2Packet &p, const OutboxConnection &peer,
    std::optional<Applied> &out) {
    out.reset();
    if (!valid_gateway_control_packet(p))
        return false;
    auto req = outbox_packet<progress_wire::ZoneSourceRetire2Packet>(outbox_tuple(p));
    req.retirement_reason = p.retirement_reason;
    req.retirement_id = p.retirement_id;
    req.final_event_sequence = p.final_event_sequence;
    std::string id;
    if (!resolve_switch_retirement(req, id))
        return false;
    auto e = lookup(id);
    if (!bind_peer(e->peer, peer))
        return false;
    if (!e->applied) {
        auto packet = transfer_packet<Applied>(transfer_identity(e->begin), e->begin.handoff_payload_hash);
        packet.final_event_sequence = e->final;
        packet.retirement_id = p.retirement_id;
        packet.source_retire_receipt_id = p.receipt_id;
        auto guid = common::make_guid();
        if (!guid)
            return false;
        packet.applied_id = *guid;
        auto mac = sign_orchestration(evidence(packet), key_);
        if (!mac)
            return false;
        packet.mac = *mac;
        e->applied = packet;
    }
    if (e->applied->source_retire_receipt_id != p.receipt_id)
        return false;
    out = e->applied;
    return true;
}
bool PlacementTransferDrainCoordinator::rebind_applied(std::string_view id, const OutboxConnection &peer) {
    auto e = lookup(id);
    return e && e->applied && bind_peer(e->peer, peer);
}
bool PlacementTransferDrainCoordinator::complete_applied_receipt(const AppliedReceipt &p,
                                                                 const OutboxConnection &peer) {
    auto e = lookup(p.transfer_id);
    if (!e || !e->applied || !peer || peer != e->peer || !peer->current() || !exact_identity(e->begin, p) ||
        !verify_orchestration(evidence(p), p.mac, key_))
        return false;
    auto &a = *e->applied;
    return a.retirement_id == p.retirement_id && a.applied_id == p.applied_id &&
           a.source_retire_receipt_id == p.source_retire_receipt_id &&
           a.final_event_sequence == p.final_event_sequence && complete(p.transfer_id);
}
bool PlacementTransferDrainCoordinator::complete(std::string_view id) {
    auto it = entries_.find(id);
    if (it == entries_.end())
        return false;
    if (it->second->queued)
        std::erase(outbound_, it->second);
    entries_.erase(it);
    return true;
}
void PlacementTransferDrainCoordinator::dispose() {
    disposed_ = true;
    entries_.clear();
    outbound_.clear();
}
} // namespace seamless::zone
