#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <gtest/gtest.h>
#include <packets.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/topology.hpp>

namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
using namespace netpacket::packets;
struct RecordingPort final : SendPort {
    std::vector<Frame> frames;
    bool enqueue(PeerKey peer, lnl::View bytes, unsigned channel, lnl::DeliveryMethod method) override {
        frames.push_back({peer, {bytes.begin(), bytes.end()}, channel, method});
        return true;
    }
    void flush() override {}
};
struct ManualClock final : Clock {
    common::AuthTime now{std::chrono::seconds(1'700'000'000)};
    std::chrono::steady_clock::time_point mono{};
    common::AuthTime utc() const override { return now; }
    std::chrono::steady_clock::time_point monotonic() const override { return mono; }
};

TEST(TopologyDirect, RemoveFollowsReusedZoneDictionarySlots) {
    RecordingPort sink;
    Ports p{sink};
    register_topology(p);
    auto add = [&](int id) {
        auto z = std::make_shared<ZoneConnection>();
        z->zone_id = id;
        z->peer = {SocketSide::zone, test_peer(id), static_cast<std::uint64_t>(id)};
        z->zone_name = z->zone_manager_id = "zone" + std::to_string(id);
        p.state.zones.publish_registration({"localhost", static_cast<std::uint16_t>(1000 + id)}, z);
        return z->peer;
    };
    auto from = add(1);
    auto second = add(2);
    auto third = add(3);
    auto fourth = add(4);
    p.state.zones.erase(second);
    p.state.zones.erase(third);
    auto fifth = add(5);
    auto sixth = add(6);
    netpacket::NetDataWriter writer;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, EntityGhostRemovePacket{}));
    ASSERT_EQ(p.receive({from, 1, lnl::DeliveryMethod::reliable_ordered}, writer.bytes()), netpacket::ReadResult::ok);
    ASSERT_EQ(sink.frames.size(), 3u);
    EXPECT_EQ(sink.frames[0].peer, sixth);
    EXPECT_EQ(sink.frames[1].peer, fifth);
    EXPECT_EQ(sink.frames[2].peer, fourth);
}

TEST(TopologyDirect, ZoneAdjacencyAndNonzeroOriginTranslationMatchCSharp) {
    RecordingPort sink;
    Ports p{sink};
    register_topology(p);
    p.start();
    auto add = [&](int id, std::string name, ZoneCoordinateFrame frame = {}) {
        auto z = std::make_shared<ZoneConnection>();
        z->zone_id = id;
        z->peer = {SocketSide::zone, test_peer(id), static_cast<std::uint64_t>(id)};
        z->zone_name = name;
        z->zone_manager_id = "mgr-" + std::to_string(id);
        z->coordinate_frame = frame;
        p.state.zones.publish_registration({"127.0.0.1", static_cast<std::uint16_t>(2000 + id)}, z);
        return z->peer;
    };
    auto z_default = add(1, "Zone_Default", {1e16, 20.0, 300.0});
    auto z_haunted = add(2, "Zone_HauntedVillage", {1e16 + 2.0, -10.0, 50.0});
    auto z_load2 = add(3, "Zone_Load2");
    auto z_load3 = add(4, "Zone_Load3");
    auto z_unknown = add(5, "Zone_UnknownCustom");
    auto z_west = add(6, "StarterTownWest");

    EntityGhostUpdatePacket update;
    update.entity_id = 8301;
    update.x = 0.125f;
    update.y = 4.0f;
    update.z = -3.0f;
    netpacket::NetDataWriter writer;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, update));
    ASSERT_EQ(p.receive({z_default, 1, lnl::DeliveryMethod::reliable_ordered}, writer.bytes()),
              netpacket::ReadResult::ok);

    // Zone_Default is adjacent to Zone_HauntedVillage and Zone_Load2, not Zone_Load3, Zone_UnknownCustom?
    // Note: Zone_Default has explicit adjacencies, so Zone_UnknownCustom is NOT in Zone_Default's set,
    // while Zone_UnknownCustom -> Zone_Default falls back to true.
    ASSERT_EQ(sink.frames.size(), 2u);
    EXPECT_EQ(sink.frames[0].peer, z_haunted);
    EXPECT_EQ(sink.frames[1].peer, z_load2);

    netpacket::NetPacketProcessor proc;
    EntityGhostUpdatePacket decoded{};
    bool got_haunted = false;
    proc.subscribe<EntityGhostUpdatePacket>([&](const auto &pkt) {
        decoded = pkt;
        got_haunted = true;
    });
    netpacket::NetDataReader r(sink.frames[0].payload);
    ASSERT_EQ(proc.read_all_packets(r), netpacket::ReadResult::ok);
    ASSERT_TRUE(got_haunted);
    EXPECT_EQ(decoded.coordinate_protocol_version, 1);
    EXPECT_EQ(decoded.origin_x, 1e16 + 2.0);
    EXPECT_EQ(decoded.origin_y, -10.0);
    EXPECT_EQ(decoded.origin_z, 50.0);
    EXPECT_FLOAT_EQ(decoded.x, -1.875f);
    EXPECT_FLOAT_EQ(decoded.y, 34.0f);
    EXPECT_FLOAT_EQ(decoded.z, 247.0f);

    // Unregistered zone falls back to relaying to all non-self non-isolated zones.
    sink.frames.clear();
    ASSERT_EQ(p.receive({z_unknown, 2, lnl::DeliveryMethod::reliable_ordered}, writer.bytes()),
              netpacket::ReadResult::ok);
    ASSERT_EQ(sink.frames.size(), 5u);
    for (const auto &f : sink.frames)
        EXPECT_NE(f.peer, z_unknown);
    (void)z_load3;
    (void)z_west;

    EXPECT_FALSE(named_starter_town_transfer_allowed(p, "StarterTown", "StarterTown"));
    EXPECT_FALSE(named_starter_town_transfer_allowed(p, "StarterTownWest", "StarterTownEast"));
    EXPECT_TRUE(named_starter_town_transfer_allowed(p, "StarterTown", "StarterTownWest"));
    EXPECT_TRUE(named_starter_town_transfer_allowed(p, "Zone_Default", "Zone_Default"));
    p.stop();
}

