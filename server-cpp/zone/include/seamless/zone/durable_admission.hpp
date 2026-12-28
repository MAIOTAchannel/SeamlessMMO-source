#pragma once
#include <seamless/zone/admission.hpp>
#include <seamless/zone/placement_outbox_runtime.hpp>
namespace seamless::zone {
class DurableAdmissionCoordinator final : public AdmissionCoordinator {
  public:
    using Clock = std::function<std::int64_t()>;
    DurableAdmissionCoordinator(PlacementOutboxRuntime &, OutboxLifecycleRegistry &, std::size_t maximum,
                                std::string handoff_key, gameshared::TransferSkillCatalogSnapshot catalog,
                                Clock utc_ticks);
    ~DurableAdmissionCoordinator() override;
    void dispose() override;
    // ZoneOutboxAdmissionCoordinator.cs:161,290-302. Owner-thread observations return copies.
    bool mark_initial_admission_event_path_opened(const Join &);
    bool can_accept_lifecycle_event(const Join &) const;
    std::optional<Join> active_lifecycle_snapshot(const Committed &) const;
    std::size_t active_lifecycle_count() const { return registry_.count(); }
    std::size_t pending_admission_count() const { return pending_.size(); }
    std::size_t pending_gameplay_activation_count() const { return gameplay_.size(); }
    bool recovery_lifecycle_enabled() const { return false; }
    void pump();
    void before_host_drain();
    void after_host_drain();
    void bind_admission_barrier(std::function<bool()> allowed) { barrier_ = std::move(allowed); }
    void attach_host(std::function<bool()> allowed, std::function<void()> detach);
    bool try_begin(const Join &) override;
    bool authorize(const PlacementTuple &, const netpacket::packets::ZoneTransferSkillHandoff2Packet &,
                   const OutboxConnection &) override;
    void cancel(const Join &, std::string_view) override;
    std::optional<netpacket::packets::ZoneInitialAdmissionCleanupProof2Packet> cleanup_proof() override;
    std::optional<netpacket::packets::ZoneInitialAdmissionCleanupAckReceipt2Packet>
    acknowledge(const netpacket::packets::ZoneInitialAdmissionCleanupAck2Packet &) override;
    std::optional<Result> dequeue_result() override;
    bool can_publish(const Result &) override;
    bool mark_ready(const Result &) override;
    bool retain_prepared_ready(const Result &) override;
    bool commit(const Committed &, const OutboxConnection &, std::optional<Receipt> &) override;
    std::optional<Activation> dequeue_activation() override;
    void abandon(const Join &) override;
    bool complete(const Join &, Receipt &) override;
    bool detach_committed(const Join &, const OutboxConnection &disconnected) override;
    bool rebind_committed(const Committed &, const OutboxConnection &) override;
    bool current_prepared(const PlacementTuple &) override;
    bool commit_prepared(const gameshared::OrchestrationRequest &, const OutboxConnection &) override;
    bool submit_visit(const Join &) override;
    std::size_t reserved_count() const override;
    bool ordinary_admission_open() const override;

  private:
    enum class Phase {
        waiting,
        opening,
        ready,
        prepared,
        published,
        intent_pending,
        intent_writing,
        active_pending,
        active_writing,
        await_rebind,
        recovery
    };
    struct Pending {
        Join join;
        PlacementTuple tuple;
        OutboxConnection connection, detached;
        Phase phase{Phase::waiting};
        bool event_path_opened{};
        std::int64_t started{};
    };
    using Entry = std::shared_ptr<Pending>;
    Entry find(const PlacementTuple &) const;
    bool open(const Entry &, std::optional<gameshared::ZoneLifecycleSignedHandoff>);
    bool publish(const Entry &);
    void persist(const Entry &);
    PlacementOutboxRuntime &runtime_;
    OutboxLifecycleRegistry &registry_;
    std::size_t maximum_;
    std::string key_;
    gameshared::TransferSkillCatalogSnapshot catalog_;
    Clock now_;
    std::function<bool()> barrier_;
    std::function<void()> detach_;
    std::map<std::string, Entry> pending_;
    std::deque<Result> results_;
    std::deque<Activation> activations_;
    struct Gameplay {
        Activation activation;
        bool abandoned{};
    };
    std::map<std::string, Gameplay> gameplay_;
    std::shared_ptr<int> lifetime_ = std::make_shared<int>();
};
} // namespace seamless::zone
