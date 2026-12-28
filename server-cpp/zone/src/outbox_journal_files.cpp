#include <cerrno>
#include <cstdlib>
#include <fcntl.h>
#include <seamless/zone/outbox_journal_files.hpp>
#include <stdexcept>
#include <sys/file.h>
#include <sys/stat.h>
#include <system_error>
#include <unistd.h>
#include <utility>

namespace seamless::zone {
namespace {
struct Descriptor {
    int fd;
    ~Descriptor() {
        if (fd >= 0)
            ::close(fd);
    }
};
int checked(int result, const char *operation) {
    if (result < 0)
        throw std::system_error(errno, std::generic_category(), operation);
    return result;
}
int open_root(const std::filesystem::path &path) {
    if (!path.is_absolute() || path.native().find('\0') != std::string::npos)
        throw std::invalid_argument("invalid storage root");
    constexpr int flags = O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC;
    Descriptor dir{checked(::open("/", flags), "open root")};
    for (const auto &part : path.relative_path()) {
        if (part.empty() || part == ".")
            continue;
        if (part == "..")
            throw std::invalid_argument("parent path in storage root");
        int next = checked(::openat(dir.fd, part.c_str(), flags), "open storage directory");
        ::close(std::exchange(dir.fd, next));
    }
    return std::exchange(dir.fd, -1);
}
int open_locked(int dir, const std::string &name, int flags) {
    Descriptor file{
        checked(::openat(dir, name.c_str(), flags | O_RDWR | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC, 0600),
                "open outbox file")};
    struct stat statbuf{};
    checked(::fstat(file.fd, &statbuf), "stat outbox file");
    if (!S_ISREG(statbuf.st_mode) || statbuf.st_nlink != 1)
        throw std::runtime_error("outbox requires single-link regular file");
    checked(::flock(file.fd, LOCK_EX | LOCK_NB), "lock outbox file");
    return std::exchange(file.fd, -1);
}
} // namespace
OutboxJournalFiles::OutboxJournalFiles(const std::filesystem::path &root, std::string_view digest, bool create) {
    if (digest.size() != 64 || digest.find_first_not_of("0123456789abcdef") != digest.npos)
        throw std::invalid_argument("invalid outbox digest");
    Descriptor directory{open_root(root)};
    std::string name = std::string(digest) + ".outbox";
    Descriptor guard{open_locked(directory.fd, name + ".lock", O_CREAT)};
    Descriptor journal{open_locked(directory.fd, name, create ? O_CREAT | O_EXCL : 0)};
    if (create)
        checked(::fsync(directory.fd), "sync outbox directory");
    lock_ = std::exchange(guard.fd, -1);
    journal_ = std::exchange(journal.fd, -1);
}
int open_outbox_directory(const std::filesystem::path& root) {
    return open_root(root);
}
std::filesystem::path outbox_storage_root() {
    auto value = std::getenv("ZONE_OUTBOX_STORAGE_ROOT");
    if (!value || !*value)
        throw std::invalid_argument("ZONE_OUTBOX_STORAGE_ROOT is required");
    std::filesystem::path path(value);
    Descriptor verified{open_root(path)};
    return path;
}
std::string read_outbox_snapshot(const std::filesystem::path &root, std::string_view digest, bool lifecycle,
                                 std::uint64_t maximum) {
    if (digest.size() != 64 || digest.find_first_not_of("0123456789abcdef") != digest.npos)
        throw std::invalid_argument("invalid outbox digest");
    Descriptor directory{open_root(root)};
    auto name = std::string(digest) + (lifecycle ? ".lifecycle" : ".outbox");
    Descriptor input{checked(openat(directory.fd, name.c_str(), O_RDONLY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK),
                             "read snapshot")};
    struct stat before{}, after{};
    checked(fstat(input.fd, &before), "stat snapshot");
    if (!S_ISREG(before.st_mode) || before.st_nlink != 1 || before.st_size < 0 ||
        static_cast<std::uint64_t>(before.st_size) > maximum)
        throw std::invalid_argument("invalid snapshot extent");
    std::string bytes(static_cast<std::size_t>(before.st_size), 0);
    std::size_t pos = 0;
    while (pos < bytes.size()) {
        auto count = read(input.fd, bytes.data() + pos, bytes.size() - pos);
        if (count < 0 && errno == EINTR)
            continue;
        if (count <= 0)
            throw std::runtime_error("snapshot changed during read");
        pos += static_cast<std::size_t>(count);
    }
    checked(fstatat(directory.fd, name.c_str(), &after, AT_SYMLINK_NOFOLLOW), "stat snapshot path");
    if (before.st_dev != after.st_dev || before.st_ino != after.st_ino || before.st_size != after.st_size ||
        before.st_ctim.tv_sec != after.st_ctim.tv_sec || before.st_ctim.tv_nsec != after.st_ctim.tv_nsec)
        throw std::runtime_error("snapshot changed during read");
    return bytes;
}
void verify_authority_path(const std::filesystem::path &root, std::string_view digest, int fd) {
    if (digest.size() != 64 || digest.find_first_not_of("0123456789abcdef") != digest.npos)
        throw std::invalid_argument("invalid authority digest");
    Descriptor directory{open_root(root)};
    struct stat held{}, named{};
    checked(fstat(fd, &held), "stat held authority");
    checked(fstatat(directory.fd, (std::string(digest) + ".lifecycle").c_str(), &named, AT_SYMLINK_NOFOLLOW),
            "stat named authority");
    if (named.st_dev != held.st_dev || named.st_ino != held.st_ino || named.st_nlink != 1)
        throw std::runtime_error("authority path changed");
}
int open_authority_file(const std::filesystem::path &root, std::string_view digest, bool create) {
    if (digest.size() != 64 || digest.find_first_not_of("0123456789abcdef") != digest.npos)
        throw std::invalid_argument("invalid authority digest");
    Descriptor directory{open_root(root)};
    Descriptor file{open_locked(directory.fd, std::string(digest) + ".lifecycle", create ? O_CREAT | O_EXCL : 0)};
    if (create)
        checked(::fsync(directory.fd), "sync authority directory");
    return std::exchange(file.fd, -1);
}
OutboxJournalFiles::~OutboxJournalFiles() {
    ::close(journal_);
    ::close(lock_);
}
} // namespace seamless::zone
