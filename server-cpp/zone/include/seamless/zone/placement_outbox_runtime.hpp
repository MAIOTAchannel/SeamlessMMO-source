#pragma once
#include <seamless/zone/authority_sidecar.hpp>
#include <seamless/zone/outbox_lifecycle_registry.hpp>
#include <seamless/zone/persistence_worker.hpp>

namespace seamless::zone {
struct PlacementStorage {
    OutboxIdentity identity;
    JournalAuthority authority;
    std::optional<LeaseProof> opened_lease;
    std::unique_ptr<AuthoritySidecar> sidecar;
    std::unique_ptr<OutboxJournal> journal;
    std::atomic<bool> transfer_production_fenced{};
    std::atomic<bool> normal_close_intent_durable{};
    // ZonePlacementOutboxRuntime.cs RefreshTransportProofWorker. Only callable on the storage worker.
    std::optional<LeaseProof> refresh_transport_proof() const;
};
enum class PlacementOpenMode { create_new, require_existing };
enum class PlacementEventTicketState { reserved, committed, canceled, shutdown_faulted };
class PlacementEventReservation {
  public:
    PlacementEventTicketState state() const { return state_.load(); }
  private:
    mutable std::atomic<PlacementEventTicketState> state_{PlacementEventTicketState::reserved};
    friend class PlacementOutboxRuntime;
    std::string placement_;
    std::uint64_t generation_{};
    JournalReservation journal_{};
    PersistenceWorker::Slot slot_{};
    std::int64_t ticks_{};
};
using PlacementEventTicket = std::shared_ptr<const PlacementEventReservation>;
enum class PlacementEventOutcome { none, durable_enqueued, reservation_canceled, persisted_but_fenced, faulted };

enum class PlacementControl { none, read_oldest, terminal_acknowledged, sealed, close_eligible };
struct PlacementCompletion {
    PlacementControl control{};
    std::string saved_bytes;
    std::optional<LeaseProof> transport_proof;
    bool success{};
    bool worker_stopped{};
    AuthorityCheckpoint checkpoint;
    std::exception_ptr error;
    gameshared::ZoneLifecycleOutboxSnapshot journal;
    PlacementEventTicket ticket;
    PlacementEventOutcome event_outcome{};
    std::optional<gameshared::ZoneProgressEvent> event;
};
// Mutations execute on the persistence thread. Completion is delivered by pump on the owner thread.
class PlacementOutboxRuntime {
  public:
    struct DataLimits {
        std::size_t jobs;
        std::int64_t bytes;
    };
    using Acquire = std::function<JournalAuthority(const OutboxIdentity &)>;
    using Job = std::function<void(PlacementStorage &)>;
    using Done = std::function<void(const PlacementCompletion &)>;
    // Acquire and storage jobs may run concurrently for distinct placement keys.
    PlacementOutboxRuntime(
        std::filesystem::path root, JournalLimits limits, std::size_t max_placements, std::size_t queue_slots,
        Acquire acquire,
        std::function<std::chrono::steady_clock::time_point()> monotonic = std::chrono::steady_clock::now,
        std::optional<DataLimits> data_limits = std::nullopt,
        std::shared_ptr<PersistenceWorker> shared_worker = {}, std::size_t worker_threads = 4);
    ~PlacementOutboxRuntime();
    bool open(gameshared::ZoneLifecycleAuthorityRecord initial, Done done);
    // ZonePlacementOutboxRuntime.cs TryOpen/TryReserveSourceRetirement/TryCommitSourceRetirement.
    // Explicit journal-only placement. Existing authority files must use the authorized open path.
    bool open_legacy(OutboxIdentity, bool create, Done);
    bool open_legacy(OutboxIdentity, PlacementOpenMode, Done);
    bool legacy_placement(std::string_view id) const;
    bool detach_legacy_retirement(const PlacementTuple &,std::int64_t final_sequence,std::function<void(bool)> done);
    // ZonePlacementOutboxRuntime.cs:1253. A transfer Begin waits until a pending control write completes.
    bool pending_control(std::string_view id) const {
        auto it = placements_.find(id);
        return it != placements_.end() && it->second->control_jobs != 0;
    }
    class AuthorityOpenError : public std::runtime_error {
      public:
        AuthorityOpenError(AuthorityLoad result, const char *message)
            : std::runtime_error(message), status(result) {}
        AuthorityLoad status;
    };
    struct DatabaseCheckpoint {
        std::int64_t generation{};
        std::string sha256; // Raw 32-byte digest, as in AuthorityCheckpoint::proves.
    };
    // ZonePlacementOutboxRuntime.cs:375-405,1626-1651. Only a successful owned open grants this generation.
    class RecoveryPlacement {
        friend class PlacementOutboxRuntime;
        bool database_open_{};
        mutable bool checkpoint_pending_{};
        const PlacementOutboxRuntime *owner_{};
        std::uint64_t generation_{};

