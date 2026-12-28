#include "net_packet.hpp"
#include <algorithm>
#include <stdexcept>
namespace seamless::lnl::port {
// LiteNetManager.PacketPool.cs:16
std::size_t NetPacketPool::count() const { std::lock_guard guard(mutex_); return count_; }
// LiteNetManager.PacketPool.cs:42
Packet NetPacketPool::get(std::size_t size) {
    if (size > constants::max_packet) return std::make_unique<NetPacket>(size);
    Packet packet;
    {
        std::lock_guard guard(mutex_);
        if (head_) {
            packet = std::move(head_);
            head_ = std::move(packet->next);
            --count_;
        }
    }
    if (!packet) return std::make_unique<NetPacket>(size);
    packet->size = size;
    if (packet->raw_data.size() < size) packet->raw_data.assign(size, 0);
    return packet;
}
// LiteNetManager.PacketPool.cs:28,35
Packet NetPacketPool::with_property(Property p, std::size_t payload) {
    auto size = payload + NetPacket::header_size(p);
    if (size < payload) throw std::length_error("packet size");
    auto packet = get(size);
    packet->property(p);
    return packet;
}
// LiteNetManager.PacketPool.cs:18
Packet NetPacketPool::with_data(Property p, View data) {
    auto packet = with_property(p, data.size());
    std::ranges::copy(data, packet->raw_data.data() + packet->header_size());
    return packet;
}
// LiteNetManager.PacketPool.cs:64
void NetPacketPool::recycle(Packet packet) {
    if (!packet || packet->raw_data.empty() || packet->raw_data.size() > constants::max_packet) return;
    std::lock_guard guard(mutex_);
    if (count_ >= limit) return;
    packet->raw_data[0] = 0;
    packet->next = std::move(head_);
    head_ = std::move(packet);
    ++count_;
}
}
