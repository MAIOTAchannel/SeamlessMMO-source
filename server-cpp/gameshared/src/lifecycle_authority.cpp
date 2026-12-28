#include <seamless/gameshared/lifecycle_authority.hpp>
#include "wire.hpp"

#include <array>
#include <charconv>
#include <limits>
#include <tuple>

namespace seamless::gameshared {
bool is_recovering_switch_destination(const ZoneLifecycleAuthorityRecord& source,const ZoneLifecycleAuthorityRecord& destination) {
    if (source.role!=ZoneLifecycleAuthorityRole::main || source.phase!=ZoneLifecycleAuthorityPhase::confirmed ||
        source.operation_intent!=ZoneLifecycleOperationIntent::switch_ || !source.handoff || !source.receipt ||
        source.receipt->reason!=ZoneLifecycleReceiptReason::switch_ || source.outbox.seal_state!=ZoneLifecycleOutboxSealState::sealed ||
        source.correlations.recovery_id.empty() || destination.operation_intent!=ZoneLifecycleOperationIntent::none ||
        destination.correlations.recovery_id==source.correlations.recovery_id) return false;
    const auto handoff=source.handoff->payload();
    if (!handoff || handoff->source!=source.original_c2 || handoff->destination!=destination.original_c2) return false;
    if (destination.role==ZoneLifecycleAuthorityRole::transfer_prepared)
        return destination.phase==ZoneLifecycleAuthorityPhase::ready_authorized && destination.handoff==source.handoff &&
            destination.outbox.seal_state==ZoneLifecycleOutboxSealState::never_opened &&
            destination.outbox.last_issued_sequence==0 && destination.outbox.last_acknowledged_sequence==0;
    return destination.role==ZoneLifecycleAuthorityRole::main && destination.phase==ZoneLifecycleAuthorityPhase::active &&
        destination.outbox.seal_state==ZoneLifecycleOutboxSealState::open && !destination.correlations.recovery_id.empty() &&
        !destination.correlations.has_transfer() && !destination.handoff;
}

std::string_view lifecycle_wire_name(ZoneLifecycleAuthorityPhase value) noexcept {
    switch (value) {
    case ZoneLifecycleAuthorityPhase::ready_authorized: return "ReadyAuthorized";
    case ZoneLifecycleAuthorityPhase::commit_intent: return "CommitIntent";
    case ZoneLifecycleAuthorityPhase::active: return "Active";
    case ZoneLifecycleAuthorityPhase::drain_intent: return "DrainIntent";
    case ZoneLifecycleAuthorityPhase::draining: return "Draining";
    case ZoneLifecycleAuthorityPhase::drain_ready: return "DrainReady";
    case ZoneLifecycleAuthorityPhase::lifecycle_intent: return "LifecycleIntent";
    case ZoneLifecycleAuthorityPhase::lifecycle_recorded: return "LifecycleRecorded";
    case ZoneLifecycleAuthorityPhase::retirement_accepted: return "RetirementAccepted";
    case ZoneLifecycleAuthorityPhase::receipt_ready: return "ReceiptReady";
    case ZoneLifecycleAuthorityPhase::confirmed: return "Confirmed";
    }
    return {};
}

std::string_view lifecycle_wire_name(ZoneLifecyclePermitPhase value) noexcept {
    switch (value) {
    case ZoneLifecyclePermitPhase::none: return "None";
    case ZoneLifecyclePermitPhase::grant_intent: return "GrantIntent";
    case ZoneLifecyclePermitPhase::granted: return "Granted";
    case ZoneLifecyclePermitPhase::release_intent: return "ReleaseIntent";
    case ZoneLifecyclePermitPhase::released: return "Released";
    }
    return {};
}

std::string_view lifecycle_wire_name(ZoneLifecycleAuthorityRole value) noexcept {
    switch (value) {
    case ZoneLifecycleAuthorityRole::main: return "Main";
    case ZoneLifecycleAuthorityRole::transfer_prepared: return "TransferPrepared";
    }
    return {};
}

std::string_view lifecycle_wire_name(ZoneLifecycleOperationIntent value) noexcept {
    switch (value) {
    case ZoneLifecycleOperationIntent::none: return "None";
    case ZoneLifecycleOperationIntent::cancel_prepared: return "CancelPrepared";
    case ZoneLifecycleOperationIntent::close: return "Close";
    case ZoneLifecycleOperationIntent::switch_: return "Switch";
    }
    return {};
}

std::string_view lifecycle_wire_name(ZoneLifecycleRecoveryAction value) noexcept {
    switch (value) {
    case ZoneLifecycleRecoveryAction::none: return "None";
    case ZoneLifecycleRecoveryAction::cancel_prepared: return "CancelPrepared";
    case ZoneLifecycleRecoveryAction::recovered_active_for_drain: return "RecoveredActiveForDrain";
    case ZoneLifecycleRecoveryAction::recovery_close: return "RecoveryClose";
    }
    return {};
}

std::string_view lifecycle_correlation_id(const ZoneLifecycleAuthorityRecord& record) noexcept {
    const auto& c = record.correlations;
    return c.transfer_id.empty() ? c.retirement_id : c.transfer_id;
}

namespace {
using Error = ZoneLifecycleAuthorityError;
using Role = ZoneLifecycleAuthorityRole;
using Phase = ZoneLifecycleAuthorityPhase;
using Permit = ZoneLifecyclePermitPhase;
using Intent = ZoneLifecycleOperationIntent;
using Action = ZoneLifecycleRecoveryAction;
using Seal = ZoneLifecycleOutboxSealState;
using Reason = ZoneLifecycleReceiptReason;

constexpr std::int32_t version = 1;
constexpr std::size_t maximum_text_bytes = 128;
constexpr std::size_t maximum_handoff_bytes = ZoneLifecycleSignedHandoff::maximum_encoded_bytes;
constexpr std::array<std::size_t, 16> guid_order{3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15};

void require(bool good, Error error = Error::argument) {
    if (!good) throw error;
}

template<class E>
bool defined(E value, E last) {
    return static_cast<unsigned>(value) >= 1 && value <= last;
}

bool valid_text(std::string_view value) {
    return value.size() <= maximum_text_bytes && wire::utf8(value, true);
}

bool valid_hash(std::string_view value, bool upper) {
    return value.size() == 64 && value.find_first_not_of(upper ? "0123456789ABCDEF" : "0123456789abcdef") == value.npos;
}

void validate_c2(const ZoneLifecycleFullC2& c2) {
    require(c2.protocol_version == 2 && c2.session_epoch > 0 && c2.consumer_epoch > 0 &&
        c2.routing_owner_fencing_token > 0 && c2.zone_generation > 0, Error::argument_out_of_range);
    require(valid_admission_tuple(c2));
}

void validate_identity(const ZoneLifecyclePlacementIdentity& id) {
    require(valid_text(id.zone_id) && valid_text(id.user_id));
    require(id.zone_generation > 0 && id.session_epoch > 0, Error::argument_out_of_range);
    require(wire::guid(id.placement_id));
}

void validate_lease(const ZoneLifecycleOriginalLease& lease) {
    require(defined(lease.mode, ZoneLifecycleLeaseMode::recovery) && lease.fencing_token > 0,
        Error::argument_out_of_range);
}

void validate_outbox(const ZoneLifecycleOutboxSnapshot& outbox) {
    require(defined(outbox.seal_state, Seal::sealed) && outbox.last_issued_sequence >= 0 &&
        outbox.last_acknowledged_sequence >= 0 && outbox.last_acknowledged_sequence <= outbox.last_issued_sequence,
        Error::argument_out_of_range);
    if (outbox.seal_state == Seal::never_opened)
        require(outbox.last_issued_sequence == 0 && outbox.last_acknowledged_sequence == 0 && outbox.final_sequence == -1);
    if (outbox.seal_state == Seal::open) require(outbox.final_sequence == -1);
    if (outbox.seal_state == Seal::sealed) require(outbox.final_sequence == outbox.last_issued_sequence);
}

void validate_correlations(const ZoneLifecycleCorrelations& c) {
    for (const auto* id : {&c.recovery_id, &c.retirement_id, &c.transfer_id, &c.handoff_id})
        require(id->empty() || wire::guid(*id));
    require(c.handoff_payload_hash.empty() || valid_hash(c.handoff_payload_hash, false));
    require(c.has_transfer() == !c.handoff_id.empty() && c.has_transfer() == !c.handoff_payload_hash.empty());
}

void validate_receipt(const ZoneLifecycleRetirementReceipt& receipt) {
    require(wire::guid(receipt.operation_id) && wire::guid(receipt.receipt_id) &&
        defined(receipt.reason, Reason::cancel_prepared));
    require(receipt.final_sequence >= 0, Error::argument_out_of_range);
}

void validate_permit(const ZoneLifecycleGatherPermit& permit) {
    require(wire::guid(permit.permit_id));
    require(permit.command_epoch > 0 && permit.sequence > 0 &&
        permit.sequence < std::numeric_limits<std::int64_t>::max() && permit.operation == "Gather" &&
        permit.frozen_request_byte_count >= ZoneLifecycleGatherPermit::minimum_frozen_request_byte_count &&
        permit.frozen_request_byte_count <= ZoneLifecycleGatherPermit::maximum_frozen_request_byte_count,
        Error::argument_out_of_range);
    require(valid_hash(permit.command_input_hash, true));
}

std::optional<ZoneTransferHandoff> validate_signed_handoff(const ZoneLifecycleSignedHandoff& handoff) {
    auto payload = handoff.payload();
    require(payload.has_value() && valid_hash(handoff.mac, false));
    return payload;
}

void validate_intent(const ZoneLifecycleAuthorityRecord& r) {
    const auto& c = r.correlations;
    const bool retirement = !c.retirement_id.empty();
    switch (r.operation_intent) {
    case Intent::none: require(!retirement && !r.receipt && r.phase < Phase::drain_intent); break;
    case Intent::cancel_prepared:
        require(r.recovery_action == Action::cancel_prepared && !c.recovery_id.empty() && !retirement && !c.has_transfer());
        break;
    case Intent::close: require(retirement && !c.has_transfer()); break;
    case Intent::switch_: require(retirement && c.has_transfer() && r.handoff); break;
    }
    if (r.recovery_action == Action::cancel_prepared) require(r.operation_intent == Intent::cancel_prepared);
    if (r.recovery_action == Action::recovery_close)
        require(r.operation_intent == Intent::close && !c.recovery_id.empty());
    if (r.recovery_action == Action::recovered_active_for_drain) require(!c.recovery_id.empty());
}

void validate_outbox_binding(const ZoneLifecycleAuthorityRecord& r) {
    const auto& o = r.outbox;
    if (r.role == Role::transfer_prepared || r.phase == Phase::ready_authorized)
        require(o.seal_state == Seal::never_opened);
    if (r.operation_intent == Intent::cancel_prepared) {
        require(o.seal_state == Seal::never_opened);
        return;
    }
    if (r.phase <= Phase::active) require(o.seal_state != Seal::sealed);
    if (r.phase >= Phase::drain_ready)
        require(o.seal_state == Seal::sealed && o.last_issued_sequence == o.last_acknowledged_sequence &&
            o.last_issued_sequence == o.final_sequence);
}

void validate_handoff_binding(const ZoneLifecycleAuthorityRecord& r, const std::optional<ZoneTransferHandoff>& payload) {
    const auto& c = r.correlations;
    require(payload.has_value() == c.has_transfer());
    if (!payload) return;
    require(payload->transfer_id == c.transfer_id && payload->handoff_id == c.handoff_id &&
        r.handoff->payload_hash() == c.handoff_payload_hash);
    if (r.role == Role::transfer_prepared) require(payload->destination == r.original_c2);
    else if (r.operation_intent == Intent::switch_) require(payload->source == r.original_c2);
    else require(payload->source == r.original_c2 || payload->destination == r.original_c2);
}

void validate_receipt_binding(const ZoneLifecycleAuthorityRecord& r) {
    require((r.phase >= Phase::receipt_ready) == r.receipt.has_value());
    if (!r.receipt) return;
    const auto& receipt = *r.receipt;
    if (r.operation_intent == Intent::cancel_prepared) {
        require(receipt.operation_id == r.correlations.recovery_id && receipt.reason == Reason::cancel_prepared &&
            receipt.final_sequence == 0 && r.outbox.seal_state == Seal::never_opened);
        return;
    }
    require((r.operation_intent == Intent::close || r.operation_intent == Intent::switch_) &&
        receipt.operation_id == r.correlations.retirement_id &&
        receipt.reason == (r.operation_intent == Intent::switch_ ? Reason::switch_ : Reason::close) &&
        r.outbox.seal_state == Seal::sealed && receipt.final_sequence == r.outbox.final_sequence);
}

void validate_bindings(const ZoneLifecycleAuthorityRecord& r, const std::optional<ZoneTransferHandoff>& payload) {
    require(defined(r.role, Role::transfer_prepared) && defined(r.phase, Phase::confirmed) &&
        defined(r.permit_phase, Permit::released) && defined(r.operation_intent, Intent::switch_) &&
        defined(r.recovery_action, Action::recovery_close));
    const auto identity = lifecycle_placement_identity(r.original_c2);
    require(identity == r.original_lease.identity && identity == r.outbox.identity);
    require((r.permit_phase != Permit::none) == r.latest_permit.has_value() &&
        (!r.latest_permit || r.latest_permit->original_c2 == r.original_c2));
    if (r.role == Role::transfer_prepared)
        require(r.phase == Phase::ready_authorized && r.permit_phase == Permit::none &&
            r.operation_intent == Intent::none && r.recovery_action == Action::none && !r.receipt && r.handoff);
    else {
        if (r.phase <= Phase::commit_intent) require(r.permit_phase == Permit::none);
        if (r.phase >= Phase::drain_ready) require(r.permit_phase == Permit::none || r.permit_phase == Permit::released);
    }
    validate_intent(r);
    validate_outbox_binding(r);
    validate_handoff_binding(r, payload);
    validate_receipt_binding(r);
}

bool role_phase_progresses(const ZoneLifecycleAuthorityRecord& previous, const ZoneLifecycleAuthorityRecord& next) {
    if (previous.role == Role::transfer_prepared)
        return next.role == Role::main && next.phase == Phase::commit_intent;
    if (next.role != Role::main) return false;
    if (previous.phase == next.phase) return true;
    if (previous.phase == Phase::ready_authorized && next.phase == Phase::lifecycle_intent)
        return next.operation_intent == Intent::cancel_prepared;
    if (previous.phase == Phase::commit_intent && next.phase == Phase::drain_intent)
        return next.recovery_action == Action::recovery_close;
    return static_cast<int>(next.phase) == static_cast<int>(previous.phase) + 1;
}

bool action_progresses(Action previous, Action next) {
    return previous == next || previous == Action::none ||
        (previous == Action::recovered_active_for_drain && next == Action::recovery_close);
}

bool intent_progresses(Intent previous, Intent next) {
    return previous == next || previous == Intent::none;
}

bool same_transfer(const ZoneLifecycleCorrelations& a, const ZoneLifecycleCorrelations& b) {
    return a.transfer_id == b.transfer_id && a.handoff_id == b.handoff_id && a.handoff_payload_hash == b.handoff_payload_hash;
}

bool correlations_progress(const ZoneLifecycleAuthorityRecord& previous, const ZoneLifecycleAuthorityRecord& next) {
    const auto& a = previous.correlations;
    const auto& b = next.correlations;
    if (previous.handoff == next.handoff && same_transfer(a, b) &&
        (a.recovery_id.empty() || a.recovery_id == b.recovery_id) &&
        (a.retirement_id.empty() || a.retirement_id == b.retirement_id)) return true;

    if (previous.role != Role::main || next.role != Role::main || previous.operation_intent != Intent::none ||
        previous.recovery_action != Action::none || next.recovery_action != Action::none ||
        !a.recovery_id.empty() || !a.retirement_id.empty() || !b.recovery_id.empty() ||
        previous.receipt || next.receipt || previous.outbox != next.outbox) return false;
    if (previous.phase == Phase::commit_intent && next.phase == Phase::active)
        return next.operation_intent == Intent::none && previous.handoff && !next.handoff &&
            b.retirement_id.empty() && previous.handoff->payload()->destination == previous.original_c2;
    if (previous.phase == Phase::active && next.phase == Phase::drain_intent)
        return next.operation_intent == Intent::switch_ && !previous.handoff && next.handoff &&
            !b.retirement_id.empty() && next.handoff->payload()->source == previous.original_c2;
    return false;
}

bool outbox_progresses(const ZoneLifecycleOutboxSnapshot& previous, const ZoneLifecycleOutboxSnapshot& next) {
    if (next.last_issued_sequence < previous.last_issued_sequence ||
        next.last_acknowledged_sequence < previous.last_acknowledged_sequence ||
        next.seal_state < previous.seal_state) return false;
    if (previous.seal_state == Seal::sealed)
        return next.last_issued_sequence == previous.last_issued_sequence &&
            next.final_sequence == previous.final_sequence;
    return true;
}

bool permit_progresses(const ZoneLifecycleAuthorityRecord& previous, const ZoneLifecycleAuthorityRecord& next) {
    const auto a = previous.permit_phase;
    const auto b = next.permit_phase;
    if (a == b) return previous.latest_permit == next.latest_permit;
    if ((a == Permit::none || a == Permit::released) && b == Permit::grant_intent) {
        if (next.role != Role::main || next.phase != Phase::active || next.recovery_action != Action::none) return false;
        if (a == Permit::none) return true;
        return previous.latest_permit->permit_id != next.latest_permit->permit_id &&
            next.latest_permit->is_strictly_subsequent_to(*previous.latest_permit);
    }
    if (previous.latest_permit != next.latest_permit) return false;
    if (a == Permit::grant_intent && b == Permit::release_intent)
        return next.recovery_action == Action::recovery_close && !next.correlations.recovery_id.empty();
    return (a == Permit::grant_intent && b == Permit::granted) ||
        (a == Permit::granted && b == Permit::release_intent) ||
        (a == Permit::release_intent && b == Permit::released);
}

struct Reader : wire::Reader {
    template<class T>
    T get() {
        T value{};
        require(integer(value), Error::invalid_data);
        return value;
    }

