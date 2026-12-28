#include <seamless/zone/physx_scene.hpp>
#include <gtest/gtest.h>
using namespace seamless::zone;
namespace {
Collider wall(unsigned id, float x) {
    Collider c;
    c.id = {id};
    c.pose.position = {x, 0, 0};
    c.geometry = Box{{.5f, 4, 4}};
    return c;
}
constexpr QueryFilter all{~0u};
TEST(PhysicsQueries, InitialOverlapLeavesNextWall) {
    PhysxScene scene;
    ASSERT_TRUE(scene.add(wall(1, 0)));
    ASSERT_TRUE(scene.add(wall(2, 4)));
    Capsule c{{0, -1, 0}, {0, 1, 0}, .25f};
    EXPECT_TRUE(scene.overlaps(c, all));
    auto ray = scene.ray({}, {1, 0, 0}, 10, all);
    ASSERT_TRUE(ray);
    EXPECT_EQ(ray->shape.value, 2u);
    EXPECT_FLOAT_EQ(ray->distance, 3.5f);
    auto sweep = scene.sweep(c, {1, 0, 0}, 10, all);
    ASSERT_TRUE(sweep);
    EXPECT_EQ(sweep->shape.value, 2u);
    EXPECT_NEAR(sweep->distance, 3.25f, .0001f);
    EXPECT_NEAR(sweep->normal.x, -1, .0001);
    Hit hits[3];
    ASSERT_EQ(scene.sphere_hits({}, .25f, {1, 0, 0}, 10, all, hits), 1u);
    EXPECT_EQ(hits[0].shape.value, 2u);
}
TEST(PhysicsQueries, FiltersAndSync) {
    PhysxScene scene;
    auto c = wall(1, 2);
    c.trigger = true;
    c.layer = 2;
    ASSERT_TRUE(scene.add(c));
    ShapeId hits[1];
    QueryFilter filter{4, {}, true};
    auto count = [&](QueryFilter q) {
        return scene.oriented_box_overlaps({2, 0, 0}, {1, 1, 1}, {}, q, hits);
    };
    EXPECT_EQ(count(all), 0u);
    EXPECT_EQ(count(filter), 1u);
    EXPECT_EQ(count({2, {}, true}), 0u);
    EXPECT_EQ(count({4, c.id, true}), 0u);
    ASSERT_TRUE(scene.stage_pose(c.id, {{12, 0, 0}, {}}));
    EXPECT_EQ(count(filter), 1u);
    scene.fixed_boundary();
    EXPECT_EQ(count(filter), 0u);
}
TEST(PhysicsQueries, TerrainAndHoles) {
    for (bool hole : {false, true}) {
        PhysxScene scene;
        Collider c;
        c.geometry = Heightfield{2, {1, 10, 1}, {0, .1f, .3f, .7f}, {static_cast<unsigned char>(hole)}, {0}};
        ASSERT_TRUE(scene.add(c));
        auto h = scene.ray({.01f, 10, .99f}, {0, -1, 0}, 20, all);
        if (hole)
            EXPECT_FALSE(h);
        else {
            ASSERT_TRUE(h);
            EXPECT_NEAR(h->point.y, 3, .1);
        }
    }
}
} // namespace
#include <seamless/zone/math.hpp>
TEST(PhysicsQueries, SlopesBothSidesOfSixty) {
    for (float degrees : {59.f, 61.f}) {
        PhysxScene scene;
        Collider floor;
        floor.pose.rotation = euler({0, 0, degrees});
        floor.geometry = Box{{6, .05f, 6}};
        ASSERT_TRUE(scene.add(floor));
        auto h = scene.ray({0, 4, 0}, {0, -1, 0}, 10, all);
        ASSERT_TRUE(h);
        float ny = std::cos(degrees * deg_to_rad);
        EXPECT_NEAR(h->normal.y, ny, .00001);
        EXPECT_NEAR(h->point.y, .05f / ny, .0001);
        EXPECT_EQ(h->normal.y >= .5f, degrees < 60);
    }
}
TEST(PhysicsQueries, NarrowCornerAndCeiling) {
    PhysxScene scene;
    ASSERT_TRUE(scene.add(wall(1, 1)));
    ASSERT_TRUE(scene.add(wall(2, -1)));
    Collider end = wall(3, 0);
    end.pose.position = {0, 0, 2};
    end.pose.rotation = euler({0, 90, 0});
    ASSERT_TRUE(scene.add(end));
    Collider ceiling = wall(4, 0);
    ceiling.pose.position = {0, 2, 0};
    ceiling.geometry = Box{{4, .25f, 4}};
    ASSERT_TRUE(scene.add(ceiling));
    Capsule c{{0, -.5f, 0}, {0, .5f, 0}, .25f};
    EXPECT_FALSE(scene.overlaps(c, all));
    auto h = scene.sweep(c, up, 4, all);
    ASSERT_TRUE(h);
    EXPECT_NEAR(h->distance, 1, .0001);
    h = scene.sweep(c, right, 4, all);
    ASSERT_TRUE(h);
    EXPECT_NEAR(h->distance, .25, .0001);
    h = scene.sweep(c, forward, 4, all);
    ASSERT_TRUE(h);
    EXPECT_NEAR(h->distance, 1.25, .0001);
}
TEST(PhysicsQueries, ScaledMeshesAndBackfaces) {
    for (float sign : {1.f, -1.f}) {
        PhysxScene scene;
        Collider c;
        c.scale = {2 * sign, 1, 3};
        c.geometry = Mesh{{{0, 0, 0}, {0, 0, 1}, {1, 0, 0}}, {0, 1, 2}};
        ASSERT_TRUE(scene.add(c));
        auto h = scene.ray({.5f * sign, sign, .5f}, {0, -sign, 0}, 2, all);
        ASSERT_TRUE(h);
        EXPECT_NEAR(h->distance, 1, .00001);
        EXPECT_EQ(h->face, 0u);
        EXPECT_FALSE(scene.ray({.5f * sign, -sign, .5f}, {0, sign, 0}, 2, all));
    }
}
TEST(PhysicsQueries, PrimitiveAndConvexRegistration) {
    PhysxScene scene;
    Collider c;
    c.geometry = Sphere{1};
    c.scale = {1, 2, 1};
    ASSERT_TRUE(scene.add(c));
    auto h = scene.ray({0, 4, 0}, down, 8, all);
    ASSERT_TRUE(h);
    EXPECT_FLOAT_EQ(h->distance, 2);
    ASSERT_TRUE(scene.remove(c.id));
    c.geometry = LocalCapsule{.5f, 1, 1};
    ASSERT_TRUE(scene.add(c));
    h = scene.ray({0, 4, 0}, down, 8, all);
    ASSERT_TRUE(h);
    EXPECT_FLOAT_EQ(h->distance, 1);
    ASSERT_TRUE(scene.remove(c.id));
    c.geometry = Mesh{{{0, 0, 0}, {0, 0, 1}, {1, 0, 0}, {0, 1, 0}}, {}, true};
    ASSERT_TRUE(scene.add(c));
    h = scene.ray({.2f, -2, .2f}, up, 4, all);
    ASSERT_TRUE(h);
    EXPECT_NEAR(h->distance, 2, .001);
}
TEST(PhysicsQueries, BothTerrainTrianglesAndDiagonalRecipe) {
    for (bool diagonal : {false, true}) {
        PhysxScene scene;
        Collider c;
        c.geometry =
            Heightfield{2, {1, 10, 1}, {0, .1f, .3f, .7f}, {0}, {static_cast<unsigned char>(diagonal)}};
        ASSERT_TRUE(scene.add(c));
        for (float x : {.2f, .8f})
            for (float z : {.3f, .7f}) {
                float predicted = x + 3 * z + 3 * (diagonal ? std::min(x, z) : std::max(0.f, x + z - 1));
                auto h = scene.ray({x, 10, z}, down, 20, all);
                ASSERT_TRUE(h);
                EXPECT_NEAR(h->point.y, predicted, .0004f);
            }
    }
}
TEST(PhysicsQueries, TerrainPreservesUnityHeightCodeAndHidesSdkTriangle) {
    PhysxScene scene;
    Collider c;
    constexpr float height = 5778.f / 32766.f; // West pack sample, from GetHeights.
    c.geometry = Heightfield{2, {2, 180, 2}, {height, height, height, height}, {0}, {0}};
    ASSERT_TRUE(scene.add(c));
    const auto hit = scene.ray({.3f, 40, .2f}, down, 20, all);
    ASSERT_TRUE(hit);
    EXPECT_NEAR(hit->point.y, 180.f * height, .00001f);
    EXPECT_EQ(hit->face, UINT32_MAX);
    EXPECT_LT(hit->sdk_face, 2u);
}
TEST(PhysicsQueries, BoundedMultiHitAndEnabled) {
    PhysxScene scene;
    for (unsigned i = 1; i <= 3; ++i)
        ASSERT_TRUE(scene.add(wall(i, 2.f * static_cast<float>(i))));
    Hit out[2];
    EXPECT_EQ(scene.sphere_hits({}, .1f, right, 10, all, out), 2u);
    ASSERT_TRUE(scene.set_enabled({1}, false));
    auto h = scene.ray({}, right, 10, all);
    ASSERT_TRUE(h);
    EXPECT_EQ(h->shape.value, 2u);
}
TEST(PhysicsQueries, TouchingStartIsDifferentFromPenetratingStart) {
    PhysxScene scene;
    ASSERT_TRUE(scene.add(wall(1, 0)));
    Capsule c{{-.75f, 0, 0}, {-.75f, 1, 0}, .25f};
    auto hit = scene.sweep(c, right, 1, all);
    ASSERT_TRUE(hit);
    EXPECT_FLOAT_EQ(hit->distance, 0);
}
