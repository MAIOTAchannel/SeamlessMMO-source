#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/transport.hpp>
#include <seamless/gateway/recovery.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/progress_snapshot.hpp>
#include <packets.hpp>
#include <gtest/gtest.h>
#include <thread>

namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
using namespace netpacket::packets::NetworkPackets;
using Bytes = std::vector<std::uint8_t>;
constexpr auto ordered = lnl::DeliveryMethod::reliable_ordered;
template<class... Packets> Bytes encode(const Packets &...packets) {
    netpacket::NetDataWriter w;
    (write_packet_or_throw(w, packets), ...);
    return {w.bytes().begin(), w.bytes().end()};
}
struct Capture : SendPort {
    std::vector<Frame> frames;
    bool enqueue(PeerKey p, lnl::View data, unsigned ch, lnl::DeliveryMethod method) override {
        frames.push_back({p, {data.begin(), data.end()}, ch, method});
        return true;
    }
    void flush() override {}
};

// Inject only the admission lookup owned by recovery; use the production binding handler.
std::shared_ptr<GatewaySession> join(Ports &p, PeerKey client, PeerKey zone) {
    auto s = std::make_shared<GatewaySession>();
    s->session_id = "sender";
    s->client_peer = client;
    s->zone_peer = zone;
    s->is_initial_zone_ready = true;
    auto z = std::make_shared<ZoneConnection>();
    z->peer = zone;
    p.state.zones.publish_registration({"127.0.0.1", 9001}, z);
    p.state.sessions.publish_session(s);
    p.state.peers.link(client, zone);
    ActiveAdmissionSnapshot active;
    active.zone_peer = zone;
    active.session_id = s->session_id;
    active.transfer_id = "transfer";
    p.current_active_admission = [active = std::make_shared<const ActiveAdmissionSnapshot>(std::move(active))]
        (const GatewaySession &, const ZoneConnection &) { return active; };
    netpacket::packets::PlayerEntityBinding2Packet binding;
    binding.session_id = s->session_id;
    binding.protocol_version = 2;
    binding.entity_id = 42;
    binding.transfer_id = "transfer";
    on_player_entity_binding2(p, zone, binding);
    return s;
}

TEST(GameplayRelay, ValidatesEveryCanonicalPacketAndTranslatesOnlyWithinTransferBoundary) {
    Transport transport("test");
    Capture sink;
    Ports ports(sink);
    transport.bind(ports);
    PeerKey client{SocketSide::client, test_peer(1), 1}, zone{SocketSide::zone, test_peer(2), 1};
    auto s = join(ports, client, zone);
    auto relay = [&](lnl::View bytes) { ports.gameplay({client, 0, ordered}, bytes); };
    auto all = encode(Movement::MoveInputPacket{42,.5f,-.25f,false,true}, Combat::AttackRequestPacket{42},
                      Combat::DodgeRequestPacket{42}, Entity::PlayerInterestSettingsPacket{42, 100, 5});
    relay(all);
    ASSERT_EQ(sink.frames.size(), 1u);
    EXPECT_EQ(sink.frames.back().payload, all);
    auto offset = Bytes(7, 255);
    offset.insert(offset.end(), all.begin(), all.end());
    relay(lnl::View(offset).subspan(7));
    ASSERT_EQ(sink.frames.size(), 2u);
    sink.frames.clear();
    for (const auto &invalid : {encode(Movement::MoveInputPacket{42}, Combat::AttackRequestPacket{99}),
                                Bytes{}, Bytes(8, 0), Bytes(all.begin(), all.end()-1)}) relay(invalid);
    auto bad_flag = encode(Movement::MoveInputPacket{42});
    bad_flag.back() = 2;
    relay(bad_flag);
    auto &binding = ports.state.sessions.gameplay_bindings.at(s->session_id);
    binding.previous_entity_id = 5;
    binding.previous_transfer_id = "transfer";
    auto old = encode(Movement::MoveInputPacket{5,.5f,-.25f,false,true});
    relay(old);
    s->is_awaiting_zone_binding_acknowledgement = true;
    s->is_recovering = true;
    relay(old);
    s->is_recovering = false;
    s->is_initial_zone_ready = false;
    relay(old);
    EXPECT_TRUE(sink.frames.empty());
    s->is_initial_zone_ready = true;
    relay(old);
    ASSERT_EQ(sink.frames.size(), 1u);
    EXPECT_EQ(sink.frames.back().payload, encode(Movement::MoveInputPacket{42,.5f,-.25f,false,true}));
    ports.state.peers.unlink(client, zone);
    relay(all);
    ports.gameplay({zone, 0, ordered}, all);
    EXPECT_EQ(sink.frames.size(), 1u);
}

