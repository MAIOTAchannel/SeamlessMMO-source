#pragma once
#include "stores.hpp"
#include "recovery.hpp"
namespace seamless::gateway {
class Ports;
struct GatewaySession;
bool is_current_zone_registration(Ports &, const ZoneConnection &);
// GatewayServer.cs:3527-3541,3569-3577,6330. Main-thread replacement state shared
// with recovery. The successor lease's destructor releases its coordinator reservation.
struct PendingNormalReplacement {
    FreshAuthIncoming incoming;
    std::string retirement_id;
    std::shared_ptr<GatewaySession> source, staged;
    bool same_authentication{};
    std::shared_ptr<void> successor;
    bool successor_ready_to_complete{};
    bool admission_started{};
};
std::shared_ptr<PendingNormalReplacement> pending_normal_replacement(Ports &, const std::string &user);
// Main tick. 4787 and 6776 copy references before callbacks can change membership.
std::vector<std::shared_ptr<PendingNormalReplacement>> pending_normal_replacements(Ports &);
// 4819 uses the live Values enumerator; each mutable object is borrowed for this callback.
void for_each_pending_normal_replacement(Ports &, const std::function<void(PendingNormalReplacement &)> &);
void remove_pending_normal_replacement(Ports &, const std::string &user, std::string_view retirement_id);
bool try_start_normal_replacement_admission(Ports &, PendingNormalReplacement &);
bool acquire_session_ownership(Ports &, GatewaySession &);
// Plans the next renewal of a lease of the given length taken or renewed at now.
void schedule_ownership_renewal(GatewaySession &, StoreTime now, StoreDuration lease);
void release_session_ownership(Ports &, GatewaySession &);
void terminate_session(Ports &, std::shared_ptr<GatewaySession>);
bool try_renew_session_ownership(Ports &, std::string_view, std::int64_t, int, StoreTime, SessionOwnership &);
SessionOwnershipLookup lookup_session_ownership_safe(Ports &, std::string_view, StoreTime);
bool try_get_presence_safe(Ports &, std::string_view, StoreTime, PlayerPresence &);
std::vector<PlayerPresence> list_live_presence_safe(Ports &, StoreTime);
bool try_upsert_presence_immediate(Ports &, const PlayerPresence &, StoreTime);
bool try_upsert_presence_immediate(Ports &, const GatewaySession &, StoreTime);
void queue_presence_refresh_after_commit(Ports &, const std::shared_ptr<GatewaySession> &, StoreTime);
bool renew_session_ownership_now(Ports &, const std::shared_ptr<GatewaySession> &);
void register_session(Ports &);
// True once a Redis connection or timeout error has occurred since the sessions began to stop. The rest of the
// stop then makes no further Redis calls, each of which could block for a whole command timeout.
bool redis_lost_during_stop(const Ports &);
} // namespace seamless::gateway

namespace seamless::gateway {
// GatewayServer.cs StopSessionAfterOwnershipLoss calls RemovePeer before disconnecting.
void stop_session_after_ownership_loss(Ports &, const GatewaySession &);
}

namespace seamless::gateway {
// GatewayServer.cs:6285. Revoke routing before physically disconnecting a zone.
void remove_peer(Ports &, PeerKey);
}
