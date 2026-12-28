#include <bit>
#include <cerrno>
#include <seamless/zone/authority_sidecar.hpp>
#include <stdexcept>
#include <sys/stat.h>
#include <system_error>
#include <unistd.h>

namespace seamless::zone {
namespace {
using I = std::int64_t;
constexpr int max_body = gameshared::ZoneLifecycleAuthorityCodec::maximum_encoded_authority_record_bytes;
constexpr int header = 64, footer = 132, slot = header + max_body + footer;
constexpr std::uint32_t marker = 0xc04d17ed;
void insist(bool v) {
    if (!v)
        throw std::invalid_argument("invalid authority sidecar");
}
void io(bool v) {
    if (!v)
        throw std::system_error(errno, std::generic_category(), "authority I/O");
}
void put(std::string &s, int offset, std::uint64_t v, int n) {
    for (int i = 0; i < n; ++i)
        s[static_cast<std::size_t>(offset + i)] = static_cast<char>(v >> ((n - 1 - i) * 8));
}
I get(std::string_view s, int offset, int n) {
    std::uint64_t v = 0;
    for (unsigned char c : s.substr(static_cast<std::size_t>(offset), static_cast<std::size_t>(n)))
        v = (v << 8) | c;
    return std::bit_cast<I>(v);
}
std::string identity_hash(const OutboxIdentity &id) {
    auto hex = outbox_digest(id);
    std::string result;
    for (std::size_t i = 0; i < hex.size(); i += 2)
        result.push_back(static_cast<char>(std::stoi(hex.substr(i, 2), nullptr, 16)));
    return result;
}
std::string block(bool commit, std::string_view hash, const AuthorityRecord &record) {
    std::string s(commit ? footer : header, 0);
    s.replace(0, 8, commit ? "ZLAUTHF1" : "ZLAUTHH1");
    put(s, 8, 1, 4);
    put(s, 12, s.size(), 4);
    put(s, 16, record.bytes.size(), 4);
    put(s, commit ? 24 : 20, static_cast<std::uint64_t>(record.generation), 8);
    s.replace(commit ? 32 : 28, 32, hash);
    if (commit) {
        s.replace(64, 32, journal_sha256(record.bytes));
        put(s, 96, marker, 4);
        s.replace(100, 32, journal_sha256(std::string_view(s).substr(0, 100)));
    }
    return s;
}
std::optional<AuthorityRecord> read_slot(std::string_view data, std::string_view hash,
                                         const OutboxIdentity *expected) {
    auto f = data.substr(slot - footer);
    if (!f.starts_with("ZLAUTHF1") || get(f, 8, 4) != 1 || get(f, 12, 4) != footer ||
        get(f, 96, 4) != marker || get(f, 20, 4) != 0 || journal_sha256(f.substr(0, 100)) != f.substr(100))
        return {};
    auto n = get(f, 16, 4);
    insist(n > 0 && n <= max_body && hash == f.substr(32, 32));
    auto body = data.substr(header, static_cast<std::size_t>(n));
    insist(journal_sha256(body) == f.substr(64, 32));
    auto decoded = gameshared::ZoneLifecycleAuthorityCodec::decode(body);
    insist(decoded.has_value());
    auto p = gameshared::lifecycle_placement_identity(decoded->original_c2);
    OutboxIdentity id{p.zone_id, p.zone_generation, p.user_id, p.session_epoch, p.placement_id};
    insist(identity_hash(id) == hash &&
           (!expected || (expected->zone == id.zone && expected->generation == id.generation &&
                          expected->user == id.user && expected->epoch == id.epoch &&
                          expected->placement == id.placement)));
    AuthorityRecord record{std::move(*decoded), std::string(body)};
    insist(encode_authority(record, id) == body);
    insist(record.generation == get(f, 24, 8) && block(false, hash, record) == data.substr(0, header));
    return record;
}
bool exact(const OutboxIdentity &a, const OutboxIdentity &b) {
    return a.zone == b.zone && a.user == b.user && a.generation == b.generation && a.epoch == b.epoch &&
           a.placement == b.placement;
}
} // namespace
bool AuthorityCheckpoint::proves(std::int64_t generation, std::string_view encoded,
                                 std::string_view digest) const {
    if (status != AuthorityLoad::valid)
        return false;
    auto matches = [&](const std::optional<AuthorityRecord> &record) {
        return record && record->generation == generation && record->bytes == encoded &&
               journal_sha256(encoded) == digest;
    };
    return matches(current) || matches(previous);
}
static AuthorityCheckpoint inspect_slots(std::string_view file, std::string_view hash,
                                         const OutboxIdentity *id) {
    AuthorityCheckpoint cp;
    if (file.empty())
        return cp;
    try {
        insist(file.size() == 2 * slot);

        auto first = read_slot(file.substr(0, slot), hash, id),
             second = read_slot(file.substr(slot), hash, id);
        if (!first && !second)
            return cp;
        if (first && second && first->generation == second->generation) {
            insist(first->bytes == second->bytes);
            second.reset();
        }
        cp.active = second && (!first || second->generation > first->generation) ? 1 : 0;
        if (cp.active == 1)
            std::swap(first, second);
        if (second)
            insist(legal_descendant(*second, *first));
        cp.current = std::move(first);
        cp.previous = std::move(second);
        cp.status = AuthorityLoad::valid;
    } catch (const std::invalid_argument &) {
        cp = {};
        cp.status = AuthorityLoad::corrupt;
    }
    return cp;
}
AuthorityCheckpoint inspect_authority(std::string_view file, const OutboxIdentity &id) {
    return inspect_slots(file, identity_hash(id), &id);
}
AuthorityCheckpoint probe_authority(std::string_view file, std::string_view hex) {
    if (hex.size() != 64 || hex.find_first_not_of("0123456789abcdef") != hex.npos)
        throw std::invalid_argument("invalid authority filename digest");
    std::string hash;
    for (std::size_t i = 0; i < hex.size(); i += 2)
        hash.push_back(static_cast<char>(std::stoi(std::string(hex.substr(i, 2)), nullptr, 16)));
    return inspect_slots(file, hash, nullptr);
}
AuthoritySidecar::AuthoritySidecar(const std::filesystem::path &root, OutboxIdentity id,
                                   std::function<LeaseProof()> proof, bool create, int maximum_authorities,
                                   I disk_budget, std::function<void(int, bool)> boundary,
                                   std::function<LeaseProof()> flushed_proof)
    : identity_(std::move(id)), proof_(std::move(proof)),
      flushed_proof_(flushed_proof ? std::move(flushed_proof) : proof_), boundary_(std::move(boundary)), root_(root), create_(create) {
    insist(maximum_authorities > 0 && disk_budget >= static_cast<I>(maximum_authorities) * 2 * slot);
    auto p = proof_();
    insist(p.token > 0 && exact(p.identity, identity_));
    if (create_)
        return;
    fd_ = open_authority_file(root, outbox_digest(identity_), false);
    try {

        struct stat st{};
        io(fstat(fd_, &st) == 0);
        insist(st.st_size == 2 * slot);
        std::string bytes(2 * slot, 0);
        std::size_t offset = 0;
        while (offset < bytes.size()) {
            auto n = pread(fd_, bytes.data() + offset, bytes.size() - offset, static_cast<off_t>(offset));
            if (n < 0 && errno == EINTR)
                continue;
            io(n > 0);
            offset += static_cast<std::size_t>(n);
        }
        checkpoint_ = inspect_authority(bytes, identity_);
        insist(checkpoint_.status == AuthorityLoad::valid);
    } catch (...) {
        close(fd_);
        fd_ = -1;
        throw;
    }
}
AuthoritySidecar::~AuthoritySidecar() {
    if (fd_ >= 0)
        close(fd_);
}
void AuthoritySidecar::persist(std::string_view body, const std::function<void(int, bool)> &override_hook) {
    const auto &hook = override_hook ? override_hook : boundary_;
    insist((create_ || fd_ >= 0) && body.size() <= max_body);
    auto record = decode_authority(body, identity_);
    auto initial = proof_();
    insist(initial.token > 0 && exact(initial.identity, identity_));
    if (checkpoint_.current)
        insist(legal_descendant(*checkpoint_.current, record));
    else
        insist(record.generation == 1 &&
               record.phase == gameshared::ZoneLifecycleAuthorityPhase::ready_authorized &&
               record.permit_phase == gameshared::ZoneLifecyclePermitPhase::none &&
               record.operation_intent == gameshared::ZoneLifecycleOperationIntent::none &&
               record.recovery_action == gameshared::ZoneLifecycleRecoveryAction::none &&
               record.outbox.seal_state == gameshared::ZoneLifecycleOutboxSealState::never_opened &&
               record.original_lease.fencing_token == initial.token &&
               record.original_lease.mode == (initial.mode == LeaseMode::active
                                                  ? gameshared::ZoneLifecycleLeaseMode::active
                                                  : gameshared::ZoneLifecycleLeaseMode::recovery));
    int target = checkpoint_.active == 0 ? 1 : 0;
    auto hash = identity_hash(identity_);
    auto write_boundary = [&](int index, int offset, const std::string &bytes) {
        auto verify = [&](const std::function<LeaseProof()> &capture) {
            auto p = capture();
            insist(p.token == initial.token && p.mode == initial.mode && exact(p.identity, identity_));
        };
        verify(proof_);
        std::size_t pos = 0;
        while (pos < bytes.size()) {
            auto n = pwrite(fd_, bytes.data() + pos, bytes.size() - pos,
                            target * slot + offset + static_cast<off_t>(pos));
            if (n < 0 && errno == EINTR)
                continue;
            io(n > 0);
            pos += static_cast<std::size_t>(n);
        }
        if (hook)
            hook(index, false);
        io(fsync(fd_) == 0);
        if (hook)
            hook(index, true);
        try {
            verify(index == 3 ? flushed_proof_ : proof_);
        } catch (...) {
            throw AuthorityPersistedButFenced(index);
        }
    };
    try {
        if (create_) {
            fd_ = open_authority_file(root_, outbox_digest(identity_), true);
            create_ = false;
            io(ftruncate(fd_, 2 * slot) == 0);
        }
        verify_authority_path(root_, outbox_digest(identity_), fd_);
        write_boundary(1, slot - footer, std::string(footer, 0));
        auto area = block(false, hash, record) + record.bytes;
        area.resize(header + max_body, 0);
        write_boundary(2, 0, area);
        write_boundary(3, slot - footer, block(true, hash, record));
        checkpoint_.previous = std::move(checkpoint_.current);
        checkpoint_.current = std::move(record);
        checkpoint_.active = target;
        checkpoint_.status = AuthorityLoad::valid;
    } catch (...) {
        if (fd_ >= 0)
            close(fd_);
        fd_ = -1;
        checkpoint_ = {};
        throw;
    }
}
} // namespace seamless::zone
