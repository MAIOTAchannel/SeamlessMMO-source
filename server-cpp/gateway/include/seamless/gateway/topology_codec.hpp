#pragma once
#include "topology_router.hpp"
#include <boost/json.hpp>
#include <charconv>
#include <cmath>
#include <limits>
#include <seamless/common/crypto.hpp>
#include <seamless/gateway/progress_json.hpp>

namespace seamless::gateway::ghost_codec {
// System.Text.Json uses shortest round-trip digits at the precision of the property.
template <class T> std::string json_number(T value) {
    if (!std::isfinite(value))
        throw std::invalid_argument("Non-finite ghost coordinate");
    char buf[48];
    auto [end, error] = std::to_chars(buf, buf + sizeof(buf), value, std::chars_format::scientific);
    if (error != std::errc{})
        throw std::invalid_argument("Invalid ghost coordinate");
    std::string digits(buf, end);
    auto marker = digits.find('e');
    auto exponent_text = std::string_view(digits).substr(marker + 1);
    if (exponent_text.starts_with('+'))
        exponent_text.remove_prefix(1);
    int exponent{};
    std::from_chars(exponent_text.data(), exponent_text.data() + exponent_text.size(), exponent);
    if (exponent < -4 || exponent >= std::numeric_limits<T>::max_digits10) {
        digits[marker] = 'E';
        return digits;
    }
    bool negative = digits.front() == '-';
    digits = digits.substr(negative, marker - negative);
    std::erase(digits, '.');
    if (exponent < 0)
        digits = "0." + std::string(static_cast<std::size_t>(-1 - exponent), '0') + digits;
    else {
        auto point = static_cast<std::size_t>(exponent) + 1;
        if (point < digits.size())
            digits.insert(point, 1, '.');
        else
            digits.resize(point, '0');
    }
    return negative ? "-" + digits : digits;
}
template <class Packet>
std::vector<std::uint8_t> encode(Packet packet, std::uint64_t generation, std::uint64_t sequence) {
    packet.stream_generation = generation;
    packet.stream_sequence = sequence;
    std::string json{"{"};
    Packet::visit_fields(packet, [&](const char *name, const auto &value) {
        if (json.size() > 1)
            json += ',';
        json += '"';
        json += name;
        json += "\":";
        using Field = std::remove_cvref_t<decltype(value)>;
        if constexpr (std::is_same_v<Field, std::string>)
            json += progress_json_string(value);
        else if constexpr (std::is_floating_point_v<Field>)
            json += json_number(value);
        else
            json += std::to_string(value);
        return true;
    });
    json += '}';
    return {json.begin(), json.end()};
}
template <class Packet> std::optional<Packet> decode(const GhostBusEnvelope &e) {
    try {
        auto doc =
            boost::json::parse(std::string_view(reinterpret_cast<const char *>(e.payload.data()), e.payload.size()));
        auto &obj = doc.as_object();
        Packet packet{};
        Packet::visit_fields(packet, [&](const char *name, auto &field) {
            if (auto value = obj.if_contains(name)) {
                using Field = std::remove_cvref_t<decltype(field)>;
                if constexpr (std::is_integral_v<Field>) {
                    if (!value->is_int64() && !value->is_uint64())
                        throw std::invalid_argument("Expected integer");
                } else if constexpr (std::is_same_v<Field, std::string>) {
                    if (value->is_null())
                        return true;
                }
                field = boost::json::value_to<Field>(*value);
            }
            return true;
        });
        if (packet.source_zone_id != e.source_zone_id || packet.source_zone_manager_id != e.source_zone_manager_id ||
            packet.source_zone_generation != e.source_zone_generation ||
            packet.stream_generation != e.stream_generation || packet.stream_sequence != e.stream_sequence)
            return {};
        return packet;
    } catch (const std::exception &) {
        return {};
    }
}
inline GhostBusEnvelope envelope(const GhostTopologyLease &s, const GhostTopologyLease &d, std::uint64_t g,
                                 std::uint64_t sequence, GhostEnvelopeKind kind, std::vector<std::uint8_t> data,
                                 common::AuthTime now) {
    std::string id = common::make_guid().value();
    std::erase(id, '-');
    return {id,
            kind,
            s.gateway_id,
            s.zone.zone_id,
            s.zone.zone_manager_id,
            s.zone.generation,
            s.fencing_token,
            d.zone.zone_id,
            d.zone.zone_manager_id,
            d.zone.generation,
            d.fencing_token,
            g,
            sequence,
            std::move(data),
            now,
            now + std::chrono::minutes(1)};
}
} // namespace seamless::gateway::ghost_codec
