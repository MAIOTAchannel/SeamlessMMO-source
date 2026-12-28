#pragma once
#include <seamless/zone/outbox_event_sender.hpp>
#include <seamless/zone/recovery.hpp>
#include <span>

namespace seamless::zone {
namespace progress_wire = netpacket::packets;
namespace drain_wire = netpacket::packets::Seamless::ZoneTransfer;
// Owner-thread interfaces. Gateway verifies registration and wraps the receiving peer
// in its per-incarnation capability. Outputs are copies; absence means no durable reply yet.
// Stage 2 provisional defaults are fail-closed until the corresponding state machine is wired.
class GatherPermitRegistry {
  public:
    using Request = progress_wire::ZoneGatherPermitRequest2Packet;
    using Grant = progress_wire::ZoneGatherPermitGrant2Packet;
    using Release = progress_wire::ZoneGatherPermitRelease2Packet;
    using Receipt = progress_wire::ZoneGatherPermitReleaseReceipt2Packet;
    using Claim = progress_wire::ZoneGatherPermitRecoveryClaim2;
    using Offer = progress_wire::ZoneGatherPermitRecoveryOffer2;
    using Outbound = std::variant<Grant, Receipt, Offer>;
    virtual ~GatherPermitRegistry() = default;
    // ZoneGatherPermitRegistry.cs:47-117. Pass current transport ownership separately from authentication.
    virtual bool request(const Request &, const OutboxConnection &, bool, std::optional<Grant> &grant,
                         std::string &superseded) {
        grant.reset();
        superseded.clear();
        return false;
    }
    bool request(const Request &p, const OutboxConnection &trusted, bool owner, std::optional<Grant> &grant) {
        std::string ignored;
        return request(p, trusted, owner, grant, ignored);
    }
    bool request(const Request &p, const OutboxConnection &trusted, std::optional<Grant> &grant) {
        return request(p, trusted, false, grant);
    }
    bool claim_recovery(const Claim &p, const OutboxConnection &trusted) {
        std::optional<Receipt> ignored;
        return claim_recovery(p, trusted, ignored);
    }
    // :118-192. Unbind only the exact previously accepted claim.
    virtual bool claim_recovery(const Claim &, const OutboxConnection &, std::optional<Receipt> &receipt) {
        receipt.reset();
        return false;
    }
    virtual bool unbind_recovery_claim(const Claim &) { return false; }
    // :194-251. Gateway selects the path established for the receiving peer.
    virtual bool release(const Release &, const OutboxConnection &, std::optional<Receipt> &r) {
        r.reset();
        return false;
    }
    virtual bool release_from_current_transport_owner(const Release &, const OutboxConnection &,
                                                      std::optional<Receipt> &r) {
        r.reset();
        return false;
    }
    virtual bool release_recovery(const Release &, const OutboxConnection &, std::optional<Receipt> &r) {
        r.reset();
        return false;
    }
    // :252-266. Call once after runtime completions; request offers on registration.
    virtual void drain_main_loop() {}
    virtual void request_recovery_offers() {}
    // ZoneGatherPermitRegistry.cs:348,353,354. Snapshot the queue length once at the start of each drain.
    virtual std::size_t active_count_for_tests() const { return 0; }
    virtual std::size_t pending_outbound_count_for_drain() const { return 0; }
    virtual std::size_t pending_recovery_offer_count_for_tests() const { return 0; }
    // :348-385. Runtime and retirement query outstanding permit ownership.
    virtual std::size_t active_count_for_placement(std::string_view) const { return 0; }
    virtual bool retire_placement(const progress_wire::ZoneSourceRetire2Packet &) { return false; }
    // :388-448. Invoke completion once with the actual reliable-queue result (also on rejection).
    virtual std::optional<Outbound> dequeue_outbound(std::function<void(bool)> &complete) {
        complete = {};
        return {};
    }
    // :388-393. This overload immediately completes an accepted dequeue. Transport uses the callback
    // overload.
    std::optional<Outbound> dequeue_outbound() {
        std::function<void(bool)> complete;
        auto result = dequeue_outbound(complete);
        if (result && complete)
            complete(true);
        return result;
    }
    bool current_outbound_control(const Outbound &p, const OutboxConnection &trusted) const {
        return current_outbound_control(p, trusted, false);
    }
    // :449-523. Check immediately before enqueue; discard obsolete drafts.
    virtual bool current_outbound_control(const Outbound &, const OutboxConnection &, bool) const {
        return false;
    }
    virtual bool obsolete_outbound_control(const Outbound &) const { return true; }
    virtual void dispose() {} // :664
};

class SourceRetirementCoordinator {
  public:
    using Request = progress_wire::ZoneSourceRetire2Packet;
    using Receipt = progress_wire::ZoneSourceRetireReceipt2Packet;
    using Confirm = progress_wire::ZoneSourceRetireConfirm2Packet;
    using Applied = progress_wire::ZoneNormalRetirementApplied2Packet;
    using AppliedReceipt = progress_wire::ZoneNormalRetirementAppliedReceipt2Packet;
    struct LocalLeave {
        Request request;
        bool requires_local_leave;
    };
    using Claim = std::shared_ptr<const LocalLeave>;
    virtual ~SourceRetirementCoordinator() = default;
    // ZoneSourceRetirementCoordinator.cs:89-141. Receipt may be absent while the worker persists intent.
    virtual bool request(const Request &, const OutboxConnection &, std::optional<Receipt> &receipt,
                         bool &confirmed_replay) {
        receipt.reset();
        confirmed_replay = false;
        return false;
    }
    bool request(const Request &p, const OutboxConnection &trusted, std::optional<Receipt> &receipt) {
        bool ignored = false;
        return request(p, trusted, receipt, ignored);
    }
    // :143-207. Check the exact confirmed receipt before applying normal retirement.
    virtual bool confirm(const Confirm &, const OutboxConnection &) { return false; }
    virtual bool apply_normal_retirement(const Confirm &, const OutboxConnection &,
                                         std::optional<Applied> &applied) {
        applied.reset();
        return false;
    }
    // Poll a previously accepted Confirm2. True suppresses Receipt2 while confirmation is pending.
    virtual bool poll_normal_retirement(const Receipt &, const OutboxConnection &,
                                        std::optional<Applied> &) { return false; }
    // :208-249. Bind a replacement only after the original peer lost ownership.
    virtual bool current_normal_applied_confirm(const Confirm &, const OutboxConnection &) const {
        return false;
    }
    virtual bool authorize_normal_applied(const Applied &, const OutboxConnection &) const { return false; }
    virtual bool rebind_normal_applied(std::string_view, const OutboxConnection &, bool &changed) {
        changed = false;
        return false;
    }
    virtual bool complete_normal_applied_receipt(const AppliedReceipt &, const OutboxConnection &) {
        return false;
    }
    // :251-328. Claim before local leave; complete/abort with that exact object only.
    virtual void drain_main_loop() {}
    virtual Claim claim_local_retirement() { return {}; }
    virtual bool complete_local_retirement(const Claim &, std::optional<Receipt> &r) {
        r.reset();
        return false;
    }
    virtual bool abort_local_retirement(const Claim &) { return false; }
    // ZoneSourceRetirementCoordinator.cs:340-342. Includes retained confirmed receipts and outstanding
    // claims.
    virtual std::size_t obligation_count_for_tests() const { return 0; }
    virtual std::size_t confirmed_count_for_tests() const { return 0; }
    virtual std::size_t pending_local_leave_count_for_tests() const { return 0; }
    // :329-366. Read-only diagnostics and replay checks.
    virtual bool copy_diagnostic_stages(std::span<int>) const { return false; }
    virtual bool confirmed_receipt(const Confirm &) const { return false; }
    virtual bool pending_local_retirement_for_session(std::string_view) const { return false; }
    virtual bool known_exact_request(const Request &) const { return false; }
    virtual void dispose() {} // :567
};

class TransferDrainCoordinator {
  public:
    using Begin = drain_wire::ZoneTransferDrainBegin2Packet;
    using Abort = drain_wire::ZoneTransferDrainAbort2Packet;
    using AbortAck = drain_wire::ZoneTransferDrainAbortAck2Packet;
    using Ready = drain_wire::ZoneTransferDrainReady2Packet;
    using Applied = drain_wire::ZoneTransferRetirementApplied2Packet;
    using AppliedReceipt = drain_wire::ZoneTransferRetirementAppliedReceipt2Packet;
    using Outbound = std::variant<AbortAck, Ready, Applied>;
    virtual ~TransferDrainCoordinator() = default;
    virtual std::size_t count() const { return 0; } // ZoneTransferDrainCoordinator.cs:26
    // ZoneTransferDrainCoordinator.cs:28-66. Payload, handoff and orchestration MACs bind the source.
    virtual bool begin(const Begin &, const OutboxConnection &) { return false; }
    virtual bool abort(const Abort &, const OutboxConnection &, std::optional<AbortAck> &ack) {
        ack.reset();
        return false;
    }
    // :67-139. Drain after worker completions; authorize each outbound on its exact current peer.
    virtual void drain_main_loop() {}
    virtual std::optional<Outbound> dequeue() { return {}; }
    virtual bool authorize_control(const Outbound &, const OutboxConnection &) const { return false; }
    virtual bool complete_abort_ack(const AbortAck &) { return false; }
    // :140-170. Switch retirement must refer to the exact retained Ready; replay until AppliedReceipt.
    virtual bool resolve_switch_retirement(const progress_wire::ZoneSourceRetire2Packet &,
                                           std::string &transfer) const {
        transfer.clear();
        return false;
    }
    bool allows_switch_retirement(const progress_wire::ZoneSourceRetire2Packet &p) const {
        std::string id;
        return resolve_switch_retirement(p, id);
    }
    virtual bool apply_retirement(const progress_wire::ZoneSourceRetireConfirm2Packet &,
                                  const OutboxConnection &, std::optional<Applied> &a) {
        a.reset();
        return false;
    }
    virtual bool rebind_applied(std::string_view, const OutboxConnection &) { return false; }
    virtual bool complete_applied_receipt(const AppliedReceipt &, const OutboxConnection &) { return false; }
    virtual bool complete(std::string_view) { return false; }
    virtual void dispose() {}
};

// ZoneNormalCloseCoordinator.cs:56-136. Existing Gateway base declares begin and dequeue_ready in
// recovery.hpp.
class DurableNormalCloseCoordinator : public NormalCloseCoordinator {
  public:
    bool begin(const progress_wire::ZoneNormalCloseBegin2Packet &, const OutboxConnection &,
               std::optional<Ready> &r) override {
        r.reset();
        return false;
    }
    std::optional<Ready> dequeue_ready() override { return {}; }
    virtual std::size_t count_for_tests() const { return 0; }            // ZoneNormalCloseCoordinator.cs:136
    virtual bool has_placement(std::string_view) const { return false; } // :87
    virtual bool allows_source_retirement(const progress_wire::ZoneSourceRetire2Packet &) const {
        return false;
    } // :93
    virtual bool notify_source_retirement_accepted(const progress_wire::ZoneSourceRetire2Packet &) {
        return false;
    } // :104
    virtual void drain_main_loop() {} // :138. After worker and gather completions.
    virtual void dispose() {}         // :215
};

enum class RecoveryIngress { accepted, duplicate, ignored, invalid };
enum class RecoveryBarrier {
    awaiting_lineage,
    discovering,
    preparing,
    open,
    lineage_unavailable,
    retained,
    unavailable
};
class LifecycleRecoveryTransportCoordinator : public RecoveryCoordinator {
  public:
    using Peer = lnl::NetPeer;
    using ClaimAck = std::variant<progress_wire::ZoneLifecycleRecoveryCreateClaimAck2Packet,
                                  progress_wire::ZoneLifecycleRecoveryTakeoverClaimAck2Packet,
                                  progress_wire::ZoneLifecycleRecoveryCheckpointAck2Packet,
                                  progress_wire::ZoneLifecycleRecoveryLocatedClaimAck2Packet,
                                  progress_wire::ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>;
    using Command = std::variant<progress_wire::ZoneLifecycleRecoveryCloseBegin2Packet,
                                 progress_wire::ZoneLifecycleRecoveryLifecycleResultAck2Packet,
                                 progress_wire::ZoneLifecycleRecoveredGatherResult2Packet>;
    // ZoneLifecycleRecoveryTransportCoordinator.cs:142-174. Ordinary admission may proceed only in Open.
    virtual RecoveryBarrier barrier() const { return RecoveryBarrier::awaiting_lineage; }
    bool ordinary_admission_open() const { return barrier() == RecoveryBarrier::open; }
    virtual std::size_t obligation_count() const { return 0; }
    virtual std::size_t retained_diagnostic_count() const { return 0; }
    virtual std::string retained_diagnostic_summary() const { return {}; }
    virtual std::optional<Peer> current_peer() const { return {}; }
    virtual bool quiescent() const { return true; }
    // ZoneLifecycleRecoveryTransportCoordinator.cs:174. Optional observer on the owner thread.
    std::function<void(std::string_view)> trace_for_tests;
    // :177-232. Update registration before each drain. Bind only an authenticated registered peer.
    void update_registration(const std::string &, const std::string &, std::int64_t) override {}
    void bind(Peer) override {}
    void unbind(Peer) override {}
    std::optional<std::pair<Peer, RecoveryOutbound>> dequeue_outbound() override { return {}; }
    virtual void drain_main_loop() {} // :233
    // :550,694,790,875. Caller authenticates peer; coordinator checks retained request and proof.
    virtual RecoveryIngress
    on_recovered_event_ack(Peer, const progress_wire::ZoneLifecycleRecoveredEventAck2Packet &) {
        return RecoveryIngress::ignored;
    }
    virtual RecoveryIngress on_lifecycle_command(Peer, const Command &) { return RecoveryIngress::ignored; }
    virtual RecoveryIngress
    on_owner_binding_reply(Peer, const progress_wire::ZoneLifecycleRecoveryOwnerBindingReply2Packet &) {
        return RecoveryIngress::ignored;
    }
    virtual RecoveryIngress on_claim_ack(Peer, const ClaimAck &) { return RecoveryIngress::ignored; }
    void receive(Peer p, RecoveryInbound packet) override {
        std::visit(
            [this, p](const auto &v) {
                using T = std::decay_t<decltype(v)>;
                if constexpr (std::is_constructible_v<ClaimAck, T>)
                    on_claim_ack(p, v);
                else if constexpr (std::is_constructible_v<Command, T>)
                    on_lifecycle_command(p, v);
                else if constexpr (std::is_same_v<
                                       T, progress_wire::ZoneLifecycleRecoveryOwnerBindingReply2Packet>)
                    on_owner_binding_reply(p, v);
                else
                    on_recovered_event_ack(p, v);
            },
            packet);
    }
    virtual void dispose() {} // :963
};
} // namespace seamless::zone
