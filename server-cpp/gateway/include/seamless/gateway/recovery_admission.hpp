#pragma once
#include <future>
#include "recovery.hpp"
#include "progress_placement.hpp"
namespace seamless::gateway {
struct InitialAdmission : PendingRemoteZoneAdmission {
    std::shared_ptr<const ZoneConnection> zone;
    RemotePlacementAttempt attempt;
    std::string admission_id;
    std::int64_t generation{}, fence{};
    std::optional<common::AuthTime> ready_deadline;
    std::optional<Endpoint> origin_endpoint;
    common::AuthTime proof_created{}, proof_deadline{common::AuthTime::max()}, next_orphan{minimum_utc};
    std::future<PlacementResponse> orphan;
    enum class Cleanup { proof, retry, closing, receipt, recovery };
    Cleanup phase{Cleanup::proof};
    std::optional<PlacementCleanupProof> proof;
    std::shared_ptr<GatewaySession> staged;
    std::optional<RemotePlacementAttempt> close;
    std::string receipt_id;
    common::AuthTime next{minimum_utc}, last{minimum_utc};
    unsigned retries{};
};
struct CommitObligation {
    ActiveAdmissionSnapshot snapshot;
    bool active{};
    std::chrono::steady_clock::time_point next;
    unsigned retry{};
};
class ActiveAdmissions {
    using Snapshot = std::shared_ptr<const ActiveAdmissionSnapshot>;
    OrderedIndex<std::string, Snapshot> by_placement_;
    std::unordered_multimap<std::string, Snapshot> by_session_;
    std::unordered_multimap<std::string, Snapshot> by_user_;

    void erase_session_row(const Snapshot &);
    void erase_user_row(const Snapshot &);

  public:
    Snapshot get(const std::string &placement) const { return by_placement_.get(placement); }
    void set(const ActiveAdmissionSnapshot &);
    void erase(const std::string &placement);
    bool has_user(std::string_view user) const;
    Snapshot unique_for_user(std::string_view user) const;
    auto begin() const { return by_placement_.begin(); }
    auto end() const { return by_placement_.end(); }
    auto for_session(const std::string &session) const {
        auto [first, last] = by_session_.equal_range(session);
        return std::ranges::subrange(first, last);
    }
};
struct AdmissionLedger {
    std::shared_ptr<class OutboxLeaseClient> outbox_leases;
    std::shared_ptr<struct GatherRecoveryLedger> recovered_gather;
    std::shared_ptr<struct LifecycleLedger> lifecycle;
    std::shared_ptr<struct DisconnectLedger> disconnects;
    std::shared_ptr<struct EventBridge> events;
    common::AuthTime next_lifecycle_connect{minimum_utc};
    std::shared_ptr<struct FreshDrains> fresh;
    OrderedIndex<std::string,std::shared_ptr<InitialAdmission>> pending;
    OrderedIndex<std::string,std::shared_ptr<InitialAdmission>> cleanup;
    OrderedIndex<std::string,std::shared_ptr<CommitObligation>> commits;
    ActiveAdmissions active;
};
AdmissionLedger *admission_ledger(Ports &);
NormalProgressHttp *recovery_progress_http(Ports &);
void register_event_bridge(Ports &);
void register_fresh_drains(Ports &);
void notify_fresh_authority(Ports &,const ZoneConnection &);
bool complete_fresh_auth(Ports &,GatewaySession &);
void register_admissions(Ports &);
void detach_retired_normal_source(Ports &,const std::shared_ptr<GatewaySession> &);
void expire_remote_ready_deadlines(Ports &);
void pump_initial_cleanup(Ports &);
}
namespace seamless::gateway {
// GatewayTransferOrchestrationHostBinding.cs:320,453,521. Main-thread C2 reservations and exact-source retirement.
bool reserve_transfer_destination(Ports &,const ActiveAdmissionSnapshot &,const ZoneConnection &);
bool activate_transfer_destination(Ports &,const ActiveAdmissionSnapshot &,const ZoneConnection &);
bool retire_transfer_source(Ports &,const ActiveAdmissionSnapshot &);
// GatewayTransferOrchestrationHostBinding.cs:149,182. Updates remote session HP as in GatewayServer.cs:8293-8297.
bool resolve_transfer_combat(Ports &,GatewaySession &,int &hp,int &maximum,int &attack,int &defense);
}
namespace seamless::gateway {
ReplacementBeginResult begin_disconnect_retirement(Ports &,const ActiveAdmissionSnapshot &,const ReplacementAuthority &,
    std::shared_ptr<GatewaySession>,std::string &);
// stalled: no progress for disconnect_stall_timeout, but it still accepts late replies. failed: terminal.
enum class DisconnectRetirementStatus { missing, progressing, stalled, failed };
DisconnectRetirementStatus disconnect_retirement_status(Ports &,std::string_view user,std::string_view retirement_id);
// The logout retirement of this exact admission failed terminally before any retire receipt.
bool has_failed_disconnect_retirement(Ports &,const ActiveAdmissionSnapshot &,const GatewaySession &);
// Drops that retirement with its drain lease and placement entry. The caller must hold proof that the placement
// is closed. Returns false while a Close request is still outstanding.
bool discard_failed_disconnect_retirement(Ports &,const ActiveAdmissionSnapshot &,const GatewaySession &);
inline constexpr auto disconnect_stall_timeout = std::chrono::seconds(30);
void pump_normal_disconnects(Ports &);
// Normal (non-recovery) logouts whose placement retirement has not finished yet.
std::size_t normal_disconnects_in_progress(Ports &);
void pump_replacement_successors(Ports &);
void pump_replacement_diagnostics(Ports &);
bool complete_staged_replacement(Ports &,const std::shared_ptr<GatewaySession> &);
void pump_normal_replacements(Ports &);
bool handle_normal_close_ready(Ports &,PeerKey,const netpacket::packets::ZoneNormalCloseReady2Packet &);
bool handle_normal_retire_receipt(Ports &,PeerKey,const netpacket::packets::ZoneSourceRetireReceipt2Packet &);
bool handle_normal_retire_applied(Ports &,PeerKey,const netpacket::packets::ZoneNormalRetirementApplied2Packet &);
}
namespace seamless::gateway {
bool register_recovery_target(Ports &,const std::shared_ptr<GatewaySession> &);
void register_recovered_gather(Ports &);
void notify_recovered_gather(Ports &,const ZoneConnection &);
bool accept_recovered_gather_receipt(Ports &,PeerKey,const netpacket::packets::ZoneGatherPermitReleaseReceipt2Packet &);
}
