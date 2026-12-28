#pragma once
#include "net_packet.hpp"
#include "seamless/lnl/net_manager.hpp"
#include <atomic>
#include <deque>
namespace seamless::lnl::port {
class BaseChannel;
struct ChannelState {unsigned tx{},rx{},tx_start{},rx_start{},pending{};bool ack{};};
class ChannelPeer {
public:
    virtual ~ChannelPeer() = default;
    virtual NetPacketPool &pool() = 0;
    virtual std::size_t mtu() const = 0;
    virtual std::int64_t utc_ticks() const = 0;
    virtual double resend_delay() const = 0;
    virtual void send_user_data(NetPacket &) = 0;
    virtual void add_reliable_packet(DeliveryMethod, Packet) = 0;
    virtual void add_channel(BaseChannel &) = 0;
    virtual void add_packet_loss(unsigned) = 0;
    virtual void count_resend() {}
    virtual void recycle_and_deliver(Packet) = 0;
};
class BaseChannel {
public:
    // BaseChannel.cs:31
    explicit BaseChannel(ChannelPeer &p) : peer(p) {}
    virtual ~BaseChannel() = default;
    std::size_t packets_in_queue() const;
    void add_to_queue(Packet p);
    void add_to_queue(std::vector<Packet>& packets);
    bool send_and_check_queue();
    virtual bool send_next_packets() = 0;
    virtual bool process_packet(Packet &packet) = 0;
    virtual ChannelState channel_state() const=0;
    // BaseChannel.cs:83
    virtual void clear_incoming_packets() {}
protected:
    ChannelPeer &peer;
    std::deque<Packet> outgoing;
    mutable std::mutex queue_lock;
    void schedule();
private:
    std::atomic<bool> scheduled{};
    std::atomic<std::uint64_t> wake_generation{};
};
}
