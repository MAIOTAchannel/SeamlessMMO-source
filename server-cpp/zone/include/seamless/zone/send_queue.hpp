#pragma once
#include <seamless/netpacket/packet_processor.hpp>
#include <seamless/lnl/net_manager.hpp>
#include <deque>
#include <stdexcept>

namespace seamless::zone {
using Payload = std::vector<std::uint8_t>;
template <class T> Payload encode_gameplay(const T &packet) {
    netpacket::NetDataWriter writer;
    if (!netpacket::NetPacketProcessor::write(writer, packet))
        throw std::length_error("packet fields");
    return {writer.bytes().begin(), writer.bytes().end()};
}
enum class NetworkTargetKind { broadcast, peer, except_peer, area };
struct OutgoingPacket {
    NetworkTargetKind target;
    lnl::NetPeer peer{};
    Payload payload;
    lnl::DeliveryMethod method{lnl::DeliveryMethod::reliable_ordered};
    std::uint8_t channel{};
};
class SendQueue {
    std::deque<OutgoingPacket> packets_;

  public:
    void enqueue(OutgoingPacket packet) { packets_.push_back(std::move(packet)); }
    template <class T>
    void broadcast(const T &p, lnl::DeliveryMethod m = lnl::DeliveryMethod::reliable_ordered) {
        enqueue({NetworkTargetKind::broadcast, lnl::NetPeer{}, encode_gameplay(p), m});
    }
    template <class T>
    void send_to(lnl::NetPeer peer, const T &p,
                 lnl::DeliveryMethod m = lnl::DeliveryMethod::reliable_ordered) {
        enqueue({NetworkTargetKind::peer, peer, encode_gameplay(p), m});
    }
    template <class T>
    void send_except(lnl::NetPeer peer, const T &p,
                     lnl::DeliveryMethod m = lnl::DeliveryMethod::reliable_ordered) {
        enqueue({NetworkTargetKind::except_peer, peer, encode_gameplay(p), m});
    }
    // The transport resolves broadcast membership at dispatch. A dispatch may enqueue more work.
    template <class Dispatch, class Unsupported> void flush(Dispatch dispatch, Unsupported unsupported) {
        while (!packets_.empty()) {
            auto packet = std::move(packets_.front());
            packets_.pop_front();
            if (packet.target == NetworkTargetKind::area)
                unsupported(std::move(packet));
            else
                dispatch(std::move(packet));
        }
    }
};
} // namespace seamless::zone
