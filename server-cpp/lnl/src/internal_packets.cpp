#include "internal_packets.hpp"
#include <algorithm>
#include <bit>
#include <stdexcept>
#include <type_traits>
namespace seamless::lnl::port {
namespace {
template<class T> T read(const Bytes& bytes, std::size_t offset) {
    std::make_unsigned_t<T> value{};
    for (std::size_t i=0; i<sizeof(T); ++i)
        value |= static_cast<std::make_unsigned_t<T>>(bytes[offset+i]) << (8*i);
    return std::bit_cast<T>(value);
}
template<class T> void write(Bytes& bytes, std::size_t offset, T value) {
    const auto bits = std::bit_cast<std::make_unsigned_t<T>>(value);
    for (std::size_t i=0; i<sizeof(T); ++i)
        bytes[offset+i] = static_cast<std::uint8_t>(bits >> (8*i));
}
}
// InternalPackets.cs:25
std::optional<std::int32_t> NetConnectRequestPacket::get_protocol_id(const NetPacket& packet) {
    if (packet.size < 5 || packet.size > packet.raw_data.size()) return {};
    return read<std::int32_t>(packet.raw_data,1);
}
// InternalPackets.cs:28
std::optional<NetConnectRequestPacket> NetConnectRequestPacket::from_data(const NetPacket& packet) {
    if (packet.size < header_size || packet.size > packet.raw_data.size()) return {};
    const auto number = packet.connection_number();
    if (number >= constants::connection_numbers) return {};
    const auto& bytes = packet.raw_data;
    const auto address_size = bytes[header_size-1];
    if ((address_size != 16 && address_size != 28) || packet.size-header_size < address_size) return {};
    auto start = bytes.data()+header_size;
    auto body = start+address_size;
    return NetConnectRequestPacket{read<std::int64_t>(bytes,5),number,read<std::int32_t>(bytes,13),
                                  Bytes(start,body),Bytes(body,bytes.data()+packet.size)};
}
// InternalPackets.cs:54
Packet NetConnectRequestPacket::make(View data, View address, std::int64_t time, std::int32_t id) {
    if (address.size()!=16 && address.size()!=28) throw std::invalid_argument("Invalid socket address size");
    if (data.size() > 65507-header_size-address.size()) throw std::length_error("Oversized connection request");
    auto packet = std::make_unique<NetPacket>(Property::connect_request,data.size()+address.size());
    auto& bytes = packet->raw_data;
    write(bytes,1,constants::protocol_id);
    write(bytes,5,time);
    write(bytes,13,id);
    bytes[header_size-1]=static_cast<std::uint8_t>(address.size());
    auto body = std::copy(address.begin(),address.end(),bytes.begin()+header_size);
    std::copy(data.begin(),data.end(),body);
    return packet;
}
// InternalPackets.cs:87
std::optional<NetConnectAcceptPacket> NetConnectAcceptPacket::from_data(const NetPacket& packet) {
    if (packet.size!=size || packet.raw_data.size()<size) return {};
    const auto& bytes=packet.raw_data;
    const auto number=bytes[9], reused=bytes[10];
    const auto peer_id=read<std::int32_t>(bytes,11);
    if (number>=constants::connection_numbers || reused>1 || peer_id<0) return {};
    return NetConnectAcceptPacket{read<std::int64_t>(bytes,1),number,peer_id,reused==1};
}
// InternalPackets.cs:112
Packet NetConnectAcceptPacket::make(std::int64_t time, unsigned number, std::int32_t local_id) {
    auto packet=std::make_unique<NetPacket>(Property::connect_accept,0);
    write(packet->raw_data,1,time);
    packet->raw_data[9]=static_cast<std::uint8_t>(number);
    write(packet->raw_data,11,local_id);
    return packet;
}
// InternalPackets.cs:121
Packet NetConnectAcceptPacket::make_network_changed(std::int64_t time,unsigned number,std::int32_t remote_id) {
    auto packet=std::make_unique<NetPacket>(Property::peer_not_found,size-1);
    write(packet->raw_data,1,time);
    packet->raw_data[9]=static_cast<std::uint8_t>(number);
    packet->raw_data[10]=1;
    write(packet->raw_data,11,remote_id);
    return packet;
}
}
