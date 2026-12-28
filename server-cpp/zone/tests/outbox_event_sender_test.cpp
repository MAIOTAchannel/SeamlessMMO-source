#include <cstdlib>
#include <future>
#include <gtest/gtest.h>
#include <iomanip>
#include <seamless/zone/outbox_event_sender.hpp>
#include <sstream>
#include <set>

namespace seamless::zone {
TEST(OutboxEventSender, LostTerminalReplaysExactBytesAndOnlyCurrentPeerCanAcknowledge) {
    using namespace gameshared;
    const std::string guid = "01234567-89ab-4cde-8123-0123456789ab";
    const std::string holder = "11111111111141118111111111111111";
    char directory[] = "/tmp/zone-sender-XXXXXX";
    ASSERT_NE(mkdtemp(directory), nullptr);
    struct Cleanup {
        std::filesystem::path root;
        ~Cleanup() { std::filesystem::remove_all(root); }
    } cleanup{directory};
    std::int64_t now = 100;
    PlacementOutboxRuntime runtime(directory, {2, 32768, 100, 65536}, 2, 12, [&](auto id) {
        return JournalAuthority{
            [] { return true; },
            {},
            LeaseMode::active,
            [] { return true; },
            [id, holder](auto) { return LeaseProof{id, LeaseMode::active, holder, holder, 7, 60000}; }};
    });
    PlacementTuple t{2, "session", "user", guid,    3, 4,    guid,      "gateway",
                     5, guid,      holder, "trial", 1, guid, "Initial", ""};
    ZoneLifecycleAuthorityRecord record{};
    record.generation = 1;
    record.role = ZoneLifecycleAuthorityRole::main;
    record.phase = ZoneLifecycleAuthorityPhase::ready_authorized;
    record.original_c2 = t;
    record.permit_phase = ZoneLifecyclePermitPhase::none;
    record.operation_intent = ZoneLifecycleOperationIntent::none;
    record.recovery_action = ZoneLifecycleRecoveryAction::none;
    record.outbox.seal_state = ZoneLifecycleOutboxSealState::never_opened;
    ASSERT_TRUE(runtime.open(record, {}));
    ZoneProgressEvent e{ZoneProgressEventKind::zone_visited, guid, t.user_id, 3, guid, 1, holder, guid, {}};
    auto bytes = encode_zone_progress_event(e).value();
    ASSERT_TRUE(runtime.post(guid, [&](auto &s) { s.journal->enqueue(bytes, 100); }, {}));
    auto pending = [&] {
        const auto end = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (runtime.pending_control(guid) && std::chrono::steady_clock::now() < end) {
            runtime.pump();
            std::this_thread::yield();
        }
        auto view = runtime.current(guid);
        if (!view || runtime.pending_control(guid))
            return SIZE_MAX;
        return static_cast<std::size_t>(view->journal.last_issued_sequence - view->journal.last_acknowledged_sequence);
    };
    ASSERT_EQ(pending(), 1U);
    OutboxLifecycleRegistry registry(2);
    auto peer = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    auto replacement = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    ASSERT_EQ(registry.adopt({t, lifecycle_placement_identity(t)}, peer), LifecycleAdoption::adopted);
    std::vector<OutboxEventSender::Request> sent;
    OutboxEventSender sender(
        runtime, registry,
        {[](auto) { return true; },
         [&](auto, const auto &r) {
             sent.push_back(r);
             return true;
         }},
        OutboxEventSender::packet_validation(), 2, [&] { return now; }, [&] { return guid; });
    ASSERT_TRUE(sender.attach(peer));
    sender.pump();
    ASSERT_EQ(pending(), 1U);
    runtime.pump();
    sender.pump();
    ASSERT_EQ(sent.size(), 1U);
    now += 4999;
    sender.pump();
    ASSERT_EQ(sent.size(), 1U);
    sender.disconnect(peer);
    ASSERT_TRUE(sender.attach(replacement));
    sender.pump();
    ASSERT_EQ(sent.size(), 2U);
    EXPECT_EQ(sent[0].attempt_id, sent[1].attempt_id);
    EXPECT_EQ(sent[0].saved_bytes, sent[1].saved_bytes);
    EXPECT_EQ(std::string(sent[1].saved_bytes.begin(), sent[1].saved_bytes.end()), bytes);
    OutboxEventSender::Terminal terminal{};
    terminal.protocol_version = 2;
    terminal.attempt_id = guid;
    terminal.event_id = guid;
    terminal.placement_id = guid;
    terminal.runtime_generation = 1;
    terminal.fencing_token = 7;
    terminal.event_kind = "ZoneVisited";
    terminal.event_sequence = 1;
    terminal.outcome = "Ok";
    terminal.recorded = true;
    std::ostringstream hex;
    for (unsigned char b : journal_sha256(bytes))
        hex << std::hex << std::setw(2) << std::setfill('0') << int(b);
    terminal.saved_bytes_sha256 = hex.str();
    EXPECT_FALSE(sender.receive(peer, terminal));
    auto wrong = terminal;
    wrong.fencing_token++;
    EXPECT_FALSE(sender.receive(replacement, wrong));
    ASSERT_EQ(pending(), 1U);
    ASSERT_TRUE(sender.receive(replacement, terminal));
    sender.pump();
    ASSERT_EQ(pending(), 0U);
    runtime.pump();
    EXPECT_FALSE(sender.receive(replacement, terminal));
}
} // namespace seamless::zone

