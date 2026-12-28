#include <seamless/netpacket/packet_processor.hpp>

namespace seamless::netpacket {

ReadResult NetPacketProcessor::read_packet(NetDataReader& reader) const {
    auto next = reader;
    std::uint64_t hash{};
    if (!next.get(hash)) {
        return ReadResult::truncated_hash;
    }
    auto found = handlers_.find(hash);
    if (found == handlers_.end()) {
        reader = next; // C# GetCallbackFromData reads the hash before reporting an unknown type.
        return ReadResult::unknown_hash;
    }
    if (!found->second(next)) {
        return ReadResult::invalid_payload;
    }
    reader = next;
    return ReadResult::ok;
}

ReadResult NetPacketProcessor::read_all_packets(NetDataReader& reader) const {
    while (reader.remaining() != 0) {
        auto result = read_packet(reader);
        if (result != ReadResult::ok) {
            return result;
        }
    }
    return ReadResult::ok;
}

} // namespace seamless::netpacket
