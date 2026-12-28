#pragma once
#include <packets.hpp>
#include <seamless/lnl/net_manager.hpp>
#include <seamless/zone/outbox_lifecycle_registry.hpp>
#include <variant>
namespace seamless::zone {
namespace recovery_packets = netpacket::packets;
class NormalCloseCoordinator {
public:
    using Ready = recovery_packets::ZoneNormalCloseReady2Packet;
    virtual ~NormalCloseCoordinator() = default;
    // GatewayConnector.cs:1715-1723. Duplicate Begin can return an already durable Ready.
    virtual bool begin(const recovery_packets::ZoneNormalCloseBegin2Packet&, const OutboxConnection&,
                       std::optional<Ready>& ready) = 0;
    // GatewayConnector.cs:2253-2254. Results are drained after durable completions.
    virtual std::optional<Ready> dequeue_ready() = 0;
};
using RecoveryInbound = std::variant<
    recovery_packets::ZoneLifecycleRecoveryOwnerBindingReply2Packet,
    recovery_packets::ZoneLifecycleRecoveryCreateClaimAck2Packet,
    recovery_packets::ZoneLifecycleRecoveryTakeoverClaimAck2Packet,
    recovery_packets::ZoneLifecycleRecoveryCheckpointAck2Packet,
    recovery_packets::ZoneLifecycleRecoveryLocatedClaimAck2Packet,
    recovery_packets::ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet,
    recovery_packets::ZoneLifecycleRecoveryCloseBegin2Packet,
    recovery_packets::ZoneLifecycleRecoveryLifecycleResultAck2Packet,
    recovery_packets::ZoneLifecycleRecoveredGatherResult2Packet,
    recovery_packets::ZoneLifecycleRecoveredEventAck2Packet>;
using RecoveryOutbound = std::variant<
    recovery_packets::ZoneLifecycleRecoveryBootstrapHello2Packet,
    recovery_packets::ZoneLifecycleRecoveryOffer2Packet,
    recovery_packets::ZoneLifecycleClaimRecoveryOffer2Packet,
    recovery_packets::ZoneLifecycleRecoveryCheckpointRequest2Packet,
    recovery_packets::ZoneLifecycleRecoveredEventOffer2Packet>;
class RecoveryCoordinator {
public:
    virtual ~RecoveryCoordinator() = default;
    // GatewayConnector.cs:5582-5586, before draining recovery completions.
    virtual void update_registration(const std::string& zone_id, const std::string& zone_name,
                                     std::int64_t generation) = 0;
    // Progress/ZoneLifecycleRecoveryTransportCoordinator.cs:197-215.
    virtual void bind(lnl::NetPeer) = 0;
    virtual void unbind(lnl::NetPeer) = 0;
    // GatewayConnector.cs:5599-5617. Coordinator chooses the exact peer and retains durable obligations.
    virtual std::optional<std::pair<lnl::NetPeer, RecoveryOutbound>> dequeue_outbound() = 0;
    // GatewayConnector.cs:5621-5636. The coordinator authenticates the peer capability and request digest.
    virtual void receive(lnl::NetPeer, RecoveryInbound) = 0;
};
}