TEST(GameplayRelay, ReportsSuppressedRouteWarningsAtTheOneSecondBoundary) {
    struct Time final : Clock {
        common::AuthTime now{};
        common::AuthTime utc() const override { return now; }
        std::chrono::steady_clock::time_point monotonic() const override { return {}; }
    } clock;
    Transport transport("test");
    Capture sink;
    Ports ports(sink, {}, &clock);
    transport.bind(ports);
    PeerKey client{SocketSide::client, test_peer(3), 1}, zone{SocketSide::zone, test_peer(7), 1};
    join(ports, client, zone);
    ports.state.peers.unlink(client, zone);
    ports.peer_endpoint = [](PeerKey) -> std::optional<Endpoint> { return Endpoint{"127.0.0.1", 1234}; };
    const auto packet = encode(Entity::PlayerInterestSettingsPacket{42, 50, 30});
    testing::internal::CaptureStdout();
    ports.gameplay({client, 0, ordered}, packet);
    clock.now += 999ms;
    ports.gameplay({client, 0, ordered}, packet);
    ports.gameplay({client, 0, ordered}, packet);
    clock.now += 1ms;
    ports.gameplay({client, 0, ordered}, packet);
    EXPECT_EQ(testing::internal::GetCapturedStdout(),
              "No gameplay route for peer: 127.0.0.1:1234\nNo gameplay route for peer: 127.0.0.1:1234 (suppressed 2)\n");
}

TEST(GameplayRelay, AckBatchConsumesRemainderWhileZoneMovementUsesOrdinaryControl) {
    using namespace netpacket::packets;
    Transport transport("test");
    Capture sink;
    Ports ports(sink);
    GatewayMetrics metrics;
    ports.metrics = &metrics;
    for (auto type : {"ZoneBindingAcknowledgedPacket", "PlayerVitalsReportPacket"})
        metrics.at("gateway_control_packets_total").initialize({type, "in", "client"});
    transport.bind(ports);
    register_gameshared(ports);
    PeerKey client{SocketSide::client, test_peer(3), 1}, zone{SocketSide::zone, test_peer(7), 1};
    auto session = join(ports, client, zone);
    session->is_initial_zone_ready = false;
    auto player = std::make_shared<PlayerSnapshot>();
    player->fields["Status"] = boost::json::object{{"Level", 1}};
    session->remote_progress_snapshot = player;
    PlayerVitalsReportPacket vitals;
    vitals.session_id = session->session_id;
    vitals.current_health = 37;
    Zone::ZoneBindingAcknowledgedPacket ack;
    ack.zone_id = 1;
    ack.boot_lifecycle_id = "boot";
    ack.binding_nonce = "nonce";
    for (auto batch : {encode(ack), encode(ack, vitals)}) {
        session->is_awaiting_zone_binding_acknowledgement = true;
        session->pending_zone_binding_zone_id = 1;
        session->pending_zone_binding_boot_lifecycle_id = "boot";
        session->pending_zone_binding_nonce = "nonce";
        sink.frames.clear();
        ASSERT_EQ(ports.receive({client, 1, ordered}, batch), netpacket::ReadResult::ok);
        ASSERT_FALSE(session->is_awaiting_zone_binding_acknowledgement);
        ASSERT_EQ(sink.frames.size(), 1u);
        EXPECT_EQ(sink.frames.front().peer, client);
        netpacket::NetPacketProcessor response;
        bool disabled = false;
        response.subscribe<AdventureOperationPermitPacket>([&](const auto &p) {
            disabled = !p.is_adventure_mode && p.session_id == session->session_id;
        });
        netpacket::NetDataReader reader(sink.frames.front().payload);
        ASSERT_EQ(response.read_all_packets(reader), netpacket::ReadResult::ok);
        EXPECT_TRUE(disabled);
    }
    auto count = [&](std::string_view name, std::string_view side, int n) {
        auto key = "gateway_control_packets_total{packet_type=\"" + std::string(name) +
                   "\",direction=\"in\",socket=\"" + std::string(side) + "\"} " + std::to_string(n) + "\n";
        return metrics.registry.render().find(key) != std::string::npos;
    };
    EXPECT_TRUE(count("ZoneBindingAcknowledgedPacket", "client", 0));
    EXPECT_TRUE(count("PlayerVitalsReportPacket", "client", 0));
    for (unsigned channel : {1u, 2u}) {
        session->remote_current_health = 100;
        ASSERT_EQ(ports.receive({zone, channel, ordered}, encode(vitals)), netpacket::ReadResult::ok);
        EXPECT_EQ(session->remote_current_health, 37);
        EXPECT_TRUE(count("PlayerVitalsReportPacket", "zone", channel));
    }
}

