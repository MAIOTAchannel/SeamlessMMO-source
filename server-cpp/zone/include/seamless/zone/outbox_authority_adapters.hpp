#pragma once
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/zone/outbox_lifecycle_registry.hpp>
namespace seamless::zone {
// ZoneLifecycleAuthorityAdapters.cs:8-28. Copy only the identity fields into the immutable C2 tuple.
template <class T> PlacementTuple outbox_tuple(const T &p) {
    return {p.protocol_version,
            p.session_id,
            p.user_id,
            p.auth_session_id,
            p.session_epoch,
            p.consumer_epoch,
            p.consumer_claim_id,
            p.gateway_instance_id,
            p.routing_owner_fencing_token,
            p.placement_id,
            p.zone_id,
            p.zone_name,
            p.zone_generation,
            p.admission_attempt_id,
            p.admission_purpose,
            p.transfer_id};
}
template <class T> T outbox_packet(const PlacementTuple &t) {
    T p{};
    p.protocol_version = t.protocol_version;
    p.session_id = t.session_id;
    p.user_id = t.user_id;
    p.auth_session_id = t.auth_session_id;
    p.session_epoch = t.session_epoch;
    p.consumer_epoch = t.consumer_epoch;
    p.consumer_claim_id = t.consumer_claim_id;
    p.gateway_instance_id = t.gateway_instance_id;
    p.routing_owner_fencing_token = t.routing_owner_fencing_token;
    p.placement_id = t.placement_id;
    p.zone_id = t.zone_id;
    p.zone_name = t.zone_name;
    p.zone_generation = t.zone_generation;
    p.admission_attempt_id = t.admission_attempt_id;
    p.admission_purpose = t.admission_purpose;
    p.transfer_id = t.transfer_id;
    return p;
}
inline std::optional<gameshared::ZoneLifecycleGatherPermit>
outbox_permit(const netpacket::packets::ZoneGatherPermitRequest2Packet &p) {
    if (!gameshared::valid_gateway_control_packet(p))
        return {};
    return gameshared::ZoneLifecycleGatherPermit{outbox_tuple(p),
                                                 p.permit_id,
                                                 p.command_epoch,
                                                 p.sequence,
                                                 p.operation,
                                                 p.command_input_hash,
                                                 p.frozen_request_byte_count};
}
} // namespace seamless::zone