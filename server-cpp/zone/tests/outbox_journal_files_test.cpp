#include <cstdlib>
#include <filesystem>
#include <gtest/gtest.h>
#include <seamless/zone/outbox_journal_files.hpp>
#include <stdexcept>
#include <sys/wait.h>
#include <system_error>
#include <unistd.h>

namespace {
using seamless::zone::OutboxJournalFiles;
class OutboxFiles : public testing::Test {
  protected:
    void SetUp() override {
        char pattern[] = "/tmp/zone-persist-XXXXXX";
        ASSERT_NE(nullptr, mkdtemp(pattern));
        root = pattern;
    }
    void TearDown() override { std::filesystem::remove_all(root); }
    std::filesystem::path root;
    std::string digest = std::string(64, 'a');
};
TEST_F(OutboxFiles, ConflictingProcessCannotOpen) {
    OutboxJournalFiles owner(root, digest, true);
    const auto child = fork();
    ASSERT_GE(child, 0);
    if (child == 0) {
        try {
            OutboxJournalFiles second(root, digest, false);
        } catch (const std::system_error &e) {
            _exit(e.code().value() == EWOULDBLOCK ? 0 : 2);
        }
        _exit(1);
    }
    int status{};
    ASSERT_EQ(child, waitpid(child, &status, 0));
    ASSERT_TRUE(WIFEXITED(status));
    EXPECT_EQ(0, WEXITSTATUS(status));
}
TEST_F(OutboxFiles, ExitWithoutDestructorsReleasesLocks) {
    const auto child = fork();
    ASSERT_GE(child, 0);
    if (child == 0) {
        try {
            OutboxJournalFiles first(root, digest, true);
            _exit(0);
        } catch (...) {
            _exit(1);
        }
    }
    int status{};
    ASSERT_EQ(child, waitpid(child, &status, 0));
    ASSERT_TRUE(WIFEXITED(status));
    ASSERT_EQ(0, WEXITSTATUS(status));
    EXPECT_NO_THROW(OutboxJournalFiles(root, digest, false));
    EXPECT_THROW(OutboxJournalFiles(root, digest, true), std::system_error);
}
TEST_F(OutboxFiles, RejectsEscapesAndLinks) {
    std::filesystem::create_directory_symlink(root, root / "alias");
    EXPECT_THROW(OutboxJournalFiles(root / "alias", digest, true), std::system_error);
    EXPECT_THROW(OutboxJournalFiles(root / "..", digest, true), std::invalid_argument);
    EXPECT_THROW(OutboxJournalFiles(root, "../x", true), std::invalid_argument);
    std::filesystem::create_symlink("/dev/null", root / (digest + ".outbox.lock"));
    EXPECT_THROW(OutboxJournalFiles(root, digest, true), std::system_error);
}
} // namespace
