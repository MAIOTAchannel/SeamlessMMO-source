#include <seamless/zone/entity_registry.hpp>
#include <seamless/zone/frame_time.hpp>
#include <seamless/zone/random.hpp>
#include <seamless/zone/physics_queries.hpp>
#include <seamless/zone/world_origin.hpp>
#include <gtest/gtest.h>
using namespace seamless::zone;

TEST(EntityRegistry, RecyclesInRemovalOrder) {
    EntityRegistry registry;
    registry.configure_zone(1);
    auto first = registry.allocate().value();
    auto active = registry.allocate().value();
    auto third = registry.allocate().value();
    EXPECT_EQ(first.value, 1 << 24);
    EXPECT_EQ(active.value, first.value + 1);
    registry.release(first);
    registry.release(third);
    EXPECT_EQ(registry.allocate(), first);
    EXPECT_EQ(registry.allocate(), third);
    EXPECT_TRUE(registry.find(active));
}

TEST(EntityRegistry, ReassignmentPreservesObject) {
    EntityRegistry registry;
    EntityId old{-4}, next{-3};
    ASSERT_TRUE(registry.register_entity(old));
    auto object = registry.find(old);
    EXPECT_FALSE(registry.register_entity(old));
    ASSERT_TRUE(registry.reassign(old, next));
    EXPECT_EQ(registry.find(next), object);
    EXPECT_FALSE(registry.find(old));
    EXPECT_TRUE(registry.release(next));
    EXPECT_FALSE(registry.find(next));
}

TEST(EntityRegistry, SignedPrefixMatchesCSharp) {
    EntityRegistry registry;
    registry.configure_zone(255);
    auto first = registry.allocate().value();
    EXPECT_LT(first.value, 0);
    registry.release(first);
    EXPECT_EQ(registry.allocate()->value, first.value + 1);
}

TEST(WorldOrigin, InvalidExplicitValuesAndFallback) {
    EXPECT_EQ(parse_origin("", 12), 12);
    EXPECT_EQ(parse_origin(" -123.5 ", 12), -123.5);
    for (auto text : {"invalid", "NaN", "Infinity", "1e999"})
        EXPECT_TRUE(std::isnan(parse_origin(text, 12)));
}
TEST(WorldOrigin, OverflowLeavesAllRootsUnchanged) {
    constexpr auto limit = std::numeric_limits<float>::max();
    Vec3 roots[] = {{0, 0, 0}, {-limit, 0, 0}};
    EXPECT_FALSE(translate_scene_roots(roots, {limit, 0, 0}));
    EXPECT_EQ(roots[0].x, 0);
    EXPECT_EQ(roots[1].x, -limit);
}
TEST(FrameTime, IndependentPhases) {
    ManualClock clock;
    clock.advance_frame(.5f, 1);
    clock.advance_fixed(.02f, .04);
    clock.set_utc_ticks(-1);
    EXPECT_EQ(clock.snapshot(false).time, .5f);
    EXPECT_EQ(clock.snapshot(true).time, .02f);
    EXPECT_EQ(clock.snapshot(false).unscaled_time, 1);
    EXPECT_EQ(clock.utc_ticks(), -1);
}
#include <seamless/zone/math.hpp>
TEST(UnityMath, ManagedReferenceBits) {
    Vec3 a{1.23f, -2.34f, 3.45f}, b{-4.56f, 5.67f, 6.78f};
    EXPECT_EQ(std::bit_cast<unsigned>(dot(a, b)), 0x409075fcu);
    EXPECT_EQ(std::bit_cast<unsigned>(angle(a, b)), 0x42a802bau);
    EXPECT_EQ(std::bit_cast<unsigned>(seamless::zone::sin(a.x)), 0x3f7146f2u);
    auto q = Quat{a.x, a.y, a.z, .75f} * Quat{b.x, b.y, b.z, .125f};
    EXPECT_EQ(std::bit_cast<unsigned>(q.x), 0xc21ac595u);
}
TEST(RandomSource, BoundsAndDiskArea) {
    SeededRandom rng(5150);
    double mean_r2 = 0;
    for (int i = 0; i < 20000; ++i) {
        int value = rng.range(-3, 2);
        ASSERT_GE(value, -3);
        ASSERT_LT(value, 2);
        value = rng.range(2, -3);
        ASSERT_GT(value, -3);
        ASSERT_LE(value, 2);
        auto p = rng.inside_unit_circle();
        float r2 = p.x * p.x + p.y * p.y;
        ASSERT_LE(r2, 1.f);
        mean_r2 += r2;
    }
    EXPECT_NEAR(mean_r2 / 20000, .5, .01);
    EXPECT_EQ(rng.range(1, 1), 1);
}
TEST(UnityMath, ManagedProjectionAndScalarBits) {
    Vec3 a{1.23f, -2.34f, 3.45f}, b{-4.56f, 5.67f, 6.78f};
    std::array values{project(a, b).x,
                      project_on_plane(a, b).x,
                      reflect(a, b).x,
                      cross(a, b).x,
                      normalized(a).x,
                      distance(a, b),
                      seamless::zone::cos(a.x),
                      seamless::zone::asin(.123f),
                      seamless::zone::pow(a.x, a.z),
                      seamless::zone::sqrt(a.z),
                      static_cast<float>(round_to_int(2.5f)),
                      static_cast<float>(floor_to_int(a.y))};
    std::array<unsigned, 12> expected{0xbe551e4d, 0x3fb8146e, 0x42299afb, 0xc20db4f1, 0x3e90e4a0, 0x4126def7,
                                      0x3eab2134, 0x3dfc8b26, 0x4002b923, 0x3fedbfdc, 0x40000000, 0xc0400000};
    for (std::size_t i = 0; i < values.size(); ++i)
        EXPECT_EQ(std::bit_cast<unsigned>(values[i]), expected[i]) << i;
}
