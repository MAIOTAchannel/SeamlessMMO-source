#include <gtest/gtest.h>
#include <fstream>
#include <barrier>
#include <future>
#include "outbox_persistence_test_access.hpp"
#include <seamless/zone/outbox_normal_close.hpp>
#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/zone/outbox_retirement_diagnostics.hpp>
#include <seamless/zone/outbox_source_retirement.hpp>
#include <seamless/zone/outbox_gather_permit.hpp>
namespace seamless::zone {
namespace {
using Event = SourceRetirementEvent;
using Source = SourceRetirementCoordinator;
constexpr auto id = "01234567-89ab-4cde-8123-0123456789ab";
struct Scratch {
    char name[32] = "/tmp/legacy-XXXXXX";
    Scratch() {
        if (!mkdtemp(name))
            throw std::runtime_error("mkdtemp");
    }
    ~Scratch() { std::filesystem::remove_all(name); }
};
class LegacyRetirement : public testing::Test {
  protected:
    Scratch root;
    PlacementTuple tuple{
        2,       "session", "user", id,        2, 3, id, "gateway", 5, id, "11111111111141118111111111111111",
        "trial", 8,         id,     "Initial", ""};
    OutboxConnection peer = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    std::atomic<bool> live{true};
    std::atomic<unsigned> fenced_checks{}, releases{};
    bool dispose_fault{};
    std::chrono::steady_clock::time_point mono{};
    PlacementOutboxRuntime runtime{root.name, {3, 32768, 100, 65536}, 2, 8, [this](auto) {
                                       return JournalAuthority{[this] {
                                                                   if (!live.load()) {
                                                                       ++fenced_checks;
                                                                       return false;
                                                                   }
                                                                   return true;
                                                               },
                                                               {},
                                                               LeaseMode::active,
                                                               [this] {
                                                                   if (!live.load()) {
                                                                       ++fenced_checks;
                                                                       return false;
                                                                   }
                                                                   return true;
                                                               },
                                                               {},
                                                               [this] {
                                                                   ++releases;
                                                                   if (dispose_fault)
                                                                       throw std::runtime_error(
                                                                           "injected lease release fault");
                                                               }};
                                   }, [this]{ return mono; }, std::nullopt, nullptr, 1}; // One thread: tests block the whole worker.
    OutboxLifecycleRegistry registry{2};
    PlacementGatherPermitRegistry gather{runtime, registry, 2, [] { return 100; }};
    PlacementSourceRetirementCoordinator source{runtime, registry, gather, nullptr, 1};
    Source::Request packet = outbox_packet<Source::Request>(tuple);
    std::optional<Source::Receipt> receipt;
    bool replay{};
    auto baseline(SourceRetirementEvent e) {
        return SourceRetirementDiagnostics::snapshot()[static_cast<std::size_t>(e)];
    }
    bool wait(const std::function<bool()> &done) {
        auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(3);
        do {
            runtime.pump();
            source.drain_main_loop();
            if (done())
                return true;
            std::this_thread::yield();
        } while (std::chrono::steady_clock::now() < deadline);
        return false;
    }
    void SetUp() override {
        auto i = gameshared::lifecycle_placement_identity(tuple);
        ASSERT_EQ(registry.adopt({tuple, i}, peer), LifecycleAdoption::adopted);
        std::optional<bool> opened;
        ASSERT_TRUE(
            runtime.open_legacy({i.zone_id, i.zone_generation, i.user_id, i.session_epoch, i.placement_id},
                                true, [&](const auto &c) { opened = c.success; }));
        ASSERT_TRUE(wait([&] { return opened.has_value(); }));
        ASSERT_TRUE(*opened);
        packet.retirement_id = id;
        packet.retirement_reason = "Switch";
        packet.final_event_sequence = 0;
    }
    void seal() {
        std::optional<bool> completed;
        ASSERT_TRUE(runtime.post(
            id, [](auto &s) { s.journal->seal(); }, [&](const auto &c) { completed = c.success; }));
        ASSERT_TRUE(wait([&] { return completed.has_value(); }));
        ASSERT_TRUE(*completed);
    }
    void open_and_seal_tuple() {
        auto second = gameshared::lifecycle_placement_identity(tuple);
        ASSERT_EQ(registry.adopt({tuple, second}, peer), LifecycleAdoption::adopted);
        bool opened = false;
        ASSERT_TRUE(runtime.open_legacy({second.zone_id, second.zone_generation, second.user_id,
                                         second.session_epoch, second.placement_id},
                                        true, [&](const auto &c) { opened = c.success; }));
        ASSERT_TRUE(wait([&] { return opened; }));
        bool sealed = false;
        ASSERT_TRUE(runtime.post(
            second.placement_id, [](auto &s) { s.journal->seal(); }, [&](auto &c) { sealed = c.success; }));
        ASSERT_TRUE(wait([&] { return sealed; }));
        packet = outbox_packet<Source::Request>(tuple);
        packet.retirement_id = tuple.admission_attempt_id;
        packet.retirement_reason = "Switch";
        packet.final_event_sequence = 0;
    }
    bool request() { return source.request(packet, peer, receipt, replay); }
    Source::Confirm confirm() {
        auto p = outbox_packet<Source::Confirm>(tuple);
        p.retirement_id = packet.retirement_id;
        p.retirement_reason = packet.retirement_reason;
        p.final_event_sequence = packet.final_event_sequence;
        p.receipt_id = receipt->receipt_id;
        return p;
    }
};
gameshared::ZoneProgressEvent enemy_event(const PlacementTuple &p) {
    return {gameshared::ZoneProgressEventKind::enemy_killed,
            {},
            p.user_id,
            p.session_epoch,
            p.placement_id,
            0,
            p.zone_id,
            {},
            "enemy"};
}
// Concurrent callers publish commands; only the owner enters the game runtime.
template <class F> void competing_commands(int count, F execute) {
    std::barrier start(count);
    std::mutex queue_lock;
    std::deque<int> queue;
    std::vector<std::jthread> producers;
    for (int index = 0; index < count; ++index) {
        producers.emplace_back([&, index] {
            start.arrive_and_wait();
            std::lock_guard lock(queue_lock);
            queue.push_back(index);
        });
    }
    producers.clear();
    ASSERT_EQ(queue.size(), static_cast<std::size_t>(count));
    for (int index : queue)
        execute(index);
}
TEST_F(LegacyRetirement, CompetingSourceCommandsPhysicallyRetireExactlyOnce) {
    seal();
    auto accepted = 0;
    competing_commands(10, [&](int index) {
        auto competing = packet;
        competing.retirement_id.back() = "0123456789"[index];
        if (source.request(competing, peer, receipt, replay))
            ++accepted;
    });
    ASSERT_EQ(accepted, 1);
    ASSERT_TRUE(wait([&] { return runtime.count() == 0; }));
    EXPECT_EQ(releases.load(), 1U);
    EXPECT_TRUE(source.claim_local_retirement());
    EXPECT_FALSE(source.claim_local_retirement());
}
TEST_F(LegacyRetirement, CompetingEventCommandsSerializeReservationAndEnqueue) {
    // Hold one of the fixture's two data slots throughout admission.
    auto held = runtime.try_reserve_event(enemy_event(tuple), 100);
    ASSERT_TRUE(held);
    int accepted = 0, completions = 0;
    std::optional<gameshared::ZoneProgressEvent> durable;
    std::string winner;
    competing_commands(2, [&](int index) {
        auto event = enemy_event(tuple);
        event.enemy_id = "enemy-" + std::to_string(index);
        if (runtime.submit_event(event, 100, [&](const auto &c) {
                ++completions;
                EXPECT_TRUE(c.success);
                EXPECT_EQ(c.event_outcome, PlacementEventOutcome::durable_enqueued);
                EXPECT_EQ(c.journal.last_issued_sequence, 1);
                durable = c.event;
            })) {
            ++accepted;
            winner = event.enemy_id;
        }
    });
    ASSERT_EQ(accepted, 1);
    ASSERT_TRUE(runtime.try_cancel_reservation(held));
    ASSERT_TRUE(wait([&] { return completions == 1; }));
    ASSERT_TRUE(durable);
    EXPECT_EQ(durable->enemy_id, winner);
    EXPECT_EQ(durable->event_sequence, 1);
    runtime.request_stop();
    ASSERT_TRUE(wait([&] { return runtime.stopped(); }));
    OutboxJournal reopened(root.name,
        {tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, tuple.placement_id}, {3, 32768, 100, 65536},
        {[] { return true; }, {}, LeaseMode::active, [] { return true; }, {}}, false);
    ASSERT_EQ(reopened.state().pending.size(), 1U);
    EXPECT_EQ(reopened.state().pending.front().event, durable.value());
}
TEST_F(LegacyRetirement, EventTicketRejectsForeignAndDoubleUseAndDeliversExactCancel) {
    auto ticket = runtime.try_reserve_event(enemy_event(tuple), 100);
    ASSERT_TRUE(ticket);
    PlacementOutboxRuntime other(root.name, {3, 32768, 100, 65536}, 2, 8,
                                 [](auto) { return JournalAuthority{}; });
    EXPECT_FALSE(other.try_commit_reserved(ticket));
    EXPECT_FALSE(other.try_cancel_reservation(ticket));
    std::optional<PlacementCompletion> canceled;
    ASSERT_TRUE(runtime.try_cancel_reservation(ticket, [&](const auto &c) { canceled = c; }));
    EXPECT_FALSE(runtime.try_commit_reserved(ticket));
    EXPECT_FALSE(runtime.try_cancel_reservation(ticket));
    ASSERT_TRUE(wait([&] { return canceled.has_value(); }));
    EXPECT_EQ(canceled->ticket, ticket);
    EXPECT_TRUE(canceled->success);
    EXPECT_EQ(canceled->event_outcome, PlacementEventOutcome::reservation_canceled);
    EXPECT_FALSE(canceled->event);
    EXPECT_EQ(ticket->state(), PlacementEventTicketState::canceled);
    EXPECT_EQ(canceled->journal.last_issued_sequence, 0);
}
TEST_F(LegacyRetirement, EventTicketCommitsAfterShutdownWithExactEnemyAndSequence) {
    auto expected = enemy_event(tuple);
    auto ticket = runtime.try_reserve_event(expected, 100);
    ASSERT_TRUE(ticket);
    runtime.request_stop();
    ASSERT_FALSE(runtime.try_reserve_event(expected, 100));
    std::optional<PlacementCompletion> result;
    ASSERT_TRUE(runtime.try_commit_reserved(ticket, [&](auto &c) { result = c; }));
    EXPECT_FALSE(runtime.try_cancel_reservation(ticket));
    ASSERT_TRUE(wait([&] { return result.has_value(); }));
    ASSERT_TRUE(result->success);
    EXPECT_EQ(result->ticket, ticket);
    EXPECT_EQ(result->event_outcome, PlacementEventOutcome::durable_enqueued);
    ASSERT_TRUE(result->event);
    ASSERT_FALSE(result->event->event_id.empty());
    expected.event_id = result->event->event_id;
    expected.event_sequence = 1;
    EXPECT_EQ(*result->event, expected);
    EXPECT_EQ(ticket->state(), PlacementEventTicketState::committed);
    EXPECT_EQ(result->journal.last_issued_sequence, 1);
    ASSERT_TRUE(wait([&] { return runtime.stopped(); }));
    const OutboxIdentity identity{tuple.zone_id, tuple.zone_generation, tuple.user_id,
                                  tuple.session_epoch, tuple.placement_id};
    OutboxJournal reopened(root.name, identity, {3, 32768, 100, 65536},
                           {[] { return true; }, {}, LeaseMode::active, [] { return true; }, {}}, false);
    auto saved = reopened.state();
    ASSERT_EQ(saved.pending.size(), 1U);
    EXPECT_EQ(saved.pending.front().event, expected);
}
TEST_F(LegacyRetirement, OpenRejectsUnknownModeAndCapsPlacementsBeforeLeaseAcquisition) {
    OutboxIdentity other{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch,
                         "77777777-7777-4777-8777-777777777777"};
    EXPECT_FALSE(runtime.open_legacy(other, static_cast<PlacementOpenMode>(42), {}));
    EXPECT_EQ(runtime.count(), 1u);
    bool opened = false;
    ASSERT_TRUE(
        runtime.open_legacy(other, PlacementOpenMode::create_new, [&](auto &c) { opened = c.success; }));
    other.placement = "88888888-8888-4888-8888-888888888888";
    EXPECT_FALSE(runtime.open_legacy(other, PlacementOpenMode::create_new, {}));
    ASSERT_TRUE(wait([&] { return opened; }));
    EXPECT_FALSE(runtime.open_legacy(other, PlacementOpenMode::require_existing, {}));
}
TEST_F(LegacyRetirement, QueuedCancelCompletesAfterShutdownGraceWithoutSynthesizingDurableEvent) {
    auto ticket = runtime.try_reserve_event(enemy_event(tuple), 100);
    ASSERT_TRUE(ticket);
    auto &worker = PlacementPersistenceTestAccess::worker(runtime);
    std::promise<void> started, resume;
    auto signal = resume.get_future();
    ASSERT_TRUE(worker.submit({"gate", id}, 1, [&] {
        started.set_value();
        signal.wait();
    }));
    started.get_future().wait();
    unsigned completions = 0;
    bool queued = runtime.try_cancel_reservation(ticket, [&](const auto &result) {
        ++completions;
        EXPECT_TRUE(result.success);
        EXPECT_EQ(result.ticket, ticket);
    });
    runtime.request_stop();
    mono += std::chrono::seconds(6);
    runtime.pump();
    EXPECT_FALSE(runtime.stopped());
    EXPECT_EQ(completions, 0u);
    resume.set_value();
    ASSERT_TRUE(queued);
    ASSERT_TRUE(wait([&] { return runtime.stopped(); }));
    EXPECT_EQ(completions, 1u);
    EXPECT_EQ(ticket->state(), PlacementEventTicketState::canceled);
    OutboxIdentity identity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, id};
    OutboxJournal reopened(root.name, identity, {3, 32768, 100, 65536},
                           {[] { return true; }, {}, LeaseMode::active, [] { return true; }, {}}, false);
    EXPECT_TRUE(reopened.state().pending.empty());
}
TEST_F(LegacyRetirement, ReservedDataDoesNotStarveControlFaultCleanupOrShutdown) {
    Scratch storage;
    std::promise<void> entered, unblock;
    auto gate = unblock.get_future();
    std::atomic<bool> inject{};
    std::atomic<unsigned> released{};
    PlacementOutboxRuntime attached(
        storage.name, {3, 32768, 100, 65536}, 1, 2,
        [&](auto) {
            return JournalAuthority{[] { return true; },
                                    [&](auto boundary) {
                                        if (boundary == JournalBoundary::before_write &&
                                            inject.exchange(false)) {
                                            entered.set_value();
                                            gate.wait();
                                            throw std::runtime_error("injected write failure");
                                        }
                                    },
                                    LeaseMode::active,
                                    [] { return true; },
                                    {},
                                    [&] { ++released; }};
        },
        [&] { return mono; }, PlacementOutboxRuntime::DataLimits{2, 4096});
    OutboxIdentity identity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, id};
    bool opened = false;
    ASSERT_TRUE(attached.open_legacy(identity, true, [&](const auto &c) { opened = c.success; }));
    ASSERT_TRUE(wait([&] {
        attached.pump();
        return opened;
    }));
    auto held = attached.try_reserve_event(enemy_event(tuple), 100);
    ASSERT_TRUE(held);
    inject = true;
    unsigned data{}, control{}, ready{};
    ASSERT_TRUE(attached.submit_event(enemy_event(tuple), 100, [&](const auto &c) {
        ++data;
        EXPECT_FALSE(c.success);
    }));
    entered.get_future().wait();
    bool read = attached.read_oldest(id, [&](const auto &c) {
        ++control;
        EXPECT_FALSE(c.success);
    });
    attached.request_stop([&] { ++ready; });
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(attached), 2u);
    EXPECT_EQ(PlacementPersistenceTestAccess::control_jobs(attached), 1u);
    unblock.set_value();
    ASSERT_TRUE(read);
    ASSERT_TRUE(wait([&] {
        attached.pump();
        return held->state() == PlacementEventTicketState::shutdown_faulted;
    }));
    mono += std::chrono::seconds(5);
    ASSERT_TRUE(wait([&] {
        attached.pump();
        return attached.stopped();
    }));
    EXPECT_EQ(data, 1u);
    EXPECT_EQ(control, 1u);
    EXPECT_EQ(ready, 1u);
    EXPECT_EQ(released, 1u);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(attached), 0);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(attached), 0u);
    EXPECT_EQ(PlacementPersistenceTestAccess::control_jobs(attached), 0u);
}
TEST_F(LegacyRetirement, FatalWithUnusedReservationDoesNotReportCancellationOrWriteAnEvent) {
    auto ticket = runtime.try_reserve_event(enemy_event(tuple), 100);
    ASSERT_TRUE(ticket);
    auto &worker = PlacementPersistenceTestAccess::worker(runtime);
    ASSERT_TRUE(worker.submit({"fatal", id}, 1, [] { throw std::runtime_error("external fault"); }));
    ASSERT_TRUE(wait([&] { return runtime.stopped(); }));
    EXPECT_TRUE(worker.fatal());
    EXPECT_EQ(ticket->state(), PlacementEventTicketState::shutdown_faulted);
    EXPECT_FALSE(runtime.try_cancel_reservation(ticket));
    EXPECT_EQ(releases, 1u);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(runtime), 0u);
}
TEST_F(LegacyRetirement, EventTicketShutdownGraceExpiresWithoutReportingCancel) {
    auto ticket = runtime.try_reserve_event(enemy_event(tuple), 100);
    ASSERT_TRUE(ticket);
    runtime.request_stop();
    mono += std::chrono::milliseconds(4999);
    runtime.pump();
    EXPECT_FALSE(runtime.stopped());
    EXPECT_EQ(ticket->state(), PlacementEventTicketState::reserved);
    mono += std::chrono::milliseconds(1);
    ASSERT_TRUE(wait([&] { return runtime.stopped(); }));
    EXPECT_EQ(ticket->state(), PlacementEventTicketState::shutdown_faulted);
    EXPECT_FALSE(runtime.try_commit_reserved(ticket));
    EXPECT_FALSE(runtime.try_cancel_reservation(ticket));
}
TEST_F(LegacyRetirement, CompletionHoldsDataAndControlCapacityUntilTheCallbackReturns) {
    auto held = runtime.try_reserve_event(enemy_event(tuple), 100);
    ASSERT_TRUE(held);
    int completed = 0;
    ASSERT_TRUE(runtime.submit_event(enemy_event(tuple), 100, [&](auto &c) {
        ++completed;
        EXPECT_TRUE(c.success);
        EXPECT_FALSE(runtime.submit_event(enemy_event(tuple), 101));
        EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(runtime), 2U);
    }));
    ASSERT_TRUE(wait([&] { return completed == 1; }));
    ASSERT_TRUE(runtime.submit_event(enemy_event(tuple), 101, [&](auto &c) {
        ++completed;
        EXPECT_TRUE(c.success);
    }));
    ASSERT_TRUE(runtime.try_cancel_reservation(held));
    ASSERT_TRUE(wait([&] { return completed == 2; }));
    int controls = 0;
    ASSERT_TRUE(runtime.post(
        id, [](auto &) {},
        [&](auto &) {
            ++controls;
            EXPECT_FALSE(runtime.post(id, [](auto &) {}, {}));
        }));
    ASSERT_TRUE(runtime.post(id, [](auto &) {}, [&](auto &) { ++controls; }));
    ASSERT_TRUE(wait([&] { return controls == 2; }));
    EXPECT_TRUE(runtime.post(id, [](auto &) {}, {}));
}
TEST_F(LegacyRetirement, ThrowingCallbackReleasesAllChargesAndDoesNotDiscardOtherCompletions) {
    bool later = false;
    ASSERT_TRUE(
        runtime.submit_event(enemy_event(tuple), 100, [](auto &) { throw std::runtime_error("callback"); }));
    ASSERT_TRUE(wait([&] { return PlacementPersistenceTestAccess::charged_jobs(runtime) == 0; }));
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(runtime), 0);
    ASSERT_TRUE(runtime.submit_event(enemy_event(tuple), 101, [&](auto &c) { later = c.success; }));
    ASSERT_TRUE(wait([&] { return later; }));
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(runtime), 0U);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(runtime), 0);
}
TEST_F(LegacyRetirement, SharedWorkerKeepsOtherOwnersCallbacksAndRunsAfterFirstOwnerShutsDown) {
    auto worker = std::make_shared<PersistenceWorker>(8);
    auto acquire = [](auto) {
        return JournalAuthority{[] { return true; }, {}, LeaseMode::active, [] { return true; }, {}};
    };
    Scratch other_root;
    const JournalLimits limits{3, 32768, 100, 65536};
    auto clock = std::chrono::steady_clock::now;
    PlacementOutboxRuntime first(other_root.name, limits, 1, 8, acquire, clock, {}, worker);
    PlacementOutboxRuntime second(other_root.name, limits, 1, 8, acquire, clock, {}, worker);
    auto saved_id = OutboxIdentity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch,
                                   tuple.placement_id};
    auto other_id = saved_id;
    other_id.placement = "77777777-7777-4777-8777-777777777777";
    bool a = false, b = false;
    ASSERT_TRUE(first.open_legacy(saved_id, true, [&](auto &c) { a = c.success; }));
    ASSERT_TRUE(second.open_legacy(other_id, true, [&](auto &c) { b = c.success; }));
    ASSERT_TRUE(wait([&] {
        first.pump();
        return a;
    }));
    EXPECT_FALSE(b);
    ASSERT_TRUE(wait([&] {
        second.pump();
        return b;
    }));
    first.request_stop();
    ASSERT_TRUE(wait([&] {
        first.pump();
        return first.stopped();
    }));
    EXPECT_FALSE(worker->stopped());
    auto event = enemy_event(tuple);
    event.placement_id = other_id.placement;
    std::optional<PlacementCompletion> result;
    ASSERT_TRUE(second.submit_event(event, 100, [&](auto &c) { result = c; }));
    ASSERT_TRUE(wait([&] {
        second.pump();
        return result.has_value();
    }));
    EXPECT_TRUE(result->success);
    second.request_stop();
    ASSERT_TRUE(wait([&] {
        second.pump();
        return second.stopped();
    }));
    EXPECT_FALSE(worker->stopped());
}
TEST_F(LegacyRetirement, ShutdownQueuesAcceptedEventsInOrderAndReadyRunsLastOnCaller) {
    Scratch storage;
    OutboxIdentity identity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, id};
    const JournalLimits limits{3, 32768, 100, 65536};
    auto frame = std::this_thread::get_id();
    std::thread::id acquired, disposed;
    auto acquire = [&](auto) {
        acquired = std::this_thread::get_id();
        return JournalAuthority{[] {return true; }, {}, LeaseMode::active,
                                [] {return true; }, {}, [&] {disposed=std::this_thread::get_id(); }};
    };
    std::vector<std::string> saved;
    {
        PlacementOutboxRuntime active(storage.name, limits, 1, 8, acquire, std::chrono::steady_clock::now,
                                      PlacementOutboxRuntime::DataLimits{2, 4096}, nullptr, 1);
        bool opened = false;
        ASSERT_TRUE(active.open_legacy(identity, true, [&](const auto &c) {
            opened = c.success;
            EXPECT_EQ(std::this_thread::get_id(), frame);
        }));
        EXPECT_FALSE(opened);
        ASSERT_TRUE(wait([&] {
            active.pump();
            return opened;
        }));
        EXPECT_NE(acquired, frame);
        auto event = enemy_event(tuple);
        auto done = [&](const auto &c) {
            ASSERT_TRUE(c.success);
            ASSERT_TRUE(c.event);
            EXPECT_EQ(std::this_thread::get_id(), frame);
            saved.push_back(gameshared::encode_zone_progress_event(*c.event).value());
        };
        std::promise<void> started, release;
        auto unblocked = release.get_future();
        ASSERT_TRUE(PlacementPersistenceTestAccess::worker(active).submit({"external", "block"}, 1, [&] {
            started.set_value();
            unblocked.wait();
        }));
        started.get_future().wait();
        auto start = std::chrono::steady_clock::now();
        EXPECT_TRUE(active.submit_event(event, 100, done));
        event.enemy_id = "second";
        EXPECT_TRUE(active.submit_event(event, 101, done));
        EXPECT_LT(std::chrono::steady_clock::now() - start, std::chrono::milliseconds(100));
        unsigned stopped = 0;
        active.request_stop([&] {
            ++stopped;
            EXPECT_TRUE(active.stopped());
            EXPECT_EQ(saved.size(), 2u);
            EXPECT_EQ(std::this_thread::get_id(), frame);
        });
        active.request_stop([&] { ADD_FAILURE() << "duplicate shutdown callback"; });
        EXPECT_FALSE(active.stopped());
        EXPECT_FALSE(active.open_legacy(identity, false, {}));
        EXPECT_FALSE(active.submit_event(event, 102, done));
        EXPECT_FALSE(active.read_oldest(id, {}));
        EXPECT_FALSE(active.request_seal(id));
        EXPECT_FALSE(active.request_close(id));
        EXPECT_FALSE(active.acknowledge_terminal(id, {}));
        EXPECT_TRUE(saved.empty());
        EXPECT_EQ(stopped, 0u);
        release.set_value();
        ASSERT_TRUE(wait([&] {
            active.pump();
            return active.stopped();
        }));
        EXPECT_EQ(stopped, 1u);
        EXPECT_EQ(disposed, acquired);
    }
    ASSERT_EQ(saved.size(), 2u);
    PlacementOutboxRuntime reopened(storage.name, limits, 1, 8, acquire);
    bool opened = false;
    ASSERT_TRUE(reopened.open_legacy(identity, false, [&](const auto &c) { opened = c.success; }));
    auto until = [&](auto f) {
        return wait([&] {
            reopened.pump();
            return f();
        });
    };
    ASSERT_TRUE(until([&] { return opened; }));
    for (std::size_t i = 0; i < saved.size(); ++i) {
        std::optional<PlacementCompletion> oldest;
        ASSERT_TRUE(reopened.read_oldest(id, [&](const auto &c) { oldest = c; }));
        ASSERT_TRUE(until([&] { return oldest.has_value(); }));
        ASSERT_TRUE(oldest->event);
        EXPECT_EQ(oldest->saved_bytes, saved[i]);
        EXPECT_EQ(oldest->event->event_sequence, static_cast<long>(i + 1));
        bool acked = false;
        ASSERT_TRUE(reopened.acknowledge_terminal(
            id, TerminalAck::validated(*oldest->event, true, "Ok", oldest->event->event_id),
            [&](const auto &c) { acked = c.success; }));
        ASSERT_TRUE(until([&] { return acked; }));
    }
}
TEST_F(LegacyRetirement, UndeliveredCommitKeepsCapacityAndFatalCannotRewriteDeliveringSuccess) {
    auto event = enemy_event(tuple);
    Scratch storage;
    OutboxIdentity identity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, id};
    auto worker = std::make_shared<PersistenceWorker>(4);
    PlacementOutboxRuntime active(
        storage.name, {4, 32768, 100, 65536}, 1, 4,
        [](auto) {
            return JournalAuthority{[] { return true; }, {}, LeaseMode::active, [] { return true; }, {}};
        },
        std::chrono::steady_clock::now, {}, worker);
    bool opened = false;
    ASSERT_TRUE(active.open_legacy(identity, true, [&](const auto &c) { opened = c.success; }));
    ASSERT_TRUE(wait([&] {
        active.pump();
        return opened;
    }));
    unsigned count = 0;
    ASSERT_TRUE(active.submit_event(event, 100, [&](const auto &c) {
        ++count;
        ASSERT_TRUE(c.success);
        ASSERT_TRUE(c.event);
        auto exact = c.saved_bytes;
        EXPECT_TRUE(
            worker->submit({"outside", "failure"}, 1, [] { throw std::runtime_error("worker fatal"); }));
        EXPECT_TRUE(wait([&] { return worker->stopped(); }));
        EXPECT_TRUE(c.success);
        EXPECT_FALSE(c.worker_stopped);
        EXPECT_EQ(c.saved_bytes, exact);
        EXPECT_EQ(c.event_outcome, PlacementEventOutcome::durable_enqueued);
        EXPECT_GT(PlacementPersistenceTestAccess::charged_bytes(active), 0);
    }));
    std::promise<void> committed;
    auto barrier = committed.get_future();
    ASSERT_TRUE(worker->submit({"outside", "after-commit"}, 1, [&] { committed.set_value(); }));
    ASSERT_EQ(barrier.wait_for(std::chrono::seconds(3)), std::future_status::ready);
    auto journal = std::filesystem::path(storage.name) / (outbox_digest(identity) + ".outbox");
    auto before = std::filesystem::file_size(journal);
    EXPECT_FALSE(active.submit_event(event, 101, {}));
    EXPECT_EQ(std::filesystem::file_size(journal), before);
    EXPECT_EQ(count, 0u);
    ASSERT_TRUE(wait([&] {
        active.pump();
        return active.stopped();
    }));
    EXPECT_EQ(count, 1u);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(active), 0);
}
TEST_F(LegacyRetirement, TwoThousandSubmitDrainCyclesLeaveNoChargesOrQueuedControl) {
    Scratch storage;
    auto identity =
        OutboxIdentity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, id};
    PlacementOutboxRuntime active(
        storage.name, {2100, 4 * 1024 * 1024, 3000000000LL, 4 * 1024 * 1024}, 1, 8,
        [](auto) {
            return JournalAuthority{[] { return true; }, {}, LeaseMode::active, [] { return true; }, {}};
        },
        std::chrono::steady_clock::now, PlacementOutboxRuntime::DataLimits{1, 4096});
    auto until = [&](auto f) {
        return wait([&] {
            active.pump();
            return f();
        });
    };
    bool opened = false;
    ASSERT_TRUE(active.open_legacy(identity, true, [&](const auto &c) { opened = c.success; }));
    ASSERT_TRUE(until([&] { return opened; }));
    for (int i = 0; i < 2000; ++i) {
        auto event = enemy_event(tuple);
        event.enemy_id = "enemy-" + std::to_string(i);
        ASSERT_TRUE(active.submit_event(event, 100 + i, {}));
        ASSERT_TRUE(until([&] { return PlacementPersistenceTestAccess::charged_jobs(active) == 0; }));
    }
    bool first = false, sealed = false;
    ASSERT_TRUE(
        active.read_oldest(id, [&](const auto &c) { first = c.event && c.event->enemy_id == "enemy-0"; }));
    ASSERT_TRUE(until([&] { return first; }));
    ASSERT_TRUE(
        active.request_seal(id, [&](const auto &c) { sealed = c.control == PlacementControl::sealed; }));
    ASSERT_TRUE(until([&] { return sealed; }));
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(active), 0);
    EXPECT_EQ(PlacementPersistenceTestAccess::control_jobs(active), 0u);
}
TEST_F(LegacyRetirement, PersistedButFencedCommitReturnsTheExactPendingBytesWithoutSuccess) {
    Scratch storage;
    auto identity =
        OutboxIdentity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, id};
    const JournalLimits limits{2, 32768, 100, 65536};
    std::atomic<bool> current{true}, armed{};
    auto acquire = [&](auto) {
        return JournalAuthority{[&] { return current.load(); },
                                [&](JournalBoundary b) {
                                    if (b == JournalBoundary::after_sync && armed.exchange(false))
                                        current = false;
                                },
                                LeaseMode::active,
                                [&] { return current.load(); },
                                {}};
    };
    PlacementOutboxRuntime active(storage.name, limits, 1, 4, acquire);
    auto until = [&](auto f) {
        return wait([&] {
            active.pump();
            return f();
        });
    };
    bool opened = false;
    ASSERT_TRUE(active.open_legacy(identity, true, [&](const auto &c) { opened = c.success; }));
    ASSERT_TRUE(until([&] { return opened; }));
    armed = true;
    std::optional<PlacementCompletion> result;
    ASSERT_TRUE(active.submit_event(enemy_event(tuple), 100, [&](const auto &c) { result = c; }));
    ASSERT_TRUE(until([&] { return result.has_value(); }));
    EXPECT_FALSE(result->success);
    EXPECT_EQ(result->event_outcome, PlacementEventOutcome::persisted_but_fenced);
    ASSERT_TRUE(result->event);
    EXPECT_EQ(result->event->event_sequence, 1);
    ASSERT_EQ(gameshared::encode_zone_progress_event(*result->event), result->saved_bytes);
    active.request_stop();
    ASSERT_TRUE(until([&] { return active.stopped(); }));
    current = true;
    OutboxJournal reopened(storage.name, identity, limits, acquire(identity), false);
    ASSERT_EQ(reopened.state().pending.size(), 1u);
    EXPECT_EQ(reopened.state().pending.front().bytes, result->saved_bytes);
}
enum class AdmissionRejection { rejected, exception, worker_stop, byte_budget };
class AtomicAdmission : public LegacyRetirement, public testing::WithParamInterface<AdmissionRejection> {};
TEST_P(AtomicAdmission, ReservationRollsBackBudgetWorkerSlotAndJournalBeforeReturningToCaller) {
    auto which = GetParam();
    Scratch storage;
    std::atomic<unsigned> disposals{};
    std::shared_ptr<PersistenceWorker> worker = std::make_shared<PersistenceWorker>(4);
    auto identity =
        OutboxIdentity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, id};
    auto acquire = [&](auto) {
        return JournalAuthority{[] {return true; }, {}, LeaseMode::active,
                                [] {return true; }, {}, [&] {++disposals; }};
    };
    PlacementOutboxRuntime active(
        storage.name, {3, 32768, 100, 65536}, 1, 4, acquire, std::chrono::steady_clock::now,
        PlacementOutboxRuntime::DataLimits{1, which == AdmissionRejection::byte_budget ? 16 : 4096}, worker);
    bool opened = false;
    ASSERT_TRUE(active.open_legacy(identity, true, [&](const auto &c) { opened = c.success; }));
    ASSERT_TRUE(wait([&] {
        active.pump();
        return opened;
    }));
    const auto journal = std::filesystem::path(storage.name) / (outbox_digest(identity) + ".outbox");
    auto before = std::filesystem::file_size(journal);
    unsigned callbacks = 0, probes = 0;
    auto error = std::make_exception_ptr(std::runtime_error("admission failure"));
    PlacementPersistenceTestAccess::admission_probe(active, [&] {
        ++probes;
        EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(active), 1u);
        EXPECT_GT(PlacementPersistenceTestAccess::charged_bytes(active), 0);
        if (which == AdmissionRejection::exception)
            std::rethrow_exception(error);
        if (which == AdmissionRejection::worker_stop) {
            worker->request_stop();
            return true;
        }
        return false;
    });
    try {
        EXPECT_FALSE(active.submit_event(enemy_event(tuple), 100, [&](const auto &) { ++callbacks; }));
        EXPECT_NE(which, AdmissionRejection::exception);
    } catch (...) {
        EXPECT_EQ(which, AdmissionRejection::exception);
        EXPECT_EQ(std::current_exception(), error);
    }
    EXPECT_EQ(probes, which == AdmissionRejection::byte_budget ? 0u : 1u);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(active), 0u);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(active), 0);
    EXPECT_EQ(std::filesystem::file_size(journal), before);
    EXPECT_EQ(callbacks, 0u);
    if (which != AdmissionRejection::worker_stop && which != AdmissionRejection::byte_budget) {
        PlacementPersistenceTestAccess::admission_probe(active, {});
        ASSERT_TRUE(active.submit_event(enemy_event(tuple), 100, [&](const auto &c) {
            EXPECT_TRUE(c.success);
            ++callbacks;
        }));
        ASSERT_TRUE(wait([&] {
            active.pump();
            return callbacks == 1;
        }));
    }
    active.request_stop();
    ASSERT_TRUE(wait([&] {
        active.pump();
        return active.stopped();
    }));
    EXPECT_EQ(disposals, 1u);
}
INSTANTIATE_TEST_SUITE_P(Original, AtomicAdmission,
                         testing::Values(AdmissionRejection::rejected, AdmissionRejection::exception,
                                         AdmissionRejection::worker_stop, AdmissionRejection::byte_budget));
