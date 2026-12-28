#include <gtest/gtest.h>
#include <seamless/zone/admin_objects.hpp>
#include <seamless/zone/enemy_brain.hpp>
#include <seamless/zone/math.hpp>
#include <boost/json.hpp>
#include <seamless/zone/admin_world.hpp>
#include <cstdlib>
#include <seamless/zone/enemy_field.hpp>
#include <set>
#include <seamless/zone/physx_scene.hpp>
#include <seamless/zone/shape_ids.hpp>
#include <fstream>
#include <seamless/common/crypto.hpp>
namespace seamless::zone {
TEST(AdminRuntime, DefaultTuningDoesNotOverrideEnemyDefinitionValues) {
    EnemyRuntimeTuning value;
    value.clamp_values();
    EXPECT_EQ(value.max_health, -1);
    EXPECT_EQ(value.damage, -1);
    EXPECT_EQ(value.speed, -1.f);
    EXPECT_EQ(value.detection, -1.f);
    EXPECT_EQ(value.experience, -1);
}
class AdminBuiltin : public testing::TestWithParam<std::string> {};
TEST_P(AdminBuiltin, CreatesRegisteredPrimitiveWithRequestedTransform) {
    auto rotation = euler({10, 20, 30});
    const auto obj = create_admin_object(GetParam(), {2, 3, 4}, rotation, {2, 3, 4});
    ASSERT_TRUE(obj);
    EXPECT_EQ(obj->position.x, 2);
    EXPECT_EQ(obj->position.y, 3);
    EXPECT_EQ(obj->position.z, 4);
    EXPECT_EQ(obj->rotation.x, rotation.x);
    EXPECT_EQ(obj->rotation.y, rotation.y);
    EXPECT_EQ(obj->rotation.z, rotation.z);
    EXPECT_EQ(obj->rotation.w, rotation.w);
    EXPECT_EQ(obj->scale.x, 2);
    EXPECT_EQ(obj->scale.y, 3);
    EXPECT_EQ(obj->scale.z, 4);
}
INSTANTIATE_TEST_SUITE_P(AdminRuntime, AdminBuiltin,
                         testing::Values("Admin/Builtin/Cube", "Admin/Builtin/Sphere",
                                         "Admin/Builtin/Cylinder"));
TEST(AdminRuntime, RejectsUnregisteredKey) {
    EXPECT_FALSE(create_admin_object("Admin/Builtin/Unsafe", zero, {}, one));
}
} // namespace seamless::zone

namespace seamless::zone {
TEST(AdminRuntime, LoadIsAtomicAndDuplicateCommandsReplayOriginalRevisionWithNewNonce) {
    AdminWorldRuntime world("unused");
    AdminCatalog catalog;
    catalog.scenes.push_back({"Zone_Default", "Assets/client.unity", "Assets/server.unity"});
    int handle = 0, staged = 0, activated = 0, released = 0;
    AdminWorldHooks hooks;
    hooks.stage = [&](const AdminPlacement &p) -> std::optional<int> {
        ++staged;
        return p.object_id == "fail" ? std::nullopt : std::optional(++handle);
    };
    hooks.activate = [&](int, const AdminPlacement &) { ++activated; };
    hooks.release = [&](int, bool) { ++released; };
    hooks.tune = [](const AdminTuning &) { return 0; };
    world.configure("Zone_Default", "server", std::move(catalog), std::move(hooks));
    AdminCommand p{};
    p.request_id = "one";
    p.command_nonce = "n1";
    p.target_zone_name = "Zone_Default";
    p.target_zone_instance_id = "owner";
    p.target_zone_boot_lifecycle_id = "boot";
    p.operation = static_cast<int>(gameshared::AdminOperation::update_world_object);
    p.payload_json =
        R"({"ObjectId":"cube","Kind":0,"ZoneName":"Zone_Default","PrefabId":"Admin/Builtin/Cube"})";
    auto dispatch = [&] { return world.apply_admin_request(p, "owner", "boot", 500).value(); };
    auto first = dispatch();
    ASSERT_TRUE(first.succeeded) << first.error_code;
    EXPECT_EQ(first.world_revision, 1);
    p.command_nonce = "n2";
    auto again = dispatch();
    EXPECT_EQ(again.command_nonce, "n2");
    EXPECT_EQ(again.world_revision, 1);
    EXPECT_EQ(staged, 1);
    EXPECT_EQ(activated, 1);
    EXPECT_EQ(released, 0);
    p.payload_json += " ";
    EXPECT_EQ(dispatch().error_code, "RequestIdConflict");
    p.request_id = "two";
    EXPECT_EQ(dispatch().error_code, "RevisionConflict");
    p.operation = static_cast<int>(gameshared::AdminOperation::get_snapshot);
    p.request_id = "snap";
    p.payload_json = "{}";
    const auto snapshot = dispatch();
    ASSERT_TRUE(snapshot.succeeded);
    auto doc = boost::json::parse(snapshot.payload_json);
    auto &placements = doc.at("Placements").as_array();
    ASSERT_EQ(placements.size(), 1u);
    auto invalid = placements.front();
    invalid.at("ObjectId") = "fail";
    placements.push_back(invalid);
    p.request_id = "load";
    p.expected_revision = 1;
    p.operation = static_cast<int>(gameshared::AdminOperation::load_world);
    p.payload_json = boost::json::serialize(doc);
    EXPECT_EQ(dispatch().error_code, "LoadRejected");
    EXPECT_EQ(world.revision(), 1);
    EXPECT_EQ(activated, 1);
    EXPECT_EQ(released, 1);
    EXPECT_EQ(world.client_scene(), "Assets/client.unity");
}
} // namespace seamless::zone

