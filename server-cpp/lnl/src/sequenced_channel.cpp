#include "sequenced_channel.hpp"
namespace seamless::lnl::port {
// SequencedChannel.cs:18
SequencedChannel::SequencedChannel(ChannelPeer &p, bool r, std::uint8_t channel)
    : BaseChannel(p), reliable(r), id(channel) { ack_packet.channel_id(id); }
// SequencedChannel.cs:26
bool SequencedChannel::send_next_packets() {
    std::lock_guard state(state_lock);
    {
        std::lock_guard queue(queue_lock);
        outgoing.swap(sending);
    }
    if (reliable && sending.empty()) {
        auto now = peer.utc_ticks();
        if (last_packet && static_cast<double>(now-last_packet_send_time) >= peer.resend_delay()*10000) {
            last_packet_send_time = now;
            peer.count_resend();
            peer.send_user_data(*last_packet);
        }
    }
    while (!sending.empty()) {
        auto packet = std::move(sending.front());
        sending.pop_front();
        local_sequence = (local_sequence+1) % constants::max_sequence;
        packet->sequence(static_cast<std::uint16_t>(local_sequence));
        packet->channel_id(id);
        peer.send_user_data(*packet);
        if (reliable && sending.empty()) {
            last_packet_send_time = peer.utc_ticks();
            last_packet = std::move(packet);
        } else peer.pool().recycle(std::move(packet));
    }
    if (reliable && must_send_ack) {
        must_send_ack = false;
        ack_packet.sequence(static_cast<std::uint16_t>(remote_sequence));
        peer.send_user_data(ack_packet);
    }
    return bool(last_packet);
}
// SequencedChannel.cs:74
bool SequencedChannel::process_packet(Packet &packet) {
    std::lock_guard guard(state_lock);
    if (packet->is_fragmented()) return false;
    if (packet->property() == Property::ack) {
        if (reliable && last_packet && packet->sequence() == last_packet->sequence())
            last_packet.reset();
        return false;
    }
    unsigned seq = packet->sequence();
    int relative = sequence_distance(seq, remote_sequence);
    bool processed = false;
    if (seq < constants::max_sequence && relative > 0) {
        peer.add_packet_loss(static_cast<unsigned>(relative-1));
        remote_sequence = seq;
        peer.add_reliable_packet(reliable ? DeliveryMethod::reliable_sequenced : DeliveryMethod::sequenced,
                                 std::move(packet));
        processed = true;
    }
    if (reliable) { must_send_ack = true; schedule(); }
    return processed;
}
// SequencedChannel.cs:7-14. Diagnostic snapshot; this channel has no window.
ChannelState SequencedChannel::channel_state() const {
    std::lock_guard lock(state_lock);
    return {local_sequence,remote_sequence,0,0,last_packet?1u:0u,must_send_ack};
}
}
