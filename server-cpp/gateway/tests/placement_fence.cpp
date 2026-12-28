#include <seamless/gateway/placement_fence.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
TEST(PlacementFence, ReleaseRpcRequiresCompletePositivePair) {
    for (auto owner : {-1, 0, 1})
        for (auto version : {-1, 0, 1})
            EXPECT_EQ(valid_zone_query(owner, version), owner == 1 && version == 1);
}
TEST(PlacementFence, ResponseRequiresBothOwnerFenceAndQueryVersion) {
    QueryFence current{20,4};
    EXPECT_TRUE(matches_zone_query(current, current));
    EXPECT_FALSE(matches_zone_query(current, {20,3}));
    EXPECT_FALSE(matches_zone_query(current, {19,4}));
    EXPECT_FALSE(matches_zone_query(current, {21,4}));
}
TEST(PlacementFence, OutOfOrderResponsesCannotApplyAfterNewerQueryOrOwner) {
    QueryFence current{20,4};
    EXPECT_FALSE(can_apply_zone_response(current, {20,3}, 20));
    EXPECT_FALSE(can_apply_zone_response(current, {19,4}, 20));
    EXPECT_FALSE(can_apply_zone_response(current, current, 21));
    EXPECT_TRUE(can_apply_zone_response(current, current, 20));
}
TEST(PlacementFence, SharedCurrentOwnerIsRequiredBeforeMutation) {
    StoreTime now{};
    SessionOwnershipLookup record{SessionOwnershipStatus::owned_by_self,
                                 {"session", "gateway-a", 1, now + std::chrono::seconds(10), 20}};
    int applied = 0;
    auto attempt = [&] {
        return try_apply_zone_response([&] { return record; }, "session", "gateway-a", 20, now,
                                       [&] { ++applied; });
    };
    EXPECT_TRUE(attempt());
    record.status = SessionOwnershipStatus::owned_by_other;
    record.ownership.gateway_id = "gateway-b";
    EXPECT_FALSE(attempt());
    record.status = SessionOwnershipStatus::owned_by_self;
    EXPECT_FALSE(attempt());
    record.ownership.gateway_id = "gateway-a";
    record.ownership.fencing_token = 21;
    EXPECT_FALSE(attempt());
    record.ownership.fencing_token = 20;
    record.ownership.lease_expires_utc = now - StoreDuration{1};
    EXPECT_FALSE(attempt());
    EXPECT_EQ(applied, 1);
}
TEST(PlacementFence, StoreFailureDoesNotRunMutation) {
    EXPECT_FALSE(try_apply_zone_response([]() -> SessionOwnershipLookup { throw std::runtime_error("store unavailable"); },
                                        "session", "gateway-a", 20, {}, [] { ADD_FAILURE(); }));
}
}
