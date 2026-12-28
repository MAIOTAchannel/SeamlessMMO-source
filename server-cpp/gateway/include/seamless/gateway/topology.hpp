#pragma once
#include "stores_topology.hpp"

namespace seamless::gateway {
class Ports;
void register_topology(Ports &);
bool verify_zone_registration(Ports &, std::int32_t id, std::string_view manager, std::string_view name,
                              std::int64_t generation);
void remove_zone(Ports &, std::int32_t zone_id);
// GatewayGhostTopologyCoordinator.cs:125-126.
std::size_t pending_ghost_updates(const Ports &);
std::uint64_t dropped_ghost_updates(const Ports &);
// ZoneAdjacency.cs:33-54. Configure on the main loop after transient state startup.
void register_zone_pair(Ports &, std::string_view source, std::string_view target);
void register_isolated_zone(Ports &, std::string_view zone);
bool named_starter_town_transfer_allowed(Ports &, std::string_view source, std::string_view target);
// GatewayGhostTopologyCoordinator.cs:292-321. Return owned snapshots to main-loop callers.
std::vector<GhostRuntimeZoneTopologyEntry> snapshot_global(const Ports &, common::AuthTime);
std::optional<GhostRuntimeZoneTopologyEntry> resolve_global(const Ports &, std::string_view manager,
                                                            std::string_view name, common::AuthTime);
} // namespace seamless::gateway
