#pragma once
#include <memory>
#include "state.hpp"
namespace seamless::gateway {
class Ports;
void register_recovery(Ports &);
class NormalProgressHttp;
class ProgressRuntime;
// RemoteGatewayAdmissionBridge.cs:1385-1388. First optional factory, borrows client, coordinator and host sink.
void create_progress_gather_permits(Ports &, NormalProgressHttp &, ProgressRuntime &);
void dispose_progress_gather_permits(Ports &) noexcept; // RemoteGatewayAdmissionBridge.cs:1398
// Main tick only. Each query borrows its arguments for this call.
bool is_deferred_remote_exhausted_disconnect(Ports &, PeerKey); // GatewayServer.cs:3509
bool is_normal_disconnect_user_pending(Ports &, std::string_view user); // GatewayServer.cs:3520
bool is_normal_disconnect_ownership_lost(Ports &, const GatewaySession &); // GatewayServer.cs:6692
bool is_normal_disconnect_handed_to_recovery(Ports &, std::string_view user); // GatewayServer.cs:3520
bool has_active_replacement(Ports &, std::string_view user); // GatewayServer.cs:3547
bool try_retire_recovered_initial_disconnect(Ports &, std::string_view user, std::string_view incoming_auth);
bool has_local_gather_permit(Ports &, std::string_view user);
bool has_active_admission_by_user(Ports &, std::string_view user); // GatewayServer.cs:3606
struct FreshAuthIncoming {
    std::string user_id, auth_session_id, display_name;
    std::int32_t initial_zone_id;
    std::string initial_zone_name;
    PeerKey peer;
};
struct ActiveAdmissionSnapshot {
    std::string session_id, user_id, auth_session_id;
    std::int64_t session_epoch{}, consumer_epoch{};
    std::string consumer_claim_id, gateway_instance_id;
    std::int64_t routing_owner_fencing_token{};
    std::string placement_id, zone_id, zone_name;
    std::int64_t zone_generation{};
    std::string admission_attempt_id, admission_purpose, transfer_id;
    PeerKey zone_peer;
};
// GatewayServer.cs:3524,3551. Main tick only. Copy immutable incoming values if retained.
bool try_reauthenticate(Ports &, const FreshAuthIncoming &);
bool has_active(Ports &, std::string_view user);
// GatewayServer.cs:3558. Main tick only. Return a value snapshot from the recovery ledger.
bool try_get_unique_active_admission_by_user(Ports &, std::string_view user, ActiveAdmissionSnapshot &);
// GatewayServer.cs:9643. Main tick after a lost zone's session routing reference is cleared.
bool try_get_frozen_active_admission(Ports &, const GatewaySession &, ActiveAdmissionSnapshot &);
// GatewayServer.cs:3561,3585. Main tick only. Return the exact live or retained reference
// matched against this placement's identity and fencing data.
std::shared_ptr<GatewaySession> try_resolve_normal_replacement_source_session(Ports &, const ActiveAdmissionSnapshot &);
struct ReplacementAuthority {
    std::string zone_manager_id, zone_name;
    std::int64_t zone_generation;
    PeerKey peer;
};
struct ReplacementIncoming {
    std::string session_id, user_id, auth_session_id, desired_zone_name;
    PeerKey peer;
};
enum class ReplacementBeginResult { started, coalesced, rejected };
// GatewayServer.cs:3569,3589. Main tick after registration verification and peer cancellation.
// Copy frozen authority values; the source stays alive until the retirement receipt.
ReplacementBeginResult try_begin(Ports &, const ActiveAdmissionSnapshot &, const ReplacementAuthority &,
    const ReplacementIncoming &, std::shared_ptr<GatewaySession>, std::string &retirement_id);
bool try_begin(Ports &, const ActiveAdmissionSnapshot &, const ReplacementAuthority &, const FreshAuthIncoming &);
// GatewayServer.cs:3528,3539,3577. Main tick. Scope each change to the current retirement id.
bool try_reauthenticate_incoming(Ports &, std::string_view user, std::string_view auth_session,
    std::string_view desired_zone, PeerKey, std::string &retirement_id);
bool needs_successor_register(Ports &, std::string_view user, std::string_view retirement_id);
void fail_replacement(Ports &, std::string_view user, std::string_view retirement_id);
} // namespace seamless::gateway
namespace seamless::gateway {
// GatewayServer.cs:323-325; check retained object identity and pending replacement state.
bool is_normal_disconnect_pending(Ports &, const GatewaySession &);
// GatewayServer.cs:5078: pending commits + pending remote admissions + initial cleanup tombstones.
std::size_t remote_initial_cleanup_slots_used(Ports &);
// GatewayServer.cs:5086. Main-thread entry to the recovery-owned admission ledger.
// At Ready2 (5619-5621), set initial zone ready, then initial full sync sent, then call send_binding.
// The matching acknowledgement triggers Ports::binding_permit (9134-9139).
void dispatch_remote_initial_placement(Ports &, GatewaySession &, const ZoneConnection &);
}

