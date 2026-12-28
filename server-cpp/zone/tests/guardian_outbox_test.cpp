#include <cstdlib>
#include <fstream>
#include <gtest/gtest.h>
#include <seamless/zone/guardian_outbox.hpp>

namespace {
using namespace seamless::zone;
class GuardianKillOutboxTest : public testing::Test {
  protected:
    void SetUp() override {
        char dir[] = "/tmp/guardian-XXXXXX";
        ASSERT_NE(mkdtemp(dir), nullptr);
        root = dir;
        path = guardian_outbox_path(root, "trail", "instance");
    }
    void TearDown() override { std::filesystem::remove_all(root); }
    std::filesystem::path root, path;
    GuardianKill kill{"trail", "instance", "trail:instance", "zone-current", "user-a", 900, 1, 100};
};
TEST_F(GuardianKillOutboxTest, InterleavedSequencesSurviveRestart) {
    GuardianOutbox first(path);
    EXPECT_EQ(first.append(kill, 1000), 1);
    kill.user = "user-b";
    EXPECT_EQ(first.append(kill, 1001), 2);
    kill.user = "user-a";
    EXPECT_EQ(first.append(kill, 1002), 3);
    GuardianOutbox loaded(path);
    ASSERT_TRUE(loaded.operational());
    kill.user = "user-b";
    EXPECT_EQ(loaded.append(kill, 1003), 4);
    auto due = loaded.due(1003);
    ASSERT_EQ(due.size(), 4U);
    for (std::size_t i = 0; i < due.size(); ++i)
        EXPECT_EQ(due[i].at("PlayerSequence").as_int64(), std::int64_t(i / 2 + 1));
    EXPECT_EQ(due[0].at("PlayerStreamId"), due[2].at("PlayerStreamId"));
    EXPECT_NE(due[0].at("PlayerStreamId"), due[1].at("PlayerStreamId"));
    EXPECT_FALSE(loaded.ack("wrong", 1, 1004));
    EXPECT_TRUE(loaded.ack(kill.producer, 1, 1004));
    loaded.mark_attempt(2, 1005);
    EXPECT_EQ(GuardianOutbox(path).due(2004).size(), 2U);
    EXPECT_EQ(GuardianOutbox(path).due(2005).size(), 3U);
}
TEST_F(GuardianKillOutboxTest, LegacyMigrationAndQuarantine) {
    std::filesystem::create_directories(path.parent_path());
    std::ofstream(path) << R"({"NextSequence":2,"NextPlayerSequences":{"user-a":7},"Pending":[]})";
    GuardianOutbox loaded(path);
    ASSERT_TRUE(loaded.operational());
    loaded.append(kill, 1000);
    const auto e = loaded.due(1000).at(0);
    EXPECT_EQ(e.at("PlayerSequence").as_int64(), 7);
    EXPECT_EQ(e.at("PlayerStreamId").as_string(), "legacy-user-a");
    std::ofstream(path) << "!";
    GuardianOutbox bad(path);
    EXPECT_FALSE(bad.operational());
    EXPECT_THROW(bad.append(kill, 10), std::invalid_argument);
    EXPECT_FALSE(std::filesystem::exists(path));
}
} // namespace
