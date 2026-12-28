#pragma once

#include <seamless/gameshared/zone_transfer.hpp>

namespace seamless::gameshared {

enum class ZoneLifecycleAuthorityRole : std::uint8_t { main = 1, transfer_prepared };
enum class ZoneLifecycleAuthorityPhase : std::uint8_t {
    ready_authorized = 1, commit_intent, active, drain_intent, draining, drain_ready,
    lifecycle_intent, lifecycle_recorded, retirement_accepted, receipt_ready, confirmed,
};
enum class ZoneLifecyclePermitPhase : std::uint8_t { none = 1, grant_intent, granted, release_intent, released };
enum class ZoneLifecycleOperationIntent : std::uint8_t { none = 1, cancel_prepared, close, switch_ };
enum class ZoneLifecycleRecoveryAction : std::uint8_t { none = 1, cancel_prepared, recovered_active_for_drain, recovery_close };
enum class ZoneLifecycleOutboxSealState : std::uint8_t { never_opened = 1, open, sealed };
enum class ZoneLifecycleLeaseMode : std::uint8_t { active = 1, recovery };
enum class ZoneLifecycleReceiptReason : std::uint8_t { close = 1, switch_, cancel_prepared };

using ZoneLifecycleFullC2 = ZoneTransferAdmissionTuple;

struct ZoneLifecyclePlacementIdentity {
    std::string zone_id;
    std::int64_t zone_generation{};
    std::string user_id;
    std::int64_t session_epoch{};
    std::string placement_id;
    bool operator==(const ZoneLifecyclePlacementIdentity&) const = default;
};

struct ZoneLifecycleOriginalLease {
    ZoneLifecyclePlacementIdentity identity;
    ZoneLifecycleLeaseMode mode{};
    std::int64_t fencing_token{};
    bool operator==(const ZoneLifecycleOriginalLease&) const = default;
};

struct ZoneLifecycleOutboxSnapshot {
    ZoneLifecyclePlacementIdentity identity;
    ZoneLifecycleOutboxSealState seal_state{};
    std::int64_t last_issued_sequence{};
    std::int64_t last_acknowledged_sequence{};
    std::int64_t final_sequence{-1};
    bool operator==(const ZoneLifecycleOutboxSnapshot&) const = default;
};

struct ZoneLifecycleCorrelations {
    std::string recovery_id, retirement_id, transfer_id, handoff_id, handoff_payload_hash;
    bool has_transfer() const { return !transfer_id.empty(); }
    bool operator==(const ZoneLifecycleCorrelations&) const = default;
};

struct ZoneLifecycleRetirementReceipt {
    std::string operation_id;
    ZoneLifecycleReceiptReason reason{};
    std::int64_t final_sequence{};
    std::string receipt_id;
    bool operator==(const ZoneLifecycleRetirementReceipt&) const = default;
};

struct ZoneLifecycleGatherPermit {
    static constexpr std::int32_t minimum_frozen_request_byte_count = 1;
    static constexpr std::int32_t maximum_frozen_request_byte_count = 32 * 1024;

    ZoneLifecycleFullC2 original_c2;
    std::string permit_id;
    std::int64_t command_epoch{};
    std::int64_t sequence{};
    std::string operation{"Gather"};
    std::string command_input_hash;
    std::int32_t frozen_request_byte_count{};
    bool is_strictly_subsequent_to(const ZoneLifecycleGatherPermit& previous) const;
    bool operator==(const ZoneLifecycleGatherPermit&) const = default;
};

struct ZoneLifecycleSignedHandoff {
    static constexpr std::size_t maximum_encoded_bytes = 12 * 1024;

    std::string canonical_bytes, mac;
    std::optional<ZoneTransferHandoff> payload() const;
    std::optional<std::string> payload_hash() const;
    bool operator==(const ZoneLifecycleSignedHandoff&) const = default;
};

struct ZoneLifecycleAuthorityRecord {
    std::int64_t generation{};
    ZoneLifecycleAuthorityRole role{};
    ZoneLifecycleAuthorityPhase phase{};
    ZoneLifecyclePermitPhase permit_phase{};
    ZoneLifecycleOperationIntent operation_intent{};
    ZoneLifecycleRecoveryAction recovery_action{};
    ZoneLifecycleFullC2 original_c2;
    ZoneLifecycleOriginalLease original_lease;
    ZoneLifecycleOutboxSnapshot outbox;
    ZoneLifecycleCorrelations correlations;
    std::optional<ZoneLifecycleRetirementReceipt> receipt;
    std::optional<ZoneLifecycleGatherPermit> latest_permit;
    std::optional<ZoneLifecycleSignedHandoff> handoff;
};

// The caller must hold the recovery leases for both independently opened journals.
bool is_recovering_switch_destination(const ZoneLifecycleAuthorityRecord& source,const ZoneLifecycleAuthorityRecord& destination);

// Exact C# enum names carried by recovery claims. Unknown enum values have no wire name.
std::string_view lifecycle_wire_name(ZoneLifecycleAuthorityPhase value) noexcept;
std::string_view lifecycle_wire_name(ZoneLifecyclePermitPhase value) noexcept;
std::string_view lifecycle_wire_name(ZoneLifecycleAuthorityRole value) noexcept;
std::string_view lifecycle_wire_name(ZoneLifecycleOperationIntent value) noexcept;
std::string_view lifecycle_wire_name(ZoneLifecycleRecoveryAction value) noexcept;
// Borrowed from record; valid for the lifetime of its correlation strings.
std::string_view lifecycle_correlation_id(const ZoneLifecycleAuthorityRecord& record) noexcept;

enum class ZoneLifecycleAuthorityError {
    none, size, version, invalid_data, decoder_fallback, argument, argument_out_of_range, trailing_bytes,
};

class ZoneLifecycleAuthorityCodec {
public:
    static constexpr std::size_t maximum_encoded_authority_record_bytes = 14'369;
    static ZoneLifecycleAuthorityError validate_record(const ZoneLifecycleAuthorityRecord& record);
    static std::optional<std::string> encode(const ZoneLifecycleAuthorityRecord& record,
        ZoneLifecycleAuthorityError* error = nullptr);
    static std::optional<ZoneLifecycleAuthorityRecord> decode(std::string_view bytes,
        ZoneLifecycleAuthorityError* error = nullptr);
    static std::optional<std::string> encode_identity(const ZoneLifecyclePlacementIdentity& identity);
    static std::optional<std::string> encode_storage_identity(const ZoneLifecyclePlacementIdentity& identity);
};

class ZoneLifecycleAuthorityValidator {
public:
    static ZoneLifecycleAuthorityError validate_record(const ZoneLifecycleAuthorityRecord& record);
    static bool is_legal_descendant(const ZoneLifecycleAuthorityRecord& previous,
        const ZoneLifecycleAuthorityRecord& next);
};

ZoneLifecyclePlacementIdentity lifecycle_placement_identity(const ZoneLifecycleFullC2& c2);

}
