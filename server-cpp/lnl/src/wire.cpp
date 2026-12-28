#include "seamless/lnl/wire.hpp"
#include <array>
namespace seamless::lnl {
namespace {
std::uint64_t read_le(View bytes) {
    std::uint64_t value = 0;
    for (auto i = bytes.rbegin(); i != bytes.rend(); ++i)
        value = (value << 8) | *i;
    return value;
}
void write_le(std::span<std::uint8_t> bytes, std::uint64_t value) {
    for (auto &byte : bytes) {
        byte = static_cast<std::uint8_t>(value);
        value >>= 8;
    }
}
} // namespace
int sequence_distance(unsigned a, unsigned b) {
    return static_cast<int>((a - b + 16384u) & 32767u) - 16384;
}
std::optional<Header> inspect(View p, unsigned channels) {
    constexpr std::array sizes{1u, 4u, 4u, 4u, 3u, 11u, 18u, 15u, 9u, 1u,
                               1u, 1u, 1u, 1u, 1u, 1u,  1u,  1u,  1u};
    if (p.empty())
        return {};
    unsigned type = p[0] & 31u;
    if (type >= sizes.size() || p.size() < sizes[type])
        return {};
    bool fragment = (p[0] & 128u) != 0;
    if (type >= 1 && type <= 3 && (p[3] / 4u >= channels || p[2] >= 128))
        return {};
    if (fragment &&
        (type != 1 || p.size() <= 10 || read_le(p.subspan(6, 2)) >= read_le(p.subspan(8, 2))))
        return {};
    return Header{static_cast<Property>(type), (p[0] >> 5) & 3u, fragment};
}
std::optional<std::vector<View>> split_merged(View p) {
    if (p.empty() || p.size() > 65507)
        return {};
    std::vector<View> result;
    while (!p.empty()) {
        if (p.size() < 2)
            return {};
        auto size = read_le(p.first(2));
        p = p.subspan(2);
        if (!size || size > p.size())
            return {};
        result.push_back(p.first(size));
        p = p.subspan(size);
    }
    return result;
}
std::optional<Request> parse_request(View p) {
    auto h = inspect(p, 4);
    if (!h || h->property != Property::connect_request || read_le(p.subspan(1, 4)) != 13)
        return {};
    unsigned n = p[17];
    if ((n != 16 && n != 28) || p.size() < 18 + n)
        return {};
    auto id = static_cast<std::uint32_t>(read_le(p.subspan(13, 4)));
    if (id > INT32_MAX)
        return {};
    return Request{read_le(p.subspan(5, 8)), id, h->connection, p.subspan(18, n), p.subspan(18 + n)};
}
Bytes connect_accept(const Request &request, std::uint32_t local_id) {
    Bytes p(15);
    p[0] = 7;
    write_le(std::span(p).subspan(1, 8), request.time);
    p[9] = static_cast<std::uint8_t>(request.connection);
    write_le(std::span(p).subspan(11), local_id);
    return p;
}
AckWindow::Result AckWindow::receive(unsigned sequence, unsigned next_expected) {
    int distance = sequence_distance(sequence, start_);
    if (sequence >= 32768 || distance < 0 || distance >= 128 ||
        sequence_distance(sequence, next_expected) > 64)
        return Result::outside;
    while (distance-- >= 64) {
        bits_ &= ~(UINT64_C(1) << (start_ % 64));
        start_ = (start_ + 1) % 32768;
    }
    auto mask = UINT64_C(1) << (sequence % 64);
    if (bits_ & mask)
        return Result::duplicate;
    bits_ |= mask;
    return Result::fresh;
}
Bytes AckWindow::packet(unsigned channel_id, unsigned connection) const {
    // ReliableChannel allocates nine bitmap bytes for the 64-slot window.
    Bytes p(13);
    p[0] = static_cast<std::uint8_t>(3 | (connection << 5));
    write_le(std::span(p).subspan(1, 2), start_);
    p[3] = static_cast<std::uint8_t>(channel_id);
    write_le(std::span(p).subspan(4, 8), bits_);
    return p;
}
} // namespace seamless::lnl
