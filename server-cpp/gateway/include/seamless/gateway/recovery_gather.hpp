#pragma once
#include "recovery.hpp"
#include <seamless/gameshared/canonical.hpp>
#include <packets.hpp>

namespace seamless::gateway {
using GatherFenceFactory = std::function<std::shared_ptr<void>(const RemoteProgressConsumer &, std::int64_t,
                                                               std::int64_t, std::string_view, bool &)>;
using GatherFenceVerifier = std::function<bool(const RemoteProgressConsumer &, const std::shared_ptr<void> &)>;
void create_gather_permits(Ports &, NormalProgressHttp &, GatherFenceFactory,
                           GatherFenceVerifier = [](const auto &,const auto &lease){return static_cast<bool>(lease);});
void start_retired_gather_projection(Ports &, GatewaySession &);
void drain_gather_projection_candidates(Ports &);
// GatewayGatherPermitRecoveryCoordinator.TryAcceptOffer, main thread.
bool accept_gather_recovery_offer(Ports &, PeerKey, const netpacket::packets::ZoneGatherPermitRecoveryOffer2 &);
void drain_gather_permit_recovery_projections(Ports &);
bool matches_gather_zone(const ZoneConnection &, std::string_view id, std::string_view name, std::int64_t generation);
netpacket::packets::ProgressTerminalPacket gather_refresh_busy_hint(const gameshared::NormalProgressCommand &);
bool send_gather_control(Ports &, const ActiveAdmissionSnapshot &, const netpacket::packets::ZoneGatherPermitRequest2Packet &);
bool send_gather_control(Ports &, const ActiveAdmissionSnapshot &, const netpacket::packets::ZoneGatherPermitRelease2Packet &);
}

namespace seamless::gateway {
// GatewayGatherPermitCoordinator.cs:39; GatewayServer.cs:4262. Called after the current
// zone admission and frozen command have been validated on the main thread.
enum class GatherPermitBeginResult { started, coalesced, rejected, refresh_busy };
GatherPermitBeginResult begin_gather_permit(Ports &, const ActiveAdmissionSnapshot &,
                                           const gameshared::NormalProgressCommand &, std::int32_t transfer_sequence);
}
