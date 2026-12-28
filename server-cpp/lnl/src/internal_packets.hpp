#pragma once
#include "net_packet.hpp"
#include <optional>
namespace seamless::lnl::port {
struct NetConnectRequestPacket {
    static constexpr std::size_t header_size = 18;
    std::int64_t connection_time{};
    unsigned connection_number{};
    std::int32_t peer_id{};
    Bytes target_address, data;
    static std::optional<std::int32_t> get_protocol_id(const NetPacket&);
    static std::optional<NetConnectRequestPacket> from_data(const NetPacket&);
    static Packet make(View data, View address, std::int64_t time, std::int32_t local_id);
};
struct NetConnectAcceptPacket {
    static constexpr std::size_t size = 15;
    std::int64_t connection_time{};
    unsigned connection_number{};
    std::int32_t peer_id{};
    bool peer_network_changed{};
    static std::optional<NetConnectAcceptPacket> from_data(const NetPacket&);
    static Packet make(std::int64_t time, unsigned number, std::int32_t local_id);
    static Packet make_network_changed(std::int64_t time, unsigned number, std::int32_t remote_id);
};
}
