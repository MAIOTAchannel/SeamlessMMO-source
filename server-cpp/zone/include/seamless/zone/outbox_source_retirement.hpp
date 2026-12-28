#pragma once
#include <seamless/zone/outbox_coordinators.hpp>

namespace seamless::zone {
// ZoneSourceRetirementCoordinator.cs:74-366. Call from the owner thread after normal/transfer readiness.
class PlacementSourceRetirementCoordinator final : public SourceRetirementCoordinator {
  public:
    PlacementSourceRetirementCoordinator(PlacementOutboxRuntime &, OutboxLifecycleRegistry &,
                                         GatherPermitRegistry &, OutboxEventSender *, std::size_t maximum);
    ~PlacementSourceRetirementCoordinator() override;
    using SourceRetirementCoordinator::request;
    bool request(const Request &, const OutboxConnection &, std::optional<Receipt> &, bool &) override;
    bool confirm(const Confirm &, const OutboxConnection &) override;
    bool apply_normal_retirement(const Confirm &, const OutboxConnection &,
                                 std::optional<Applied> &) override;
    bool poll_normal_retirement(const Receipt &, const OutboxConnection &, std::optional<Applied> &) override;
    bool current_normal_applied_confirm(const Confirm &, const OutboxConnection &) const override;
    bool authorize_normal_applied(const Applied &, const OutboxConnection &) const override;
    bool rebind_normal_applied(std::string_view, const OutboxConnection &, bool &) override;
    bool complete_normal_applied_receipt(const AppliedReceipt &, const OutboxConnection &) override;
    void drain_main_loop() override;
    Claim claim_local_retirement() override;
    bool complete_local_retirement(const Claim &, std::optional<Receipt> &) override;
    bool abort_local_retirement(const Claim &) override;
    std::size_t obligation_count_for_tests() const override { return entries_.size(); }
    std::size_t confirmed_count_for_tests() const override { return confirmed_.size(); }
    std::size_t pending_local_leave_count_for_tests() const override { return leave_.size(); }
    bool copy_diagnostic_stages(std::span<int>) const override;
    bool confirmed_receipt(const Confirm &) const override;
    bool pending_local_retirement_for_session(std::string_view) const override;
    bool known_exact_request(const Request &) const override;
    void dispose() override;
    // ZoneSourceRetirementCoordinator.cs:74-75. Optional owner-thread cleanup injection.
    std::function<bool(const Request &)> retire_permits_for_tests, retire_sender_for_tests;

  private:
    using Phase = PlacementOutboxRuntime::Phase;
    enum class Stage {
        legacy,
        record_deferred,
        record_pending,
        recorded,
        accept_deferred,
        accept_pending,
        accepted,
        physical_pending,
        physical,
        receipt_deferred,
        receipt_pending,
        receipt_durable,
        confirm_deferred,
        confirm_pending,
        confirmed,
        recovery
    };
    struct Entry {
        Request request;
        Receipt receipt;
        PlacementTuple tuple;
        PlacementOutboxRuntime::Receipt stable;
        OutboxConnection trusted, applied_peer;
        Stage stage{Stage::record_deferred};
        std::optional<bool> completion;
        PlacementOutboxRuntime::Metadata metadata;
        Claim claim;
        std::optional<Applied> applied;
        bool legacy{}, recovery{}, physical{}, permits_retired{}, sender_retired{}, cleanup{}, local_left{},
            receipt_ready{}, queued{};
    };
    using Handle = std::shared_ptr<Entry>;
    Handle lookup(std::string_view) const;
    void drive(const Handle &);
    void release_metadata(const Handle &);
    bool confirm_durable(const Handle &, const Confirm &, const OutboxConnection &);
    PlacementOutboxRuntime &runtime_;
    OutboxLifecycleRegistry &registry_;
    GatherPermitRegistry &permits_;
    OutboxEventSender *sender_;
    std::size_t maximum_;
    std::map<std::string, Handle, std::less<>> entries_, confirmed_;
    std::deque<std::string> confirmed_order_;
    std::deque<Handle> leave_;
    std::shared_ptr<int> lifetime_ = std::make_shared<int>();
};
} // namespace seamless::zone
