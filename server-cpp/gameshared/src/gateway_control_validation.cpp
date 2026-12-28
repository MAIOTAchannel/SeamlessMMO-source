#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/gameshared/zone_transfer.hpp>

#include "wire.hpp"

namespace seamless::gameshared {
using namespace netpacket::packets;

namespace {
bool valid_text(std::string_view value) {
    return value.size() <= 128 && wire::utf8(value, true);
}

bool bounded_nonempty(std::string_view value, std::size_t maximum_utf16_units) {
    if (value.empty() || value.size() > 3 * maximum_utf16_units) return false;
    const auto length = wire::text_length(value);
    return length && length->utf16_units <= maximum_utf16_units;
}

bool upper_sha256(std::string_view value) {
    return value.size() == 64 && value.find_first_not_of("0123456789ABCDEF") == value.npos;
}

bool serialized_request_fits(const ZoneProgressEventRequest2Packet& packet) {
    // NetPacket type hash, scalar fields, and ushort prefixes for seven strings and the byte array.
    constexpr std::size_t fixed = 8 + 4 + 4 * 8 + 8 * 2;
    return fixed + packet.attempt_id.size() + packet.holder_id.size() + packet.request_id.size() +
        packet.zone_id.size() + packet.user_id.size() + packet.placement_id.size() +
        packet.mode.size() + packet.saved_bytes.size() <= maximum_serialized_zone_event_request_bytes;
}

template<class Packet>
bool valid_packet_admission(const Packet& p) {
    return valid_admission_tuple({p.protocol_version, p.session_id, p.user_id, p.auth_session_id, p.session_epoch,
        p.consumer_epoch, p.consumer_claim_id, p.gateway_instance_id, p.routing_owner_fencing_token,
        p.placement_id, p.zone_id, p.zone_name, p.zone_generation, p.admission_attempt_id, p.admission_purpose, p.transfer_id});
}

template<class Packet>
bool valid_close(const Packet& p) {
    return valid_packet_admission(p) && wire::guid(p.retirement_id);
}

template<class Packet>
bool valid_retirement(const Packet& p) {
    return valid_close(p) && (p.retirement_reason == "Close" || p.retirement_reason == "Switch") &&
        p.final_event_sequence >= 0;
}

template<class Packet>
bool valid_applied(const Packet& p) {
    return p.retirement_reason == "Close" && valid_retirement(p) && wire::guid(p.source_retire_receipt_id) &&
        wire::guid(p.applied_id);
}

template<class Packet>
bool valid_gather(const Packet& p) {
    return valid_packet_admission(p) && wire::guid(p.permit_id) && p.command_epoch > 0 &&
        p.sequence > 0 && p.sequence < std::numeric_limits<std::int64_t>::max() && p.operation == "Gather" &&
        upper_sha256(p.command_input_hash) && p.frozen_request_byte_count >= minimum_gather_permit_frozen_request_bytes &&
        p.frozen_request_byte_count <= maximum_gather_permit_frozen_request_bytes;
}

template<class Packet>
bool valid_recovery_offer(const Packet& p, std::int64_t now_unix_milliseconds) {
    return valid_gather(p) && wire::guid(p.lease_holder_id, true) && wire::guid(p.lease_request_id, true) &&
        p.lease_mode == "Active" && p.lease_runtime_generation == p.zone_generation && p.lease_fencing_token > 0 &&
        p.lease_expires_unix_milliseconds > now_unix_milliseconds &&
        p.lease_expires_unix_milliseconds <= maximum_gather_permit_lease_expiry_unix_milliseconds;
}
}

bool valid_zone_event_saved_bytes_length(std::size_t size) {
    return size >= minimum_zone_event_saved_bytes && size <= maximum_zone_event_saved_bytes;
}

bool known_zone_event_terminal_outcome(std::string_view event_kind, std::string_view outcome) {
    if (event_kind != "EnemyKilled" && event_kind != "ZoneVisited") return false;
    return outcome == "Ok" || outcome == "LimitReached" || outcome == "PlacementNotRegistered" ||
        outcome == "PlacementMismatch" || outcome == "PlacementInactive" ||
        (event_kind == "EnemyKilled" && outcome == "UnknownEnemy") ||
        (event_kind == "ZoneVisited" && outcome == "NoChange");
}

bool valid_zone_control_admission_purpose(std::string_view purpose, std::string_view transfer_id) {
    return purpose == "Initial" ? transfer_id.empty() : purpose == "Transfer" && wire::guid(transfer_id);
}

bool valid_gateway_control_packet(const ZoneAdmissionCommitted2Packet& packet) {
    return valid_packet_admission(packet);
}

bool valid_gateway_control_packet(const ZoneAdmissionCommittedReceipt2Packet& packet) {
    return valid_packet_admission(packet);
}

bool valid_gateway_control_packet(const ZoneProgressEventRequest2Packet& p) {
    return p.protocol_version == zone_control_protocol_version && wire::guid(p.attempt_id) &&
        wire::guid(p.holder_id, true) && wire::guid(p.request_id, true) && valid_text(p.zone_id) &&
        p.runtime_generation > 0 && valid_text(p.user_id) && p.session_epoch > 0 && wire::guid(p.placement_id) &&
        (p.mode == "Active" || p.mode == "Recovery") && p.fencing_token > 0 && p.expires_unix_milliseconds > 0 &&
        valid_zone_event_saved_bytes_length(p.saved_bytes.size()) && serialized_request_fits(p);
}

bool valid_gateway_control_packet(const ZoneProgressEventTerminal2Packet& p) {
    return p.protocol_version == zone_control_protocol_version && wire::guid(p.attempt_id) &&
        p.runtime_generation > 0 && p.fencing_token > 0 && wire::guid(p.placement_id) && wire::guid(p.event_id) &&
        p.event_sequence > 0 && known_zone_event_terminal_outcome(p.event_kind, p.outcome) &&
        wire::lower_hex(p.saved_bytes_sha256, 64);
}

bool acknowledgable_zone_progress_event(const ZoneProgressEventTerminal2Packet& packet) {
    return valid_gateway_control_packet(packet) && packet.recorded;
}

bool valid_gateway_control_packet(const ZoneNormalCloseBegin2Packet& packet) {
    return valid_close(packet);
}

bool valid_gateway_control_packet(const ZoneNormalCloseReady2Packet& packet) {
    return valid_close(packet) && packet.final_event_sequence >= 0;
}

bool valid_gateway_control_packet(const ZoneSourceRetire2Packet& packet) {
    return valid_retirement(packet);
}

bool valid_gateway_control_packet(const ZoneSourceRetireReceipt2Packet& packet) {
    return valid_retirement(packet) && wire::guid(packet.receipt_id);
}

bool valid_gateway_control_packet(const ZoneSourceRetireConfirm2Packet& packet) {
    return valid_retirement(packet) && wire::guid(packet.receipt_id);
}

bool valid_gateway_control_packet(const ZoneNormalRetirementApplied2Packet& packet) {
    return valid_applied(packet);
}

bool valid_gateway_control_packet(const ZoneNormalRetirementAppliedReceipt2Packet& packet) {
    return valid_applied(packet);
}

bool valid_gateway_control_packet(const ZoneTransferSkillHandoff2Packet& p) {
    return p.protocol_version == zone_control_protocol_version && wire::lower_hex(p.payload_hash, 64) &&
        wire::lower_hex(p.mac, 64) && bounded_nonempty(p.payload_base64, maximum_handoff_encoded_length);
}

bool valid_gateway_control_packet(const ZoneTransferSkillHandoffAck2Packet& p) {
    return p.protocol_version == zone_control_protocol_version && wire::guid(p.handoff_id) &&
        wire::guid(p.transfer_id) && wire::lower_hex(p.payload_hash, 64) &&
        bounded_nonempty(p.payload_base64, maximum_handoff_encoded_length) &&
        bounded_nonempty(p.acknowledgement, maximum_zone_handoff_acknowledgement_characters);
}

bool valid_gateway_control_packet(const ZoneGatherPermitRequest2Packet& p) {
    // UTF-8 replacement for a surrogate code unit occupies the same three bytes as its in-memory representation.
    return p.node_id.size() <= 128 && wire::text_length(p.node_id) && p.transfer_generation >= 0 && valid_gather(p);
}

bool valid_gateway_control_packet(const ZoneGatherPermitGrant2Packet& packet) {
    return valid_gather(packet);
}

bool valid_gateway_control_packet(const ZoneGatherPermitRelease2Packet& packet) {
    return valid_gather(packet);
}

bool valid_gateway_control_packet(const ZoneGatherPermitReleaseReceipt2Packet& packet) {
    return valid_gather(packet);
}

bool valid_gateway_control_packet(const ZoneGatherPermitRecoveryOffer2& packet, std::int64_t now_unix_milliseconds) {
    return valid_recovery_offer(packet, now_unix_milliseconds);
}

bool valid_gateway_control_packet(const ZoneGatherPermitRecoveryClaim2& p, std::int64_t now_unix_milliseconds) {
    return valid_recovery_offer(p, now_unix_milliseconds) && p.current_consumer_epoch > p.consumer_epoch &&
        wire::guid(p.current_consumer_claim_id) && p.current_gateway_instance_id.size() <= 512 &&
        wire::utf8(p.current_gateway_instance_id, true) && bounded_nonempty(p.current_gateway_instance_id, 128) &&
        p.current_routing_owner_fencing_token > 0;
}

}
