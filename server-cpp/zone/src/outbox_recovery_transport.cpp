#include <algorithm>
#include <limits>
#include <seamless/common/auth_token.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/lifecycle_recovery.hpp>
#include <seamless/zone/outbox_recovery_transport.hpp>
namespace seamless::zone {
using namespace gameshared;
namespace {
constexpr auto maximum_record = ZoneLifecycleAuthorityCodec::maximum_encoded_authority_record_bytes;
std::string hex_digest(std::string_view data) {
    std::string out;
    constexpr char digits[] = "0123456789abcdef";
    for (unsigned char byte : journal_sha256(data)) {
        out += digits[byte >> 4];
        out += digits[byte & 15];
    }
    return out;
}
bool same_recovery_lease(const LeaseProof &a, const LeaseProof &b) {
    return a.mode == LeaseMode::recovery && b.mode == a.mode && a.token == b.token &&
           a.request == b.request && a.holder == b.holder && a.identity.zone == b.identity.zone &&
           a.identity.generation == b.identity.generation && a.identity.epoch == b.identity.epoch &&
           a.identity.placement == b.identity.placement && a.identity.user == b.identity.user;
}
template <class P>
bool fill_evidence(P &p, const PlacementOutboxRuntime::RecoveryPlacement &h, const LeaseProof &l,
                   std::int64_t revision, const AuthorityCheckpoint &cp) {
    if (!cp.current)
        return false;
    const auto &r = *cp.current;
    auto key = lifecycle_original_authority_key(r.original_c2);
    auto hash = lifecycle_original_authority_hash(r.original_c2);
    if (!key || !hash)
        return false;
    p.protocol_version = 2;
    p.bootstrap_attempt_id = h.attempt;
    p.proof_revision = revision;
    p.original_authority_key = *key;
    p.original_authority_sha256 = *hash;
    p.zone_id = r.original_c2.zone_id;
    p.zone_name = r.original_c2.zone_name;
    p.zone_generation = r.original_c2.zone_generation;
    p.recovery_lease_holder_id = l.holder;
    p.recovery_lease_request_id = l.request;
    p.recovery_lease_zone_id = l.identity.zone;
    p.recovery_lease_runtime_generation = l.identity.generation;
    p.recovery_lease_user_id = l.identity.user;
    p.recovery_lease_session_epoch = l.identity.epoch;
    p.recovery_lease_placement_id = l.identity.placement;
    p.recovery_lease_mode = "Recovery";
    p.recovery_lease_fencing_token = l.token;
    p.recovery_lease_expires_unix_milliseconds = l.expiry_ms;
    p.current_authority_generation = r.generation;
    p.current_authority_base64 = common::base64_encode(r.bytes);
    p.current_authority_sha256 = hex_digest(r.bytes);
    p.has_previous_authority = cp.previous.has_value();
    if (cp.previous) {
        p.previous_authority_generation = cp.previous->generation;
        p.previous_authority_base64 = common::base64_encode(cp.previous->bytes);
        p.previous_authority_sha256 = hex_digest(cp.previous->bytes);
    }
    // ZoneLifecycleRecoveryTransportCoordinator.cs:1028: the wire window is checkpointed.
    const auto &j = r.outbox;
    p.outbox_zone_id = j.identity.zone_id;
    p.outbox_runtime_generation = j.identity.zone_generation;
    p.outbox_user_id = j.identity.user_id;
    p.outbox_session_epoch = j.identity.session_epoch;
    p.outbox_placement_id = j.identity.placement_id;
    p.outbox_seal_state = static_cast<std::int32_t>(j.seal_state);
    p.outbox_last_issued_sequence = j.last_issued_sequence;
    p.outbox_last_acknowledged_sequence = j.last_acknowledged_sequence;
    p.outbox_final_sequence = j.final_sequence;
    return true;
}
void copy_claim(auto &to, const auto &from) {
    to.claim_user_id = from.claim_user_id;
    to.claim_recovery_id = from.claim_recovery_id;
    to.claim_original_authority_key = from.claim_original_authority_key;
    to.claim_original_authority_sha256 = from.claim_original_authority_sha256;
    to.claim_gateway_instance_id = from.claim_gateway_instance_id;
    to.claim_routing_owner_fencing_token = from.claim_routing_owner_fencing_token;
    to.claim_recovery_epoch = from.claim_recovery_epoch;
    to.claim_version = from.claim_version;
    to.claim_sidecar_generation = from.claim_sidecar_generation;
    to.claim_sidecar_sha256 = from.claim_sidecar_sha256;
    to.claim_main_phase = from.claim_main_phase;
    to.claim_permit_phase = from.claim_permit_phase;
    to.claim_recovery_role = from.claim_recovery_role;
    to.claim_operation_intent = from.claim_operation_intent;
    to.claim_recovery_action = from.claim_recovery_action;
    to.claim_correlation_id = from.claim_correlation_id;
    to.claim_authority = from.claim_authority;
}
void copy_binding(auto &to, const auto &from) {
    to.gateway_instance_id = from.gateway_instance_id;
    to.routing_owner_fencing_token = from.routing_owner_fencing_token;
    to.zone_registration_reference = from.zone_registration_reference;
    to.zone_connection_attempt = from.zone_connection_attempt;
    to.gateway_host_generation = from.gateway_host_generation;
    to.owner_binding_revision = from.owner_binding_revision;
}
auto claim_fields(const auto &p) {
    return std::tie(p.claim_user_id, p.claim_recovery_id, p.claim_original_authority_key,
                    p.claim_original_authority_sha256, p.claim_gateway_instance_id,
                    p.claim_routing_owner_fencing_token, p.claim_recovery_epoch, p.claim_version,
                    p.claim_sidecar_generation, p.claim_sidecar_sha256, p.claim_main_phase,
                    p.claim_permit_phase, p.claim_recovery_role, p.claim_operation_intent,
                    p.claim_recovery_action, p.claim_correlation_id, p.claim_authority);
}
auto binding_fields(const auto &p) {
    return std::tie(p.gateway_instance_id, p.routing_owner_fencing_token, p.zone_registration_reference,
                    p.zone_connection_attempt, p.gateway_host_generation);
}
auto lease_and_checkpoint(const auto &p) {
    return std::tie(p.protocol_version, p.bootstrap_attempt_id, p.proof_revision, p.recovery_lease_holder_id,
                    p.recovery_lease_request_id, p.recovery_lease_zone_id,
                    p.recovery_lease_runtime_generation, p.recovery_lease_user_id,
                    p.recovery_lease_session_epoch, p.recovery_lease_placement_id, p.recovery_lease_mode,
                    p.recovery_lease_fencing_token, p.recovery_lease_expires_unix_milliseconds,
                    p.current_authority_generation, p.current_authority_sha256);
}
bool matches_record(const auto &claim, const AuthorityRecord &r) {
    return claim.claim_user_id == r.original_c2.user_id &&
           claim.claim_recovery_id == r.correlations.recovery_id &&
           claim.claim_original_authority_key == lifecycle_original_authority_key(r.original_c2) &&
           claim.claim_original_authority_sha256 == lifecycle_original_authority_hash(r.original_c2) &&
           claim.claim_sidecar_generation == r.generation &&
           claim.claim_sidecar_sha256 == hex_digest(r.bytes) &&
           claim.claim_main_phase == lifecycle_wire_name(r.phase) &&
           claim.claim_permit_phase == lifecycle_wire_name(r.permit_phase) &&
           claim.claim_recovery_role == lifecycle_wire_name(r.role) &&
           claim.claim_operation_intent == lifecycle_wire_name(r.operation_intent) &&
           claim.claim_recovery_action == lifecycle_wire_name(r.recovery_action) &&
           claim.claim_correlation_id == lifecycle_correlation_id(r);
}
const char *issue_name(DiscoveryIssue i) {
    switch (i) {
    case DiscoveryIssue::malformed_name:
        return "MalformedName";
    case DiscoveryIssue::not_a_file:
        return "NotAFile";
    case DiscoveryIssue::reparse_point:
        return "ReparsePoint";
    case DiscoveryIssue::invalid_file_size:
        return "InvalidFileSize";
    case DiscoveryIssue::invalid_authority:
        return "InvalidAuthority";
    case DiscoveryIssue::foreign_zone:
        return "ForeignZone";
    case DiscoveryIssue::missing_or_unsafe_outbox:
        return "MissingOrUnsafeOutbox";
    case DiscoveryIssue::duplicate_conflict:
        return "DuplicateConflict";
    case DiscoveryIssue::lineage_mismatch:
        return "LineageMismatch";
    }
    return "";
}
} // namespace
PlacementRecoveryTransportCoordinator::PlacementRecoveryTransportCoordinator(
    PlacementOutboxRuntime &r, Options options, PlacementOutboxRuntime::Acquire acquire,
    std::function<Time()> clock, std::function<std::string()> recovery_id)
    : runtime_(r), options_(std::move(options)), acquire_(std::move(acquire)), clock_(std::move(clock)),
      recovery_id_(recovery_id ? std::move(recovery_id) : [] { return common::make_guid().value(); }) {
    if (!options_.root.is_absolute() || !options_.maximum || options_.read_budget < 29130 ||
        options_.retry.count() <= 0 || options_.resend.count() <= 0 ||
        options_.refresh_lead <= std::chrono::seconds(11) || !clock_ || !acquire_)
        throw std::invalid_argument("invalid lifecycle recovery options");
}
PlacementRecoveryTransportCoordinator::~PlacementRecoveryTransportCoordinator() { dispose(); }
void PlacementRecoveryTransportCoordinator::update_registration(const std::string &zone,
                                                                const std::string &name,
                                                                std::int64_t generation) {
    if (!lifetime_)
        return;
    std::string guid = zone;
    if (guid.size() == 32)
        for (std::size_t i : {8U, 13U, 18U, 23U})
            guid.insert(i, 1, '-');
    if (!common::is_guid_d(guid) || guid == common::empty_guid || name.empty() ||
        name.find_first_not_of(" \n\r\t") == std::string::npos || generation <= 0) {
        zone_.clear();
        name_.clear();
        generation_ = 0;
        return;
    }
    zone_ = zone;
    name_ = name;
    generation_ = generation;
}
void PlacementRecoveryTransportCoordinator::bind(Peer p) {
    if (!lifetime_)
        return;
    if (std::ranges::find(eligible_, p) == eligible_.end())
        eligible_.push_back(p);
    if (!peer_) {
        peer_ = p;
        capability_ = std::make_shared<Capability>();
    }
}
void PlacementRecoveryTransportCoordinator::unbind(Peer p) {
    if (!lifetime_)
        return;
    std::erase(eligible_, p);
    if (peer_ != p)
        return;
    capability_->revoke();
    peer_.reset();
    outbound_.clear();
    for (auto &e : entries_) {
        e->hello.reset();
        e->offer.reset();
        e->known.reset();
        e->event_offer.reset();
        e->next_send = {};
    }
    if (!eligible_.empty()) {
        peer_ = eligible_.front();
        capability_ = std::make_shared<Capability>();
    }
}
std::optional<std::pair<PlacementRecoveryTransportCoordinator::Peer, RecoveryOutbound>>
PlacementRecoveryTransportCoordinator::dequeue_outbound() {
    while (!outbound_.empty()) {
        auto result = std::move(outbound_.front());
        outbound_.pop_front();
        if (peer_ == result.first)
            return result;
    }
    return {};
}
std::string PlacementRecoveryTransportCoordinator::retained_diagnostic_summary() const {
    if (diagnostics_.empty())
        return "none";
    std::string s;
    for (auto &[kind, name] : diagnostics_) {
        if (!s.empty())
            s += ';';
        s += issue_name(kind);
        s += ':';
        s += name;
    }
    return s;
}
bool PlacementRecoveryTransportCoordinator::quiescent() const {
    return std::ranges::none_of(entries_, [](const auto &e) { return e->busy || e->preparing; });
}
void PlacementRecoveryTransportCoordinator::discover(Time now) {
    auto r = discover_outboxes(options_.root, options_.root, zone_, name_, generation_, options_.maximum,
                               options_.read_budget);
    discovered_ = true;
    found_zone_ = zone_;
    found_name_ = name_;
    next_discovery_ = now + options_.retry;
    discovery_ = r.status;
    diagnostics_ = std::move(r.diagnostics);
    std::erase_if(diagnostics_, [](const auto &d) { return d.first == DiscoveryIssue::foreign_zone; });
    if (discovery_ != DiscoveryStatus::complete)
        return;
    for (auto &c : r.candidates) {
        if (std::ranges::any_of(entries_, [&](const auto &e) {
                return e->candidate.checkpoint.current->original_c2.placement_id ==
                       c.checkpoint.current->original_c2.placement_id;
            }))
            continue;
        auto e = std::make_shared<Entry>();
        e->candidate = std::move(c);
        entries_.push_back(std::move(e));
    }
}
void PlacementRecoveryTransportCoordinator::update_barrier() {
    if (discovery_ == DiscoveryStatus::lineage_unavailable) {
        barrier_ = RecoveryBarrier::lineage_unavailable;
        return;
    }
    if (discovery_ == DiscoveryStatus::ambiguous) {
        barrier_ = RecoveryBarrier::retained;
        return;
    }
    if (discovery_ != DiscoveryStatus::complete) {
        barrier_ = RecoveryBarrier::unavailable;
        return;
    }
    if (!diagnostics_.empty()) {
        barrier_ = RecoveryBarrier::retained;
        return;
    }
    barrier_ = std::ranges::any_of(entries_, [](const auto &e) { return !e->handle; })
                   ? RecoveryBarrier::preparing
                   : RecoveryBarrier::open;
}
void PlacementRecoveryTransportCoordinator::drive(const std::shared_ptr<Entry> &e, Time now) {
    if (!e->handle) {
        if (e->preparing || now < e->next_prepare)
            return;
        e->preparing = runtime_.prepare_recovery(e->candidate.checkpoint.current->original_c2, acquire_,
                                                 [this, e, alive = std::weak_ptr(lifetime_)](auto h) {
                                                     if (alive.expired())
                                                         return;
                                                     e->preparing = false;
                                                     e->handle = std::move(h);
                                                     if (!e->handle) {
                                                         e->next_prepare = clock_() + options_.retry;
                                                         return;
                                                     }
                                                     e->proof = e->handle->proof;
                                                     e->revision = 1;
                                                 });
        if (!e->preparing)
            e->next_prepare = now + options_.retry;
        return;
    }
    if (e->handle->terminal || !peer_ || e->busy || now < e->next_send)
        return;
    auto cp = runtime_.recovery_checkpoint(e->handle);
    auto journal = runtime_.recovery_journal(e->handle);
    if (!cp || !journal)
        return;
    auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(now.time_since_epoch()).count();
    if (e->proof->expiry_ms - ms <= options_.refresh_lead.count()) {
        auto result = std::make_shared<std::optional<LeaseProof>>();
        e->busy = runtime_.recovery_post(
            e->handle,
            [result](PlacementStorage &s) {
                try {
                    if (!s.authority.current || !s.authority.current())
                        return;
                    *result = s.authority.capture(std::chrono::seconds(11));
                    if (!s.authority.current())
                        result->reset();
                } catch (...) {
                    // RefreshRecoveryProofWorker reports an unavailable proof and retains the placement.
                    result->reset();
                }
            },
            [this, e, result, alive = std::weak_ptr(lifetime_)](const auto &c) {
                if (alive.expired())
                    return;
                e->busy = false;
                auto &old = *e->proof;
                const auto completed_at = clock_();
                const auto minimum_expiry = std::chrono::duration_cast<std::chrono::milliseconds>(
                                                (completed_at + std::chrono::seconds(11)).time_since_epoch())
                                                .count();
                if (!c.success || !*result || !same_recovery_lease(**result, old) ||
                    (*result)->expiry_ms <= old.expiry_ms || (*result)->expiry_ms < minimum_expiry ||
                    e->revision == std::numeric_limits<std::int64_t>::max()) {
                    e->next_send = completed_at + options_.retry;
                    return;
                }
                e->proof = **result;
                ++e->revision;
                e->offer.reset();
                e->known.reset();
                e->event_offer.reset();
                e->hello.reset();
            });
        return;
    }
    if (e->claim) {
        if (!e->checkpoint_pending && e->claim_peer == capability_) {
            progress(e, *cp->current, now);
            return;
        }
        if (!e->known) {
            if (e->checkpoint_pending)
                e->known = CheckpointRequest{};
            else
                e->known = ClaimOffer{};
            bool good = std::visit(
                [&](auto &request) {
                    if (!fill_evidence(request, *e->handle, *e->proof, e->revision, *cp))
                        return false;
                    copy_binding(request, *e->owner);
                    request.recovery_id = cp->current->correlations.recovery_id;
                    copy_claim(request, *e->claim);
                    return validate_lifecycle_recovery(request, maximum_record);
                },
                *e->known);
            e->request_journal = *journal;
            if (!good) {
                e->known.reset();
                return;
            }
        }
        std::visit([&](const auto &request) { outbound_.emplace_back(*peer_, request); }, *e->known);
        e->next_send = now + options_.resend;
        return;
    }
    if (e->owner) {
        if (!e->offer) {
            Offer offer{};
            if (!fill_evidence(offer, *e->handle, *e->proof, e->revision, *cp))
                return;
            const auto &owner = *e->owner;
            offer.recovery_id = cp->current->correlations.recovery_id;
            offer.owner_binding_revision = owner.owner_binding_revision;
            offer.gateway_instance_id = owner.gateway_instance_id;
            offer.routing_owner_fencing_token = owner.routing_owner_fencing_token;
            offer.zone_registration_reference = owner.zone_registration_reference;
            offer.zone_connection_attempt = owner.zone_connection_attempt;
            offer.gateway_host_generation = owner.gateway_host_generation;
            if (!validate_lifecycle_recovery(offer, maximum_record))
                return;
            e->request_journal = *journal;
            e->offer = std::move(offer);
        }
        outbound_.emplace_back(*peer_, *e->offer);
        e->next_send = now + options_.resend;
        return;
    }
    if (!e->hello) {
        Hello hello{};
        if (!fill_evidence(hello, *e->handle, *e->proof, e->revision, *cp) ||
            !validate_lifecycle_recovery(hello, maximum_record))
            return;
        e->request_journal = *journal;
        e->hello = std::move(hello);
    }
    outbound_.emplace_back(*peer_, *e->hello);
    e->next_send = now + options_.resend;
}
void PlacementRecoveryTransportCoordinator::drain_main_loop() {
    if (!lifetime_)
        return;
    if (zone_.empty()) {
        barrier_ = RecoveryBarrier::awaiting_lineage;
        return;
    }
    if (discovered_ && (zone_ != found_zone_ || name_ != found_name_)) {
        barrier_ = RecoveryBarrier::lineage_unavailable;
        return;
    }
    auto now = clock_();
    if (!discovered_ ||
        ((discovery_ != DiscoveryStatus::complete || !diagnostics_.empty()) && now >= next_discovery_))
        discover(now);
    for (auto &e : entries_)
        drive(e, now);
    update_barrier();
}
namespace {
template <class P> bool exact_owner_echo(const P &p, const auto &request) {
    return p.protocol_version == request.protocol_version &&
           p.bootstrap_attempt_id == request.bootstrap_attempt_id &&
           p.proof_revision == request.proof_revision &&
           p.original_authority_key == request.original_authority_key &&
           p.original_authority_sha256 == request.original_authority_sha256 && p.zone_id == request.zone_id &&
           p.zone_name == request.zone_name && p.zone_generation == request.zone_generation &&
           p.recovery_lease_holder_id == request.recovery_lease_holder_id &&
           p.recovery_lease_request_id == request.recovery_lease_request_id &&
           p.recovery_lease_zone_id == request.recovery_lease_zone_id &&
           p.recovery_lease_runtime_generation == request.recovery_lease_runtime_generation &&
           p.recovery_lease_user_id == request.recovery_lease_user_id &&
           p.recovery_lease_session_epoch == request.recovery_lease_session_epoch &&
           p.recovery_lease_placement_id == request.recovery_lease_placement_id &&
           p.recovery_lease_mode == request.recovery_lease_mode &&
           p.recovery_lease_fencing_token == request.recovery_lease_fencing_token &&
           p.recovery_lease_expires_unix_milliseconds == request.recovery_lease_expires_unix_milliseconds &&
           p.current_authority_generation == request.current_authority_generation &&
           p.current_authority_sha256 == request.current_authority_sha256 &&
           p.has_previous_authority == request.has_previous_authority &&
           p.previous_authority_generation == request.previous_authority_generation &&
           p.previous_authority_sha256 == request.previous_authority_sha256 &&
           p.outbox_zone_id == request.outbox_zone_id &&
           p.outbox_runtime_generation == request.outbox_runtime_generation &&
           p.outbox_user_id == request.outbox_user_id &&
           p.outbox_session_epoch == request.outbox_session_epoch &&
           p.outbox_placement_id == request.outbox_placement_id &&
           p.outbox_seal_state == request.outbox_seal_state &&
           p.outbox_last_issued_sequence == request.outbox_last_issued_sequence &&
           p.outbox_last_acknowledged_sequence == request.outbox_last_acknowledged_sequence &&
           p.outbox_final_sequence == request.outbox_final_sequence;
}

} // namespace
RecoveryIngress PlacementRecoveryTransportCoordinator::on_owner_binding_reply(Peer peer,
                                                                              const OwnerReply &p) {
    if (!lifetime_ || peer_ != peer || !capability_ || p.bootstrap_attempt_id.empty())
        return RecoveryIngress::ignored;
    auto it = std::ranges::find_if(entries_, [&](const auto &e) {
        return (e->hello || e->offer || e->known) && e->handle &&
               e->handle->attempt == p.bootstrap_attempt_id;
    });
    if (it == entries_.end())
        return RecoveryIngress::ignored;
    auto e = *it;
    if (!validate_lifecycle_recovery(p, maximum_record))
        return RecoveryIngress::invalid;
    auto matches = [&](const auto &request) {
        return p.request_sha256 == lifecycle_recovery_request_digest(request, maximum_record) &&
               exact_owner_echo(p, request);
    };
    if (!(e->known   ? std::visit(matches, *e->known)
          : e->offer ? matches(*e->offer)
                     : e->hello && matches(*e->hello)))
        return RecoveryIngress::invalid;
    if (e->busy)
        return RecoveryIngress::duplicate;
    auto cp = runtime_.recovery_checkpoint(e->handle);
    if (!cp || !cp->current)
        return RecoveryIngress::invalid;
    if(e->owner && e->claim_peer==capability_ && binding_fields(*e->owner)!=binding_fields(p))return RecoveryIngress::invalid;
    using Kind = LifecycleRecoveryOwnerBindingKind;
    switch (static_cast<Kind>(p.binding_kind)) {
    case Kind::initial_hello:
        if (e->owner || !e->hello || p.owner_binding_revision != 1)
            return RecoveryIngress::invalid;
        break;
    case Kind::pre_claim_rebind:
        if (!e->offer || !e->owner || e->claim || e->owner->owner_binding_revision == INT64_MAX ||
            p.owner_binding_revision != e->owner->owner_binding_revision + 1 ||
            p.routing_owner_fencing_token <= e->owner->routing_owner_fencing_token)
            return RecoveryIngress::invalid;
        break;
    case Kind::claimed_same_owner_rebind:
        if (!e->known || !std::holds_alternative<ClaimOffer>(*e->known) || !e->claim ||
            !matches_record(*e->claim, *cp->current) ||
            p.gateway_instance_id != e->owner->gateway_instance_id ||
            p.routing_owner_fencing_token != e->owner->routing_owner_fencing_token ||
            p.owner_binding_revision != e->owner->owner_binding_revision)
            return RecoveryIngress::invalid;
        break;
    case Kind::recovery_completed:
        if (!e->offer || e->claim || cp->current->phase != Phase::confirmed || !cp->current->receipt ||
            cp->current->correlations.recovery_id != p.recovery_id || e->claim_peer != capability_ ||
            binding_fields(*e->owner) != binding_fields(p))
            return RecoveryIngress::invalid;
        return release(e, *cp->current) ? RecoveryIngress::accepted : RecoveryIngress::invalid;
    default:
        return RecoveryIngress::invalid;
    }
    const auto checkpoint = *cp->current;
    auto applied = std::make_shared<std::optional<LeaseProof>>();
    auto capability = capability_;
    e->busy = runtime_.recovery_post(
        e->handle,
        [capability, checkpoint, proof = *e->proof, applied, expected = e->request_journal, clock = clock_,
         recovery_id = recovery_id_,
         initial = static_cast<Kind>(p.binding_kind) == Kind::initial_hello](PlacementStorage &s) {
            std::lock_guard lock(capability->gate);
            if (!capability->current)
                return;
            auto current = s.sidecar->checkpoint().current;
            auto fresh = s.authority.capture(initial ? std::chrono::seconds(11) : std::chrono::seconds(0));
            if (std::chrono::milliseconds(proof.expiry_ms) <= clock().time_since_epoch() ||
                s.journal->lifecycle_snapshot() != expected || !current || current->bytes != checkpoint.bytes || !fresh ||
                (!initial && fresh->expiry_ms != proof.expiry_ms) || !same_recovery_lease(proof, *fresh))
                return;
            if (current->correlations.recovery_id.empty()) {
                if (current->generation == INT64_MAX)
                    throw std::overflow_error("recovery generation exhausted");
                current->correlations.recovery_id = recovery_id();
                ++current->generation;
                s.sidecar->persist(encode_authority(*current, s.identity));
            }
            *applied = *fresh;
        },
        [this, e, p, applied, capability, alive = std::weak_ptr(lifetime_)](const PlacementCompletion &c) {
            if (alive.expired())
                return;
            e->busy = false;
            e->event_offer.reset();
            e->hello.reset();
            if (c.success && *applied) {
                e->offer.reset();
                e->known.reset();
                e->claim_peer = capability;
                e->owner = p;
                e->proof = **applied;
                e->next_send = {};
            } else
                e->next_send = clock_() + options_.retry;
        });
    return e->busy ? RecoveryIngress::accepted : RecoveryIngress::invalid;
}
RecoveryIngress PlacementRecoveryTransportCoordinator::on_claim_ack(Peer peer, const ClaimAck &packet) {
    if (!lifetime_ || peer_ != peer || !capability_)
        return RecoveryIngress::ignored;
    return std::visit(
        [&](const auto &p) {
            using P = std::decay_t<decltype(p)>;
            auto i = std::ranges::find_if(entries_, [&](const auto &v) {
                return v->handle && v->handle->attempt == p.bootstrap_attempt_id && (v->offer || v->known);
            });
            if (i == entries_.end())
                return RecoveryIngress::ignored;
            auto e = *i;
            auto correct_request = [&](const auto &request) {
                return p.request_owner_binding_revision == request.owner_binding_revision &&
                       p.request_sha256 == lifecycle_recovery_request_digest(request, maximum_record) &&
                       lease_and_checkpoint(p) == lease_and_checkpoint(request);
            };
            if (!validate_lifecycle_recovery(p, maximum_record) ||
                !(e->known ? std::visit(correct_request, *e->known) : correct_request(*e->offer)))
                return RecoveryIngress::invalid;
            if (e->busy)
                return RecoveryIngress::duplicate;
            auto cp = runtime_.recovery_checkpoint(e->handle);
            if (!cp || !cp->current || !matches_record(p, *cp->current) ||
                p.gateway_instance_id != p.claim_gateway_instance_id ||
                p.routing_owner_fencing_token != p.claim_routing_owner_fencing_token)
                return RecoveryIngress::invalid;
            auto &owner = *e->owner;
            bool same_owner = p.gateway_instance_id == owner.gateway_instance_id &&
                              p.routing_owner_fencing_token == owner.routing_owner_fencing_token &&
                              p.owner_binding_revision == owner.owner_binding_revision;
            bool newer = p.routing_owner_fencing_token > owner.routing_owner_fencing_token &&
                         owner.owner_binding_revision != INT64_MAX &&
                         p.owner_binding_revision == owner.owner_binding_revision + 1;
            bool legal = false;
            if (!e->claim) {
                bool empty = !p.previous_recovery_epoch && !p.previous_claim_version &&
                             !p.previous_sidecar_generation && p.previous_sidecar_sha256.empty();
                if constexpr (std::is_same_v<P, Claim>)
                    legal = empty && same_owner && p.claim_recovery_epoch == 1 && p.claim_version == 1;
                else if constexpr (std::is_same_v<P,
                                                  progress_wire::ZoneLifecycleRecoveryLocatedClaimAck2Packet>)
                    legal = empty && (same_owner || newer);
            } else {
                auto &prev = *e->claim;
                bool exact = p.previous_recovery_epoch == prev.claim_recovery_epoch &&
                             p.previous_claim_version == prev.claim_version &&
                             p.previous_sidecar_generation == prev.claim_sidecar_generation &&
                             p.previous_sidecar_sha256 == prev.claim_sidecar_sha256;
                if (exact && prev.claim_version != INT64_MAX && e->known) {
                    if constexpr (std::is_same_v<P, progress_wire::ZoneLifecycleRecoveryCheckpointAck2Packet>)
                        legal = std::holds_alternative<CheckpointRequest>(*e->known) && same_owner &&
                                p.claim_recovery_epoch == prev.claim_recovery_epoch &&
                                p.claim_version == prev.claim_version + 1 &&
                                p.claim_sidecar_generation > prev.claim_sidecar_generation;
                    else if constexpr (std::is_same_v<
                                           P, progress_wire::ZoneLifecycleRecoveryTakeoverClaimAck2Packet>)
                        legal = newer && prev.claim_recovery_epoch != INT64_MAX &&
                                p.claim_version == prev.claim_version + 1 &&
                                p.claim_recovery_epoch == prev.claim_recovery_epoch + 1;
                    else if constexpr (std::is_same_v<
                                           P,
                                           progress_wire::ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>)
                        legal = newer && prev.claim_recovery_epoch != INT64_MAX &&
                                p.claim_recovery_epoch > prev.claim_recovery_epoch &&
                                p.claim_version > prev.claim_version &&
                                (p.claim_recovery_epoch > prev.claim_recovery_epoch + 1 ||
                                 p.claim_version > prev.claim_version + 1);
                }
            }
            if (e->claim_peer==capability_ && binding_fields(*e->owner)!=binding_fields(p)) return RecoveryIngress::invalid;
            if (!legal)
                return RecoveryIngress::invalid;
            auto capability = capability_;
            const auto expected = e->request_journal;
            auto accepted = std::make_shared<bool>(false);
            Claim claim{};
            copy_claim(claim, p);
            OwnerReply next_owner{};
            copy_binding(next_owner, p);
            e->busy = runtime_.recovery_post(
                e->handle,
                [accepted, capability, checkpoint = cp->current->bytes,
                 proof = *e->proof, expected, clock = clock_](PlacementStorage &s) {
                    std::lock_guard lock(capability->gate);
                    if (!capability->current || !s.sidecar->checkpoint().current ||
                        s.sidecar->checkpoint().current->bytes != checkpoint)
                        return;
                    auto fresh = s.authority.capture(std::chrono::milliseconds(0));
                    *accepted = fresh && fresh->expiry_ms == proof.expiry_ms && same_recovery_lease(proof, *fresh) &&
                        std::chrono::milliseconds(proof.expiry_ms) > clock().time_since_epoch() &&
                        s.journal->lifecycle_snapshot() == expected;
                },
                [this, e, accepted, claim, next_owner, capability,
                 alive = std::weak_ptr(lifetime_)](const auto &c) {
                    if (alive.expired())
                        return;
                    e->busy = false;
                    e->offer.reset();
                    e->known.reset();
                    if (c.success && *accepted) {
                        e->claim = claim;
                        e->claim_peer = capability;
                        e->owner = next_owner;
                        e->checkpoint_pending = false;
                        e->next_send = {};
                    } else
                        e->next_send = clock_() + options_.retry;
                });
            return e->busy ? RecoveryIngress::accepted : RecoveryIngress::invalid;
        },
        packet);
}
bool PlacementRecoveryTransportCoordinator::persist_step(const Handle &e, const AuthorityRecord &record,
                                                         const ZoneLifecycleOutboxSnapshot &actual,
                                                         Phase phase, PermitPhase permit,
                                                         std::string retirement) {
    if (e->busy || !e->claim || e->claim_peer != capability_ || e->checkpoint_pending ||
        record.generation == INT64_MAX)
        return false;
    auto next = record;
    ++next.generation;
    next.phase = phase;
    next.permit_phase = permit;
    if (!retirement.empty()) {
        if (record.role != ZoneLifecycleAuthorityRole::main || record.phase != Phase::active ||
            record.operation_intent != ZoneLifecycleOperationIntent::none ||
            (record.recovery_action != ZoneLifecycleRecoveryAction::none &&
             record.recovery_action != ZoneLifecycleRecoveryAction::recovered_active_for_drain) ||
            record.correlations.has_transfer() || !record.correlations.retirement_id.empty() ||
            record.receipt || record.handoff)
            return false;
        next.correlations.retirement_id = std::move(retirement);
        next.operation_intent = ZoneLifecycleOperationIntent::close;
        next.recovery_action = ZoneLifecycleRecoveryAction::recovery_close;
    }
    if (record.correlations.recovery_id.empty() || record.role != ZoneLifecycleAuthorityRole::main)
        return false;
    if (record.phase != phase && record.phase != Phase::active) {
        const bool retiring = record.phase >= Phase::lifecycle_recorded;
        if (record.operation_intent == ZoneLifecycleOperationIntent::cancel_prepared) {
            if ((!retiring && phase != Phase::lifecycle_recorded) ||
                record.outbox.seal_state != ZoneLifecycleOutboxSealState::never_opened)
                return false;
        } else {
            if (phase != Phase::draining && phase != Phase::lifecycle_recorded &&
                (actual.seal_state != ZoneLifecycleOutboxSealState::sealed ||
                 actual.last_issued_sequence != actual.last_acknowledged_sequence ||
                 actual.final_sequence != actual.last_acknowledged_sequence))
                return false;
            if ((phase == Phase::lifecycle_intent || retiring) &&
                (record.outbox.seal_state != ZoneLifecycleOutboxSealState::sealed ||
                 actual.final_sequence != record.outbox.final_sequence))
                return false;
        }
        if (retiring && bool(record.receipt) != (record.phase == Phase::receipt_ready))
            return false;
    }
    if (next.operation_intent != ZoneLifecycleOperationIntent::cancel_prepared &&
        record.phase < Phase::lifecycle_recorded && permit == record.permit_phase)
        next.outbox = actual;
    if (phase == Phase::receipt_ready && record.phase == Phase::retirement_accepted) {
        if (e->receipt_id.empty())
            e->receipt_id = common::make_guid().value();
        bool cancel = record.operation_intent == ZoneLifecycleOperationIntent::cancel_prepared;
        auto reason = cancel ? ZoneLifecycleReceiptReason::cancel_prepared
                      : record.operation_intent == ZoneLifecycleOperationIntent::switch_
                          ? ZoneLifecycleReceiptReason::switch_
                          : ZoneLifecycleReceiptReason::close;
        next.receipt = ZoneLifecycleRetirementReceipt{
            cancel ? record.correlations.recovery_id : record.correlations.retirement_id, reason,
            cancel ? 0 : record.outbox.final_sequence, e->receipt_id};
    }
    if (!legal_descendant(record, next))
        return false;
    auto committed = std::make_shared<bool>(false);
    auto cap = capability_;
    e->busy = runtime_.recovery_post(
        e->handle,
        [next, cap, committed, before = record.bytes, actual](PlacementStorage &s) {
            std::lock_guard lock(cap->gate);
            if (!cap->current || s.sidecar->checkpoint().current->bytes != before ||
                s.journal->lifecycle_snapshot() != actual)
                return;
            s.sidecar->persist(encode_authority(next, s.identity));
            *committed = true;
        },
        [this, e, committed, alive = std::weak_ptr(lifetime_)](const auto &c) {
            if (alive.expired())
                return;
            e->busy = false;
            if (c.success && *committed) {
                e->checkpoint_pending = true;
                e->known.reset();
                e->next_send = {};
            } else
                e->next_send = clock_() + options_.retry;
        });
    return e->busy;
}
void PlacementRecoveryTransportCoordinator::progress(const Handle &e, const AuthorityRecord &r, Time now) {
    if (r.role != ZoneLifecycleAuthorityRole::main ||
        r.operation_intent == ZoneLifecycleOperationIntent::none || r.permit_phase == PermitPhase::granted ||
        r.permit_phase == PermitPhase::grant_intent)
        return;
    auto journal = runtime_.recovery_journal(e->handle);
    if (!journal)
        return;
    if (r.permit_phase == PermitPhase::release_intent) {
        if (r.latest_permit)
            persist_step(e, r, *journal, r.phase, PermitPhase::released);
        return;
    }
    Phase next;
    switch (r.phase) {
    case Phase::drain_intent:
        next = Phase::draining;
        break;
    case Phase::draining:
        if (journal->last_issued_sequence != journal->last_acknowledged_sequence ||
            (journal->seal_state == ZoneLifecycleOutboxSealState::sealed &&
             journal->final_sequence != journal->last_acknowledged_sequence)) {
            auto cp = runtime_.recovery_checkpoint(e->handle);
            if (cp)
                replay(e, *cp, now);
            return;
        }
        if (journal->seal_state != ZoneLifecycleOutboxSealState::sealed) {
            auto cap = capability_;
            e->busy = runtime_.recovery_post(
                e->handle,
                [cap](auto &s) {
                    std::lock_guard lock(cap->gate);
                    if (cap->current)
                        s.journal->seal();
                },
                [e](const auto &) { e->busy = false; });
            return;
        }
        if (journal->final_sequence != journal->last_acknowledged_sequence)
            return;
        next = Phase::drain_ready;
        break;
    case Phase::drain_ready:
        next = Phase::lifecycle_intent;
        break;
    case Phase::lifecycle_recorded:
        next = Phase::retirement_accepted;
        break;
    case Phase::retirement_accepted:
        next = Phase::receipt_ready;
        break;
    case Phase::receipt_ready:
        next = Phase::confirmed;
        break;
    default:
        return;
    }
    if (!persist_step(e, r, *journal, next, r.permit_phase))
        e->next_send = now + options_.retry;
}
bool PlacementRecoveryTransportCoordinator::release(const Handle &e, const AuthorityRecord &r) {
    auto cap = capability_;
    e->busy = runtime_.complete_recovery(
        e->handle, r.bytes,
        [cap](const auto &cleanup) {
            std::lock_guard lock(cap->gate);
            if (cap->current)
                cleanup();
        },
        [this, e, alive = std::weak_ptr(lifetime_)](bool ok) {
            if (alive.expired())
                return;
            e->busy = false;
            if (ok) {
                std::erase(entries_, e);
                std::erase_if(outbound_, [&](const auto &out) {
                    return std::visit(
                        [&](const auto &p) { return p.bootstrap_attempt_id == e->handle->attempt; },
                        out.second);
                });
            } else
                e->next_send = clock_() + options_.retry;
        });
    return e->busy;
}
RecoveryIngress PlacementRecoveryTransportCoordinator::on_lifecycle_command(Peer peer,
                                                                            const Command &packet) {
    if (!lifetime_ || peer_ != peer)
        return RecoveryIngress::ignored;
    return std::visit(
        [&](const auto &p) {
            using P = std::decay_t<decltype(p)>;
            auto it = std::ranges::find_if(entries_, [&](const auto &e) {
                return e->handle && e->handle->attempt == p.bootstrap_attempt_id;
            });
            if (it == entries_.end())
                return RecoveryIngress::ignored;
            auto e = *it;
            if (!validate_lifecycle_recovery(p, maximum_record) || !e->claim)
                return RecoveryIngress::invalid;
            if (e->checkpoint_pending || e->busy)
                return RecoveryIngress::duplicate;
            auto cp = runtime_.recovery_checkpoint(e->handle);
            auto j = runtime_.recovery_journal(e->handle);
            if (!cp || !cp->current || !j || e->claim_peer != capability_ ||
                claim_fields(*e->claim) != claim_fields(p) ||
                binding_fields(*e->owner) != binding_fields(p) ||
                p.current_authority_generation != cp->current->generation ||
                p.current_authority_sha256 != hex_digest(cp->current->bytes))
                return RecoveryIngress::invalid;
            auto &r = *cp->current;
            bool started = false;
            if constexpr (std::is_same_v<P, progress_wire::ZoneLifecycleRecoveredGatherResult2Packet>) {
                if (!r.latest_permit || (r.phase != Phase::drain_intent && r.phase != Phase::draining) ||
                    p.permit_id != r.latest_permit->permit_id ||
                    p.command_epoch != r.latest_permit->command_epoch ||
                    p.sequence != r.latest_permit->sequence ||
                    p.command_input_hash != r.latest_permit->command_input_hash)
                    return RecoveryIngress::invalid;
                if (r.permit_phase == PermitPhase::released || r.permit_phase == PermitPhase::release_intent)
                    return RecoveryIngress::duplicate;
                if (r.permit_phase == PermitPhase::grant_intent || r.permit_phase == PermitPhase::granted)
                    started = persist_step(e, r, *j, r.phase, PermitPhase::release_intent);
            } else if constexpr (std::is_same_v<P, progress_wire::ZoneLifecycleRecoveryCloseBegin2Packet>) {
                if (r.phase == Phase::drain_intent && r.correlations.retirement_id == p.retirement_id)
                    return RecoveryIngress::duplicate;
                if (r.phase == Phase::active)
                    started = persist_step(e, r, *j, Phase::drain_intent, r.permit_phase, p.retirement_id);
            } else if (p.classification == "Completed") {
                if (r.phase == Phase::confirmed && r.receipt &&
                    r.correlations.retirement_id == p.retirement_id)
                    started = release(e, r);
            } else {
                if (r.phase == Phase::lifecycle_recorded)
                    return RecoveryIngress::duplicate;
                bool match =
                    (p.classification == "RecordedClose" &&
                     r.operation_intent == ZoneLifecycleOperationIntent::close &&
                     (p.source_final_sequence < 0 || p.source_final_sequence == r.outbox.final_sequence)) ||
                    (p.classification == "RecordedSwitchHistorical" &&
                     r.operation_intent == ZoneLifecycleOperationIntent::switch_) ||
                    (p.classification == "RecordedPreparedCancel" &&
                     r.operation_intent == ZoneLifecycleOperationIntent::cancel_prepared);
                if (match && r.phase == Phase::lifecycle_intent)
                    started = persist_step(e, r, *j, Phase::lifecycle_recorded, r.permit_phase);
            }
            return started ? RecoveryIngress::accepted : RecoveryIngress::invalid;
        },
        packet);
}
void PlacementRecoveryTransportCoordinator::replay(const Handle &e, const AuthorityCheckpoint &cp, Time now) {
    if (!e->pending) {
        auto oldest = std::make_shared<std::optional<JournalEntry>>();
        e->busy = runtime_.recovery_post(
            e->handle,
            [oldest](auto &s) {
                auto value = s.journal->transport_read();
                if (value)
                    *oldest = std::move(value->first);
            },
            [this, e, oldest, alive = std::weak_ptr(lifetime_)](const auto &result) {
                if (alive.expired())
                    return;
                e->busy = false;
                if (result.success && *oldest) {
                    e->pending = std::move(**oldest);
                    e->event_offer.reset();
                } else
                    e->next_send = clock_() + options_.retry;
            });
        if (!e->busy)
            e->next_send = now + options_.retry;
        return;
    }
    if (!e->event_offer) {
        progress_wire::ZoneLifecycleRecoveredEventOffer2Packet offer{};
        if (!fill_evidence(offer, *e->handle, *e->proof, e->revision, cp))
            return;
        copy_binding(offer, *e->owner);
        copy_claim(offer, *e->claim);
        offer.recovery_id = cp.current->correlations.recovery_id;
        offer.event_id = e->pending->event.event_id;
        offer.event_sequence = e->pending->event.event_sequence;
        offer.saved_event_bytes.assign(e->pending->bytes.begin(), e->pending->bytes.end());
        if (!lifecycle_recovery_request_digest(offer, maximum_record)) {
            e->next_send = now + options_.retry;
            return;
        }
        e->event_offer = std::move(offer);
    }
    outbound_.emplace_back(*peer_, *e->event_offer);
    e->next_send = now + options_.resend;
}
RecoveryIngress PlacementRecoveryTransportCoordinator::on_recovered_event_ack(
    Peer peer, const progress_wire::ZoneLifecycleRecoveredEventAck2Packet &p) {
    if (!lifetime_ || peer != peer_ || p.bootstrap_attempt_id.empty())
        return RecoveryIngress::ignored;
    auto it = std::ranges::find_if(
        entries_, [&](auto &e) { return e->handle && e->handle->attempt == p.bootstrap_attempt_id; });
    if (it == entries_.end())
        return RecoveryIngress::ignored;
    auto e = *it;
    if (!validate_lifecycle_recovery(p, maximum_record))
        return RecoveryIngress::invalid;
    if (!e->event_offer || !e->pending)
        return RecoveryIngress::ignored;
    if (e->busy)
        return RecoveryIngress::duplicate;
    auto cp = runtime_.recovery_checkpoint(e->handle);
    const auto &event = e->pending->event;
    if (!cp || !cp->current || !e->claim || e->checkpoint_pending || e->claim_peer != capability_ ||
        p.request_sha256 != lifecycle_recovery_request_digest(*e->event_offer, maximum_record) ||
        claim_fields(*e->claim) != claim_fields(p) || binding_fields(*e->owner) != binding_fields(p) ||
        p.current_authority_generation != cp->current->generation ||
        p.current_authority_sha256 != hex_digest(cp->current->bytes) || p.event_id != event.event_id ||
        p.event_sequence != event.event_sequence || !p.recorded ||
        p.event_kind != (event.kind == ZoneProgressEventKind::enemy_killed ? "EnemyKilled" : "ZoneVisited") ||
        p.saved_bytes_sha256 != hex_digest(e->pending->bytes))
        return RecoveryIngress::invalid;
    std::optional<TerminalAck> ack;
    try {
        ack = TerminalAck::validated(event, p.recorded, p.outcome, p.event_id);
    } catch (const std::invalid_argument &) {
        return RecoveryIngress::invalid;
    }
    auto cap = capability_;
    auto committed = std::make_shared<bool>(false);
    e->busy = runtime_.recovery_post(
        e->handle,
        [cap, committed, ack = *ack, before = cp->current->bytes](auto &s) {
            std::lock_guard lock(cap->gate);
            if (!cap->current || s.sidecar->checkpoint().current->bytes != before)
                return;
            s.journal->acknowledge(ack);
            *committed = true;
        },
        [this, e, committed, alive = std::weak_ptr(lifetime_)](const auto &result) {
            if (alive.expired())
                return;
            e->busy = false;
            if (result.success && *committed) {
                e->pending.reset();
                e->event_offer.reset();
                e->next_send = {};
            } else
                e->next_send = clock_() + options_.retry;
        });
    return e->busy ? RecoveryIngress::accepted : RecoveryIngress::invalid;
}
void PlacementRecoveryTransportCoordinator::dispose() {
    if (!lifetime_)
        return;
    if (capability_)
        capability_->revoke();
    lifetime_.reset();
    outbound_.clear();
}
} // namespace seamless::zone