TEST(TopologyDirect, RegisteredHandlersAcceptAssignedSocketsAndChannelsAndRejectForgedBinding) {
    RecordingPort sink;
    Ports p{sink};
    register_topology(p);
    p.start();
    auto z = std::make_shared<ZoneConnection>();
    z->zone_id = 1;
    z->peer = {SocketSide::zone, test_peer(1), 1};
    z->zone_name = z->zone_manager_id = "Zone_Unknown";
    p.state.zones.publish_registration({"127.0.0.1", 9101}, z);

    auto s = std::make_shared<GatewaySession>();
    s->session_id = "s1";
    s->client_peer = {SocketSide::client, test_peer(2), 1};
    s->zone_peer = z->peer;
    s->current_zone_binding_nonce = "nonce";
    p.state.sessions.publish_session(s);

    auto send_pkt = [&](PeerKey peer, unsigned ch, const auto &pkt) {
        netpacket::NetDataWriter w;
        ASSERT_TRUE(netpacket::NetPacketProcessor::write(w, pkt));
        EXPECT_EQ(p.receive({peer, ch, lnl::DeliveryMethod::reliable_ordered}, w.bytes()),
                  netpacket::ReadResult::ok);
    };
    for (auto [peer, ch] : {std::pair{s->client_peer, 1U}, std::pair{z->peer, 1U}, std::pair{z->peer, 2U}}) {
        send_pkt(peer, ch, EntityGhostUpdatePacket{});
        send_pkt(peer, ch, EntityGhostRemovePacket{});
        send_pkt(peer, ch, TargetedPacket{s->session_id, 0, {1}});
        send_pkt(peer, ch, TargetedMovementSnapshotPacket{s->session_id, 0, 1, {2}});
    }
    // Forged ZoneTransferredPacket inside TargetedPacket must be dropped.
    sink.frames.clear();
    netpacket::NetDataWriter forged;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(forged, NetworkPackets::Zone::ZoneTransferredPacket{}));
    send_pkt(z->peer, 1U, TargetedPacket{s->session_id, 0, {forged.bytes().begin(), forged.bytes().end()}});
    EXPECT_TRUE(sink.frames.empty());
    p.stop();
}