namespace seamless::zone {
TEST(AdminRuntime, SaveLoadRoundTripAndUnavailableAssetsPreserveCurrentWorld) {
    using enum gameshared::AdminOperation;
    AdminWorldRuntime world("unused");
    AdminCatalog catalog;
    catalog.scenes.push_back({"Zone_Default", "Assets/client.unity", "Assets/server.unity"});
    AdminWorldHooks hooks;
    int released = 0;
    hooks.stage = [](const AdminPlacement &) { return std::optional<int>(1); };
    hooks.activate = [](int, const AdminPlacement &) {};
    hooks.release = [&](int, bool live) {
        if (live)
            ++released;
    };
    hooks.tune = [](const AdminTuning &) { return 0; };
    world.configure("Zone_Default", "server", std::move(catalog), std::move(hooks));
    AdminCommand cmd{};
    cmd.target_zone_name = "Zone_Default";
    cmd.target_zone_instance_id = "owner";
    cmd.target_zone_boot_lifecycle_id = "boot";
    cmd.command_nonce = "nonce";
    int count = 0;
    auto run = [&](gameshared::AdminOperation op, const std::string &payload) {
        cmd.operation = static_cast<int>(op);
        cmd.request_id = std::to_string(++count);
        cmd.expected_revision = world.revision();
        cmd.payload_json = payload;
        return world.apply_admin_request(cmd, "owner", "boot", 12345).value();
    };
    ASSERT_TRUE(
        run(update_world_object,
            R"({"ObjectId":"existing","ZoneName":"Zone_Default","Persistent":true,"PrefabId":"Admin/Builtin/Cube","PositionX":7})")
            .succeeded);
    auto saved = run(save_world, R"({"WorldId":"test"})");
    ASSERT_TRUE(saved.succeeded) << saved.error_code;
    auto doc = boost::json::parse(saved.payload_json);
    ASSERT_EQ(doc.at("Placements").as_array().size(), 1u);
    EXPECT_EQ(doc.at("WorldId").as_string(), "test");
    EXPECT_EQ(doc.at("SavedAtUnixMilliseconds").as_int64(), 12345);
    ASSERT_TRUE(run(delete_world_object, R"({"ObjectId":"existing"})").succeeded);
    doc.at("Revision") = 26;
    auto loaded = run(load_world, boost::json::serialize(doc));
    ASSERT_TRUE(loaded.succeeded) << loaded.error_code;
    const auto result = boost::json::parse(loaded.payload_json);
    EXPECT_EQ(result.at("Placements"), doc.at("Placements"));
    EXPECT_EQ(result.at("ZoneSpecifications"), doc.at("ZoneSpecifications"));
    ASSERT_EQ(world.revision(), 27);
    for (bool missing_enemy : {false, true}) {
        auto bad = doc;
        auto &item = bad.at("Placements").as_array().front().as_object();
        item["ObjectId"] = "replacement";
        item["Kind"] = missing_enemy ? 2 : 0;
        item["PrefabId"] = missing_enemy ? "Entity/Enemy01" : "Unknown/Prefab";
        item["EnemyDefinitionId"] = missing_enemy ? "missing-definition" : "";
        auto rejected = run(load_world, boost::json::serialize(bad));
        EXPECT_FALSE(rejected.succeeded);
        EXPECT_FALSE(rejected.error_code.empty());
        auto snapshot = boost::json::parse(run(get_snapshot, "{}").payload_json);
        EXPECT_EQ(snapshot.at("Placements"), doc.at("Placements"));
        EXPECT_EQ(world.revision(), 27);
        EXPECT_EQ(released, 1);
    }
}
} // namespace seamless::zone