      public:
        PlacementTuple original;
        LeaseProof proof;
        std::string attempt;
        bool terminal{};
    };
    using RecoveryHandle = std::shared_ptr<const RecoveryPlacement>;
    bool prepare_recovery(const PlacementTuple &, Acquire recovery_lease,
                          std::function<void(RecoveryHandle)>);
    // ZoneLifecycleAuthorityRuntime.cs:712,1509,1522. Previous proof always selects the current slot.
    bool open_checkpoint_recovery(const PlacementTuple &, Acquire, DatabaseCheckpoint,
                                  std::function<void(RecoveryHandle, std::exception_ptr)>);
    bool checkpoint_pending(const RecoveryHandle &) const;
    bool acknowledge_checkpoint(const RecoveryHandle &, const DatabaseCheckpoint &);
    bool persist_checkpoint(const RecoveryHandle &, gameshared::ZoneLifecycleAuthorityRecord, Done);
    std::optional<AuthorityCheckpoint> recovery_checkpoint(const RecoveryHandle &) const;
    std::optional<gameshared::ZoneLifecycleOutboxSnapshot> recovery_journal(const RecoveryHandle &) const;
    // ZonePlacementOutboxRuntime.cs RecoveredCompleteWorker. The registration capability
    // guards the entire confirmed-file retirement while the recovery lease is held.
    using WithRecoveryRegistration=std::function<void(const std::function<void()> &)>;
    bool complete_recovery(const RecoveryHandle &, const std::string &checkpoint, WithRecoveryRegistration, std::function<void(bool)>);
    bool recovery_post(const RecoveryHandle &, Job, Done);
    bool post(std::string_view placement, Job job, Done done);
    // ZonePlacementOutboxRuntime.cs:1078–1118. Owner thread queues disk/lease work and drains callbacks.
    bool read_oldest(std::string_view placement, Done done);
    bool acknowledge_terminal(std::string_view placement, std::optional<TerminalAck> ack, Done done = {});
    bool request_seal(std::string_view placement, Done done = {});
    // Renew every open placement's active lease in the background (see pump_keepalive). The zone enables it;
    // unit tests that count lease calls leave it off.
    void enable_lease_keepalive() { keepalive_ = true; }
    bool request_close(std::string_view placement, Done done = {});
    // ZonePlacementOutboxRuntime.cs:897, 1052, 1070. All calls are on the owner thread.
    // Reserve before applying damage. Complete exactly once using this same runtime and ticket.
    // A queued operation reports its reviewed journal event or cancellation from pump().
    PlacementEventTicket try_reserve_event(gameshared::ZoneProgressEvent, std::int64_t utc_ticks);
    bool try_commit_reserved(const PlacementEventTicket &, Done = {});
    bool try_cancel_reservation(const PlacementEventTicket &, Done = {});
    bool submit_event(gameshared::ZoneProgressEvent event, std::int64_t utc_ticks, Done done = {});
    struct View {
        AuthorityCheckpoint authority;
        gameshared::ZoneLifecycleOutboxSnapshot journal;
        std::size_t outstanding_data{};
        std::string maintenance;
    };
    // Owner thread. ZoneOutboxEventSender.CanPump permits Active, SealRequested and Draining.
    bool can_pump_event_sender(std::string_view placement) const;
    std::optional<View> current(std::string_view placement) const;
    // ZonePlacementOutboxRuntime.cs:148-189. Only an accepted exact normal-close Begin may register.
    bool bind_maintenance(const PlacementTuple &, std::string_view retirement, const OutboxConnection &);
    void rebind_maintenance(const PlacementTuple &, std::string_view retirement, const OutboxConnection &);
    void cancel_maintenance(const PlacementTuple &, std::string_view retirement);
    class Permit {
        friend struct PlacementPersistenceTestAccess;
        friend class PlacementOutboxRuntime;
        PersistenceWorker::Slot slot_{};
        OperationReservation journal_{};
        std::uint64_t generation_{};
        std::int32_t bytes_{};
        std::string placement_;

      public:
        enum class State { reserved, release_pending, released, faulted };
        State state() const { return state_; }

