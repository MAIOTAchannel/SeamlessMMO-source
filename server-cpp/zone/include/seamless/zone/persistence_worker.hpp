#pragma once
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <exception>
#include <functional>
#include <map>
#include <mutex>
#include <optional>
#include <set>
#include <string>
#include <thread>
#include <vector>

namespace seamless::zone {
class PersistenceWorker {
  public:
    using Job = std::function<void()>;
    using Generation = std::uint64_t;
    using Key = std::pair<std::string, std::string>;
    explicit PersistenceWorker(std::size_t capacity, std::size_t threads = 1);
    ~PersistenceWorker();
    struct Slot {
        const PersistenceWorker *owner;
        std::uint64_t token;
    };
    std::optional<Slot> reserve(Key key);
    bool submit_reserved(Slot slot, Generation generation, Job write, Job completion = {},
                         bool complete_if_discarded = false);
    void invalidate(Slot slot);
    bool submit(Key key, Generation generation, Job write, Job completion = {},
                bool complete_if_discarded = false);
    // Called on the game thread. A removed or replaced runtime supplies false.
    void deliver(const std::function<bool(const Key &, Generation)> &current);
    // Preserve other runtimes' completions on a shared persistence worker.
    void deliver_for(std::string_view owner, const std::function<bool(const Key &, Generation)> &current);
    // Schedule teardown after an owner's writes, including the currently running write.
    // Returns false only after the worker has already stopped.
    bool finish_owner(std::string owner, Job cleanup);
    void request_stop(Job after_queue = {});
    bool has_completions(std::string_view owner) const;
    bool accepting() const;
    bool stopped() const;
    std::exception_ptr fatal() const;

  private:
    struct Work {
        Generation generation;
        Job write, completion;
        bool complete_if_discarded;
    };
    struct Done {
        Key key;
        Generation generation;
        Job completion;
    };
    Job finalizer_;
    std::map<std::string, Job> owner_finalizers_;
    void run();
    void discard_queued_locked();
    void enqueue_locked(Key key, Generation generation, Job write, Job completion,
                        bool complete_if_discarded);
    std::uint64_t token_{};
    std::map<std::uint64_t, Key> reserved_;
    std::size_t capacity_, queued_{};
    mutable std::mutex mutex_;
    std::condition_variable changed_;
    bool accepting_{true}, stopped_{};
    std::exception_ptr fatal_;
    std::map<Key, std::deque<Work>> queues_;
    std::deque<Key> ready_;
    std::deque<Done> done_;
    std::set<Key> in_flight_keys_;
    bool cleaning_owner_{}, finalizing_{};
    std::vector<std::thread> threads_;
};
} // namespace seamless::zone
