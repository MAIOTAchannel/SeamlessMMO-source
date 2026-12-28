#pragma once
#include <seamless/zone/outbox_coordinators.hpp>

namespace seamless::zone {
// ZoneTransferOrchestrationCanonical.Populate copies both original placement tuples.
template <class To> To transfer_packet(const gameshared::ZoneTransferIdentity &id, const std::string &hash) {
    To a{};
    a.protocol_version = 2;
    a.handoff_id = id.handoff_id;
    a.transfer_id = id.transfer_id;
    a.handoff_payload_hash = hash;
    a.source_protocol_version = id.source.protocol_version;
    a.source_session_id = id.source.session_id;
    a.source_user_id = id.source.user_id;
    a.source_auth_session_id = id.source.auth_session_id;
    a.source_session_epoch = id.source.session_epoch;
    a.source_consumer_epoch = id.source.consumer_epoch;
    a.source_consumer_claim_id = id.source.consumer_claim_id;
    a.source_gateway_instance_id = id.source.gateway_instance_id;
    a.source_routing_owner_fencing_token = id.source.routing_owner_fencing_token;
    a.source_placement_id = id.source.placement_id;
    a.source_zone_id = id.source.zone_id;
    a.source_zone_name = id.source.zone_name;
    a.source_zone_generation = id.source.zone_generation;
    a.source_admission_attempt_id = id.source.admission_attempt_id;
    a.source_admission_purpose = id.source.admission_purpose;
    a.source_transfer_id = id.source.transfer_id;
    a.destination_protocol_version = id.destination.protocol_version;
    a.destination_session_id = id.destination.session_id;
    a.destination_user_id = id.destination.user_id;
    a.destination_auth_session_id = id.destination.auth_session_id;
    a.destination_session_epoch = id.destination.session_epoch;
    a.destination_consumer_epoch = id.destination.consumer_epoch;
    a.destination_consumer_claim_id = id.destination.consumer_claim_id;
    a.destination_gateway_instance_id = id.destination.gateway_instance_id;
    a.destination_routing_owner_fencing_token = id.destination.routing_owner_fencing_token;
    a.destination_placement_id = id.destination.placement_id;
    a.destination_zone_id = id.destination.zone_id;
    a.destination_zone_name = id.destination.zone_name;
    a.destination_zone_generation = id.destination.zone_generation;
    a.destination_admission_attempt_id = id.destination.admission_attempt_id;
    a.destination_admission_purpose = id.destination.admission_purpose;
    a.destination_transfer_id = id.destination.transfer_id;
    return a;
}
// ZoneTransferDrainCoordinator.cs:23-170. All calls run on the host owner thread.
class PlacementTransferDrainCoordinator final : public TransferDrainCoordinator {
  public:
    PlacementTransferDrainCoordinator(PlacementOutboxRuntime &, OutboxLifecycleRegistry &, std::string key,
                                      std::size_t maximum);
    bool begin(const Begin &, const OutboxConnection &) override;
    bool abort(const Abort &, const OutboxConnection &, std::optional<AbortAck> &) override;
    void drain_main_loop() override;
    std::optional<Outbound> dequeue() override;
    bool authorize_control(const Outbound &, const OutboxConnection &) const override;
    bool complete_abort_ack(const AbortAck &) override;
    bool resolve_switch_retirement(const progress_wire::ZoneSourceRetire2Packet &,
                                   std::string &) const override;
    bool apply_retirement(const progress_wire::ZoneSourceRetireConfirm2Packet &, const OutboxConnection &,
                          std::optional<Applied> &) override;
    bool rebind_applied(std::string_view, const OutboxConnection &) override;
    bool complete_applied_receipt(const AppliedReceipt &, const OutboxConnection &) override;
    bool complete(std::string_view) override;
    void dispose() override;
    std::size_t count() const override { return entries_.size(); }

  private:
    using Phase = PlacementOutboxRuntime::Phase;
    struct Entry {
        Begin begin;
        gameshared::ZoneLifecycleSignedHandoff handoff;
        gameshared::ZoneLifecycleCorrelations correlations;
        PlacementTuple source;
        OutboxConnection peer;
        Phase phase{Phase::active};
        std::optional<Phase> persisted;
        bool busy{}, failed{}, fenced{}, sealed{}, queued{};
        std::int64_t final{};
        std::optional<Ready> ready;
        std::optional<AbortAck> abort;
        std::optional<Applied> applied;
    };
    using Handle = std::shared_ptr<Entry>;
    Handle lookup(std::string_view) const;
    bool current(const Entry &) const;
    static bool matches(const Entry &, const AuthorityRecord &, Phase);
    bool persist(const Handle &, Phase);
    void schedule(const Handle &);
    std::string key_;
    std::size_t maximum_;
    PlacementOutboxRuntime &runtime_;
    OutboxLifecycleRegistry &registry_;
    bool disposed_{};
    std::map<std::string, Handle, std::less<>> entries_;
    std::deque<Handle> outbound_;
};
} // namespace seamless::zone