namespace seamless::zone {
TEST(AdminRuntime, ExportedBuildCatalogContainsUniqueDefinitionsAndScenePair) {
    const char *path = std::getenv("ZONE_ADMIN_TEST_PACK");
    if (!path)
        GTEST_SKIP() << "Set ZONE_ADMIN_TEST_PACK to the exported DebugScene_PP pack.";
    const auto catalog = AdminCatalog::load(path);
    const auto pack = load_pack(path);
    ASSERT_GE(catalog.enemies.size(), 5u);
    std::set<std::string> ids;
    for (const auto &[id, asset] : catalog.enemies) {
        ASSERT_TRUE(ids.insert(id).second);
        ASSERT_TRUE(pack.assets.contains(asset));
    }
    ASSERT_EQ(load_enemy_definition(pack, catalog.definition("enemy01")).prefab, "Entity/Enemy01");
    EXPECT_TRUE(catalog.definition("../../outside").empty());
    EXPECT_TRUE(std::any_of(catalog.scenes.begin(), catalog.scenes.end(), [](const auto &s) {
        return s.client_scene == "Assets/_Client/Scenes/DebugScene.unity" &&
               s.server_scene == "Assets/_Server/Scenes/DebugScene_PP.unity";
    }));
}
} // namespace seamless::zone

namespace seamless::zone {
TEST(AdminRuntime, PendingNpcPermitsSnapshotsAndRejectsMutationsUntilCompletionOrTwelveSeconds) {
    using namespace std::chrono_literals;
    using enum gameshared::AdminOperation;
    AdminWorldRuntime world{"unused"};
    AdminCatalog catalog;
    catalog.enemies.emplace_back("enemy01", "asset");
    AdminWorldHooks hooks;
    std::promise<AdminNpcAsset> pending;
    int activated = 0;
    hooks.prepare_npc = [&](const auto &asset) {
        EXPECT_EQ(asset, "asset");
        return pending.get_future().share();
    };
    hooks.stage = [](const AdminPlacement &) { return std::optional<int>{1}; };
    hooks.activate = [&](int, const AdminPlacement &) { ++activated; };
    hooks.release = [](int, bool) {};
    world.configure("Zone_Default", "server", std::move(catalog), std::move(hooks));
    AdminCommand p{};
    p.request_id = "spawn";
    p.command_nonce = "nonce";
    p.target_zone_name = "Zone_Default";
    p.target_zone_instance_id = "owner";
    p.target_zone_boot_lifecycle_id = "boot";
    p.operation = static_cast<int>(spawn_npc);
    p.payload_json = R"({"Kind":1,"ObjectId":"npc","EnemyDefinitionId":"enemy01"})";
    std::optional<AdminResult> result;
    auto origin = AdminClock::time_point{};
    auto deliver = [&](const auto &reply) { result = reply; };
    ASSERT_FALSE(world.apply_admin_request(p, "owner", "boot", 0, deliver, origin).has_value());
    auto blocked = world.apply_admin_request(p, "owner", "boot", 0);
    ASSERT_TRUE(blocked);
    EXPECT_EQ(blocked->error_code, "MutationInFlight");
    auto read = p;
    read.operation = static_cast<int>(get_snapshot);
    read.request_id = "snapshot";
    ASSERT_TRUE(world.apply_admin_request(read, "owner", "boot", 0)->succeeded);
    world.poll_spawn(origin + 11999ms);
    ASSERT_FALSE(result);
    world.poll_spawn(origin + 12s);
    ASSERT_TRUE(result);
    EXPECT_EQ(result->error_code, "SpawnTimedOut");
    pending.set_value({true, origin + 13s});
    world.poll_spawn(origin + 13s);
    EXPECT_EQ(activated, 0);
    EXPECT_EQ(world.apply_admin_request(p, "owner", "boot", 0)->error_code, "SpawnTimedOut");
    pending = std::promise<AdminNpcAsset>();
    p.request_id = "retry";
    result.reset();
    ASSERT_FALSE(world.apply_admin_request(p, "owner", "boot", 0, deliver, origin + 14s));
    pending.set_value({true, origin + 15s});
    world.poll_spawn(origin + 15s);
    ASSERT_TRUE(result);
    EXPECT_TRUE(result->succeeded);
    EXPECT_EQ(activated, 1);
    EXPECT_EQ(world.revision(), 1);
    pending = std::promise<AdminNpcAsset>();
    p.request_id = "unavailable";
    p.expected_revision = 1;
    result.reset();
    ASSERT_FALSE(world.apply_admin_request(p, "owner", "boot", 0, deliver, origin + 16s));
    pending.set_exception(std::make_exception_ptr(std::runtime_error("fixture load failure")));
    world.poll_spawn(origin + 17s);
    ASSERT_TRUE(result);
    EXPECT_EQ(result->error_code, "SpawnRejected");
    EXPECT_EQ(result->message, "NPC の生成に失敗しました。");
    EXPECT_EQ(activated, 1);
    EXPECT_EQ(world.revision(), 1);
}
} // namespace seamless::zone

