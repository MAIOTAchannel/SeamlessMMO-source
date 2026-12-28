#include <seamless/gateway/send.hpp>
#include <gtest/gtest.h>
#include <packets.hpp>

namespace seamless::gateway {
namespace {
class FrameSink final : public SendPort {
  public:
    std::vector<Frame> frames;
    bool enqueue(PeerKey peer, lnl::View bytes, unsigned channel, lnl::DeliveryMethod method) override {
        frames.push_back({peer, {bytes.begin(), bytes.end()}, channel, method});
        return true;
    }
    void flush() override {}
};

TEST(GatewayBindingBuffer, PendingDestinationClonesPayloadsAndFlushesWithNewNonce) {
    FrameSink sink;
    GatewaySession session;
    session.current_zone_binding_nonce = "source";
    auto disconnect = [](PeerKey) { FAIL() << "unexpected disconnect"; };
    lnl::Bytes bytes{1};
    ASSERT_TRUE(buffer_pending_zone_binding_payload(session, bytes, disconnect));
    bytes[0] = 2;
    ASSERT_TRUE(buffer_pending_zone_binding_payload(session, bytes, disconnect));
    EXPECT_EQ(session.pending_zone_binding_deadline_utc, minimum_utc);
    EXPECT_FALSE(acknowledge_binding(session, 2, "boot", "source", sink, [] {}));
    session.is_awaiting_zone_binding_acknowledgement = true;
    session.pending_zone_binding_zone_id = 2;
    session.pending_zone_binding_boot_lifecycle_id = "boot";
    session.pending_zone_binding_nonce = "destination";
    ASSERT_TRUE(acknowledge_binding(session, 2, "boot", "destination", sink, [] {}));
    ASSERT_EQ(sink.frames.size(), 2u);
    using Packet = netpacket::packets::NetworkPackets::Zone::ZoneFramePayloadPacket;
    for (std::size_t i = 0; i < sink.frames.size(); ++i) {
        netpacket::NetDataWriter expected;
        ASSERT_TRUE(netpacket::NetPacketProcessor::write(expected, Packet{"destination", {std::uint8_t(i + 1)}}));
        EXPECT_TRUE(std::ranges::equal(sink.frames[i].payload, expected.bytes()));
        EXPECT_EQ(sink.frames[i].channel, 0u);
        EXPECT_EQ(sink.frames[i].method, lnl::DeliveryMethod::reliable_ordered);
    }
    EXPECT_TRUE(session.pending_transfer_payloads.empty());
}

TEST(GatewayBindingBuffer, ForcedAndOrdinaryBufferShareByteLimit) {
    FrameSink sink;
    GatewaySession session;
    int disconnects = 0;
    auto disconnect = [&](PeerKey) { ++disconnects; };
    ASSERT_TRUE(buffer_pending_zone_binding_payload(session, lnl::Bytes(1024 * 1024), disconnect));
    EXPECT_FALSE(send_zone_payload(session, lnl::Bytes{1}, sink, disconnect));
    EXPECT_EQ(disconnects, 1);
    EXPECT_TRUE(session.pending_transfer_payloads.empty());
    EXPECT_TRUE(sink.frames.empty());
}
} // namespace
} // namespace seamless::gateway
