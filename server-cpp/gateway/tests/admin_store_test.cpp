#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/admin.hpp>
#include <seamless/gateway/admin_store.hpp>
#include <packets.hpp>
#include <seamless/gateway/ports.hpp>
#include <gtest/gtest.h>
#include <fstream>
#include <unistd.h>

namespace seamless::gateway {
namespace {
namespace fs = std::filesystem;
namespace json = boost::json;
using namespace gameshared;
using netpacket::packets::AdminResultPacket;

class AdminWorldStoreTest : public testing::Test {
protected:
    fs::path root;
    SystemClock clock;
    SystemEntropy entropy;

    void SetUp() override {
        auto path = (fs::temp_directory_path() / "seamless-admin-XXXXXX").string();
        ASSERT_NE(mkdtemp(path.data()), nullptr);
        root = path;
    }
    void TearDown() override {
        std::error_code error;
        if (!root.empty()) fs::remove_all(root, error);
    }
    static json::object document(std::int64_t source = 1, std::string zone = "zone-a",
                                 std::string object = "object-a") {
        return {{"WorldId", "world-a"}, {"SourceRevision", source},
                {"ZoneSpecifications", json::array{json::object{{"ZoneName", zone},
                    {"ClientScene", "Assets/Scenes/ZoneA.unity"}, {"ServerScene", "Assets/Scenes/ZoneA_Server.unity"}}}},
                {"Placements", json::array{json::object{{"ObjectId", object}, {"ZoneName", zone},
                    {"PrefabId", "builtin/Cube"}, {"Kind", 0}, {"Persistent", true}}}}};
    }
    AdminStoreResponse save(AdminStore &store, std::string id, std::string zone, const json::object &world) {
        return store.save_snapshot(clock, entropy, id, zone, "{\"WorldId\":\"world-a\"}", "world-a",
                                   world.at("SourceRevision").as_int64(), json::serialize(world));
    }
    AdminStoreResponse load(AdminStore &store, const std::string &id) {
        return store.request(clock, entropy, AdminOperation::load_world,
                             json::serialize(json::object{{"WorldId", "world-a"}, {"SaveId", id}}));
    }
    static std::string read(const fs::path &path) {
        std::ifstream stream(path, std::ios::binary);
        return {std::istreambuf_iterator<char>(stream), {}};
    }
};

TEST_F(AdminWorldStoreTest, ConstructorRejectsBlankAndUnusableDirectory) {
    for (auto blank : {"", " "}) {
        try { AdminStore store(blank, {}); FAIL() << "Accepted blank path"; }
        catch (const std::invalid_argument &error) {
            EXPECT_NE(std::string_view(error.what()).find("SEAMLESS_ADMIN_WORLD_STORE"), std::string_view::npos);
        }
    }
    const auto occupied = root / "existing-file";
    std::ofstream(occupied) << "keep";
    try { AdminStore store(occupied.string(), {}); FAIL() << "Accepted a file"; }
    catch (const std::invalid_argument &error) {
        const std::string_view message(error.what());
        EXPECT_NE(message.find("SEAMLESS_ADMIN_WORLD_STORE"), message.npos);
        EXPECT_NE(message.find(occupied.string()), message.npos);
        EXPECT_NE(message.find("no data was relocated"), message.npos);
    }
    EXPECT_EQ(read(occupied), "keep");
}
TEST_F(AdminWorldStoreTest, WritabilityProbeLeavesNoFiles) {
    std::ofstream(root / "existing.txt") << "keep";
    AdminStore store(root.string(), {});
    EXPECT_EQ(read(root / "existing.txt"), "keep");
    EXPECT_EQ(std::distance(fs::directory_iterator(root), fs::directory_iterator{}), 1);
}

TEST_F(AdminWorldStoreTest, RejectsOversizedMergeWithoutChangingDurableState) {
    for (const bool escaped : {false, true}) {
        SCOPED_TRACE(escaped);
        const auto directory = root / (escaped ? "escaped" : "ascii");
        AdminStore store(directory.string(), (root / "jobs").string());
        auto first = document(1);
        auto second = document(2, "zone-b", "object-b");
        std::string metadata;
        if (escaped) {
            for (int i = 0; i < 6000; ++i) metadata += "\xe3\x81\x82";
        } else metadata.assign(36000, 'a');
        first["Placements"].as_array()[0].as_object()["MetadataJson"] = metadata;
        second["Placements"].as_array()[0].as_object()["MetadataJson"] = metadata;
        const auto saved = save(store, "save-a", "zone-a", first);
        ASSERT_TRUE(saved.error.empty()) << saved.error;
        const auto path = directory / "world-a.world.json";
        const auto before = read(path);
        EXPECT_EQ(save(store, "save-b", "zone-b", second).error, "WorldLimit");
        EXPECT_EQ(read(path), before);
        AdminStore reopened(directory.string(), (root / "jobs").string());
        EXPECT_EQ(load(reopened, "").payload, saved.payload);
        auto list = reopened.request(clock, entropy, AdminOperation::list_worlds, {});
        EXPECT_EQ(json::parse(list.payload).as_array().size(), 1);
        EXPECT_TRUE(reopened.request(clock, entropy, AdminOperation::build_world,
                         R"({"WorldId":"world-a","Target":1})").error.empty());
        second["Placements"].as_array()[0].as_object()["MetadataJson"] = "";
        const auto retried = save(reopened, "save-b", "zone-b", second);
        ASSERT_TRUE(retried.error.empty()) << retried.error;
        EXPECT_EQ(json::parse(retried.payload).as_object().at("Revision").as_int64(), 2);
    }
}
TEST_F(AdminWorldStoreTest, IdempotentSavesPreserveImmutableVersions) {
    AdminStore store(root.string(), {});
    const auto first = save(store, "save-request-a", "zone-a", document(4));
    ASSERT_TRUE(first.error.empty()) << first.error;
    EXPECT_EQ(save(store, "save-request-a", "zone-a", document(4)).payload, first.payload);
    const auto second = save(store, "save-request-b", "zone-a", document(5));
    ASSERT_TRUE(second.error.empty()) << second.error;
    const auto a = json::parse(first.payload).as_object();
    const auto b = json::parse(second.payload).as_object();
    EXPECT_EQ(a.at("Revision").as_int64(), 1);
    EXPECT_EQ(b.at("Revision").as_int64(), 2);
    const auto aid = std::string(a.at("SaveId").as_string());
    const auto bid = std::string(b.at("SaveId").as_string());
    EXPECT_TRUE(is_admin_identifier(aid));
    EXPECT_NE(aid, bid);
    EXPECT_EQ(load(store, aid).payload, first.payload);
    EXPECT_EQ(load(store, bid).payload, second.payload);
    EXPECT_EQ(load(store, "").payload, second.payload);
    EXPECT_EQ(load(store, "   ").payload, second.payload);
    auto list = json::parse(store.request(clock, entropy, AdminOperation::list_worlds, {}).payload).as_array();
    ASSERT_EQ(list.size(), 2);
    EXPECT_EQ(list[0].as_object().at("SaveId").as_string(), bid);
    EXPECT_EQ(list[1].as_object().at("SaveId").as_string(), aid);
}
TEST_F(AdminWorldStoreTest, RejectsTransientAndPreservesOtherZones) {
    AdminStore store(root.string(), {});
    ASSERT_TRUE(save(store, "save-a", "zone-a", document(9)).error.empty());
    const auto second = save(store, "save-b", "zone-b", document(1, "zone-b", "object-b"));
    ASSERT_TRUE(second.error.empty());
    auto edit = document(10);
    edit["Placements"].as_array()[0].as_object()["PositionX"] = 99;
    const auto third = save(store, "save-c", "zone-a", edit);
    ASSERT_TRUE(third.error.empty());
    const auto merged = json::parse(third.payload).as_object();
    const auto &placements = merged.at("Placements").as_array();
    ASSERT_EQ(placements.size(), 2);
    EXPECT_EQ(placements[0].as_object().at("ObjectId").as_string(), "object-b");
    EXPECT_EQ(placements[1].as_object().at("PositionX").to_number<int>(), 99);
    const auto &zones = merged.at("ZoneSpecifications").as_array();
    ASSERT_EQ(zones.size(), 2);
    EXPECT_EQ(zones[0].as_object().at("ZoneName").as_string(), "zone-b");
    EXPECT_EQ(load(store, std::string(json::parse(second.payload).as_object().at("SaveId").as_string())).payload, second.payload);
    edit["Placements"].as_array()[0].as_object()["Persistent"] = false;
    EXPECT_EQ(save(store, "save-d", "zone-a", edit).error, "InvalidPlacement");
}
TEST_F(AdminWorldStoreTest, BuildQueueEmbedsImmutableWorldAndRejectsInvalidTarget) {
    const auto jobs = root / "jobs";
    AdminStore store(root.string(), jobs.string());
    const auto saved = save(store, "save-a", "zone-a", document());
    ASSERT_TRUE(saved.error.empty());
    const auto build = store.request(clock, entropy, AdminOperation::build_world, R"({"WorldId":"world-a","Target":0})");
    ASSERT_TRUE(build.error.empty());
    auto summary = json::parse(build.payload).as_object();
    EXPECT_EQ(summary.at("Target").as_string(), "windows");
    const auto id = std::string(summary.at("JobId").as_string());
    auto queued = json::parse(read(jobs / (id + ".request.json"))).as_object();
    EXPECT_EQ(queued.at("WorldJson").as_string(), saved.payload);
    EXPECT_EQ(store.request(clock, entropy, AdminOperation::build_world,
                             R"({"WorldId":"world-a","Target":99})").error, "InvalidTarget");
}
TEST_F(AdminWorldStoreTest, WirePayloadLimitFitsPacketString) {
    std::string payload(maximum_admin_payload_json_length, 'a');
    EXPECT_TRUE(is_admin_payload_json(payload));
    netpacket::NetDataWriter writer;
    AdminResultPacket packet;
    packet.request_id = "request-a";
    packet.succeeded = true;
    packet.payload_json = payload;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, packet));
    EXPECT_LT(writer.bytes().size(), std::numeric_limits<std::uint16_t>::max());
    EXPECT_FALSE(is_admin_payload_json(payload + "a"));
}
TEST_F(AdminWorldStoreTest, RejectsPersistentNpcAndUnsafeTuning) {
    AdminStore store(root.string(), {});
    auto world = document();
    auto &npc = world["Placements"].as_array()[0].as_object();
    npc["Kind"] = 1;
    npc["EnemyDefinitionId"] = "enemy/slime";
    npc["PrefabId"] = "";
    EXPECT_EQ(save(store, "save", "zone-a", world).error, "InvalidPlacement");
    world = document();
    world["Placements"].as_array()[0].as_object()["MetadataJson"] = nullptr;
    EXPECT_EQ(save(store, "save", "zone-a", world).error, "InvalidPlacement");
    world = document();
    for (const auto *scope : {"Anything", "Spawner", "Type"}) {
        world["EnemyTuningOverrides"] = json::array{json::object{{"ZoneName", "zone-a"}, {"Scope", scope},
              {"EnemyDefinitionId", "enemy/slime"}, {"MaxHealth", std::string_view(scope) == "Type" ? 0 : 1}}};
        EXPECT_EQ(save(store, "save", "zone-a", world).error, "InvalidEnemyTuning");
    }
    world["EnemyTuningOverrides"].as_array()[0].as_object()["MaxHealth"] = 1;
    EXPECT_TRUE(save(store, "save", "zone-a", world).error.empty());
}
TEST_F(AdminWorldStoreTest, ReadsDotnetSaveAndEmbedsIdenticalBuildInput) {
    // .NET 10 System.Text.Json and AdminWorldStore output, captured with the original DTOs.
    constexpr std::string_view expected = R"json({"SchemaVersion":1,"WorldId":"reference","SaveId":"3449cdaf138b4d0098e37b32465c08ef","Revision":1,"SourceRevision":4,"SavedAtUnixMilliseconds":1795367832677,"ZoneSpecifications":[{"ZoneName":"zone-a","ClientScene":"Assets/Scenes/ZoneA.unity","ServerScene":"Assets/Scenes/ZoneA_Server.unity"}],"Placements":[{"ObjectId":"object-a","ZoneName":"zone-a","Kind":0,"Persistent":true,"PrefabId":"builtin/Cube","EnemyDefinitionId":"","SpawnMaxAlive":0,"SpawnRadius":0,"PositionX":1000000,"PositionY":0,"PositionZ":0,"RotationX":0,"RotationY":0,"RotationZ":0,"RotationW":1,"ScaleX":1,"ScaleY":1,"ScaleZ":1,"MetadataJson":"\u3042\uD83D\uDE00\u003C\u003E\u0026\u002B\u0060\u0027\u0022/\\\u007F"}],"EnemyTuningOverrides":[]})json";
    const auto world = json::parse(expected).as_object();
    const auto save_id = world.at("SaveId").as_string();
    const auto jobs = root / "jobs";
    AdminStore store(root.string(), jobs.string());
    const auto envelope = json::object{{"Document", world}, {"Versions", json::object{{save_id, world}}},
                                      {"RequestResults", json::object{{"compare", save_id}}}};
    std::ofstream(root / "reference.world.json") << json::serialize(envelope);
    const auto loaded = store.request(clock, entropy, AdminOperation::load_world, R"({"WorldId":"reference"})");
    ASSERT_TRUE(loaded.error.empty()) << loaded.error;
    EXPECT_EQ(loaded.payload, expected);
    const auto build = store.request(clock, entropy, AdminOperation::build_world, R"({"WorldId":"reference","Target":0})");
    ASSERT_TRUE(build.error.empty()) << build.error;
    const auto job_id = std::string(json::parse(build.payload).as_object().at("JobId").as_string());
    auto descriptor = json::parse(read(jobs / (job_id + ".request.json"))).as_object();
    EXPECT_EQ(descriptor.at("WorldJson").as_string(), expected);
}

