#pragma once
#include "base_channel.hpp"
namespace seamless::lnl::port {
class ReliableChannel final : public BaseChannel {
public:
    ReliableChannel(ChannelPeer &, bool ordered, std::uint8_t id);
    bool send_next_packets() override;
    bool process_packet(Packet &) override;
    ChannelState channel_state() const override;
    void clear_incoming_packets() override;
private:
    struct PendingPacket {
        Packet packet;
        std::int64_t timestamp{};
        bool sent{};
        void init(Packet);
        bool try_send(std::int64_t, ChannelPeer &);
        bool clear(ChannelPeer &);
    };
    Packet next_outgoing_packet();
    void process_incoming_packet(Packet);
    void process_ack(const NetPacket &);
    NetPacket outgoing_acks{Property::ack,(constants::window-1)/8+2};
    std::array<PendingPacket, constants::window> pending{};
    std::array<Packet,constants::window> received{};
    std::array<bool,constants::window> early{};
    unsigned local_sequence{}, remote_sequence{}, local_window_start{}, remote_window_start{};
    std::atomic<bool> must_send_acks{};
    const DeliveryMethod method;
    const bool ordered;
    const std::uint8_t id;
    mutable std::mutex pending_lock, ack_lock;
    // Receive ordering and selective purge share the manager lock (ReliableChannel.cs:337).
};
}
