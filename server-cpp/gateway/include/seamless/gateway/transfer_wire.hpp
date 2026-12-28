#pragma once
#include "recovery.hpp"
#include <seamless/gameshared/zone_transfer.hpp>
#include <packets.hpp>

namespace seamless::gateway::transfer_wire {
using Tuple = gameshared::ZoneTransferAdmissionTuple;
template <class T> auto fields(T &p) {
    return std::tie(p.session_id, p.user_id, p.auth_session_id, p.session_epoch, p.consumer_epoch,
                    p.consumer_claim_id, p.gateway_instance_id, p.routing_owner_fencing_token, p.placement_id,
                    p.zone_id, p.zone_name, p.zone_generation, p.admission_attempt_id, p.admission_purpose,
                    p.transfer_id);
}
template <class T> auto source_fields(T &p) {
    return std::tie(p.source_session_id, p.source_user_id, p.source_auth_session_id, p.source_session_epoch,
                    p.source_consumer_epoch, p.source_consumer_claim_id, p.source_gateway_instance_id,
                    p.source_routing_owner_fencing_token, p.source_placement_id, p.source_zone_id,
                    p.source_zone_name, p.source_zone_generation, p.source_admission_attempt_id,
                    p.source_admission_purpose, p.source_transfer_id);
}
template <class T> auto destination_fields(T &p) {
    return std::tie(p.destination_session_id, p.destination_user_id, p.destination_auth_session_id,
                    p.destination_session_epoch, p.destination_consumer_epoch, p.destination_consumer_claim_id,
                    p.destination_gateway_instance_id, p.destination_routing_owner_fencing_token,
                    p.destination_placement_id, p.destination_zone_id, p.destination_zone_name,
                    p.destination_zone_generation, p.destination_admission_attempt_id,
                    p.destination_admission_purpose, p.destination_transfer_id);
}
template <class T> gameshared::OrchestrationRequest read(const T &p, gameshared::OrchestrationKind kind) {
    gameshared::OrchestrationRequest request;
    request.kind = kind;
    request.protocol_version = p.protocol_version;
    auto &id = request.identity;
    id.transfer_id = p.transfer_id;
    id.handoff_id = p.handoff_id;
    request.handoff_payload_hash = p.handoff_payload_hash;
    id.source.protocol_version = p.source_protocol_version;
    id.destination.protocol_version = p.destination_protocol_version;
    fields(id.source) = source_fields(p);
    fields(id.destination) = destination_fields(p);
    if constexpr (requires { p.final_event_sequence; })
        request.final_event_sequence = p.final_event_sequence;
    if constexpr (requires { p.switch_input_hash; })
        request.switch_input_hash = p.switch_input_hash;
    if constexpr (requires { p.activation_receipt_id; })
        request.receipt_id = p.activation_receipt_id;
    if constexpr (requires { p.retirement_id; })
        request.retirement_id = p.retirement_id;
    if constexpr (requires { p.source_retire_receipt_id; })
        request.source_retire_receipt_id = p.source_retire_receipt_id;
    if constexpr (requires { p.applied_id; })
        request.applied_id = p.applied_id;
    if constexpr (requires { p.handoff_payload_base64; })
        request.handoff_payload_base64 = p.handoff_payload_base64;
    if constexpr (requires { p.handoff_mac; })
        request.handoff_mac = p.handoff_mac;
    return request;
}
template <class T> void populate(T &p, const gameshared::ZoneTransferIdentity &id, const std::string &hash) {
    p.protocol_version = 2;
    p.handoff_id = id.handoff_id;
    p.transfer_id = id.transfer_id;
    p.handoff_payload_hash = hash;
    p.source_protocol_version = id.source.protocol_version;
    p.destination_protocol_version = id.destination.protocol_version;
    source_fields(p) = fields(id.source);
    destination_fields(p) = fields(id.destination);
}
} // namespace seamless::gateway::transfer_wire