    std::string_view take(std::size_t count) {
        require(count <= bytes.size(), Error::invalid_data);
        auto result = bytes.substr(0, count);
        bytes.remove_prefix(count);
        return result;
    }

    bool presence() {
        const auto value = get<std::uint8_t>();
        require(value <= 1, Error::invalid_data);
        return value != 0;
    }

    std::string read_text() {
        const auto size = get<std::uint32_t>();
        require(size >= 1 && size <= maximum_text_bytes, Error::invalid_data);
        const auto value = take(size);
        require(wire::utf8(value), Error::decoder_fallback);
        require(wire::utf8(value, true));
        return std::string(value);
    }

    std::string guid() {
        const auto raw = take(16);
        require(raw.find_first_not_of('\0') != raw.npos, Error::invalid_data);
        std::string result;
        result.reserve(36);
        for (std::size_t i = 0; i < guid_order.size(); ++i) {
            if (i == 4 || i == 6 || i == 8 || i == 10) result += '-';
            result += wire::hex(raw.substr(guid_order[i], 1));
        }
        return result;
    }

    std::string optional_guid() { return presence() ? guid() : std::string{}; }
    std::string hash(bool upper) { return wire::hex(take(32), upper); }

    ZoneLifecyclePlacementIdentity identity() {
        ZoneLifecyclePlacementIdentity result{read_text(), get<std::int64_t>(), read_text(), get<std::int64_t>(), guid()};
        validate_identity(result);
        return result;
    }

