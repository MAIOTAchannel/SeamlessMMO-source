#pragma once
#include <atomic>
#include <chrono>
#include <cstdint>
#include <memory>
#include <mutex>
#include <optional>
#include <string>

namespace seamless::zone {
struct OutboxIdentity {
    std::string zone;
    std::int64_t generation;
    std::string user;
    std::int64_t epoch;
    std::string placement;
};
enum class LeaseMode { active, recovery };
struct LeaseProof {
    OutboxIdentity identity;
    LeaseMode mode;
    std::string holder, request;
    std::int64_t token, expiry_ms;
};
class LeaseClient;
class OutboxLease {
  public:
    ~OutboxLease();
    bool current() const;
    // Checks or, near the deadline, renews the lease. force_remote skips the verification cache.
    // Refused: a passed deadline, a released lease, a changed expiry in a Valid reply, and a "Fenced" renewal.
    // Not detected: a "check" answered "Invalid" (takeover by recovery, or the zone's registration lapsed).
    // That reply carries no token, so it is treated like no answer and the proof stays usable until a renewal
    // is refused or the deadline passes. Until then only the flock on the outbox files excludes another
    // writer, and only on the same host.
    std::optional<LeaseProof> refresh(std::chrono::milliseconds minimum, bool force_remote = false);
    bool release();

  private:
    friend class LeaseClient;
    OutboxLease(std::shared_ptr<const LeaseClient> client, LeaseProof proof,
                std::chrono::steady_clock::time_point requested);
    bool set_expiry(std::int64_t expiry);
    std::shared_ptr<const LeaseClient> client_;
    LeaseProof proof_;
    std::chrono::steady_clock::time_point deadline_{};
    // When the request behind the last good answer was sent, so a slow reply does not extend the cache.
    std::chrono::steady_clock::time_point last_verified_{};
    const std::chrono::milliseconds verify_cache_ttl_;
    mutable std::mutex mutex_;
    std::atomic<bool> valid_{true};
    std::atomic<std::chrono::steady_clock::rep> deadline_ticks_{};
};
class LeaseClient {
  public:
    LeaseClient(std::string base, std::string active, std::string recovery, std::chrono::milliseconds budget,
                std::chrono::milliseconds verify_cache_ttl = std::chrono::milliseconds(1000));
    std::unique_ptr<OutboxLease> acquire(OutboxIdentity identity, LeaseMode mode) const;
    bool validate(const LeaseProof &proof, const std::string &validator) const;

  private:
    friend class OutboxLease;
    struct Reply {
        std::string outcome;
        std::int64_t token{}, expiry{};
    };
    Reply send(const char *operation, const LeaseProof &proof, const std::string *validator = nullptr) const;
    std::string base_, active_, recovery_;
    std::chrono::milliseconds budget_, verify_cache_ttl_;
    std::shared_ptr<std::atomic<std::int64_t>> latest_utc_ = std::make_shared<std::atomic<std::int64_t>>(0);
};
} // namespace seamless::zone
