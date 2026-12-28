#pragma once
#include <packets.hpp>
#include <seamless/zone/outbox_lifecycle_registry.hpp>
#include <seamless/gameshared/zone_transfer.hpp>
namespace seamless::zone {
class AdmissionCoordinator {
public:
    virtual ~AdmissionCoordinator() = default;
    // Progress/ZoneOutboxAdmissionCoordinator.cs:90. Owns durable reservations.
    virtual bool try_begin(const netpacket::packets::ClientJoin2Packet&) = 0;
    // ZoneOutboxAdmissionCoordinator.cs:102. The adapter supplies the capability created at authentication
    // for this connection incarnation. Its predicate must become false at disconnect, including peer ID reuse.
    virtual bool authorize(const gameshared::ZoneTransferAdmissionTuple&,
                           const netpacket::packets::ZoneTransferSkillHandoff2Packet&, const OutboxConnection&) = 0;
    // Progress/ZoneOutboxAdmissionCoordinator.cs:303. Cancel the exact reservation.
    virtual void cancel(const netpacket::packets::ClientJoin2Packet&, std::string_view reason) = 0;
    // Progress/ZoneOutboxAdmissionCoordinator.cs:148,168. The durable owner supplies and acknowledges proofs.
    virtual std::optional<netpacket::packets::ZoneInitialAdmissionCleanupProof2Packet> cleanup_proof() = 0;
    virtual std::optional<netpacket::packets::ZoneInitialAdmissionCleanupAckReceipt2Packet> acknowledge(
        const netpacket::packets::ZoneInitialAdmissionCleanupAck2Packet&) = 0;
    // Progress/ZoneOutboxAdmissionCoordinator.cs:130-139,224. Durable results and owner completion.
    using Result = netpacket::packets::ZoneInitialAdmissionResult2Packet;
    using Committed = netpacket::packets::ZoneAdmissionCommitted2Packet;
    using Receipt = netpacket::packets::ZoneAdmissionCommittedReceipt2Packet;
    using Join = netpacket::packets::ClientJoin2Packet;
    struct Activation { Join join; Receipt receipt; };
    virtual std::optional<Result> dequeue_result() = 0;
    virtual bool can_publish(const Result&) = 0;
    virtual bool mark_ready(const Result&) = 0;
    virtual bool retain_prepared_ready(const Result&) = 0;
    // ZoneOutboxAdmissionCoordinator.cs:224. Retain the exact receiving capability through durable completion.
    virtual bool commit(const Committed&, const OutboxConnection&, std::optional<Receipt>& replay) = 0;
    virtual std::optional<Activation> dequeue_activation() = 0;
    virtual void abandon(const Join&) = 0;
    virtual bool complete(const Join&, Receipt&) = 0;
    // ZoneOutboxAdmissionCoordinator.cs:246-255. Pass the capability of the disconnected incarnation.
    // Only its exact object can detach the pending commit, even after authentication is revoked.
    virtual bool detach_committed(const Join&, const OutboxConnection& disconnected) = 0;
    // ZoneOutboxAdmissionCoordinator.cs:262. The old incarnation must have been invalidated before rebind.
    virtual bool rebind_committed(const Committed&, const OutboxConnection&) = 0;
    // Progress/ZoneTransferSkillHandoffImportCoordinator.cs:22. Verifies the durable prepared snapshot.
    virtual bool current_prepared(const gameshared::ZoneTransferAdmissionTuple&) = 0;
    virtual std::size_t reserved_count() const = 0;
    // GatewayConnector.cs:1490-1506. Validate prepared snapshot and recover imported cooldowns.
    // ZoneOutboxAdmissionCoordinator.cs:276. Only the current authenticated receiving incarnation can commit.
    virtual bool commit_prepared(const gameshared::OrchestrationRequest&, const OutboxConnection&) = 0;
    // GatewayConnector.cs:2740. Durable zone-visited event before completing activation.
    virtual bool submit_visit(const Join&) { return false; }
    virtual bool ordinary_admission_open() const = 0;
    // GatewayConnector.cs:545-554 / ZoneOutboxAdmissionCoordinator.cs:483. Owner thread, before host shutdown.
    // Stateful implementations invalidate callbacks and clear pending results before detaching from their host.
    virtual void dispose() {}
};
}
