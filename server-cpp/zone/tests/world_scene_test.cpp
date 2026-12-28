#include <seamless/zone/world_scene.hpp>
#include <seamless/zone/math.hpp>
#include <gtest/gtest.h>
#include <bit>
using namespace seamless::zone;
namespace {
using O = boost::json::object;
using A = boost::json::array;
world_node node(std::string id, float x = 0) {
    world_node n{};
    n.id = id;
    n.scope = "scene";
    n.active_in_hierarchy = n.active = true;
    n.matrix = {1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
    n.properties["rotation"] = A{0, 0, 0, 1};
    return n;
}
world_shape shape(std::string id, std::string type, O data) {
    return {id, type, "", true, false, .01f, std::move(data)};
}
world_pack pack() {
    world_pack p;
    p.manifest["scenes"] = A{O{{"guid", "scene"}, {"origin", A{100, 0, 0}}}};
    return p;
}
world_chunk words(unsigned kind, unsigned stride, std::initializer_list<unsigned> values) {
    world_chunk c{kind, static_cast<unsigned>(values.size() * 4 / stride), stride, {}};
    for (auto u : values)
        for (unsigned i = 0; i < 4; ++i)
            c.bytes.push_back(static_cast<std::uint8_t>(u >> (8 * i)));
    return c;
}
unsigned f(float v) { return std::bit_cast<unsigned>(v); }
void mesh_data(world_pack &p) {
    p.geometry.push_back(words(1, 12, {0, 0, 0, 0, 0, f(1), f(1), 0, 0, 0, f(-1), 0}));
    p.geometry.push_back(words(2, 12, {0, 1, 2}));
    p.assets["m"] = O{{"vertex", 0}, {"triangle", 1}};
}
world_shape mesh(std::string id, bool convex = false) {
    return shape(id, "MeshCollider", {{"mesh", "m"}, {"convex", convex}, {"cooking", 30}});
}
TEST(WorldScene, SharedMeshAndNestedAffine) {
    auto p = pack();
    mesh_data(p);
    auto n = node("a");
    n.shapes = {mesh("floor")};
    p.nodes[n.id] = n;
    n = node("b", 5);
    n.parent = "a";
    n.matrix[0] = 2;
    n.matrix[2] = .75f;
    n.matrix[11] = 1;
    n.shapes = {mesh("slope")};
    p.nodes[n.id] = n;
    n = node("c", 10);
    n.matrix[0] = -1;
    n.shapes = {mesh("mirrored", true)};
    p.nodes[n.id] = n;
    PhysxScene s;
    auto r = build_scene(p, s);
    ASSERT_TRUE(r) << r.error;
    EXPECT_EQ(r.meshes_cooked, 2u);
    EXPECT_EQ(r.counts.at("TriangleMesh"), 2u);
    EXPECT_EQ(r.counts.at("ConvexMesh"), 1u);
    auto ray = s.ray({5.7f, 2, 1.25f}, down, 5, {~0u});
    ASSERT_TRUE(ray);
    EXPECT_EQ(ray->shape, r.ids.at("slope"));
    EXPECT_NEAR(ray->distance, 2, .001);
    auto sweep = s.sweep({{9.8f, 2, .2f}, {9.8f, 2.5f, .2f}, .1f}, down, 5, {~0u});
    ASSERT_TRUE(sweep);
    EXPECT_NEAR(sweep->distance, 1.9, .001);
}
TEST(WorldScene, RuntimeHierarchyAndEmptyArrow) {
    auto p = pack();
    auto root = node("root", 8);
    root.scope = "Entity/Enemy";
    p.prefabs[root.scope] = root.id;
    root.shapes = {shape("caps", "CapsuleCollider",
                         {{"center", A{0, 1, 0}}, {"radius", .25}, {"height", 2}, {"direction", 1}})};
    p.nodes[root.id] = root;
    auto child = node("child", 10);
    child.parent = root.id;
    child.scope = root.scope;
    child.layer = 3;
    child.shapes = {shape("eye", "SphereCollider", {{"center", A{0, 0, 0}}, {"radius", .5}})};
    child.shapes[0].trigger = true;
    p.nodes[child.id] = child;
    auto arrow = node("arrow");
    arrow.scope = "Entity/Arrow";
    p.nodes[arrow.id] = arrow;
    p.prefabs[arrow.scope] = arrow.id;
    PhysxScene s;
    auto empty = register_prefab(p, s, arrow.scope, {2}, {});
    ASSERT_TRUE(empty);
    EXPECT_TRUE(empty.registered.empty());
    auto enemy = register_prefab(p, s, root.scope, {42}, {{30, 0, 0}, {}});
    ASSERT_TRUE(enemy) << enemy.error;
    auto ray = s.ray({30, 4, 0}, down, 5, {~0u});
    ASSERT_TRUE(ray);
    EXPECT_NEAR(ray->distance, 2, .001);
    EXPECT_FALSE(s.ray({32, 4, 0}, down, 6, {8}));
    ray = s.ray({32, 4, 0}, down, 6, {8, {}, true});
    ASSERT_TRUE(ray);
    EXPECT_EQ(ray->shape, runtime_shape_id("entity/42/eye"));
    ASSERT_TRUE(move_prefab(s, enemy, {{40, 0, 0}, {}}));
    s.sync_transforms();
    EXPECT_FALSE(s.ray({30, 4, 0}, down, 5, {~0u}));
    EXPECT_TRUE(s.ray({40, 4, 0}, down, 5, {~0u}));
    remove_prefab(s, enemy);
    EXPECT_FALSE(s.ray({40, 4, 0}, down, 5, {~0u}));
}
TEST(WorldScene, TerrainHoleAndBox) {
    auto p = pack();
    p.geometry = {words(4, 4, {0, 0, 0, 0, 0, 0, 0, 0, 0}), {5, 1, 1, {2}}, words(6, 4, {0, 0, 0, 0})};
    p.assets["t"] = O{{"size", A{2, 4, 2}}, {"n", 3}, {"height", 0}, {"holes", 1}, {"centerHeight", 2}};
    auto n = node("terrain");
    n.shapes = {shape("t", "TerrainCollider", {{"terrain", "t"}})};
    p.nodes[n.id] = n;
    n = node("wall", -3);
    n.matrix[0] = -3;
    n.matrix[5] = 2;
    n.shapes = {shape("b", "BoxCollider", {{"center", A{1, 0, 0}}, {"size", A{1, 1, 1}}})};
    p.nodes[n.id] = n;
    n.id = "off";
    n.shapes[0].id = "off";
    n.active_in_hierarchy = false;
    n.matrix[7] = 4;
    p.nodes[n.id] = n;
    PhysxScene s;
    auto r = build_scene(p, s);
    ASSERT_TRUE(r) << r.error;
    EXPECT_FALSE(s.ray({1.5f, 2, .5f}, down, 4, {~0u}));
    EXPECT_TRUE(s.ray({.5f, 2, .5f}, down, 4, {~0u}));
    auto hit = s.ray({-6, 8, 0}, down, 10, {~0u});
    ASSERT_TRUE(hit);
    EXPECT_NEAR(hit->distance, 7, .001);
    EXPECT_EQ(r.registered.at("off"), "disabled");
}
TEST(WorldScene, RollsBackOnLaterFailure) {
    auto p = pack();
    auto n = node("a");
    n.shapes = {shape("box", "BoxCollider", {{"center", A{0, 0, 0}}, {"size", A{1, 1, 1}}}), mesh("bad")};
    p.nodes[n.id] = n;
    PhysxScene s;
    auto r = build_scene(p, s);
    EXPECT_FALSE(r);
    EXPECT_NE(r.error.find("bad"), std::string::npos);
    EXPECT_FALSE(s.ray({0, 2, 0}, down, 4, {~0u}));
}
} // namespace
TEST(WorldScene, MirroredTriangleReusesCookAndSdkFrontFace) {
    auto p = pack();
    mesh_data(p);
    auto a = node("a");
    a.shapes = {mesh("a-shape")};
    p.nodes[a.id] = a;
    auto b = node("b", 4);
    b.matrix[0] = -1;
    b.shapes = {mesh("b-shape")};
    p.nodes[b.id] = b;
    PhysxScene s;
    auto r = build_scene(p, s);
    ASSERT_TRUE(r) << r.error;
    EXPECT_EQ(r.meshes_cooked, 1u);
    auto h = s.ray({3.8f, 1, .2f}, down, 2, {~0u});
    ASSERT_TRUE(h);
    EXPECT_GT(h->normal.y, .99);
    EXPECT_FALSE(s.ray({4.2f, 1, .2f}, down, 2, {~0u}));
    EXPECT_FALSE(s.ray({3.8f, -1, .2f}, up, 2, {~0u}));
}

TEST(WorldScene, CenterHeightsSelectEachDiagonal) {
    for (bool diagonal : {false, true}) {
        auto p = pack();
        p.geometry = {words(4, 4, {0, f(.1f), f(.3f), f(.7f)}),
                      {5, 1, 1, {0}},
                      words(6, 4, {f(diagonal ? 3.5f : 2.f)})};
        p.assets["t"] = O{{"size", A{1, 10, 1}}, {"n", 2}, {"height", 0}, {"holes", 1}, {"centerHeight", 2}};
        auto n = node("terrain");
        n.shapes = {shape("t", "TerrainCollider", {{"terrain", "t"}})};
        p.nodes[n.id] = n;
        PhysxScene s;
        auto r = build_scene(p, s);
        ASSERT_TRUE(r) << r.error;
        auto hit = s.ray({.5f, 10, .5f}, down, 20, {~0u});
        ASSERT_TRUE(hit);
        EXPECT_NEAR(hit->point.y, diagonal ? 3.5f : 2.f, .0004);
    }
}
TEST(WorldScene, PrefabRootRotationAndChildCenter) {
    auto p = pack();
    auto root = node("root", 100);
    root.scope = "Entity/Player";
    auto rotation = euler({0, 90, 0});
    root.properties["rotation"] = A{rotation.x, rotation.y, rotation.z, rotation.w};
    p.nodes[root.id] = root;
    p.prefabs[root.scope] = root.id;
    auto child = node("child");
    child.parent = root.id;
    child.scope = root.scope;
    // Parent Y=90 and X scale=2. Child is one unit along local X, center another half unit along X.
    child.matrix = {0, 0, 1, 100, 0, 1, 0, 0, -2, 0, 0, -2, 0, 0, 0, 1};
    child.shapes = {shape("child-box", "BoxCollider", {{"center", A{.5, 0, 0}}, {"size", A{1, 2, .5}}})};
    p.nodes[child.id] = child;
    PhysxScene s;
    auto r = register_prefab(p, s, root.scope, {4}, {{5, 0, 0}, {}});
    ASSERT_TRUE(r) << r.error;
    auto hit = s.ray({8.75f, 4, 0}, down, 10, {~0u});
    ASSERT_TRUE(hit);
    EXPECT_NEAR(hit->distance, 3, .001);
    EXPECT_FALSE(s.ray({5, 4, 0}, down, 10, {~0u}));
}
TEST(WorldScene, ReflectedConvexSharesNativeHullAcrossAllQueries) {
    auto p = pack();
    mesh_data(p);
    auto a = node("a");
    a.shapes = {mesh("a-shape", true)};
    p.nodes[a.id] = a;
    auto b = node("b", 4);
    b.matrix[0] = -1;
    b.shapes = {mesh("b-shape", true)};
    p.nodes[b.id] = b;
    PhysxScene s;
    auto r = build_scene(p, s);
    ASSERT_TRUE(r) << r.error;
    EXPECT_EQ(r.meshes_cooked, 1u);
    auto hit = s.ray({3.8f, 2, .2f}, down, 4, {~0u});
    ASSERT_TRUE(hit);
    EXPECT_NEAR(hit->distance, 2, .001);
    EXPECT_GT(hit->normal.y, .99f);
    EXPECT_FALSE(s.ray({3.8f, -.1f, .2f}, up, 4, {~0u}));
    EXPECT_TRUE(s.overlaps({{3.8f, -.1f, .2f}, {3.8f, -.2f, .2f}, .05f}, {~0u}));
    ShapeId ids[2];
    EXPECT_EQ(s.oriented_box_overlaps({3.8f, -.1f, .2f}, {.02f, .02f, .02f}, {}, {~0u}, ids), 1u);
    Hit hits[2];
    ASSERT_EQ(s.sphere_hits({3.8f, 2, .2f}, .1f, down, 4, {~0u}, hits), 1u);
    EXPECT_NEAR(hits[0].distance, 1.9, .001);
    EXPECT_FALSE(s.sweep({{3.8f, -.1f, .2f}, {3.8f, -.2f, .2f}, .05f}, up, 3, {~0u}));
}
TEST(WorldScene, SelectsOneSceneWithPackGlobalIds) {
    auto p = pack();
    p.manifest.at("scenes").as_array().push_back(O{{"guid", "west"}});
    auto east = node("east-root");
    east.shapes = {shape("z-box", "BoxCollider", {{"center", A{0, 0, 0}}, {"size", A{1, 1, 1}}})};
    auto west = east;
    west.scope = "west";
    west.id = "west-root";
    west.shapes.front().id = "a-box";
    west.matrix[7] = 8;
    p.nodes[east.id] = east;
    p.nodes[west.id] = west;
    PhysxScene s;
    EXPECT_FALSE(build_scene(p, s));
    auto r = build_scene(p, s, east.scope);
    ASSERT_TRUE(r) << r.error;
    EXPECT_EQ(r.ids.at("z-box").value, 2u);
    EXPECT_EQ(r.ids.at("a-box").value, 1u);
    EXPECT_EQ(r.skipped.at("a-box"), "other scene");
    auto h = s.ray({0, 10, 0}, down, 15, {~0u});
    ASSERT_TRUE(h);
    EXPECT_FLOAT_EQ(h->distance, 9.5f);
}
TEST(WorldScene, AdminScaleReplacesAuthoredScaleForChildOffsetAndGeometry) {
    auto p = pack();
    auto root = node("root");
    root.scope = "Entity/AdminNpc";
    root.properties["position"] = A{0,0,0};
    root.properties["scale"] = A{.7,.7,.7};
    root.matrix[0] = root.matrix[5] = root.matrix[10] = .7f;
    p.prefabs[root.scope] = root.id;
    p.nodes[root.id] = root;
    auto child = node("child");
    child.scope = root.scope;
    child.parent = root.id;
    child.properties["position"] = A{1,0,0};
    child.properties["scale"] = A{1,1,1};
    child.shapes = {shape("box", "BoxCollider", {{"center", A{.5,0,0}}, {"size", A{1,2,1}}})};
    p.nodes[child.id] = child;
    PhysxScene scene;
    auto instance = register_prefab(p, scene, root.scope, {5}, {{10,0,0}, {}}, {2,3,1});
    ASSERT_TRUE(instance) << instance.error;
    auto hit = scene.ray({13.9f,5,0}, down, 8, {~0u});
    ASSERT_TRUE(hit);
    EXPECT_NEAR(hit->distance, 2.f, .001f);
    EXPECT_FALSE(scene.ray({11.9f,5,0}, down, 8, {~0u}));
}

TEST(WorldScene, InactiveInstanceAncestorAndDisabledColliderStayOutOfQueries) {
    auto p = pack();
    auto root = node("parent");
    auto child = node("child");
    root.scope = child.scope = "Entity/Test";
    root.active_in_hierarchy = child.active_in_hierarchy = false;
    p.prefabs[root.scope] = root.id;
    child.parent = root.id;
    child.shapes = {shape("box", "BoxCollider", {{"center", A{0,0,0}}, {"size", A{1,1,1}}})};
    for (bool parent_active : {false,true}) for (bool child_active : {false,true})
        for (bool enabled : {false,true}) {
            root.active = parent_active;
            child.active = child_active;
            child.shapes.front().enabled = enabled;
            p.nodes[root.id] = root;
            p.nodes[child.id] = child;
            PhysxScene scene;
            ASSERT_TRUE(register_prefab(p, scene, root.scope, {1}, {}));
            EXPECT_EQ(scene.ray({0,2,0}, down, 4, {~0u}).has_value(), parent_active && child_active && enabled);
        }
}

class ShippedPrefab : public testing::TestWithParam<const char*> {};
TEST_P(ShippedPrefab, InstantiatedShapesAnswerQueriesInBothRegistrationPaths) {
    const auto *directory = std::getenv(GetParam());
    if (!directory || !*directory) GTEST_SKIP() << "Mount the exported v6 pack and set " << GetParam();
    const auto p = load_pack(directory);
    ASSERT_EQ(p.prefabs.size(), 10u);
    for (const auto &[key, root] : p.prefabs) for (bool scaled : {false,true}) {
        SCOPED_TRACE(key + (scaled ? " scaled" : " authored"));
        PhysxScene scene;
        const Pose spawn{{7,3,5}, {}};
        auto instance = scaled ? register_prefab(p,scene,key,{1},spawn,{2,3,1})
                               : register_prefab(p,scene,key,{1},spawn);
        ASSERT_TRUE(instance) << instance.error;
        if (key == "Entity/Arrow") {
            EXPECT_TRUE(instance.registered.empty());
            EXPECT_FALSE(scene.ray({7,12,5},down,20,{~0u}));
            continue;
        }
        ASSERT_EQ(instance.registered.size(), 1u);
        const auto &[name,status] = *instance.registered.begin();
        EXPECT_EQ(status, "enabled");
        const auto id = instance.ids.at(name);
        const auto bound = scene.bounds(id);
        ASSERT_TRUE(bound);
        const auto center = ((*bound)[0] + (*bound)[1]) * .5f;
        const Vec3 origin{center.x, (*bound)[1].y + 1, center.z};
        const auto hit = scene.ray(origin,down,(*bound)[1].y - (*bound)[0].y + 2,{~0u});
        ASSERT_TRUE(hit);
        EXPECT_EQ(hit->shape, id);
        Hit hits[2];
        EXPECT_EQ(scene.sphere_hits(origin,.05f,down,origin.y-center.y+1,{~0u},hits),1u);
        ShapeId overlaps[2];
        EXPECT_EQ(scene.oriented_box_overlaps(center,{.1f,.1f,.1f},{},{~0u},overlaps),1u);
        remove_prefab(scene,instance);
        EXPECT_FALSE(scene.ray(origin,down,10,{~0u}));
    }
}
INSTANTIATE_TEST_SUITE_P(V6, ShippedPrefab, testing::Values(
    "ZONE_TEST_STARTERTOWN_PACK","ZONE_ADMIN_TEST_PACK","ZONE_TEST_ADVENTURE_PACK"));
