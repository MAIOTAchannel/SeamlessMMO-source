#pragma once
#include "state.hpp"
#include <seamless/common/log.hpp>
namespace seamless::gateway {
class Ports;
void register_progress(Ports &);
// serverId of game logs. The Pod name stays readable where GATEWAY_ID is a Pod UID.
std::string game_log_server_id();
// RemotePlayerIntentGate.cs:16-52. GatewayServer.cs:5610 calls this after zone Ready.
void record_zone_join_event(Ports &, const GatewaySession &, const ZoneConnection &, const common::LogSink & = {}) noexcept;
struct RemoteProgressAuthMetadata {
    std::string user_id, auth_session_id, display_name;
};
// GatewayServer.cs:3637,3647. Main tick only. shared_ptr preserves C# reference identity.
// Keep the staged object until admission completes or is cancelled. Apply completion only
// to the same pending admission in the same host generation. Workers receive value snapshots.
bool try_begin_hello(Ports &, std::shared_ptr<GatewaySession> session, RemoteProgressAuthMetadata auth,
                     std::int32_t catalog_version, std::string catalog_fingerprint);
// GatewayServer.cs:3615. Main tick only. Cancel the exact peer incarnation.
void cancel_peer(Ports &, PeerKey);
// GatewayServer.cs:3624. Main tick only. Invalidate current pending objects before replacement.
void cancel_auth_session(Ports &, std::string_view auth_session_id);
// GatewayServer.cs:3533,6332,6383. Main tick only. Compare admission/session object
// identity before cancellation. Disconnect retires the known consumer after local cleanup.
// GatewayServer.cs:5863,6332,6441. RemoteProgressCommandBridge.Cancel retains the command through completion disposal.
void cancel_progress_commands(Ports &, const GatewaySession &) noexcept;
void cancel_session(Ports &, const GatewaySession &);
bool try_retire_recovered_progress(Ports &, const GatewaySession &);
void disconnect_session(Ports &, const std::shared_ptr<GatewaySession> &);
} // namespace seamless::gateway
namespace seamless::gateway {
class NormalPlacementTransport;
// RemoteGatewayAdmissionBridge.cs:1392,1399. Progress owns RemoteZonePlacementAdmissionBridge
// and its entries, operations, completion permits, proof leases, and disposal.
void open_progress_placement_bridge(Ports &, const std::shared_ptr<NormalPlacementTransport> &);
void close_progress_placement_bridge(Ports &) noexcept;
}
namespace seamless::gateway {
class ProgressRuntime;
struct RemoteProgressConsumer;
// RemoteProgressCoordinator.cs:840-862. The gather coordinator holds this lease through replacement.
std::shared_ptr<void> acquire_progress_replacement_drain(ProgressRuntime &, const RemoteProgressConsumer &);
bool has_progress_replacement_drain(const ProgressRuntime &, std::string_view user, const std::shared_ptr<void> &);
// RemoteProgressCoordinator.cs:699-715. Retire only the exact unfenced consumer.
bool retire_progress_consumer(ProgressRuntime &, const RemoteProgressConsumer &);
// RemoteProgressCoordinator.cs:825-829. Match the live token and the currently installed consumer.
bool has_progress_gather_fence(const ProgressRuntime &, const RemoteProgressConsumer &, const std::shared_ptr<void> &);
// RemoteProgressCoordinator.TryAcquireGatherFence. Main tick. The returned lease releases
// the exact consumer/epoch/sequence/hash fence when its last owner releases it.
std::shared_ptr<void> acquire_progress_gather_fence(ProgressRuntime &, const RemoteProgressConsumer &,
    std::int64_t epoch, std::int64_t sequence, std::string_view command_hash, bool &refresh_busy);
void set_progress_max_tracked_users_for_test(Ports &, std::size_t);
}
