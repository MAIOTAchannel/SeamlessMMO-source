#include <seamless/zone/world_frame.hpp>
#include <gtest/gtest.h>
using namespace seamless::zone;
TEST(WorldFrame, SelectsCallerSceneAndPreservesSmallLocal) {
    EXPECT_FLOAT_EQ(to_local({200, 0, 0}, {220, 0, 0})->x, 20);
    EXPECT_FLOAT_EQ(to_world({200, 0, 0}, {20, 0, 0})->x, 220);
    EXPECT_FLOAT_EQ(translate_frame({1e100, 0, 0}, {1e100, 0, 0}, {.125f, 0, 0})->x, .125f);
    EXPECT_FALSE(to_world({1e100, 0, 0}, {}));
}
