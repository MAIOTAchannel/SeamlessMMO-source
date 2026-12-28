#include "../src/placements_request.hpp"
#include <gtest/gtest.h>

namespace seamless::progress::placements {
TEST(ProgressPlacements, CanonicalSwitchHash) {
    Request request;
    const Consumer consumer{
        "alpha-user", "00000000-0000-0000-0000-000000000011",
        "00000000-0000-0000-0000-000000000012", "gateway-a",
        0x0102030405060708, 0x1112131415161718, 0x2122232425262728
    };
    request.source = {consumer, 2, 0, "00000000-0000-0000-0000-000000000013", "zone-source", "Source 世界"};
    request.destination = {consumer, 2, 0, "00000000-0000-0000-0000-000000000014", "zone-destination", "Destination é"};
    request.sequence = 0x3132333435363738;
    request.transfer = "00000000-0000-0000-0000-000000000015";
    request.handoff = "00000000-0000-0000-0000-000000000016";
    request.payload = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    const auto original = switch_hash(request);
    ASSERT_EQ(original, "2b756c6a5f6f6f595383f042be656bcdee9c692b25b802a9eb25dfc3009f7523");

    auto changed = request;
    ++changed.source.consumer.token;
    EXPECT_NE(switch_hash(changed), original);
    changed = request;
    changed.destination.name += " ";
    EXPECT_NE(switch_hash(changed), original);
    changed = request;
    ++changed.sequence;
    EXPECT_NE(switch_hash(changed), original);
}

TEST(ProgressPlacements, ZoneByteLimitAndUserUtf16Limit) {
    Placement placement;
    placement.consumer = {
        "", "00000000-0000-0000-0000-000000000201",
        "00000000-0000-0000-0000-000000000202", "gateway-a", 7, 1, 2
    };
    placement.id = "00000000-0000-0000-0000-000000000013";
    placement.name = " source name ";
    placement.zone = " ";
    for (int i = 0; i < 42; ++i) placement.zone += "界";
    placement.zone += " ";
    for (int i = 0; i < 128; ++i) placement.consumer.user += "界";
    ASSERT_EQ(placement.zone.size(), 128U);
    EXPECT_TRUE(valid_placement(placement, true));
    placement.zone += " ";
    EXPECT_FALSE(valid_placement(placement, true));
    placement.zone.pop_back();
    placement.consumer.user += "界";
    EXPECT_FALSE(valid_placement(placement, true));
    placement.consumer.user = "alice";
    placement.name = "\xed\xa0\x80";
    EXPECT_FALSE(valid_placement(placement, true));
    EXPECT_TRUE(valid_placement(placement, false));
    placement.consumer.user = "\xed\xa0\x80";
    EXPECT_FALSE(valid_placement(placement, false));
}
}