struct AdminPacketSink final : SendPort {
    std::vector<Frame> frames;
    bool reject_zone{};
    bool enqueue(PeerKey peer, lnl::View bytes, unsigned channel, lnl::DeliveryMethod method) override {
        if (reject_zone && peer.side == SocketSide::zone) return false;
        frames.push_back({peer, {bytes.begin(), bytes.end()}, channel, method});
        return true;
    }
    void flush() override {}
    template<class Packet> Packet decode(std::size_t index) {
        Packet packet;
        netpacket::NetPacketProcessor processor;
        processor.subscribe<Packet>([&](const Packet &decoded) { packet = decoded; });
        netpacket::NetDataReader reader(frames.at(index).payload);
        EXPECT_EQ(processor.read_all_packets(reader), netpacket::ReadResult::ok);
        return packet;
    }
};
template<class Packet>
void receive(Ports &ports, PeerKey peer, const Packet &packet) {
    netpacket::NetDataWriter writer;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, packet));
    EXPECT_EQ(ports.receive({peer, 1, lnl::DeliveryMethod::reliable_ordered}, writer.bytes()),
              netpacket::ReadResult::ok);
}

TEST_F(AdminWorldStoreTest, AdminPacketAuthorizationNonceAndDeadline) {
    struct ManualClock final : Clock {
        common::AuthTime now{std::chrono::seconds(20)};
        common::AuthTime utc() const override { return now; }
        std::chrono::steady_clock::time_point monotonic() const override { return {}; }
    } manual_clock;
    using namespace netpacket::packets;
    AdminPacketSink sink;
    Options settings;
    settings.admin_world_store = root.string();
    settings.admin_user_ids = " admin ";
    Ports p(sink, settings, &manual_clock, &entropy);
    register_admin(p);
    p.start();
    const PeerKey client{SocketSide::client, test_peer(1), 1};
    const PeerKey zone_peer{SocketSide::zone, test_peer(2), 1};
    const PeerKey other_zone{SocketSide::zone, test_peer(3), 1};
    GatewaySession session{};
    session.client_peer = client;
    session.session_id = "session";
    session.user_id = "Admin";
    session.zone_peer = zone_peer;
    p.state.sessions.publish_session(std::make_shared<GatewaySession>(std::move(session)));
    auto *s = p.state.sessions.find_by_client(client);
    ASSERT_NE(s, nullptr);
    AdminRequestPacket request;
    request.request_id = "request";
    request.admin_user_id = "admin";
    request.operation = static_cast<int>(AdminOperation::get_capabilities);
    receive(p, client, request);
    ASSERT_EQ(sink.frames.size(), 1);
    EXPECT_EQ(sink.decode<AdminResultPacket>(0).error_code, "Unauthorized");
    s->user_id = "admin";
    s->is_development_token_session = true;
    receive(p, client, request);
    ASSERT_EQ(sink.frames.size(), 2);
    EXPECT_EQ(sink.decode<AdminResultPacket>(1).error_code, "Unauthorized");
    s->is_development_token_session = false;
    receive(p, client, request);
    ASSERT_EQ(sink.frames.size(), 3);
    EXPECT_EQ(sink.decode<AdminResultPacket>(2).message, "Capabilities");
    request.operation = static_cast<int>(AdminOperation::build_world);
    receive(p, client, request);
    ASSERT_EQ(sink.frames.size(), 4);
    EXPECT_EQ(sink.decode<AdminResultPacket>(3).error_code, "BuildUnavailable");
    EXPECT_FALSE(sink.decode<AdminResultPacket>(3).succeeded);

    auto zone = std::make_shared<ZoneConnection>();
    zone->peer = zone_peer;
    zone->zone_id = 2;
    zone->zone_name = "zone-a";
    zone->zone_manager_id = "manager-a";
    zone->boot_lifecycle_id = "boot-a";
    zone->zone_generation = 1;
    zone->connection_attempt = 1;
    zone->registration_reference.fill(std::byte{1});
    zone->host_generation = static_cast<std::int64_t>(p.state.generation);
    p.state.zones.publish_registration({"localhost", 1234}, zone);
    p.peer_is_connected = [&](PeerKey peer) { return peer == zone_peer; };
    request.operation = static_cast<int>(AdminOperation::get_snapshot);
    request.admin_user_id = "untrusted";
    receive(p, client, request);
    ASSERT_EQ(sink.frames.size(), 5);
    ASSERT_EQ(sink.frames[4].peer, zone_peer);
    auto command = sink.decode<ZoneAdminCommandPacket>(4);
    EXPECT_EQ(command.admin_user_id, "admin");
    EXPECT_EQ(command.target_zone_boot_lifecycle_id, "boot-a");
    EXPECT_EQ(command.command_nonce.size(), 32);

    ZoneAdminResultPacket reply;
    reply.request_id = request.request_id;
    reply.succeeded = true;
    reply.command_nonce = command.command_nonce + "x";
    receive(p, zone_peer, reply);
    reply.command_nonce = command.command_nonce;
    receive(p, other_zone, reply);
    ASSERT_EQ(sink.frames.size(), 5);
    receive(p, zone_peer, reply);
    ASSERT_EQ(sink.frames.size(), 6);
    EXPECT_TRUE(sink.decode<AdminResultPacket>(5).succeeded);
    receive(p, zone_peer, reply);
    EXPECT_EQ(sink.frames.size(), 6);

    sink.reject_zone = true;
    receive(p, client, request);
    ASSERT_EQ(sink.frames.size(), 7);
    EXPECT_EQ(sink.decode<AdminResultPacket>(6).error_code, "ZoneUnavailable");
    sink.reject_zone = false;
    receive(p, client, request);
    ASSERT_EQ(sink.frames.size(), 8);
    manual_clock.now += std::chrono::seconds(15);
    p.run(Stage::admin_timeout);
    ASSERT_EQ(sink.frames.size(), 9);
    EXPECT_EQ(sink.decode<AdminResultPacket>(8).error_code, "ZoneTimeout");

    s->current_zone_binding_nonce = "binding";
    AdminObjectStatePacket object;
    object.entity_id = 1;
    object.object_id = "object-a";
    object.prefab_id = "builtin/Cube";
    receive(p, other_zone, object);
    EXPECT_EQ(sink.frames.size(), 9);
    receive(p, zone_peer, object);
    ASSERT_EQ(sink.frames.size(), 10);
    EXPECT_EQ(sink.frames[9].peer, client);
    EXPECT_EQ(sink.frames[9].channel, 0);
    EXPECT_EQ(sink.frames[9].method, lnl::DeliveryMethod::reliable_ordered);
    const auto frame = sink.decode<NetworkPackets::Zone::ZoneFramePayloadPacket>(9);
    EXPECT_EQ(frame.binding_nonce, "binding");
    netpacket::NetDataWriter object_bytes;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(object_bytes, object));
    EXPECT_TRUE(std::ranges::equal(frame.payload, object_bytes.bytes()));
}
}
}
