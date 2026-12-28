#include <boost/locale/utf.hpp>
#include <dirent.h>
#include <fcntl.h>
#include <seamless/common/auth_token.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/lifecycle_recovery.hpp>
#include <seamless/zone/outbox_discovery.hpp>
#include <sys/stat.h>
#include <unistd.h>
namespace seamless::zone {
namespace {
constexpr std::uint64_t sidecar_bytes = 29130;
constexpr std::string_view suffix = ".lifecycle";
struct CloseDir {
    void operator()(DIR *d) const { closedir(d); }
};
bool has_extension(std::string_view name) {
    if (name.size() < suffix.size())
        return false;
    auto tail = name.substr(name.size() - suffix.size());
    for (std::size_t i = 0; i < tail.size(); i++) {
        char c = tail[i];
        if (c >= 'A' && c <= 'Z')
            c = static_cast<char>(c + 32);
        if (c != suffix[i])
            return false;
    }
    return true;
}
std::string bounded_name(std::string_view name) {
    std::size_t i = 0, units = 0;
    while (i < name.size() && units < 96) {
        auto c = static_cast<unsigned char>(name[i]);
        std::size_t n = c < 128 ? 1 : c < 224 ? 2 : c < 240 ? 3 : 4;
        units += n == 4 ? 2 : 1;
        if (units > 96)
            break;
        i += std::min(n, name.size() - i);
    }
    return std::string(name.substr(0, i));
}
bool valid_registration(std::string_view zone, std::string_view name) {
    std::string guid(zone);
    if (guid.size() == 32) {
        for (std::size_t index : {8U, 13U, 18U, 23U})
            guid.insert(index, 1, '-');
    }
    if (!common::is_guid_d(guid) || guid == common::empty_guid || name.empty() || name.size() > 128)
        return false;
    auto p = name.begin();
    bool content = false;
    while (p != name.end()) {
        auto c = boost::locale::utf::utf_traits<char>::decode(p, name.end());
        if (c == boost::locale::utf::illegal || c == boost::locale::utf::incomplete)
            return false;
        bool space = (c >= 9 && c <= 13) || c == 32 || c == 0x85 || c == 0xa0 || c == 0x1680 ||
                     (c >= 0x2000 && c <= 0x200a) || c == 0x2028 || c == 0x2029 || c == 0x202f ||
                     c == 0x205f || c == 0x3000;
        content |= !space;
    }
    return content;
}
bool safe_journal(const std::filesystem::path &root, const std::string &name) {
    try {
        int fd = open_outbox_directory(root);
        struct stat st{};
        bool regular = fstatat(fd, name.c_str(), &st, AT_SYMLINK_NOFOLLOW) == 0 && S_ISREG(st.st_mode) &&
                       st.st_nlink == 1;
        if (regular) {
            const auto lock = name + ".lock";
            if (fstatat(fd, lock.c_str(), &st, AT_SYMLINK_NOFOLLOW) == 0)
                regular = S_ISREG(st.st_mode) && st.st_nlink == 1;
            else
                regular = errno == ENOENT;
        }
        close(fd);
        return regular;
    } catch (const std::exception &) {
        return false;
    }
}
} // namespace
DiscoveryResult discover_outboxes(const std::filesystem::path &root, const std::filesystem::path &outbox_root,
                                  std::string_view zone, std::string_view name, std::int64_t generation,
                                  std::size_t maximum, std::uint64_t budget) {
    if (!root.is_absolute() || !outbox_root.is_absolute() || !maximum || budget < sidecar_bytes ||
        generation <= 0 || !valid_registration(zone, name))
        throw std::invalid_argument("invalid discovery configuration");
    DiscoveryResult result;
    auto failure = [&](DiscoveryStatus status) {
        result.status = status;
        result.candidates.clear();
        result.diagnostics.clear();
        return std::move(result);
    };
    int fd;
    try {
        fd = open_outbox_directory(root);
    } catch (const std::exception &) {
        return failure(DiscoveryStatus::unsafe_root);
    }
    std::unique_ptr<DIR, CloseDir> dir(fdopendir(fd));
    if (!dir) {
        close(fd);
        return failure(DiscoveryStatus::io_failure);
    }
    std::map<std::string, std::string> seen;
    bool mismatch = false;
    for (;;) {
        errno = 0;
        auto *entry = readdir(dir.get());
        if (!entry) {
            if (errno)
                return failure(DiscoveryStatus::io_failure);
            break;
        }
        std::string file(entry->d_name);
        if (!has_extension(file))
            continue;
        if (++result.charged > maximum)
            return failure(DiscoveryStatus::capacity_exceeded);
        auto issue = [&](DiscoveryIssue kind) { result.diagnostics.emplace_back(kind, bounded_name(file)); };
        auto digest = file.substr(0, file.size() - suffix.size());
        if (!file.ends_with(suffix) || digest.size() != 64 ||
            digest.find_first_not_of("abcdef0123456789") != digest.npos) {
            issue(DiscoveryIssue::malformed_name);
            continue;
        }
        struct stat st{};
        if (fstatat(fd, file.c_str(), &st, AT_SYMLINK_NOFOLLOW) != 0)
            return failure(DiscoveryStatus::io_failure);
        if (S_ISLNK(st.st_mode)) {
            issue(DiscoveryIssue::reparse_point);
            continue;
        }
        if (!S_ISREG(st.st_mode)) {
            issue(DiscoveryIssue::not_a_file);
            continue;
        }
        if (st.st_size != static_cast<off_t>(sidecar_bytes)) {
            issue(DiscoveryIssue::invalid_file_size);
            continue;
        }
        if (result.read_bytes > budget - sidecar_bytes)
            return failure(DiscoveryStatus::capacity_exceeded);
        result.read_bytes += sidecar_bytes;
        AuthorityCheckpoint checkpoint;
        try {
            checkpoint = probe_authority(read_outbox_snapshot(root, digest, true, sidecar_bytes), digest);
        } catch (const std::invalid_argument &) {
            issue(DiscoveryIssue::invalid_authority);
            continue;
        } catch (const std::exception &) {
            return failure(DiscoveryStatus::io_failure);
        }
        if (!checkpoint.current) {
            issue(DiscoveryIssue::invalid_authority);
            continue;
        }
        auto &r = *checkpoint.current;
        auto &c = r.original_c2;
        if (c.zone_name != name) {
            issue(DiscoveryIssue::foreign_zone);
            continue;
        }
        if (c.zone_id != zone || c.zone_generation > generation) {
            issue(DiscoveryIssue::lineage_mismatch);
            mismatch = true;
            continue;
        }
        auto journal = digest + ".outbox";
        if (!safe_journal(outbox_root, journal)) {
            issue(DiscoveryIssue::missing_or_unsafe_outbox);
            continue;
        }
        auto key = gameshared::lifecycle_original_authority_key(c).value();
        auto [it, inserted] = seen.emplace(key, digest);
        if (!inserted) {
            if (it->second == digest)
                continue;
            issue(DiscoveryIssue::duplicate_conflict);
            result.candidates.clear();
            result.status = DiscoveryStatus::ambiguous;
            return result;
        }
        bool cleanup = r.phase == gameshared::ZoneLifecycleAuthorityPhase::confirmed &&
                       r.correlations.recovery_id.empty();
        result.candidates.push_back(
            {root / file, outbox_root / journal, key, digest, cleanup, std::move(checkpoint)});
    }
    if (mismatch) {
        result.candidates.clear();
        result.status = DiscoveryStatus::lineage_unavailable;
    }
    return result;
}
} // namespace seamless::zone