    ZoneLifecycleFullC2 c2() {
        ZoneLifecycleFullC2 value;
        value.protocol_version = get<std::int32_t>();
        value.session_id = read_text();
        value.user_id = read_text();
        value.auth_session_id = guid();
        value.session_epoch = get<std::int64_t>();
        value.consumer_epoch = get<std::int64_t>();
        value.consumer_claim_id = guid();
        value.gateway_instance_id = read_text();
        value.routing_owner_fencing_token = get<std::int64_t>();
        value.placement_id = guid();
        value.zone_id = read_text();
        value.zone_name = read_text();
        value.zone_generation = get<std::int64_t>();
        value.admission_attempt_id = guid();
        const auto purpose = get<std::uint8_t>();
        value.transfer_id = optional_guid();
        require((purpose == 1 && value.transfer_id.empty()) || (purpose == 2 && !value.transfer_id.empty()),
            Error::invalid_data);
        value.admission_purpose = purpose == 1 ? "Initial" : "Transfer";
        validate_c2(value);
        return value;
    }
};

struct Writer : wire::Writer {
    void raw_hex(std::string_view value) {
        for (std::size_t offset = 0; offset < value.size(); offset += 2)
            bytes.push_back(hex_byte(value.substr(offset, 2)));
    }

    void guid(std::string_view value) {
        constexpr std::array<std::size_t, 16> starts{0, 2, 4, 6, 9, 11, 14, 16, 19, 21, 24, 26, 28, 30, 32, 34};
        for (auto i : guid_order) bytes.push_back(hex_byte(value.substr(starts[i], 2)));
    }

