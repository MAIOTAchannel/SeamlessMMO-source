#include <seamless/zone/control_dispatch.hpp>
#include <seamless/netpacket/packet_processor.hpp>
namespace seamless::zone {
namespace {
template<class Callback, class... Packets>
void subscribe_group(netpacket::NetPacketProcessor& processor, Callback callback,
                     std::type_identity<std::variant<Packets...>>) {
    (processor.subscribe<Packets>([callback](const Packets& p) { callback(p); }), ...);
}
}
void handle_control(GatewaySession& sessions, const lnl::Event& event) {
    if (event.channel >= 3) return;
    netpacket::NetDataReader reader(event.data);
    netpacket::NetPacketProcessor processor;
    const auto peer = event.peer;
    processor.subscribe<wire::GatewayHelloPacket>([&](const auto& p) { sessions.hello(peer, p); });
    processor.subscribe<wire::ZoneRegisterAckPacket>([&](const auto& p) { sessions.ack(peer, p); });
    processor.subscribe<wire::ClientJoinPacket>([&](const auto& p) { sessions.join(peer, p); });
    processor.subscribe<wire::ClientJoin2Packet>([&](const auto& p) { sessions.join(peer, p); });
    processor.subscribe<wire::ClientLeavePacket>([&](const auto& p) { sessions.leave(peer, p); });
    processor.subscribe<TransferControl::Handoff>([&](const auto& p) { sessions.handoff(peer, p); });
    processor.subscribe<TransferControl::Cancel>([&](const auto& p) { sessions.cancel(peer, p); });
    processor.subscribe<wire::ZoneInitialAdmissionCleanupAck2Packet>([&](const auto& p) { sessions.cleanup_ack(peer, p); });
    subscribe_group(processor, [&](RecoveryInbound p) { sessions.recovery(peer, std::move(p)); },
                    std::type_identity<RecoveryInbound>{});
    subscribe_group(processor, [&](ZoneControlRequest p) { sessions.control(peer, std::move(p)); },
                    std::type_identity<ZoneControlRequest>{});
    processor.subscribe<TransferControl::Committed>([&](const auto& p) { sessions.commit(peer, p); });
    processor.subscribe<TransferControl::Switch>([&](const auto& p) { sessions.commit(peer, p); });
    if (sessions.hooks_.register_gameplay) sessions.hooks_.register_gameplay(processor, peer);
    processor.read_all_packets(reader);
}
}
