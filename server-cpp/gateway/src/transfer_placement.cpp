#include <seamless/gateway/transfer_placement.hpp>
#include <seamless/gateway/recovery_validated_event.hpp>

namespace seamless::gateway {
using namespace transfer_wire;
using Kind = gameshared::OrchestrationKind;
namespace {
bool same_identity(const gameshared::ZoneTransferIdentity &a, const gameshared::ZoneTransferIdentity &b) {
    return a.transfer_id == b.transfer_id && a.handoff_id == b.handoff_id && a.source == b.source &&
           a.destination == b.destination;
}
gameshared::ZonePlacementRequest placement(const Tuple &t) {
    return {t.protocol_version,
            t.user_id,
            t.session_epoch,
            t.auth_session_id,
            t.consumer_epoch,
            t.consumer_claim_id,
            t.gateway_instance_id,
            t.routing_owner_fencing_token,
            t.placement_id,
            t.zone_id,
            t.zone_name};
}
} // namespace
bool TransferPlacementEntry::bind(const gameshared::ZoneTransferHandoff &payload) {
    if (bound || (phase != Phase::prepare_in_flight && phase != Phase::prepared) ||
        !same_identity(identity, payload) || !gameshared::validate_handoff(payload).empty())
        return false;
    payload_hash = gameshared::handoff_hash(payload).value();
    bound = true;
    return true;
}
bool TransferPlacementEntry::accept_ready(const Tuple &dest) {
    if (!bound || identity.destination != dest || (phase != Phase::prepared && phase != Phase::drain_begun))
        return false;
    ready = true;
    return true;
}
bool TransferPlacementEntry::accept_ack(std::string_view handoff, std::string_view hash) {
    if (identity.handoff_id != handoff || payload_hash != hash ||
        (phase != Phase::prepared && phase != Phase::drain_begun))
        return false;
    acknowledged = true;
    return true;
}
std::optional<netpacket::packets::Seamless::ZoneTransfer::ZoneTransferDrainBegin2Packet>
TransferPlacementEntry::drain_begin(const std::string &retirement, const std::string &payload,
                                    const std::string &mac, std::string_view key) {
    if (!ready || !acknowledged || phase != Phase::prepared)
        return {};
    netpacket::packets::Seamless::ZoneTransfer::ZoneTransferDrainBegin2Packet p;
    populate(p, identity, payload_hash);
    p.retirement_id = retirement;
    p.handoff_payload_base64 = payload;
    p.handoff_mac = mac;
    auto signed_mac = gameshared::sign_orchestration(read(p, Kind::drain_begin), key);
    if (!signed_mac)
        return {};
    p.mac = *signed_mac;
    phase = Phase::drain_begun;
    return p;
}
bool TransferPlacementEntry::drain_ready(
    const netpacket::packets::Seamless::ZoneTransfer::ZoneTransferDrainReady2Packet &p, std::string_view key) {
    auto request = read(p, Kind::drain_ready);
    if (phase != Phase::drain_begun || !same_identity(identity, request.identity) ||
        payload_hash != p.handoff_payload_hash || !gameshared::verify_orchestration(request, p.mac, key))
        return false;
    phase = Phase::drain_ready;
    sequence = p.final_event_sequence;
    return true;
}
bool TransferPlacementEntry::begin_switch(const RemoteProgressConsumer &current) {
    if (phase != Phase::drain_ready || consumer != current)
        return false;
    const auto &src = identity.source;
    const auto &dst = identity.destination;
    auto hash = gameshared::zone_placement_switch_hash(
        {placement(src), placement(dst), sequence, identity.transfer_id, identity.handoff_id, payload_hash});
    if (!hash)
        return false;
    switch_hash = *hash;
    switch_request = PlacementRequest{PlacementOperation::switch_zone,
                                      {current, src.placement_id, src.zone_id, src.zone_name},
                                      {current, dst.placement_id, dst.zone_id, dst.zone_name},
                                      sequence,
                                      0,
                                      identity.transfer_id,
                                      identity.handoff_id,
                                      payload_hash};
    phase = Phase::switch_in_flight;
    return true;
}
std::optional<netpacket::packets::Seamless::ZoneTransfer::ZoneTransferCommit2Packet>
TransferPlacementEntry::commit(std::string_view key) const {
    if (phase != Phase::switched && phase != Phase::activated && phase != Phase::ready_to_retire)
        return {};
    netpacket::packets::Seamless::ZoneTransfer::ZoneTransferCommit2Packet p;
    populate(p, identity, payload_hash);
    p.final_event_sequence = sequence;
    p.switch_input_hash = switch_hash;
    p.source_entity_id = -1;
    p.mac = gameshared::sign_orchestration(read(p, Kind::commit), key).value();
    return p;
}
bool TransferPlacementEntry::activate(
    const netpacket::packets::Seamless::ZoneTransfer::ZoneTransferActivated2Packet &p, std::string_view key) {
    const auto request = read(p, Kind::activated);
    if (phase != Phase::switched && phase != Phase::activated && phase != Phase::ready_to_retire)
        return false;
    if (!gameshared::verify_orchestration(request, p.mac, key) || !same_identity(identity, request.identity) ||
        p.handoff_payload_hash != payload_hash || sequence != p.final_event_sequence ||
        switch_hash != p.switch_input_hash ||
        (destination_activated && activation_receipt != p.activation_receipt_id))
        return false;
    destination_activated = true;
    activation_receipt = p.activation_receipt_id;
    phase = visit_durable ? Phase::ready_to_retire : Phase::activated;
    return true;
}
bool TransferPlacementEntry::visit(const ValidatedEventCompletion &c) {
    if (!c.current() || !gameshared::is_lower_hex_sha256(c.saved_bytes_sha256) || visit_durable ||
        (phase != Phase::switched && phase != Phase::activated))
        return false;
    auto &dst = identity.destination;
    auto &e = c.envelope;
    if (fields(c.destination) != fields(dst) || e.kind != gameshared::ZoneProgressEventKind::zone_visited ||
        e.event_id != identity.transfer_id || e.transfer_id != identity.transfer_id ||
        e.user_id != dst.user_id || e.session_epoch != dst.session_epoch ||
        e.placement_id != dst.placement_id || e.zone_id != dst.zone_id || !c.current())
        return false;
    c.dispose();
    visit_durable = true;
    if (destination_activated)
        phase = Phase::ready_to_retire;
    return true;
}
} // namespace seamless::gateway