TEST(GameplayRelay, UdpSendsOnlyAuthorizedBatchToCurrentZone) {
    Transport gateway("relay-key");
    Ports p(gateway);
    gateway.bind(p);
    gateway.start(0, 0);
    lnl::NetManager client, zone;
    ASSERT_TRUE(client.start(0));
    ASSERT_TRUE(zone.start(0));
    auto local = client.connect("127.0.0.1", gateway.local_port(SocketSide::client), "relay-key");
    auto destination = p.connect_zone("127.0.0.1", zone.local_port());
    ASSERT_TRUE(local && destination);
    std::optional<PeerKey> sender;
    p.peer_events.push_back([&](PeerKey k, const lnl::Event &e) {
        if (k.side == SocketSide::client && e.type == lnl::EventType::connected) sender = k;
    });
    bool zone_up = false, client_up = false;
    std::vector<Bytes> received;
    auto pump = [&](auto finished) {
        auto deadline = std::chrono::steady_clock::now() + 4s;
        while (!finished() && std::chrono::steady_clock::now() < deadline) {
            client.poll_events([&](const auto &e) { if (e.type == lnl::EventType::connected) client_up = true; });
            zone.poll_events([&](const auto &e) {
                if (e.type == lnl::EventType::request) zone.accept_if_key(e, "relay-key");
                if (e.type == lnl::EventType::connected) zone_up = true;
                if (e.type == lnl::EventType::received) {
                    EXPECT_EQ(e.channel, 0u);
                    EXPECT_EQ(e.method, ordered);
                    received.emplace_back(e.data.begin(), e.data.end());
                }
            });
            gateway.poll(SocketSide::client, p);
            gateway.poll(SocketSide::zone, p);
            gateway.flush();
            std::this_thread::sleep_for(1ms);
        }
        return finished();
    };
    ASSERT_TRUE(pump([&] { return sender && client_up && zone_up && p.peer_is_connected(*destination); }));
    join(p, *sender, *destination);
    auto allowed = encode(Entity::PlayerInterestSettingsPacket{42, 75, 10}, Movement::MoveInputPacket{42});
    auto refused = encode(Entity::PlayerInterestSettingsPacket{42, 99, 10}, Movement::MoveInputPacket{43});
    // The accepted message is an ordered barrier behind the rejected batch on the same channel.
    ASSERT_TRUE(client.send(*local, refused, 0, ordered));
    ASSERT_TRUE(client.send(*local, allowed, 0, ordered));
    client.trigger_update();
    ASSERT_TRUE(pump([&] { return !received.empty() && received.back() == allowed; }));
    EXPECT_EQ(received, std::vector<Bytes>{allowed});
}
}
}
