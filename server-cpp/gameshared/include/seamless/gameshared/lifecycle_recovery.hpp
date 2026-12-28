#pragma once
#include <packets.hpp>
#include <optional>

namespace seamless::gameshared {
struct ZoneTransferAdmissionTuple;
enum class LifecycleRecoveryKind : std::int32_t {
    bootstrap_hello = 1,
    owner_binding_reply = 2,
    recovery_offer = 3,
    claim_recovery_offer = 4,
    create_claim_ack = 5,
    takeover_claim_ack = 6,
    checkpoint_request = 7,
    checkpoint_ack = 8,
    located_claim_ack = 9,
    located_known_claim_ack = 10,
    recovery_close_begin = 11,
    lifecycle_result_ack = 12,
    recovered_event_offer = 13,
    recovered_event_ack = 14,
    recovered_gather_result = 15,
};
enum class LifecycleRecoveryOwnerBindingKind : std::int32_t {
    initial_hello = 1, pre_claim_rebind = 2, claimed_same_owner_rebind = 3, recovery_completed = 4
};
inline constexpr std::string_view lifecycle_original_key_prefix = "lifecycle-recovery-original-v1:";
inline constexpr std::int32_t lifecycle_control_queue_limit = 64;
// The linked C# reference recalculates these bounds from the worst-case JSON bodies.
inline constexpr std::int32_t lifecycle_http_max_request_bytes = 80'292;
inline constexpr std::int32_t lifecycle_http_max_response_bytes = 8'077;
bool valid_lifecycle_original_key(std::string_view key);
std::optional<std::string> lifecycle_original_authority_hash(const ZoneTransferAdmissionTuple& tuple);
std::optional<std::string> lifecycle_original_authority_key(const ZoneTransferAdmissionTuple& tuple);
bool canonical_recovery_base64(std::string_view encoded, std::int32_t maximum);
std::optional<std::int32_t> maximum_lifecycle_serialized_bytes(LifecycleRecoveryKind kind, std::int32_t maximum);

bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryOwnerBindingReply2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryOffer2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleClaimRecoveryOffer2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryCreateClaimAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryTakeoverClaimAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryCheckpointRequest2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryCheckpointAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryLocatedClaimAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryCloseBegin2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveryLifecycleResultAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveredEventOffer2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveredEventAck2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
bool validate_lifecycle_recovery(const netpacket::packets::ZoneLifecycleRecoveredGatherResult2Packet& packet, std::int32_t maximum, std::optional<std::size_t> received = {});
std::optional<std::string> lifecycle_recovery_request_bytes(const netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet& packet, std::int32_t maximum);
std::optional<std::string> lifecycle_recovery_request_bytes(const netpacket::packets::ZoneLifecycleRecoveryOffer2Packet& packet, std::int32_t maximum);
std::optional<std::string> lifecycle_recovery_request_bytes(const netpacket::packets::ZoneLifecycleClaimRecoveryOffer2Packet& packet, std::int32_t maximum);
std::optional<std::string> lifecycle_recovery_request_bytes(const netpacket::packets::ZoneLifecycleRecoveryCheckpointRequest2Packet& packet, std::int32_t maximum);
std::optional<std::string> lifecycle_recovery_request_bytes(const netpacket::packets::ZoneLifecycleRecoveredEventOffer2Packet& packet, std::int32_t maximum);
std::optional<std::string> lifecycle_recovery_request_digest(const netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet& packet, std::int32_t maximum);
std::optional<std::string> lifecycle_recovery_request_digest(const netpacket::packets::ZoneLifecycleRecoveryOffer2Packet& packet, std::int32_t maximum);
std::optional<std::string> lifecycle_recovery_request_digest(const netpacket::packets::ZoneLifecycleClaimRecoveryOffer2Packet& packet, std::int32_t maximum);
std::optional<std::string> lifecycle_recovery_request_digest(const netpacket::packets::ZoneLifecycleRecoveryCheckpointRequest2Packet& packet, std::int32_t maximum);
std::optional<std::string> lifecycle_recovery_request_digest(const netpacket::packets::ZoneLifecycleRecoveredEventOffer2Packet& packet, std::int32_t maximum);
}