    void presence(bool value) { integer(static_cast<std::uint8_t>(value)); }
    void optional_guid(std::string_view value) {
        presence(!value.empty());
        if (!value.empty()) guid(value);
    }

    void identity(const ZoneLifecyclePlacementIdentity& id, bool storage = false) {
        text(id.zone_id);
        integer(id.zone_generation);
        text(id.user_id);
        integer(id.session_epoch);
        if (storage) text(id.placement_id);
        else guid(id.placement_id);
    }

    void c2(const ZoneLifecycleFullC2& value) {
        integer(value.protocol_version);
        text(value.session_id);
        text(value.user_id);
        guid(value.auth_session_id);
        integer(value.session_epoch);
        integer(value.consumer_epoch);
        guid(value.consumer_claim_id);
        text(value.gateway_instance_id);
        integer(value.routing_owner_fencing_token);
        guid(value.placement_id);
        text(value.zone_id);
        text(value.zone_name);
        integer(value.zone_generation);
        guid(value.admission_attempt_id);
        integer<std::uint8_t>(value.admission_purpose == "Initial" ? 1 : 2);
        optional_guid(value.transfer_id);
    }

private:
    static char hex_byte(std::string_view text) {
        unsigned value{};
        std::from_chars(text.data(), text.data() + text.size(), value, 16);
        return static_cast<char>(value);
    }
};

ZoneLifecycleAuthorityRecord read_authority(Reader& r) {
    require(r.get<std::int32_t>() == version, Error::version);
    ZoneLifecycleAuthorityRecord result;
    result.generation = r.get<std::int64_t>();
    result.role = static_cast<Role>(r.get<std::uint8_t>());
    result.phase = static_cast<Phase>(r.get<std::uint8_t>());
    result.permit_phase = static_cast<Permit>(r.get<std::uint8_t>());
    result.operation_intent = static_cast<Intent>(r.get<std::uint8_t>());
    result.recovery_action = static_cast<Action>(r.get<std::uint8_t>());
    result.original_c2 = r.c2();
    result.original_lease = {r.identity(), static_cast<ZoneLifecycleLeaseMode>(r.get<std::uint8_t>()),
        r.get<std::int64_t>()};
    validate_lease(result.original_lease);
    result.outbox = {r.identity(), static_cast<Seal>(r.get<std::uint8_t>()), r.get<std::int64_t>(),
        r.get<std::int64_t>(), r.get<std::int64_t>()};
    validate_outbox(result.outbox);
    result.correlations = {r.optional_guid(), r.optional_guid(), r.optional_guid(), r.optional_guid(),
        r.presence() ? r.hash(false) : std::string{}};
    validate_correlations(result.correlations);
    if (r.presence()) {
        auto operation_id = r.guid();
        const auto reason = static_cast<Reason>(r.get<std::uint8_t>());
        require(defined(reason, Reason::cancel_prepared), Error::invalid_data);
        result.receipt = ZoneLifecycleRetirementReceipt{std::move(operation_id), reason, r.get<std::int64_t>(), r.guid()};
        validate_receipt(*result.receipt);
    }
    if (r.presence()) {
        ZoneLifecycleGatherPermit permit{r.c2(), r.guid(), r.get<std::int64_t>(), r.get<std::int64_t>(), "Gather", {}, 0};
        require(r.get<std::uint8_t>() == 1, Error::invalid_data);
        permit.command_input_hash = r.hash(true);
        permit.frozen_request_byte_count = r.get<std::int32_t>();
        validate_permit(permit);
        result.latest_permit = std::move(permit);
    }
    std::optional<ZoneTransferHandoff> payload;
    if (r.presence()) {
        const auto size = r.get<std::uint32_t>();
        require(size >= 1 && size <= maximum_handoff_bytes, Error::invalid_data);
        result.handoff = ZoneLifecycleSignedHandoff{std::string(r.take(size)), r.hash(false)};
        payload = validate_signed_handoff(*result.handoff);
    }
    require(r.bytes.empty(), Error::trailing_bytes);
    require(result.generation > 0, Error::argument_out_of_range);
    validate_bindings(result, payload);
    return result;
}

void write_authority(Writer& w, const ZoneLifecycleAuthorityRecord& r) {
    w.integer(version);
    w.integer(r.generation);
    for (auto tag : {static_cast<std::uint8_t>(r.role), static_cast<std::uint8_t>(r.phase),
             static_cast<std::uint8_t>(r.permit_phase), static_cast<std::uint8_t>(r.operation_intent),
             static_cast<std::uint8_t>(r.recovery_action)})
        w.integer(tag);
    w.c2(r.original_c2);
    w.identity(r.original_lease.identity);
    w.integer(static_cast<std::uint8_t>(r.original_lease.mode));
    w.integer(r.original_lease.fencing_token);
    w.identity(r.outbox.identity);
    w.integer(static_cast<std::uint8_t>(r.outbox.seal_state));
    w.integer(r.outbox.last_issued_sequence);
    w.integer(r.outbox.last_acknowledged_sequence);
    w.integer(r.outbox.final_sequence);
    const auto& c = r.correlations;
    for (const auto* id : {&c.recovery_id, &c.retirement_id, &c.transfer_id, &c.handoff_id}) w.optional_guid(*id);
    w.presence(c.has_transfer());
    if (c.has_transfer()) w.raw_hex(c.handoff_payload_hash);
    w.presence(r.receipt.has_value());
    if (r.receipt) {
        w.guid(r.receipt->operation_id);
        w.integer(static_cast<std::uint8_t>(r.receipt->reason));
        w.integer(r.receipt->final_sequence);
        w.guid(r.receipt->receipt_id);
    }
    w.presence(r.latest_permit.has_value());
    if (r.latest_permit) {
        const auto& p = *r.latest_permit;
        w.c2(p.original_c2);
        w.guid(p.permit_id);
        w.integer(p.command_epoch);
        w.integer(p.sequence);
        w.integer<std::uint8_t>(1);
        w.raw_hex(p.command_input_hash);
        w.integer(p.frozen_request_byte_count);
    }
    w.presence(r.handoff.has_value());
    if (r.handoff) {
        w.text(r.handoff->canonical_bytes);
        w.raw_hex(r.handoff->mac);
    }
}

std::optional<std::string> encode_identity(const ZoneLifecyclePlacementIdentity& id, bool storage) {
    try {
        validate_identity(id);
        Writer writer;
        writer.identity(id, storage);
        return std::move(writer.bytes);
    } catch (Error) {
        return std::nullopt;
    }
}
}

ZoneLifecyclePlacementIdentity lifecycle_placement_identity(const ZoneLifecycleFullC2& c2) {
    return {c2.zone_id, c2.zone_generation, c2.user_id, c2.session_epoch, c2.placement_id};
}

bool ZoneLifecycleGatherPermit::is_strictly_subsequent_to(const ZoneLifecycleGatherPermit& previous) const {
    return std::tie(command_epoch, sequence) > std::tie(previous.command_epoch, previous.sequence);
}

std::optional<ZoneTransferHandoff> ZoneLifecycleSignedHandoff::payload() const {
    if (canonical_bytes.empty() || canonical_bytes.size() > maximum_handoff_bytes) return std::nullopt;
    return decode_handoff_base64(common::base64_encode(canonical_bytes));
}

std::optional<std::string> ZoneLifecycleSignedHandoff::payload_hash() const {
    return wire::sha256(canonical_bytes);
}

ZoneLifecycleAuthorityError ZoneLifecycleAuthorityValidator::validate_record(const ZoneLifecycleAuthorityRecord& r) {
    try {
        require(r.generation > 0, Error::argument_out_of_range);
        validate_c2(r.original_c2);
        validate_identity(r.original_lease.identity);
        validate_lease(r.original_lease);
        validate_identity(r.outbox.identity);
        validate_outbox(r.outbox);
        validate_correlations(r.correlations);
        if (r.receipt) validate_receipt(*r.receipt);
        if (r.latest_permit) {
            validate_c2(r.latest_permit->original_c2);
            validate_permit(*r.latest_permit);
        }
        validate_bindings(r, r.handoff ? validate_signed_handoff(*r.handoff) : std::nullopt);
        return Error::none;
    } catch (Error error) {
        return error;
    }
}

bool ZoneLifecycleAuthorityValidator::is_legal_descendant(const ZoneLifecycleAuthorityRecord& previous,
    const ZoneLifecycleAuthorityRecord& next) {
    if (next.generation <= previous.generation || validate_record(next) != Error::none ||
        validate_record(previous) != Error::none) return false;
    if (previous.original_c2 != next.original_c2 || previous.original_lease != next.original_lease ||
        previous.outbox.identity != next.outbox.identity || previous.phase == Phase::confirmed) return false;
    if (!role_phase_progresses(previous, next) || !action_progresses(previous.recovery_action, next.recovery_action) ||
        !intent_progresses(previous.operation_intent, next.operation_intent) ||
        !correlations_progress(previous, next) || (previous.receipt && previous.receipt != next.receipt) ||
        !outbox_progresses(previous.outbox, next.outbox) || !permit_progresses(previous, next)) return false;
    return previous.role != next.role || previous.phase != next.phase || previous.permit_phase != next.permit_phase ||
        previous.operation_intent != next.operation_intent || previous.recovery_action != next.recovery_action ||
        previous.correlations != next.correlations || previous.receipt != next.receipt ||
        previous.latest_permit != next.latest_permit || previous.outbox != next.outbox;
}

ZoneLifecycleAuthorityError ZoneLifecycleAuthorityCodec::validate_record(const ZoneLifecycleAuthorityRecord& record) {
    return ZoneLifecycleAuthorityValidator::validate_record(record);
}

std::optional<std::string> ZoneLifecycleAuthorityCodec::encode(const ZoneLifecycleAuthorityRecord& record, Error* error) {
    auto status = validate_record(record);
    if (error) *error = status;
    if (status != Error::none) return std::nullopt;
    Writer writer;
    write_authority(writer, record);
    if (writer.bytes.size() <= maximum_encoded_authority_record_bytes) return std::move(writer.bytes);
    if (error) *error = Error::size;
    return std::nullopt;
}

std::optional<ZoneLifecycleAuthorityRecord> ZoneLifecycleAuthorityCodec::decode(std::string_view bytes, Error* error) {
    try {
        require(!bytes.empty() && bytes.size() <= maximum_encoded_authority_record_bytes, Error::size);
        Reader reader{{bytes}};
        auto result = read_authority(reader);
        if (error) *error = Error::none;
        return result;
    } catch (Error status) {
        if (error) *error = status;
        return std::nullopt;
    }
}

std::optional<std::string> ZoneLifecycleAuthorityCodec::encode_identity(const ZoneLifecyclePlacementIdentity& identity) {
    return gameshared::encode_identity(identity, false);
}

std::optional<std::string> ZoneLifecycleAuthorityCodec::encode_storage_identity(const ZoneLifecyclePlacementIdentity& identity) {
    return gameshared::encode_identity(identity, true);
}

}
