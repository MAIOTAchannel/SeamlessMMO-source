#include <atomic>
#include <future>
#include <gtest/gtest.h>
#include <numeric>
#include <seamless/zone/persistence_worker.hpp>

namespace {
using seamless::zone::PersistenceWorker;
TEST(PersistenceWorkerTest, FairBoundedJobsAndGenerationFilteredCompletion) {
    PersistenceWorker worker(3);
    std::promise<void> started, release, last;
    std::vector<int> order, completions;
    ASSERT_TRUE(worker.submit({"runtime", "a"}, 1, [&] {
        started.set_value();
        release.get_future().wait();
    }));
    started.get_future().wait();
    ASSERT_TRUE(
        worker.submit({"runtime", "a"}, 1, [&] { order.push_back(1); }, [&] { completions.push_back(1); }));
    ASSERT_TRUE(worker.submit(
        {"runtime", "a"}, 2,
        [&] {
            order.push_back(2);
            last.set_value();
        },
        [&] { completions.push_back(2); }));
    ASSERT_TRUE(
        worker.submit({"runtime", "b"}, 3, [&] { order.push_back(3); }, [&] { completions.push_back(3); }));
    EXPECT_FALSE(worker.submit({"runtime", "x"}, 1, [] {}));
    worker.request_stop();
    release.set_value();
    last.get_future().wait();
    auto until = std::chrono::steady_clock::now() + std::chrono::seconds(3);
    while (completions.size() < 2 && std::chrono::steady_clock::now() < until) {
        worker.deliver([](const auto &, auto generation) { return generation > 1; });
        std::this_thread::yield();
    }
    EXPECT_EQ(order, (std::vector<int>{1, 3, 2}));
    EXPECT_EQ(completions, (std::vector<int>{3, 2}));
    EXPECT_FALSE(worker.submit({"runtime", "x"}, 4, [] {}));
}
TEST(PersistenceWorkerTest, FatalJobStopsAcceptance) {
    PersistenceWorker worker(2);
    ASSERT_TRUE(worker.submit({"r", "i"}, 0, [] { throw std::runtime_error("injected"); }));
    auto until = std::chrono::steady_clock::now() + std::chrono::seconds(3);
    while (!worker.fatal() && std::chrono::steady_clock::now() < until)
        std::this_thread::yield();
    ASSERT_TRUE(worker.fatal());
    EXPECT_FALSE(worker.submit({"r", "i"}, 0, [] {}));
}
TEST(PersistenceWorkerTest, SlotCanBeUsedOnceAndStoppedIsObservableAfterDrain) {
    PersistenceWorker worker(1);
    auto first = worker.reserve({"runtime", "id"});
    ASSERT_TRUE(first);
    EXPECT_FALSE(worker.reserve({"runtime", "other"}));
    worker.invalidate(*first);
    EXPECT_FALSE(worker.submit_reserved(*first, 1, [] {}));
    auto second = worker.reserve({"runtime", "id"});
    ASSERT_TRUE(second);
    std::atomic<bool> ran{};
    EXPECT_TRUE(worker.submit_reserved(*second, 1, [&] { ran = true; }));
    EXPECT_FALSE(worker.submit_reserved(*second, 1, [] {}));
    worker.request_stop();
    auto until = std::chrono::steady_clock::now() + std::chrono::seconds(3);
    while (!worker.stopped() && std::chrono::steady_clock::now() < until)
        std::this_thread::yield();
    EXPECT_TRUE(worker.stopped());
    EXPECT_TRUE(ran);
}
TEST(PersistenceWorkerTest, DistinctKeysOverlapAndDestructionDrainsSameKeyInOrder) {
    using namespace std::chrono_literals;
    std::promise<void> started, release, other_ran;
    auto gate = release.get_future();
    std::vector<int> writes;
    std::atomic<bool> owner_finished{};
    {
        PersistenceWorker worker(2, 4);
        ASSERT_TRUE(worker.submit({"owner", "a"}, 1, [&] {
            started.set_value();
            gate.wait_for(3s);
            writes.push_back(1);
        }));
        EXPECT_EQ(started.get_future().wait_for(2s), std::future_status::ready);
        EXPECT_TRUE(worker.submit({"owner", "a"}, 2, [&] { writes.push_back(2); }));
        const auto slot = worker.reserve({"owner", "a"});
        EXPECT_TRUE(slot);
        EXPECT_FALSE(worker.submit({"other", "b"}, 1, [] {}));
        if (slot)
            worker.invalidate(*slot);
        EXPECT_TRUE(worker.submit({"other", "b"}, 1, [&] { other_ran.set_value(); }));
        EXPECT_EQ(other_ran.get_future().wait_for(2s), std::future_status::ready);
        EXPECT_TRUE(worker.finish_owner("owner", [&] {
            EXPECT_EQ(writes, (std::vector<int>{1, 2}));
            owner_finished = true;
        }));
        EXPECT_FALSE(owner_finished);
        release.set_value();
    }
    EXPECT_TRUE(owner_finished);
    EXPECT_EQ(writes, (std::vector<int>{1, 2}));
}

TEST(PersistenceWorkerTest, FatalStopsAllWorkersAndDiscardsQueuedWritesInOrder) {
    using namespace std::chrono_literals;
    std::promise<void> started, release;
    auto gate = release.get_future();
    std::vector<int> completions;
    std::atomic<bool> discarded_ran{};
    PersistenceWorker worker(4, 4);
    ASSERT_TRUE(worker.submit({"owner", "a"}, 1, [&] {
        started.set_value();
        gate.wait_for(3s);
    }, [&] { completions.push_back(1); }));
    EXPECT_EQ(started.get_future().wait_for(2s), std::future_status::ready);
    EXPECT_TRUE(worker.submit({"owner", "a"}, 2, [&] { discarded_ran = true; },
                              [&] { completions.push_back(2); }, true));
    EXPECT_TRUE(worker.submit({"other", "b"}, 3, [] { throw std::runtime_error("fatal"); }));
    auto limit = std::chrono::steady_clock::now() + 2s;
    while (!worker.fatal() && std::chrono::steady_clock::now() < limit)
        std::this_thread::yield();
    EXPECT_TRUE(worker.fatal());
    EXPECT_FALSE(worker.reserve({"owner", "new"}));
    EXPECT_FALSE(worker.submit({"other", "new"}, 4, [] {}));
    EXPECT_FALSE(worker.stopped());
    release.set_value();
    limit = std::chrono::steady_clock::now() + 2s;
    while (!worker.stopped() && std::chrono::steady_clock::now() < limit)
        std::this_thread::yield();
    EXPECT_TRUE(worker.stopped());
    EXPECT_FALSE(discarded_ran);
    worker.deliver_for("owner", [](const auto &, auto) { return true; });
    EXPECT_EQ(completions, (std::vector<int>{1, 2}));
}

TEST(PersistenceWorkerTest, ManyKeysKeepFifoWithoutOverlapAndAFullQueueLosesNothing) {
    constexpr int keys = 24, jobs = 150, threads = 8;
    struct Lane {
        std::atomic<bool> running{};
        std::vector<int> writes, completions; // Unsynchronised on purpose: the worker must serialise a key.
    };
    std::vector<Lane> lanes(keys);
    std::atomic<int> overlaps{}, held{};
    std::promise<void> release;
    const auto gate = release.get_future().share();
    int rejected{};
    {
        PersistenceWorker worker(16, threads);
        // Occupy every thread, so that the queue is certain to fill up before it moves.
        for (int i = 0; i < threads; ++i)
            ASSERT_TRUE(worker.submit({"gate", std::to_string(i)}, 1, [&held, gate] {
                ++held;
                gate.wait_for(std::chrono::seconds(10));
            }));
        const auto start_limit = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (held < threads && std::chrono::steady_clock::now() < start_limit)
            std::this_thread::yield();
        EXPECT_EQ(held, threads);
        const auto deliver = [&] { worker.deliver([](const auto &, auto) { return true; }); };
        for (int job = 0; job < jobs; ++job)
            for (int key = 0; key < keys; ++key) {
                auto &lane = lanes[static_cast<std::size_t>(key)];
                while (!worker.submit({"owner", std::to_string(key)}, 1,
                                      [&, job] {
                                          overlaps += lane.running.exchange(true);
                                          lane.writes.push_back(job);
                                          std::this_thread::yield();
                                          lane.running = false;
                                      },
                                      [&lane, job] { lane.completions.push_back(job); })) {
                    if (!rejected++)
                        release.set_value();
                    deliver();
                    std::this_thread::yield();
                }
            }
        worker.request_stop();
        const auto limit = std::chrono::steady_clock::now() + std::chrono::seconds(10);
        while (!worker.stopped() && std::chrono::steady_clock::now() < limit)
            std::this_thread::yield();
        ASSERT_TRUE(worker.stopped());
        EXPECT_FALSE(worker.fatal());
        deliver();
    }
    std::vector<int> expected(jobs);
    std::iota(expected.begin(), expected.end(), 0);
    for (const auto &lane : lanes) {
        EXPECT_EQ(lane.writes, expected);
        EXPECT_EQ(lane.completions, expected);
    }
    EXPECT_EQ(overlaps, 0);
    EXPECT_GT(rejected, 0);
}

TEST(PersistenceWorkerTest, FatalReachesEveryBusyThreadAndReportsEachDiscardedJobOnce) {
    using namespace std::chrono_literals;
    constexpr int busy = 3, queued = 5;
    std::promise<void> release;
    const auto gate = release.get_future().share();
    std::atomic<int> started{}, discarded_ran{};
    std::vector<std::vector<int>> completions(busy);
    std::atomic<bool> cleaned{};
    PersistenceWorker worker(64, busy + 1);
    for (int key = 0; key < busy; ++key) {
        auto &done = completions[static_cast<std::size_t>(key)];
        ASSERT_TRUE(worker.submit({"owner", std::to_string(key)}, 1, [&, gate] {
            ++started;
            gate.wait_for(5s);
        }, [&done] { done.push_back(0); }));
        for (int job = 1; job <= queued; ++job)
            ASSERT_TRUE(worker.submit({"owner", std::to_string(key)}, 1, [&] { ++discarded_ran; },
                                      [&done, job] { done.push_back(job); }, true));
    }
    const auto until = [](auto done) {
        const auto limit = std::chrono::steady_clock::now() + 3s;
        while (!done() && std::chrono::steady_clock::now() < limit)
            std::this_thread::yield();
        return done();
    };
    ASSERT_TRUE(until([&] { return started == busy; }));
    ASSERT_TRUE(worker.submit({"other", "x"}, 1, [] { throw std::runtime_error("first"); }));
    ASSERT_TRUE(until([&] { return bool(worker.fatal()); }));
    EXPECT_TRUE(worker.finish_owner("owner", [&] { cleaned = true; }));
    EXPECT_FALSE(worker.accepting());
    EXPECT_FALSE(cleaned); // The running writes still use the owner's state.
    release.set_value();
    ASSERT_TRUE(until([&] { return worker.stopped(); }));
    EXPECT_TRUE(cleaned);
    EXPECT_EQ(discarded_ran, 0);
    try {
        std::rethrow_exception(worker.fatal());
    } catch (const std::runtime_error &error) {
        EXPECT_STREQ(error.what(), "first");
    }
    worker.deliver([](const auto &, auto) { return true; });
    for (const auto &done : completions)
        EXPECT_EQ(done, (std::vector<int>{0, 1, 2, 3, 4, 5}));
}
} // namespace
