#include <seamless/gateway/send.hpp>
#include <seamless/common/crypto.hpp>
#include <packets.hpp>

namespace seamless::gateway {
namespace {
using namespace netpacket::packets::NetworkPackets::Zone;
template <class Packet> bool emit(SendPort &port, PeerKey peer, unsigned channel, const Packet &packet) {
    netpacket::NetDataWriter writer;
    write_packet_or_throw(writer, packet);
    if (channel == 1) return port.enqueue_control(peer, writer.bytes());
    return port.enqueue(peer, writer.bytes(), channel, lnl::DeliveryMethod::reliable_ordered);
}
void reset_pending(GatewaySession &s) {
    s.is_awaiting_zone_binding_acknowledgement = false;
    s.pending_zone_binding_zone_id = -1;
    s.pending_zone_binding_boot_lifecycle_id.clear();
    s.pending_zone_binding_nonce.clear();
    s.pending_zone_binding_deadline_utc = minimum_utc;
}
void fail(GatewaySession &s, const std::function<void(PeerKey)> &disconnect) {
    reset_pending(s);
    s.current_zone_binding_nonce.clear();
    s.pending_transfer_payloads.clear();
    disconnect(s.client_peer);
}
} // namespace
lnl::View encode_zone_frame(std::string_view binding_nonce, lnl::View payload) {
    thread_local netpacket::NetDataWriter writer;
    writer.clear();
    writer.put(ZoneFramePayloadPacket::type_hash);
    if (!writer.put(binding_nonce) || !writer.put_bytes_with_length(payload))
        throw PacketSerializationError(ZoneFramePayloadPacket::type_name);
    return writer.bytes();
}
bool send_binding(GatewaySession &s, const ZoneConnection &z, Entropy &entropy, Clock &clock,
                  SendPort &port) {
    std::array<std::byte, 32> bytes{};
    entropy.fill(bytes);
    std::string nonce;
    constexpr char hex[] = "0123456789ABCDEF";
    for (auto byte : bytes) {
        auto n = std::to_integer<unsigned>(byte);
        nonce += hex[n >> 4];
        nonce += hex[n & 15];
    }
    if (!emit(port, s.client_peer, 1,
              ZoneTransferredPacket{z.zone_id, z.boot_lifecycle_id, nonce, 1, z.coordinate_frame.origin_x,
                                    z.coordinate_frame.origin_y, z.coordinate_frame.origin_z}))
        return false;
    s.is_awaiting_zone_binding_acknowledgement = true;
    s.pending_zone_binding_zone_id = z.zone_id;
    s.pending_zone_binding_boot_lifecycle_id = z.boot_lifecycle_id;
    s.pending_zone_binding_nonce = std::move(nonce);
    s.pending_zone_binding_deadline_utc = clock.utc() + std::chrono::seconds(5);
    return true;
}
bool send_zone_payload(GatewaySession &s, lnl::View data, SendPort &port,
                       const std::function<void(PeerKey)> &disconnect) {
    if (!s.is_awaiting_zone_binding_acknowledgement && !dotnet_is_null_or_whitespace(s.current_zone_binding_nonce))
        return port.enqueue(s.client_peer, encode_zone_frame(s.current_zone_binding_nonce, data), 0,
                            lnl::DeliveryMethod::reliable_ordered);
    return buffer_pending_zone_binding_payload(s, data, disconnect);
}
bool buffer_pending_zone_binding_payload(GatewaySession &s, lnl::View data,
                                         const std::function<void(PeerKey)> &disconnect) {
    std::size_t bytes = 0;
    for (auto &p : s.pending_transfer_payloads)
        bytes += p.size();
    if (s.pending_transfer_payloads.size() >= 128 || bytes > 1024 * 1024 || data.size() > 1024 * 1024 - bytes) {
        fail(s, disconnect);
        return false;
    }
    s.pending_transfer_payloads.emplace_back(data.begin(), data.end());
    return true;
}
bool acknowledge_binding(GatewaySession &s, int zone, std::string_view boot, std::string_view nonce,
                         SendPort &port, const std::function<void()> &send_permit) {
    if (!s.is_awaiting_zone_binding_acknowledgement || s.pending_zone_binding_zone_id != zone ||
        s.pending_zone_binding_boot_lifecycle_id != boot ||
        !common::fixed_time_equal(s.pending_zone_binding_nonce, nonce))
        return false;
    s.is_awaiting_zone_binding_acknowledgement = false;
    s.current_zone_binding_nonce = s.pending_zone_binding_nonce;
    send_permit();
    for (auto &p : s.pending_transfer_payloads)
        port.enqueue(s.client_peer, encode_zone_frame(s.current_zone_binding_nonce, p), 0,
                     lnl::DeliveryMethod::reliable_ordered);
    s.pending_transfer_payloads.clear();
    reset_pending(s);
    return true;
}
void expire_binding(GatewaySession &s, common::AuthTime now, const std::function<void(PeerKey)> &disconnect) {
    if (s.is_awaiting_zone_binding_acknowledgement && now >= s.pending_zone_binding_deadline_utc)
        fail(s, disconnect);
}
} // namespace seamless::gateway
