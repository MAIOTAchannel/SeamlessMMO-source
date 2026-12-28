#include <algorithm>
#include <seamless/zone/outbox_retirement_diagnostics.hpp>
#include <utility>
#include <seamless/common/crypto.hpp>
#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/zone/outbox_source_retirement.hpp>

namespace seamless::zone {
using namespace gameshared;
using Event = SourceRetirementEvent;
using Diag = SourceRetirementDiagnostics;
namespace {
template <class To, class From> To copy_request(const From &p) {
    auto o = outbox_packet<To>(outbox_tuple(p));
    o.retirement_id = p.retirement_id;
    o.retirement_reason = p.retirement_reason;
    o.final_event_sequence = p.final_event_sequence;
    return o;
}
template <class A, class B> bool same_request(const A &a, const B &b) {
    return outbox_tuple(a) == outbox_tuple(b) && a.retirement_id == b.retirement_id &&
           a.retirement_reason == b.retirement_reason && a.final_event_sequence == b.final_event_sequence;
}
template <class A, class B> bool same_applied(const A &a, const B &b) {
    return same_request(a, b) && a.applied_id == b.applied_id &&
           a.source_retire_receipt_id == b.source_retire_receipt_id;
}
bool bind_peer(OutboxConnection &old, const OutboxConnection &peer) {
    if (!peer || !peer->current() || (old != peer && old && old->current()))
        return false;
    old = peer;
    return true;
}
bool exact(const OutboxConnection &old, const OutboxConnection &peer) {
    return peer && peer == old && peer->current();
}
} // namespace
PlacementSourceRetirementCoordinator::PlacementSourceRetirementCoordinator(PlacementOutboxRuntime &r,
                                                                           OutboxLifecycleRegistry &l,
                                                                           GatherPermitRegistry &g,
                                                                           OutboxEventSender *s,
                                                                           std::size_t maximum)
    : runtime_(r), registry_(l), permits_(g), sender_(s), maximum_(maximum) {
    if (!maximum)
        throw std::invalid_argument("source retirement capacity must be positive");
}
PlacementSourceRetirementCoordinator::~PlacementSourceRetirementCoordinator() { dispose(); }
PlacementSourceRetirementCoordinator::Handle
PlacementSourceRetirementCoordinator::lookup(std::string_view id) const {
    auto i = entries_.find(id);
    return i == entries_.end() ? nullptr : i->second;
}
bool PlacementSourceRetirementCoordinator::request(const Request &p, const OutboxConnection &peer,
                                                   std::optional<Receipt> &receipt, bool &replay) {
    receipt.reset();
    replay = false;
    if (!valid_gateway_control_packet(p))
        return Diag::reject(Event::PacketInvalid);
    if (!peer || !peer->current())
        return Diag::reject(Event::TrustedNotAuthenticated);
    if (!lifetime_)
        return Diag::reject(Event::CoordinatorDisposed);
    if (auto e = lookup(p.placement_id)) {
        if (!same_request(e->request, p) || !bind_peer(e->trusted, peer))
            return Diag::reject(Event::ExistingRequestRejected);
        Diag::record(Event::RequestAcceptedExisting);
        runtime_.rebind_maintenance(e->tuple, p.retirement_id, peer);
        if (e->receipt_ready)
            receipt = e->receipt;
        return true;
    }
    auto old = confirmed_.find(p.placement_id);
    if (old != confirmed_.end() && same_request(old->second->request, p) &&
        bind_peer(old->second->trusted, peer)) {
        receipt = old->second->receipt;
        Diag::record(Event::RequestAcceptedConfirmed);
        replay = true;
        return true;
    }
    auto tuple = outbox_tuple(p);
    auto session = registry_.session(p.session_id);
    if (!session)
        return Diag::reject(Event::ActiveLifecycleAbsent);
    if (*session != tuple)
        return Diag::reject(Event::ActiveLifecycleTupleMismatch);
    if (entries_.size() >= maximum_)
        return Diag::reject(Event::CapacityBlocked);
    if (permits_.active_count_for_placement(p.placement_id))
        return Diag::reject(Event::GatherBlocked);
    auto stable_id = common::make_guid();
    if (!stable_id)
        return false;
    auto e = std::make_shared<Entry>();
    e->request = p;
    e->trusted = peer;
    e->tuple = tuple;
    e->receipt = copy_request<Receipt>(p);
    e->receipt.receipt_id = *stable_id;
    e->stable = {p.retirement_id,
                 p.retirement_reason == "Close" ? ZoneLifecycleReceiptReason::close
                                                : ZoneLifecycleReceiptReason::switch_,
                 p.final_event_sequence, *stable_id};
    if (runtime_.legacy_placement(tuple.placement_id)) {
        e->legacy = true;
        e->stage = Stage::legacy;
        if (!runtime_.detach_legacy_retirement(tuple, p.final_event_sequence,
                                               [e, alive = std::weak_ptr(lifetime_)](bool ok) {
                                                   if (alive.expired() || !ok)
                                                       return;
                                                   e->physical = true;
                                                   Diag::record(Event::PhysicalCompleted);
                                               }))
            return false;
    } else {
        if (!runtime_.current_retirement(tuple, e->stable, Phase::lifecycle_intent)) return false;
        e->recovery = !runtime_.current(tuple.placement_id)->authority.current->correlations.recovery_id.empty();
    }
    entries_.emplace(p.placement_id, e);
    if (old != confirmed_.end()) {
        confirmed_.erase(old);
        std::erase(confirmed_order_, p.placement_id);
    }
    drive(e);
    Diag::record(Event::RequestAcceptedNew);
    return true;
}
void PlacementSourceRetirementCoordinator::drive(const Handle &e) {
    if (!e->trusted->current())
        return;
    auto transition = [&](Phase from, Phase to, Stage pending) {
        auto complete = [e, alive = std::weak_ptr(lifetime_)](const PlacementCompletion &c) {
            if (alive.expired())
                return;
            e->completion = c.success;
            if (!c.success)
                Diag::record(Event::PersistRejected);
        };
        bool queued = e->metadata
                          ? runtime_.persist_retired(e->metadata, e->tuple, e->stable, from, to, complete)
                          : runtime_.advance_retirement(e->tuple, e->stable, from, to, complete);
        if (queued) {
            e->stage = pending;
            e->completion.reset();
        }
    };
    auto resolve = [&](Phase target, Stage durable) {
        if (!e->completion)
            return;
        bool current = false;
        if (e->metadata) {
            auto r = runtime_.retired_authority(e->metadata);
            current = r && r->phase == target && r->receipt == e->stable && r->original_c2 == e->tuple;
        } else
            current = runtime_.current_retirement(e->tuple, e->stable, target);
        e->stage = (*e->completion && current) ? durable : Stage::recovery;
        e->completion.reset();
    };
    if (e->stage == Stage::record_pending)
        resolve(Phase::lifecycle_recorded, Stage::recorded);
    if (e->stage == Stage::record_deferred)
        transition(Phase::lifecycle_intent, Phase::lifecycle_recorded, Stage::record_pending);
    if (e->stage == Stage::recorded)
        e->stage = Stage::accept_deferred;
    if (e->stage == Stage::accept_pending)
        resolve(Phase::retirement_accepted, Stage::accepted);
    if (e->stage == Stage::accept_deferred)
        transition(Phase::lifecycle_recorded, Phase::retirement_accepted, Stage::accept_pending);
    if (e->stage == Stage::accepted) {
        auto *runtime = &runtime_;
        if (runtime_.detach_retirement(e->tuple, e->stable,
                                       [runtime, e, alive = std::weak_ptr(lifetime_)](auto m) {
                                           if (alive.expired()) {
                                               runtime->release_retired(m);
                                               return;
                                           }
                                           e->metadata = std::move(m);
                                           e->stage = e->metadata ? Stage::physical : Stage::recovery;
                                           if (e->metadata)
                                               Diag::record(Event::PhysicalCompleted);
                                       }))
            e->stage = Stage::physical_pending;
    }
    if ((e->stage == Stage::physical || (e->legacy && e->physical)) && !e->cleanup) {
        try {
            if (!e->permits_retired)
                e->permits_retired = retire_permits_for_tests ? retire_permits_for_tests(e->request)
                                                              : permits_.retire_placement(e->request);
            if (!e->permits_retired) {
                Diag::record(Event::CleanupBlocked);
                return;
            }
            if (!e->trusted->current()) {
                Diag::record(Event::CurrentAuthorityLost);
                return;
            }
            if (!e->sender_retired)
                e->sender_retired = retire_sender_for_tests ? retire_sender_for_tests(e->request)
                                                            : !sender_ || sender_->retire(e->tuple);
            if (!e->sender_retired) {
                Diag::record(Event::CleanupBlocked);
                return;
            }
            if (!e->trusted->current()) {
                Diag::record(Event::CurrentAuthorityLost);
                return;
            }
            if (!registry_.retire(e->tuple)) {
                e->sender_retired = false;
                Diag::record(Event::CleanupBlocked);
                return;
            }
        } catch (...) {
            Diag::record(Event::CleanupBlocked);
            return;
        }
        e->cleanup = true;
        e->queued = true;
        leave_.push_back(e);
    }
    if (e->stage == Stage::receipt_pending)
        resolve(Phase::receipt_ready, Stage::receipt_durable);
    if (e->stage == Stage::receipt_deferred)
        transition(Phase::retirement_accepted, Phase::receipt_ready, Stage::receipt_pending);
    if (e->stage == Stage::receipt_durable && e->local_left && !e->receipt_ready && !e->queued && !e->claim) {
        e->queued = true;
        leave_.push_back(e);
    }
    if (e->stage == Stage::confirm_pending)
        resolve(Phase::confirmed, Stage::confirmed);
    if (e->stage == Stage::confirm_deferred)
        transition(Phase::receipt_ready, Phase::confirmed, Stage::confirm_pending);
}
void PlacementSourceRetirementCoordinator::drain_main_loop() {
    for (auto &[id, e] : entries_)
        drive(e);
}
SourceRetirementCoordinator::Claim PlacementSourceRetirementCoordinator::claim_local_retirement() {
    for (auto remaining = leave_.size(); remaining > 0; --remaining) {
        auto e = leave_.front();
        leave_.pop_front();
        if (lookup(e->tuple.placement_id) != e || !e->cleanup || e->claim || e->receipt_ready)
            continue;
        if (!e->trusted->current()) {
            leave_.push_back(e);
            continue;
        }
        e->queued = false;
        e->claim = std::make_shared<LocalLeave>(LocalLeave{e->request, !e->local_left});
        Diag::record(Event::LeaveClaimIssued);
        return e->claim;
    }
    return {};
}
bool PlacementSourceRetirementCoordinator::complete_local_retirement(const Claim &c,
                                                                     std::optional<Receipt> &r) {
    r.reset();
    if (!c)
        return false;
    auto e = lookup(c->request.placement_id);
    if (!e || e->claim != c || !e->cleanup || e->receipt_ready || e->local_left == c->requires_local_leave)
        return false;
    if (e->legacy) {
        e->local_left = true;
        e->receipt_ready = true;
        r = e->receipt;
        Diag::record(Event::ReceiptReady);
        return true;
    }
    if (c->requires_local_leave) {
        e->local_left = true;
        e->claim.reset();
        e->stage = Stage::receipt_deferred;
        return false;
    }
    if (e->stage != Stage::receipt_durable)
        return false;
    e->receipt_ready = true;
    r = e->receipt;
    Diag::record(Event::ReceiptReady);
    return true;
}
bool PlacementSourceRetirementCoordinator::abort_local_retirement(const Claim &c) {
    if (!c)
        return false;
    auto e = lookup(c->request.placement_id);
    if (!e || e->claim != c || e->receipt_ready || !e->cleanup)
        return false;
    e->claim.reset();
    e->queued = true;
    leave_.push_back(e);
    return true;
}
bool PlacementSourceRetirementCoordinator::confirm_durable(const Handle &e, const Confirm &p,
                                                           const OutboxConnection &peer) {
    if (!e || !e->receipt_ready || !same_request(e->receipt, p) || e->receipt.receipt_id != p.receipt_id ||
        !exact(e->trusted, peer))
        return false;
    if (e->legacy)
        return true;
    if (e->stage == Stage::receipt_durable) {
        e->stage = Stage::confirm_deferred;
        drive(e);
        return false;
    }
    return e->stage == Stage::confirmed;
}
void PlacementSourceRetirementCoordinator::release_metadata(const Handle &e) {
    runtime_.release_retired(std::exchange(e->metadata, {}));
}
bool PlacementSourceRetirementCoordinator::confirm(const Confirm &p, const OutboxConnection &peer) {
    if (p.retirement_reason == "Close") {
        std::optional<Applied> ignored;
        return apply_normal_retirement(p, peer, ignored);
    }
    if (!valid_gateway_control_packet(p) || !peer || !peer->current())
        return false;
    if (auto e = lookup(p.placement_id)) {
        if (!confirm_durable(e, p, peer) || e->recovery)
            return false;
        if (confirmed_.size() >= maximum_) {
            confirmed_.erase(confirmed_order_.front());
            confirmed_order_.pop_front();
        }
        confirmed_[p.placement_id] = e;
        confirmed_order_.push_back(p.placement_id);
        entries_.erase(p.placement_id);
        release_metadata(e);
        return true;
    }
    return confirmed_receipt(p) && bind_peer(confirmed_.at(p.placement_id)->trusted, peer);
}
bool PlacementSourceRetirementCoordinator::apply_normal_retirement(const Confirm &p,
                                                                   const OutboxConnection &peer,
                                                                   std::optional<Applied> &out) {
    out.reset();
    auto e = lookup(p.placement_id);
    if (!valid_gateway_control_packet(p) || p.retirement_reason != "Close" || !confirm_durable(e, p, peer) || e->recovery)
        return false;
    if (!e->applied) {
        auto id = common::make_guid();
        if (!id)
            return false;
        auto a = copy_request<Applied>(p);
        a.source_retire_receipt_id = p.receipt_id;
        a.applied_id = *id;
        e->applied = a;
        e->applied_peer = peer;
        release_metadata(e);
    } else if (e->applied_peer != peer)
        return false;
    out = e->applied;
    return true;
}
bool PlacementSourceRetirementCoordinator::poll_normal_retirement(
    const Receipt &receipt, const OutboxConnection &peer, std::optional<Applied> &out) {
    out.reset();
    const auto e = lookup(receipt.placement_id);
    if (!e || e->recovery || receipt.retirement_reason != "Close" ||
        !same_request(e->receipt, receipt) || e->receipt.receipt_id != receipt.receipt_id ||
        !exact(e->trusted, peer))
        return false;
    if (e->stage == Stage::confirm_deferred || e->stage == Stage::confirm_pending)
        return true;
    if (e->stage != Stage::confirmed && !e->applied)
        return false;
    if (e->applied && !bind_peer(e->applied_peer, peer))
        return false;
    auto confirm = copy_request<Confirm>(receipt);
    confirm.receipt_id = receipt.receipt_id;
    apply_normal_retirement(confirm, peer, out);
    return true;
}
bool PlacementSourceRetirementCoordinator::current_normal_applied_confirm(
    const Confirm &p, const OutboxConnection &peer) const {
    auto e = lookup(p.placement_id);
    return valid_gateway_control_packet(p) && p.retirement_reason == "Close" && e && e->applied &&
           exact(e->applied_peer, peer) && same_request(e->receipt, p) &&
           e->receipt.receipt_id == p.receipt_id;
}
bool PlacementSourceRetirementCoordinator::authorize_normal_applied(const Applied &p,
                                                                    const OutboxConnection &peer) const {
    auto e = lookup(p.placement_id);
    return valid_gateway_control_packet(p) && e && e->applied && exact(e->applied_peer, peer) &&
           same_applied(*e->applied, p);
}
bool PlacementSourceRetirementCoordinator::rebind_normal_applied(std::string_view id,
                                                                 const OutboxConnection &peer,
                                                                 bool &changed) {
    changed = false;
    auto e = lookup(id);
    if (!e || !e->applied)
        return false;
    bool different = e->applied_peer != peer;
    if (!bind_peer(e->applied_peer, peer))
        return false;
    changed = different;
    return true;
}
bool PlacementSourceRetirementCoordinator::complete_normal_applied_receipt(const AppliedReceipt &p,
                                                                           const OutboxConnection &peer) {
    auto e = lookup(p.placement_id);
    if (!valid_gateway_control_packet(p) || !e || !e->applied || !exact(e->applied_peer, peer) ||
        !same_applied(*e->applied, p))
        return false;
    entries_.erase(p.placement_id);
    release_metadata(e);
    return true;
}
bool PlacementSourceRetirementCoordinator::confirmed_receipt(const Confirm &p) const {
    auto i = confirmed_.find(p.placement_id);
    return i != confirmed_.end() && same_request(i->second->receipt, p) &&
           i->second->receipt.receipt_id == p.receipt_id;
}
bool PlacementSourceRetirementCoordinator::known_exact_request(const Request &p) const {
    if (!valid_gateway_control_packet(p))
        return false;
    auto e = lookup(p.placement_id);
    auto i = confirmed_.find(p.placement_id);
    return (e && same_request(e->request, p)) ||
           (i != confirmed_.end() && same_request(i->second->request, p));
}
bool PlacementSourceRetirementCoordinator::pending_local_retirement_for_session(std::string_view id) const {
    return !id.empty() && std::ranges::any_of(entries_, [&](auto &p) {
        return !p.second->receipt_ready && p.second->tuple.session_id == id;
    });
}
bool PlacementSourceRetirementCoordinator::copy_diagnostic_stages(std::span<int> counts) const {
    if (!lifetime_ || counts.size() != static_cast<std::size_t>(Stage::recovery) + 1)
        return false;
    std::ranges::fill(counts, 0);
    for (auto &[id, e] : entries_)
        ++counts[static_cast<std::size_t>(e->stage)];
    return true;
}
void PlacementSourceRetirementCoordinator::dispose() {
    if (!lifetime_)
        return;
    lifetime_.reset();
    for (auto &[id, e] : entries_)
        release_metadata(e);
    entries_.clear();
    confirmed_.clear();
    confirmed_order_.clear();
    leave_.clear();
}
} // namespace seamless::zone
