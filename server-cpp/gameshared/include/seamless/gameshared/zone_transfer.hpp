#pragma once

#include <cstdint>
#include <map>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace seamless::gameshared {
struct ZoneTransferAdmissionTuple {
    std::int32_t protocol_version{};
    std::string session_id;
    std::string user_id;
    std::string auth_session_id;
    std::int64_t session_epoch{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id;
    std::string gateway_instance_id;
    std::int64_t routing_owner_fencing_token{};
    std::string placement_id;
    std::string zone_id;
    std::string zone_name;
    std::int64_t zone_generation{};
    std::string admission_attempt_id;
    std::string admission_purpose;
    std::string transfer_id;

    bool operator==(const ZoneTransferAdmissionTuple&) const = default;
};

struct ZoneTransferSkillCooldown {
    std::string skill_id;
    std::int64_t remaining_milliseconds{};
};

struct ZoneTransferIdentity {
    std::string handoff_id;
    std::string transfer_id;
    ZoneTransferAdmissionTuple source;
    ZoneTransferAdmissionTuple destination;
};

struct ZoneTransferHandoff : ZoneTransferIdentity {
    std::vector<ZoneTransferSkillCooldown> cooldowns;
};

inline constexpr std::size_t maximum_handoff_encoded_length = 16 * 1024;
inline constexpr std::int64_t maximum_cooldown_milliseconds = 3'600'000;

struct TransferSkillCatalogEntry {
    std::string skill_id;
    std::int64_t maximum_cooldown_milliseconds{};
};

class TransferSkillCatalogSnapshot {
public:
    static std::optional<TransferSkillCatalogSnapshot> create(
        std::span<const TransferSkillCatalogEntry> entries, std::size_t maximum_entries = 256,
        std::size_t maximum_id_bytes = 128);
    std::size_t maximum_entries() const { return maximum_entries_; }
    std::size_t maximum_id_bytes() const { return maximum_id_bytes_; }
    std::span<const TransferSkillCatalogEntry> entries() const { return entries_; }
    std::optional<std::int64_t> maximum_cooldown(std::string_view skill_id) const;

private:
    std::size_t maximum_entries_{};
    std::size_t maximum_id_bytes_{};
    std::vector<TransferSkillCatalogEntry> entries_;
};

bool valid_admission_tuple(const ZoneTransferAdmissionTuple& tuple);
std::string_view validate_handoff(const ZoneTransferHandoff& payload);
std::string_view validate_handoff(const ZoneTransferHandoff& payload, const TransferSkillCatalogSnapshot* catalog);
std::optional<std::string> handoff_bytes(const ZoneTransferHandoff& payload);
std::optional<std::string> encode_handoff_base64(const ZoneTransferHandoff& payload);
std::optional<ZoneTransferHandoff> decode_handoff_base64(std::string_view encoded);
std::optional<std::string> handoff_hash(const ZoneTransferHandoff& payload);

// The caller serializes access and verifies transport authorization before importing.
class ZoneTransferSkillHandoffImportLedger {
public:
    struct Activation {
        std::vector<ZoneTransferSkillCooldown> cooldowns;
        std::int64_t imported_monotonic_milliseconds;
    };

    ZoneTransferSkillHandoffImportLedger(std::int32_t maximum_entries, TransferSkillCatalogSnapshot catalog);
    std::size_t count() const { return entries_.size(); }

    std::optional<std::string> try_import(const ZoneTransferHandoff& payload, std::string_view payload_hash,
        std::string_view authenticated_gateway_instance_id, const ZoneTransferAdmissionTuple& prepared_destination,
        std::int64_t now_monotonic_milliseconds);
    std::optional<Activation> try_get_for_activation(std::string_view handoff_id, std::string_view payload_hash,
        const ZoneTransferAdmissionTuple& destination, std::int64_t now_monotonic_milliseconds) const;
    bool try_abort(std::string_view handoff_id, std::string_view payload_hash, const ZoneTransferAdmissionTuple& destination);
    bool try_release_retired_destination(const ZoneTransferAdmissionTuple& destination);

private:
    struct Entry {
        ZoneTransferHandoff payload;
        std::string payload_hash;
        std::string acknowledgement;
        std::int64_t imported_monotonic_milliseconds;
    };

    std::size_t maximum_entries_;
    TransferSkillCatalogSnapshot catalog_;
    std::map<std::string, Entry, std::less<>> entries_;
};

std::optional<std::string> decode_handoff_secret(std::string_view encoded);
bool valid_remote_handoff_secret(std::string_view encoded, std::span<const std::string_view> existing);
std::optional<std::string> sign_handoff(const ZoneTransferHandoff& payload, std::string_view key);
bool verify_handoff(const ZoneTransferHandoff& payload, std::string_view mac, std::string_view key);

enum class OrchestrationKind {
    drain_begin, drain_ready, drain_abort, drain_abort_ack, commit, activated,
    retirement_applied, retirement_applied_receipt
};

struct OrchestrationRequest {
    std::int32_t protocol_version{2};
    ZoneTransferIdentity identity;
    std::string handoff_payload_hash;
    OrchestrationKind kind{};
    std::optional<std::int64_t> final_event_sequence;
    std::optional<std::string> switch_input_hash;
    std::optional<std::string> receipt_id;
    std::optional<std::string> outcome;
    std::optional<std::string> retirement_id;
    std::optional<std::string> source_retire_receipt_id;
    std::optional<std::string> applied_id;
    std::optional<std::string> handoff_payload_base64;
    std::optional<std::string> handoff_mac;
};

bool valid_orchestration_identity(const OrchestrationRequest& request);
std::optional<std::string> orchestration_bytes(const OrchestrationRequest& request);
std::optional<std::string> sign_orchestration(const OrchestrationRequest& request, std::string_view key);
bool verify_orchestration(const OrchestrationRequest& request, std::string_view mac, std::string_view key);
}
