#include <seamless/gateway/transfer_runtime.hpp>
#include <seamless/gateway/recovery_admission.hpp>

namespace seamless::gateway {
ActiveAdmissionSnapshot transfer_snapshot(const gameshared::ZoneTransferAdmissionTuple &tuple, PeerKey peer) {
    ActiveAdmissionSnapshot result{};
    transfer_wire::fields(result) = transfer_wire::fields(tuple);
    result.zone_peer = peer;
    return result;
}
bool transfer_reserve(Ports &p, const RemoteTransfer &t) {
    return reserve_transfer_destination(
        p, transfer_snapshot(t.placement.identity.destination, t.destination->peer), *t.destination);
}
bool transfer_activate(Ports &p, const RemoteTransfer &t) {
    return activate_transfer_destination(
        p, transfer_snapshot(t.placement.identity.destination, t.destination->peer), *t.destination);
}
bool transfer_retire(Ports &p, const RemoteTransfer &t) {
    return retire_transfer_source(p, transfer_snapshot(t.placement.identity.source, t.source->peer));
}
bool transfer_combat(Ports &p, GatewaySession &s, ClientJoin2Packet &join) {
    return resolve_transfer_combat(p, s, join.current_health, join.max_health, join.attack, join.flat_defense);
}
} // namespace seamless::gateway
