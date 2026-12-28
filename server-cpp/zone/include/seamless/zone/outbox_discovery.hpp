#pragma once
#include <seamless/zone/authority_sidecar.hpp>
namespace seamless::zone {
enum class DiscoveryStatus {
    complete,
    capacity_exceeded,
    unsafe_root,
    io_failure,
    ambiguous,
    lineage_unavailable
};
enum class DiscoveryIssue {
    malformed_name,
    not_a_file,
    reparse_point,
    invalid_file_size,
    invalid_authority,
    foreign_zone,
    missing_or_unsafe_outbox,
    duplicate_conflict,
    lineage_mismatch
};
struct DiscoveryCandidate {
    std::filesystem::path authority_path, outbox_path;
    std::string original_key, storage_digest;
    bool terminal_cleanup{};
    AuthorityCheckpoint checkpoint;
};
struct DiscoveryResult {
    DiscoveryStatus status{};
    std::vector<DiscoveryCandidate> candidates;
    std::vector<std::pair<DiscoveryIssue, std::string>> diagnostics;
    std::size_t charged{};
    std::uint64_t read_bytes{};
};
// ZoneLifecycleRecoveryDiscovery.cs:136-250. Scan results grant no lease or mutation authority.
DiscoveryResult discover_outboxes(const std::filesystem::path &root, const std::filesystem::path &outbox_root,
                                  std::string_view zone, std::string_view name, std::int64_t generation,
                                  std::size_t maximum, std::uint64_t read_budget);
} // namespace seamless::zone
