#include "net_packet.hpp"
#include <stdexcept>
namespace seamless::lnl::port {
// NetPacket.cs:35
constexpr std::array<std::size_t,19> header_sizes{1,4,4,4,3,11,18,15,9,1,1,1,1,1,1,1,1,1,1};
// NetPacket.cs:179
NetPacket::NetPacket(std::size_t length) : raw_data(length), size(length) {}
// NetPacket.cs:190
NetPacket::NetPacket(Property p, std::size_t payload) : NetPacket(payload + header_size(p)) {
    if (size < payload) throw std::length_error("packet size");
    property(p);
}
// NetPacket.cs:203
std::size_t NetPacket::header_size(Property p) { return header_sizes.at(static_cast<unsigned>(p)); }
// NetPacket.cs:214
bool NetPacket::verify() const {
    return size<=raw_data.size() && verify(View(raw_data).first(size));
}
bool NetPacket::verify(View bytes) {
    if(bytes.empty()) return false;
    auto p=static_cast<unsigned>(bytes.front() & 31);
    if (p >= header_sizes.size()) return false;
    auto header = header_sizes[p];
    return bytes.size() >= header && (!(bytes.front() & 128) || bytes.size() >= header + constants::fragment_header);
}
std::uint16_t NetPacket::read16(std::size_t i) const {
    return static_cast<std::uint16_t>(raw_data.at(i) | (unsigned(raw_data.at(i+1)) << 8));
}
void NetPacket::write16(std::size_t i, std::uint16_t n) {
    raw_data.at(i) = static_cast<std::uint8_t>(n);
    raw_data.at(i+1) = static_cast<std::uint8_t>(n >> 8);
}
}
