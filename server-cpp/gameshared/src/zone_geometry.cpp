#include <seamless/gameshared/zone_geometry.hpp>
#include <algorithm>
#include <cmath>
#include <limits>

namespace seamless::gameshared {
std::optional<ZoneCoordinateFrame> ZoneCoordinateFrame::create(std::int32_t version, std::array<double, 3> origin) {
    if (version != current_protocol_version ||
        !std::ranges::all_of(origin, [](double component) { return std::isfinite(component); }))
        return std::nullopt;
    return ZoneCoordinateFrame{origin};
}

std::optional<std::array<float, 3>> ZoneCoordinateFrame::translate_to(
    const ZoneCoordinateFrame& target, std::array<float, 3> source) const {
    std::array<float, 3> result{};
    for (std::size_t i = 0; i < result.size(); ++i) {
        if (!std::isfinite(source[i])) return std::nullopt;
        const auto difference = origin[i] - target.origin[i];
        const auto coordinate = difference + static_cast<double>(source[i]);
        if (!std::isfinite(coordinate) || std::abs(coordinate) > std::numeric_limits<float>::max())
            return std::nullopt;
        result[i] = static_cast<float>(coordinate);
    }
    return result;
}

bool ZoneCoordinateFrame::operator==(const ZoneCoordinateFrame& other) const {
    for (std::size_t i = 0; i < origin.size(); ++i)
        if (origin[i] != other.origin[i] && !(std::isnan(origin[i]) && std::isnan(other.origin[i])))
            return false;
    return true;
}

BoundedEventChannelCapacityResult event_channel_capacity(std::int32_t placements, std::int32_t peers) {
    if (placements <= 0) return {std::nullopt, "maximumActivePlacements"};
    const auto assemblies = static_cast<std::int64_t>(placements) * peers;
    if (peers <= 0 || assemblies > std::numeric_limits<std::int32_t>::max())
        return {std::nullopt, "maximumCurrentPeers"};
    return {BoundedEventChannelCapacity{placements, peers, static_cast<std::int32_t>(assemblies),
        assemblies * BoundedEventChannelCapacity::assembly_reservation_bytes,
        static_cast<std::int64_t>(peers) * BoundedEventChannelCapacity::reorder_window_reservation_bytes}, {}};
}

bool valid_event_fragment_begin(std::uint16_t total, std::string_view payload, std::uint64_t allowed_packet_hash) {
    if (total == 0 || total > BoundedEventChannelCapacity::maximum_fragments ||
        payload.size() < sizeof(std::uint64_t)) return false;
    std::uint64_t hash = 0;
    for (std::size_t i = 0; i < sizeof(hash); ++i)
        hash |= static_cast<std::uint64_t>(static_cast<unsigned char>(payload[i])) << (i * 8);
    return hash == allowed_packet_hash;
}

bool valid_event_fragment_retain(std::uint16_t part, std::int32_t retained, std::int32_t length) {
    return part < BoundedEventChannelCapacity::maximum_fragments && retained >= 0 && length >= 0 &&
        retained <= BoundedEventChannelCapacity::maximum_serialized_bytes - length;
}

bool valid_event_fragment_completion(std::int32_t length) {
    return length >= 0 && length <= BoundedEventChannelCapacity::maximum_serialized_bytes;
}
}
