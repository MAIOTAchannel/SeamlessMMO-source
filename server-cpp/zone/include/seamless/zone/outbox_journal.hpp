#pragma once
#include <deque>
#include <functional>
#include <map>
#include <seamless/gameshared/lifecycle_authority.hpp>
#include <seamless/gameshared/zone_progress_event.hpp>
#include <seamless/zone/lease_client.hpp>
#include <seamless/zone/outbox_journal_files.hpp>
#include <seamless/zone/outbox_journal_frame.hpp>
#include <stop_token>
#include <unordered_set>

namespace seamless::zone {
struct JournalLimits {
    std::int32_t pending_count;
    std::int64_t payload_bytes, age_ticks, journal_bytes;
};
struct JournalEntry {
    gameshared::ZoneProgressEvent event;
    std::string bytes;
    std::int64_t ticks;
};
struct JournalState {
    std::deque<JournalEntry> pending;
    std::unordered_set<std::string> issued;
    std::int64_t sequence{-1}, last_event{}, ticks{}, length{}, pending_bytes{}, reserved{118};
    std::string hash = std::string(32, 0);
    bool sealed{}, partial{};
};
enum class JournalBoundary { before_write, after_write, after_sync };
struct JournalAuthority {
    std::function<bool()> verify;
    std::function<void(JournalBoundary)> boundary;
    LeaseMode mode{LeaseMode::active};
    std::function<bool()> current;
    std::function<std::optional<LeaseProof>(std::chrono::milliseconds)> capture;
    // Explicit physical retirement propagates release exceptions to its completion.
    std::function<void()> release{};
    // ZoneLifecycleAuthoritySidecar.cs uses the lease to supply its optional write fault injector.
    std::function<void(int, bool)> sidecar_boundary{};
    // Asks ZoneManager even while a cached verification is fresh. The check after the final fsync uses it;
    // without it that check uses verify. It is not a takeover detector: see OutboxLease::refresh for what it
    // refuses. The flock held on the outbox files excludes another writer on the same host.
    std::function<std::optional<LeaseProof>(std::chrono::milliseconds)> capture_remote{};
};
JournalAuthority journal_authority(std::shared_ptr<OutboxLease> lease, const OutboxIdentity &identity);
class PersistedButFenced : public std::runtime_error {
  public:
    explicit PersistedButFenced(std::string saved)
        : std::runtime_error("enqueue persisted but fenced"), bytes(std::move(saved)) {}
    std::string bytes;
};
struct JournalReservation {
    const void *owner;
    std::uint64_t token;
    std::int64_t payload_bytes{};
};
std::string outbox_digest(const OutboxIdentity &);
struct JournalInspectionBounds {
    std::uint64_t max_input;
    std::int64_t max_frames;
    std::chrono::steady_clock::time_point deadline;
    std::stop_token cancellation{};
};
class JournalInspectionLimit : public std::runtime_error {
  public:
    JournalInspectionLimit() : std::runtime_error("journal inspection limit exceeded") {}
};
JournalState inspect_journal(std::string_view bytes, const OutboxIdentity &, const JournalLimits &,
                             const JournalInspectionBounds *bounds = nullptr);
class TerminalAck {
  public:
    static TerminalAck validated(const gameshared::ZoneProgressEvent &event, bool recorded,
                                 std::string_view outcome, std::string_view response_id);

  private:
    friend class OutboxJournal;
    TerminalAck(const gameshared::ZoneProgressEvent &event, std::string_view result)
        : id(event.event_id), sequence(event.event_sequence), kind(event.kind), outcome(result) {}
    std::string id;
    std::int64_t sequence;
    gameshared::ZoneProgressEventKind kind;
    std::string outcome;
};
struct OperationReservation {
    const void *owner{};
    std::uint64_t token{};
};
class OutboxJournal {
  public:
    OutboxJournal(const std::filesystem::path &root, OutboxIdentity identity, JournalLimits limits,
                  JournalAuthority authority, bool create);
    JournalState state() const;
    gameshared::ZoneLifecycleOutboxSnapshot lifecycle_snapshot() const;
    std::optional<JournalReservation> reserve(gameshared::ZoneProgressEvent event, std::int64_t ticks,
                                              std::int64_t available_bytes = INT64_MAX,
                                              const std::function<bool(JournalReservation)> &accept = {});
    void cancel(JournalReservation);
    std::optional<OperationReservation> reserve_operation(std::int32_t frozen_request_bytes);
    void release_operation(OperationReservation);
    std::string commit(JournalReservation, std::int64_t ticks);
    std::optional<std::pair<JournalEntry, LeaseProof>> transport_read();
    void enqueue(std::string_view saved_event, std::int64_t ticks);
    void acknowledge(const TerminalAck &ack);
    void seal();

  private:
    void enqueue_locked(std::string_view saved_event, std::int64_t ticks);
    bool can_admit(std::int64_t ticks) const;
    struct Reserved {
        gameshared::ZoneProgressEvent event;
        std::int64_t size;
    };
    std::map<std::uint64_t, Reserved> reservations_;
    std::map<std::uint64_t, std::int32_t> operations_;
    std::uint64_t next_token_{};
    std::int64_t reserved_payload_{}, reserved_frames_{};
    mutable std::mutex gate_;
    void append(JournalKind kind, const std::string &payload);
    OutboxIdentity identity_;
    JournalLimits limits_;
    JournalAuthority authority_;
    std::unique_ptr<OutboxJournalFiles> files_;
    JournalState state_;
    bool faulted_{};
};
} // namespace seamless::zone
