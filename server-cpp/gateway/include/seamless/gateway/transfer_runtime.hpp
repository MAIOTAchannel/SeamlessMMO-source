#pragma once
#include "ports.hpp"
#include "transfer_placement.hpp"
#include "transfer_skill.hpp"
#include "transfer_stall.hpp"
#include <list>
#include <variant>
namespace seamless::gateway {
using namespace netpacket::packets;
using namespace netpacket::packets::Seamless::ZoneTransfer;
enum class HostTransferPhase {
    PrepareInFlight,
    PrepareRetry,
    CancelInFlight,
    CancelRetry,
    PreparedCancelPending,
    Prepared,
    HandoffSent,
    DrainBegun,
    SwitchInFlight,
    SwitchRetry,
    CommitSent,
    Activated,
    RetireSent,
    ConfirmingRetirement,
    RecoveryRequired
};
using TransferControl =
    std::variant<std::monostate, ZoneTransferSkillHandoff2Packet, ZoneTransferDrainBegin2Packet,
                 ZoneTransferCommit2Packet, ZoneSourceRetire2Packet, ZoneSourceRetireConfirm2Packet,
                 ZoneInitialAdmissionCancel2Packet>;
struct RemoteTransfer {
    TransferPlacementEntry placement;
    std::shared_ptr<GatewaySession> session;
    std::shared_ptr<const ZoneConnection> source, destination;
    ClientJoin2Packet join;
    HostTransferPhase phase{HostTransferPhase::PrepareInFlight};
    bool join_queued{}, ready_received{}, abort_requested{}, activated{}, retired{}, cancel_queued{};
    std::string retirement, recovery_reason;
    std::optional<ZoneTransferRequestPacket> deferred;
    std::optional<ZoneTransferSkillHandoff2Packet> handoff;
    std::optional<ZoneTransferDrainReady2Packet> motion;
    std::chrono::steady_clock::time_point motion_time{};
    TransferControl retry;
    common::AuthTime next{minimum_utc};
    unsigned exponent{};
    int entity{-1};
    std::uint64_t operation_generation{};
    TransferStallDiagnostic diagnostic;
    std::optional<std::chrono::steady_clock::time_point> disconnected_at;
    std::chrono::steady_clock::time_point next_disconnect_warning{};
};
struct TransferCompletion {
    std::weak_ptr<RemoteTransfer> entry;
    PlacementOperation operation;
    std::uint64_t operation_generation{};
    PlacementResponse response;
};
class TransferRuntime {
  public:
    using Submit =
        std::function<void(const PlacementRequest &, std::stop_token, std::chrono::steady_clock::time_point,
                           std::function<void(PlacementResponse)>)>;
    Submit submit;
    std::shared_ptr<CompletionQueue<TransferCompletion>> completions =
        std::make_shared<CompletionQueue<TransferCompletion>>();
    std::stop_source cancellation;
    std::unique_ptr<TransferSkillCoordinator> skills;
    std::string key;
    OrderedIndex<std::string, std::shared_ptr<RemoteTransfer>> ids, sessions, retirements;
    std::list<std::shared_ptr<RemoteTransfer>> retries;
};
bool transfer_zone_current(Ports &, const ZoneConnection &);
bool require_transfer_owner(Ports &, const std::shared_ptr<RemoteTransfer> &);
void transfer_recovery(RemoteTransfer &, std::string_view reason, bool mark_placement = false);
void submit_transfer_placement(Ports &, const std::shared_ptr<RemoteTransfer> &, PlacementOperation);
void abort_transfer(Ports &, const std::shared_ptr<RemoteTransfer> &);
void remove_transfer(Ports &, const std::shared_ptr<RemoteTransfer> &);
void pump_transfers(Ports &);
void register_transfer_receivers(Ports &);
ActiveAdmissionSnapshot transfer_snapshot(const gameshared::ZoneTransferAdmissionTuple &, PeerKey);
bool transfer_reserve(Ports &, const RemoteTransfer &);
bool transfer_activate(Ports &, const RemoteTransfer &);
bool transfer_retire(Ports &, const RemoteTransfer &);
bool transfer_combat(Ports &, GatewaySession &, ClientJoin2Packet &);
void transfer_adopt(Ports &, const std::shared_ptr<RemoteTransfer> &);
void transfer_replay(Ports &, const RemoteTransfer &);
template <class Packet> bool send_transfer(Ports &p, const ZoneConnection &zone, const Packet &packet) {
    if (!transfer_zone_current(p, zone) || !p.reliable_queue)
        return false;
    std::optional<std::size_t> count;
    try {
        count = p.reliable_queue(zone.peer, 1, true);
    } catch (...) {
        return false;
    }
    return count && *count < 64 && p.send_control(zone.peer, packet);
}
inline void set_transfer_retry(RemoteTransfer &t, TransferControl packet) {
    t.retry = std::move(packet);
    t.next = minimum_utc;
    t.exponent = 0;
}
} // namespace seamless::gateway
