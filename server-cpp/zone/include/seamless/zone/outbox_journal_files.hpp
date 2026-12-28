#pragma once
#include <cstdint>
#include <filesystem>
#include <string>
#include <string_view>

namespace seamless::zone {
// Caller closes the returned directory descriptor.
int open_outbox_directory(const std::filesystem::path& root);
std::filesystem::path outbox_storage_root();
std::string read_outbox_snapshot(const std::filesystem::path &root, std::string_view digest, bool lifecycle,
                                 std::uint64_t maximum_bytes);
void verify_authority_path(const std::filesystem::path &root, std::string_view digest, int fd);
int open_authority_file(const std::filesystem::path &root, std::string_view digest, bool create);
// Acquire only after the caller has obtained the placement lease.
class OutboxJournalFiles {
  public:
    OutboxJournalFiles(const std::filesystem::path &root, std::string_view digest, bool create);
    ~OutboxJournalFiles();
    OutboxJournalFiles(const OutboxJournalFiles &) = delete;
    OutboxJournalFiles &operator=(const OutboxJournalFiles &) = delete;
    int journal_fd() const noexcept { return journal_; }

  private:
    int lock_{-1};
    int journal_{-1};
};
} // namespace seamless::zone