namespace seamless::zone {
namespace {
boost::json::value unity_admin_record(){
    std::ifstream input(std::filesystem::path(__FILE__).parent_path()/"admin_world_unity.json");
    if(!input)throw std::runtime_error("Missing Unity admin world recording");
    return boost::json::parse(std::string(std::istreambuf_iterator<char>(input),{}));
}
}
TEST(AdminRuntime, ColliderLifetimeMatchesUnityAdminWorldRecording) {
    PhysxScene physics;
    AdminColliders colliders(physics);
    const auto distances = [&] {
        std::vector<float> hits;
        QueryFilter filter{~0u};
        if (auto first = physics.ray({0, 423, -321}, {1, 0, 0}, 12, filter)) {
            hits.push_back(first->distance);
            filter.ignore = first->shape;
            if (auto other = physics.ray({0, 423, -321}, {1, 0, 0}, 12, filter))
                hits.push_back(other->distance);
        }
        return hits;
    };
    auto cube = [](float x) {
        return create_admin_object("Admin/Builtin/Cube", {x, 423, -321}, {}, {2, 1, 1}).value();
    };
    const auto record=unity_admin_record();
    const auto& samples=record.at("samples").as_array();
    std::size_t index=0;
    auto check=[&](std::string_view phase){
        ASSERT_LT(index,samples.size());
        const auto& expected=samples[index++];
        ASSERT_EQ(expected.at("phase").as_string(),phase);
        const auto hits=distances();
        for(const auto field:{"beforeSync","afterSync"}){
            const auto& values=expected.at(field).as_array();
            ASSERT_EQ(hits.size(),values.size())<<phase;
            for(std::size_t n=0;n<hits.size();++n)EXPECT_FLOAT_EQ(hits[n],values[n].to_number<float>())<<phase;
        }
    };
    ASSERT_TRUE(colliders.publish(1,cube(3)));check("startup");
    colliders.destroy(1);ASSERT_TRUE(colliders.publish(2,cube(8)));check("replace");
    colliders.finish_frame();check("next-frame");
    colliders.destroy(2);check("delete");
    colliders.finish_frame();check("next-frame-after-delete");
    ASSERT_TRUE(colliders.publish(3,cube(8)));check("restore");
    EXPECT_EQ(index,samples.size());
}
} // namespace seamless::zone

namespace seamless::zone {
TEST(AdminRuntime, StartupEditAndSaveMatchRecordedUnityDocument) {
    namespace json = boost::json;
    const auto record=unity_admin_record();
    auto expected = record.at("saved");
    auto startup = expected;
    startup.at("Placements").as_array().front().at("PositionX") = 3.0;
    auto path = std::filesystem::temp_directory_path() / common::make_guid().value();
    struct Cleanup {
        std::filesystem::path path;
        ~Cleanup() {
            std::error_code ec;
            std::filesystem::remove(path, ec);
        }
    } cleanup{path};
    {
        std::ofstream output(path);
        output << json::serialize(startup);
        ASSERT_TRUE(output);
    }
    AdminWorldRuntime world(path);
    AdminWorldHooks hooks;
    hooks.stage = [](const AdminPlacement &) { return std::optional<int>{1}; };
    hooks.activate = [](int, const AdminPlacement &) {};
    hooks.release = [](int, bool) {};
    world.configure("Zone_Default", "DebugScene_PP", {}, std::move(hooks));
    std::string error;
    ASSERT_TRUE(world.load_world(error)) << error;
    ASSERT_EQ(world.revision(), expected.at("Revision").as_int64());
    AdminCommand cmd{};
    cmd.target_zone_name = "Zone_Default";
    cmd.target_zone_instance_id = "owner";
    cmd.target_zone_boot_lifecycle_id = "boot";
    cmd.command_nonce = "nonce";
    cmd.request_id = "upsert";
    cmd.operation = static_cast<int>(gameshared::AdminOperation::update_world_object);
    cmd.expected_revision = world.revision();
    cmd.payload_json = json::serialize(expected.at("Placements").as_array().front());
    const auto now = expected.at("SavedAtUnixMilliseconds").as_int64();
    auto edit = world.apply_admin_request(cmd, "owner", "boot", now);
    ASSERT_TRUE(edit->succeeded) << edit->error_code;
    cmd.request_id = "save";
    cmd.operation = static_cast<int>(gameshared::AdminOperation::save_world);
    cmd.expected_revision = world.revision();
    cmd.payload_json = R"({"WorldId":"test"})";
    auto save = world.apply_admin_request(cmd, "owner", "boot", now);
    ASSERT_TRUE(save->succeeded) << save->error_code;
    // ExecuteUpsert increments once; TryApplyDocument in the recorder preserves max(existing, document).
    expected.at("Revision") = 27;
    expected.at("SourceRevision") = 27;
    EXPECT_EQ(json::parse(save->payload_json), expected);
}
} // namespace seamless::zone
