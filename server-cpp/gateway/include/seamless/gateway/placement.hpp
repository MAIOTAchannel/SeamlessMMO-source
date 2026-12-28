#pragma once
#include <memory>
#include <functional>
#include <stop_token>
namespace seamless::gateway {
class Ports;
void register_placement(Ports &);
class NormalProgressHttp;
class NormalPlacementTransport;
// RemoteGatewayAdmissionBridge.cs:1391-1392. Second factory, borrowing the Normal client.
std::shared_ptr<NormalPlacementTransport> create_progress_placement_transport(Ports &, NormalProgressHttp &);
// Fifth factory. The owner's runtime retains the transport through Stop::progress.
void create_progress_placements(Ports &, const std::shared_ptr<NormalPlacementTransport> &);
void dispose_progress_placements(Ports &) noexcept; // RemoteGatewayAdmissionBridge.cs:1399
} // namespace seamless::gateway
namespace seamless::gateway {
struct GatewaySession;
// GatewayServer.cs:4711-4783. Passed the exact staged object after its progress consumer is installed.
void start_remote_initial_zone_join(Ports &, std::shared_ptr<GatewaySession>);
struct ZoneConnection;
// GatewayServer.cs:4778-4781. Start once remote lifecycle has published this session.
void query_initial_zone(Ports &, GatewaySession &);
void register_player_zone_queries(Ports &);
void complete_waiting_zone_joins(Ports &, const ZoneConnection &);
}
#include "state.hpp"
namespace seamless::gateway {
// Capture on the main thread before dispatching ZoneManager work, including topology refresh.
std::stop_source placement_cancellation(Ports &);
void track_outbound_zone(Ports &, PeerKey);
void zone_registration_published(Ports &, PeerKey);
// GatewayServer.cs:9646,9654,9689. Main tick after zone removal; the failed registration
// is borrowed for this call. A missing registration is a valid recovery input.
void begin_recovery(Ports &, GatewaySession &, const ZoneConnection *failed_zone);
void schedule_recovery_retry(Ports &, GatewaySession &, std::string_view failed_manager);
void clear_pending_transfer(GatewaySession &); // GatewayServer.cs:8920,9659; after clearing buffered payloads.
}
namespace seamless::gateway {
void query_recovery_zone(Ports &, GatewaySession &);
void register_recovery_sweeps(Ports &);
}

namespace seamless::gateway {
bool has_pending_zone_connection_work(Ports &, PeerKey);
}

namespace seamless::gateway {
// Submit on the main loop after Start::zone_manager and before shutdown. The callable runs
// off-thread and receives this Gateway generation's stop token (cancelled at Stop::zone_manager).
// For discovery, include placement_rpc.hpp and call placement_get_topology(address, remaining,
// token) in the callable. Pass the manager origin and remaining RPC deadline in milliseconds.
// The result is the protobuf RuntimeZoneTopologyReply by value; a failed RPC throws. Publish
// a generation-tagged reply/error through topology's CompletionQueue, then apply on the main
// thread. For each selected row, recovery_connections.hpp exposes ensure_recovery_connection
// (ports, manager ID, logical name, endpoint); it also runs only on the main thread.
void submit_zone_query(Ports &, std::function<void(std::stop_token)>);
std::size_t process_completed_zone_queries(Ports &);
}

namespace seamless::gateway {
using ZoneRegistrationAuthority = bool (*)(Ports &, std::int32_t, std::string_view, std::string_view, std::int64_t);
// The executable always uses topology's verifier. A test can supply a fixed authority for a real UDP peer.
void register_placement(Ports &, ZoneRegistrationAuthority);
}

namespace seamless::gateway {
// GatewayServer.cs:4908-4936, GatewayAdmin.cs:334. Main thread, with session_reference,
// session key, session_generation and owner_fencing_token captured from the exact session.
// True means the join is queued on a reused or new outbound peer; resolution waits for registration.
// The caller checks authoritative registered destinations before choosing this topology fallback.
bool ensure_zone_connection(Ports &, const Endpoint &, const PendingJoin &);
// GatewayServer.cs:8031-8044, GatewayAdmin.cs:197. Main thread, for an already resolved destination.
// Admin passes the non-initial PendingJoin and same target session it fenced, after setting transfer pending.
void complete_handoff(Ports &, const PendingJoin &, GatewaySession &, const ZoneConnection &);
}

namespace seamless::netpacket::packets { struct ZoneTransferRequestPacket; }
namespace seamless::gateway {
// GatewayTransferOrchestrationHostBinding.cs:280-288 calls OnZoneTransferRequest directly after
// checking the deferred intent and active admission. No datagram is received on replay. Use the
// normal control channel (1, ReliableOrdered) and perform every GatewayServer.cs:7305 handler check.
void dispatch_deferred_transfer_request(Ports &, PeerKey, const netpacket::packets::ZoneTransferRequestPacket &);
}
