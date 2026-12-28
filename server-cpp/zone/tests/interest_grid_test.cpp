#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/zone/ghost_system.hpp>
#include <seamless/zone/movement_batcher.hpp>
#include <seamless/zone/zone_router.hpp>
#include <seamless/zone/npc_director.hpp>
#include <seamless/zone/physx_scene.hpp>
#include <chrono>
#include <gtest/gtest.h>
#include <iostream>
#include <map>
#include <packets.hpp>
using namespace seamless::zone;
namespace {
namespace entity = seamless::netpacket::packets::NetworkPackets::Entity;
TEST(ZoneVisibility, VisibleCountIncludesOwnerBeforeSettingsAndClearsOnLeave) {
    InterestGrid grid;
    EXPECT_EQ(grid.visible_count("viewer"), 0u);
    grid.join("viewer", {11, VisibleKind::player, {}, "Entity/Player", {}});
    EXPECT_EQ(grid.visible_count("viewer"), 1u);
    EXPECT_EQ(grid.visible_count("other"), 0u);
    grid.leave("viewer");
    EXPECT_EQ(grid.visible_count("viewer"), 0u);
}

TEST(ZoneVisibility, SpatialGridUnityCases) {
    SpatialGrid grid(50);
    std::vector<int> ids;
    grid.insert(1, {});
    grid.insert(2, {30, 0, 0});
    grid.insert(3, {150, 0, 0});
    grid.query_radius({}, 50, ids);
    EXPECT_EQ(ids, (std::vector<int>{1, 2}));
    grid.clear();
    ids.clear();
    grid.insert(1, {45, 0, 45});
    grid.insert(2, {55, 0, 55});
    grid.insert(3, {45, 0, 55});
    grid.insert(4, {55, 0, 45});
    grid.query_radius({50, 0, 50}, 20, ids);
    EXPECT_EQ(ids, (std::vector<int>{1, 3, 4, 2}));
    grid.clear();
    grid.insert(1, {10, 0, 10});
    grid.clear();
    ids.clear();
    grid.query_radius({10, 0, 10}, 50, ids);
    EXPECT_TRUE(ids.empty());
    grid.insert(2, {20, 0, 20});
    grid.query_radius({20, 0, 20}, 50, ids);
    EXPECT_EQ(ids, (std::vector<int>{2}));
}
TEST(ZoneVisibility, DrainRetriesBackOffAndIgnoreMissingPoses) {
    DrainWaves waves;
    std::array<std::string, 2> sessions{"missing", "player"};
    auto tick = [&](float t, size_t n) {
        return waves.tick(t, "zone", std::span(sessions).last(n),
                          [](auto &s) -> std::optional<BoundaryActor> {
                              if (s == "missing")
                                  return {};
                              return BoundaryActor{1, s, {}, {}, false};
                          });
    };
    EXPECT_TRUE(tick(0, 2).empty());
    waves.begin();
    EXPECT_EQ(tick(0, 2).size(), 1u);
    EXPECT_TRUE(tick(2.99f, 2).empty());
    EXPECT_EQ(tick(3, 2).size(), 1u);
    EXPECT_TRUE(tick(6, 1).empty());
    EXPECT_EQ(tick(9, 1).size(), 1u);
    EXPECT_EQ(tick(12, 1).size(), 1u);
    waves.end();
    EXPECT_TRUE(tick(33, 1).empty());
}
TEST(ZoneVisibility, InterestCapRetentionHysteresisAndObservation) {
    InterestGrid grid;
    std::array actors{InterestActor{1, VisibleKind::player, {}, "p", {}},
                      InterestActor{4, VisibleKind::player, {5, 0, 0}, "p", {}},
                      InterestActor{2, VisibleKind::player, {-5, 0, 0}, "p", {}},
                      InterestActor{7, VisibleKind::player, {-1, 0, 0}, "p", {}},
                      InterestActor{8, VisibleKind::ghost, {25, 0, 0}, "g", {}}};
    InterestViewer viewer{"s", 1, 10, 2};
    grid.refresh_interest(actors, std::span(&viewer, 1), 0);
    EXPECT_EQ(grid.to_viewers(7, {}).size(), 1u);
    EXPECT_EQ(grid.to_viewers(4, {}).size(), 1u);
    EXPECT_TRUE(grid.to_viewers(2, {}).empty());
    actors[1].position.x = 19;
    viewer.other_players = 1;
    grid.refresh_interest(actors, std::span(&viewer, 1), 1);
    EXPECT_TRUE(grid.to_viewers(4, {}).empty());
    EXPECT_EQ(grid.to_viewers(7, {}).size(), 1u);
    viewer.observation = Observation{{25, 0, 0}, 1, 2};
    grid.refresh_session(actors, viewer, 2);
    EXPECT_EQ(grid.to_viewers(8, {}).size(), 1u);
    grid.refresh_session(actors, viewer, 2.01f);
    EXPECT_TRUE(grid.to_viewers(8, {}).empty());
}
TEST(ZoneVisibility, SpatialGridRadiusAdjacentClearReuse) {
    SpatialGrid grid(1);
    grid.insert(1, {-1, 90, -1});
    grid.insert(2, {0, 0, 0});
    grid.insert(3, {9, 0, 9});
    grid.insert(4, {20, 0, 0});
    std::vector<int> ids{0};
    grid.query_radius({}, 1, ids);
    EXPECT_EQ(ids, (std::vector<int>{0, 1, 2, 3}));
    grid.clear();
    ids.clear();
    grid.query_radius({}, 50, ids);
    EXPECT_TRUE(ids.empty());
    grid.insert(5, {});
    grid.query_radius({}, 0, ids);
    EXPECT_EQ(ids, (std::vector<int>{5}));
}
TEST(ZoneVisibility, MovementAndInterest400PlayerMicrobenchmark) {
    constexpr int player_count = 400;
    constexpr int repetitions = 20;
    InterestGrid grid;
    grid.near_distance = 1000;
    grid.mid_distance = 1001;
    grid.max_ghosts = 30;
    std::vector<InterestActor> actors;
    std::vector<InterestViewer> viewers;
    actors.reserve(player_count);
    viewers.reserve(player_count);
    for (int id = 0; id < player_count; ++id) {
        const float x = float(id % 20) * 2.f;
        const float z = float(id / 20) * 2.f;
        actors.push_back({id, VisibleKind::player, {x, 0, z}, "Entity/Player", {}});
        viewers.push_back({"session-" + std::to_string(id), id, 1000.f, 30});
    }
    grid.refresh_interest(actors, viewers, 0);
    auto started = std::chrono::steady_clock::now();
    std::size_t interest_packets{};
    for (int i = 0; i < repetitions; ++i)
        interest_packets += grid.refresh_interest(actors, viewers, float(i + 1)).size();
    const auto interest_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
                                 std::chrono::steady_clock::now() - started)
                                 .count() /
                             repetitions;
    started = std::chrono::steady_clock::now();
    std::size_t movement_packets{};
    for (int frame = 0; frame < repetitions; ++frame)
        for (int id = 0; id < player_count; ++id)
            grid.publish_to({MovementEmission::Kind::update, id, {}, {}, true}, frame,
                            [&](const std::string &, const Payload &) { ++movement_packets; });
    const auto movement_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
                                 std::chrono::steady_clock::now() - started)
                                 .count() /
                             repetitions;
    std::cout << "zone_400_microbenchmark interest_us=" << interest_ns / 1000
              << " movement_publish_us=" << movement_ns / 1000
              << " interest_packets=" << interest_packets
              << " movement_packets_per_frame=" << movement_packets / repetitions << '\n';
    EXPECT_EQ(interest_packets, 0u);
    EXPECT_GT(movement_packets, 0u);
}
TEST(ZoneVisibility, JoinIdleExitAndSnapshotOrder) {
    InterestGrid grid;
    grid.mid_divisor = 3; // The frames below are chosen for the C# tier.
    std::array actors{InterestActor{4, VisibleKind::player, {}, "player", {}},
                      InterestActor{2, VisibleKind::player, {20, 0, 0}, "player", {}},
                      InterestActor{8, VisibleKind::npc, {40, 0, 0}, "enemy", {{0xaa}, {0xbb}}}};
    std::array viewers{InterestViewer{"a", 4, 50, 30}, InterestViewer{"b", 2, 50, 30}};
    auto own = grid.join("a", actors[0], Payload{0xcc});
    ASSERT_EQ(own.size(), 2u);
    EXPECT_EQ(own[1].payload, Payload{0xcc});
    grid.join("b", actors[1]);
    EXPECT_TRUE(grid.fixed_refresh_due(0));
    EXPECT_FALSE(grid.fixed_refresh_due(.49f));
    auto added = grid.refresh_interest(actors, viewers, 0);
    ASSERT_EQ(added.size(), 8u);
    EXPECT_EQ(added[0].payload, encode_gameplay(entity::SpawnEntityPacket{2, "player", 20, 0, 0, false}));
    EXPECT_EQ(added[2].payload, Payload{0xaa});
    EXPECT_EQ(added[3].payload, Payload{0xbb});
    EXPECT_EQ(added[4].session, "b");
    EXPECT_TRUE(grid.fixed_refresh_due(.5f));
    EXPECT_TRUE(grid.refresh_interest(actors, viewers, .5f).empty());
    MovementEmission m{MovementEmission::Kind::update, 8, {40, 0, 0}, {}, false};
    EXPECT_EQ(grid.publish(m, 0).size(), 2u);
    EXPECT_TRUE(grid.publish(m, 0).empty());
    m.force_send = true;
    EXPECT_EQ(grid.publish(m, 0).size(), 2u);
    grid.leave("b");
    auto exited = grid.unregister_entity(2);
    ASSERT_EQ(exited.size(), 1u);
    EXPECT_EQ(exited[0].session, "a");
    EXPECT_EQ(exited[0].payload, encode_gameplay(entity::DespawnEntityPacket{2}));
}
TEST(ZoneVisibility, ReusedViewerSlotKeepsSnapshotOrderAndPendingSend) {
    InterestGrid grid;
    const std::array actors{InterestActor{1, VisibleKind::player, {}, "player", {}},
                            InterestActor{2, VisibleKind::player, {}, "player", {}},
                            InterestActor{3, VisibleKind::player, {}, "player", {}},
                            InterestActor{8, VisibleKind::npc, {40, 0, 0}, "enemy", {}}};
    const std::array viewers{InterestViewer{"a", 1, 50, 30}, InterestViewer{"b", 2, 50, 30},
                             InterestViewer{"c", 3, 50, 30}};
    for (std::size_t i = 0; i < viewers.size(); ++i)
        grid.join(viewers[i].session, actors[i]);
    grid.refresh_interest(actors, viewers, 0);

    MovementEmission update{MovementEmission::Kind::update, 8, {40, 0, 0}, {}, false};
    ASSERT_EQ(grid.publish(update, 0).size(), 3u);
    grid.leave("b");
    grid.join("d", actors[1]);
    grid.refresh_session(actors, {"d", 2, 50, 30}, .5f);

    update.force_send = true;
    const auto forced = grid.publish(update, 0);
    ASSERT_EQ(forced.size(), 3u);
    EXPECT_EQ(forced[0].session, "a");
    EXPECT_EQ(forced[1].session, "d");
    EXPECT_EQ(forced[2].session, "c");

    update.force_send = false;
    const auto pending = grid.publish(update, 0);
    ASSERT_EQ(pending.size(), 1u);
    EXPECT_EQ(pending[0].session, "d");
    EXPECT_TRUE(grid.publish(update, 0).empty());
    EXPECT_EQ(grid.sequence(8), 4u);
}
TEST(ZoneVisibility, BoundaryRoundTripAndDuplicateColliders) {
    PhysxScene physics;
    Collider c{};
    c.id = {1};
    c.geometry = Sphere{.1f};
    ASSERT_TRUE(physics.add(c));
    c.id = {2};
    ASSERT_TRUE(physics.add(c));
    VisibilitySet<std::string> suppressed;
    ZoneBoundary boundary;
    BoundaryActor a{4, "a", {}, {}, false};
    std::vector<RouteKind> history;
    auto tick = [&](float x) {
        a.position.x = x;
        for (int id : {1, 2})
            ASSERT_TRUE(physics.stage_pose({std::uint64_t(id)}, {a.position, {}}));
        physics.fixed_boundary();
        boundary.process_boundary(
            physics, suppressed, [&](ShapeId) { return a; }, {}, [&](auto &) { return a; },
            [&](auto &action) {
                history.push_back(action.kind);
                return true;
            });
    };
    tick(0);
    tick(0);
    tick(-2);
    tick(0);
    tick(2);
    EXPECT_EQ(history, (std::vector<RouteKind>{RouteKind::prewarm, RouteKind::cancel, RouteKind::prewarm,
                                               RouteKind::transfer}));
}
TEST(ZoneVisibility, ColliderlessNpcToleranceSuppressionDisableAndRetry) {
    ZoneBoundary boundary;
    boundary.box.size = {4, 4, 4};
    EXPECT_TRUE(boundary.box.contains({0, 2.02f, 0}));
    EXPECT_FALSE(boundary.box.contains({0, 2.06f, 0}));
    boundary.box.lossy_scale.x = 0;
    EXPECT_FALSE(boundary.box.contains({}));
    boundary.box.lossy_scale.x = 1;
    PhysxScene physics;
    VisibilitySet<std::string> suppressed;
    BoundaryActor npc{9, "", {}, {}, false};
    int attempts = 0;
    auto tick = [&](float x) {
        npc.position.x = x;
        boundary.process_boundary(
            physics, suppressed, [](ShapeId) { return std::optional<BoundaryActor>{}; }, std::span(&npc, 1),
            [&](auto &) { return npc; }, [&](auto &) { return ++attempts >= 2; });
    };
    boundary.suppress_npc(9, {});
    tick(0);
    tick(4);
    EXPECT_EQ(attempts, 0);
    boundary.suppress_npc(9, {5, 0, 0});
    tick(0);
    boundary.allow_npcs = false;
    tick(0);
    tick(4);
    EXPECT_EQ(attempts, 0);
    boundary.allow_npcs = true;
    tick(0);
    tick(4);
    tick(4);
    tick(4);
    EXPECT_EQ(attempts, 2);
}
TEST(ZoneVisibility, OrientedExitPlane) {
    BoundaryBox box;
    box.local_to_world.columns = {4, 0, 0, 0, 0, 5, 0, 0, 0, 0, 96, 0, -2, 2.5f, 50, 1};
    EXPECT_FALSE(box.target_exit({-1.52f, 1.01f, 1.22f}));
    EXPECT_TRUE(box.target_exit({.06f, 1.01f, 1.22f}));
    auto q = euler({0, 45, 0});
    auto x = q * Vec3{2, 0, 0}, z = q * Vec3{0, 0, .5f};
    box.local_to_world.columns = {x.x, 0, x.z, 0, 0, 1, 0, 0, z.x, 0, z.z, 0, 10, 2.5f, 20, 1};
    box.size = {4, 5, 96};
    box.direction = normalized(Vec3{1, 0, 1});
    EXPECT_FALSE(box.target_exit(Vec3{10, 2.5f, 20} + box.direction * 24.f));
    EXPECT_TRUE(box.target_exit(Vec3{10, 2.5f, 20} + box.direction * 24.06f));
}
TEST(ZoneVisibility, StarterTownPrewarmRetryOwnership) {
    StarterTownZoneRouter router;
    BoundaryActor a{1, "a", {-254, 0, 0}, {-1, 0, 0}, false};
    auto tick = [&](float now) { return router.route("StarterTown", std::span(&a, 1), now); };
    auto warm = tick(0);
    ASSERT_EQ(warm.size(), 1u);
    EXPECT_EQ(warm[0].target, "StarterTownWest");
    a.position.x = -256;
    auto transfer = tick(.1f);
    ASSERT_EQ(transfer.size(), 1u);
    EXPECT_EQ(transfer[0].kind, RouteKind::transfer);
    EXPECT_TRUE(tick(3).empty());
    EXPECT_EQ(tick(3.1f).size(), 1u);
    EXPECT_TRUE(router.enemy_should_return("StarterTown", a.position));
}
TEST(ZoneVisibility, ResolveSpawnAreaFromGroundUsesLargestNonTriggerGroundBounds) {
    std::array ground{NpcGroundBounds{{10, 0, 0}, {12.5f, .1f, 12.5f}},
                      NpcGroundBounds{{}, {1, 4, 20}, true, true, true},
                      NpcGroundBounds{{-30, 10, 0}, {100, 20, 2}}};
    auto r = NpcDirector::resolve_spawn_area(ground);
    EXPECT_FLOAT_EQ(r.center.x, 10);
    EXPECT_FLOAT_EQ(r.center.y, 1.55f);
    EXPECT_FLOAT_EQ(r.center.z, 0);
    EXPECT_FLOAT_EQ(r.radius, 5.75f);
}
TEST(ZoneVisibility, ResolveSpawnAreaFromGroundPreservesSerializedFallbackWithoutGround) {
    auto r = NpcDirector::resolve_spawn_area({}, {{2, 3, 4}, 7});
    EXPECT_FLOAT_EQ(r.center.x, 2);
    EXPECT_FLOAT_EQ(r.center.y, 3);
    EXPECT_FLOAT_EQ(r.center.z, 4);
    EXPECT_FLOAT_EQ(r.radius, 7);
}
GhostUpdate update() {
    GhostUpdate p;
    p.entity_id = 42;
    p.source_zone_id = 2;
    p.source_zone_manager_id = "manager";
    p.source_zone_generation = 1;
    p.stream_generation = 100;
    p.stream_sequence = 10;
    return p;
}
GhostRemove remove_packet(const GhostUpdate &p) {
    GhostRemove r;
    r.entity_id = p.entity_id;
    r.source_zone_id = p.source_zone_id;
    r.source_zone_manager_id = p.source_zone_manager_id;
    r.source_zone_generation = p.source_zone_generation;
    r.stream_generation = p.stream_generation;
    r.stream_sequence = p.stream_sequence;
    return r;
}
TEST(ZoneVisibility, GhostHeartbeatRemoveTombstoneAndGeneration) {
    GhostSystem ghosts(80);
    auto p = update();
    auto put = [&] { return ghosts.receive(p, true, 1, false, 1); };
    EXPECT_EQ(put(), GhostDecision::apply);
    EXPECT_EQ(put(), GhostDecision::heartbeat);
    --p.stream_sequence;
    EXPECT_EQ(put(), GhostDecision::reject);
    p.stream_sequence = 11;
    EXPECT_EQ(put(), GhostDecision::apply);
    auto r = remove_packet(p);
    --r.stream_sequence;
    EXPECT_FALSE(ghosts.receive(r, true));
    ++r.stream_sequence;
    ++r.stream_generation;
    EXPECT_FALSE(ghosts.receive(r, true));
    --r.stream_generation;
    ++r.source_zone_generation;
    EXPECT_FALSE(ghosts.receive(r, true));
    --r.source_zone_generation;
    r.source_zone_manager_id = "other";
    EXPECT_FALSE(ghosts.receive(r, true));
    r.source_zone_manager_id = "manager";
    EXPECT_TRUE(ghosts.receive(r, true));
    ++p.stream_sequence;
    EXPECT_EQ(put(), GhostDecision::reject);
    ++p.stream_generation;
    EXPECT_EQ(put(), GhostDecision::replace);
}
TEST(ZoneVisibility, GhostRetiredSourcesAndUnsignedWrap) {
    GhostSystem ghosts(0);
    auto p = update();
    p.stream_generation = UINT64_MAX;
    EXPECT_EQ(ghosts.accept_update(p), GhostDecision::apply);
    p.stream_generation = 0;
    p.stream_sequence = UINT64_MAX;
    EXPECT_EQ(ghosts.accept_update(p), GhostDecision::replace);
    ++p.stream_sequence;
    EXPECT_EQ(ghosts.accept_update(p), GhostDecision::apply);
    p.source_zone_generation = 900;
    EXPECT_EQ(ghosts.accept_update(p), GhostDecision::replace);
    p.source_zone_generation = 1;
    p.source_zone_manager_id = "replacement";
    EXPECT_EQ(ghosts.accept_update(p), GhostDecision::replace);
    ++p.entity_id;
    p.source_zone_generation = 901;
    p.source_zone_manager_id = "manager";
    EXPECT_EQ(ghosts.accept_update(p), GhostDecision::reject);
}
TEST(ZoneVisibility, GhostLifecycleAndTimeout) {
    GhostSystem g(100);
    OwnedGhost a{update(), 1};
    GhostEpoch src{"M", 42};
    auto tick = [&](float now) { return g.publish(now, true, 2, src, std::span(&a, 1)); };
    auto p = std::get<GhostUpdate>(tick(0).at(0));
    EXPECT_EQ(p.stream_generation, 101u);
    EXPECT_EQ(p.stream_sequence, 1u);
    EXPECT_TRUE(tick(.09f).empty());
    EXPECT_EQ(std::get<GhostUpdate>(tick(.1f).at(0)).stream_sequence, 2u);
    ++a.lifecycle;
    auto r = std::get<GhostUpdate>(tick(.21f).at(0));
    EXPECT_EQ(r.stream_generation, 102u);
    EXPECT_EQ(r.stream_sequence, 1u);
    EXPECT_EQ(std::get<GhostRemove>(g.publish(.32f, true, 2, src, {}).at(0)).stream_sequence, 2u);
    EXPECT_EQ(g.receive(r, true, 3, false, 0), GhostDecision::apply);
    EXPECT_EQ(g.receive(r, true, 3, false, 2), GhostDecision::heartbeat);
    EXPECT_TRUE(g.sweep(5).empty());
    EXPECT_EQ(g.sweep(5.01f), (std::vector<int>{42}));
}
TEST(ZoneVisibility, DefaultTiersKeepOwnMovementAtFullRate) {
    InterestGrid grid;
    const std::array actors{InterestActor{1, VisibleKind::player, {}, "player", {}},
                            InterestActor{2, VisibleKind::player, {5, 0, 0}, "player", {}},
                            InterestActor{3, VisibleKind::npc, {20, 0, 0}, "enemy", {}},
                            InterestActor{4, VisibleKind::npc, {40, 0, 0}, "enemy", {}}};
    const InterestViewer viewer{"a", 1, 50, 30};
    auto count = [&](int id) {
        int sent = 0;
        for (std::uint32_t frame = 0; frame < 60; ++frame)
            sent += int(grid.publish({MovementEmission::Kind::update, id, {}, {1, 0, 0}, false}, frame).size());
        return sent;
    };
    grid.join("a", actors[0]);
    EXPECT_EQ(count(1), 60);
    grid.refresh_interest(actors, std::span(&viewer, 1), 0);
    for (int id : {2, 3, 4}) // The first update after a spawn is unconditional.
        grid.publish({MovementEmission::Kind::update, id, {}, {}, false}, 0);
    EXPECT_EQ(count(1), 60);
    EXPECT_EQ(count(2), 30);
    EXPECT_EQ(count(3), 15);
    EXPECT_EQ(count(4), 6);
}
TEST(ZoneVisibility, GhostUpdatesAreSpacedByElapsedFramesAndStopsAreForced) {
    InterestGrid grid;
    const std::array actors{InterestActor{1, VisibleKind::player, {}, "player", {}},
                            InterestActor{9, VisibleKind::ghost, {20, 0, 0}, "ghost", {}}};
    const InterestViewer viewer{"a", 1, 50, 30};
    grid.refresh_interest(actors, std::span(&viewer, 1), 0);
    // Arrivals every four frames never meet (frame + 9) % 4 == 0, yet every one is due.
    for (std::uint32_t frame = 0; frame < 40; frame += 4)
        EXPECT_EQ(grid.publish({MovementEmission::Kind::update, 9, {}, {1, 0, 0}, false}, frame, frame + 1).size(),
                  1u);
    EXPECT_TRUE(grid.publish({MovementEmission::Kind::update, 9, {}, {1, 0, 0}, false}, 38, 100).empty());
    EXPECT_EQ(grid.publish({MovementEmission::Kind::update, 9, {}, {}, true}, 39, 101).size(), 1u);
}
std::vector<int> visible_npcs(const InterestGrid &grid) {
    auto ids = grid.visible_entities("a");
    std::erase(ids, 1);
    std::ranges::sort(ids);
    return ids;
}
TEST(ZoneVisibility, NpcCapPrefersNearestAndRetainsWithinHysteresis) {
    InterestGrid grid;
    EXPECT_EQ(grid.max_npcs, 30);
    std::vector<InterestActor> actors{{1, VisibleKind::player, {}, "player", {}}};
    for (int i = 0; i < 40; ++i)
        actors.push_back({100 + i, VisibleKind::npc, {float(i + 1), 0, 0}, "enemy", {}});
    actors.push_back({500, VisibleKind::npc, {45, 0, 0}, "tree", {}, false});
    const InterestViewer viewer{"a", 1, 50, 30};
    auto refresh = [&] { return grid.refresh_interest(actors, std::span(&viewer, 1), 0); };
    auto spawned = refresh();
    EXPECT_EQ(spawned.size(), 31u); // 30 enemies and the uncapped scenery
    auto ids = visible_npcs(grid);
    ASSERT_EQ(ids.size(), 31u);
    EXPECT_EQ(ids.front(), 100);
    EXPECT_EQ(ids[29], 129);
    EXPECT_EQ(ids.back(), 500);

    actors[35].position.x = 25; // closer than the visible 129 at 30 m, but not by the hysteresis
    EXPECT_TRUE(refresh().empty());
    actors[35].position.x = 2; // now an attacker next to the viewer
    EXPECT_EQ(refresh().size(), 2u);
    ids = visible_npcs(grid);
    EXPECT_TRUE(std::ranges::binary_search(ids, 134));
    EXPECT_FALSE(std::ranges::binary_search(ids, 129));

    grid.max_npcs = 0;
    refresh();
    EXPECT_EQ(visible_npcs(grid), (std::vector<int>{500}));
    grid.max_npcs = InterestGrid::unlimited_npcs;
    refresh();
    EXPECT_EQ(visible_npcs(grid).size(), 41u);
}
TEST(ZoneVisibility, NpcCapSparesGuardiansAttackersAndObservers) {
    InterestGrid grid;
    std::vector<InterestActor> actors{{1, VisibleKind::player, {}, "player", {}},
                                      {2, VisibleKind::player, {}, "player", {}}};
    for (int i = 0; i < 40; ++i)
        actors.push_back({100 + i, VisibleKind::npc, {1 + float(i) * .1f, 0, 0}, "enemy", {}});
    actors.push_back({600, VisibleKind::npc, {40, 0, 0}, "guardian", {}, false});
    actors.push_back({601, VisibleKind::npc, {40, 0, 0}, "archer", {}, true, 1});
    std::array viewers{InterestViewer{"a", 1, 50, 0}, InterestViewer{"b", 2, 50, 0}};
    grid.refresh_interest(actors, viewers, 0);
    auto sees = [&](const std::string &session, int id) {
        return std::ranges::count(grid.visible_entities(session), id) == 1;
    };
    EXPECT_TRUE(sees("a", 600));
    EXPECT_TRUE(sees("b", 600));
    EXPECT_TRUE(sees("a", 601)); // it is attacking this viewer only
    EXPECT_FALSE(sees("b", 601));
    EXPECT_EQ(grid.visible_count("a"), 33u); // own entity, 30 nearest and the two exempt ones
    EXPECT_EQ(grid.visible_count("b"), 32u);
    actors.back().target = 2;
    grid.refresh_interest(actors, viewers, 1);
    EXPECT_FALSE(sees("a", 601));
    EXPECT_TRUE(sees("b", 601));
    viewers[0].observation = Observation{{}, 50, 3};
    grid.refresh_interest(actors, viewers, 3);
    EXPECT_EQ(grid.visible_count("a"), 43u);
    grid.refresh_interest(actors, viewers, 3.5f); // expired
    EXPECT_EQ(grid.visible_count("a"), 32u);
}
TEST(ZoneVisibility, SpawnSnapshotsAreProducedOnlyForNewlyVisibleActors) {
    InterestGrid grid;
    std::vector<InterestActor> actors{{1, VisibleKind::player, {}, "player", {}},
                                      {2, VisibleKind::player, {1, 0, 0}, "player", {}},
                                      {8, VisibleKind::npc, {5, 0, 0}, "enemy", {{0xaa}}}};
    const std::array viewers{InterestViewer{"a", 1, 50, 30}, InterestViewer{"b", 2, 50, 30}};
    std::vector<int> asked;
    grid.spawn_snapshot_source = [&](const InterestActor &actor, std::vector<Payload> &out) {
        asked.push_back(actor.id);
        out.push_back({std::uint8_t(actor.id)});
    };
    grid.join("a", actors[0]);
    grid.join("b", actors[1]);
    EXPECT_TRUE(asked.empty());
    const auto packets = grid.refresh_interest(actors, viewers, 0);
    std::ranges::sort(asked);
    EXPECT_EQ(asked, (std::vector<int>{1, 2, 8})); // once each, although both viewers gained 8
    ASSERT_EQ(packets.size(), 10u);
    EXPECT_EQ(packets[2].payload,
              encode_gameplay(entity::SpawnEntityPacket{8, "enemy", 5, 0, 0, false}));
    EXPECT_EQ(packets[3].payload, Payload{0xaa});
    EXPECT_EQ(packets[4].payload, Payload{8});
    asked.clear();
    EXPECT_TRUE(grid.refresh_interest(actors, viewers, 1).empty());
    EXPECT_TRUE(asked.empty());
    actors[2].position.x = 100;
    grid.refresh_interest(actors, viewers, 2);
    actors[2].position.x = 5;
    grid.refresh_interest(actors, viewers, 3);
    EXPECT_EQ(asked, (std::vector<int>{8}));
}
using Move = seamless::netpacket::packets::NetworkPackets::Movement::MoveUpdatePacket;
std::vector<Payload> decode_moves(const std::vector<Payload> &payloads) {
    std::vector<Payload> moves;
    seamless::netpacket::NetPacketProcessor processor;
    processor.subscribe<Move>([&](const Move &move) { moves.push_back(encode_gameplay(move)); });
    for (const auto &payload : payloads) {
        seamless::netpacket::NetDataReader reader(payload);
        processor.read_all_packets(reader);
    }
    return moves;
}
TEST(ZoneVisibility, MovementBatchesSplitAtTheDatagramLimit) {
    constexpr std::size_t move_size = 40;
    EXPECT_EQ(encode_gameplay(Move{1, 2, 3, 4, 5, 6, 7, 8}).size(), move_size);
    const std::string session(36, 's');
    ASSERT_EQ(MovementBatcher::payload_limit(session.size()), 944u);
    MovementBatcher batcher;
    std::vector<Payload> sent;
    const MovementBatcher::Send send = [&](const std::string &target, const Payload &payload) {
        EXPECT_EQ(target, session);
        sent.push_back(payload);
        // Both envelopes must fit an unfragmentable datagram.
        EXPECT_LE(encode_gameplay(seamless::netpacket::packets::TargetedMovementSnapshotPacket{target, 1, 1, payload})
                      .size(),
                  MovementBatcher::datagram);
        EXPECT_LE(encode_gameplay(seamless::netpacket::packets::NetworkPackets::Zone::ZoneFramePayloadPacket{
                                      std::string(64, 'n'), payload})
                      .size(),
                  MovementBatcher::datagram);
    };
    auto fill = [&](int count) {
        sent.clear();
        for (int i = 0; i < count; ++i)
            batcher.append(session, encode_gameplay(Move{i, 1, 0, 0, 0, 0, 0, 0}), send);
        batcher.flush(send);
    };
    batcher.flush(send);
    EXPECT_TRUE(sent.empty());
    fill(23);
    ASSERT_EQ(sent.size(), 1u);
    EXPECT_EQ(sent[0].size(), 23 * move_size);
    fill(24);
    ASSERT_EQ(sent.size(), 2u);
    EXPECT_EQ(sent[1].size(), move_size);
    fill(1);
    ASSERT_EQ(sent.size(), 1u);
    // A longer session name leaves less room on the way to the Gateway.
    EXPECT_EQ(MovementBatcher::payload_limit(100), 900u);
    EXPECT_EQ(MovementBatcher::payload_limit(2000), 0u);
    int alone = 0;
    const MovementBatcher::Send count = [&](const std::string &, const Payload &) { ++alone; };
    batcher.append(std::string(2000, 'x'), Payload(40), count);
    batcher.append(std::string(2000, 'x'), Payload(40), count);
    batcher.flush(count);
    EXPECT_EQ(alone, 2);
}
// Runs one second of a crowd standing within 40 x 40 m, everyone moving, and returns per viewer
// {snapshots, bytes the Gateway sends to the client before the transport header}.
std::pair<double, double> crowd_second(int players, int npcs, InterestGrid &grid, bool batched) {
    std::vector<InterestActor> actors;
    std::vector<InterestViewer> viewers;
    for (int i = 0; i < players + npcs; ++i) {
        const bool npc = i >= players;
        actors.push_back({i + 1, npc ? VisibleKind::npc : VisibleKind::player,
                          {float(i * 7 % 40), 0, float(i * 11 % 41)}, npc ? "enemy" : "player", {}});
        if (!npc)
            viewers.push_back({std::format("{:036}", i), i + 1, 50, 30});
    }
    for (int i = 0; i < players; ++i)
        grid.join(viewers[size_t(i)].session, actors[size_t(i)]);
    grid.refresh_interest(actors, viewers, 0);
    std::map<std::string, std::vector<Payload>> plain, joined;
    MovementBatcher batcher;
    const MovementBatcher::Send send = [&](const std::string &session, const Payload &payload) {
        joined[session].push_back(payload);
    };
    for (std::uint32_t frame = 0; frame < 30; ++frame) {
        for (const auto &actor : actors)
            grid.publish_to({MovementEmission::Kind::update, actor.id, actor.position, {1, 0, float(frame)}, false},
                            frame, [&](const std::string &session, const Payload &payload) {
                                plain[session].push_back(payload);
                                batcher.append(session, payload, send);
                            });
        batcher.flush(send);
    }
    std::size_t packets = 0, bytes = 0;
    for (const auto &[session, payloads] : plain) {
        EXPECT_EQ(decode_moves(joined[session]), payloads); // same packets in the same order
        for (const auto &payload : batched ? joined[session] : payloads)
            ++packets, bytes += payload.size() + 76;
    }
    return {double(packets) / players, double(bytes) / players};
}
TEST(ZoneVisibility, BatchedCrowdMovementDecodesIdenticallyWithFarFewerSends) {
    for (auto [players, npcs] : {std::pair{100, 0}, {400, 0}, {50, 50}, {200, 200}}) {
        InterestGrid before, tiers;
        before.near_divisor = 1;
        before.mid_divisor = 3;
        before.max_npcs = InterestGrid::unlimited_npcs;
        const auto old = crowd_second(players, npcs, before, false);
        const auto now = crowd_second(players, npcs, tiers, true);
        std::cout << "crowd players=" << players << " npcs=" << npcs << " per viewer per second: before "
                  << old.first << " packets " << old.second << " bytes, after " << now.first << " packets "
                  << now.second << " bytes\n";
        EXPECT_LE(now.first, 90); // at most three datagrams a frame for 61 visible entities
        EXPECT_LT(now.second, old.second / 2);
    }
}
TEST(ZoneVisibility, GhostStationaryPosesRepeatOnlyAsHeartbeat) {
    GhostSystem g(100);
    g.heartbeat = 1;
    OwnedGhost a{update(), 1};
    GhostEpoch src{"M", 42};
    auto tick = [&](float now) { return g.publish(now, true, 2, src, std::span(&a, 1)).size(); };
    EXPECT_EQ(tick(0), 1u);
    int sent = 0;
    for (int i = 1; i <= 45; ++i)
        sent += int(tick(float(i) * .11f));
    EXPECT_EQ(sent, 4); // every 1.1 s, a third of the 3 s timeout
    a.pose.x += 5e-5f;
    EXPECT_EQ(tick(5.1f), 0u);
    a.pose.x += 1; // moving entities go out every interval
    EXPECT_EQ(tick(5.21f), 1u);
    a.pose.x += 1;
    EXPECT_EQ(tick(5.32f), 1u);
    a.pose.velocity_x = 3; // a velocity change alone counts as well
    EXPECT_EQ(tick(5.43f), 1u);
    EXPECT_EQ(tick(5.54f), 0u);
    g.republish();
    EXPECT_EQ(tick(5.65f), 1u);
    src.generation = 43; // re-registered zone: the receivers know nothing of the new source
    EXPECT_EQ(tick(5.76f), 1u);
    EXPECT_EQ(tick(5.87f), 0u);
    ++a.lifecycle;
    EXPECT_EQ(tick(5.98f), 1u);
    g.heartbeat = 60; // misconfigured: still a third of the timeout
    EXPECT_EQ(tick(6.5f), 0u);
    EXPECT_EQ(tick(7.1f), 1u);
}
TEST(ZoneVisibility, GhostStreamRestartKeepsOnlyTheSameEntity) {
    auto decide = [](auto change) {
        GhostSystem g(1);
        auto p = update();
        p.session_id = "traveler";
        p.snapshot_sequence = 50;
        EXPECT_EQ(g.receive(p, true, 1, false, 0), GhostDecision::apply);
        const auto old = p;
        ++p.stream_generation;
        p.stream_sequence = 1;
        change(p);
        const auto decision = g.receive(p, true, 1, false, 1);
        // Accepting the new generation fences off the old one either way.
        EXPECT_EQ(g.receive(old, true, 1, false, 1), GhostDecision::reject);
        EXPECT_EQ(g.display(p.entity_id)->session_id, p.session_id);
        EXPECT_EQ(g.session_entity(p.session_id), p.entity_id);
        return decision;
    };
    EXPECT_EQ(decide([](auto &) {}), GhostDecision::apply);
    EXPECT_EQ(decide([](auto &p) { p.x += 5; p.snapshot_sequence += 9; }), GhostDecision::apply);
    EXPECT_EQ(decide([](auto &p) { p.session_id = "someone-else"; }), GhostDecision::replace);
    EXPECT_EQ(decide([](auto &p) { p.entity_type = "Entity/Other"; }), GhostDecision::replace);
    EXPECT_EQ(decide([](auto &p) { p.snapshot_sequence = 1; }), GhostDecision::replace);
    EXPECT_EQ(decide([](auto &p) { ++p.source_zone_generation; }), GhostDecision::replace);
}
TEST(ZoneVisibility, GhostComesToRestOnceUntilItMovesAgain) {
    GhostSystem g(1);
    auto p = update();
    p.velocity_x = 3;
    auto next = [&] {
        ++p.stream_sequence;
        const bool rest = g.comes_to_rest(p);
        g.receive(p, true, 1, false, 0);
        return rest;
    };
    EXPECT_FALSE(next());
    p.x += 1;
    EXPECT_FALSE(next());
    p.velocity_x = 0;
    EXPECT_TRUE(next());
    EXPECT_FALSE(next()); // a heartbeat of the same pose
    p.x += 1;             // moved without a velocity, such as an admin object
    EXPECT_TRUE(next());
}
TEST(ZoneVisibility, GhostBorderFilterRemovesOnceAndRestartsTheStream) {
    GhostSystem g(100), receiver(1);
    g.neighbour_areas = {{100, 200, -50, 50}};
    OwnedGhost a{update(), 1};
    a.pose.z = 0;
    const GhostEpoch src{"M", 42};
    float now = 0;
    auto tick = [&](float x) {
        a.pose.x = x;
        now += .11f;
        return g.publish(now, true, 2, src, std::span(&a, 1));
    };
    EXPECT_TRUE(tick(19).empty()); // 81 m away and never published
    auto first = tick(20);
    ASSERT_EQ(first.size(), 1u);
    EXPECT_EQ(receiver.receive(std::get<GhostUpdate>(first[0]), true, 3, false, 0), GhostDecision::apply);
    EXPECT_TRUE(std::holds_alternative<GhostUpdate>(tick(11).at(0))); // retained
    auto gone = tick(9);
    ASSERT_EQ(gone.size(), 1u);
    EXPECT_TRUE(receiver.receive(std::get<GhostRemove>(gone[0]), true));
    EXPECT_TRUE(tick(9).empty());
    EXPECT_TRUE(tick(15).empty());
    auto again = tick(30);
    ASSERT_EQ(again.size(), 1u);
    EXPECT_EQ(receiver.receive(std::get<GhostUpdate>(again[0]), true, 3, false, 1), GhostDecision::replace);
    EXPECT_TRUE(receiver.display(42));
}
TEST(ZoneVisibility, StarterTownNeighbourAreasFollowTheCatalogAndOrigin) {
    EXPECT_TRUE(starter_town_neighbour_areas("Zone_Default", 0, 0).empty());
    EXPECT_EQ(starter_town_neighbour_areas("StarterTown", 0, 0).size(), 3u);
    const auto west = starter_town_neighbour_areas("StarterTownWest", -100, 10);
    ASSERT_EQ(west.size(), 2u); // East shares no border with West
    EXPECT_EQ(west[0].min_x, -155);
    EXPECT_EQ(west[0].max_x, 90);
    EXPECT_EQ(west[0].min_z, -110);
    // 60 m behind the seam is still announced to the neighbour, the middle of the zone is not.
    GhostSystem g(1);
    g.neighbour_areas = starter_town_neighbour_areas("StarterTownWest", 0, 0);
    std::array ghosts{OwnedGhost{update(), 1}, OwnedGhost{update(), 1}};
    ghosts[0].pose.x = -315;
    ghosts[1].pose.entity_id = 43;
    ghosts[1].pose.x = -400;
    const auto out = g.publish(0, true, 22, {"M", 1}, ghosts);
    ASSERT_EQ(out.size(), 1u);
    EXPECT_EQ(std::get<GhostUpdate>(out[0]).entity_id, 42);
}
TEST(ZoneVisibility, QueueDrainsReentrantAndReportsArea) {
    SendQueue q;
    q.broadcast(entity::DespawnEntityPacket{1});
    q.send_to(test_peer(12), entity::DespawnEntityPacket{2});
    q.enqueue({NetworkTargetKind::area, {}, {}});
    std::vector<NetworkTargetKind> seen;
    q.flush(
        [&](OutgoingPacket p) {
            seen.push_back(p.target);
            if (p.target == NetworkTargetKind::broadcast)
                q.send_except(test_peer(3), entity::DespawnEntityPacket{3});
            EXPECT_EQ(p.channel, 0);
            EXPECT_EQ(p.method, seamless::lnl::DeliveryMethod::reliable_ordered);
        },
        [&](auto p) { seen.push_back(p.target); });
    EXPECT_EQ(seen,
              (std::vector<NetworkTargetKind>{NetworkTargetKind::broadcast, NetworkTargetKind::peer,
                                              NetworkTargetKind::area, NetworkTargetKind::except_peer}));
}
} // namespace
