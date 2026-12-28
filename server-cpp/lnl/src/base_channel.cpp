#include "base_channel.hpp"
#include <iterator>
namespace seamless::lnl::port {
// BaseChannel.cs:26
std::size_t BaseChannel::packets_in_queue() const {
    std::lock_guard guard(queue_lock);
    return outgoing.size();
}
// BaseChannel.cs:38
void BaseChannel::add_to_queue(Packet p) {
    { std::lock_guard guard(queue_lock); outgoing.push_back(std::move(p)); }
    schedule();
}
void BaseChannel::add_to_queue(std::vector<Packet>& packets) {
    {
        std::lock_guard guard(queue_lock);
        outgoing.insert(outgoing.end(),std::make_move_iterator(packets.begin()),
                        std::make_move_iterator(packets.end()));
    }
    schedule();
}
// BaseChannel.cs:50
void BaseChannel::schedule() {
    ++wake_generation;
    if (!scheduled.exchange(true)) peer.add_channel(*this);
}
// BaseChannel.cs:61
bool BaseChannel::send_and_check_queue() {
    auto previous = wake_generation.load();
    if (send_next_packets()) return true;
    scheduled = false;
    // Preserve an enqueue/ACK that raced with the C# queue flag reset.
    if (wake_generation.load() != previous && !scheduled.exchange(true))
        peer.add_channel(*this);
    return false;
}
}