namespace seamless::zone {
namespace {
using namespace std::chrono_literals;
using namespace gameshared;
struct SenderReference : testing::Test {
    std::filesystem::path root;
    std::int64_t now = 100, expiry = 11100, token = 7;
    bool reject_refresh{}, capacity = true, throw_capacity{}, invalid_uuid{}, throw_uuid{};
    int attempt = 60, throw_sends{};
    std::unique_ptr<PlacementOutboxRuntime> runtime;
    const std::size_t maximum;
    OutboxLifecycleRegistry registry;
    explicit SenderReference(std::size_t placements = 2) : maximum(placements), registry(placements) {}
    OutboxConnection peer = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    std::vector<OutboxEventSender::Request> sent;
    std::unique_ptr<OutboxEventSender> sender;
    std::vector<PlacementTuple> joins;
    static std::string id(int n) {
        std::ostringstream out;
        out << "00000000-0000-0000-0000-" << std::setw(12) << std::setfill('0') << n;
        return out.str();
    }
    void SetUp() override {
        char temp[] = "/tmp/zone-sender-ref-XXXXXX";
        ASSERT_NE(mkdtemp(temp), nullptr);
        root = temp;
        runtime = std::make_unique<PlacementOutboxRuntime>(
            root, JournalLimits{8, 32768, 3000000000LL, 131072}, maximum, maximum, [this](auto identity) {
                return JournalAuthority{[] { return true; },
                                        {},
                                        LeaseMode::active,
                                        [] { return true; },
                                        [this, identity](auto lead) -> std::optional<LeaseProof> {
                                            if (reject_refresh) {
                                                reject_refresh = false;
                                                return {};
                                            }
                                            if (expiry <= now)
                                                return {};
                                            if (expiry - now < lead.count())
                                                expiry = now + 11000;
                                            return LeaseProof{identity,
                                                              LeaseMode::active,
                                                              "00000000000000000000000000000017",
                                                              "00000000000000000000000000000018",
                                                              token,
                                                              expiry};
                                        }};
            }, std::chrono::steady_clock::now, std::nullopt, nullptr, 1);
        OutboxEventSender::Transport transport{[this](auto) {
                                                   if (throw_capacity)
                                                       throw std::runtime_error("capacity");
                                                   return capacity;
                                               },
                                               [this](auto, const auto &request) {
                                                   if (throw_sends > 0) {
                                                       --throw_sends;
                                                       throw std::runtime_error("send");
                                                   }
                                                   sent.push_back(request);
                                                   return true;
                                               }};
        sender = std::make_unique<OutboxEventSender>(
            *runtime, registry, transport, OutboxEventSender::packet_validation(), maximum, [this] { return now; },
            [this] {
                if (throw_uuid)
                    throw std::runtime_error("attempt");
                return invalid_uuid ? "invalid" : id(attempt++);
            });
        ASSERT_TRUE(sender->attach(peer));
        open(0);
    }
    void TearDown() override {
        sender.reset();
        runtime.reset();
        if (!root.empty())
            std::filesystem::remove_all(root);
    }
    void flush() {
        auto until = std::chrono::steady_clock::now() + 5s;
        for (const auto &j : joins) {
            while (runtime->pending_control(j.placement_id) && std::chrono::steady_clock::now() < until) {
                runtime->pump();
                std::this_thread::yield();
            }
            ASSERT_FALSE(runtime->pending_control(j.placement_id));
        }
    }
    void open(int offset) {
        PlacementTuple j{2,
                         id(11 + offset),
                         "alice",
                         id(12 + offset),
                         2,
                         3,
                         id(14 + offset),
                         "gateway-a",
                         7,
                         id(15 + offset),
                         id(13),
                         "forest",
                         7,
                         id(16 + offset),
                         "Initial",
                         ""};
        ZoneLifecycleAuthorityRecord r{};
        r.generation = 1;
        r.role = ZoneLifecycleAuthorityRole::main;
        r.phase = ZoneLifecycleAuthorityPhase::ready_authorized;
        r.original_c2 = j;
        r.permit_phase = ZoneLifecyclePermitPhase::none;
        r.operation_intent = ZoneLifecycleOperationIntent::none;
        r.recovery_action = ZoneLifecycleRecoveryAction::none;
        r.outbox.seal_state = ZoneLifecycleOutboxSealState::never_opened;
        joins.push_back(j);
        ASSERT_TRUE(runtime->open(r, {}));
        flush();
        ASSERT_EQ(registry.adopt({j, lifecycle_placement_identity(j)}, peer), LifecycleAdoption::adopted);
    }
    void enqueue(int seq = 1, std::size_t placement = 0) {
        const auto &j = joins.at(placement);
        ZoneProgressEvent event{ZoneProgressEventKind::enemy_killed,
                                id(100 + seq),
                                j.user_id,
                                j.session_epoch,
                                j.placement_id,
                                seq,
                                j.zone_id,
                                {},
                                seq == 1 ? "one" : "two"};
        bool saved = false;
        ASSERT_TRUE(runtime->post(
            j.placement_id, [event](auto &s) { s.journal->enqueue(*encode_zone_progress_event(event), 100); },
            [&](const auto &c) { saved = c.success; }));
        flush();
        ASSERT_TRUE(saved);
    }
    void tick() {
        sender->pump();
        flush();
    }
    void start() {
        enqueue();
        tick();
        tick();
        ASSERT_EQ(sent.size(), 1U);
    }
    OutboxEventSender::Terminal terminal(const OutboxEventSender::Request &r) {
        std::string bytes(r.saved_bytes.begin(), r.saved_bytes.end());
        auto ev = decode_zone_progress_event(bytes).value();
        OutboxEventSender::Terminal t{};
        t.protocol_version = 2;
        t.attempt_id = r.attempt_id;
        t.event_id = ev.event_id;
        t.placement_id = ev.placement_id;
        t.runtime_generation = r.runtime_generation;
        t.fencing_token = r.fencing_token;
        t.event_kind = "EnemyKilled";
        t.event_sequence = ev.event_sequence;
        t.outcome = "Ok";
        t.recorded = true;
        std::ostringstream hex;
        for (unsigned char c : journal_sha256(bytes))
            hex << std::hex << std::setw(2) << std::setfill('0') << int(c);
        t.saved_bytes_sha256 = hex.str();
        return t;
    }
    void frozen(const auto &a, const auto &b) {
        EXPECT_EQ(a.saved_bytes, b.saved_bytes);
        EXPECT_EQ(a.attempt_id, b.attempt_id);
        EXPECT_EQ(a.holder_id, b.holder_id);
        EXPECT_EQ(a.request_id, b.request_id);
        EXPECT_EQ(a.fencing_token, b.fencing_token);
    }
};
struct SenderBatch : SenderReference {
    SenderBatch() : SenderReference(20) {}
};
TEST_F(SenderBatch, ProcessesSixteenActionsThenContinuesAtTheNextPlacement) {
    for (int i = 1; i < 20; ++i)
        ASSERT_NO_FATAL_FAILURE(open(i * 100));
    for (std::size_t i = 0; i < 20; ++i)
        ASSERT_NO_FATAL_FAILURE(enqueue(1, i));
    tick(); // Read sixteen journals.
    EXPECT_TRUE(sent.empty());
    tick(); // Read the remaining four and send the first twelve.
    EXPECT_EQ(sent.size(), 12u);
    tick();
    EXPECT_EQ(sent.size(), 20u);
    std::set<std::string> placements;
    for (const auto &packet : sent)
        EXPECT_TRUE(placements.insert(packet.placement_id).second);
}
TEST_F(SenderBatch, AThrowingSendDoesNotStarveTheRestOfTheBatch) {
    ASSERT_NO_FATAL_FAILURE(open(100));
    ASSERT_NO_FATAL_FAILURE(open(200));
    for (std::size_t i = 0; i < 3; ++i)
        ASSERT_NO_FATAL_FAILURE(enqueue(1, i));
    throw_sends = 1;
    tick(); // Read three journals.
    tick(); // The first send throws and the other two still go out.
    ASSERT_EQ(sent.size(), 2u);
    now += 5000;
    tick(); // All three are due: the failed one for the first time, the others as retries.
    ASSERT_EQ(sent.size(), 5u);
    std::map<std::string, int> sends;
    for (const auto &packet : sent)
        ++sends[packet.placement_id];
    EXPECT_EQ(sends.size(), 3u);
}
TEST_F(SenderReference, CachedFlightsReconcileNewAdoptionsAndSenderRetirement) {
    tick();
    EXPECT_EQ(sender->inflight_count(), 1U);
    ASSERT_NO_FATAL_FAILURE(open(20));
    tick();
    EXPECT_EQ(sender->inflight_count(), 2U);

    ASSERT_TRUE(sender->retire(joins[0]));
    EXPECT_EQ(sender->inflight_count(), 1U);
    tick();
    EXPECT_EQ(sender->inflight_count(), 2U);

    ASSERT_TRUE(registry.retire(joins[0]));
    ASSERT_TRUE(sender->retire(joins[0]));
    tick();
    EXPECT_EQ(sender->inflight_count(), 1U);
}
TEST_F(SenderReference, StorageFailureSuppressesRetryWithUnexpiredProof) {
    ASSERT_NO_FATAL_FAILURE(start());
    bool failed = false;
    ASSERT_TRUE(runtime->post(joins[0].placement_id,
                              [](auto &) { throw std::runtime_error("injected storage failure"); },
                              [&](const auto &result) { failed = !result.success; }));
    ASSERT_NO_FATAL_FAILURE(flush());
    ASSERT_TRUE(failed);
    now += 5000;
    ASSERT_GE(sent.front().expires_unix_milliseconds - now, 5000);
    tick();
    EXPECT_EQ(sent.size(), 1U);
}
TEST_F(SenderReference, SealedPlacementRetriesOnlyUntilTheLastEventIsAcknowledged) {
    expiry = now + 30000;
    ASSERT_NO_FATAL_FAILURE(start());
    const auto &placement = joins[0].placement_id;
    bool sealed = false;
    ASSERT_TRUE(runtime->post(placement, [](auto &s) { s.journal->seal(); },
                              [&](const auto &result) { sealed = result.success; }));
    ASSERT_NO_FATAL_FAILURE(flush());
    ASSERT_TRUE(sealed);
    now += 5000;
    tick();
    ASSERT_EQ(sent.size(), 2U);
    frozen(sent[0], sent[1]);

    bool acknowledged = false;
    ASSERT_TRUE(runtime->post(placement, [](auto &s) {
        const auto event = s.journal->state().pending.at(0).event;
        s.journal->acknowledge(TerminalAck::validated(event, true, "Ok", event.event_id));
    }, [&](const auto &result) { acknowledged = result.success; }));
    ASSERT_NO_FATAL_FAILURE(flush());
    ASSERT_TRUE(acknowledged);
    now += 5000;
    tick();
    EXPECT_EQ(sent.size(), 2U);
}
TEST_F(SenderReference, RetriesFrozenEventThenRefreshesOnlyProofAndRejectsOldPeerTerminal) {
    start();
    EXPECT_EQ(sent[0].mode, "Active");
    EXPECT_EQ(sent[0].attempt_id, id(60));
    EXPECT_NE(sent[0].attempt_id, joins[0].admission_attempt_id);
    now += 5000;
    tick();
    ASSERT_EQ(sent.size(), 2U);
    frozen(sent[0], sent[1]);
    now += 5000;
    tick();
    ASSERT_EQ(sent.size(), 2U);
    tick();
    ASSERT_EQ(sent.size(), 3U);
    frozen(sent[0], sent[2]);
    EXPECT_GT(sent[2].expires_unix_milliseconds, sent[0].expires_unix_milliseconds);
    auto old = peer;
    sender->disconnect(old);
    peer = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    ASSERT_TRUE(sender->attach(peer));
    tick();
    ASSERT_EQ(sent.size(), 4U);
    auto receipt = terminal(sent.back());
    EXPECT_FALSE(sender->receive(old, receipt));
    ASSERT_TRUE(sender->receive(peer, receipt));
    tick();
    EXPECT_EQ(runtime->current(joins[0].placement_id)->journal.last_acknowledged_sequence, 1);
}
TEST_F(SenderReference, RejectsWrongTerminalAndRecordedFalseWithoutAcknowledging) {
    start();
    using T = OutboxEventSender::Terminal;
    const std::function<void(T &)> changes[] = {[](auto &t) { t.attempt_id = id(99); },
                                                [](auto &t) { ++t.runtime_generation; },
                                                [](auto &t) { ++t.fencing_token; },
                                                [](auto &t) { t.placement_id = id(98); },
                                                [](auto &t) { t.event_id = id(97); },
                                                [](auto &t) { ++t.event_sequence; },
                                                [](auto &t) { t.event_kind = "ZoneVisited"; },
                                                [](auto &t) { t.saved_bytes_sha256.assign(64, '0'); },
                                                [](auto &t) { t.recorded = false; },
                                                [](auto &t) { t.outcome = "NoChange"; }};
    for (auto &change : changes) {
        auto t = terminal(sent[0]);
        change(t);
        EXPECT_FALSE(sender->receive(peer, t));
    }
    EXPECT_EQ(runtime->current(joins[0].placement_id)->journal.last_acknowledged_sequence, 0);
}
TEST_F(SenderReference, AckBusyRetainsTerminalUntilAHostDrainRetry) {
    start();
    std::promise<void> unblock, entered;
    auto ready = entered.get_future();
    auto gate = unblock.get_future().share();
    auto placement = joins[0].placement_id;
    ASSERT_TRUE(runtime->post(placement,
                              [&entered, gate](auto &) {
                                  entered.set_value();
                                  gate.wait_for(3s);
                              },
                              {}));
    ASSERT_EQ(ready.wait_for(2s), std::future_status::ready);
    ASSERT_TRUE(runtime->post(placement, [](auto &) {}, {}));
    ASSERT_TRUE(sender->receive(peer, terminal(sent[0])));
    sender->pump();
    unblock.set_value();
    flush();
    EXPECT_EQ(runtime->current(placement)->journal.last_acknowledged_sequence, 0);
    now += 5000;
    tick();
    EXPECT_EQ(runtime->current(placement)->journal.last_acknowledged_sequence, 1);
}
TEST_F(SenderReference, CapacityGateAndHostShutdownPreventNewSends) {
    capacity = false;
    enqueue();
    tick();
    tick();
    EXPECT_TRUE(sent.empty());
    capacity = true;
    now += 5000;
    tick();
    ASSERT_EQ(sent.size(), 1U);
    sender->stop();
    runtime->request_stop();
    now += 60000;
    for (int i = 0; i < 4; ++i) {
        runtime->pump();
        sender->pump();
    }
    EXPECT_EQ(sent.size(), 1U);
}
TEST_F(SenderReference, FencingChangeDuringRefreshFailsClosedWithoutAnotherSend) {
    start();
    now += 5000;
    tick();
    ASSERT_EQ(sent.size(), 2U);
    token = 8;
    now += 5000;
    tick();
    tick();
    EXPECT_EQ(sent.size(), 2U);
}
TEST_F(SenderReference, TransientProofRefreshRejectionKeepsThePlacementAndRetriesTheFrozenEvent) {
    start();
    now += 5000;
    tick();
    ASSERT_EQ(sent.size(), 2U);
    reject_refresh = true;
    now += 5000;
    tick();
    EXPECT_TRUE(runtime->current(joins[0].placement_id));
    now += 99;
    tick();
    EXPECT_EQ(sent.size(), 2U);
    ++now;
    tick();
    tick();
    ASSERT_EQ(sent.size(), 3U);
    frozen(sent[0], sent[2]);
}
TEST_F(SenderReference, NextDurableEventUsesNewAttemptAndRejectsThePriorDelayedTerminal) {
    start();
    auto previous = terminal(sent[0]);
    ASSERT_TRUE(sender->receive(peer, previous));
    tick();
    enqueue(2);
    now += 5000;
    tick();
    tick();
    ASSERT_EQ(sent.size(), 2U);
    EXPECT_NE(sent[0].attempt_id, sent[1].attempt_id);
    EXPECT_FALSE(sender->receive(peer, previous));
}
TEST_F(SenderReference, InvalidOrThrowingAttemptSourceFailsClosedWithoutEscapingTheHostPump) {
    invalid_uuid = true;
    enqueue();
    tick();
    tick();
    EXPECT_TRUE(sent.empty());
}
TEST_F(SenderReference, ThrowingAttemptSourceFailsClosedWithoutEscapingTheHostPump) {
    throw_uuid = true;
    enqueue();
    tick();
    tick();
    EXPECT_TRUE(sent.empty());
}
TEST_F(SenderReference, PeerAndCapacityExceptionsAreContainedAsNoSend) {
    throw_capacity = true;
    enqueue();
    tick();
    tick();
    EXPECT_TRUE(sent.empty());
    sender->disconnect(peer);
    peer = std::make_shared<TrustedOutboxConnection>([](auto) -> bool { throw std::runtime_error("peer"); });
    ASSERT_TRUE(sender->attach(peer));
    throw_capacity = false;
    now += 5000;
    tick();
    EXPECT_TRUE(sent.empty());
}
TEST_F(SenderReference, TwoCommittedPlacementsArePumpedRoundRobinWithoutSecondInflightRead) {
    open(30);
    enqueue();
    enqueue(1, 1);
    now += 5000;
    for (int i = 0; i < 4; ++i)
        tick();
    ASSERT_EQ(sent.size(), 2U);
    EXPECT_EQ(terminal(sent[0]).placement_id, joins[0].placement_id);
    EXPECT_EQ(terminal(sent[1]).placement_id, joins[1].placement_id);
    EXPECT_NE(sent[0].attempt_id, sent[1].attempt_id);
    EXPECT_NE(sent[0].saved_bytes, sent[1].saved_bytes);
}
TEST_F(SenderReference, NotifyEventSubmittedWakesIdleSenderWithoutWaitingFiveSeconds) {
    tick();
    EXPECT_TRUE(sent.empty());
    enqueue();
    tick();
    EXPECT_TRUE(sent.empty());
    sender->submitted(joins[0].placement_id);
    tick();
    tick();
    ASSERT_EQ(sent.size(), 1U);
    EXPECT_EQ(terminal(sent[0]).placement_id, joins[0].placement_id);
}
} // namespace
} // namespace seamless::zone
