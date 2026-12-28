#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/zone/visibility_settings.hpp>
#include <chrono>
#include <gtest/gtest.h>
#include <map>
#include <thread>

namespace seamless::zone {
TEST(ZoneVisibility, GatewayGhostControlDispatchAndDisplayLifecycle) {
    lnl::NetManager transport;
    GatewayHooks hooks;
    GhostSystem streams(1000);
    EntityRegistry registry;
    InterestGrid interest;
    GhostPresentation *display{};
    hooks.live_connection = [](auto) { return true; };
    hooks.control = [&](lnl::NetPeer peer, ZoneControlRequest packet) {
        if (auto p = std::get_if<GhostUpdate>(&packet))
            display->receive(peer, *p, 1, 0, 7);
        if (auto p = std::get_if<GhostRemove>(&packet))
            display->receive(peer, *p);
    };
    wire::ZoneRegister4Packet config;
    config.server_secret = "fixture";
    GatewaySession gateway(transport, "", config, {}, std::move(hooks));
    GhostPresentation ghosts(gateway, interest, registry, streams);
    display = &ghosts;
    auto receive = [&](auto packet) {
        lnl::Event event{lnl::EventType::received, test_peer(4)};
        event.data = encode_gameplay(packet);
        event.channel = 1;
        event.method = lnl::DeliveryMethod::reliable_ordered;
        gateway.on_peer_event(event);
    };
    GhostUpdate p;
    p.entity_id = 17;
    p.source_zone_id = 2;
    p.source_zone_manager_id = "m";
    p.source_zone_generation = 4;
    p.stream_generation = 5;
    p.stream_sequence = 1;
    p.entity_type = "Entity/Player";
    p.session_id = "traveler";
    p.x = 3;
    receive(p);
    EXPECT_FALSE(registry.find({17}));
    gateway.hello(test_peer(4), {"fixture"});
    receive(p);
    ASSERT_TRUE(registry.find({17}));
    EXPECT_EQ(registry.find({17})->position.x, 3);
    std::vector<EntityId> candidates;
    gateway.entities().attackable_players(candidates);
    EXPECT_EQ(candidates, (std::vector<EntityId>{{17}}));
    p.stream_sequence++;
    p.x = 4;
    p.snapshot_sequence = 18;
    receive(p);
    EXPECT_EQ(interest.sequence(17), 18u);
    EXPECT_EQ(registry.find({17})->position.x, 4);
    p.x = 8;
    receive(p);
    EXPECT_EQ(registry.find({17})->position.x, 4);
    ghosts.sweep(3);
    EXPECT_TRUE(registry.find({17}));
    ghosts.sweep(3.1f);
    EXPECT_FALSE(registry.find({17}));
    EXPECT_FALSE(gateway.entities().ghosts.contains_key(17));
    receive(p);
    EXPECT_FALSE(registry.find({17}));
    p.stream_generation++;
    receive(p);
    ASSERT_TRUE(registry.find({17}));
    GhostRemove r;
    r.entity_id = 17;
    r.source_zone_id = 2;
    r.source_zone_manager_id = "m";
    r.source_zone_generation = 4;
    r.stream_generation = p.stream_generation;
    r.stream_sequence = p.stream_sequence;
    receive(r);
    EXPECT_FALSE(registry.find({17}));
}
TEST(ZoneVisibility, EnvironmentOverridesVisibilityLimits) {
    lnl::NetManager transport;
    GatewaySession gateway(transport, "", {}, {}, {});
    std::map<std::string, std::string> values;
    auto read = [&](const char *name) { return values[name]; };
    struct Result {
        InterestGrid grid;
        GhostSystem streams{1};
        EntityRegistry registry;
        bool single{};
    };
    auto apply = [&](float distance = 50) {
        auto r = std::make_unique<Result>();
        r->streams.neighbour_areas = {{0, 1, 0, 1}};
        GhostPresentation ghosts(gateway, r->grid, r->registry, r->streams);
        apply_visibility_environment(read, r->grid, r->streams, ghosts, distance);
        r->single = ghosts.single_gateway;
        return r;
    };
    auto r = apply();
    EXPECT_EQ(std::tie(r->grid.near_divisor, r->grid.mid_divisor, r->grid.far_divisor, r->grid.max_npcs),
              std::make_tuple(2, 4, 10, 30));
    EXPECT_FLOAT_EQ(r->streams.interval, .1f);
    EXPECT_FLOAT_EQ(r->streams.heartbeat, 1);
    EXPECT_TRUE(r->streams.neighbour_areas.empty()); // the border filter is opt-in
    EXPECT_FALSE(r->single);
    values = {{"ZONE_GHOST_BORDER_MARGIN", "80"}};
    EXPECT_FLOAT_EQ(apply()->streams.border_margin, 80);
    EXPECT_FLOAT_EQ(apply(100)->streams.border_margin, 110); // 100 m view and 10 m hysteresis
    values = {{"ZONE_INTEREST_NEAR_DIVISOR", "1"}, {"ZONE_INTEREST_MID_DIVISOR", "0"},
              {"ZONE_INTEREST_FAR_DIVISOR", "6x"}, {"ZONE_INTEREST_MAX_NPCS", "-1"},
              {"ZONE_GHOST_INTERVAL", "0.2"},      {"ZONE_GHOST_HEARTBEAT", "2.5"},
              {"ZONE_GHOST_BORDER_MARGIN", "10"},  {"ZONE_GHOST_SINGLE_GATEWAY", "1"}};
    r = apply();
    EXPECT_EQ(std::tie(r->grid.near_divisor, r->grid.mid_divisor, r->grid.far_divisor, r->grid.max_npcs),
              std::make_tuple(1, 4, 10, -1));
    EXPECT_FLOAT_EQ(r->streams.interval, .2f);
    EXPECT_FLOAT_EQ(r->streams.heartbeat, 1);
    EXPECT_EQ(r->streams.neighbour_areas.size(), 1u);
    EXPECT_FLOAT_EQ(r->streams.border_margin, 60); // never less than the neighbours can see
    EXPECT_TRUE(r->single);
    values = {{"ZONE_GHOST_BORDER_MARGIN", "-1"}, {"ZONE_GHOST_HEARTBEAT", "nan"}};
    r = apply();
    EXPECT_TRUE(r->streams.neighbour_areas.empty());
    EXPECT_FLOAT_EQ(r->streams.heartbeat, 1);
}
// Zone with real loopback Gateways, publishing one stationary NPC.
struct GhostPublishers {
    lnl::NetManager zone, gateways[2];
    EntityRegistry registry;
    InterestGrid interest;
    GhostSystem streams{1000};
    std::unique_ptr<GatewaySession> session;
    std::unique_ptr<GhostPresentation> ghosts;
    int updates[2]{}, removes[2]{};
    std::vector<int> spawned, despawned; // what the first Gateway is told to show its players
    lnl::NetPeer first;
    float now{};

