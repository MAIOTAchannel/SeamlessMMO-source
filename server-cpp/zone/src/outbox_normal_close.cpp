#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/zone/outbox_normal_close.hpp>

namespace seamless::zone {
using namespace gameshared;
PlacementNormalCloseCoordinator::PlacementNormalCloseCoordinator(PlacementOutboxRuntime &runtime,
                                                                 OutboxLifecycleRegistry &registry,
                                                                 std::size_t maximum)
    : runtime_(runtime), registry_(registry), maximum_(maximum) {
    if (!maximum)
        throw std::invalid_argument("normal close capacity must be positive");
}
bool PlacementNormalCloseCoordinator::exact(const Entry &e) const {
    return e.peer && e.peer->current() && registry_.session(e.tuple.session_id) == e.tuple;
}
PlacementNormalCloseCoordinator::Ready PlacementNormalCloseCoordinator::packet(const Entry &e) {
    auto ready = outbox_packet<Ready>(e.tuple);
    ready.retirement_id = e.retirement;
    ready.final_event_sequence = e.final;
    return ready;
}
bool PlacementNormalCloseCoordinator::begin(const progress_wire::ZoneNormalCloseBegin2Packet &p,
                                            const OutboxConnection &peer, std::optional<Ready> &ready) {
    ready.reset();
    if (disposed_ || !peer || !peer->current() || !valid_gateway_control_packet(p))
        return false;
    auto t = outbox_tuple(p);
    if (registry_.session(t.session_id) != t)
        return false;
    auto pos = entries_.find(t.placement_id);
    if (pos != entries_.end()) {
        auto &e = *pos->second;
        if (e.tuple != t || e.retirement != p.retirement_id || (e.peer != peer && e.peer->current()))
            return false;
        runtime_.rebind_maintenance(t, p.retirement_id, peer);
        e.peer = peer;
        if (e.ready)
            ready = packet(e);
        return true;
    }
    if (entries_.size() >= maximum_)
        return false;
    auto view = runtime_.current(t.placement_id);
    if (!view || !view->authority.current)
        return false;
    auto &r = *view->authority.current;
    if (r.original_c2 != t || r.phase != Phase::active || r.role != ZoneLifecycleAuthorityRole::main ||
        r.operation_intent != ZoneLifecycleOperationIntent::none ||
        r.recovery_action != ZoneLifecycleRecoveryAction::none || !r.correlations.recovery_id.empty() ||
        !r.correlations.retirement_id.empty() || r.correlations.has_transfer() || r.receipt || r.handoff ||
        r.generation == INT64_MAX || !runtime_.bind_maintenance(t, p.retirement_id, peer))
        return false;
    auto e = std::make_shared<Entry>();
    e->tuple = t;
    e->peer = peer;
    e->retirement = p.retirement_id;
    entries_.emplace(t.placement_id, e);
    if (r.permit_phase != ZoneLifecyclePermitPhase::grant_intent)
        advance(e, Phase::drain_intent);
    return true;
}
bool PlacementNormalCloseCoordinator::advance(const Handle &e, Phase target) {
    auto expected = e->expected;
    e->busy = runtime_.post(
        e->tuple.placement_id,
        [e, expected, target](PlacementStorage &s) {
            auto r = s.sidecar->checkpoint().current.value();
            if (r.original_c2 != e->tuple || r.phase != expected || r.generation == INT64_MAX ||
                r.recovery_action != ZoneLifecycleRecoveryAction::none ||
                !r.correlations.recovery_id.empty() ||
                (expected != Phase::active && r.correlations.retirement_id != e->retirement))
                throw std::runtime_error("normal close authority changed");
            ++r.generation;
            r.phase = target;
            r.operation_intent = ZoneLifecycleOperationIntent::close;
            r.correlations.retirement_id = e->retirement;
            r.outbox = s.journal->lifecycle_snapshot();
            s.sidecar->persist(encode_authority(r, s.identity));
            if (target == Phase::drain_intent)
                s.normal_close_intent_durable = true;
        },
        [e, target](const PlacementCompletion &c) {
            e->busy = false;
            if (!c.success || !c.checkpoint.current) {
                e->failed = true;
                return;
            }
            auto &r = *c.checkpoint.current;
            if (r.phase != target || r.original_c2 != e->tuple ||
                r.correlations.retirement_id != e->retirement ||
                (target == Phase::lifecycle_intent &&
                 (r.outbox.seal_state != ZoneLifecycleOutboxSealState::sealed ||
                  r.outbox.final_sequence != e->final))) {
                e->failed = true;
                return;
            }
            e->expected = target;
        });
    return e->busy;
}
void PlacementNormalCloseCoordinator::drain_main_loop() {
    for (const auto &[id, e] : entries_) {
        if (e->busy || e->failed || e->ready || !exact(*e))
            continue;
        auto view = runtime_.current(id);
        if (!view || !view->authority.current)
            continue;
        auto &r = *view->authority.current;
        if (r.phase != e->expected || r.original_c2 != e->tuple) {
            e->failed = true;
            continue;
        }
        switch (r.phase) {
        case Phase::active:
            if (r.permit_phase != ZoneLifecyclePermitPhase::grant_intent)
                advance(e, Phase::drain_intent);
            break;
        case Phase::drain_intent:
            if (!e->fenced) {
                e->fenced = true;
                break;
            }
            advance(e, Phase::draining);
            break;
        case Phase::draining:
            if (view->outstanding_data || (r.permit_phase != ZoneLifecyclePermitPhase::none &&
                                           r.permit_phase != ZoneLifecyclePermitPhase::released))
                break;
            if (!e->sealed) {
                e->busy = runtime_.post(
                    id, [](auto &s) { s.journal->seal(); },
                    [e](const auto &c) {
                        e->busy = false;
                        e->sealed = c.success;
                        e->failed = !c.success;
                    });
            } else if (view->journal.seal_state == ZoneLifecycleOutboxSealState::sealed &&
                       view->journal.last_issued_sequence == view->journal.last_acknowledged_sequence) {
                e->final = view->journal.final_sequence;
                advance(e, Phase::drain_ready);
            }
            break;
        case Phase::drain_ready:
            advance(e, Phase::lifecycle_intent);
            break;
        case Phase::lifecycle_intent:
            if (!view->outstanding_data && e->final >= 0 && view->journal.final_sequence == e->final &&
                view->journal.last_acknowledged_sequence == e->final) {
                e->ready = true;
                results_.push_back(e);
            }
            break;
        default:
            e->failed = true;
            break;
        }
    }
}
std::optional<PlacementNormalCloseCoordinator::Ready> PlacementNormalCloseCoordinator::dequeue_ready() {
    while (!results_.empty()) {
        auto e = results_.front();
        results_.pop_front();
        auto it = entries_.find(e->tuple.placement_id);
        if (it != entries_.end() && it->second == e && exact(*e))
            return packet(*e);
    }
    return {};
}
bool PlacementNormalCloseCoordinator::has_placement(std::string_view id) const {
    return entries_.contains(id);
}
bool PlacementNormalCloseCoordinator::allows_source_retirement(
    const progress_wire::ZoneSourceRetire2Packet &p) const {
    auto it = entries_.find(p.placement_id);
    if (it == entries_.end() || p.retirement_reason != "Close")
        return false;
    const auto &e = *it->second;
    return e.ready && e.tuple == outbox_tuple(p) && e.final == p.final_event_sequence &&
           e.retirement == p.retirement_id;
}
bool PlacementNormalCloseCoordinator::notify_source_retirement_accepted(
    const progress_wire::ZoneSourceRetire2Packet &p) {
    if (!allows_source_retirement(p))
        return false;
    entries_.erase(p.placement_id);
    return true;
}
void PlacementNormalCloseCoordinator::dispose() {
    for (const auto &[id, e] : entries_)
        runtime_.cancel_maintenance(e->tuple, e->retirement);
    disposed_ = true;
    entries_.clear();
    results_.clear();
}
} // namespace seamless::zone
