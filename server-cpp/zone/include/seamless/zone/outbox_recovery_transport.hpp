#pragma once
#include <seamless/zone/outbox_coordinators.hpp>
#include <seamless/zone/outbox_discovery.hpp>
namespace seamless::zone {
class PlacementRecoveryTransportCoordinator final : public LifecycleRecoveryTransportCoordinator {
  public:
    struct Options {
        std::filesystem::path root;
        std::size_t maximum{};
        std::uint64_t read_budget{};
        std::chrono::milliseconds retry{5000}, resend{2000}, refresh_lead{20000};
    };
    // ZoneLifecycleRecoveryTransportCoordinator.cs:133-174. All APIs except the supplied acquire run on the
    // owner thread.
    PlacementRecoveryTransportCoordinator(
        PlacementOutboxRuntime &, Options, PlacementOutboxRuntime::Acquire,
        std::function<std::chrono::system_clock::time_point()> clock = std::chrono::system_clock::now,
        std::function<std::string()> recovery_id = {});
    ~PlacementRecoveryTransportCoordinator() override;
    RecoveryBarrier barrier() const override { return barrier_; }
    std::size_t obligation_count() const override { return entries_.size(); }
    std::size_t retained_diagnostic_count() const override { return diagnostics_.size(); }
    std::string retained_diagnostic_summary() const override;
    std::optional<Peer> current_peer() const override { return peer_; }
    bool quiescent() const override;
    void update_registration(const std::string &, const std::string &, std::int64_t) override;
    void bind(Peer) override;
    void unbind(Peer) override;
    std::optional<std::pair<Peer, RecoveryOutbound>> dequeue_outbound() override;
    void drain_main_loop() override;
    RecoveryIngress
    on_owner_binding_reply(Peer,
                           const progress_wire::ZoneLifecycleRecoveryOwnerBindingReply2Packet &) override;
    RecoveryIngress on_lifecycle_command(Peer, const Command &) override;
    RecoveryIngress
    on_recovered_event_ack(Peer, const progress_wire::ZoneLifecycleRecoveredEventAck2Packet &) override;
    RecoveryIngress on_claim_ack(Peer, const ClaimAck &) override;
    void dispose() override;

  private:
    using Time = std::chrono::system_clock::time_point;
    using Hello = progress_wire::ZoneLifecycleRecoveryBootstrapHello2Packet;
    using OwnerReply = progress_wire::ZoneLifecycleRecoveryOwnerBindingReply2Packet;
    using Offer = progress_wire::ZoneLifecycleRecoveryOffer2Packet;
    using Claim = progress_wire::ZoneLifecycleRecoveryCreateClaimAck2Packet;
    using ClaimOffer = progress_wire::ZoneLifecycleClaimRecoveryOffer2Packet;
    using CheckpointRequest = progress_wire::ZoneLifecycleRecoveryCheckpointRequest2Packet;
    using KnownRequest = std::variant<ClaimOffer, CheckpointRequest>;
    struct Capability {
        std::mutex gate;
        // Jobs read it under gate. revoke() clears it first, so jobs still waiting for gate exit at once.
        std::atomic<bool> current{true};
        // On return, no job is working under this capability any more.
        void revoke() {
            current = false;
            std::lock_guard lock(gate);
        }
    };
    friend struct PlacementPersistenceTestAccess;
    struct Entry {
        std::optional<OwnerReply> owner;
        std::optional<Offer> offer;
        std::optional<KnownRequest> known;
        std::optional<Claim> claim;
        std::string receipt_id;
        std::optional<JournalEntry> pending;
        std::optional<progress_wire::ZoneLifecycleRecoveredEventOffer2Packet> event_offer;
        std::shared_ptr<Capability> claim_peer;
        bool checkpoint_pending{};
        DiscoveryCandidate candidate;
        PlacementOutboxRuntime::RecoveryHandle handle;
        std::optional<LeaseProof> proof;
        std::optional<Hello> hello;
        // CurrentRequestDraft verifies the live journal captured along with the outgoing evidence.
        gameshared::ZoneLifecycleOutboxSnapshot request_journal;
        std::int64_t revision{};
        bool preparing{}, busy{};
        Time next_prepare{}, next_send{};
    };
    using Handle = std::shared_ptr<Entry>;
    using Phase = gameshared::ZoneLifecycleAuthorityPhase;
    using PermitPhase = gameshared::ZoneLifecyclePermitPhase;
    bool persist_step(const Handle &, const AuthorityRecord &,
                      const gameshared::ZoneLifecycleOutboxSnapshot &, Phase, PermitPhase,
                      std::string retirement = {});
    void progress(const Handle &, const AuthorityRecord &, Time);
    bool release(const Handle &, const AuthorityRecord &);
    void replay(const Handle &, const AuthorityCheckpoint &, Time);
    void discover(Time);
    void drive(const std::shared_ptr<Entry> &, Time);
    void update_barrier();
    PlacementOutboxRuntime &runtime_;
    Options options_;
    PlacementOutboxRuntime::Acquire acquire_;
    std::function<Time()> clock_;
    std::function<std::string()> recovery_id_;
    std::shared_ptr<int> lifetime_ = std::make_shared<int>();
    std::vector<Peer> eligible_;
    std::optional<Peer> peer_;
    std::shared_ptr<Capability> capability_;
    std::string zone_, name_, found_zone_, found_name_;
    std::int64_t generation_{};
    bool discovered_{};
    RecoveryBarrier barrier_{RecoveryBarrier::awaiting_lineage};
    DiscoveryStatus discovery_{DiscoveryStatus::lineage_unavailable};
    std::vector<std::pair<DiscoveryIssue, std::string>> diagnostics_;
    std::vector<std::shared_ptr<Entry>> entries_;
    std::deque<std::pair<Peer, RecoveryOutbound>> outbound_;
    Time next_discovery_{};
};
} // namespace seamless::zone
