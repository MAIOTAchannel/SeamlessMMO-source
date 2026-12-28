#include <seamless/gameshared/zone_transfer.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/gameshared/lifecycle_recovery.hpp>
#include "wire.hpp"
#include <algorithm>
#include <stdexcept>
#include <unordered_set>

namespace seamless::gameshared {
namespace {
constexpr std::string_view handoff_domain = "zone-transfer-skill-handoff-v1";
constexpr std::int32_t handoff_version = 1;

bool valid_text(std::string_view value) {
    return value.size() <= 128 && wire::utf8(value, true);
}

std::string_view validate_identity(const ZoneTransferIdentity& identity) {
    if (!wire::guid(identity.handoff_id) || !wire::guid(identity.transfer_id))
        return "InvalidHandoffIdentity";
    const auto& src = identity.source;
    const auto& dst = identity.destination;
    if (!valid_admission_tuple(src) || !valid_admission_tuple(dst)) return "InvalidAdmissionTuple";
    if (dst.admission_purpose != "Transfer" || dst.transfer_id != identity.transfer_id)
        return "InvalidPreparedDestination";
    if (src.session_id != dst.session_id || src.user_id != dst.user_id ||
        src.auth_session_id != dst.auth_session_id || src.session_epoch != dst.session_epoch ||
        src.consumer_epoch != dst.consumer_epoch || src.consumer_claim_id != dst.consumer_claim_id ||
        src.gateway_instance_id != dst.gateway_instance_id ||
        src.routing_owner_fencing_token != dst.routing_owner_fencing_token)
        return "MismatchedBinding";
    if (src.placement_id == dst.placement_id) return "SamePlacement";
    return {};
}

void write_tuple(wire::Writer& writer, const ZoneTransferAdmissionTuple& value) {
    writer.integer(value.protocol_version);
    writer.text(value.session_id);
    writer.text(value.user_id);
    writer.text(value.auth_session_id);
    writer.integer(value.session_epoch);
    writer.integer(value.consumer_epoch);
    writer.text(value.consumer_claim_id);
    writer.text(value.gateway_instance_id);
    writer.integer(value.routing_owner_fencing_token);
    writer.text(value.placement_id);
    writer.text(value.zone_id);
    writer.text(value.zone_name);
    writer.integer(value.zone_generation);
    writer.text(value.admission_attempt_id);
    writer.text(value.admission_purpose);
    writer.text(value.transfer_id);
}

bool read_tuple(wire::Reader& reader, ZoneTransferAdmissionTuple& value) {
    return
        reader.integer(value.protocol_version) &&
        reader.text(value.session_id, 1024) &&
        reader.text(value.user_id, 1024) &&
        reader.text(value.auth_session_id, 1024) &&
        reader.integer(value.session_epoch) &&
        reader.integer(value.consumer_epoch) &&
        reader.text(value.consumer_claim_id, 1024) &&
        reader.text(value.gateway_instance_id, 1024) &&
        reader.integer(value.routing_owner_fencing_token) &&
        reader.text(value.placement_id, 1024) &&
        reader.text(value.zone_id, 1024) &&
        reader.text(value.zone_name, 1024) &&
        reader.integer(value.zone_generation) &&
        reader.text(value.admission_attempt_id, 1024) &&
        reader.text(value.admission_purpose, 1024) &&
        reader.text(value.transfer_id, 1024);
}

std::optional<std::string> hmac(std::string_view key, std::string_view bytes) {
    auto digest = common::hmac_sha256(key, bytes);
    if (!digest) return std::nullopt;
    return wire::hex(*digest);
}
}

std::optional<std::string> lifecycle_original_authority_hash(const ZoneTransferAdmissionTuple& tuple) {
    for (auto field : {&tuple.session_id, &tuple.user_id, &tuple.auth_session_id, &tuple.consumer_claim_id,
                       &tuple.gateway_instance_id, &tuple.placement_id, &tuple.zone_id, &tuple.zone_name,
                       &tuple.admission_attempt_id, &tuple.admission_purpose, &tuple.transfer_id})
        if (!wire::can_write(*field)) return std::nullopt;
    wire::Writer writer;
    writer.text("lifecycle-recovery-original-authority-v1");
    write_tuple(writer, tuple);
    return wire::sha256(writer.bytes);
}

std::optional<std::string> lifecycle_original_authority_key(const ZoneTransferAdmissionTuple& tuple) {
    auto hash = lifecycle_original_authority_hash(tuple);
    if (!hash) return std::nullopt;
    return std::string(lifecycle_original_key_prefix) + *hash;
}

bool valid_admission_tuple(const ZoneTransferAdmissionTuple& t) {
    return t.protocol_version == zone_control_protocol_version && valid_text(t.session_id) && valid_text(t.user_id) &&
        wire::guid(t.auth_session_id) && t.session_epoch > 0 && t.consumer_epoch > 0 &&
        wire::guid(t.consumer_claim_id) && valid_text(t.gateway_instance_id) &&
        t.routing_owner_fencing_token > 0 && wire::guid(t.placement_id) &&
        (wire::guid(t.zone_id) || wire::guid(t.zone_id, true)) && valid_text(t.zone_name) &&
        t.zone_generation > 0 && wire::guid(t.admission_attempt_id) &&
        valid_zone_control_admission_purpose(t.admission_purpose, t.transfer_id);
}

std::optional<TransferSkillCatalogSnapshot> TransferSkillCatalogSnapshot::create(
    std::span<const TransferSkillCatalogEntry> entries, std::size_t maximum_entries,
    std::size_t maximum_id_bytes) {
    if (maximum_entries == 0 || maximum_entries > 256 ||
        maximum_id_bytes == 0 || maximum_id_bytes > 128) return std::nullopt;
    std::unordered_set<std::string_view> seen;
    for (const auto& entry : entries) {
        if (!valid_text(entry.skill_id) || entry.skill_id.size() > maximum_id_bytes ||
            entry.maximum_cooldown_milliseconds < 0 ||
            entry.maximum_cooldown_milliseconds > gameshared::maximum_cooldown_milliseconds ||
            !seen.insert(entry.skill_id).second) return std::nullopt;
    }
    TransferSkillCatalogSnapshot catalog;
    catalog.maximum_entries_ = std::min(maximum_entries, entries.size());
    catalog.maximum_id_bytes_ = maximum_id_bytes;
    catalog.entries_.assign(entries.begin(), entries.end());
    return catalog;
}

std::optional<std::int64_t> TransferSkillCatalogSnapshot::maximum_cooldown(std::string_view id) const {
    const auto found = std::ranges::find(entries_, id, &TransferSkillCatalogEntry::skill_id);
    if (found == entries_.end()) return std::nullopt;
    return found->maximum_cooldown_milliseconds;
}

std::string_view validate_handoff(const ZoneTransferHandoff& payload) {
    if (auto reason = validate_identity(payload); !reason.empty()) return reason;
    if (payload.cooldowns.size() > 256) return "CooldownCount";
    std::u16string previous;
    for (const auto& cooldown : payload.cooldowns) {
        if (!valid_text(cooldown.skill_id) || cooldown.remaining_milliseconds < 0 ||
            cooldown.remaining_milliseconds > maximum_cooldown_milliseconds) return "InvalidCooldown";
        auto id = wire::utf16(cooldown.skill_id);
        if (previous >= id) return "UnorderedCooldowns";
        previous = std::move(id);
    }
    return {};
}

std::string_view validate_handoff(const ZoneTransferHandoff& payload, const TransferSkillCatalogSnapshot* catalog) {
    if (auto reason = validate_handoff(payload); !reason.empty()) return reason;
    if (!catalog) return "MissingSkillCatalog";
    if (payload.cooldowns.size() > catalog->maximum_entries()) return "CatalogCooldownCount";
    for (const auto& cooldown : payload.cooldowns) {
        auto maximum = catalog->maximum_cooldown(cooldown.skill_id);
        if (cooldown.skill_id.size() > catalog->maximum_id_bytes() ||
            !maximum || cooldown.remaining_milliseconds > *maximum) return "CatalogCooldown";
    }
    return {};
}

std::optional<std::string> handoff_bytes(const ZoneTransferHandoff& payload) {
    if (!validate_handoff(payload).empty()) return std::nullopt;
    wire::Writer writer;
    writer.text(handoff_domain);
    writer.integer(handoff_version);
    writer.text(payload.handoff_id);
    writer.text(payload.transfer_id);
    write_tuple(writer, payload.source);
    write_tuple(writer, payload.destination);
    writer.integer(static_cast<std::int32_t>(payload.cooldowns.size()));
    for (const auto& cooldown : payload.cooldowns) {
        writer.text(cooldown.skill_id);
        writer.integer(cooldown.remaining_milliseconds);
    }
    return writer.bytes;
}

std::optional<std::string> encode_handoff_base64(const ZoneTransferHandoff& payload) {
    auto bytes = handoff_bytes(payload);
    if (!bytes) return std::nullopt;
    return common::base64_encode(*bytes);
}

std::optional<ZoneTransferHandoff> decode_handoff_base64(std::string_view encoded) {
    if (encoded.empty() || encoded.size() > maximum_handoff_encoded_length) return std::nullopt;
    auto bytes = common::base64_decode(encoded);
    if (!bytes || common::base64_encode(*bytes) != encoded) return std::nullopt;
    wire::Reader reader{*bytes};
    std::string domain;
    std::int32_t version = 0;
    std::uint32_t count = 0;
    ZoneTransferHandoff payload;
    if (!reader.text(domain, 1024) || domain != handoff_domain ||
        !reader.integer(version) || version != handoff_version ||
        !reader.text(payload.handoff_id, 1024) || !reader.text(payload.transfer_id, 1024) ||
        !read_tuple(reader, payload.source) || !read_tuple(reader, payload.destination) ||
        !reader.integer(count) || count > 256) return std::nullopt;
    payload.cooldowns.resize(count);
    for (auto& cooldown : payload.cooldowns) {
        if (!reader.text(cooldown.skill_id, 1024) || !reader.integer(cooldown.remaining_milliseconds))
            return std::nullopt;
    }
    if (!reader.bytes.empty() || !validate_handoff(payload).empty()) return std::nullopt;
    return payload;
}

std::optional<std::string> handoff_hash(const ZoneTransferHandoff& payload) {
    auto bytes = handoff_bytes(payload);
    return bytes ? wire::sha256(*bytes) : std::nullopt;
}

ZoneTransferSkillHandoffImportLedger::ZoneTransferSkillHandoffImportLedger(
    std::int32_t maximum_entries, TransferSkillCatalogSnapshot catalog)
    : maximum_entries_(static_cast<std::size_t>(maximum_entries)), catalog_(std::move(catalog)) {
    if (maximum_entries <= 0) throw std::invalid_argument("maximumEntries");
}

std::optional<std::string> ZoneTransferSkillHandoffImportLedger::try_import(const ZoneTransferHandoff& payload,
    std::string_view payload_hash, std::string_view authenticated_gateway_instance_id,
    const ZoneTransferAdmissionTuple& prepared_destination, std::int64_t now_monotonic_milliseconds) {
    if (!validate_handoff(payload, &catalog_).empty() || handoff_hash(payload) != payload_hash ||
        payload.destination.gateway_instance_id != authenticated_gateway_instance_id ||
        payload.destination != prepared_destination || now_monotonic_milliseconds < 0) return std::nullopt;
    if (const auto existing = entries_.find(payload.handoff_id); existing != entries_.end()) {
        if (existing->second.payload_hash != payload_hash) return std::nullopt;
        return existing->second.acknowledgement;
    }
    if (entries_.size() >= maximum_entries_) return std::nullopt;
    auto encoded = encode_handoff_base64(payload);
    if (!encoded) return std::nullopt;
    encoded->append(".").append(payload_hash);
    entries_.emplace(payload.handoff_id, Entry{payload, std::string(payload_hash), *encoded, now_monotonic_milliseconds});
    return encoded;
}

std::optional<ZoneTransferSkillHandoffImportLedger::Activation> ZoneTransferSkillHandoffImportLedger::try_get_for_activation(
    std::string_view handoff_id, std::string_view payload_hash, const ZoneTransferAdmissionTuple& destination,
    std::int64_t now_monotonic_milliseconds) const {
    const auto entry = entries_.find(handoff_id);
    if (entry == entries_.end() || entry->second.payload_hash != payload_hash ||
        entry->second.payload.destination != destination ||
        now_monotonic_milliseconds < entry->second.imported_monotonic_milliseconds) return std::nullopt;
    return Activation{entry->second.payload.cooldowns, entry->second.imported_monotonic_milliseconds};
}

bool ZoneTransferSkillHandoffImportLedger::try_abort(std::string_view handoff_id, std::string_view payload_hash,
    const ZoneTransferAdmissionTuple& destination) {
    const auto entry = entries_.find(handoff_id);
    if (entry == entries_.end() || entry->second.payload_hash != payload_hash || entry->second.payload.destination != destination)
        return false;
    entries_.erase(entry);
    return true;
}

bool ZoneTransferSkillHandoffImportLedger::try_release_retired_destination(const ZoneTransferAdmissionTuple& destination) {
    auto match = entries_.end();
    for (auto entry = entries_.begin(); entry != entries_.end(); ++entry) {
        if (entry->second.payload.destination != destination) continue;
        if (match != entries_.end()) return false;
        match = entry;
    }
    if (match == entries_.end() || handoff_hash(match->second.payload) != match->second.payload_hash) return false;
    entries_.erase(match);
    return true;
}

std::optional<std::string> decode_handoff_secret(std::string_view encoded) {
    if (encoded.size() != 44 || encoded.back() != '=') return std::nullopt;
    auto key = common::base64_decode(encoded);
    if (!key || key->size() != 32 || common::base64_encode(*key) != encoded ||
        key->find_first_not_of('\0') == std::string::npos) return std::nullopt;
    return key;
}

bool valid_remote_handoff_secret(std::string_view encoded, std::span<const std::string_view> existing) {
    auto key = decode_handoff_secret(encoded);
    if (!key) return false;
    // Public test/default inputs forbidden by ZoneTransferHandoffSecret.
    for (auto value : {"01234567890123456789012345678901", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                       "11111111111111111111111111111111", "change-me-change-me-change-me-12"})
        if (common::fixed_time_equal(*key, value)) return false;
    for (auto value : existing) {
        auto decoded = decode_handoff_secret(value);
        if (common::fixed_time_equal(encoded, value) || common::fixed_time_equal(*key, value) ||
            (decoded && common::fixed_time_equal(*key, *decoded))) return false;
    }
    return true;
}

std::optional<std::string> sign_handoff(const ZoneTransferHandoff& payload, std::string_view key) {
    auto bytes = handoff_bytes(payload);
    return bytes ? hmac(key, *bytes) : std::nullopt;
}

bool verify_handoff(const ZoneTransferHandoff& payload, std::string_view mac, std::string_view key) {
    if (!wire::lower_hex(mac, 64)) return false;
    auto expected = sign_handoff(payload, key);
    return expected && common::fixed_time_equal(*expected, mac);
}

namespace {
struct DirectionKind {
    std::string_view direction;
    std::string_view kind;
};

std::optional<DirectionKind> direction_kind(OrchestrationKind kind) {
    switch (kind) {
        case OrchestrationKind::drain_begin: return DirectionKind{"GatewayToSource", "DrainBegin"};
        case OrchestrationKind::drain_ready: return DirectionKind{"SourceToGateway", "DrainReady"};
        case OrchestrationKind::drain_abort: return DirectionKind{"GatewayToSource", "DrainAbort"};
        case OrchestrationKind::drain_abort_ack: return DirectionKind{"SourceToGateway", "DrainAbortAck"};
        case OrchestrationKind::commit: return DirectionKind{"GatewayToDestination", "Commit"};
        case OrchestrationKind::activated: return DirectionKind{"DestinationToGateway", "Activated"};
        case OrchestrationKind::retirement_applied: return DirectionKind{"SourceToGateway", "RetirementApplied"};
        case OrchestrationKind::retirement_applied_receipt: return DirectionKind{"GatewayToSource", "RetirementAppliedReceipt"};
    }
    return std::nullopt;
}

bool valid_orchestration_fields(const OrchestrationRequest& r) {
    const auto digest = [](const auto& text) { return !text || wire::lower_hex(*text, 64); };
    return (!r.final_event_sequence || *r.final_event_sequence >= 0) &&
        digest(r.switch_input_hash) && digest(r.handoff_mac) &&
        (!r.outcome || *r.outcome == "Aborted") &&
        (!r.handoff_payload_base64 || (wire::utf8(*r.handoff_payload_base64) &&
            !r.handoff_payload_base64->empty() &&
            wire::utf16(*r.handoff_payload_base64).size() <= maximum_handoff_encoded_length)) &&
        std::ranges::all_of(std::initializer_list{&r.receipt_id, &r.retirement_id, &r.source_retire_receipt_id, &r.applied_id},
            [](auto id) { return !*id || wire::guid(**id); });
}

bool valid_kind_shape(const OrchestrationRequest& r) {
    const bool final = r.final_event_sequence.has_value();
    const bool hash = r.switch_input_hash.has_value();
    const bool receipt = r.receipt_id.has_value();
    const bool outcome = r.outcome.has_value();
    const bool retirement = r.retirement_id.has_value();
    const bool retired = r.source_retire_receipt_id.has_value();
    const bool applied = r.applied_id.has_value();
    const bool payload = r.handoff_payload_base64.has_value();
    const bool mac = r.handoff_mac.has_value();

    switch (r.kind) {
        case OrchestrationKind::drain_begin:
            return retirement && payload && mac && !(final || hash || receipt || outcome || retired || applied);
        case OrchestrationKind::drain_ready:
            return final && !(hash || receipt || outcome || retirement || retired || applied || payload || mac);
        case OrchestrationKind::drain_abort:
            return !(final || hash || receipt || outcome || retirement || retired || applied || payload || mac);
        case OrchestrationKind::drain_abort_ack:
            return receipt && outcome && !(final || hash || retirement || retired || applied || payload || mac);
        case OrchestrationKind::commit:
            return final && hash && !(receipt || outcome || retirement || retired || applied || payload || mac);
        case OrchestrationKind::activated:
            return final && hash && receipt && !(outcome || retirement || retired || applied || payload || mac);
        case OrchestrationKind::retirement_applied:
        case OrchestrationKind::retirement_applied_receipt:
            return final && retirement && retired && applied && !(hash || receipt || outcome || payload || mac);
    }
    return false;
}

bool valid_drain_begin_artifact(const OrchestrationRequest& r, std::string_view key) {
    const auto payload = decode_handoff_base64(*r.handoff_payload_base64);
    if (!payload || payload->handoff_id != r.identity.handoff_id ||
        payload->transfer_id != r.identity.transfer_id || payload->source != r.identity.source ||
        payload->destination != r.identity.destination) return false;
    return handoff_hash(*payload) == r.handoff_payload_hash && verify_handoff(*payload, *r.handoff_mac, key);
}
}

bool valid_orchestration_identity(const OrchestrationRequest& request) {
    return request.protocol_version == 2 && wire::lower_hex(request.handoff_payload_hash, 64) &&
        validate_identity(request.identity).empty();
}

std::optional<std::string> orchestration_bytes(const OrchestrationRequest& r) {
    auto domain = direction_kind(r.kind);
    if (!domain || !valid_orchestration_identity(r) || !valid_orchestration_fields(r))
        return std::nullopt;
    wire::Writer writer;
    writer.text("seamless-zone-transfer-orchestration-v1");
    writer.integer(std::int32_t{1});
    writer.integer(r.protocol_version);
    writer.text(domain->direction);
    writer.text(domain->kind);
    writer.text(r.identity.handoff_id);
    writer.text(r.identity.transfer_id);
    writer.text(r.handoff_payload_hash);
    write_tuple(writer, r.identity.source);
    write_tuple(writer, r.identity.destination);
    if (r.final_event_sequence) writer.integer(*r.final_event_sequence);
    for (auto field : {&r.switch_input_hash, &r.receipt_id, &r.outcome, &r.retirement_id, &r.source_retire_receipt_id, &r.applied_id, &r.handoff_payload_base64, &r.handoff_mac})
        if (*field) writer.text(**field);
    return writer.bytes;
}

std::optional<std::string> sign_orchestration(const OrchestrationRequest& r, std::string_view key) {
    if (key.size() != 32 || !valid_kind_shape(r)) return std::nullopt;
    if (r.kind == OrchestrationKind::drain_begin && !valid_drain_begin_artifact(r, key))
        return std::nullopt;
    auto bytes = orchestration_bytes(r);
    return bytes ? hmac(key, *bytes) : std::nullopt;
}

bool verify_orchestration(const OrchestrationRequest& r, std::string_view mac, std::string_view key) {
    if (key.size() != 32 || !wire::lower_hex(mac, 64) || !valid_kind_shape(r)) return false;
    auto bytes = orchestration_bytes(r);
    if (!bytes) return false;
    auto expected = hmac(key, *bytes);
    return expected && common::fixed_time_equal(*expected, mac) &&
        (r.kind != OrchestrationKind::drain_begin || valid_drain_begin_artifact(r, key));
}
}
