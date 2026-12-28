#include <seamless/common/auth_token.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/zone/durable_admission.hpp>
#include <seamless/zone/outbox_authority_adapters.hpp>
namespace seamless::zone {
using namespace gameshared;
using WirePhase = ZoneLifecycleAuthorityPhase;
namespace {
template <class T> std::optional<T> pop(std::deque<T> &queue) {
    if (queue.empty())
        return {};
    auto value = std::move(queue.front());
    queue.pop_front();
    return value;
}
} // namespace
DurableAdmissionCoordinator::DurableAdmissionCoordinator(PlacementOutboxRuntime &runtime,
                                                         OutboxLifecycleRegistry &registry,
                                                         std::size_t maximum, std::string key,
                                                         TransferSkillCatalogSnapshot catalog, Clock now)
    : runtime_(runtime), registry_(registry), maximum_(maximum), key_(std::move(key)),
      catalog_(std::move(catalog)), now_(std::move(now)) {
    if (!maximum_ || !now_ || key_.size() != 32)
        throw std::invalid_argument("invalid admission configuration");
}
DurableAdmissionCoordinator::~DurableAdmissionCoordinator() { dispose(); }
void DurableAdmissionCoordinator::attach_host(std::function<bool()> allowed, std::function<void()> detach) {
    if (!lifetime_ || detach_)
        throw std::logic_error("admission cannot attach to another host");
    barrier_ = std::move(allowed);
    detach_ = std::move(detach);
}
void DurableAdmissionCoordinator::dispose() {
    if (!lifetime_)
        return;
    lifetime_.reset();
    pending_.clear();
    results_.clear();
    activations_.clear();
    gameplay_.clear();
    barrier_ = {};
    if (auto detach = std::move(detach_))
        detach();
}
DurableAdmissionCoordinator::Entry DurableAdmissionCoordinator::find(const PlacementTuple &t) const {
    auto it = pending_.find(t.admission_attempt_id);
    if (it != pending_.end() && it->second->tuple == t)
        return it->second;
    return {};
}
bool DurableAdmissionCoordinator::mark_initial_admission_event_path_opened(const Join &join) {
    auto entry = find(outbox_tuple(join));
    if (!entry || join.admission_purpose != "Initial")
        return false;
    entry->event_path_opened = true;
    return true;
}
bool DurableAdmissionCoordinator::can_accept_lifecycle_event(const Join &join) const {
    return lifetime_ && registry_.active(outbox_tuple(join)).has_value();
}
std::optional<AdmissionCoordinator::Join>
DurableAdmissionCoordinator::active_lifecycle_snapshot(const Committed &committed) const {
    if (!lifetime_)
        return {};
    auto entry = registry_.active(outbox_tuple(committed));
    if (!entry)
        return {};
    return outbox_packet<Join>(entry->join);
}
bool DurableAdmissionCoordinator::try_begin(const Join &join) {
    auto t = outbox_tuple(join);
    if (!valid_admission_tuple(t) || !ordinary_admission_open() || reserved_count() >= maximum_ ||
        pending_.contains(t.admission_attempt_id) || registry_.has_session(t.session_id))
        return false;
    for (const auto &[k, e] : pending_)
        if (e->tuple.session_id == t.session_id)
            return false;
    auto e = std::make_shared<Pending>();
    e->join = join;
    e->tuple = t;
    e->started = now_();
    pending_.emplace(t.admission_attempt_id, e);
    if (t.admission_purpose == "Transfer" || open(e, {}))
        return true;
    pending_.erase(t.admission_attempt_id);
    return false;
}
bool DurableAdmissionCoordinator::open(const Entry &e, std::optional<ZoneLifecycleSignedHandoff> handoff) {
    ZoneLifecycleAuthorityRecord r{};
    r.generation = 1;
    r.role = handoff ? ZoneLifecycleAuthorityRole::transfer_prepared : ZoneLifecycleAuthorityRole::main;
    r.phase = WirePhase::ready_authorized;
    r.permit_phase = ZoneLifecyclePermitPhase::none;
    r.operation_intent = ZoneLifecycleOperationIntent::none;
    r.recovery_action = ZoneLifecycleRecoveryAction::none;
    r.original_c2 = e->tuple;
    r.outbox.seal_state = ZoneLifecycleOutboxSealState::never_opened;
    if (handoff) {
        auto h = handoff->payload().value();
        r.correlations.transfer_id = h.transfer_id;
        r.correlations.handoff_id = h.handoff_id;
        r.correlations.handoff_payload_hash = handoff->payload_hash().value();
        r.handoff = std::move(handoff);
    }
    if (!runtime_.open(std::move(r), [this, e,
                                      life = std::weak_ptr(lifetime_)](const PlacementCompletion &c) {
            if (life.expired() || find(e->tuple) != e)
                return;
            auto result = outbox_packet<Result>(e->tuple);
            if (!c.success) {
                e->phase = Phase::recovery;
                result.outcome = "RecoveryRequired";
                result.reason = "OpenFailed";
            } else if (e->phase != Phase::opening || (e->connection && !e->connection->current(&e->tuple))) {
                e->phase = Phase::recovery;
                return;
            } else {
                e->phase = Phase::ready;
                result.outcome = "Ready";
            }
            results_.push_back(std::move(result));
        }))
        return false;
    e->phase = Phase::opening;
    return true;
}
bool DurableAdmissionCoordinator::authorize(const PlacementTuple &t,
                                            const netpacket::packets::ZoneTransferSkillHandoff2Packet &p,
                                            const OutboxConnection &peer) {
    auto e = find(t);
    if (!gameshared::valid_gateway_control_packet(p) || !e || e->phase != Phase::waiting || !peer ||
        !peer->current(&t))
        return false;
    auto h = decode_handoff_base64(p.payload_base64);
    if (!h || h->destination != t || !validate_handoff(*h, &catalog_).empty() ||
        handoff_hash(*h) != p.payload_hash || !verify_handoff(*h, p.mac, key_))
        return false;
    e->connection = peer;
    if (open(e, ZoneLifecycleSignedHandoff{handoff_bytes(*h).value(), p.mac}))
        return true;
    e->connection.reset();
    return false;
}
bool DurableAdmissionCoordinator::can_publish(const Result &r) {
    auto e = find(outbox_tuple(r));
    return r.outcome == "Ready" && e && e->phase == Phase::ready;
}
bool DurableAdmissionCoordinator::retain_prepared_ready(const Result &r) {
    if (!can_publish(r) || r.admission_purpose != "Transfer")
        return false;
    find(outbox_tuple(r))->phase = Phase::prepared;
    return true;
}
bool DurableAdmissionCoordinator::mark_ready(const Result &r) {
    auto e = find(outbox_tuple(r));
    if (r.outcome != "Ready" || !e || (e->phase != Phase::ready && e->phase != Phase::prepared))
        return false;
    e->phase = Phase::published;
    return true;
}
bool DurableAdmissionCoordinator::commit(const Committed &c, const OutboxConnection &peer,
                                         std::optional<Receipt> &replay) {
    replay.reset();
    auto t = outbox_tuple(c);
    if (!lifetime_ || !peer || t.admission_purpose != "Initial" || !peer->current(&t) ||
        !gameshared::valid_gateway_control_packet(c))
        return false;
    if (auto active = registry_.active(t)) {
        if (gameplay_.contains(t.admission_attempt_id) ||
            registry_.adopt(*active, peer) != LifecycleAdoption::duplicate_exact)
            return false;
        replay = outbox_packet<Receipt>(t);
        return true;
    }
    auto e = find(t);
    if (!e)
        return false;
    if (e->phase >= Phase::intent_pending && e->phase <= Phase::await_rebind)
        return e->connection == peer;
    if (e->phase != Phase::published)
        return false;
    e->connection = peer;
    e->phase = Phase::intent_pending;
    return true;
}
bool DurableAdmissionCoordinator::current_prepared(const PlacementTuple &t) {
    auto e = find(t);
    return e && e->phase == Phase::published && t.admission_purpose == "Transfer" && e->connection &&
           e->connection->current(&t);
}
bool DurableAdmissionCoordinator::commit_prepared(const OrchestrationRequest &r,
                                                  const OutboxConnection &peer) {
    const auto &t = r.identity.destination;
    if (!current_prepared(t) || !peer || !peer->current(&t) || r.kind != OrchestrationKind::commit)
        return false;
    auto e = find(t);
    if (e->connection != peer)
        return false;
    e->phase = Phase::intent_pending;
    return true;
}
bool DurableAdmissionCoordinator::detach_committed(const Join &j, const OutboxConnection &disconnected) {
    auto e = find(outbox_tuple(j));
    if (!e || j.admission_purpose != "Initial" || !disconnected || e->connection != disconnected ||
        e->phase < Phase::intent_pending || e->phase > Phase::await_rebind)
        return false;
    e->detached = std::move(e->connection);
    return true;
}
bool DurableAdmissionCoordinator::rebind_committed(const Committed &c, const OutboxConnection &peer) {
    auto t = outbox_tuple(c);
    auto e = find(t);
    if (!gameshared::valid_gateway_control_packet(c) || !e || t.admission_purpose != "Initial" ||
        !e->detached || e->connection || e->detached == peer || e->detached->current(&t) || !peer ||
        !peer->current(&t) || e->phase < Phase::intent_pending || e->phase > Phase::await_rebind)
        return false;
    e->connection = peer;
    e->detached.reset();
    return e->phase != Phase::await_rebind || publish(e);
}
bool DurableAdmissionCoordinator::publish(const Entry &e) {
    auto adoption = registry_.adopt({e->tuple, lifecycle_placement_identity(e->tuple)}, e->connection);
    if (adoption != LifecycleAdoption::adopted && adoption != LifecycleAdoption::duplicate_exact) {
        e->phase = Phase::recovery;
        return false;
    }
    Activation a{e->join,
                 e->tuple.admission_purpose == "Initial" ? outbox_packet<Receipt>(e->tuple) : Receipt{}};
    gameplay_.emplace(e->tuple.admission_attempt_id, Gameplay{a});
    activations_.push_back(a);
    pending_.erase(e->tuple.admission_attempt_id);
    return true;
}
void DurableAdmissionCoordinator::persist(const Entry &e) {
    if (e->detached)
        return;
    if (!e->connection || !e->connection->current(&e->tuple)) {
        e->phase = Phase::recovery;
        return;
    }
    bool intent = e->phase == Phase::intent_pending;
    bool queued = runtime_.post(
        e->tuple.placement_id,
        [intent](PlacementStorage &s) {
            auto next = s.sidecar->checkpoint().current.value();
            if (next.phase != (intent ? WirePhase::ready_authorized : WirePhase::commit_intent) ||
                next.generation == INT64_MAX)
                throw std::runtime_error("admission checkpoint mismatch");
            ++next.generation;
            next.role = ZoneLifecycleAuthorityRole::main;
            next.phase = intent ? WirePhase::commit_intent : WirePhase::active;
            next.outbox.seal_state = ZoneLifecycleOutboxSealState::open;
            if (!intent) {
                next.handoff.reset();
                next.correlations = {};
            }
            s.sidecar->persist(encode_authority(next, s.identity));
        },
        [this, e, intent, life = std::weak_ptr(lifetime_)](const PlacementCompletion &c) {
            if (life.expired() || find(e->tuple) != e)
                return;
            if (!c.success || e->phase != (intent ? Phase::intent_writing : Phase::active_writing)) {
                e->phase = Phase::recovery;
                return;
            }
            if (intent)
                e->phase = Phase::active_pending;
            else if (e->detached)
                e->phase = Phase::await_rebind;
            else
                publish(e);
        });
    if (queued)
        e->phase = intent ? Phase::intent_writing : Phase::active_writing;
}
void DurableAdmissionCoordinator::pump() {
    if (!lifetime_ || detach_)
        return;
    before_host_drain();
    runtime_.pump();
    after_host_drain();
}
void DurableAdmissionCoordinator::before_host_drain() {
    if (!lifetime_)
        return;
    auto ticks = now_();
    for (const auto &[k, e] : pending_)
        if ((e->phase == Phase::opening || e->phase == Phase::ready) && ticks > e->started &&
            ticks - e->started > 80000000) {
            e->phase = Phase::recovery;
            auto r = outbox_packet<Result>(e->tuple);
            r.outcome = "RecoveryRequired";
            r.reason = "AdmissionTimeout";
            results_.push_back(r);
        }
}
void DurableAdmissionCoordinator::after_host_drain() {
    for (const auto &[k, e] : pending_)
        if (e->phase == Phase::intent_pending || e->phase == Phase::active_pending)
            persist(e);
}
void DurableAdmissionCoordinator::cancel(const Join &j, std::string_view) {
    auto e = find(outbox_tuple(j));
    if (!e)
        return;
    if (e->phase == Phase::waiting)
        pending_.erase(j.admission_attempt_id);
    else
        e->phase = Phase::recovery;
}
std::optional<AdmissionCoordinator::Result> DurableAdmissionCoordinator::dequeue_result() {
    return pop(results_);
}
std::optional<AdmissionCoordinator::Activation> DurableAdmissionCoordinator::dequeue_activation() {
    return pop(activations_);
}
void DurableAdmissionCoordinator::abandon(const Join &j) {
    auto it = gameplay_.find(j.admission_attempt_id);
    if (it != gameplay_.end() && outbox_tuple(it->second.activation.join) == outbox_tuple(j))
        it->second.abandoned = true;
}
bool DurableAdmissionCoordinator::complete(const Join &j, Receipt &r) {
    auto it = gameplay_.find(j.admission_attempt_id);
    if (it == gameplay_.end() || it->second.abandoned ||
        outbox_tuple(it->second.activation.join) != outbox_tuple(j))
        return false;
    r = it->second.activation.receipt;
    gameplay_.erase(it);
    return true;
}
std::size_t DurableAdmissionCoordinator::reserved_count() const { return pending_.size() + gameplay_.size(); }
bool DurableAdmissionCoordinator::ordinary_admission_open() const {
    return lifetime_ && runtime_.accepting() && (!barrier_ || barrier_());
}
std::optional<netpacket::packets::ZoneInitialAdmissionCleanupProof2Packet>
DurableAdmissionCoordinator::cleanup_proof() {
    // Cancel no longer calls BeginSeal in ZoneOutboxAdmissionCoordinator.cs:303-308.
    return {};
}
std::optional<netpacket::packets::ZoneInitialAdmissionCleanupAckReceipt2Packet>
DurableAdmissionCoordinator::acknowledge(const netpacket::packets::ZoneInitialAdmissionCleanupAck2Packet &a) {
    auto t = outbox_tuple(a);
    if (!lifetime_ || !valid_admission_tuple(t) || !common::is_guid_d(a.zone_id) ||
        !common::is_guid_d(a.receipt_id) || a.receipt_id == common::empty_guid)
        return {};
    auto r = outbox_packet<netpacket::packets::ZoneInitialAdmissionCleanupAckReceipt2Packet>(t);
    r.receipt_id = a.receipt_id;
    return r;
}
bool DurableAdmissionCoordinator::submit_visit(const Join &j) {
    auto t = outbox_tuple(j);
    if (!lifetime_ || j.admission_purpose != "Transfer" || !registry_.active(t))
        return false;
    ZoneProgressEvent event{ZoneProgressEventKind::zone_visited,
                            j.transfer_id,
                            j.user_id,
                            j.session_epoch,
                            j.placement_id,
                            1,
                            j.zone_id,
                            j.transfer_id,
                            {}};
    return runtime_.submit_event(std::move(event), now_());
}
} // namespace seamless::zone