class JournalControl : public LegacyRetirement, public testing::WithParamInterface<int> {};
TEST_P(JournalControl, ReadsExactOldestSealsInOrderAndReleasesOnlyWithTheOpeningLease) {
    Scratch other;
    auto id2 = OutboxIdentity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, id};
    std::atomic<int> token{1}, released{};
    std::atomic<bool> current{true}, armed{}, frame_io{};
    std::atomic<unsigned> short_checks{}, transport_checks{}, unexpected_checks{};
    auto frame = std::this_thread::get_id();
    JournalLimits limits{3, 32768, 100, 65536};
    auto acquire = [&](OutboxIdentity identity) {
        return JournalAuthority{[&] {
                                    if (std::this_thread::get_id() == frame)
                                        frame_io = true;
                                    return current.load();
                                },
                                [&](JournalBoundary b) {
                                    if (b == JournalBoundary::after_sync && armed.exchange(false))
                                        current = false;
                                },
                                LeaseMode::active,
                                [&] { return current.load(); },
                                [&, identity](auto minimum) -> std::optional<LeaseProof> {
                                    if (minimum == std::chrono::seconds(5)) ++short_checks;
                                    else if (minimum == std::chrono::seconds(11)) ++transport_checks;
                                    else ++unexpected_checks;
                                    if (std::this_thread::get_id() == frame)
                                        frame_io = true;
                                    if (!current)
                                        return {};
                                    return LeaseProof{identity, LeaseMode::active, id, id, token, 200000};
                                },
                                [&] { ++released; }};
    };
    PlacementOutboxRuntime active(other.name, limits, 1, 8, acquire);
    bool opened = false;
    ASSERT_TRUE(active.open_legacy(id2, true, [&](const auto &c) { opened = c.success; }));
    auto until = [&](auto f) {
        return wait([&] {
            active.pump();
            return f();
        });
    };
    ASSERT_TRUE(until([&] { return opened; }));
    std::optional<PlacementCompletion> commit;
    ASSERT_TRUE(active.submit_event(enemy_event(tuple), 100, [&](const auto &c) { commit = c; }));
    std::vector<PlacementCompletion> values;
    auto receive = [&](const auto &c) { values.push_back(c); };
    bool post_seal = GetParam() == 2, post_ack = GetParam() == 3;
    ASSERT_FALSE(active.acknowledge_terminal(id, {}, receive));
    ASSERT_TRUE(until([&] { return commit.has_value(); }));
    ASSERT_TRUE(commit->event);
    ASSERT_TRUE(active.read_oldest(id, receive));
    ASSERT_TRUE(until([&] { return values.size() == 1; }));
    EXPECT_EQ(values[0].control, PlacementControl::read_oldest);
    EXPECT_EQ(values[0].event, commit->event);
    EXPECT_EQ(values[0].saved_bytes, gameshared::encode_zone_progress_event(*commit->event).value());
    ASSERT_TRUE(values[0].transport_proof);
    EXPECT_EQ(values[0].transport_proof->token, 1);
    const auto &proof=*values[0].transport_proof;
    EXPECT_EQ(outbox_digest(proof.identity),outbox_digest(id2));
    EXPECT_EQ(proof.mode,LeaseMode::active);
    EXPECT_EQ(proof.holder,id);
    EXPECT_EQ(proof.request,id);
    EXPECT_EQ(proof.expiry_ms,200000);
    EXPECT_GT(transport_checks.load(),0u);
    short_checks=0; transport_checks=0;
    armed = post_seal;
    ASSERT_TRUE(active.request_seal(id, receive));
    EXPECT_FALSE(active.try_reserve_event(enemy_event(tuple), 100));
    ASSERT_TRUE(until([&] { return values.size() == 2; }));
    if (post_seal)
        EXPECT_FALSE(values.back().success);
    else {
        EXPECT_EQ(values.back().control, PlacementControl::sealed);
        armed = post_ack;
        auto ack = TerminalAck::validated(*commit->event, true, "Ok", commit->event->event_id);
        ASSERT_TRUE(active.acknowledge_terminal(id, ack, receive));
        ASSERT_TRUE(until([&] { return values.size() > 2; }));
        if (post_ack)
            EXPECT_FALSE(values.back().success);
        else {
            ASSERT_EQ(values.size(), 4u);
            EXPECT_EQ(values[2].control, PlacementControl::terminal_acknowledged);
            EXPECT_EQ(values[3].control, PlacementControl::close_eligible);
            if (GetParam() == 1)
                ++token;
            ASSERT_TRUE(active.request_close(id, receive));
            ASSERT_TRUE(until([&] { return values.size() == 5; }));
            EXPECT_EQ(values.back().success, GetParam() == 0);
        }
    }
    EXPECT_GT(short_checks.load(),0u); EXPECT_EQ(transport_checks.load(),0u); EXPECT_EQ(unexpected_checks.load(),0u);
    active.request_stop();
    ASSERT_TRUE(until([&] { return active.stopped(); }));
    EXPECT_FALSE(frame_io);
    EXPECT_EQ(released, 1);
    current = true;
    OutboxJournal recovered(other.name, id2, limits, acquire(id2), false);
    EXPECT_TRUE(recovered.state().sealed);
    EXPECT_EQ(recovered.state().pending.size(), post_seal ? 1u : 0u);
}
INSTANTIATE_TEST_SUITE_P(Original, JournalControl, testing::Range(0, 4));
class OpenFence : public LegacyRetirement, public testing::WithParamInterface<bool> {};
TEST_P(OpenFence, RejectsLeaseLossAtAcquireOrDeliveryAndKeepsSlotUntilPhysicalCleanup) {
    Scratch files;
    std::atomic<unsigned> disposed{};
    std::atomic<bool> current{GetParam()};
    PlacementOutboxRuntime attached(files.name, {3, 32768, 100, 65536}, 1, 8, [&](auto) {
        return JournalAuthority{[&] {return current.load(); }, {}, LeaseMode::active,
                                [&] {return current.load(); }, {}, [&] {++disposed; }};
    }, std::chrono::steady_clock::now, std::nullopt, nullptr, 1);
    OutboxIdentity record{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, id};
    std::optional<PlacementCompletion> opened;
    ASSERT_TRUE(attached.open_legacy(record, true, [&](const auto &c) { opened = c; }));
    std::promise<void> started, unblock;
    auto next = unblock.get_future();
    ASSERT_TRUE(PlacementPersistenceTestAccess::worker(attached).submit({"test", "after-open"}, 1, [&] {
        started.set_value();
        next.wait();
    }));
    started.get_future().wait();
    current = false;
    attached.pump();
    EXPECT_TRUE(opened.has_value());
    if (opened) {
        EXPECT_FALSE(opened->success);
        EXPECT_TRUE(opened->error);
    }
    EXPECT_FALSE(attached.try_reserve_event(enemy_event(tuple), 100));
    record.placement = "77777777-7777-4777-8777-777777777777";
    EXPECT_FALSE(attached.open_legacy(record, true, {}));
    current = true;
    unblock.set_value();
    bool admitted = false;
    ASSERT_TRUE(wait(
        [&] { return attached.open_legacy(record, true, [&](const auto &c) { admitted = c.success; }); }));
    EXPECT_EQ(disposed, 1u);
    ASSERT_TRUE(wait([&] {
        attached.pump();
        return admitted;
    }));
    attached.request_stop();
    ASSERT_TRUE(wait([&] {
        attached.pump();
        return attached.stopped();
    }));
    EXPECT_EQ(disposed, 2u);
}
INSTANTIATE_TEST_SUITE_P(Original, OpenFence, testing::Bool());
class WorkerStopsBeforeIo : public LegacyRetirement, public testing::WithParamInterface<std::string> {};
TEST_P(WorkerStopsBeforeIo, AcceptedOperationGetsOneFailedOwnerCompletionAndReleasesCharges) {
    auto operation = GetParam();
    auto &worker = PlacementPersistenceTestAccess::worker(runtime);
    auto event = enemy_event(tuple);
    if (operation == "ack" || operation == "close") {
        bool committed = false;
        ASSERT_TRUE(runtime.submit_event(event, 100, [&](const auto &c) {
            if (c.event) {
                event = *c.event;
                committed = c.success;
            }
        }));
        ASSERT_TRUE(wait([&] { return committed; }));
        if (operation == "close") {
            seal();
            bool acknowledged = false;
            ASSERT_TRUE(runtime.post(
                id,
                [&](auto &s) {
                    s.journal->acknowledge(TerminalAck::validated(event, true, "Ok", event.event_id));
                },
                [&](const auto &c) { acknowledged = c.success; }));
            ASSERT_TRUE(wait([&] { return acknowledged; }));
        }
    }
    std::promise<void> started, proceed;
    auto permit = proceed.get_future();
    ASSERT_TRUE(worker.submit({"external", "fatal"}, 1, [&] {
        started.set_value();
        permit.wait();
        throw std::runtime_error("injected fatal");
    }));
    started.get_future().wait();
    unsigned callbacks = 0;
    auto done = [&](const PlacementCompletion &c) {
        ++callbacks;
        EXPECT_TRUE(c.worker_stopped);
        EXPECT_FALSE(c.success);
        EXPECT_TRUE(c.error);
        EXPECT_GT(PlacementPersistenceTestAccess::charged_jobs(runtime) +
                      PlacementPersistenceTestAccess::control_jobs(runtime),
                  0u);
    };
    bool queued = false;
    if (operation == "open") {
        OutboxIdentity other{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch,
                             "77777777-7777-4777-8777-777777777777"};
        queued = runtime.open_legacy(other, true, done);
    } else if (operation == "commit") {
        queued = runtime.submit_event(event, 100, done);
    } else if (operation == "close") {
        queued = runtime.request_close(id, done);
    } else if (operation == "read") {
        queued = runtime.read_oldest(id, done);
    } else if (operation == "ack") {
        queued =
            runtime.acknowledge_terminal(id, TerminalAck::validated(event, true, "Ok", event.event_id), done);
    } else {
        queued = runtime.request_seal(id, done);
    }
    proceed.set_value();
    ASSERT_TRUE(queued);
    ASSERT_TRUE(wait([&] { return runtime.stopped() && callbacks == 1; }));
    runtime.pump();
    EXPECT_EQ(callbacks, 1u);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(runtime), 0);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(runtime), 0u);
    EXPECT_EQ(PlacementPersistenceTestAccess::control_jobs(runtime), 0u);
    EXPECT_EQ(releases, 1u);
}
INSTANTIATE_TEST_SUITE_P(Original, WorkerStopsBeforeIo,
                         testing::Values("open", "commit", "read", "ack", "seal", "close"));