    GhostPublishers() {
        wire::ZoneRegister4Packet registration;
        registration.server_secret = "fixture";
        GatewayHooks hooks;
        hooks.live_connection = [](auto) { return true; };
        hooks.spawn = [this](SpawnRequest request) { EXPECT_TRUE(session->bind_spawn(request, {1})); };
        hooks.control = [this](lnl::NetPeer peer, ZoneControlRequest packet) {
            if (auto p = std::get_if<GhostUpdate>(&packet))
                ghosts->receive(peer, *p, 1, now, 7);
            if (auto p = std::get_if<GhostRemove>(&packet))
                ghosts->receive(peer, *p);
        };
        session = std::make_unique<GatewaySession>(zone, "key", registration, Vec3{}, std::move(hooks));
        session->sync_registration(registration, true);
        ghosts = std::make_unique<GhostPresentation>(*session, interest, registry, streams);
        session->entities().npcs.insert_or_assign(5, "Entity/Enemy");
        streams.heartbeat = 1;
        EXPECT_TRUE(zone.start(0, false));
    }
    void pump() {
        session->update(0);
        for (int i : {0, 1})
            gateways[i].poll_events([&](const lnl::Event &event) {
                if (event.type != lnl::EventType::received)
                    return;
                netpacket::NetPacketProcessor processor;
                processor.subscribe<GhostUpdate>([&](const auto &) { ++updates[i]; });
                processor.subscribe<GhostRemove>([&](const auto &) { ++removes[i]; });
                processor.subscribe<wire::TargetedPacket>([&](const auto &targeted) {
                    netpacket::NetPacketProcessor inner;
                    inner.subscribe<wire::NetworkPackets::Entity::SpawnEntityPacket>(
                        [&](const auto &p) { spawned.push_back(p.entity_id); });
                    inner.subscribe<wire::NetworkPackets::Entity::DespawnEntityPacket>(
                        [&](const auto &p) { despawned.push_back(p.entity_id); });
                    netpacket::NetDataReader payload(targeted.payload);
                    inner.read_all_packets(payload);
                });
                netpacket::NetDataReader reader(event.data);
                processor.read_all_packets(reader);
            });
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    bool wait(const std::function<bool()> &done) {
        const auto until = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (!done() && std::chrono::steady_clock::now() < until)
            pump();
        return done();
    }
    void connect(int i) {
        const auto before = session->visibility_gateway_peers().size();
        ASSERT_TRUE(gateways[i].start(0, false));
        auto peer = gateways[i].connect("127.0.0.1", zone.local_port(), "key");
        ASSERT_TRUE(peer);
        if (i == 0)
            first = *peer;
        ASSERT_TRUE(wait([&] { return gateways[i].is_connected(*peer); }));
        ASSERT_TRUE(gateways[i].send(*peer, encode_gameplay(wire::GatewayHelloPacket{"fixture"}), 1,
                                     lnl::DeliveryMethod::reliable_ordered));
        ASSERT_TRUE(wait([&] { return session->visibility_gateway_peers().size() == before + 1; }));
    }
    void publish() {
        now += .11f;
        ghosts->publish(now, 1, {"M", 1}, [](int) { return OwnedGhost{{}, 1}; });
        for (int i = 0; i < 40; ++i)
            pump();
    }
};
TEST(ZoneVisibility, SingleGatewayPublishingFailsOverAndRepublishes) {
    GhostPublishers fixture;
    fixture.ghosts->single_gateway = true;
    ASSERT_NO_FATAL_FAILURE(fixture.connect(0));
    fixture.publish();
    ASSERT_TRUE(fixture.wait([&] { return fixture.updates[0] == 1; }));
    ASSERT_NO_FATAL_FAILURE(fixture.connect(1));
    fixture.publish(); // the older connection stays primary and the pose is unchanged
    EXPECT_EQ(fixture.updates[0], 1);
    EXPECT_EQ(fixture.updates[1], 0);
    fixture.gateways[0].stop();
    ASSERT_TRUE(fixture.wait([&] { return fixture.session->visibility_gateway_peers().size() == 1; }));
    fixture.publish(); // well within the heartbeat, but new to this Gateway
    EXPECT_TRUE(fixture.wait([&] { return fixture.updates[1] == 1; }));
    fixture.session->entities().npcs.remove(5);
    fixture.publish();
    EXPECT_TRUE(fixture.wait([&] { return fixture.removes[1] == 1; }));
}
TEST(ZoneVisibility, GhostsReachEveryGatewayByDefault) {
    GhostPublishers fixture;
    ASSERT_NO_FATAL_FAILURE(fixture.connect(0));
    fixture.publish();
    ASSERT_TRUE(fixture.wait([&] { return fixture.updates[0] == 1; }));
    ASSERT_NO_FATAL_FAILURE(fixture.connect(1));
    fixture.publish();
    EXPECT_TRUE(fixture.wait([&] { return fixture.updates[1] == 1; }));
    fixture.publish();
    EXPECT_EQ(fixture.updates[1], 1);
}
TEST(ZoneVisibility, RestampedGhostsStayVisibleWithoutDespawn) {
    GhostPublishers fixture;
    ASSERT_NO_FATAL_FAILURE(fixture.connect(0));
    wire::ClientJoinPacket join;
    join.session_id = "viewer";
    fixture.session->join(fixture.session->visibility_gateway_peers().front(), join);
    std::map<int, GhostUpdate> latest;
    for (int id = 17; id < 22; ++id) {
        auto &p = latest[id];
        p.entity_id = id;
        p.entity_type = id == 17 ? "Entity/Player" : "Entity/Enemy";
        p.session_id = id == 17 ? "traveler" : "";
        p.source_zone_id = 2;
        p.source_zone_manager_id = "m";
        p.source_zone_generation = 4;
        p.x = float(id);
        p.snapshot_sequence = 40;
    }
    std::uint64_t generation = 5, sequence = 0;
    auto deliver = [&](auto packet) {
        packet.stream_generation = generation;
        packet.stream_sequence = ++sequence;
        ASSERT_TRUE(fixture.gateways[0].send(fixture.first, encode_gameplay(packet), 1,
                                             lnl::DeliveryMethod::reliable_ordered));
    };
    for (auto &[id, p] : latest)
        deliver(p);
    auto &shown = fixture.session->entities().ghosts;
    ASSERT_TRUE(fixture.wait([&] { return shown.count() == 5; }));
    const InterestViewer viewer{"viewer", 1, 50, 30};
    auto refresh = [&] {
        std::vector<InterestActor> actors{{1, VisibleKind::player, {}, "Entity/Player", {}}};
        for (auto &[id, type] : shown)
            actors.push_back({id, VisibleKind::ghost, fixture.registry.find({id})->position, type, {}});
        send_targeted(*fixture.session, fixture.interest.refresh_interest(actors, std::span(&viewer, 1), 0));
    };
    refresh();
    ASSERT_TRUE(fixture.wait([&] { return fixture.spawned.size() == 5; }));
    std::map<int, std::uint64_t> registered;
    for (auto &[id, p] : latest)
        registered[id] = fixture.registry.find({id})->generation;

    // What the Gateway does for one removal: a new generation, every remaining ghost, then the removal.
    // The new entity under ID 18 arrives in the same way.
    ++generation;
    sequence = 0;
    latest.erase(21);
    latest.at(19).x += 2;
    latest.at(19).snapshot_sequence += 3;
    latest.at(18).entity_type = "Entity/Other";
    for (auto &[id, p] : latest)
        deliver(p);
    GhostRemove removed;
    removed.entity_id = 21;
    removed.source_zone_id = 2;
    removed.source_zone_manager_id = "m";
    removed.source_zone_generation = 4;
    deliver(removed);
    ASSERT_TRUE(fixture.wait([&] { return !fixture.despawned.empty(); }));
    for (int i = 0; i < 40; ++i)
        fixture.pump();
    EXPECT_EQ(fixture.despawned, (std::vector<int>{18}));
    const auto visible = fixture.interest.visible_entities("viewer"); // before any refresh
    for (int id : {17, 19, 20}) {
        EXPECT_EQ(std::ranges::count(visible, id), 1) << id;
        EXPECT_EQ(fixture.registry.find({id})->generation, registered[id]);
    }
    EXPECT_EQ(fixture.registry.find({19})->position.x, 21);
    EXPECT_EQ(fixture.interest.sequence(19), 43u);
    refresh();
    EXPECT_TRUE(fixture.wait([&] { return fixture.spawned.size() == 6; }));
    EXPECT_EQ(fixture.spawned.back(), 18);
    EXPECT_EQ(fixture.despawned.size(), 1u);
}
} // namespace seamless::zone
