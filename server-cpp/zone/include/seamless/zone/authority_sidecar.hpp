#pragma once
#include <optional>
#include <seamless/gameshared/lifecycle_authority.hpp>
#include <seamless/gameshared/zone_transfer.hpp>
#include <seamless/zone/outbox_journal.hpp>

namespace seamless::zone {
// Stored bytes belong to the checkpoint. All record fields and their wire format belong to gameshared.
struct AuthorityRecord : gameshared::ZoneLifecycleAuthorityRecord {
    std::string bytes;
};
std::string encode_authority(const gameshared::ZoneLifecycleAuthorityRecord &record,
                             const OutboxIdentity &identity);
AuthorityRecord decode_authority(std::string_view bytes, const OutboxIdentity &identity);
bool legal_descendant(const gameshared::ZoneLifecycleAuthorityRecord &previous,
                      const gameshared::ZoneLifecycleAuthorityRecord &next);
enum class AuthorityLoad { valid, recovery_required, corrupt };
struct AuthorityCheckpoint {
    AuthorityLoad status{AuthorityLoad::recovery_required};
    int active{-1};
    std::optional<AuthorityRecord> current, previous;
    bool proves(std::int64_t generation, std::string_view encoded, std::string_view digest) const;
};
AuthorityCheckpoint inspect_authority(std::string_view file, const OutboxIdentity &);
AuthorityCheckpoint probe_authority(std::string_view file, std::string_view filename_digest);
class AuthorityPersistedButFenced : public std::runtime_error {
  public:
    explicit AuthorityPersistedButFenced(int completed_boundary)
        : std::runtime_error("authority persisted but fenced"), boundary(completed_boundary) {}
    int boundary;
};
class AuthoritySidecar {
  public:
    AuthoritySidecar(const std::filesystem::path &root, OutboxIdentity identity, std::function<LeaseProof()> proof,
                     bool create, int maximum_authorities = 1, std::int64_t disk_budget = 29130,
                     std::function<void(int, bool)> boundary = {},
                     std::function<LeaseProof()> flushed_proof = {});
    ~AuthoritySidecar();
    AuthoritySidecar(const AuthoritySidecar &) = delete;
    AuthoritySidecar &operator=(const AuthoritySidecar &) = delete;
    void persist(std::string_view record, const std::function<void(int, bool)> &boundary = {});
    AuthorityCheckpoint checkpoint() const { return checkpoint_; }

  private:
    OutboxIdentity identity_;
    std::function<LeaseProof()> proof_;
    // Asked after the commit footer is flushed, bypassing the verification cache that proof_ may use. It does
    // not detect every takeover (see OutboxLease::refresh). The flock on fd_ excludes a writer on this host.
    std::function<LeaseProof()> flushed_proof_;
    std::function<void(int, bool)> boundary_;
    AuthorityCheckpoint checkpoint_;
    std::filesystem::path root_;
    bool create_;
    int fd_{-1};
};
} // namespace seamless::zone
