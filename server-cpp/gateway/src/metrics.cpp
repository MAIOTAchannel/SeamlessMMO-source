#include <seamless/gateway/metrics.hpp>

#include <seamless/gateway/state.hpp>
#include <packets.hpp>
#include <unordered_set>

namespace seamless::gateway {
namespace {
using View = std::span<const std::uint8_t>;
const char *category_for_name(std::string_view name) {
    auto has = [&](std::string_view part) { return name.find(part) != name.npos; };
    if (has("Movement") || name.starts_with("Move")) return "movement";
    if (has("Party") || has("Guild") || has("Chat")) return "social";
    if (has("Skill") || has("Combat") || has("Attack") || has("Dodge") || has("Vitals")) return "combat";
    if (has("Session") || has("GatewayHello")) return "auth";
    if (has("Quest") || has("Inventory") || has("Equipment") || has("Shop") || has("Craft") || has("Gather") ||
        has("CharacterClass") || has("Status") || has("Currency") || has("Recipe") || has("Compendium") ||
        has("Adventure") || has("Progress")) return "progress";
    if (has("Zone") || has("Transfer") || has("Entity") || has("Npc") || has("Ghost")) return "zone";
    return "other";
}
struct PacketType {
    std::string name;
    const char *category;
    explicit PacketType(std::string_view full_name)
        : name(full_name.substr(full_name.rfind('.') + 1)), category(category_for_name(name)) {}
};
const auto &packet_types() {
    static const std::unordered_map<std::uint64_t, PacketType> types{
#define NETPACKET_TEST_TYPE(T) {T::type_hash, PacketType(T::type_name)},
#include <packet_catalog.inc>
#undef NETPACKET_TEST_TYPE
    };
    return types;
}
std::uint64_t header(View data) {
    netpacket::NetDataReader reader(data);
    std::uint64_t hash{};
    reader.get(hash);
    return hash;
}
const char *socket_label(SocketSide side) { return side == SocketSide::client ? "client" : "zone"; }
const char *channel_category(unsigned channel) { return channel == 2 ? "movement" : channel == 3 ? "zone" : "other"; }
std::size_t category_slot(const char *category) {
    for (const auto &[slot, name] : {std::pair{0u, "movement"}, {1u, "social"}, {2u, "combat"},
                                    {3u, "auth"}, {4u, "progress"}, {5u, "zone"}, {6u, "other"}})
        if (std::string_view(category) == name) return slot;
    return 6;
}
void record_packet(GatewayMetrics &metrics, const char *direction, const char *socket, unsigned channel, std::size_t size) {
    if (channel >= 4) return;
    common::Metrics::Labels labels{direction, socket, std::to_string(channel)};
    metrics.at("gateway_packets_total").add(1, labels);
    metrics.at("gateway_packet_bytes_total").add(static_cast<double>(size), labels);
}
void record_route(GatewayMetrics &metrics, const char *from, const char *to, const char *category, bool ok, std::size_t size) {
    common::Metrics::Labels labels{from, to, category, ok ? "ok" : "error"};
    metrics.at("gateway_route_packets_total").add(1, labels);
    metrics.at("gateway_route_bytes_total").add(static_cast<double>(size), labels);
}
// NetDataWriter encodes the nonce with a ushort length (including its terminator
// offset), followed by a ushort-length byte array. Borrow only the payload.
std::optional<View> inner_payload(View data) {
    netpacket::NetDataReader reader(data);
    std::uint64_t hash{};
    std::uint16_t nonce_size{}, size{};
    using Frame = netpacket::packets::NetworkPackets::Zone::ZoneFramePayloadPacket;
    if (!reader.get(hash) || hash != Frame::type_hash || !reader.get(nonce_size) ||
        !reader.get_raw(nonce_size ? nonce_size - 1U : 0U) || !reader.get(size) || size != reader.remaining())
        return {};
    return reader.get_raw(size);
}
} // namespace
const char *GatewayMetrics::payload_category(View data) const {
    const auto it = payload_categories_.find(header(data));
    return it == payload_categories_.end() ? "other" : it->second.category;
}
void GatewayMetrics::receive_packet(SocketSide side, unsigned channel, std::size_t bytes) {
    record_packet(*this, "in", socket_label(side), channel, bytes);
}
void GatewayMetrics::receive_outcome(SocketSide side, unsigned channel, View data, bool ok) {
    const auto category = channel <= 1 ? payload_category(data) : channel_category(channel);
    record_route(*this, socket_label(side), "gateway", category, ok, data.size());
}
void GatewayMetrics::send_outcome(SocketSide side, unsigned channel, View data, bool ok) {
    const auto socket = socket_label(side);
    const auto hash = header(data);
    const auto type = channel == 1 ? packet_types().find(hash) : packet_types().end();
    const char *category = channel == 0 ? payload_category(data) : channel_category(channel);
    if (channel == 1 && type != packet_types().end()) {
        category = type->second.category;
        auto &counter = at("gateway_control_packets_total");
        for (auto endpoint : {"client", "zone"}) counter.initialize({type->second.name, "out", endpoint});
        if (ok) counter.add(1, {type->second.name, "out", socket});
        else {
            record_route(*this, "gateway", socket, category, false, data.size());
            at("gateway_realtime_effect_failures_total").add(1, {"control_send", "exception"});
        }
    } else if (ok && side == SocketSide::client && (channel == 0 || channel == 2)) {
        if (auto payload = inner_payload(data)) {
            data = *payload;
            category = payload_category(data);
        }
    }
    if (ok) {
        if (channel < 4) {
            auto &samples = send_samples(side, channel, category, true);
            samples.packets.add();
            samples.bytes.add(static_cast<double>(data.size()));
            samples.route_packets.add();
            samples.route_bytes.add(static_cast<double>(data.size()));
        } else {
            record_route(*this, "gateway", socket, category, true, data.size());
        }
    }
}
GatewayMetrics::SendSamples &GatewayMetrics::send_samples(SocketSide side, unsigned channel, const char *category, bool ok) {
    const auto slot = ((((side == SocketSide::client ? 0u : 1u) * 4 + channel) * 7 + category_slot(category)) * 2 + (ok ? 0u : 1u));
    auto &entry = send_samples_.at(slot);
    if (auto *cached = entry.load(std::memory_order_acquire)) return *cached;
    const char *socket = socket_label(side);
    static constexpr std::array<std::string_view, 4> channels{"0", "1", "2", "3"};
    auto *created = new SendSamples(
        at("gateway_packets_total").child({"out", socket, std::string(channels[channel])}),
        at("gateway_packet_bytes_total").child({"out", socket, std::string(channels[channel])}),
        at("gateway_route_packets_total").child({"gateway", socket, category, "ok"}),
        at("gateway_route_bytes_total").child({"gateway", socket, category, "ok"}));
    SendSamples *expected = nullptr;
    if (entry.compare_exchange_strong(expected, created, std::memory_order_release, std::memory_order_acquire)) return *created;
    delete created;
    return *expected;
}

GatewayMetrics::GatewayMetrics() {
    for (auto &samples : send_samples_) samples.store(nullptr, std::memory_order_relaxed);
    const std::vector<double> buckets{0.001, 0.0025, 0.005, 0.01, 0.02, 0.05, 0.1, 0.25, 0.5, 1.0};
    families.emplace("gateway_loop_work_duration_seconds",
                     registry.histogram("gateway_loop_work_duration_seconds",
                                        "Gateway main-loop work duration excluding sleep.", buckets));
    families.emplace("gateway_loop_interval_seconds",
                     registry.histogram("gateway_loop_interval_seconds",
                                        "Elapsed time between Gateway main-loop iterations.", buckets));
    families.emplace("gateway_packets_total",
                     registry.counter("gateway_packets_total", "LiteNetLib packets handled by Gateway.",
                                      {"direction", "socket", "channel"}));
    families.emplace("gateway_packet_bytes_total",
                     registry.counter("gateway_packet_bytes_total",
                                      "LiteNetLib payload bytes handled by Gateway.",
                                      {"direction", "socket", "channel"}));
    families.emplace(
        "gateway_route_metrics_version",
        registry.gauge("gateway_route_metrics_version", "Version of Gateway route metric contract."));
    families.emplace(
        "gateway_route_packets_total",
        registry.counter("gateway_route_packets_total",
                         "Gateway application packets observed at receive or successful send boundaries.",
                         {"from", "to", "category", "outcome"}));
    families.emplace(
        "gateway_route_bytes_total",
        registry.counter(
            "gateway_route_bytes_total",
            "Gateway application payload bytes observed at receive or successful send boundaries.",
            {"from", "to", "category", "outcome"}));
    families.emplace("gateway_route_operations_total",
                     registry.counter("gateway_route_operations_total",
                                      "Gateway dependency operations where wire bytes are unavailable.",
                                      {"from", "to", "category", "outcome"}));
    families.emplace("gateway_route_operation_duration_seconds",
                     registry.histogram("gateway_route_operation_duration_seconds",
                                        "Gateway dependency operation duration; this is not network RTT.",
                                        buckets, {"from", "to", "category"}));
    families.emplace(
        "gateway_control_packets_total",
        registry.counter("gateway_control_packets_total",
                         "Application-layer control packets handled by Gateway, broken down by packet type.",
                         {"packet_type", "direction", "socket"}));
    families.emplace("gateway_litenetlib_packets",
                     registry.gauge("gateway_litenetlib_packets",
                                    "Cumulative LiteNetLib packets reported by each socket.",
                                    {"direction", "socket"}));
    families.emplace("gateway_litenetlib_bytes",
                     registry.gauge("gateway_litenetlib_bytes",
                                    "Cumulative LiteNetLib bytes reported by each socket.",
                                    {"direction", "socket"}));
    families.emplace("gateway_litenetlib_packet_loss",
                     registry.gauge("gateway_litenetlib_packet_loss",
                                    "Cumulative lost packets reported by LiteNetLib for each socket.",
                                    {"socket"}));
    families.emplace("gateway_litenetlib_receive_backpressure_drops",
                     registry.gauge("gateway_litenetlib_receive_backpressure_drops",
                                    "Cumulative data packets each socket refused because the receive backlog was full.",
                                    {"socket"}));
    families.emplace("gateway_litenetlib_packet_loss_percent",
                     registry.gauge("gateway_litenetlib_packet_loss_percent",
                                    "LiteNetLib packet-loss percentage for each socket.", {"socket"}));
    families.emplace("gateway_zonemanager_getzone_duration_seconds",
                     registry.histogram("gateway_zonemanager_getzone_duration_seconds",
                                        "ZoneManager GetZone gRPC duration.", buckets, {"mode"}));
    families.emplace("gateway_progress_commit_duration_seconds",
                     registry.histogram("gateway_progress_commit_duration_seconds",
                                        "SQLite player progress commit duration.", buckets, {"outcome"}));
    families.emplace("gateway_control_handler_duration_seconds",
                     registry.histogram("gateway_control_handler_duration_seconds",
                                        "Control packet handler duration.", buckets));
    families.emplace(
        "gateway_gameplay_relay_duration_seconds",
        registry.histogram("gateway_gameplay_relay_duration_seconds", "Gameplay relay duration.", buckets));
    families.emplace("gateway_deferred_control_sends",
                     registry.gauge("gateway_deferred_control_sends",
                                    "Control sends pending the current transaction commit."));
    families.emplace(
        "gateway_dropped_pending_control_packets_total",
        registry.counter("gateway_dropped_pending_control_packets_total",
                         "Control packets dropped because a session's pending-save queue was full."));
    families.emplace(
        "gateway_realtime_effect_failures_total",
        registry.counter("gateway_realtime_effect_failures_total",
                         "Deferred or immediate realtime effects that failed without escaping the main loop.",
                         {"effect", "reason"}));
    families.emplace(
        "gateway_pending_zone_queries",
        registry.gauge("gateway_pending_zone_queries", "ZoneManager GetZone queries pending completion."));
    families.emplace("gateway_zone_event_assemblies",
                     registry.gauge("gateway_zone_event_assemblies",
                                    "Current and peak bounded channel-3 fragment assemblies.", {"state"}));
    families.emplace("gateway_zone_event_assembly_bytes",
                     registry.gauge("gateway_zone_event_assembly_bytes",
                                    "Current and peak reserved channel-3 assembly bytes.", {"state"}));
    families.emplace("gateway_zone_event_reorder_bytes",
                     registry.gauge("gateway_zone_event_reorder_bytes",
                                    "Current and peak reserved channel-3 reorder-window bytes.", {"state"}));
    families.emplace("gateway_zone_event_rejects",
                     registry.gauge("gateway_zone_event_rejects",
                                    "Channel-3 policy rejects since this Gateway host started."));
    families.emplace("gateway_zone_event_expiries",
                     registry.gauge("gateway_zone_event_expiries",
                                    "Channel-3 fragment expiries since this Gateway host started."));
    families.emplace("gateway_zone_transfers_total",
                     registry.counter("gateway_zone_transfers_total", "Zone transfer attempts and outcomes.",
                                      {"outcome"}));
    families.emplace("gateway_zone_transfer_duration_seconds",
                     registry.histogram("gateway_zone_transfer_duration_seconds",
                                        "Total end-to-end duration of zone transfers.",
                                        {0.05, 0.1, 0.25, 0.5, 1.0, 2.0, 5.0, 10.0}));
    families.emplace(
        "gateway_disconnects_total",
        registry.counter("gateway_disconnects_total", "Total disconnections observed.", {"socket"}));
    families.emplace(
        "gateway_pending_progress_saves",
        registry.gauge("gateway_pending_progress_saves", "Progress save jobs queued and not yet written."));
    families.emplace(
        "gateway_peer_address_changes_total",
        registry.counter("gateway_peer_address_changes_total",
                         "Client peers whose source address changed while the session was kept."));
    families.emplace("gateway_session_recovery_attempts_total",
                     registry.counter("gateway_session_recovery_attempts_total",
                                      "Session recovery attempts and outcomes.", {"outcome"}));
    families.emplace("gateway_orphan_placement_closes_total",
                     registry.counter("gateway_orphan_placement_closes_total",
                                      "Dead-zone orphan placement close attempts and outcomes.",
                                      {"outcome"}));
    families.emplace(
        "gateway_unroutable_targeted_packets_total",
        registry.counter(
            "gateway_unroutable_targeted_packets_total",
            "Zone-originated targeted packets dropped because the session is not held by this Gateway.",
            {"ownership"}));
    families.emplace("gateway_targeted_forward_packets_total",
                     registry.counter("gateway_targeted_forward_packets_total",
                                      "Cross-Gateway targeted forwarding outcomes.", {"stage", "outcome"}));
    families.emplace("gateway_session_recovery_duration_seconds",
                     registry.histogram("gateway_session_recovery_duration_seconds",
                                        "Duration of session recovery from disconnect to restoration.",
                                        {0.1, 0.25, 0.5, 1.0, 2.5, 5.0, 10.0, 30.0}));
    at("gateway_progress_commit_duration_seconds").initialize({"write"});
    at("gateway_progress_commit_duration_seconds").initialize({"error"});
    at("gateway_zone_transfers_total").initialize({"success"});
    at("gateway_zone_transfers_total").initialize({"timeout"});
    at("gateway_zone_transfers_total").initialize({"error"});
    at("gateway_disconnects_total").initialize({"client"});
    at("gateway_disconnects_total").initialize({"zone"});
    at("gateway_session_recovery_attempts_total").initialize({"success"});
    at("gateway_session_recovery_attempts_total").initialize({"timeout"});
    at("gateway_session_recovery_attempts_total").initialize({"error"});
    at("gateway_orphan_placement_closes_total").initialize({"closed"});
    at("gateway_orphan_placement_closes_total").initialize({"recovery"});
    at("gateway_orphan_placement_closes_total").initialize({"refused"});
    at("gateway_orphan_placement_closes_total").initialize({"transient"});
    at("gateway_unroutable_targeted_packets_total").initialize({"unknown"});
    at("gateway_unroutable_targeted_packets_total").initialize({"owned_elsewhere"});
    at("gateway_zonemanager_getzone_duration_seconds").initialize({"async"});
    at("gateway_zone_event_assemblies").initialize({"current"});
    at("gateway_zone_event_assemblies").initialize({"peak"});
    at("gateway_zone_event_assembly_bytes").initialize({"current"});
    at("gateway_zone_event_assembly_bytes").initialize({"peak"});
    at("gateway_zone_event_reorder_bytes").initialize({"current"});
    at("gateway_zone_event_reorder_bytes").initialize({"peak"});
    for (auto socket : {"client", "zone"}) {
        at("gateway_litenetlib_packet_loss").initialize({socket});
        at("gateway_litenetlib_receive_backpressure_drops").initialize({socket});
        at("gateway_litenetlib_packet_loss_percent").initialize({socket});
        for (auto direction : {"in", "out"}) {
            at("gateway_litenetlib_packets").initialize({direction, socket});
            at("gateway_litenetlib_bytes").initialize({direction, socket});
            for (int channel = 0; channel < 4; ++channel) {
                at("gateway_packets_total").initialize({direction, socket, std::to_string(channel)});
                at("gateway_packet_bytes_total").initialize({direction, socket, std::to_string(channel)});
            }
        }
    }
    families.emplace(
        "gateway_gameplay_sender_rejections_total",
        registry.counter(
            "gateway_gameplay_sender_rejections_total",
            "Gameplay payloads rejected before relay for invalid sender binding or wire payload."));
    families.emplace("gateway_client_sessions",
                     registry.gauge("gateway_client_sessions", "Active authenticated client sessions."));
    families.emplace("gateway_disconnected_transfer_waits_over_60s",
                     registry.gauge("gateway_disconnected_transfer_waits_over_60s",
                                    "Disconnected sessions with a transfer still pending after 60 seconds."));
    families.emplace("gateway_zone_connections",
                     registry.gauge("gateway_zone_connections", "Connected zone servers."));
    families.emplace(
        "gateway_connected_peers",
        registry.gauge("gateway_connected_peers", "LiteNetLib connected peers (clients + zones)."));
    const std::unordered_set<std::string_view> subscribed{"SessionHelloPacket",
                      "SessionHello2Packet",
                      "SessionHelloTradePacket",
                      "ZoneRegister4Packet",
                      "ZoneRegister3Packet",
                      "ZoneRegister2Packet",
                      "ZoneRegisterPacket",
                      "ZoneInitialAdmissionResult2Packet",
                      "ZoneInitialAdmissionCleanupProof2Packet",
                      "ZoneInitialAdmissionCleanupAckReceipt2Packet",
                      "ZoneAdmissionCommittedReceipt2Packet",
                      "ZoneGatherPermitGrant2Packet",
                      "ZoneGatherPermitReleaseReceipt2Packet",
                      "ZoneGatherPermitRecoveryOffer2",
                      "ZoneLifecycleRecoveryBootstrapHello2Packet",
                      "ZoneLifecycleRecoveryOffer2Packet",
                      "ZoneLifecycleClaimRecoveryOffer2Packet",
                      "ZoneLifecycleRecoveryCheckpointRequest2Packet",
                      "ZoneLifecycleRecoveredEventOffer2Packet",
                      "ZoneNormalCloseReady2Packet",
                      "ZoneSourceRetireReceipt2Packet",
                      "ZoneNormalRetirementApplied2Packet",
                      "ZoneTransferSkillHandoffAck2Packet",
                      "ZoneTransferDrainReady2Packet",
                      "ZoneTransferActivated2Packet",
                      "ZoneTransferRetirementApplied2Packet",
                      "ZoneTransferRequestPacket",
                      "NpcTransferPacket",
                      "EntityGhostUpdatePacket",
                      "EntityGhostRemovePacket",
                      "ZonePrewarmCancelPacket",
                      "TransferReadyPacket",
                      "ZoneBindingAcknowledgedPacket",
                      "TargetedPacket",
                      "TargetedMovementSnapshotPacket",
                      "QuestKillEventPacket",
                      "PlayerVitalsReportPacket",
                      "CharacterClassChangeRequestPacket",
                      "QuestAcceptRequestPacket",
                      "QuestAbandonRequestPacket",
                      "QuestClaimRequestPacket",
                      "PartyInviteRequestPacket",
                      "PartyInviteResponsePacket",
                      "PartyLeaveRequestPacket",
                      "PartyKickRequestPacket",
                      "PartyCandidateRequestPacket",
                      "ChatSendRequestPacket",
                      "InventoryUseRequestPacket",
                      "InventoryDiscardRequestPacket",
                      "CraftRequestPacket",
                      "GatherRequestPacket",
                      "StarterTownServiceEnterRequestPacket",
                      "StarterTownServiceValidateResultPacket",
                      "EquipmentEquipRequestPacket",
                      "EquipmentUnequipRequestPacket",
                      "AdventureInteractionRequestPacket",
                      "AdventureZoneInteractionResultPacket",
                      "AdventureOperationPermitRefreshRequestPacket",
                      "PlayerEntityBindingPacket",
                      "PlayerEntityBinding2Packet",
                      "DevelopmentScenarioCommandRequestPacket",
                      "DevelopmentProgressProbeRequestPacket",
                      "AdminRequestPacket",
                      "ZoneAdminResultPacket",
                      "AdminObjectStatePacket",
                      "ShopBuyRequestPacket",
                      "ShopSellRequestPacket",
                      "SkillUseRequestPacket",
                      "ExecuteSkillResultPacket",
                      "SkillLoadoutAssignRequestPacket",
                      "SkillUnlockRequestPacket",
                      "GuildCreateRequestPacket",
                      "GuildInviteRequestPacket",
                      "GuildInviteResponsePacket",
                      "GuildLeaveRequestPacket",
                      "GuildKickRequestPacket",
                      "GuildCandidateRequestPacket",
                      "GuildCreateRequest2Packet",
                      "GuildAcceptInviteRequest2Packet",
                      "GuildLeaveRequest2Packet",
                      "GuildKickRequest2Packet",
                      "GuildInviteRequest2Packet",
                      "GuildDeclineInviteRequest2Packet",
                      "FriendRequestPacket",
                      "FriendSnapshotRequestPacket",
                      "FriendCandidateRequestPacket"};
    for (const auto &[hash, type] : packet_types())
        if (subscribed.contains(type.name)) payload_categories_.emplace(hash, PayloadType{type.category, type.name});
    using namespace netpacket::packets::NetworkPackets::Movement;
    using namespace netpacket::packets::NetworkPackets::Combat;
    for (auto hash : {MoveInputPacket::type_hash, MoveUpdatePacket::type_hash, AttackRequestPacket::type_hash,
                      DodgeRequestPacket::type_hash, CombatActionAcceptedPacket::type_hash})
        payload_categories_.emplace(hash, PayloadType{packet_types().at(hash).category, {}});
    for (auto type : subscribed)
        for (auto socket : {"client", "zone"})
            at("gateway_control_packets_total").initialize({std::string(type), "in", socket});
    at("gateway_route_metrics_version").set(1);
}
GatewayMetrics::~GatewayMetrics() {
    for (auto &samples : send_samples_) delete samples.load(std::memory_order_relaxed);
}
std::string GatewayMetrics::render() const {
    auto text = registry.render();
    // prometheus-net publishes HELP and TYPE even before a labelled family has children.
    if (text.find("# TYPE gateway_route_packets_total ") == std::string::npos)
        text += "# HELP gateway_route_packets_total Gateway application packets observed at receive or "
                "successful send boundaries.\n# TYPE gateway_route_packets_total counter\n";
    if (text.find("# TYPE gateway_route_bytes_total ") == std::string::npos)
        text += "# HELP gateway_route_bytes_total Gateway application payload bytes observed at receive or "
                "successful send boundaries.\n# TYPE gateway_route_bytes_total counter\n";
    if (text.find("# TYPE gateway_route_operations_total ") == std::string::npos)
        text += "# HELP gateway_route_operations_total Gateway dependency operations where wire bytes are "
                "unavailable.\n# TYPE gateway_route_operations_total counter\n";
    if (text.find("# TYPE gateway_route_operation_duration_seconds ") == std::string::npos)
        text += "# HELP gateway_route_operation_duration_seconds Gateway dependency operation duration; this "
                "is not network RTT.\n# TYPE gateway_route_operation_duration_seconds histogram\n";
    if (text.find("# TYPE gateway_realtime_effect_failures_total ") == std::string::npos)
        text +=
            "# HELP gateway_realtime_effect_failures_total Deferred or immediate realtime effects that "
            "failed without escaping the main loop.\n# TYPE gateway_realtime_effect_failures_total counter\n";
    if (text.find("# TYPE gateway_targeted_forward_packets_total ") == std::string::npos)
        text += "# HELP gateway_targeted_forward_packets_total Cross-Gateway targeted forwarding "
                "outcomes.\n# TYPE gateway_targeted_forward_packets_total counter\n";
    return text;
}
} // namespace seamless::gateway
