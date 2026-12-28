#include <seamless/gameshared/lifecycle_recovery.hpp>
#include "wire.hpp"

namespace seamless::gameshared {
bool valid_lifecycle_original_key(std::string_view key) {
    return key.starts_with(lifecycle_original_key_prefix) &&
        wire::lower_hex(key.substr(lifecycle_original_key_prefix.size()), 64);
}

bool canonical_recovery_base64(std::string_view encoded, std::int32_t maximum) {
    constexpr std::string_view alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    if (maximum <= 0 || encoded.empty() || encoded.size() % 4 != 0) return false;
    const std::size_t padding = encoded.ends_with("==") ? 2 : encoded.ends_with('=') ? 1 : 0;
    auto field = encoded.substr(0, encoded.size() - padding);
    if (encoded.size() / 4 * 3 - padding > static_cast<std::size_t>(maximum) ||
        field.find_first_not_of(alphabet) != field.npos) return false;
    const auto last = alphabet.find(field.back());
    return padding == 0 || (padding == 1 ? last % 4 == 0 : last % 16 == 0);
}

namespace {
constexpr int protocol_version = 2;
constexpr int maximum_text_utf8_bytes = 128;
constexpr std::size_t maximum_saved_event_bytes = 32 * 1024;
constexpr int maximum_gateway_serialized_utf8_bytes = 384;
constexpr int original_authority_key_characters = 95;
constexpr std::string_view active_classification = "Active";
constexpr std::string_view recorded_close_classification = "RecordedClose";
constexpr std::string_view recorded_switch_classification = "RecordedSwitchHistorical";
constexpr std::string_view recorded_prepared_cancel_classification = "RecordedPreparedCancel";
constexpr std::string_view completed_classification = "Completed";
constexpr std::string_view recovered_gather_classification = "RecoveredGather";
constexpr std::string_view recorded_gather_verdict = "Recorded";
constexpr std::string_view not_recorded_gather_verdict = "NotRecorded";

bool canonical_guid(std::string_view value) { return wire::guid(value); }
bool canonical_n(std::string_view value) { return wire::guid(value, true); }
bool canonical_zone_manager_id(std::string_view value) { return canonical_guid(value) || canonical_n(value); }
bool lower_sha256(std::string_view value) { return wire::lower_hex(value, 64); }
bool upper_sha256(std::string_view value) {
    return value.size() == 64 && value.find_first_not_of("0123456789ABCDEF") == value.npos;
}
bool base64_url43(std::string_view value) {
    return value.size() == 43 && value.find_first_not_of(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_") == value.npos;
}
bool text(std::string_view value, std::size_t maximum) {
    return value.size() <= maximum && wire::utf8(value, true);
}
bool valid_gateway(std::string_view value) {
    return text(value, 512) && wire::utf16(value).size() <= 128;
}

bool claim(std::string_view user, std::string_view recovery_id, std::string_view key, std::string_view original_hash,
    std::string_view gateway, std::int64_t owner_fence, std::int64_t recovery_epoch, std::int64_t claim_version, std::int64_t sidecar_generation,
    std::string_view sidecar_hash, std::string_view main_phase, std::string_view permit_phase, std::string_view role, std::string_view intent,
    std::string_view action, std::string_view correlation_id, std::string_view authority) {
    return text(user, maximum_text_utf8_bytes) && canonical_guid(recovery_id) && valid_lifecycle_original_key(key) &&
    lower_sha256(original_hash) && valid_gateway(gateway) && owner_fence > 0 && recovery_epoch > 0 &&
    claim_version > 0 && sidecar_generation > 0 && lower_sha256(sidecar_hash) &&
    text(main_phase, maximum_text_utf8_bytes) && text(permit_phase, maximum_text_utf8_bytes) &&
    text(role, maximum_text_utf8_bytes) && text(intent, maximum_text_utf8_bytes) &&
    text(action, maximum_text_utf8_bytes) &&
    (correlation_id.size() == 0 || canonical_guid(correlation_id)) && base64_url43(authority);
}

bool common(const auto& packet) {
    return packet.protocol_version == protocol_version && canonical_guid(packet.bootstrap_attempt_id) &&
    packet.proof_revision > 0 && packet.owner_binding_revision >= 0;
}

bool lease(std::string_view holder, std::string_view request, std::string_view zone, std::int64_t generation,
    std::string_view user, std::int64_t session_epoch, std::string_view placement, std::string_view mode,
    std::int64_t fence, std::int64_t expiry) {
    return canonical_n(holder) && canonical_n(request) && canonical_zone_manager_id(zone) && generation > 0 &&
    text(user, maximum_text_utf8_bytes) && session_epoch > 0 && canonical_guid(placement) &&
    mode == "Recovery" && fence > 0 && expiry > 0;
}

bool lease(const auto& packet) {
    return lease(packet.recovery_lease_holder_id,
    packet.recovery_lease_request_id, packet.recovery_lease_zone_id, packet.recovery_lease_runtime_generation,
    packet.recovery_lease_user_id, packet.recovery_lease_session_epoch, packet.recovery_lease_placement_id,
    packet.recovery_lease_mode, packet.recovery_lease_fencing_token, packet.recovery_lease_expires_unix_milliseconds);
}

bool outbox(const auto& packet)
{
    if (!canonical_zone_manager_id(packet.outbox_zone_id) || packet.outbox_runtime_generation <= 0 ||
        !text(packet.outbox_user_id, maximum_text_utf8_bytes) || packet.outbox_session_epoch <= 0 ||
        !canonical_guid(packet.outbox_placement_id) || packet.outbox_last_issued_sequence < 0 ||
        packet.outbox_last_acknowledged_sequence < 0 ||
        packet.outbox_last_acknowledged_sequence > packet.outbox_last_issued_sequence) return false;
    if (packet.outbox_seal_state == 1)
        return packet.outbox_last_issued_sequence == 0 && packet.outbox_last_acknowledged_sequence == 0 && packet.outbox_final_sequence == -1;
    if (packet.outbox_seal_state == 2) return packet.outbox_final_sequence == -1;
    return packet.outbox_seal_state == 3 && packet.outbox_final_sequence == packet.outbox_last_issued_sequence;
}

bool evidence_echo(const auto& packet)
{
    if (!valid_lifecycle_original_key(packet.original_authority_key) || !lower_sha256(packet.original_authority_sha256) ||
        !canonical_zone_manager_id(packet.zone_id) || !text(packet.zone_name, maximum_text_utf8_bytes) || packet.zone_generation <= 0 ||
        !lease(packet) || packet.recovery_lease_zone_id != packet.zone_id ||
        packet.recovery_lease_runtime_generation != packet.zone_generation ||
        packet.current_authority_generation <= 0 || !lower_sha256(packet.current_authority_sha256) ||
        !outbox(packet)) return false;
    if (packet.outbox_zone_id != packet.recovery_lease_zone_id ||
        packet.outbox_runtime_generation != packet.recovery_lease_runtime_generation ||
        packet.outbox_user_id != packet.recovery_lease_user_id ||
        packet.outbox_session_epoch != packet.recovery_lease_session_epoch ||
        packet.outbox_placement_id != packet.recovery_lease_placement_id) return false;
    if (!packet.has_previous_authority)
        return packet.previous_authority_generation == 0 && packet.previous_authority_sha256.empty();
    return packet.previous_authority_generation > 0 &&
        packet.previous_authority_generation < packet.current_authority_generation &&
        lower_sha256(packet.previous_authority_sha256);
}

bool is_prepared(const auto& packet, int maximum_authority_record_bytes) {
    return common(packet) && evidence_echo(packet) && canonical_recovery_base64(packet.current_authority_base64, maximum_authority_record_bytes) &&
    (packet.has_previous_authority ? canonical_recovery_base64(packet.previous_authority_base64, maximum_authority_record_bytes) : packet.previous_authority_base64.empty());
}

bool owner(std::string_view gateway, std::int64_t fence, std::string_view registration,
    std::int64_t attempt, std::int64_t host_generation) {
    return valid_gateway(gateway) && fence > 0 && canonical_guid(registration) && attempt > 0 && host_generation > 0;
}

bool is_bound(const auto& packet, int maximum_authority_record_bytes) {
    return packet.owner_binding_revision > 0 && is_prepared(packet, maximum_authority_record_bytes) &&
    canonical_guid(packet.recovery_id) && owner(packet.gateway_instance_id, packet.routing_owner_fencing_token,
        packet.zone_registration_reference, packet.zone_connection_attempt, packet.gateway_host_generation);
}

bool claim(const auto& packet) {
    return claim(packet.claim_user_id,
    packet.claim_recovery_id, packet.claim_original_authority_key, packet.claim_original_authority_sha256,
    packet.claim_gateway_instance_id, packet.claim_routing_owner_fencing_token, packet.claim_recovery_epoch,
    packet.claim_version, packet.claim_sidecar_generation, packet.claim_sidecar_sha256, packet.claim_main_phase,
    packet.claim_permit_phase, packet.claim_recovery_role, packet.claim_operation_intent,
    packet.claim_recovery_action, packet.claim_correlation_id, packet.claim_authority);
}

bool valid_consumer(const auto& packet) {
    return packet.has_current_ordinary_consumer &&
    packet.current_consumer_session_epoch > 0 && canonical_guid(packet.current_consumer_auth_session_id) &&
    packet.current_consumer_epoch > 0 && canonical_guid(packet.current_consumer_claim_id) &&
    valid_gateway(packet.current_consumer_gateway_instance_id) && packet.current_consumer_routing_owner_fencing_token > 0;
}

bool empty_consumer(const auto& packet) {
    return !packet.has_current_ordinary_consumer &&
    packet.current_consumer_session_epoch == 0 && packet.current_consumer_auth_session_id.empty() &&
    packet.current_consumer_epoch == 0 && packet.current_consumer_claim_id.empty() &&
    packet.current_consumer_gateway_instance_id.empty() && packet.current_consumer_routing_owner_fencing_token == 0;
}

bool empty_previous_claim(const auto& packet) {
    return packet.previous_recovery_epoch == 0 && packet.previous_claim_version == 0 &&
    packet.previous_sidecar_generation == 0 && packet.previous_sidecar_sha256.empty();
}

bool same_owner(const auto& packet) {
    return packet.claim_gateway_instance_id == packet.gateway_instance_id &&
    packet.claim_routing_owner_fencing_token == packet.routing_owner_fencing_token;
}

bool bound_claim(const auto& packet) {
    return claim(packet.claim_user_id,
    packet.claim_recovery_id, packet.claim_original_authority_key, packet.claim_original_authority_sha256,
    packet.claim_gateway_instance_id, packet.claim_routing_owner_fencing_token, packet.claim_recovery_epoch,
    packet.claim_version, packet.claim_sidecar_generation, packet.claim_sidecar_sha256, packet.claim_main_phase,
    packet.claim_permit_phase, packet.claim_recovery_role, packet.claim_operation_intent,
    packet.claim_recovery_action, packet.claim_correlation_id, packet.claim_authority) &&
    packet.claim_recovery_id == packet.recovery_id && packet.claim_user_id == packet.recovery_lease_user_id &&
    packet.claim_original_authority_key == packet.original_authority_key &&
    packet.claim_original_authority_sha256 == packet.original_authority_sha256;
}
bool is_bootstrap_hello(const auto& packet, int maximum_authority_record_bytes) {
    return packet.owner_binding_revision == 0 && is_prepared(packet, maximum_authority_record_bytes);
}

bool is_owner_binding_reply(const auto& packet)
{
    if (packet.protocol_version != protocol_version || !common(packet) ||
        !evidence_echo(packet) || !owner(packet.gateway_instance_id, packet.routing_owner_fencing_token,
            packet.zone_registration_reference, packet.zone_connection_attempt, packet.gateway_host_generation) ||
        !lower_sha256(packet.request_sha256)) return false;
    if (packet.binding_kind == static_cast<std::int32_t>(LifecycleRecoveryOwnerBindingKind::initial_hello))
        return packet.owner_binding_revision == 1 && empty_consumer(packet) && packet.recovery_id.empty();
    if (packet.binding_kind == static_cast<std::int32_t>(LifecycleRecoveryOwnerBindingKind::pre_claim_rebind))
        return packet.owner_binding_revision > 1 && canonical_guid(packet.recovery_id) && valid_consumer(packet);
    if (packet.binding_kind == static_cast<std::int32_t>(LifecycleRecoveryOwnerBindingKind::recovery_completed))
        return packet.owner_binding_revision > 0 && canonical_guid(packet.recovery_id) && empty_consumer(packet);
    return packet.binding_kind == static_cast<std::int32_t>(LifecycleRecoveryOwnerBindingKind::claimed_same_owner_rebind) &&
        packet.owner_binding_revision > 0 && canonical_guid(packet.recovery_id) && empty_consumer(packet);
}

bool is_recovery_offer(const auto& packet, int maximum_authority_record_bytes) {
    return is_bound(packet, maximum_authority_record_bytes);
}

bool is_claim_recovery_offer(const auto& packet, int maximum_authority_record_bytes) {
    return is_bound(packet, maximum_authority_record_bytes) && bound_claim(packet) && same_owner(packet) &&
    packet.claim_sidecar_generation == packet.current_authority_generation &&
    packet.claim_sidecar_sha256 == packet.current_authority_sha256;
}

bool is_checkpoint_request(const auto& packet,
    int maximum_authority_record_bytes) {
    return is_bound(packet, maximum_authority_record_bytes) && bound_claim(packet) && packet.has_previous_authority &&
    same_owner(packet) &&
    packet.claim_sidecar_generation == packet.previous_authority_generation &&
    packet.claim_sidecar_sha256 == packet.previous_authority_sha256;
}

bool is_claim_ack(const auto& packet, LifecycleRecoveryKind kind)
{
    if (!common(packet) || packet.owner_binding_revision <= 0 ||
        !lower_sha256(packet.request_sha256) || !owner(packet.gateway_instance_id,
            packet.routing_owner_fencing_token, packet.zone_registration_reference,
            packet.zone_connection_attempt, packet.gateway_host_generation) || !lease(packet) ||
        packet.current_authority_generation <= 0 || !lower_sha256(packet.current_authority_sha256) ||
        !claim(packet)) return false;
    if (packet.claim_sidecar_generation != packet.current_authority_generation ||
        packet.claim_sidecar_sha256 != packet.current_authority_sha256 ||
        packet.claim_user_id != packet.recovery_lease_user_id ||
        packet.claim_gateway_instance_id != packet.gateway_instance_id ||
        packet.claim_routing_owner_fencing_token != packet.routing_owner_fencing_token) return false;
    if (kind == LifecycleRecoveryKind::create_claim_ack)
        return packet.request_owner_binding_revision == packet.owner_binding_revision && empty_previous_claim(packet) &&
            packet.claim_recovery_epoch == 1 && packet.claim_version == 1;
    if (kind == LifecycleRecoveryKind::located_claim_ack)
        return packet.request_owner_binding_revision > 0 && empty_previous_claim(packet) &&
            (packet.owner_binding_revision == packet.request_owner_binding_revision ||
             (packet.request_owner_binding_revision != std::numeric_limits<std::int64_t>::max() &&
             packet.owner_binding_revision == packet.request_owner_binding_revision + 1));
    if (packet.request_owner_binding_revision <= 0 || packet.previous_recovery_epoch <= 0 ||
        packet.previous_claim_version <= 0 || packet.previous_sidecar_generation <= 0 ||
        !lower_sha256(packet.previous_sidecar_sha256)) return false;
    if (kind == LifecycleRecoveryKind::takeover_claim_ack)
        return packet.request_owner_binding_revision != std::numeric_limits<std::int64_t>::max() &&
            packet.owner_binding_revision == packet.request_owner_binding_revision + 1 &&
            packet.previous_recovery_epoch != std::numeric_limits<std::int64_t>::max() &&
            packet.claim_recovery_epoch == packet.previous_recovery_epoch + 1 &&
            packet.previous_claim_version != std::numeric_limits<std::int64_t>::max() && packet.claim_version == packet.previous_claim_version + 1 &&
            packet.current_authority_generation >= packet.previous_sidecar_generation &&
            (packet.current_authority_generation != packet.previous_sidecar_generation ||
             packet.current_authority_sha256 == packet.previous_sidecar_sha256);
    if (kind == LifecycleRecoveryKind::located_known_claim_ack)
        return packet.request_owner_binding_revision != std::numeric_limits<std::int64_t>::max() &&
            packet.owner_binding_revision == packet.request_owner_binding_revision + 1 &&
            packet.claim_recovery_epoch > packet.previous_recovery_epoch &&
            packet.claim_version > packet.previous_claim_version &&
            (packet.claim_recovery_epoch != packet.previous_recovery_epoch + 1 ||
             packet.claim_version != packet.previous_claim_version + 1) &&
            packet.current_authority_generation >= packet.previous_sidecar_generation &&
            (packet.current_authority_generation != packet.previous_sidecar_generation ||
             packet.current_authority_sha256 == packet.previous_sidecar_sha256);
    return kind == LifecycleRecoveryKind::checkpoint_ack &&
        packet.owner_binding_revision == packet.request_owner_binding_revision &&
        packet.claim_recovery_epoch == packet.previous_recovery_epoch &&
        packet.previous_claim_version != std::numeric_limits<std::int64_t>::max() && packet.claim_version == packet.previous_claim_version + 1 &&
        packet.current_authority_generation > packet.previous_sidecar_generation;
}

bool is_recovered_gather_result(const auto& packet) {
    return canonical_guid(packet.permit_id) && packet.command_epoch > 0 && packet.sequence > 0 && packet.sequence != std::numeric_limits<std::int64_t>::max() &&
    upper_sha256(packet.command_input_hash) &&
    (packet.source_state == recorded_gather_verdict ? text(packet.recorded_outcome, maximum_text_utf8_bytes)
        : packet.source_state == not_recorded_gather_verdict && packet.recorded_outcome.empty());
}

bool is_current_claim_echo(const auto& packet) {
    return common(packet) && packet.owner_binding_revision > 0 &&
    packet.request_owner_binding_revision == packet.owner_binding_revision &&
    lower_sha256(packet.request_sha256) && owner(packet.gateway_instance_id,
        packet.routing_owner_fencing_token, packet.zone_registration_reference,
        packet.zone_connection_attempt, packet.gateway_host_generation) && lease(packet) &&
    packet.current_authority_generation > 0 && lower_sha256(packet.current_authority_sha256) &&
    claim(packet) && empty_previous_claim(packet) &&
    packet.claim_sidecar_generation == packet.current_authority_generation &&
    packet.claim_sidecar_sha256 == packet.current_authority_sha256 &&
    packet.claim_user_id == packet.recovery_lease_user_id &&
    packet.claim_gateway_instance_id == packet.gateway_instance_id &&
    packet.claim_routing_owner_fencing_token == packet.routing_owner_fencing_token;
}

bool is_recovered_event_offer(const auto& packet, int maximum_authority_record_bytes) {
    return is_claim_recovery_offer(packet, maximum_authority_record_bytes) && canonical_guid(packet.event_id) &&
    packet.outbox_last_acknowledged_sequence >= 0 &&
    packet.event_sequence > packet.outbox_last_acknowledged_sequence &&
    packet.event_sequence <= packet.outbox_last_issued_sequence &&
    packet.saved_event_bytes.size() >= 1 && packet.saved_event_bytes.size() <= maximum_saved_event_bytes;
}

bool is_recovered_event_ack(const auto& packet) {
    return is_current_claim_echo(packet) && canonical_guid(packet.event_id) && packet.event_sequence > 0 &&
    text(packet.event_kind, maximum_text_utf8_bytes) && lower_sha256(packet.saved_bytes_sha256) &&
    text(packet.outcome, maximum_text_utf8_bytes);
}

bool is_lifecycle_command(const auto& packet, LifecycleRecoveryKind kind)
{
    if (!is_current_claim_echo(packet) ||
        !text(packet.classification, maximum_text_utf8_bytes) ||
        !(packet.source_state.size() == 0 || text(packet.source_state, maximum_text_utf8_bytes)) ||
        packet.source_final_sequence < -1) return false;
    if (kind == LifecycleRecoveryKind::recovery_close_begin)
        return packet.classification == active_classification && canonical_guid(packet.retirement_id);
    if (kind == LifecycleRecoveryKind::recovered_gather_result)
        return packet.classification == recovered_gather_classification && packet.retirement_id.empty() &&
            packet.source_final_sequence == -1;
    return (packet.classification == recorded_close_classification || packet.classification == recorded_switch_classification ||
        packet.classification == recorded_prepared_cancel_classification || packet.classification == completed_classification) &&
        (packet.retirement_id.empty() || canonical_guid(packet.retirement_id));
}

std::int64_t string_bytes(std::int64_t size) { return size + 2; }

std::int64_t maximum_serialized(LifecycleRecoveryKind kind, std::int64_t record) {
const std::int64_t header = 8;
    const std::int64_t common = 4 + string_bytes(36) + 8 + 8;
    const std::int64_t lease = string_bytes(32) + string_bytes(32) + string_bytes(36) + 8 +
        string_bytes(maximum_text_utf8_bytes) + 8 + string_bytes(36) + string_bytes(8) + 8 + 8;
    const std::int64_t outbox = string_bytes(36) + 8 + string_bytes(maximum_text_utf8_bytes) + 8 +
        string_bytes(36) + 4 + 8 + 8 + 8;
    const std::int64_t echo = string_bytes(original_authority_key_characters) + string_bytes(64) + string_bytes(36) +
        string_bytes(maximum_text_utf8_bytes) + 8 + lease + 8 + string_bytes(64) + 1 + 8 +
        string_bytes(64) + outbox;
    const std::int64_t prepared = echo + string_bytes(record) + string_bytes(record);
    const std::int64_t owner = string_bytes(maximum_gateway_serialized_utf8_bytes) + 8 + string_bytes(36) + 8 + 8;
    const std::int64_t consumer = 8 + string_bytes(36) + 8 + string_bytes(36) +
        string_bytes(maximum_gateway_serialized_utf8_bytes) + 8;
    const std::int64_t claim = string_bytes(maximum_text_utf8_bytes) + string_bytes(36) +
        string_bytes(original_authority_key_characters) + string_bytes(64) +
        string_bytes(maximum_gateway_serialized_utf8_bytes) + 4 * 8 + string_bytes(64) +
        5 * string_bytes(maximum_text_utf8_bytes) + string_bytes(36) + string_bytes(43);
    const std::int64_t ack = string_bytes(64) + 4 * 8 + owner + lease + 8 + string_bytes(64) + claim;
    switch (kind)
    {
        case LifecycleRecoveryKind::bootstrap_hello:
            return header + common + prepared;
        case LifecycleRecoveryKind::owner_binding_reply:
            return header + common + echo + 4 + string_bytes(64) + string_bytes(36) + 1 + consumer + owner;
        case LifecycleRecoveryKind::recovery_offer:
            return header + common + prepared + string_bytes(36) + owner;
        case LifecycleRecoveryKind::claim_recovery_offer:
        case LifecycleRecoveryKind::checkpoint_request:
            return header + common + prepared + string_bytes(36) + owner + claim;
        case LifecycleRecoveryKind::create_claim_ack:
        case LifecycleRecoveryKind::located_claim_ack:
            return header + common + ack + string_bytes(0);
        case LifecycleRecoveryKind::takeover_claim_ack:
        case LifecycleRecoveryKind::located_known_claim_ack:
        case LifecycleRecoveryKind::checkpoint_ack:
            return header + common + ack + string_bytes(64);
        case LifecycleRecoveryKind::recovery_close_begin:
            // The classification of a Close begin is the fixed Active token.
            return header + common + ack + string_bytes(0) + string_bytes(static_cast<std::int64_t>(active_classification.size())) + string_bytes(36) +
                string_bytes(maximum_text_utf8_bytes) + 8;
        case LifecycleRecoveryKind::lifecycle_result_ack:
            // Classifications are an enumerated set; the longest recorded result bounds the field.
            return header + common + ack + string_bytes(0) + string_bytes(static_cast<std::int64_t>(recorded_switch_classification.size())) + string_bytes(36) +
                string_bytes(maximum_text_utf8_bytes) + 8;
        case LifecycleRecoveryKind::recovered_event_offer:
            return header + common + prepared + string_bytes(36) + owner + claim + string_bytes(36) + 8 +
                2 + maximum_saved_event_bytes;
        case LifecycleRecoveryKind::recovered_gather_result:
            // A Recorded verdict carries the outcome text; NotRecorded carries none, so Recorded bounds the shape.
            return header + common + ack + string_bytes(0) + string_bytes(static_cast<std::int64_t>(recovered_gather_classification.size())) + string_bytes(0) +
                string_bytes(static_cast<std::int64_t>(recorded_gather_verdict.size())) + 8 + string_bytes(36) + 8 + 8 + string_bytes(64) + string_bytes(maximum_text_utf8_bytes);
        case LifecycleRecoveryKind::recovered_event_ack:
            return header + common + ack + string_bytes(0) + string_bytes(36) + 8 + string_bytes(maximum_text_utf8_bytes) +
                string_bytes(64) + 1 + string_bytes(maximum_text_utf8_bytes);
        default: return 0;
    }
}

bool size_valid(const auto& packet, LifecycleRecoveryKind kind, std::int32_t maximum,
    std::optional<std::size_t> received) {
    auto limit = maximum_lifecycle_serialized_bytes(kind, maximum);
    if (!limit) return false;
    const auto allowed = static_cast<std::size_t>(*limit);
    std::size_t size = 8;
    const bool valid = std::remove_cvref_t<decltype(packet)>::visit_fields(packet, [&](auto, const auto& field) {
        using T = std::remove_cvref_t<decltype(field)>;
        if constexpr (std::is_same_v<T, std::string> || std::is_same_v<T, netpacket::Bytes>) {
            if (size + 2 > allowed || field.size() > allowed - size - 2) return false;
            if constexpr (std::is_same_v<T, std::string>)
                if (!wire::utf8(field)) return false;
            size += 2 + field.size();
        } else {
            size += sizeof(field);
        }
        return size <= allowed;
    });
    return valid && (!received || *received == size);
}

std::optional<std::string> request_bytes(const auto& packet, LifecycleRecoveryKind kind, std::int32_t maximum) {
    if (!validate_lifecycle_recovery(packet, maximum)) return std::nullopt;
    wire::Writer writer;
    writer.text("seamless-lifecycle-recovery-request-v1");
    writer.integer(static_cast<std::int32_t>(kind));
    writer.integer(packet.protocol_version);
    writer.text(packet.bootstrap_attempt_id);
    writer.integer(packet.proof_revision);
    writer.integer(packet.owner_binding_revision);
    writer.text(packet.original_authority_key);
    writer.text(packet.original_authority_sha256);
    writer.text(packet.zone_id);
    writer.text(packet.zone_name);
    writer.integer(packet.zone_generation);
    writer.text(packet.recovery_lease_holder_id);
    writer.text(packet.recovery_lease_request_id);
    writer.text(packet.recovery_lease_zone_id);
    writer.integer(packet.recovery_lease_runtime_generation);
    writer.text(packet.recovery_lease_user_id);
    writer.integer(packet.recovery_lease_session_epoch);
    writer.text(packet.recovery_lease_placement_id);
    writer.text(packet.recovery_lease_mode);
    writer.integer(packet.recovery_lease_fencing_token);
    writer.integer(packet.recovery_lease_expires_unix_milliseconds);
    writer.integer(packet.current_authority_generation);
    writer.text(packet.current_authority_sha256);
    writer.integer(static_cast<std::uint8_t>(packet.has_previous_authority));
    writer.integer(packet.previous_authority_generation);
    writer.text(packet.previous_authority_sha256);
    writer.text(packet.outbox_zone_id);
    writer.integer(packet.outbox_runtime_generation);
    writer.text(packet.outbox_user_id);
    writer.integer(packet.outbox_session_epoch);
    writer.text(packet.outbox_placement_id);
    writer.integer(packet.outbox_seal_state);
    writer.integer(packet.outbox_last_issued_sequence);
    writer.integer(packet.outbox_last_acknowledged_sequence);
    writer.integer(packet.outbox_final_sequence);
    writer.text(packet.current_authority_base64);
    writer.text(packet.previous_authority_base64);
    if constexpr (requires { packet.recovery_id; }) {
        writer.text(packet.recovery_id);
        writer.text(packet.gateway_instance_id);
        writer.integer(packet.routing_owner_fencing_token);
        writer.text(packet.zone_registration_reference);
        writer.integer(packet.zone_connection_attempt);
        writer.integer(packet.gateway_host_generation);
    }
    if constexpr (requires { packet.claim_user_id; }) {
        writer.text(packet.claim_user_id);
        writer.text(packet.claim_recovery_id);
        writer.text(packet.claim_original_authority_key);
        writer.text(packet.claim_original_authority_sha256);
        writer.text(packet.claim_gateway_instance_id);
        writer.integer(packet.claim_routing_owner_fencing_token);
        writer.integer(packet.claim_recovery_epoch);
        writer.integer(packet.claim_version);
        writer.integer(packet.claim_sidecar_generation);
        writer.text(packet.claim_sidecar_sha256);
        writer.text(packet.claim_main_phase);
        writer.text(packet.claim_permit_phase);
        writer.text(packet.claim_recovery_role);
        writer.text(packet.claim_operation_intent);
        writer.text(packet.claim_recovery_action);
        writer.text(packet.claim_correlation_id);
        writer.text(packet.claim_authority);
    }
    if constexpr (requires { packet.saved_event_bytes; }) {
        writer.text(packet.event_id);
        writer.integer(packet.event_sequence);
        writer.integer(static_cast<std::int32_t>(packet.saved_event_bytes.size()));
        writer.bytes.append(reinterpret_cast<const char*>(packet.saved_event_bytes.data()), packet.saved_event_bytes.size());
    }
    return writer.bytes;
}
}

std::optional<std::int32_t> maximum_lifecycle_serialized_bytes(LifecycleRecoveryKind kind, std::int32_t maximum) {
    if (maximum <= 0) return std::nullopt;
    const auto record = (static_cast<std::int64_t>(maximum) + 2) / 3 * 4;
    if (record > std::numeric_limits<std::int32_t>::max()) return std::nullopt;
    const auto result = maximum_serialized(kind, record);
    if (result <= 0 || result > std::numeric_limits<std::int32_t>::max()) return std::nullopt;
    return static_cast<std::int32_t>(result);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::bootstrap_hello;
    return is_bootstrap_hello(packet, maximum) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryOwnerBindingReply2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::owner_binding_reply;
    return is_owner_binding_reply(packet) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryOffer2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::recovery_offer;
    return is_recovery_offer(packet, maximum) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleClaimRecoveryOffer2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::claim_recovery_offer;
    return is_claim_recovery_offer(packet, maximum) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryCreateClaimAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::create_claim_ack;
    return is_claim_ack(packet, kind) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryTakeoverClaimAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::takeover_claim_ack;
    return is_claim_ack(packet, kind) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryCheckpointRequest2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::checkpoint_request;
    return is_checkpoint_request(packet, maximum) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryCheckpointAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::checkpoint_ack;
    return is_claim_ack(packet, kind) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryLocatedClaimAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::located_claim_ack;
    return is_claim_ack(packet, kind) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::located_known_claim_ack;
    return is_claim_ack(packet, kind) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryCloseBegin2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::recovery_close_begin;
    return is_lifecycle_command(packet, kind) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryLifecycleResultAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::lifecycle_result_ack;
    return is_lifecycle_command(packet, kind) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveredEventOffer2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::recovered_event_offer;
    return is_recovered_event_offer(packet, maximum) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveredEventAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::recovered_event_ack;
    return is_recovered_event_ack(packet) &&
        size_valid(packet, kind, maximum, received);
}

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveredGatherResult2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received) {
    constexpr auto kind = LifecycleRecoveryKind::recovered_gather_result;
    return is_lifecycle_command(packet, kind) && is_recovered_gather_result(packet) &&
        size_valid(packet, kind, maximum, received);
}

std::optional<std::string> lifecycle_recovery_request_bytes(const netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet& packet, std::int32_t maximum) {
    return request_bytes(packet, LifecycleRecoveryKind::bootstrap_hello, maximum);
}
std::optional<std::string> lifecycle_recovery_request_digest(const netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet& packet, std::int32_t maximum) {
    auto bytes = lifecycle_recovery_request_bytes(packet, maximum);
    return bytes ? wire::sha256(*bytes) : std::nullopt;
}

std::optional<std::string> lifecycle_recovery_request_bytes(const netpacket::packets::ZoneLifecycleRecoveryOffer2Packet& packet, std::int32_t maximum) {
    return request_bytes(packet, LifecycleRecoveryKind::recovery_offer, maximum);
}
std::optional<std::string> lifecycle_recovery_request_digest(const netpacket::packets::ZoneLifecycleRecoveryOffer2Packet& packet, std::int32_t maximum) {
    auto bytes = lifecycle_recovery_request_bytes(packet, maximum);
    return bytes ? wire::sha256(*bytes) : std::nullopt;
}

std::optional<std::string> lifecycle_recovery_request_bytes(const netpacket::packets::ZoneLifecycleClaimRecoveryOffer2Packet& packet, std::int32_t maximum) {
    return request_bytes(packet, LifecycleRecoveryKind::claim_recovery_offer, maximum);
}
std::optional<std::string> lifecycle_recovery_request_digest(const netpacket::packets::ZoneLifecycleClaimRecoveryOffer2Packet& packet, std::int32_t maximum) {
    auto bytes = lifecycle_recovery_request_bytes(packet, maximum);
    return bytes ? wire::sha256(*bytes) : std::nullopt;
}

std::optional<std::string> lifecycle_recovery_request_bytes(const netpacket::packets::ZoneLifecycleRecoveryCheckpointRequest2Packet& packet, std::int32_t maximum) {
    return request_bytes(packet, LifecycleRecoveryKind::checkpoint_request, maximum);
}
std::optional<std::string> lifecycle_recovery_request_digest(const netpacket::packets::ZoneLifecycleRecoveryCheckpointRequest2Packet& packet, std::int32_t maximum) {
    auto bytes = lifecycle_recovery_request_bytes(packet, maximum);
    return bytes ? wire::sha256(*bytes) : std::nullopt;
}

std::optional<std::string> lifecycle_recovery_request_bytes(const netpacket::packets::ZoneLifecycleRecoveredEventOffer2Packet& packet, std::int32_t maximum) {
    return request_bytes(packet, LifecycleRecoveryKind::recovered_event_offer, maximum);
}
std::optional<std::string> lifecycle_recovery_request_digest(const netpacket::packets::ZoneLifecycleRecoveredEventOffer2Packet& packet, std::int32_t maximum) {
    auto bytes = lifecycle_recovery_request_bytes(packet, maximum);
    return bytes ? wire::sha256(*bytes) : std::nullopt;
}
}
