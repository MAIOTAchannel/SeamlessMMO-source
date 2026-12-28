#pragma once
#include <cstdint>
#include <optional>
#include <span>
#include <vector>

namespace seamless::lnl {
using Bytes = std::vector<std::uint8_t>;
using View = std::span<const std::uint8_t>;
enum class Property : std::uint8_t {
    unreliable,
    channeled,
    reliable_merged,
    ack,
    ping,
    pong,
    connect_request,
    connect_accept,
    disconnect,
    unconnected_message,
    mtu_check,
    mtu_ok,
    broadcast,
    merged,
    shutdown_ok,
    peer_not_found,
    invalid_protocol,
    nat_message,
    empty
};
struct Header {
    Property property;
    unsigned connection;
    bool fragmented;
};
std::optional<Header> inspect(View packet, unsigned channels);
int sequence_distance(unsigned a, unsigned b);
// Each returned span borrows the original datagram.
std::optional<std::vector<View>> split_merged(View contents);
struct Request {
    std::uint64_t time;
    std::uint32_t peer_id;
    unsigned connection;
    View address, data;
};
std::optional<Request> parse_request(View packet);
Bytes connect_accept(const Request &request, std::uint32_t local_id);
class AckWindow {
  public:
    enum class Result { fresh, duplicate, outside };
    Result receive(unsigned sequence, unsigned next_expected);
    Bytes packet(unsigned channel_id, unsigned connection) const;

  private:
    unsigned start_ = 0;
    std::uint64_t bits_ = 0;
};
} // namespace seamless::lnl