TEST_F(LegacyRetirement, ExternalStopFaultsReservedTicketAndReleasesExactlyOneLease) {
    Scratch storage;
    auto worker = std::make_shared<PersistenceWorker>(1);
    int acquisitions = 0;
    std::atomic<unsigned> disposals{};
    PlacementOutboxRuntime attached(
        storage.name, {3, 32768, 100, 65536}, 1, 8,
        [&](auto) {
            ++acquisitions;
            return JournalAuthority{[] { return true; }, {}, LeaseMode::active,
                                    [] { return true; }, {}, [&] { ++disposals; }};
        },
        std::chrono::steady_clock::now, {}, worker);
    OutboxIdentity identity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch, id};
    bool opened = false;
    ASSERT_TRUE(attached.open_legacy(identity, true, [&](const auto &c) { opened = c.success; }));
    ASSERT_TRUE(wait([&] {
        attached.pump();
        return opened;
    }));
    auto ticket = attached.try_reserve_event(enemy_event(tuple), 100);
    ASSERT_TRUE(ticket);
    worker->request_stop();
    ASSERT_TRUE(wait([&] { return worker->stopped(); }));
    EXPECT_FALSE(attached.accepting());
    attached.pump();
    EXPECT_EQ(ticket->state(), PlacementEventTicketState::shutdown_faulted);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(attached), 0u);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(attached), 0);
    EXPECT_FALSE(attached.try_cancel_reservation(ticket));
    attached.request_stop();
    ASSERT_TRUE(wait([&] {
        attached.pump();
        return attached.stopped();
    }));
    identity.placement = "77777777-7777-4777-8777-777777777777";
    EXPECT_FALSE(attached.open_legacy(identity, true, {}));
    EXPECT_EQ(acquisitions, 1);
    EXPECT_EQ(disposals, 1u);
}
TEST_F(LegacyRetirement, EventTicketFencedCancelNeverSettlesEntity) {
    auto ticket = runtime.try_reserve_event(enemy_event(tuple), 100);
    ASSERT_TRUE(ticket);
    live = false;
    std::optional<PlacementCompletion> result;
    ASSERT_TRUE(runtime.try_cancel_reservation(ticket, [&](auto &c) { result = c; }));
    ASSERT_TRUE(wait([&] { return result.has_value(); }));
    EXPECT_FALSE(result->success);
    EXPECT_EQ(result->ticket, ticket);
    EXPECT_EQ(result->event_outcome, PlacementEventOutcome::faulted);
    EXPECT_EQ(ticket->state(), PlacementEventTicketState::shutdown_faulted);
    EXPECT_FALSE(result->event);
    EXPECT_FALSE(runtime.try_commit_reserved(ticket));
    EXPECT_FALSE(runtime.try_reserve_event(enemy_event(tuple), 100));
}
TEST_F(LegacyRetirement, ExactSwitchRetiresOnceAndReplaysUntilEviction) {
    auto accepted = baseline(Event::RequestAcceptedNew), completed = baseline(Event::PhysicalCompleted),
         claimed = baseline(Event::LeaveClaimIssued);
    ASSERT_FALSE(source.known_exact_request(packet));
    seal();
    ASSERT_TRUE(request());
    ASSERT_FALSE(receipt);
    ASSERT_TRUE(source.known_exact_request(packet));
    auto conflict = packet;
    conflict.retirement_id = "22222222-2222-4222-8222-222222222222";
    ASSERT_FALSE(source.known_exact_request(conflict));
    ASSERT_FALSE(source.request(conflict, peer, receipt, replay));
    ASSERT_TRUE(wait([&] { return runtime.count() == 0; }));
    ASSERT_EQ(registry.count(), 0U);
    for (int i = 0; i < 128; ++i)
        ASSERT_TRUE(request());
    ASSERT_EQ(source.pending_local_leave_count_for_tests(), 1U);
    ASSERT_EQ(source.obligation_count_for_tests(), 1U);
    auto leave = source.claim_local_retirement();
    ASSERT_TRUE(leave);
    auto fake = std::make_shared<Source::LocalLeave>(*leave);
    ASSERT_FALSE(source.complete_local_retirement(fake, receipt));
    ASSERT_FALSE(source.abort_local_retirement(fake));
    ASSERT_TRUE(source.abort_local_retirement(leave));
    ASSERT_FALSE(source.complete_local_retirement(leave, receipt));
    leave = source.claim_local_retirement();
    ASSERT_TRUE(leave);
    ASSERT_TRUE(source.complete_local_retirement(leave, receipt));
    ASSERT_TRUE(receipt);
    ASSERT_FALSE(source.claim_local_retirement());
    ASSERT_EQ(source.pending_local_leave_count_for_tests(), 0U);
    std::optional<Source::Receipt> duplicate_leave;
    ASSERT_FALSE(source.complete_local_retirement(leave, duplicate_leave));
    auto confirmation = confirm();
    auto wrong = confirmation;
    wrong.receipt_id = conflict.retirement_id;
    ASSERT_FALSE(source.confirm(wrong, peer));
    wrong = confirmation;
    wrong.retirement_reason = "Close";
    ASSERT_FALSE(source.confirm(wrong, peer));
    ASSERT_TRUE(source.confirm(confirmation, peer));
    ASSERT_TRUE(source.confirm(confirmation, peer));
    conflict.user_id = "different-user";
    ASSERT_FALSE(source.request(conflict, peer, receipt, replay));
    ASSERT_TRUE(request());
    ASSERT_TRUE(replay);
    ASSERT_EQ(receipt->receipt_id, confirmation.receipt_id);
    ASSERT_EQ(baseline(Event::RequestAcceptedNew) - accepted, 1);
    ASSERT_EQ(baseline(Event::PhysicalCompleted) - completed, 1);
    ASSERT_EQ(baseline(Event::LeaveClaimIssued) - claimed, 2);
    ASSERT_EQ(source.confirmed_count_for_tests(), 1U);
    ASSERT_EQ(source.obligation_count_for_tests(), 0U);
}
TEST_F(LegacyRetirement, DeclinesOpenWrongWindowAndOutstandingTicket) {
    auto mismatch = baseline(Event::SealOrFinalMismatch), ticket = baseline(Event::OutstandingTicket);
    ASSERT_FALSE(request());
    seal();
    packet.final_event_sequence = 1;
    ASSERT_FALSE(request());
    packet.final_event_sequence = 0;
    ASSERT_EQ(baseline(Event::SealOrFinalMismatch) - mismatch, 2);
    ASSERT_TRUE(runtime.post(id, [](auto &) {}, {}));
    ASSERT_FALSE(request());
    ASSERT_EQ(baseline(Event::OutstandingTicket) - ticket, 1);
    ASSERT_TRUE(wait([&] { return !runtime.pending_control(id); }));
    ASSERT_TRUE(request());
    ASSERT_FALSE(runtime.post(id, [](auto &) {}, {}));
    ASSERT_FALSE(runtime.detach_legacy_retirement(tuple, 0, [](bool) {}));
    ASSERT_TRUE(wait([&] { return runtime.count() == 0; }));
}
TEST_F(LegacyRetirement, AcceptedRetirementExcludesSubsequentReadsAndReservationsUntilRelease) {
    seal();
    ASSERT_TRUE(runtime.post(id, [](auto &s) { (void)s.journal->state().pending; }, {}));
    ASSERT_FALSE(request());
    ASSERT_TRUE(wait([&] { return !runtime.pending_control(id); }));
    auto &worker = PlacementPersistenceTestAccess::worker(runtime);
    std::promise<void> entered, resume;
    auto entered_future = entered.get_future();
    auto go = resume.get_future().share();
    ASSERT_TRUE(worker.submit({"placement", id}, 1, [&] {
        entered.set_value();
        go.wait();
    }));
    EXPECT_EQ(entered_future.wait_for(std::chrono::seconds(3)), std::future_status::ready);
    const auto accepted = request();
    EXPECT_TRUE(accepted);
    EXPECT_FALSE(runtime.post(id, [](auto &s) { (void)s.journal->state(); }, {}));
    EXPECT_FALSE(runtime.try_reserve_event(enemy_event(tuple), 100));
    EXPECT_FALSE(runtime.detach_legacy_retirement(tuple, 0, {}));
    resume.set_value();
    ASSERT_TRUE(wait([&] { return runtime.count() == 0; }));
    ASSERT_EQ(PlacementPersistenceTestAccess::charged_jobs(runtime), 0U);
    ASSERT_EQ(PlacementPersistenceTestAccess::charged_bytes(runtime), 0);
    EXPECT_EQ(releases.load(), 1U);
    ASSERT_TRUE(source.complete_local_retirement(source.claim_local_retirement(), receipt));
    EXPECT_TRUE(source.confirm(confirm(), peer));
}
TEST_F(LegacyRetirement, CleanupFailuresRetainRegistryAndRecoverWithoutNewPhysicalRetirement) {
    int sender_calls = 0;
    bool permit = false, sender = false, throws = true;
    source.retire_permits_for_tests = [&](const auto &) { return permit; };
    source.retire_sender_for_tests = [&](const auto &) {
        ++sender_calls;
        if (throws)
            throw std::runtime_error("sender");
        return sender;
    };
    seal();
    ASSERT_TRUE(request());
    ASSERT_TRUE(wait([&] { return runtime.count() == 0; }));
    ASSERT_EQ(registry.count(), 1U);
    ASSERT_TRUE(request());
    ASSERT_EQ(sender_calls, 0);
    ASSERT_FALSE(source.claim_local_retirement());
    permit = true;
    source.drain_main_loop();
    ASSERT_EQ(sender_calls, 1);
    ASSERT_EQ(registry.count(), 1U);
    ASSERT_FALSE(source.claim_local_retirement());
    throws = false;
    source.drain_main_loop();
    ASSERT_EQ(registry.count(), 1U);
    ASSERT_FALSE(source.claim_local_retirement());
    sender = true;
    source.drain_main_loop();
    ASSERT_EQ(registry.count(), 0U);
    ASSERT_TRUE(source.complete_local_retirement(source.claim_local_retirement(), receipt));
}
TEST_F(LegacyRetirement, RejectsWrongReasonPeerTupleAndConflictingRetirement) {
    ASSERT_FALSE(request());
    seal();
    packet.final_event_sequence = 1;
    ASSERT_FALSE(request());
    packet.final_event_sequence = 0;
    for (const auto reason : {"switch", "Unknown"}) {
        packet.retirement_reason = reason;
        ASSERT_FALSE(request());
    }
    packet.retirement_reason = "Switch";
    auto stale = std::make_shared<TrustedOutboxConnection>([](auto) { return false; });
    ASSERT_FALSE(source.request(packet, stale, receipt, replay));
    auto other = packet;
    other.user_id = "other";
    ASSERT_FALSE(source.request(other, peer, receipt, replay));
    ASSERT_TRUE(request());
    other = packet;
    other.retirement_id = "22222222-2222-4222-8222-222222222222";
    ASSERT_FALSE(source.request(other, peer, receipt, replay));
    other = packet;
    other.retirement_reason = "Close";
    ASSERT_FALSE(source.request(other, peer, receipt, replay));
}
TEST_F(LegacyRetirement, CloseRetainsAppliedUntilExactCurrentReceipt) {
    bool current = true;
    peer = std::make_shared<TrustedOutboxConnection>([&](auto) { return current; });
    packet.retirement_reason = "Close";
    seal();
    ASSERT_TRUE(request());
    ASSERT_TRUE(wait([&] { return runtime.count() == 0; }));
    ASSERT_TRUE(source.complete_local_retirement(source.claim_local_retirement(), receipt));
    auto c = confirm();
    std::optional<Source::Applied> applied, dup;
    ASSERT_TRUE(source.apply_normal_retirement(c, peer, applied));
    ASSERT_TRUE(applied);
    ASSERT_TRUE(source.apply_normal_retirement(c, peer, dup));
    ASSERT_EQ(dup->applied_id, applied->applied_id);
    ASSERT_EQ(dup->source_retire_receipt_id, receipt->receipt_id);
    ASSERT_EQ(source.obligation_count_for_tests(), 1U);
    auto ack = outbox_packet<Source::AppliedReceipt>(tuple);
    ack.applied_id = applied->applied_id;
    ack.retirement_id = c.retirement_id;
    ack.retirement_reason = "Close";
    ack.source_retire_receipt_id = c.receipt_id;
    ack.final_event_sequence = 1;
    ASSERT_FALSE(source.complete_normal_applied_receipt(ack, peer));
    ack.final_event_sequence = 0;
    auto stale = std::make_shared<TrustedOutboxConnection>([](auto) { return false; });
    auto rebound = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    ASSERT_FALSE(source.complete_normal_applied_receipt(ack, stale));
    ASSERT_FALSE(source.apply_normal_retirement(c, rebound, dup));
    bool changed = false;
    ASSERT_FALSE(source.rebind_normal_applied(id, rebound, changed));
    current = false;
    ASSERT_TRUE(source.rebind_normal_applied(id, rebound, changed));
    ASSERT_TRUE(changed);
    ASSERT_TRUE(source.rebind_normal_applied(id, rebound, changed));
    ASSERT_FALSE(changed);
    ASSERT_TRUE(source.authorize_normal_applied(*applied, rebound));
    ASSERT_FALSE(source.complete_normal_applied_receipt(ack, peer));
    ASSERT_TRUE(source.complete_normal_applied_receipt(ack, rebound));
    ASSERT_EQ(source.obligation_count_for_tests(), 0U);
    ASSERT_FALSE(source.complete_normal_applied_receipt(ack, rebound));
}
// ZoneSourceRetirementCoordinatorTests.cs:43-75, including the exact number of retries.
TEST_F(LegacyRetirement, OriginalSwitchDiagnosticVector) {
    const auto before = SourceRetirementDiagnostics::snapshot();
    seal();
    ASSERT_FALSE(source.known_exact_request(packet));
    ASSERT_TRUE(request());
    ASSERT_TRUE(source.known_exact_request(packet));
    auto unknown = packet;
    unknown.retirement_id = "22222222-2222-4222-8222-222222222222";
    ASSERT_FALSE(source.known_exact_request(unknown));
    ASSERT_EQ(source.obligation_count_for_tests(), 1U);
    ASSERT_TRUE(request());
    Source::Claim leave;
    ASSERT_TRUE(wait([&] {
        leave = source.claim_local_retirement();
        return bool(leave);
    }));
    ASSERT_EQ(runtime.count(), 0U);
    ASSERT_EQ(registry.count(), 0U);
    ASSERT_TRUE(source.complete_local_retirement(leave, receipt));
    ASSERT_TRUE(gameshared::valid_gateway_control_packet(*receipt));
    auto first = confirm();
    ASSERT_TRUE(request());
    ASSERT_EQ(receipt->receipt_id, first.receipt_id);
    auto wrong = first;
    wrong.receipt_id = unknown.retirement_id;
    ASSERT_FALSE(source.confirm(wrong, peer));
    wrong = first;
    wrong.retirement_reason = "Close";
    ASSERT_FALSE(source.confirm(wrong, peer));
    ASSERT_EQ(source.obligation_count_for_tests(), 1U);
    ASSERT_TRUE(source.confirm(first, peer));
    ASSERT_EQ(source.obligation_count_for_tests(), 0U);
    ASSERT_TRUE(source.known_exact_request(packet));
    ASSERT_TRUE(request());
    ASSERT_EQ(receipt->receipt_id, first.receipt_id);
    ASSERT_EQ(source.confirmed_count_for_tests(), 1U);
    ASSERT_TRUE(source.confirm(first, peer));
    ASSERT_EQ(source.confirmed_count_for_tests(), 1U);
    if (auto path = std::getenv("ZONE_RETIREMENT_EVENTS")) {
        std::ofstream out(path);
        const auto observed = SourceRetirementDiagnostics::snapshot();
        for (std::size_t i = 0; i < observed.size(); ++i)
            out << source_retirement_event_labels[i] << " " << observed[i] - before[i] << "\n";
        ASSERT_TRUE(out.good());
    }
}
TEST_F(LegacyRetirement, PendingEventBlocksRetirementAndGatherWithoutAuthority) {
    gameshared::ZoneProgressEvent event{gameshared::ZoneProgressEventKind::zone_visited,
                                        id,
                                        tuple.user_id,
                                        tuple.session_epoch,
                                        id,
                                        1,
                                        tuple.zone_id,
                                        id,
                                        {}};
    std::optional<bool> completed;
    ASSERT_TRUE(runtime.submit_event(event, 100, [&](const auto &c) { completed = c.success; }));
    ASSERT_TRUE(wait([&] { return completed.has_value(); }));
    ASSERT_TRUE(*completed);
    packet.final_event_sequence = 1;
    ASSERT_FALSE(request());
    auto p = outbox_packet<GatherPermitRegistry::Request>(tuple);
    p.permit_id = id;
    p.command_epoch = 7;
    p.sequence = 1;
    p.operation = "Gather";
    p.command_input_hash = std::string(64, 'A');
    p.frozen_request_byte_count = 1024;
    p.node_id = "node";
    p.transfer_generation = 1;
    std::optional<GatherPermitRegistry::Grant> grant;
    ASSERT_FALSE(gather.request(p, peer, grant));
    ASSERT_FALSE(request());
    ASSERT_EQ(registry.count(), 1U);
    ASSERT_EQ(source.obligation_count_for_tests(), 0U);
    ASSERT_EQ(gather.active_count_for_tests(), 0U);
}
TEST_F(LegacyRetirement, DisposeNeverConfirmsOutstandingPhysicalRetire) {
    seal();
    ASSERT_TRUE(request());
    source.dispose();
    ASSERT_FALSE(request());
    Source::Confirm invalid{};
    invalid.placement_id = packet.placement_id;
    ASSERT_FALSE(source.confirm(invalid, peer));
    ASSERT_EQ(source.confirmed_count_for_tests(), 0U);
    ASSERT_TRUE(wait([&] { return runtime.count() == 0; }));
    ASSERT_FALSE(source.claim_local_retirement());
}
TEST_F(LegacyRetirement, FencedWorkerRetainsLifecycleAndProducesNoReceipt) {
    seal();
    live = false;
    ASSERT_TRUE(request());
    ASSERT_TRUE(wait([&] { return fenced_checks.load() > 0; }));
    ASSERT_EQ(registry.count(), 1U);
    ASSERT_FALSE(source.claim_local_retirement());
    ASSERT_EQ(source.obligation_count_for_tests(), 1U);
}
TEST_F(LegacyRetirement, PendingReceiptChargesCapacityAndConfirmedEvictionAllowsNewConsumer) {
    seal();
    ASSERT_TRUE(request());
    ASSERT_TRUE(wait([&] { return runtime.count() == 0; }));
    ASSERT_TRUE(source.complete_local_retirement(source.claim_local_retirement(), receipt));
    auto first = confirm();
    auto first_request = packet;
    ++tuple.consumer_epoch;
    tuple.placement_id = "22222222-2222-4222-8222-222222222222";
    tuple.admission_attempt_id = "33333333-3333-4333-8333-333333333333";
    open_and_seal_tuple();
    auto full = baseline(Event::CapacityBlocked);
    ASSERT_FALSE(request());
    ASSERT_EQ(baseline(Event::CapacityBlocked), full + 1);
    ASSERT_TRUE(source.confirm(first, peer));
    ASSERT_TRUE(request());
    ASSERT_TRUE(wait([&] { return runtime.count() == 0; }));
    ASSERT_TRUE(source.complete_local_retirement(source.claim_local_retirement(), receipt));
    ASSERT_TRUE(source.confirm(confirm(), peer));
    ASSERT_EQ(source.confirmed_count_for_tests(), 1U);
    ASSERT_FALSE(source.known_exact_request(first_request));
    ASSERT_FALSE(source.request(first_request, peer, receipt, replay));
    ASSERT_TRUE(request());
    ASSERT_TRUE(replay);
    ASSERT_EQ(receipt->session_id, first.session_id);
    ASSERT_EQ(receipt->auth_session_id, first.auth_session_id);
    ASSERT_EQ(receipt->consumer_epoch, first.consumer_epoch + 1);
    ASSERT_NE(receipt->placement_id, first.placement_id);
}
TEST_F(LegacyRetirement, ConfirmedEvictionDoesNotBlockAdmissionOfANewerSessionEpoch) {
    seal();
    auto retire_and_confirm = [&] {
        ASSERT_TRUE(request());
        ASSERT_TRUE(wait([&] { return runtime.count() == 0; }));
        ASSERT_TRUE(source.complete_local_retirement(source.claim_local_retirement(), receipt));
        ASSERT_TRUE(source.confirm(confirm(), peer));
    };
    const auto original = packet;
    retire_and_confirm();
    tuple.placement_id = "22222222-2222-4222-8222-222222222222";
    tuple.admission_attempt_id = "33333333-3333-4333-8333-333333333333";
    open_and_seal_tuple();
    retire_and_confirm();
    EXPECT_EQ(source.confirmed_count_for_tests(), 1U);
    ASSERT_FALSE(source.known_exact_request(original));
    ASSERT_FALSE(source.request(original, peer, receipt, replay));
    ASSERT_FALSE(runtime.legacy_placement(original.placement_id));
    ++tuple.session_epoch;
    ++tuple.consumer_epoch;
    tuple.placement_id = "44444444-4444-4444-8444-444444444444";
    tuple.admission_attempt_id = "55555555-5555-4555-8555-555555555555";
    open_and_seal_tuple();
    EXPECT_TRUE(request());
}
TEST_F(LegacyRetirement, WorkerFatalAfterPhysicalRetirePreservesLocalClaimAndExactlyOneRelease) {
    seal();
    ASSERT_TRUE(request());
    auto &worker = PlacementPersistenceTestAccess::worker(runtime);
    std::promise<void> entered, resume;
    auto paused = entered.get_future();
    auto released = resume.get_future().share();
    ASSERT_TRUE(worker.submit({"placement", tuple.placement_id}, 1, [&] {
        entered.set_value();
        released.wait();
    }));
    const auto did_pause = paused.wait_for(std::chrono::seconds(3));
    EXPECT_EQ(did_pause, std::future_status::ready);
    EXPECT_EQ(releases.load(), 1U);
    const auto queued = worker.submit({"placement", tuple.placement_id}, 1,
                                      [] { throw std::runtime_error("fatal after physical retirement"); });
    resume.set_value();
    ASSERT_TRUE(queued);
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(3);
    while (!worker.stopped() && std::chrono::steady_clock::now() < deadline)
        std::this_thread::yield();
    ASSERT_TRUE(worker.stopped());
    ASSERT_TRUE(worker.fatal());
    runtime.pump();
    source.drain_main_loop();
    ASSERT_TRUE(source.complete_local_retirement(source.claim_local_retirement(), receipt));
    ASSERT_TRUE(source.confirm(confirm(), peer));
    EXPECT_EQ(source.obligation_count_for_tests(), 0U);
    EXPECT_EQ(releases.load(), 1U);
}
TEST_F(LegacyRetirement, NormalCloseRefusesLegacyAndLeavesEventProductionAvailable) {
    PlacementNormalCloseCoordinator close(runtime, registry, 1);
    auto begin = outbox_packet<progress_wire::ZoneNormalCloseBegin2Packet>(tuple);
    begin.retirement_id = id;
    std::optional<NormalCloseCoordinator::Ready> ready;
    EXPECT_FALSE(close.begin(begin, peer, ready));
    EXPECT_EQ(close.count_for_tests(), 0U);
    auto permit = outbox_packet<GatherPermitRegistry::Request>(tuple);
    permit.permit_id = id;
    permit.command_epoch = 7;
    permit.sequence = 1;
    permit.operation = "Gather";
    permit.command_input_hash.assign(64, 'A');
    permit.frozen_request_byte_count = 1024;
    permit.node_id = "node";
    permit.transfer_generation = 1;
    std::optional<GatherPermitRegistry::Grant> grant;
    ASSERT_FALSE(gather.request(permit, peer, grant));
    bool committed = false;
    ASSERT_TRUE(runtime.submit_event(enemy_event(tuple), 100, [&](const auto &result) { committed = result.success; }));
    ASSERT_TRUE(wait([&] { return committed; }));
    auto ticket = runtime.try_reserve_event(enemy_event(tuple), 100);
    ASSERT_TRUE(ticket);
    ASSERT_TRUE(runtime.try_cancel_reservation(ticket));
    runtime.request_stop();
    ASSERT_TRUE(wait([&] { return runtime.stopped(); }));
}
TEST_F(LegacyRetirement, PhysicalDisposeFailureRetainsAdmissionAndEmitsNoReceipt) {
    seal();
    dispose_fault = true;
    ASSERT_TRUE(request());
    ASSERT_TRUE(wait([&] { return releases.load() == 1; }));
    ASSERT_EQ(registry.count(), 1U);
    ASSERT_EQ(source.obligation_count_for_tests(), 1U);
    ASSERT_FALSE(source.claim_local_retirement());
    ASSERT_TRUE(request());
    ASSERT_FALSE(receipt);
    ASSERT_EQ(releases.load(), 1U);
}
TEST(RetirementEvents, SnapshotFromReaderThreadIsIndependentAndMatchesCanonicalLabels) {
    auto index = static_cast<std::size_t>(Event::ReceiptSendAccepted);
    auto old = SourceRetirementDiagnostics::snapshot();
    std::atomic<bool> done{};
    std::thread writer([&] {
        for (int i = 0; i < 4096; ++i)
            SourceRetirementDiagnostics::record(Event::ReceiptSendAccepted);
        done = true;
    });
    auto last = old[index];
    while (!done) {
        auto sample = SourceRetirementDiagnostics::snapshot()[index];
        EXPECT_GE(sample, last);
        last = sample;
    }
    writer.join();
    ASSERT_EQ(SourceRetirementDiagnostics::snapshot()[index] - old[index], 4096);
    ASSERT_EQ(source_retirement_event_labels.size(), 42U);
    ASSERT_EQ(source_retirement_event_labels[index], "ReceiptSendAccepted");
}
} // namespace
} // namespace seamless::zone