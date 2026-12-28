#include "reliable_channel.hpp"
#include <algorithm>
namespace seamless::lnl::port {
namespace {
unsigned advance(unsigned n) { return (n+1)%constants::max_sequence; }
}
// ReliableChannel.cs:32
void ReliableChannel::PendingPacket::init(Packet p) { packet=std::move(p); sent=false; }
// ReliableChannel.cs:39
bool ReliableChannel::PendingPacket::try_send(std::int64_t now, ChannelPeer &peer) {
    if (!packet) return false;
    if (sent && static_cast<double>(now-timestamp)<peer.resend_delay()*10000) return true;
    if(sent) peer.count_resend();
    timestamp=now;
    sent=true;
    peer.send_user_data(*packet);
    return true;
}
// ReliableChannel.cs:60
bool ReliableChannel::PendingPacket::clear(ChannelPeer &peer) {
    if (!packet) return false;
    peer.recycle_and_deliver(std::move(packet));
    return true;
}
// ReliableChannel.cs:90
ReliableChannel::ReliableChannel(ChannelPeer &p, bool order, std::uint8_t channel)
    : BaseChannel(p), method(order ? DeliveryMethod::reliable_ordered : DeliveryMethod::reliable_unordered),
      ordered(order), id(channel) { outgoing_acks.channel_id(id); }
// ReliableChannel.cs:117
Packet ReliableChannel::next_outgoing_packet() {
    const auto mtu=peer.mtu();
    const auto max_payload=mtu-constants::channeled_header;
    std::size_t pos=0;
    Packet merged;
    std::vector<std::shared_ptr<void>> items;
    while (!outgoing.empty()) {
        auto &p=*outgoing.front();
        if (p.is_fragmented()) break;
        const auto payload=p.size-constants::channeled_header;
        const auto next=pos+2+payload;
        if ((next+20>max_payload && pos>0) || next>max_payload) break;
        if (!merged) {
            merged=peer.pool().get(mtu);
            merged->property(Property::reliable_merged);
        }
        auto start=merged->raw_data.data()+constants::channeled_header+pos;
        start[0]=static_cast<std::uint8_t>(payload);
        start[1]=static_cast<std::uint8_t>(payload>>8);
        std::copy_n(p.raw_data.data()+constants::channeled_header,payload,start+2);
        pos=next;
        if (p.user_data) items.push_back(std::move(p.user_data));
        peer.pool().recycle(std::move(outgoing.front()));
        outgoing.pop_front();
    }
    if (!merged) {
        auto packet=std::move(outgoing.front());
        outgoing.pop_front();
        return packet;
    }
    merged->size=constants::channeled_header+pos;
    if (!items.empty()) merged->user_data=std::make_shared<decltype(items)>(std::move(items));
    return merged;
}
// ReliableChannel.cs:177
void ReliableChannel::process_incoming_packet(Packet packet) {
    if (packet->property()!=Property::reliable_merged) {
        peer.add_reliable_packet(method,std::move(packet));
        return;
    }
    std::size_t pos=constants::channeled_header;
    while (pos+2<=packet->size) {
        auto size=std::size_t(packet->raw_data[pos]) | (std::size_t(packet->raw_data[pos+1])<<8);
        pos+=2;
        if (!size || size>packet->size-pos) break;
        auto child=peer.pool().with_data(Property::channeled,View(packet->raw_data).subspan(pos,size));
        child->channel_id(packet->channel_id());
        pos+=size;
        peer.add_reliable_packet(method,std::move(child));
    }
    peer.pool().recycle(std::move(packet));
}
// ReliableChannel.cs:209
void ReliableChannel::clear_incoming_packets() {
    if (!ordered) return;
    for (auto &packet: received)
        if (packet) peer.pool().recycle(std::move(packet));
}
// ReliableChannel.cs:226
void ReliableChannel::process_ack(const NetPacket &packet) {
    if (packet.size!=outgoing_acks.size) return;
    unsigned start=packet.sequence();
    std::lock_guard guard(pending_lock);
    auto distance=sequence_distance(local_window_start,start);
    if (start>=constants::max_sequence || distance<0 || distance>=int(constants::window)) return;
    for (auto seq=local_window_start;seq!=local_sequence;seq=advance(seq)) {
        if (sequence_distance(seq,start)>=int(constants::window)) break;
        auto slot=seq%constants::window;
        if (!(packet.raw_data[4+slot/8] & (1u<<(slot%8)))) {
            if (pending[slot].packet) peer.add_packet_loss(1);
            continue;
        }
        if (seq==local_window_start) local_window_start=advance(local_window_start);
        pending[slot].clear(peer);
    }
}
// ReliableChannel.cs:292
bool ReliableChannel::send_next_packets() {
    if (must_send_acks.exchange(false)) {
        std::lock_guard guard(ack_lock);
        peer.send_user_data(outgoing_acks);
    }
    auto now=peer.utc_ticks();
    bool has_pending=false;
    {
        std::lock_guard guard(pending_lock);
        {
            std::lock_guard queue(queue_lock);
            while (!outgoing.empty()) {
                if (sequence_distance(local_sequence,local_window_start)>=int(constants::window)) break;
                auto p=next_outgoing_packet();
                p->sequence(static_cast<std::uint16_t>(local_sequence));
                p->channel_id(id);
                pending[local_sequence%constants::window].init(std::move(p));
                local_sequence=advance(local_sequence);
            }
        }
        for (auto seq=local_window_start;seq!=local_sequence;seq=advance(seq))
            if (pending[seq%constants::window].try_send(now,peer)) has_pending=true;
    }
    return has_pending || must_send_acks || packets_in_queue()!=0;
}
// ReliableChannel.cs:337
bool ReliableChannel::process_packet(Packet &packet) {
    if (packet->property()==Property::ack) { process_ack(*packet); return false; }
    unsigned seq=packet->sequence();
    if (seq>=constants::max_sequence) return false;
    int distance=sequence_distance(seq,remote_window_start);
    if (sequence_distance(seq,remote_sequence)>int(constants::window) ||
        distance<0 || distance>=2*int(constants::window)) return false;
    auto slot=seq%constants::window;
    {
        std::lock_guard ack(ack_lock);
        if (distance>=int(constants::window)) {
            auto start=(remote_window_start+unsigned(distance)-constants::window+1)%constants::max_sequence;
            outgoing_acks.sequence(static_cast<std::uint16_t>(start));
            while (remote_window_start!=start) {
                auto previous=remote_window_start%constants::window;
                outgoing_acks.raw_data[4+previous/8] &= static_cast<std::uint8_t>(~(1u<<(previous%8)));
                remote_window_start=advance(remote_window_start);
            }
        }
        must_send_acks=true;
        auto &byte=outgoing_acks.raw_data[4+slot/8];
        auto bit=static_cast<std::uint8_t>(1u<<(slot%8));
        if (byte&bit) { schedule(); return false; }
        byte|=bit;
    }
    schedule();
    if (seq==remote_sequence) {
        process_incoming_packet(std::move(packet));
        remote_sequence=advance(remote_sequence);
        if (ordered) {
            while (auto held=std::move(received[remote_sequence%constants::window])) {
                process_incoming_packet(std::move(held));
                remote_sequence=advance(remote_sequence);
            }
        } else {
            while (early[remote_sequence%constants::window]) {
                early[remote_sequence%constants::window]=false;
                remote_sequence=advance(remote_sequence);
            }
        }
    } else if (ordered) received[slot]=std::move(packet);
    else { early[slot]=true; process_incoming_packet(std::move(packet)); }
    return true;
}
// ReliableChannel.cs:74-83. Consistent diagnostic snapshot for parity tests.
ChannelState ReliableChannel::channel_state() const {
    std::scoped_lock lock(pending_lock,ack_lock);
    unsigned used=0;for(const auto& slot:pending) if(slot.packet) ++used;
    return {local_sequence,remote_sequence,local_window_start,remote_window_start,used,must_send_acks.load()};
}
}
