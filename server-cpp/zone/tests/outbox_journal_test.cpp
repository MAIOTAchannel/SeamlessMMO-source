#include <cstdlib>
#include <fstream>
#include <future>
#include <gtest/gtest.h>
#include <seamless/zone/outbox_journal.hpp>
using namespace seamless::zone;
namespace {
class ZoneDurableOutboxTest : public testing::Test {
  protected:
    void SetUp() override {
        char temp[] = "/tmp/zone-journal-XXXXXX";
        ASSERT_NE(mkdtemp(temp), nullptr);
        root = temp;
    }
    void TearDown() override { std::filesystem::remove_all(root); }
    std::unique_ptr<OutboxJournal> open(bool create = true) {
        return std::make_unique<OutboxJournal>(root, id, limits, authority, create);
    }
    seamless::gameshared::ZoneProgressEvent event(int i = 1) const {
        std::string guid = "00000000-0000-0000-0000-00000000000" + std::to_string(i);
        return {seamless::gameshared::ZoneProgressEventKind::zone_visited,
                guid,
                id.user,
                id.epoch,
                id.placement,
                1,
                id.zone,
                guid,
                ""};
    }
    std::filesystem::path root;
    OutboxIdentity id{"試験", 7, "user", 9, "11111111-1111-4111-8111-111111111111"};
    JournalLimits limits{2, 32768, 100, 65536};
    bool current = true;
    JournalAuthority authority{[this] { return current; }, {}, LeaseMode::active, [this] { return current; }, {}};
};
TEST_F(ZoneDurableOutboxTest, ExactReservationAndAge) {
    auto box = open();
    auto h = box->state().reserved;
    auto r = box->reserve(event(), 100);
    ASSERT_TRUE(r);
    EXPECT_GT(box->state().reserved, h);
    EXPECT_THROW(box->seal(), std::invalid_argument);
    box->commit(*r, 100);
    EXPECT_FALSE(box->reserve(event(2), 99));
    EXPECT_FALSE(box->reserve(event(2), 200));
    auto r2 = box->reserve(event(2), 199);
    ASSERT_TRUE(r2);
    EXPECT_FALSE(box->reserve(event(3), 199));
    EXPECT_THROW(box->commit(*r2, 200), std::invalid_argument);
    box->cancel(*r2);
    EXPECT_THROW(box->commit(*r, 101), std::invalid_argument);
}
TEST_F(ZoneDurableOutboxTest, RecoveryModeAndRecordedIds) {
    auto box = open();
    auto e = event();
    auto r = box->reserve(e, 0);
    ASSERT_TRUE(r);
    auto bytes = box->commit(*r, 0);
    EXPECT_THROW(box->acknowledge(TerminalAck::validated(e, true, "UnknownEnemy", e.event_id)),
                 std::invalid_argument);
    EXPECT_THROW(TerminalAck::validated(e, false, "Ok", e.event_id), std::invalid_argument);
    EXPECT_THROW(TerminalAck::validated(e, true, "Ok", "wrong"), std::invalid_argument);
    auto wrong_kind = e;
    wrong_kind.kind = seamless::gameshared::ZoneProgressEventKind::enemy_killed;
    EXPECT_THROW(box->acknowledge(TerminalAck::validated(wrong_kind, true, "Ok", e.event_id)),
                 std::invalid_argument);
    box->acknowledge(TerminalAck::validated(e, true, "NoChange", e.event_id));
    box.reset();
    box = open(false);
    auto duplicate = box->reserve(e, 1);
    ASSERT_TRUE(duplicate);
    EXPECT_THROW(box->commit(*duplicate, 1), std::invalid_argument);
    box->cancel(*duplicate);
    box.reset();
    authority.mode = LeaseMode::recovery;
    EXPECT_THROW(open(), std::invalid_argument);
    box = open(false);
    EXPECT_FALSE(box->reserve(e, 2));
    EXPECT_THROW(box->enqueue(bytes, 2), std::invalid_argument);
    box->seal();
    EXPECT_TRUE(box->state().sealed);
}
TEST_F(ZoneDurableOutboxTest, SealThenTerminalAckDrainsInOrder) {
    auto box = open();
    auto first = event(), second = event(2);
    box->commit(*box->reserve(first, 1), 1);
    box->commit(*box->reserve(second, 2), 2);
    second.event_sequence = 2;
    box->seal();
    box.reset();
    box = open(false);
    EXPECT_THROW(box->acknowledge(TerminalAck::validated(second, true, "Ok", second.event_id)),
                 std::invalid_argument);
    box->acknowledge(TerminalAck::validated(first, true, "Ok", first.event_id));
    box->acknowledge(TerminalAck::validated(second, true, "Ok", second.event_id));
    box.reset();
    auto state = open(false)->state();
    EXPECT_EQ(state.last_event, 2);
    EXPECT_EQ(state.issued.size(), 2U);
    EXPECT_EQ(state.sequence, 5);
    EXPECT_EQ(state.reserved, 0);
    EXPECT_TRUE(state.pending.empty());
}
TEST_F(ZoneDurableOutboxTest, PostFlushFenceRetainsExactBytes) {
    bool armed = false;
    authority.boundary = [&](JournalBoundary b) {
        if (armed && b == JournalBoundary::after_sync)
            current = false;
    };
    auto box = open();
    auto r = box->reserve(event(), 1);
    ASSERT_TRUE(r);
    armed = true;
    EXPECT_THROW(box->commit(*r, 1), PersistedButFenced);
    box.reset();
    current = true;
    armed = false;
    box = open(false);
    EXPECT_EQ(box->state().pending.at(0).bytes, *seamless::gameshared::encode_zone_progress_event(event()));
}
TEST_F(ZoneDurableOutboxTest, FlushedEventIsNotAcknowledgedOnACachedLeaseAnswer) {
    int remote = 0;
    bool held = true;
    authority.capture_remote = [&](auto) {
        ++remote;
        return held ? std::optional(LeaseProof{}) : std::nullopt;
    };
    auto box = open();
    EXPECT_EQ(remote, 1); // The header frame.
    auto r = box->reserve(event(), 1);
    ASSERT_TRUE(r);
    held = false; // verify() still succeeds.
    EXPECT_THROW(box->commit(*r, 1), PersistedButFenced);
    EXPECT_EQ(remote, 2);
}
TEST_F(ZoneDurableOutboxTest, FrameThreadDoesNotWaitForFlush) {
    std::promise<void> waiting, release;
    bool armed = false;
    authority.boundary = [&](JournalBoundary b) {
        if (armed && b == JournalBoundary::after_write) {
            waiting.set_value();
            release.get_future().wait();
        }
    };
    auto box = open();
    auto reservation = box->reserve(event(), 1);
    ASSERT_TRUE(reservation);
    armed = true;
    auto job = std::async(std::launch::async, [&] { return box->commit(*reservation, 1); });
    waiting.get_future().wait();
    auto attempt = std::async(std::launch::async, [&] { return box->reserve(event(2), 2); });
    EXPECT_EQ(attempt.wait_for(std::chrono::seconds(1)), std::future_status::ready);
    release.set_value();
    EXPECT_FALSE(attempt.get());
    job.get();
}
TEST_F(ZoneDurableOutboxTest, CapacityReservesSpaceForSealAndAck) {
    auto initial = open();
    auto header_length = initial->state().length;
    initial.reset();
    auto payload = seamless::gameshared::encode_zone_progress_event(event())->size();
    limits.payload_bytes = static_cast<std::int64_t>(payload);
    limits.journal_bytes = header_length + 118 + 290 + 154 + limits.payload_bytes;
    root = root / "exact";
    std::filesystem::create_directory(root);
    auto box = open();
    auto r = box->reserve(event(), 0);
    ASSERT_TRUE(r);
    box->commit(*r, 0);
    EXPECT_FALSE(box->reserve(event(2), 1));
    box->seal();
    box->acknowledge(TerminalAck::validated(event(), true, "Ok", event().event_id));
    EXPECT_EQ(box->state().reserved, 0);
    box.reset();
    --limits.journal_bytes;
    EXPECT_THROW(open(false), std::invalid_argument);
    std::filesystem::remove_all(root);
    root = root.parent_path();
}
TEST_F(ZoneDurableOutboxTest, InvalidTextAndLongUnicode) {
    auto box = open();
    auto e = event();
    e.kind = seamless::gameshared::ZoneProgressEventKind::enemy_killed;
    e.transfer_id.clear();
    e.enemy_id = std::string(125, 'a') + "敵";
    e.event_id.clear();
    auto r = box->reserve(e, 42);
    ASSERT_TRUE(r);
    box->commit(*r, 42);
    e.enemy_id += "x";
    EXPECT_FALSE(box->reserve(e, 42));
    e.enemy_id = "\xed\xa0\x80";
    EXPECT_FALSE(box->reserve(e, 42));
}
TEST_F(ZoneDurableOutboxTest, TransportRequiresTwoIdenticalProofs) {
    LeaseProof p{id, LeaseMode::active, "holder", "request", 7, 10000};
    int calls = 0;
    bool swap = false;
    authority.capture = [&](std::chrono::milliseconds minimum) -> std::optional<LeaseProof> {
        EXPECT_EQ(minimum, std::chrono::seconds(11));
        ++calls;
        if (swap && calls == 2)
            ++p.token;
        return p;
    };
    auto box = open();
    auto e = event();
    auto r = box->reserve(e, 1);
    ASSERT_TRUE(r);
    auto bytes = box->commit(*r, 1);
    auto result = box->transport_read();
    ASSERT_TRUE(result);
    EXPECT_EQ(bytes, result->first.bytes);
    EXPECT_EQ(result->second.token, 7);
    EXPECT_EQ(calls, 2);
    calls = 0;
    swap = true;
    EXPECT_THROW(box->transport_read(), std::invalid_argument);
}
TEST_F(ZoneDurableOutboxTest, RepairAuthorityBeforeAndAfterTruncation) {
    auto box = open();
    box->seal();
    box.reset();
    auto path = root / (outbox_digest(id) + ".outbox");
    std::ofstream(path, std::ios::app) << "torn";
    auto original = std::filesystem::file_size(path);
    int checks = 0;
    authority.verify = [&] { return ++checks != 2; };
    EXPECT_THROW(open(false), std::runtime_error);
    EXPECT_EQ(std::filesystem::file_size(path), original);
    checks = 0;
    authority.verify = [&] { return ++checks != 4; };
    EXPECT_THROW(open(false), std::runtime_error);
    EXPECT_EQ(std::filesystem::file_size(path), original - 4);
}
TEST_F(ZoneDurableOutboxTest, LostLeaseAfterAcknowledgementOrSeal) {
    for (bool ack : {true, false}) {
        auto parent = root;
        root /= ack ? "ack" : "seal";
        std::filesystem::create_directory(root);
        bool armed = false;
        current = true;
        authority.boundary = [&](auto b) {
            if (armed && b == JournalBoundary::after_sync)
                current = false;
        };
        auto box = open();
        auto r = box->reserve(event(), 3);
        ASSERT_TRUE(r);
        box->commit(*r, 3);
        armed = true;
        if (ack)
            EXPECT_THROW(box->acknowledge(TerminalAck::validated(event(), true, "Ok", event().event_id)),
                         std::runtime_error);
        else
            EXPECT_THROW(box->seal(), std::runtime_error);
        box.reset();
        current = true;
        armed = false;
        box = open(false);
        EXPECT_EQ(box->state().pending.size(), ack ? 0U : 1U);
        EXPECT_EQ(box->state().sealed, !ack);
        root = parent;
    }
}
TEST_F(ZoneDurableOutboxTest, InspectionBoundedByFrameBytesDeadlineAndCancellation) {
    auto box = open();
    box->seal();
    auto raw = read_outbox_snapshot(root, outbox_digest(id), false, limits.journal_bytes);
    JournalInspectionBounds bounds{raw.size(), 2, std::chrono::steady_clock::time_point::max()};
    EXPECT_TRUE(inspect_journal(raw, id, limits, &bounds).sealed);
    --bounds.max_frames;
    EXPECT_THROW(inspect_journal(raw, id, limits, &bounds), JournalInspectionLimit);
    ++bounds.max_frames;
    --bounds.max_input;
    EXPECT_THROW(inspect_journal(raw, id, limits, &bounds), JournalInspectionLimit);
    ++bounds.max_input;
    std::stop_source cancel;
    bounds.cancellation = cancel.get_token();
    cancel.request_stop();
    EXPECT_THROW(inspect_journal(raw, id, limits, &bounds), JournalInspectionLimit);
    bounds.cancellation = {};
    bounds.deadline = std::chrono::steady_clock::now();
    EXPECT_THROW(inspect_journal(raw, id, limits, &bounds), JournalInspectionLimit);
}
} // namespace