TEST(TopologyDirect, TargetedForwardPollThrottleMatches20MsAndFullBatchReopen) {
    RecordingPort sink;
    ManualClock clock;
    Ports p{sink, {}, &clock};
    register_topology(p);
    struct MockConsumer final : ITargetedForwardConsumer {
        int next_return{1};
        int calls{0};
        int drain(int, common::AuthTime, const Sink &, const Sink &) override {
            ++calls;
            return next_return;
        }
    };
    auto consumer = std::make_shared<MockConsumer>();
    p.stores = make_in_memory_stores();
    p.stores->targeted_forward_consumer = consumer;
    p.start();

    p.run(Stage::targeted);
    EXPECT_EQ(consumer->calls, 1);
    clock.now += 19ms;
    p.run(Stage::targeted);
    EXPECT_EQ(consumer->calls, 1);
    clock.now += 1ms;
    consumer->next_return = 128;
    p.run(Stage::targeted);
    EXPECT_EQ(consumer->calls, 2);
    // Full batch (128) resets next poll to minimum_utc so next tick runs immediately.
    clock.now += 1ms;
    consumer->next_return = 1;
    p.run(Stage::targeted);
    EXPECT_EQ(consumer->calls, 3);
    // Partial batch keeps 20ms idle backoff.
    clock.now += 19ms;
    p.run(Stage::targeted);
    EXPECT_EQ(consumer->calls, 3);
    clock.now += 1ms;
    p.run(Stage::targeted);
    EXPECT_EQ(consumer->calls, 4);
    // Without messages the interval grows, but never past 90 ms, and one message resets it.
    consumer->next_return = 0;
    auto wait = [&] {
        const auto calls = consumer->calls;
        int milliseconds = 0;
        while (consumer->calls == calls) {
            clock.now += 1ms;
            ++milliseconds;
            p.run(Stage::targeted);
        }
        return milliseconds;
    };
    for (int elapsed = wait(); elapsed < 200; elapsed += wait())
        ASSERT_EQ(consumer->calls >= 5, true);
    int longest = 0;
    for (int i = 0; i < 20; ++i)
        longest = std::max(longest, wait());
    EXPECT_EQ(longest, 90);
    consumer->next_return = 1;
    EXPECT_EQ(wait(), 90);
    EXPECT_EQ(wait(), 20);
    p.stop();
}
TEST(TopologyDirect, SeveralMovesInOneSnapshotAreRelayedUntouchedAndCountedAsMovement) {
    RecordingPort sink;
    Ports p{sink};
    register_topology(p);
    p.start();
    auto z = std::make_shared<ZoneConnection>();
    z->zone_id = 1;
    z->peer = {SocketSide::zone, test_peer(1), 1};
    z->zone_name = z->zone_manager_id = "Zone_Unknown";
    p.state.zones.publish_registration({"127.0.0.1", 9101}, z);
    auto s = std::make_shared<GatewaySession>();
    s->session_id = "s1";
    s->client_peer = {SocketSide::client, test_peer(2), 1};
    s->zone_peer = z->peer;
    s->current_zone_binding_nonce = "nonce";
    p.state.sessions.publish_session(s);
    netpacket::NetDataWriter moves;
    for (int id = 1; id <= 23; ++id) { // The largest batch a Zone sends.
        NetworkPackets::Movement::MoveUpdatePacket move;
        move.entity_id = id;
        move.position_x = static_cast<float>(id);
        ASSERT_TRUE(netpacket::NetPacketProcessor::write(moves, move));
    }
    const std::vector<std::uint8_t> payload(moves.bytes().begin(), moves.bytes().end());
    EXPECT_LE(payload.size(), 944u);
    netpacket::NetDataWriter packet, expected;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(packet, TargetedMovementSnapshotPacket{"s1", 0, 1, payload}));
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(
        expected, NetworkPackets::Zone::ZoneFramePayloadPacket{"nonce", payload}));
    for (int i = 0; i < 2; ++i) // The second frame reuses the buffer of the first.
        p.receive({z->peer, 2, lnl::DeliveryMethod::sequenced}, packet.bytes());
    ASSERT_EQ(sink.frames.size(), 2u);
    for (const auto &frame : sink.frames) {
        EXPECT_EQ(frame.peer, s->client_peer);
        EXPECT_EQ(frame.channel, 2u);
        EXPECT_EQ(frame.method, lnl::DeliveryMethod::sequenced);
        EXPECT_TRUE(std::ranges::equal(frame.payload, expected.bytes()));
    }
    GatewayMetrics metrics;
    metrics.send_outcome(SocketSide::client, 2, sink.frames[0].payload, true);
    const auto text = metrics.render();
    EXPECT_NE(text.find("category=\"movement\""), std::string::npos) << text;
    p.stop();
}
} // namespace
} // namespace seamless::gateway
