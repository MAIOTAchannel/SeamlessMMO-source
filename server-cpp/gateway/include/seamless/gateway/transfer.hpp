#pragma once
#include <memory>
#include <string>
namespace seamless::gateway {
class Ports;
void register_transfer(Ports &);
class NormalPlacementTransport;
// RemoteGatewayAdmissionBridge.cs:1392. Sixth factory, borrows placement transport and Ports configuration.
void create_progress_transfer_placements(Ports &, const std::shared_ptr<NormalPlacementTransport> &);
// RemoteGatewayAdmissionBridge.cs:1389-1392. Key decoded before placement transport construction.
void create_progress_transfer_placements(Ports &, const std::shared_ptr<NormalPlacementTransport> &, std::string key);
void dispose_progress_transfer_placements(Ports &) noexcept; // RemoteGatewayAdmissionBridge.cs:1400
} // namespace seamless::gateway
#include "state.hpp"
namespace seamless::netpacket::packets { struct ZoneTransferRequestPacket; }
namespace seamless::gateway {
// GatewayServer.cs:7354,8037. Main tick only; the transfer coordinator owns intent and activation.
bool try_begin_remote_transfer(Ports &, GatewaySession &, const PendingJoin &, const ZoneConnection &);
bool try_defer_remote_transfer(Ports &, GatewaySession &, PeerKey, const netpacket::packets::ZoneTransferRequestPacket &);
// GatewayServer.cs:9544,9652. Main tick before peer cleanup and before clearing pending transfer.
void on_remote_transfer_peer_lost(Ports &, PeerKey);
bool has_dedicated_remote_transfer_obligation(Ports &, const GatewaySession &);
void disconnect_remote_transfer_client(Ports &, const GatewaySession &);
}


namespace seamless::gateway {
struct ZoneConnection;
// GatewayServer.cs:7243: NotifyRemoteTransferAuthority
void notify_remote_transfer_authority(Ports &, const ZoneConnection &);
}

namespace seamless::netpacket::packets {
struct ZoneInitialAdmissionResult2Packet;
struct ZoneSourceRetireReceipt2Packet;
}
namespace seamless::gateway {
// GatewayServer.cs:5533, GatewayTransferOrchestrationHostBinding.cs:339.
// True consumes the result (including stale results for a pending transfer). False continues initial admission.
bool try_handle_transfer_ready(Ports &, PeerKey, const netpacket::packets::ZoneInitialAdmissionResult2Packet &);
// GatewayServer.cs:5823, GatewayTransferOrchestrationHostBinding.cs:506.
// True consumes a transfer retirement receipt. False continues replacement/fresh-auth receipt processing.
bool try_handle_transfer_source_retire_receipt(Ports &, PeerKey, const netpacket::packets::ZoneSourceRetireReceipt2Packet &);
}

namespace seamless::gateway {
class ValidatedEventCompletion;
// GatewayServer.cs:6141-6144; GatewayTransferOrchestrationHostBinding.cs:483-493.
// True accepts a durable visit and permits its ACK. False leaves the visit unacknowledged.
bool try_accept_transfer_visit_durable(Ports &, const ValidatedEventCompletion &);
}

namespace seamless::gateway {
enum class DisconnectTransferDisposition { absent, pending, recovery_required };
// GatewayServer.cs:6547-6553. Absent continues ordinary retirement. Pending clears the deferred
// intent and delays retirement this tick. RecoveryRequired also hands the disconnect to recovery.
DisconnectTransferDisposition consume_transfer_obligation_for_disconnect(Ports &, const GatewaySession &);
}

namespace seamless::gateway {
// GatewayServer.cs:329-331 and GatewayTransferOrchestrationHostBinding.cs:585-587.
// Read-only after the caller checks IsNormalDisconnectPending. Preserves DeferredNextIntent and phase.
bool has_lost_transfer_session_owner(Ports &,const GatewaySession &);
}
