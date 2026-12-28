#include <gtest/gtest.h>
#include <seamless/gateway/progress_user_lane.hpp>
namespace seamless::gateway {
// RemoteProgressCoordinatorTests.PerUserPendingBoundRejectsNinthQueuedWorkAndCancellationReleasesIt
TEST(ProgressUserLane, NinthWaiterRejectedAndCancellationReleasesCharge) {
    ProgressUserLane lane;
    for (unsigned i = 0; i < 8; ++i)
        EXPECT_TRUE(lane.reserve(4096));
    EXPECT_FALSE(lane.reserve(1));
    lane.leave_wait(4096);
    EXPECT_FALSE(lane.reserve(4097));
    EXPECT_TRUE(lane.reserve(4096));
    for (unsigned i = 0; i < 8; ++i)
        lane.leave_wait(4096);
    EXPECT_TRUE(lane.empty());
    EXPECT_TRUE(lane.reserve(32768));
    EXPECT_FALSE(lane.reserve(1));
}
} // namespace seamless::gateway

#include <seamless/gateway/progress_gather.hpp>
namespace seamless::gateway {
TEST(ProgressGatherFence, RefreshBusyClassificationAndLeaseLifetime) {
    ProgressGatherFences fences;
    RemoteProgressConsumer c{"user","auth",1,2,"claim","gateway",3};
    GatherFenceConditions state;
    state.matching_consumer=true;
    bool busy=false;
    auto begin=[&] {return fences.acquire(c,2,4,"hash",state,busy);};
    state.refresh_reserved=true;
    EXPECT_FALSE(begin()); EXPECT_TRUE(busy);
    state.normal_active=true;
    EXPECT_FALSE(begin()); EXPECT_FALSE(busy);
    state.normal_active=false;
    state.unknown_command=true;
    EXPECT_FALSE(begin()); EXPECT_FALSE(busy);
    state.unknown_command=false;
    state.refresh_reserved=false;
    auto lease=begin();
    ASSERT_TRUE(lease); EXPECT_FALSE(busy);
    auto retained=lease;
    lease.reset(); EXPECT_TRUE(fences.held(c.user_id));
    state.refresh_reserved=true;
    EXPECT_FALSE(begin()); EXPECT_FALSE(busy);
    retained.reset(); EXPECT_FALSE(fences.held(c.user_id));
    EXPECT_FALSE(begin()); EXPECT_TRUE(busy);
    state.refresh_reserved=false;
    EXPECT_TRUE(begin()); EXPECT_FALSE(busy);
}
}
