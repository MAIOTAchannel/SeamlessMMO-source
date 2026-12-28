#pragma once
#include "outbox_journal_files.hpp"
#include <seamless/common/crypto.hpp>
#include <cerrno>
#include <fcntl.h>
#include <system_error>
#include <unistd.h>

namespace seamless::zone {
// ZoneOutboxStorageLocator.Probe runs before constructing the lease client or registering admission.
inline void probe_outbox_storage(const std::filesystem::path& root) {
    auto name = ".zone-outbox-probe-" + common::make_guid().value();
    struct Descriptor {
        int fd;
        ~Descriptor() { if (fd >= 0) ::close(fd); }
    };
    Descriptor directory{open_outbox_directory(root)};
    Descriptor file{::openat(directory.fd, name.c_str(), O_CREAT | O_EXCL | O_RDWR | O_SYNC | O_CLOEXEC, 0600)};
    if (file.fd < 0) throw std::system_error(errno, std::generic_category(), "create outbox probe");
    int error = 0;
    const char byte = 0;
    ssize_t written;
    do { written = ::write(file.fd, &byte, 1); } while (written < 0 && errno == EINTR);
    if (written != 1) error = written < 0 ? errno : EIO;
    else if (::fsync(file.fd) < 0) error = errno;
    if (::close(file.fd) < 0 && !error) error = errno;
    file.fd = -1;
    if (::unlinkat(directory.fd, name.c_str(), 0) < 0 && !error) error = errno;
    if (error) throw std::system_error(error, std::generic_category(), "probe outbox storage");
}
}
