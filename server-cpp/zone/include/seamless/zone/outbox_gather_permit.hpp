#pragma once
#include <seamless/zone/outbox_coordinators.hpp>
namespace seamless::zone {
class PlacementGatherPermitRegistry final : public GatherPermitRegistry {
  public:
    using GatherPermitRegistry::claim_recovery;
    using GatherPermitRegistry::current_outbound_control;
    using GatherPermitRegistry::dequeue_outbound;
    using GatherPermitRegistry::request;
    PlacementGatherPermitRegistry(PlacementOutboxRuntime &, OutboxLifecycleRegistry &, std::size_t maximum,
                                  std::function<std::int64_t()> unix_ms);
    bool request(const Request &, const OutboxConnection &, bool, std::optional<Grant> &,
                 std::string &) override;
    bool claim_recovery(const Claim &, const OutboxConnection &, std::optional<Receipt> &) override;
    bool unbind_recovery_claim(const Claim &) override;
    bool release(const Release &, const OutboxConnection &, std::optional<Receipt> &) override;
    bool release_from_current_transport_owner(const Release &, const OutboxConnection &,
                                              std::optional<Receipt> &) override;
    bool release_recovery(const Release &, const OutboxConnection &, std::optional<Receipt> &) override;
    void drain_main_loop() override;
    void request_recovery_offers() override;
    std::size_t pending_outbound_count_for_drain() const override { return queue_.size(); }
    std::size_t active_count_for_tests() const override { return active_.size(); }
    std::size_t active_count_for_placement(std::string_view) const override;
    std::size_t pending_recovery_offer_count_for_tests() const override;
    bool retire_placement(const progress_wire::ZoneSourceRetire2Packet &) override;
    std::optional<Outbound> dequeue_outbound(std::function<void(bool)> &) override;
    bool current_outbound_control(const Outbound &, const OutboxConnection &, bool) const override;
    bool obsolete_outbound_control(const Outbound &) const override;
    void dispose() override;

  private:
    friend struct PlacementPersistenceTestAccess;
    using Phase = gameshared::ZoneLifecyclePermitPhase;
    struct Entry {
        Request request;
        gameshared::ZoneLifecycleGatherPermit permit;
        OutboxConnection owner, release_peer;
        std::shared_ptr<PlacementOutboxRuntime::Permit> ticket;
        Phase durable = Phase::none;
        std::optional<Phase> completed;
        bool busy{}, release_started{}, capacity_released{}, queued{}, published{}, faulted{};
        std::optional<Claim> claim;
        std::optional<Offer> offer;
        bool unbound{}, proof_pending{}, offer_queued{};
        unsigned exponent{};
        std::int64_t next_offer{};
    };
    using Handle = std::shared_ptr<Entry>;
    struct Output {
        Handle entry;
        Outbound packet;
    };
    bool advance(const Handle &, Phase);
    bool release_impl(const Release &, const OutboxConnection &, bool, bool, std::optional<Receipt> &);
    bool authority(const Entry &, Phase) const;
    bool live(const Entry &, const OutboxConnection &) const;
    void refresh_one();
    void retry(Entry &);
    void finish(const Output &, bool);
    PlacementOutboxRuntime &runtime_;
    OutboxLifecycleRegistry &registry_;
    std::size_t maximum_;
    std::function<std::int64_t()> now_;
    std::map<std::string, Handle, std::less<>> active_, tombstones_;
    std::vector<Handle> ordered_;
    std::deque<Output> queue_;
    std::size_t cursor_{};
    bool offers_{};
    std::shared_ptr<int> lifetime_ = std::make_shared<int>();
};
} // namespace seamless::zone
