#pragma once
#include "state.hpp"
#include <seamless/netpacket/packet_processor.hpp>
#include <stdexcept>
#include <utility>

namespace seamless::gateway {
class PacketSerializationError : public std::runtime_error {
  public:
    explicit PacketSerializationError(std::string_view type)
        : std::runtime_error("Gateway failed to serialize " + std::string(type)) {}
};
template<class T> void write_packet_or_throw(netpacket::NetDataWriter &writer, const T &packet) {
    if (!netpacket::NetPacketProcessor::write(writer, packet)) throw PacketSerializationError(T::type_name);
}

struct SendPort {
    virtual ~SendPort() = default;
    virtual bool enqueue(PeerKey, lnl::View, unsigned channel, lnl::DeliveryMethod) = 0;
    virtual void flush() = 0;
    bool enqueue_control(PeerKey peer, lnl::View payload) {
        try {
            return enqueue(peer, payload, 1, lnl::DeliveryMethod::reliable_ordered);
        } catch (const std::exception &) {
            return false;
        }
    }
};
struct Frame {
    PeerKey peer;
    lnl::Bytes payload;
    unsigned channel;
    lnl::DeliveryMethod method;
};
class DeferredSends {
    struct Effect {
        bool critical;
        std::function<bool()> apply;
    };
    std::vector<Effect> effects_;
    unsigned depth_{};

  public:
    bool in_transaction() const noexcept { return depth_ != 0; }
    void begin() { ++depth_; }
    bool enqueue(SendPort &port, PeerKey peer, lnl::View payload, unsigned channel,
                 lnl::DeliveryMethod method) {
        // The Remote artifact never defers a serialized control frame.
        return port.enqueue(peer, payload, channel, method);
    }
    void defer_effect(bool critical, std::function<bool()> action) {
        effects_.push_back({critical, std::move(action)});
    }
    void abort() {
        if (depth_ && --depth_ == 0) effects_.clear();
    }
    void flush_effects() {
        auto effects = std::exchange(effects_, {});
        for (auto &e : effects)
            if (e.critical) {
                try {
                    if (!e.apply())
                        return;
                } catch (...) {
                    return;
                }
            }
        for (auto &e : effects)
            if (!e.critical) {
                try {
                    e.apply();
                } catch (...) {
                }
            }
    }
    void commit(SendPort &) {
        if (depth_ && --depth_ == 0) flush_effects();
    }
    std::size_t size() const { return 0; }
};
bool send_binding(GatewaySession &, const ZoneConnection &, Entropy &, Clock &, SendPort &);
// ZoneFramePayloadPacket around payload, byte for byte, without copying the payload into a packet first.
// The view stays valid until the next call on this thread.
lnl::View encode_zone_frame(std::string_view binding_nonce, lnl::View payload);
bool buffer_pending_zone_binding_payload(GatewaySession &, lnl::View,
                                         const std::function<void(PeerKey)> &disconnect);
bool send_zone_payload(GatewaySession &, lnl::View, SendPort &,
                       const std::function<void(PeerKey)> &disconnect);
bool acknowledge_binding(GatewaySession &, int zone, std::string_view boot, std::string_view nonce,
                         SendPort &, const std::function<void()> &send_permit);
void expire_binding(GatewaySession &, common::AuthTime, const std::function<void(PeerKey)> &disconnect);
} // namespace seamless::gateway
