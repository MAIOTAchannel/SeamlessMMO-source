#pragma once

#include <seamless/netpacket/net_data.hpp>

#include <functional>
#include <unordered_map>

namespace seamless::netpacket {

// NetPacketProcessor hashes .NET chars, which are UTF-16 code units.
constexpr std::uint64_t packet_hash(std::u16string_view type_name) {
    std::uint64_t hash = 14695981039346656037ULL;
    for (const auto unit : type_name) {
        hash = (hash ^ unit) * 1099511628211ULL;
    }
    return hash;
}

template<class T>
bool serialize(NetDataWriter& writer, const T& packet) {
    NetDataWriter fields;
    if (!T::visit_fields(packet, [&](auto, const auto& value) { return fields.put(value); })) {
        return false;
    }
    writer.put_raw(fields.bytes());
    return true;
}

template<class T>
bool deserialize(NetDataReader& reader, T& packet) {
    NetDataReader next = reader;
    T decoded{};
    if (!T::visit_fields(decoded, [&](auto, auto& value) { return next.get(value); })) {
        return false;
    }
    packet = std::move(decoded);
    reader = next;
    return true;
}

enum class ReadResult { ok, truncated_hash, unknown_hash, invalid_payload };

class NetPacketProcessor {
public:
    template<class T, class Handler>
    void subscribe(Handler handler) {
        handlers_[T::type_hash] = [handler = std::move(handler)](NetDataReader& reader) mutable {
            T packet;
            if (!deserialize(reader, packet)) {
                return false;
            }
            std::invoke(handler, std::as_const(packet));
            return true;
        };
    }

    template<class T>
    static bool write(NetDataWriter& writer, const T& packet) {
        NetDataWriter frame;
        frame.put(T::type_hash);
        if (!T::visit_fields(packet, [&](auto, const auto& value) { return frame.put(value); })) {
            return false;
        }
        writer.put_raw(frame.bytes());
        return true;
    }

    ReadResult read_packet(NetDataReader& reader) const;
    ReadResult read_all_packets(NetDataReader& reader) const;

private:
    std::unordered_map<std::uint64_t, std::function<bool(NetDataReader&)>> handlers_;
};

} // namespace seamless::netpacket
