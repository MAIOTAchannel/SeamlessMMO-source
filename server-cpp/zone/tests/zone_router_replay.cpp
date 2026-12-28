#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/zone/zone_router.hpp>
#include <seamless/zone/physx_scene.hpp>
#include <seamless/zone/ghost_system.hpp>
#include <seamless/zone/npc_director.hpp>
#include <packets.hpp>
#include <boost/json.hpp>
#include <fstream>
#include <iostream>

using namespace seamless::zone;
namespace json = boost::json;
namespace wire = seamless::netpacket::packets;
namespace {
constexpr Vec3 origin{1024, 256, 1024};
const std::string session = "visibility-recorder";
constexpr int player = 730001, npc = 730002;
std::string hex(const Payload &bytes) {
    std::string out;
    for (auto b : bytes) {
        out.push_back("0123456789abcdef"[b >> 4]);
        out.push_back("0123456789abcdef"[b & 15]);
    }
    return out;
}
struct DeliveryTrace {
    json::array phases, snapshots;
    void phase(std::string_view name) {
        phases.push_back(json::object{{"name", name}, {"packets", json::array{}}});
    }
    void control(const Payload &wire_bytes) {
        phases.back().as_object().at("packets").as_array().push_back(
            json::object{{"channel", 1}, {"method", 2}, {"hex", hex(wire_bytes)}});
    }
    void targeted(const std::vector<TargetedPayload> &packets) {
        for (const auto &p : packets) {
            control(encode_gameplay(wire::TargetedPacket{p.session, 0, p.payload}));
        }
    }
    bool deliver(const RouteAction &a) {
        auto p = a.actor.position, v = a.actor.velocity;
        if (a.kind == RouteKind::cancel)
            control(encode_gameplay(wire::ZonePrewarmCancelPacket{a.actor.session}));
        else
            control(encode_gameplay(wire::ZoneTransferRequestPacket{
                a.actor.session, a.target, a.kind == RouteKind::prewarm, p.x, p.y, p.z, v.x, v.y, v.z}));
        return true;
    }
};
bool compare_rows(const json::array &unity, const json::array &actual, std::string_view label) {
    for (size_t i = 0; i < std::max(unity.size(), actual.size()); ++i) {
        if (i < unity.size() && i < actual.size() && unity[i] == actual[i])
            continue;
        std::cerr << label << " row " << i << " Unity "
                  << (i < unity.size() ? json::serialize(unity[i]) : "<missing>") << " C++ "
                  << (i < actual.size() ? json::serialize(actual[i]) : "<missing>") << '\n';
        return false;
    }
    return true;
}
bool replay_extended(const json::object &rec, PhysxScene &scene, ZoneBoundary &boundary,
                     VisibilitySet<std::string> &suppressed, InterestGrid &interest) {
    DeliveryTrace trace;
    constexpr int second = player + 2;
    const std::string other = "second-viewer";
    Collider c{};
    c.id = {3};
    c.pose.position = origin + Vec3{2, 0, 0};
    c.geometry = Sphere{.125f};
    if (!scene.add(c))
        throw std::runtime_error("second collider");
    std::array<BoundaryActor, 2> bodies{
        {{player, session, origin, {}, false}, {second, other, origin, {}, false}}};
    auto &frames = rec.at("multiFrames").as_array();
    if (frames.size() != 4)
        throw std::runtime_error("expected four two-session boundary frames");
    bool match = true;
    for (size_t tick = 0; tick < frames.size(); ++tick) {
        trace.phase("boundary-" + std::to_string(tick));
        auto &frame = frames[tick].as_object();
        for (size_t i = 0; i < 2; ++i)
            bodies[i].position = origin + Vec3{frame.at("x").as_array().at(i).to_number<float>(), 0, 0};
        auto child = [&](ShapeId id) {
            auto actor = bodies[id.value == 3 ? 1 : 0];
            if (id.value == 2)
                actor.position.z += .125f;
            return actor;
        };
        for (unsigned id : {1u, 2u, 3u})
            if (!scene.stage_pose({id}, {child({id}).position, {}}))
                throw std::runtime_error("stage fixture");
        scene.fixed_boundary();
        json::array actual;
        boundary.process_boundary(
            scene, suppressed,
            [&](ShapeId id) {
                actual.push_back(id.value);
                return child(id);
            },
            {}, [&](auto &a) { return bodies[a.id == second ? 1 : 0]; },
            [&](auto &a) { return trace.deliver(a); });
        match = compare_rows(frame.at("hits").as_array(), actual,
                             "boundary-" + std::to_string(tick) + " overlap") &&
                match;
    }
    std::vector<InterestActor> actors;
    for (auto &a : bodies)
        actors.push_back({a.id, VisibleKind::player, a.position, "Entity/Player", {}});
    std::array<InterestViewer, 2> viewers{{{session, player, 50, 30}, {other, second, 50, 30}}};
    json::array membership;
    auto save_membership = [&](std::string_view phase) {
        json::array first_ids, second_ids;
        for (int id = player; id <= player + 22; ++id) {
            for (const auto &p : interest.to_viewers(id, {}))
                (p.session == session ? first_ids : second_ids).push_back(id);
        }
        membership.push_back(json::object{{"phase", phase}, {"first", first_ids}, {"second", second_ids}});
    };
    trace.phase("viewer-join");
    trace.targeted(interest.refresh_interest(actors, std::span(viewers).first(1), 0));
    trace.phase("viewer-settings");
    trace.targeted(interest.refresh_session(actors, viewers[1], 0));
    save_membership("viewer-settings");
    trace.phase("npc-slot-reuse");
    VisibilityMap<int, bool> npcs;
    for (int offset : {10, 11, 12, 13}) {
        if (offset == 13)
            npcs.remove(player + 11);
        npcs.insert_or_assign(player + offset, true);
    }
    auto npc_position = origin + Vec3{0, 4, 0};
    for (int id : npcs.keys())
        actors.push_back({id, VisibleKind::npc, npc_position, "Entity/Enemy", {}});
    trace.targeted(interest.refresh_interest(actors, viewers, 0));
    save_membership("npc-slot-reuse");
    trace.phase("idle");
    trace.targeted(interest.refresh_interest(actors, viewers, 0));
    save_membership("idle");
    trace.phase("viewer-exit");
    actors[1].position = origin + Vec3{100, 0, 0};
    trace.targeted(interest.refresh_interest(actors, viewers, 0));
    save_membership("viewer-exit");
    trace.phase("npc-late");
    NpcDirector director;
    director.register_managed(player + 13);
    auto npc_frame = director.late([&](int) { return NpcPose{npc_position, {}, false, false}; });
    for (auto &move : npc_frame.movement)
        for (auto &p : interest.publish(move, 0)) {
            auto bytes = encode_gameplay(wire::TargetedMovementSnapshotPacket{p.session, 0, 1, p.payload});
            trace.snapshots.push_back(json::object{{"channel", 2}, {"method", 1}, {"hex", hex(bytes)}});
        }
    trace.phase("ghost-spawn");
    GhostSystem ghosts(1);
    for (int offset : {22, 20, 21}) {
        int id = player + offset;
        GhostUpdate update{};
        update.entity_id = id;
        update.source_zone_id = 2;
        update.source_zone_manager_id = "fixture";
        update.source_zone_generation = 1;
        update.stream_generation = 1;
        update.stream_sequence = 1;
        ghosts.receive(update, true, 1, false, offset == 20 ? 2.f : 0.f);
        actors.push_back({id, VisibleKind::ghost, origin + Vec3{0, 1, 0}, "Entity/Enemy", {}});
    }
    trace.targeted(interest.refresh_interest(actors, viewers, 4));
    trace.phase("ghost-expiry");
    for (int id : ghosts.sweep(4))
        trace.targeted(interest.unregister_entity(id));
    save_membership("ghost-expiry");
    trace.phase("west-east-south");
    StarterTownZoneRouter router;
    auto route = [&](Vec3 pos, Vec3 velocity) {
        BoundaryActor a{player, session, pos, velocity, false};
        for (auto &action : router.route("StarterTown", std::span(&a, 1), 0))
            trace.deliver(action);
    };
    route({-254, 0, 0}, {-1, 0, 0});
    route({-11, 0, 0}, {1, 0, 0});
    route({-100, 0, -99}, {0, 0, -1});
    route({-100, 0, -102}, {0, 0, -1});
    auto &phases = rec.at("phases").as_array();
    if (phases.size() != trace.phases.size())
        throw std::runtime_error("phase count mismatch");
    size_t count = 9;
    for (size_t i = 0; i < phases.size(); ++i) {
        auto &u = phases[i].as_object();
        auto &a = trace.phases[i].as_object();
        if (u.at("name") != a.at("name"))
            throw std::runtime_error("phase order mismatch");
        match =
            compare_rows(u.at("packets").as_array(), a.at("packets").as_array(), a.at("name").as_string()) &&
            match;
        count += a.at("packets").as_array().size();
    }
    match = compare_rows(rec.at("snapshots").as_array(), trace.snapshots, "NPC snapshot") && match;
    match = compare_rows(rec.at("membership").as_array(), membership, "visible ids") && match;
    if (match)
        std::cout << "v2 extension matched; total 9 boundary frames, " << count + trace.snapshots.size()
                  << " packets\n";
    return match;
}
bool replay(const json::object &record) {
    if (record.at("version").as_int64() != 1 && record.at("version").as_int64() != 2)
        throw std::runtime_error("unsupported fixture version");
    std::array<std::vector<std::string>, 2> messages;
    auto record_targeted = [&](auto packets) {
        for (auto &p : packets)
            messages[1].push_back(hex(encode_gameplay(wire::TargetedPacket{p.session, 0, p.payload})));
    };
    InterestGrid interest;
    // The recordings come from the C# server, so replay with its settings and not with the C++ defaults:
    // tier divisors 1/3/10 and no NPC limit.
    interest.near_divisor = 1;
    interest.mid_divisor = 3;
    interest.far_divisor = 10;
    interest.max_npcs = InterestGrid::unlimited_npcs;
    std::array actors{InterestActor{player, VisibleKind::player, origin, "Entity/Player", {}},
                      InterestActor{npc, VisibleKind::npc, origin + Vec3{0, 4, 0}, "Entity/Enemy", {}}};
    std::array viewers{InterestViewer{session, player, 50, 30}};
    record_targeted(interest.join(session, actors.front()));
    record_targeted(interest.refresh_interest(actors, viewers, 0));
    record_targeted(interest.refresh_interest(actors, viewers, .5f));
    record_targeted(interest.unregister_entity(npc));
    ZoneBoundary boundary;
    boundary.target = "other";
    boundary.box.local_to_world.columns[12] = origin.x;
    boundary.box.local_to_world.columns[13] = origin.y;
    boundary.box.local_to_world.columns[14] = origin.z;
    PhysxScene scene;
    for (unsigned id : {1u, 2u}) {
        Collider c{};
        c.id = {id};
        c.geometry = Sphere{.125f};
        c.pose.position = origin + Vec3{0, 0, .125f * float(id - 1)};
        if (!scene.add(c))
            throw std::runtime_error("fixture collider");
    }
    VisibilitySet<std::string> suppressed;
    bool match = true;
    auto &frames = record.at("frames").as_array();
    if (frames.size() != 5)
        throw std::runtime_error("expected five boundary frames");
    for (size_t tick = 0; tick < frames.size(); ++tick) {
        auto &frame = frames[tick].as_object();
        Vec3 pos = origin + Vec3{frame.at("x").to_number<float>(), 0, 0};
        BoundaryActor root{player, session, pos, {}, false};
        for (unsigned id : {1u, 2u}) {
            if (!scene.stage_pose({id}, {pos + Vec3{0, 0, .125f * float(id - 1)}, {}}))
                throw std::runtime_error("stage pose");
        }
        scene.fixed_boundary();
        json::array actual;
        boundary.process_boundary(
            scene, suppressed,
            [&](ShapeId id) {
                actual.push_back(id.value);
                auto child = root;
                child.position.z += .125f * float(id.value - 1);
                return child;
            },
            {}, [&](auto &) { return root; },
            [&](const RouteAction &a) {
                if (a.kind == RouteKind::cancel)
                    messages[1].push_back(hex(encode_gameplay(wire::ZonePrewarmCancelPacket{session})));
                else {
                    auto p = a.actor.position;
                    messages[1].push_back(hex(encode_gameplay(wire::ZoneTransferRequestPacket{
                        session, a.target, a.kind == RouteKind::prewarm, p.x, p.y, p.z, 0, 0, 0})));
                }
                return true;
            });
        if (actual != frame.at("hits").as_array()) {
            std::cerr << "frame " << tick << " Unity hits " << frame.at("hits") << " C++ hits " << actual
                      << '\n';
            match = false;
        }
    }
    SendQueue queue;
    using Despawn = wire::NetworkPackets::Entity::DespawnEntityPacket;
    queue.broadcast(Despawn{11});
    queue.send_except(test_peer(1), Despawn{12});
    queue.send_to(test_peer(1), Despawn{13});
    queue.flush(
        [&](auto p) {
            if (p.target != NetworkTargetKind::except_peer)
                messages[p.channel].push_back(hex(p.payload));
        },
        [](auto) { throw std::runtime_error("unsupported fixture target"); });
    std::array<std::vector<std::string>, 2> expected;
    for (auto &row : record.at("messages").as_array()) {
        auto &p = row.as_object();
        if (p.at("method").as_int64() != int(seamless::lnl::DeliveryMethod::reliable_ordered))
            throw std::runtime_error("unexpected delivery method");
        expected.at(p.at("channel").to_number<size_t>()).emplace_back(p.at("hex").as_string());
    }
    for (size_t ch = 0; ch < 2; ++ch) {
        for (size_t i = 0; i < std::max(messages[ch].size(), expected[ch].size()); ++i) {
            auto actual = i < messages[ch].size() ? messages[ch][i] : "<missing>";
            auto unity = i < expected[ch].size() ? expected[ch][i] : "<missing>";
            if (actual != unity) {
                std::cerr << "channel " << ch << " packet " << i << " Unity " << unity << " C++ " << actual
                          << '\n';
                match = false;
                break;
            }
        }
    }
    if (record.at("version").as_int64() == 2)
        return match && replay_extended(record, scene, boundary, suppressed, interest);
    if (match)
        std::cout << "matched 5 boundary frames and 9 packets on 2 ordered channels\n";
    return match;
}
} // namespace
int main(int argc, char **argv) {
    try {
        if (argc != 2)
            throw std::runtime_error("usage: zone_visibility_replay recording.json");
        std::ifstream f(argv[1]);
        if (!f)
            throw std::runtime_error("recording unavailable");
        std::string input((std::istreambuf_iterator<char>(f)), {});
        if (!replay(json::parse(input).as_object()))
            return 1;

    } catch (const std::exception &e) {
        std::cerr << e.what() << '\n';
        return 2;
    }
}
