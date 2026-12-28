#pragma once
#include "net_constants.hpp"
#include "seamless/lnl/wire.hpp"
#include "seamless/lnl/channel_three_policy.hpp"
#include <array>
#include <memory>
#include <mutex>
namespace seamless::lnl::port {
struct NetPacket {
    Bytes raw_data;
    std::size_t size;
    std::shared_ptr<void> user_data;
    std::unique_ptr<NetPacket> next;
    std::shared_ptr<void> completion_peer;
    Token completion_reservation;
    // NetPacket.cs:179
    explicit NetPacket(std::size_t size_);
    // NetPacket.cs:190
    NetPacket(Property prop, std::size_t payload);
    // NetPacket.cs:203
    static std::size_t header_size(Property prop);
    // NetPacket.cs:208
    std::size_t header_size() const { return header_size(property()); }
    // NetPacket.cs:214
    bool verify() const;
    static bool verify(View bytes);
    // NetPacket.cs:73
    Property property() const { return static_cast<Property>(raw_data.at(0) & 31); }
    // NetPacket.cs:73
    void property(Property p) { raw_data.at(0) = (raw_data[0] & 224) | static_cast<std::uint8_t>(p); }
    // NetPacket.cs:86
    unsigned connection_number() const { return (raw_data.at(0) >> 5) & 3; }
    // NetPacket.cs:86
    void connection_number(unsigned n) { raw_data.at(0) = static_cast<std::uint8_t>((raw_data[0]&159) | (n<<5)); }
    // NetPacket.cs:105
    bool is_fragmented() const { return (raw_data.at(0)&128) != 0; }
    // NetPacket.cs:110
    void mark_fragmented() { raw_data.at(0) |= 128; }
    // NetPacket.cs:116
    std::uint8_t channel_id() const { return raw_data.at(3); }
    // NetPacket.cs:116
    void channel_id(std::uint8_t n) { raw_data.at(3)=n; }
    // NetPacket.cs:96
    std::uint16_t sequence() const { return read16(1); }
    // NetPacket.cs:96
    void sequence(std::uint16_t n) { write16(1,n); }
    // NetPacket.cs:126
    std::uint16_t fragment_id() const { return read16(4); }
    // NetPacket.cs:126
    void fragment_id(std::uint16_t n) { write16(4,n); }
    // NetPacket.cs:136
    std::uint16_t fragment_part() const { return read16(6); }
    // NetPacket.cs:136
    void fragment_part(std::uint16_t n) { write16(6,n); }
    // NetPacket.cs:146
    std::uint16_t fragments_total() const { return read16(8); }
    // NetPacket.cs:146
    void fragments_total(std::uint16_t n) { write16(8,n); }
private:
    std::uint16_t read16(std::size_t i) const;
    void write16(std::size_t i, std::uint16_t n);
};
using Packet = std::unique_ptr<NetPacket>;
class NetPacketPool {
    mutable std::mutex mutex_;
    Packet head_;
    std::size_t count_{};
public:
    static constexpr std::size_t limit = 1000;
    std::size_t count() const;
    Packet get(std::size_t size);
    Packet with_property(Property prop, std::size_t payload = 0);
    Packet with_data(Property prop, View data);
    void recycle(Packet packet);
};
}