      private:
        State state_{State::reserved};
    };
    std::shared_ptr<Permit> reserve_operation(const gameshared::ZoneLifecycleGatherPermit &);
    void cancel_operation(const std::shared_ptr<Permit> &);
    bool release_operation(const std::shared_ptr<Permit> &, Done);
    // ZonePlacementOutboxRuntime.cs:1371-1536. Issued only after physical retirement completes.
    // The owner thread passes this capability back for ReceiptReady, Confirmed and terminal cleanup.
    class Retirement {
        friend class PlacementOutboxRuntime;
        const PlacementOutboxRuntime *owner_{};
        std::uint64_t generation_{};
    };
    using Metadata = std::shared_ptr<const Retirement>;
    using Receipt = gameshared::ZoneLifecycleRetirementReceipt;
    using Phase = gameshared::ZoneLifecycleAuthorityPhase;
    bool current_retirement(const PlacementTuple &, const Receipt &, Phase) const;
    bool advance_retirement(const PlacementTuple &, const Receipt &, Phase from, Phase to, Done);
    bool detach_retirement(const PlacementTuple &, const Receipt &, std::function<void(Metadata)>);
    bool persist_retired(const Metadata &, const PlacementTuple &, const Receipt &, Phase from, Phase to,
                         Done);
    std::optional<AuthorityRecord> retired_authority(const Metadata &) const;
    void release_retired(const Metadata &);
    void pump();
    void request_stop(std::function<void()> ready = {});
    bool stopped() const;
    bool accepting() const;
    std::size_t count() const { return placements_.size(); }

  private:
    struct Maintenance {
        PlacementTuple tuple;
        std::string retirement;
        OutboxConnection peer;
        std::int64_t token{}, observed_generation{};
        std::atomic<std::uint64_t> revision{};
        std::chrono::steady_clock::time_point next_attempt;
        std::optional<LeaseProof> last;
        bool busy{}, unavailable{};
    };
    static bool matches(const Maintenance &, const AuthorityRecord &, std::int64_t minimum_generation);
    static bool matches(const Maintenance &, const LeaseProof &, const std::optional<LeaseProof> &previous);
    struct Placement;
    void pump_maintenance(const std::shared_ptr<Placement> &);
    void pump_keepalive(const std::shared_ptr<Placement> &);
    bool keepalive_{};
    struct Placement {
        std::shared_ptr<Maintenance> maintenance;
        // Idle-lease keep-alive: see pump_keepalive.
        std::chrono::steady_clock::time_point next_keepalive{};
        bool keepalive_busy{};
        std::uint64_t generation{};
        PlacementStorage storage;
        View view;
        bool legacy{}, seal_requested{};
        std::atomic<bool> failed{}, cleanup_finished{};
        std::weak_ptr<const Retirement> metadata;
        std::shared_ptr<RecoveryPlacement> recovery;
        std::size_t control_jobs{};
        bool detaching{}, releasing{}, cleanup_queued{};
    };
    std::shared_ptr<Placement> owned(const Metadata &) const;
    static bool available(const Placement &);
    void pump_retirement_cleanup(const std::shared_ptr<Placement> &);
    std::map<std::uint64_t, std::shared_ptr<Placement>> retired_;
    bool open_recovery(const PlacementTuple &, Acquire, std::optional<DatabaseCheckpoint>,
                       std::function<void(RecoveryHandle, std::exception_ptr)>);
    bool control(std::string_view id, PlacementControl operation, std::optional<TerminalAck>, Done);
    std::deque<std::function<void()>> secondary_completions_;
    bool can_open_placement(std::string_view id);
    bool enqueue(const std::shared_ptr<Placement> &p, Job job, Done done, bool opening = false);
    std::filesystem::path root_;
    JournalLimits limits_;
    friend struct PlacementPersistenceTestAccess;
    std::size_t maximum_;
    DataLimits data_limits_;
    std::function<bool()> admission_probe_;
    Acquire acquire_;
    std::function<std::chrono::steady_clock::time_point()> monotonic_;
    std::map<std::string, std::shared_ptr<Placement>, std::less<>> placements_;
    std::uint64_t generation_{};
    std::size_t held_control_jobs_{};
    std::size_t held_data_jobs_{};
    std::int64_t held_data_bytes_{};
    bool use_event_ticket(const PlacementEventTicket &, bool commit, Done);
    void release_event_charge(Placement &, const PlacementEventReservation &);
    void close_worker_if_ready(bool force = false);
    void fault_permit(Placement &, Permit &);
    void schedule_fault_cleanup(const std::shared_ptr<Placement> &);
    std::map<std::uint64_t, std::shared_ptr<Permit>> unused_permits_;
    std::map<std::uint64_t, PlacementEventTicket> unused_events_;
    std::chrono::steady_clock::time_point stop_requested_{};
    std::function<void()> shutdown_callback_;
    bool stopping_{}, worker_closing_{}, shutdown_ready_{};
    const bool external_worker_;
    const std::string worker_owner_;
    std::shared_ptr<std::atomic<bool>> owner_finished_ = std::make_shared<std::atomic<bool>>(false);
    std::shared_ptr<PersistenceWorker> worker_lifetime_;
    PersistenceWorker &worker_;
};
} // namespace seamless::zone
