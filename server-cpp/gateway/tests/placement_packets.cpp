#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/ports.hpp>
#include <packets.hpp>
#include <seamless/gateway/transport.hpp>
#include <seamless/gateway/recovery_connections.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
namespace {
using namespace netpacket::packets;
class PlacementPackets : public testing::Test {
protected:
    struct Sink final : SendPort {
        std::vector<Frame> frames;
        bool enqueue(PeerKey peer,lnl::View bytes,unsigned channel,lnl::DeliveryMethod method) override {
            frames.push_back({peer,{bytes.begin(),bytes.end()},channel,method});
            return true;
        }
        void flush() override {}
    } sink;
    Options config;
    Ports ports{sink,config};
    PeerKey source{SocketSide::zone,test_peer(1),1}, target{SocketSide::zone,test_peer(2),2};
    void SetUp() override { register_placement(ports); }
    template<class Packet>
    void receive(PeerKey peer,const Packet &packet) {
        netpacket::NetDataWriter writer;
        ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer,packet));
        ASSERT_EQ(ports.receive({peer,1,lnl::DeliveryMethod::reliable_ordered},writer.bytes()),netpacket::ReadResult::ok);
    }
    std::shared_ptr<ZoneConnection> add(PeerKey peer,std::string name,ZoneCoordinateFrame frame) {
        auto z = std::make_shared<ZoneConnection>();
        z->peer = peer;
        z->zone_id = static_cast<int>(peer.incarnation);
        z->zone_name = z->zone_manager_id = name;
        z->coordinate_frame = frame;
        ports.state.zones.publish_registration({"127.0.0.1",static_cast<std::uint16_t>(1024+z->zone_id)},z);
        return z;
    }
};
// ZoneRegistrationWireContractTests.cs. The serializer follows declaration order.
TEST(PlacementWire, RegistrationVersionsKeepTheirExactLayouts) {
    auto layout = []<class P>(P packet) {
        std::vector<std::string> fields;
        P::visit_fields(packet, [&](const char *name, const auto &value) {
            using T = std::remove_cvref_t<decltype(value)>;
            std::string type;
            if constexpr (std::is_same_v<T,std::string>) type = "string";
            else if constexpr (std::is_same_v<T,std::int32_t>) type = "int";
            else if constexpr (std::is_same_v<T,std::int64_t>) type = "long";
            else if constexpr (std::is_same_v<T,bool>) type = "bool";
            else if constexpr (std::is_same_v<T,double>) type = "double";
            fields.emplace_back(std::string(name) + " " + type);
            return true;
        });
        return fields;
    };
    using Fields = std::vector<std::string>;
    Fields v1{"ServerSecret string","ZoneName string","ZoneId int","ZoneManagerId string",
              "BootLifecycleId string","IsAdventureMode bool"};
    Fields v2{"ProtocolVersion int","ServerSecret string","ZoneName string","ZoneId int","ZoneManagerId string","ZoneGeneration long"};
    auto v3 = v2;
    v3.insert(v3.end(), {"BootLifecycleId string","IsAdventureMode bool"});
    auto v4 = v3;
    v4.insert(v4.end(), {"CoordinateProtocolVersion int","OriginX double","OriginY double","OriginZ double"});
    EXPECT_EQ(layout(ZoneRegisterPacket{}),v1);
    EXPECT_EQ(layout(ZoneRegister2Packet{}),v2);
    EXPECT_EQ(layout(ZoneRegister3Packet{}),v3);
    EXPECT_EQ(layout(ZoneRegister4Packet{}),v4);
    ZoneRegister4Packet four;
    four = {4, "secret", "forest", 7, "00000000-0000-0000-0000-000000000001", 9,
            "00000000-0000-0000-0000-000000000002", true, 2, 12345.6789, -9876.5432, 0.125};
    netpacket::NetDataWriter wire;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(wire, four));
    bool decoded = false;
    netpacket::NetPacketProcessor processor;
    processor.subscribe<ZoneRegister4Packet>([&](const auto &out) {
        EXPECT_EQ(out.protocol_version, 4);
        EXPECT_EQ(out.server_secret, "secret");
        EXPECT_EQ(out.zone_name, "forest");
        EXPECT_EQ(out.zone_id, 7);
        EXPECT_EQ(out.zone_manager_id, four.zone_manager_id);
        EXPECT_EQ(out.zone_generation, 9);
        EXPECT_EQ(out.boot_lifecycle_id, four.boot_lifecycle_id);
        EXPECT_TRUE(out.is_adventure_mode);
        EXPECT_EQ(out.coordinate_protocol_version, 2);
        EXPECT_EQ(out.origin_x, 12345.6789);
        EXPECT_EQ(out.origin_y, -9876.5432);
        EXPECT_EQ(out.origin_z, 0.125);
        decoded = true;
    });
    netpacket::NetDataReader reader(wire.bytes());
    EXPECT_EQ(processor.read_all_packets(reader), netpacket::ReadResult::ok);
    EXPECT_TRUE(decoded);
}
TEST(PlacementUdp, DiscoveredTopologyEndpointReceivesHelloAndRegistrationAck) {
    using namespace std::chrono_literals;
    Options options;
    options.server_secret = "test-server-secret";
    Transport transport("test-connection-key");
    Ports ports(transport, options);
    transport.bind(ports);
    bool acknowledged = false;
    int hellos = 0;
    register_placement(ports, [](Ports &, std::int32_t id, std::string_view manager, std::string_view name, std::int64_t generation) {
        return id == 40 && manager == "manager" && name == "AdventureTrail" && generation == 7;
    });
    lnl::Settings settings;
    settings.channels_count = 4;
    lnl::NetManager zone(settings);
    ASSERT_TRUE(zone.start(0));
    transport.start(0, 0);
    ports.start();
    // Equivalent to one actual GetRuntimeZoneTopology row. The production topology subscription owns discovery.
    ensure_recovery_connection(ports,"manager","AdventureTrail",{"127.0.0.1",zone.local_port()});
    auto deadline = std::chrono::steady_clock::now() + 3s;
    while (!acknowledged && std::chrono::steady_clock::now() < deadline) {
        transport.poll(SocketSide::zone, ports);
        transport.flush();
        zone.poll_events([&](const lnl::Event &event) {
            if (event.type == lnl::EventType::request) zone.accept_if_key(event,"test-connection-key");
            if (event.type != lnl::EventType::received) return;
            EXPECT_EQ(event.channel,1u);
            EXPECT_EQ(event.method,lnl::DeliveryMethod::reliable_ordered);
            netpacket::NetPacketProcessor processor;
            processor.subscribe<GatewayHelloPacket>([&](const GatewayHelloPacket &hello) {
                ++hellos;
                EXPECT_EQ(hello.server_secret,options.server_secret);
                ZoneRegister4Packet registration;
                registration.protocol_version = 4;
                registration.server_secret = hello.server_secret;
                registration.zone_id = 40;
                registration.zone_manager_id = "manager";
                registration.zone_name = "AdventureTrail";
                registration.zone_generation = 7;
                registration.boot_lifecycle_id = "00000000000000000000000000000001";
                registration.coordinate_protocol_version = 1;
                netpacket::NetDataWriter writer;
                ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer,registration));
                EXPECT_TRUE(zone.send(event.peer,writer.bytes(),1,lnl::DeliveryMethod::reliable_ordered));
            });
            processor.subscribe<ZoneRegisterAckPacket>([&](const ZoneRegisterAckPacket &ack) {
                EXPECT_EQ(ack.zone_id,40);
                EXPECT_TRUE(ack.accepted) << ack.reason;
                acknowledged = ack.accepted;
            });
            netpacket::NetDataReader reader(event.data);
            EXPECT_EQ(processor.read_all_packets(reader),netpacket::ReadResult::ok);
        });
        zone.trigger_update();
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(hellos,1);
    EXPECT_TRUE(acknowledged);
    ASSERT_TRUE(ports.state.zones.find_by_manager("manager"));
    ports.stop();
    transport.stop();
    zone.stop();
}
TEST_F(PlacementPackets, LargeOriginsPreserveNpcLocalFractionAndVelocity) {
    add(source,"source",{1e16,1e16+2,-1e16});
    add(target,"target",{1e16+2,1e16,-1e16-2});
    NpcTransferPacket p;
    p.target_zone_name = "target";
    p.spawn_x = p.spawn_y = p.spawn_z = .125f;
    p.velocity_x = 17;
    p.entity_type = "test";
    receive(source,p);
    ASSERT_EQ(sink.frames.size(),1u);
    EXPECT_EQ(sink.frames[0].peer,target);
    netpacket::NetPacketProcessor decoder;
    bool decoded = false;
    decoder.subscribe<NpcTransferPacket>([&](const auto &out){
        EXPECT_EQ(out.spawn_x,-1.875f);
        EXPECT_EQ(out.spawn_y,2.125f);
        EXPECT_EQ(out.spawn_z,2.125f);
        EXPECT_EQ(out.velocity_x,17);
        EXPECT_EQ(out.entity_type,"test");
        decoded = true;
    });
    netpacket::NetDataReader reader(sink.frames[0].payload);
    EXPECT_EQ(decoder.read_all_packets(reader),netpacket::ReadResult::ok);
    EXPECT_TRUE(decoded);
}
TEST_F(PlacementPackets, CancelPrewarmRequiresAuthoritativePeerAndInvalidatesFence) {
    GatewaySession value;
    value.session_id = "s";
    value.zone_peer = source;
    value.prewarm_zone_peer = target;
    auto *session = ports.state.sessions.insert(value);
    ports.state.routes.queries["s"] = {20,4};
    receive(target,ZonePrewarmCancelPacket{"s"});
    EXPECT_TRUE(session->prewarm_zone_peer);
    receive(source,ZonePrewarmCancelPacket{"s"});
    EXPECT_FALSE(session->prewarm_zone_peer);
    EXPECT_EQ(session->last_zone_query_version,5);
    EXPECT_EQ(ports.state.routes.queries.at("s").query_version,5);
    ASSERT_EQ(sink.frames.size(),1u);
    EXPECT_EQ(sink.frames[0].peer,target);
}
TEST_F(PlacementPackets, RemoteRegisterV1RejectsBeforeDisconnect) {
    bool disconnected = false;
    ports.disconnect = [&](PeerKey peer) {
        EXPECT_EQ(peer,source);
        EXPECT_EQ(sink.frames.size(),1u);
        disconnected = true;
        return true;
    };
    ZoneRegisterPacket p;
    p.zone_id = 17;
    ports.state.sends.begin();
    receive(source,p);
    EXPECT_TRUE(disconnected);
    ports.state.sends.abort();
    ASSERT_EQ(sink.frames.size(),1u);
    netpacket::NetPacketProcessor reader;
    bool decoded = false;
    reader.subscribe<ZoneRegisterAckPacket>([&](const auto &ack) {
        EXPECT_EQ(ack.zone_id,17);
        EXPECT_FALSE(ack.accepted);
        EXPECT_EQ(ack.reason,"ZoneRegister3 or newer is required for remote progress.");
        decoded = true;
    });
    netpacket::NetDataReader bytes(sink.frames.front().payload);
    EXPECT_EQ(reader.read_all_packets(bytes),netpacket::ReadResult::ok);
    EXPECT_TRUE(decoded);
}
TEST_F(PlacementPackets, RegistrationChecksIdentityBeforeCoordinatesAndAuthority) {
    auto check = [&](const auto &packet, std::string_view reason) {
        sink.frames.clear();
        bool disconnected = false;
        ports.disconnect = [&](PeerKey peer) { disconnected = true; return peer == source; };
        receive(source, packet);
        ASSERT_TRUE(disconnected);
        ASSERT_EQ(sink.frames.size(), 1u);
        bool decoded = false;
        netpacket::NetPacketProcessor processor;
        processor.subscribe<ZoneRegisterAckPacket>([&](const auto &ack) {
            EXPECT_FALSE(ack.accepted);
            EXPECT_EQ(ack.reason, reason);
            decoded = true;
        });
        netpacket::NetDataReader bytes(sink.frames.front().payload);
        EXPECT_EQ(processor.read_all_packets(bytes), netpacket::ReadResult::ok);
        EXPECT_TRUE(decoded);
    };
    ZoneRegister2Packet v2;
    v2.server_secret = config.server_secret;
    v2.protocol_version = 2;
    v2.zone_generation = 1;
    check(v2, "Boot lifecycle identity is required.");
    ZoneRegister3Packet v3;
    v3.server_secret = config.server_secret;
    v3.protocol_version = 3;
    check(v3, "ZoneRegister3 requires a canonical boot lifecycle id.");
    ZoneRegister4Packet v4;
    v4.server_secret = config.server_secret;
    v4.protocol_version = 4;
    v4.boot_lifecycle_id = "00000000000000000000000000000001";
    v4.coordinate_protocol_version = 1;
    v4.origin_x = std::numeric_limits<double>::infinity();
    check(v4, "Invalid coordinate frame.");
    v4.origin_x = 0;
    check(v4, "Zone generation is required.");
}
TEST_F(PlacementPackets, BindingExpirySkipsTransferTimeoutForTheSameSession) {
    GatewaySession session;
    session.session_id = "s";
    session.retiring_zone_peer = source;
    session.retiring_zone_until_utc = minimum_utc;
    session.pending_transfer_zone_peer = target;
    session.pending_transfer_started_utc = minimum_utc;
    session.is_awaiting_zone_binding_acknowledgement = true;
    session.pending_zone_binding_deadline_utc = minimum_utc;
    auto *active = ports.state.sessions.insert(session);
    bool disconnected = false;
    ports.disconnect = [&](PeerKey peer) {
        EXPECT_FALSE(active->retiring_zone_peer);
        EXPECT_EQ(active->pending_transfer_zone_peer, target);
        disconnected = true;
        return peer == active->client_peer;
    };
    ports.run(Stage::transfer_timeout);
    EXPECT_TRUE(disconnected);
    EXPECT_FALSE(active->is_awaiting_zone_binding_acknowledgement);
    EXPECT_EQ(active->pending_transfer_zone_peer, target);
    EXPECT_TRUE(sink.frames.empty());
}
TEST_F(PlacementPackets, RemoteTransferReadyCannotCommitTransfer) {
    GatewaySession value;
    value.session_id="s";
    value.pending_transfer_zone_peer = target;
    auto *session = ports.state.sessions.insert(value);
    TransferReadyPacket packet;
    packet.session_id = "s";
    receive(target,packet);
    EXPECT_EQ(session->pending_transfer_zone_peer,target);
    EXPECT_FALSE(session->zone_peer);
    EXPECT_TRUE(sink.frames.empty());
}
TEST_F(PlacementPackets, FiniteIngressRejectsNonFiniteTransferAndNpcFieldsAndAllowsMinusOneLifetime) {
    add(source, "source", {0, 0, 0});
    add(target, "target", {0, 0, 0});
    GatewaySession session;
    session.session_id = "s";
    session.zone_peer = source;
    session.current_zone_name = "source";
    auto *active = ports.state.sessions.insert(session);

    const std::array<float, 3> bad_values{
        std::numeric_limits<float>::quiet_NaN(),
        std::numeric_limits<float>::infinity(),
        -std::numeric_limits<float>::infinity(),
    };
    for (int index = 0; index < 6; ++index) {
        for (float bad : bad_values) {
            std::array<float, 6> state{};
            state[static_cast<std::size_t>(index)] = bad;
            ZoneTransferRequestPacket req;
            req.session_id = "s";
            req.target_zone_name = "target";
            req.spawn_x = state[0]; req.spawn_y = state[1]; req.spawn_z = state[2];
            req.velocity_x = state[3]; req.velocity_y = state[4]; req.velocity_z = state[5];
            receive(source, req);
            EXPECT_FALSE(active->is_transfer_pending);
        }
    }
    for (int index = 0; index < 7; ++index) {
        for (float bad : bad_values) {
            std::array<float, 7> state{};
            state[6] = -1.0f;
            state[static_cast<std::size_t>(index)] = bad;
            NpcTransferPacket npc;
            npc.target_zone_name = "target";
            npc.spawn_x = state[0]; npc.spawn_y = state[1]; npc.spawn_z = state[2];
            npc.velocity_x = state[3]; npc.velocity_y = state[4]; npc.velocity_z = state[5];
            npc.remaining_lifetime_sec = state[6];
            receive(source, npc);
            EXPECT_TRUE(sink.frames.empty());
        }
    }
    NpcTransferPacket valid_sentinel;
    valid_sentinel.target_zone_name = "target";
    valid_sentinel.entity_type = "npc";
    valid_sentinel.remaining_lifetime_sec = -1.0f;
    receive(source, valid_sentinel);
    ASSERT_EQ(sink.frames.size(), 1u);
    EXPECT_EQ(sink.frames[0].peer, target);
}
}
}
