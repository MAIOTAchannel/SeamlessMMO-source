#pragma once
#include "base_channel.hpp"
namespace seamless::lnl::port {
class SequencedChannel final : public BaseChannel {
    unsigned local_sequence{}, remote_sequence{};
    bool reliable;
    Packet last_packet;
    NetPacket ack_packet{Property::ack, 0};
    bool must_send_ack{};
    std::uint8_t id;
    std::int64_t last_packet_send_time{};
    mutable std::mutex state_lock;
    std::deque<Packet> sending;
public:
    SequencedChannel(ChannelPeer &, bool reliable, std::uint8_t id);
    bool send_next_packets() override;
    bool process_packet(Packet &) override;
    ChannelState channel_state() const override;
};
}
