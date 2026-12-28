#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/zone/event_channel.hpp>
#include <gtest/gtest.h>
#include <seamless/netpacket/packet_processor.hpp>
#include <string>

namespace {
using namespace seamless;
std::string activation(std::optional<int> mtu, bool prepared, bool activated) {
    std::string calls;
    const bool result = zone::activate_event_peer(test_peer(18),
        [&](lnl::NetPeer peer) { EXPECT_EQ(peer, test_peer(18)); calls += "M"; return mtu; },
        [&](auto) { calls += "P"; return prepared; },
        [&](auto) { calls += "A"; return activated; },
        [&](auto) { calls += "I"; },
        [&](auto) { calls += "X"; });
    return calls + (result ? "+" : "-");
}
TEST(ZoneEventActivation, RequiresExactEffectiveMtuBeforePrepare) {
    EXPECT_EQ(activation(1023, true, true), "M-");
    EXPECT_EQ(activation(1025, true, true), "M-");
    EXPECT_EQ(activation(std::nullopt, true, true), "M-");
    EXPECT_EQ(activation(1024, true, true), "MPA+");
}
TEST(ZoneEventActivation, InvalidatesAndPurgesOnlyAfterFailedActivation) {
    EXPECT_EQ(activation(1024, false, true), "MP-");
    EXPECT_EQ(activation(1024, true, false), "MPAIX-");
}
}
namespace {
using namespace seamless;
TEST(ZoneEventCapacity, RequiresPositiveEnvironmentAndExactSerializedCapacity) {
    for (std::optional<std::string_view> invalid : {std::optional<std::string_view>{}, {""}, {"0"}, {"invalid"}}) {
        EXPECT_THROW(zone::resolve_event_capacity(invalid, "2", 0), std::invalid_argument);
        EXPECT_THROW(zone::resolve_event_capacity("2", invalid, 0), std::invalid_argument);
    }
    EXPECT_THROW(zone::resolve_event_capacity("2147483647", "2", 0), std::invalid_argument);
    for (int mismatch : {1, -1}) EXPECT_THROW(zone::resolve_event_capacity("2", "2", mismatch), std::invalid_argument);
    for (int match : {0, 2}) {
        auto capacity = zone::resolve_event_capacity("2", "2", match);
        EXPECT_EQ(capacity.maximum_active_placements, 2);
        EXPECT_EQ(capacity.maximum_current_peers, 2);
        EXPECT_EQ(capacity.maximum_assembly_bytes, 4LL * capacity.assembly_reservation_bytes);
    }
}
TEST(ZoneEventIngress, OnlyTerminalOnCurrentReliableOrderedPeerIsDispatched) {
    using namespace netpacket;
    NetDataWriter writer;
    ASSERT_TRUE(NetPacketProcessor::write(writer, packets::ZoneProgressEventTerminal2Packet{}));
    lnl::Event e{lnl::EventType::received, test_peer(42), {writer.bytes().begin(), writer.bytes().end()}, 3,
                 lnl::DeliveryMethod::reliable_ordered};
    unsigned calls{};
    auto record = [&](auto peer, const auto&) { EXPECT_EQ(peer, test_peer(42)); ++calls; };
    EXPECT_TRUE(zone::receive_zone_event(e, true, record));
    EXPECT_FALSE(zone::receive_zone_event(e, false, record));
    e.method = lnl::DeliveryMethod::sequenced;
    EXPECT_FALSE(zone::receive_zone_event(e, true, record));
    e.method = lnl::DeliveryMethod::reliable_ordered;
    e.channel = 0;
    EXPECT_FALSE(zone::receive_zone_event(e, true, record));
    e.channel = 3;
    e.data[0] ^= 1;
    EXPECT_FALSE(zone::receive_zone_event(e, true, record));
    EXPECT_EQ(calls, 1u);
}
}