namespace seamless::gateway {
// GatewayServer.cs:4716,4720-4758,4767-4777. Recovery owns its staged leases and cleanup ledger.
// Return true if recovery completed or rejected this step and ordinary admission must stop.
void release_fresh_auth_drain_session(Ports &, GatewaySession &);
bool handle_initial_join_recovery(Ports &, const std::shared_ptr<GatewaySession> &);
bool stage_initial_cleanup_if_needed(Ports &, const std::shared_ptr<GatewaySession> &);
// GatewayServer.cs:6690-6809. Main tick snapshots in C# collection enumeration order.
// Keep exact staged references until this sweep's deferred losses have been processed.
struct PendingRemoteZoneAdmission {
    std::shared_ptr<GatewaySession> session;
};
std::vector<std::shared_ptr<GatewaySession>> retained_normal_replacement_sources(Ports &);
std::vector<std::shared_ptr<PendingRemoteZoneAdmission>> pending_remote_zone_admissions(Ports &);
std::shared_ptr<PendingRemoteZoneAdmission> pending_remote_zone_admission(Ports &, std::string_view id);
std::vector<std::shared_ptr<GatewaySession>> gather_recovery_target_sessions(Ports &);
void remove_gather_recovery_target(Ports &, const GatewaySession &);
void fail_remote_zone_admission(Ports &, const std::shared_ptr<PendingRemoteZoneAdmission> &, std::string_view reason);
// GatewayServer.cs:6743-6755. Return true when the disconnect intent retains the lost source.
bool record_normal_disconnect_ownership_loss(Ports &, const GatewaySession &);
void remove_retained_normal_replacement_source(Ports &, const GatewaySession &);
bool try_retain_normal_replacement_source(Ports &, const std::shared_ptr<GatewaySession> &,
                                          bool client_disconnected = false); // 6324
}
namespace seamless::gateway {
// GatewayServer.cs:5669. Main thread only. Return the exact retained successor object, or null.
std::shared_ptr<GatewaySession> retain_normal_replacement_successor(Ports &, const GatewaySession &);
}

namespace seamless::gateway {
struct ZoneConnection;
// GatewayServer.cs:7238: RequestRemoteInitialCleanupAckRetryForZone
void request_initial_cleanup_ack_retry_for_zone(Ports &, const ZoneConnection &);
// GatewayServer.cs:7239: NotifyCurrentRegistration
void notify_zone_event_registration(Ports &, const ZoneConnection &);
// GatewayServer.cs:7240-7242: recover frozen sources, notify normal replacements then fresh auth drains
void notify_recovery_registration(Ports &, const ZoneConnection &);
// GatewayServer.cs:7244-7245: NotifyAuthority, then PumpRemoteInitialCleanupTombstones
void notify_gather_recovery_and_pump_cleanup(Ports &, const ZoneConnection &);
}

namespace seamless::gateway {
// GatewayServer.cs:4981-4982. PendingGatherRecoveryControlZones.ContainsKey(peer).
bool has_pending_gather_recovery_zone(Ports &, PeerKey);
}

namespace seamless::gateway {
// GatewayServer.cs:7224, clear the pending gather control connection on registration.
void remove_pending_gather_recovery_zone(Ports &, PeerKey);
}
