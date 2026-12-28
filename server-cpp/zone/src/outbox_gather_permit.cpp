#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/zone/outbox_gather_permit.hpp>
namespace seamless::zone {
using namespace gameshared;
namespace {
template <class T> auto permit_of(const T &p) {
    return ZoneLifecycleGatherPermit{outbox_tuple(p),
                                     p.permit_id,
                                     p.command_epoch,
                                     p.sequence,
                                     p.operation,
                                     p.command_input_hash,
                                     p.frozen_request_byte_count};
}
template <class T> T control(const ZoneLifecycleGatherPermit &p) {
    auto t = outbox_packet<T>(p.original_c2);
    t.permit_id = p.permit_id;
    t.command_epoch = p.command_epoch;
    t.sequence = p.sequence;
    t.operation = p.operation;
    t.command_input_hash = p.command_input_hash;
    t.frozen_request_byte_count = p.frozen_request_byte_count;
    return t;
}
template <class A, class B> bool same_proof(const A &a, const B &b) {
    return a.lease_holder_id == b.lease_holder_id && a.lease_request_id == b.lease_request_id &&
           a.lease_mode == b.lease_mode && a.lease_runtime_generation == b.lease_runtime_generation &&
           a.lease_fencing_token == b.lease_fencing_token &&
           a.lease_expires_unix_milliseconds == b.lease_expires_unix_milliseconds;
}
bool same_consumer(const GatherPermitRegistry::Claim &a, const GatherPermitRegistry::Claim &b) {
    return a.current_consumer_epoch == b.current_consumer_epoch &&
           a.current_consumer_claim_id == b.current_consumer_claim_id &&
           a.current_gateway_instance_id == b.current_gateway_instance_id &&
           a.current_routing_owner_fencing_token == b.current_routing_owner_fencing_token;
}
template <class A, class B> bool newer(const A &a, const B &b) {
    return permit_of(a) == permit_of(b) && a.lease_runtime_generation == b.lease_runtime_generation &&
           b.lease_fencing_token >= a.lease_fencing_token &&
           b.lease_expires_unix_milliseconds > a.lease_expires_unix_milliseconds;
}
} // namespace
PlacementGatherPermitRegistry::PlacementGatherPermitRegistry(PlacementOutboxRuntime &runtime,
                                                             OutboxLifecycleRegistry &registry,
                                                             std::size_t maximum,
                                                             std::function<std::int64_t()> clock)
    : runtime_(runtime), registry_(registry), maximum_(maximum), now_(std::move(clock)) {
    if (!maximum_ || !now_)
        throw std::invalid_argument("invalid gather configuration");
}
bool PlacementGatherPermitRegistry::live(const Entry &e, const OutboxConnection &peer) const {
    return lifetime_ && peer && peer->current() &&
           registry_.session(e.request.session_id) == e.permit.original_c2;
}
bool PlacementGatherPermitRegistry::authority(const Entry &e, Phase expected) const {
    auto v = runtime_.current(e.request.placement_id);
    if (!v)
        return false;
    auto &r = *v->authority.current;
    return r.role == ZoneLifecycleAuthorityRole::main &&
           r.recovery_action == ZoneLifecycleRecoveryAction::none && r.correlations.recovery_id.empty() &&
           !r.receipt && r.original_c2 == e.permit.original_c2 && r.latest_permit == e.permit &&
           r.permit_phase == expected &&
           (r.phase == ZoneLifecycleAuthorityPhase::active ||
            r.phase == ZoneLifecycleAuthorityPhase::drain_intent ||
            r.phase == ZoneLifecycleAuthorityPhase::draining);
}
bool PlacementGatherPermitRegistry::advance(const Handle &e, Phase next) {
    if (e->busy || e->faulted)
        return false;
    auto previous = e->durable;
    e->busy = runtime_.post(
        e->request.placement_id,
        [permit = e->permit, next, previous](auto &s) {
            auto r = s.sidecar->checkpoint().current.value();
            if (r.original_c2 != permit.original_c2 || r.generation == INT64_MAX ||
                (next != Phase::grant_intent && (r.latest_permit != permit || r.permit_phase != previous)))
                throw std::runtime_error("gather authority changed");
            ++r.generation;
            r.latest_permit = permit;
            r.permit_phase = next;
            r.outbox = s.journal->lifecycle_snapshot();
            s.sidecar->persist(encode_authority(r, s.identity));
        },
        [this, e, next, life = std::weak_ptr(lifetime_)](const auto &c) {
            if (life.expired())
                return;
            e->busy = false;
            if (!c.success || !authority(*e, next)) {
                e->faulted = true;
                return;
            }
            e->completed = next;
        });
    return e->busy;
}
bool PlacementGatherPermitRegistry::request(const Request &p, const OutboxConnection &peer, bool owner,
                                            std::optional<Grant> &grant, std::string &superseded) {
    grant.reset();
    superseded.clear();
    if (!lifetime_ || !valid_gateway_control_packet(p) || !peer || !peer->current())
        return false;
    auto permit = permit_of(p);
    if (registry_.session(p.session_id) != permit.original_c2)
        return false;
    if (auto it = active_.find(p.placement_id); it != active_.end()) {
        auto &e = *it->second;
        if (e.permit != permit || p.node_id != e.request.node_id ||
            p.transfer_generation != e.request.transfer_generation || e.claim || e.faulted ||
            (peer != e.owner && !owner))
            return false;
        e.owner = peer;
        if (e.durable == Phase::granted && !e.release_started && authority(e, Phase::granted)) {
            grant = control<Grant>(permit);
            return true;
        }
        return e.busy || e.completed.has_value() || e.durable == Phase::grant_intent ||
               (e.release_started && e.durable != Phase::released);
    }
    if (active_.size() >= maximum_ ||
        std::ranges::any_of(ordered_, [&](auto &e) { return e->request.permit_id == p.permit_id; }))
        return false;
    auto old = tombstones_.find(p.placement_id);
    if (old != tombstones_.end() &&
        (old->second->request.permit_id == p.permit_id ||
         std::tie(p.command_epoch, p.sequence) <=
             std::tie(old->second->request.command_epoch, old->second->request.sequence)))
        return false;
    auto e = std::make_shared<Entry>();
    e->request = p;
    e->permit = std::move(permit);
    e->owner = peer;
    e->ticket = runtime_.reserve_operation(e->permit);
    if (!e->ticket)
        return false;
    if (!advance(e, Phase::grant_intent)) {
        runtime_.cancel_operation(e->ticket);
        return false;
    }
    active_[p.placement_id] = e;
    ordered_.push_back(e);
    if (old != tombstones_.end()) {
        superseded = old->second->request.permit_id;
        tombstones_.erase(old);
    }
    return true;
}
bool PlacementGatherPermitRegistry::release(const Release &p, const OutboxConnection &peer,
                                            std::optional<Receipt> &r) {
    return release_impl(p, peer, false, false, r);
}
bool PlacementGatherPermitRegistry::release_from_current_transport_owner(const Release &p,
                                                                         const OutboxConnection &peer,
                                                                         std::optional<Receipt> &r) {
    return release_impl(p, peer, false, true, r);
}
bool PlacementGatherPermitRegistry::release_recovery(const Release &p, const OutboxConnection &peer,
                                                     std::optional<Receipt> &r) {
    return release_impl(p, peer, true, false, r);
}
bool PlacementGatherPermitRegistry::release_impl(const Release &p, const OutboxConnection &peer,
                                                 bool recovery, bool owner, std::optional<Receipt> &r) {
    r.reset();
    if (!lifetime_ || !valid_gateway_control_packet(p) || !peer || !peer->current())
        return false;
    auto permit = permit_of(p);
    if (registry_.session(p.session_id) != permit.original_c2)
        return false;
    if (auto it = tombstones_.find(p.placement_id); it != tombstones_.end()) {
        auto &e = *it->second;
        if (e.permit != permit || recovery != e.claim.has_value())
            return false;
        r = control<Receipt>(permit);
        return true;
    }
    auto it = active_.find(p.placement_id);
    if (it == active_.end())
        return false;
    auto e = it->second;
    if (e->permit != permit || e->faulted || recovery != e->claim.has_value() ||
        (recovery && (e->unbound || e->claim->lease_expires_unix_milliseconds <= now_())))
        return false;
    auto bound = e->release_started ? e->release_peer : e->owner;
    if (e->release_started && peer != bound && (recovery || !owner))
        return false;
    if (e->release_started) {
        e->release_peer = peer;
        return true;
    }
    if (e->durable != Phase::granted || !authority(*e, Phase::granted) || !advance(e, Phase::release_intent))
        return false;
    e->release_started = true;
    e->release_peer = peer;
    e->queued = false;
    return true;
}
void PlacementGatherPermitRegistry::drain_main_loop() {
    for (auto &e : ordered_) {
        if (e->faulted || e->busy || !live(*e, e->release_started ? e->release_peer : e->owner))
            continue;
        if (e->completed) {
            auto phase = *std::exchange(e->completed, {});
            if (!authority(*e, phase)) {
                e->faulted = true;
                continue;
            }
            e->durable = phase;
        }
        auto phase = e->durable;
        if (phase == Phase::none || !authority(*e, phase))
            continue;
        if (phase == Phase::grant_intent)
            advance(e, Phase::granted);
        else if (phase == Phase::granted && !e->release_started && !e->claim && !e->published && !e->queued) {
            queue_.push_back({e, control<Grant>(e->permit)});
            e->queued = true;
        } else if (phase == Phase::release_intent && !e->capacity_released) {
            e->busy = runtime_.release_operation(e->ticket, [e](const auto &c) {
                e->busy = false;
                e->faulted = !c.success;
                e->capacity_released = c.success;
            });
        } else if (phase == Phase::release_intent && e->capacity_released)
            advance(e, Phase::released);
        else if (phase == Phase::released && !e->queued) {
            queue_.push_back({e, control<Receipt>(e->permit)});
            e->queued = true;
        }
    }
    if (offers_)
        refresh_one();
}
std::size_t PlacementGatherPermitRegistry::active_count_for_placement(std::string_view p) const {
    return active_.contains(p) ? 1 : 0;
}
std::size_t PlacementGatherPermitRegistry::pending_recovery_offer_count_for_tests() const {
    return std::ranges::count_if(ordered_, [](auto &e) { return e->proof_pending; });
}
bool PlacementGatherPermitRegistry::retire_placement(const progress_wire::ZoneSourceRetire2Packet &p) {
    if (active_.contains(p.placement_id))
        return false;
    auto it = tombstones_.find(p.placement_id);
    if (it == tombstones_.end())
        return true;
    if (it->second->permit.original_c2 != outbox_tuple(p))
        return false;
    tombstones_.erase(it);
    return true;
}
std::optional<GatherPermitRegistry::Outbound>
PlacementGatherPermitRegistry::dequeue_outbound(std::function<void(bool)> &complete) {
    complete = {};
    while (!queue_.empty()) {
        auto out = std::move(queue_.front());
        queue_.pop_front();
        auto e = out.entry;
        if (!active_.contains(e->request.placement_id) || active_.at(e->request.placement_id) != e)
            continue;
        if (auto offer = std::get_if<Offer>(&out.packet)) {
            e->offer_queued = false;
            if (!e->offer || !same_proof(*offer, *e->offer) ||
                offer->lease_expires_unix_milliseconds <= now_())
                continue;
            return out.packet;
        }
        bool grant = std::holds_alternative<Grant>(out.packet);
        if (grant && (e->release_started || e->claim))
            continue;
        if (!authority(*e, grant ? Phase::granted : Phase::released)) {
            queue_.push_back(std::move(out));
            return {};
        }
        auto used = std::make_shared<bool>(false);
        complete = [this, out, used, life = std::weak_ptr(lifetime_)](bool ok) {
            if (!life.expired() && !std::exchange(*used, true))
                finish(out, ok);
        };
        return out.packet;
    }
    return {};
}
void PlacementGatherPermitRegistry::finish(const Output &o, bool ok) {
    auto e = o.entry;
    if (!active_.contains(e->request.placement_id) || active_.at(e->request.placement_id) != e)
        return;
    bool grant = std::holds_alternative<Grant>(o.packet);
    if (grant && (e->release_started || e->claim))
        return;
    if (!ok || !live(*e, grant ? e->owner : e->release_peer) ||
        !authority(*e, grant ? Phase::granted : Phase::released)) {
        queue_.push_back(o);
        return;
    }
    e->queued = false;
    if (grant) {
        e->published = true;
        return;
    }
    tombstones_[e->request.placement_id] = e;
    active_.erase(e->request.placement_id);
    std::erase(ordered_, e);
}
bool PlacementGatherPermitRegistry::current_outbound_control(const Outbound &o, const OutboxConnection &peer,
                                                             bool owner) const {
    if (std::holds_alternative<Offer>(o))
        return false;
    auto permit = std::visit([](auto &p) { return permit_of(p); }, o);
    bool grant = std::holds_alternative<Grant>(o);
    auto it = active_.find(permit.original_c2.placement_id);
    if (it == active_.end()) {
        auto t = tombstones_.find(permit.original_c2.placement_id);
        return !grant && t != tombstones_.end() && t->second->permit == permit && live(*t->second, peer) &&
               authority(*t->second, Phase::released);
    }
    auto e = it->second;
    if (!live(*e, peer) || e->permit != permit || e->faulted)
        return false;
    auto &bound = grant ? e->owner : e->release_peer;
    if (peer != bound && !owner)
        return false;
    if (grant && (e->release_started || e->claim))
        return false;
    auto required = grant ? Phase::granted : Phase::released;
    if (e->durable != required || !authority(*e, required))
        return false;
    bound = peer;
    return true;
}
bool PlacementGatherPermitRegistry::obsolete_outbound_control(const Outbound &o) const {
    auto permit = std::visit([](auto &p) { return permit_of(p); }, o);
    if (!lifetime_)
        return true;
    if (std::holds_alternative<Offer>(o))
        return true;
    if (std::holds_alternative<Receipt>(o)) {
        for (const auto &e : ordered_)
            if (e->request.permit_id == permit.permit_id)
                return false;
        auto it = tombstones_.find(permit.original_c2.placement_id);
        return it == tombstones_.end() || it->second->permit != permit;
    }
    auto it = active_.find(permit.original_c2.placement_id);
    return it == active_.end() || it->second->permit != permit || it->second->release_started ||
           it->second->claim.has_value();
}
void PlacementGatherPermitRegistry::retry(Entry &e) {
    e.next_offer = now_() + std::min(2000U, 100U << e.exponent);
    e.exponent = std::min(e.exponent + 1, 5U);
}
void PlacementGatherPermitRegistry::request_recovery_offers() {
    if (!lifetime_)
        return;
    offers_ = true;
    refresh_one();
}
void PlacementGatherPermitRegistry::refresh_one() {
    const auto n = ordered_.size();

    for (std::size_t offset = 0; offset < n; offset++) {
        auto index = (cursor_ + offset) % n;
        auto e = ordered_[index];
        auto time = now_();
        if (e->faulted || e->proof_pending || e->next_offer > time ||
            registry_.session(e->request.session_id) != e->permit.original_c2)
            continue;
        bool known_grant =
            e->durable == Phase::granted || (e->completed == Phase::granted && !e->owner->current());
        bool eligible =
            !e->release_started ? known_grant && authority(*e, Phase::granted) : e->claim && e->unbound;
        if (!eligible)
            continue;
        if (e->offer && !e->unbound && e->claim && same_proof(*e->offer, *e->claim) &&
            e->offer->lease_expires_unix_milliseconds > time) {
            e->next_offer = e->offer->lease_expires_unix_milliseconds;
            continue;
        }
        cursor_ = (index + 1) % n;
        if (e->offer && !e->offer_queued && e->offer->lease_expires_unix_milliseconds > time) {
            e->offer_queued = true;
            queue_.push_back({e, *e->offer});
            retry(*e);
            return;
        }
        auto proof = std::make_shared<std::optional<LeaseProof>>();
        e->proof_pending = runtime_.post(
            e->request.placement_id,
            [proof](auto &s) { *proof = s.refresh_transport_proof(); },
            [this, e, proof, life = std::weak_ptr(lifetime_)](const auto &c) {
                if (life.expired())
                    return;
                e->proof_pending = false;
                auto it = active_.find(e->request.placement_id);
                if (it == active_.end() || it->second != e)
                    return;
                retry(*e);
                if (!c.success || !*proof || e->faulted ||
                    registry_.session(e->request.session_id) != e->permit.original_c2)
                    return;
                auto &p = proof->value();
                auto &id = e->permit.original_c2;
                if (p.mode != LeaseMode::active || p.identity.zone != id.zone_id ||
                    p.identity.user != id.user_id || p.identity.epoch != id.session_epoch ||
                    p.identity.generation != id.zone_generation || p.identity.placement != id.placement_id ||
                    (e->release_started ? (!e->claim || !e->unbound) : !authority(*e, Phase::granted)))
                    return;
                auto offer = control<Offer>(e->permit);
                offer.lease_holder_id = p.holder;
                offer.lease_request_id = p.request;
                offer.lease_mode = "Active";
                offer.lease_runtime_generation = p.identity.generation;
                offer.lease_fencing_token = p.token;
                offer.lease_expires_unix_milliseconds = p.expiry_ms;
                if (!valid_gateway_control_packet(offer, now_()))
                    return;
                if (!e->offer || newer(*e->offer, offer)) {
                    e->offer = offer;
                    if (!e->offer_queued) {
                        e->offer_queued = true;
                        queue_.push_back({e, offer});
                    }
                }
                if (e->claim && same_proof(*e->offer, *e->claim))
                    e->next_offer = e->offer->lease_expires_unix_milliseconds;
            });
        if (!e->proof_pending)
            retry(*e);
        return;
    }
}
bool PlacementGatherPermitRegistry::claim_recovery(const Claim &claim, const OutboxConnection &peer,
                                                   std::optional<Receipt> &r) {
    r.reset();
    if (!lifetime_ || !peer || !peer->current())
        return false;
    auto permit = permit_of(claim);
    if (auto old = tombstones_.find(claim.placement_id); old != tombstones_.end()) {
        auto e = old->second;
        if (!e->claim || e->permit != permit || !same_consumer(*e->claim, claim) ||
            !same_proof(*e->claim, claim))
            return false;
        r = control<Receipt>(e->permit);
        return true;
    }
    auto it = active_.find(claim.placement_id);
    if (it == active_.end() || !valid_gateway_control_packet(claim, now_()))
        return false;
    auto e = it->second;
    if (e->permit != permit || !e->offer || !same_proof(*e->offer, claim) || !live(*e, peer) || e->faulted)
        return false;
    if (e->release_started) {
        if (!e->claim || !authority(*e, e->completed.value_or(e->durable)))
            return false;
    } else if (!authority(*e, Phase::granted))
        return false;
    if (e->claim &&
        !(same_consumer(*e->claim, claim) && (same_proof(*e->claim, claim) || newer(*e->claim, claim))) &&
        (!e->unbound || e->release_started))
        return false;
    if (e->release_started)
        e->release_peer = peer;
    else if (e->durable != Phase::granted) {
        if (e->completed != Phase::granted || e->owner->current())
            return false;
        e->durable = Phase::granted;
        e->completed.reset();
    }
    e->claim = claim;
    e->unbound = false;
    e->exponent = 0;
    e->next_offer = claim.lease_expires_unix_milliseconds;
    return true;
}
bool PlacementGatherPermitRegistry::unbind_recovery_claim(const Claim &p) {
    auto it = active_.find(p.placement_id);
    if (it == active_.end())
        return false;
    auto e = it->second;
    if (!e->claim || e->permit != permit_of(p) || !same_consumer(*e->claim, p) || !same_proof(*e->claim, p))
        return false;
    e->unbound = true;
    e->next_offer = now_();
    e->exponent = 0;
    return true;
}
void PlacementGatherPermitRegistry::dispose() {
    lifetime_.reset();
    offers_ = false;
    queue_.clear();
    active_.clear();
    ordered_.clear();
    tombstones_.clear();
}
} // namespace seamless::zone
