#include <gtest/gtest.h>
#include <seamless/gateway/progress_placement.hpp>
namespace seamless::gateway {
namespace {
constexpr auto auth = "00000000-0000-0000-0000-000000000011";
constexpr auto claim = "00000000-0000-0000-0000-000000000012";
constexpr auto zone = "00000000-0000-0000-0000-000000000013";
constexpr auto placement = "00000000-0000-0000-0000-000000000014";
RemoteProgressConsumer owner() {
  return {"alice", auth, 1, 1, claim, "gateway-a", 7};
}
} // namespace
TEST(ProgressPlacement, RetryablePrepareAndActivateKeepIdentity) {
  for (auto failure : {"Busy", "Unavailable", "Canceled"}) {
    ProgressPlacementBridge bridge([] { return placement; }, 1);
    auto c = owner();
    auto a = bridge.attempt(c, zone, 3, "Town");
    ASSERT_TRUE(a);
    ASSERT_TRUE(bridge.begin(*a));
    EXPECT_FALSE(bridge.begin(*a));
    ASSERT_TRUE(bridge.complete(*a, failure));
    EXPECT_EQ(bridge.outstanding(), 1U);
    bridge.release(*a);
    c.routing_owner_fencing_token = 8;
    a = bridge.attempt(c, zone, 3, "Town");
    ASSERT_TRUE(a);
    EXPECT_EQ(a->placement.placement_id, placement);
    ASSERT_TRUE(bridge.begin(*a));
    ASSERT_TRUE(bridge.complete(*a, "Ok"));
    bridge.release(*a);
    a = bridge.attempt(c, zone, 3, "Town");
    ASSERT_TRUE(a);
    EXPECT_EQ(a->operation, RemotePlacementState::activate);
    ASSERT_TRUE(bridge.begin(*a));
    ASSERT_TRUE(bridge.complete(*a, "Ok"));
    EXPECT_TRUE(bridge.accept(*a));
    EXPECT_EQ(bridge.pending_entries(), 0U);
    bridge.release(*a);
    ASSERT_TRUE(bridge.ready(*a));
    auto close = bridge.close_normal(*a, 5);
    ASSERT_TRUE(close);
    ASSERT_TRUE(bridge.begin(*close));
    ASSERT_TRUE(bridge.complete(*close, "Ok"));
    EXPECT_FALSE(bridge.retire_normal(*close, 5, claim));
    bridge.release(*close);
    EXPECT_FALSE(bridge.retire_normal(*close, 4, claim));
    auto proof = bridge.retire_normal(*close, 5, claim);
    ASSERT_TRUE(proof);
    EXPECT_TRUE(proof->current());
    EXPECT_EQ(proof->receipt_id, claim);
    EXPECT_EQ(proof->final_sequence, 5);
    EXPECT_EQ(proof->close_attempt.attempt_generation,
              close->attempt_generation);
    proof->dispose();
    EXPECT_FALSE(proof->current());
  }
}
} // namespace seamless::gateway

namespace seamless::gateway {
TEST(ProgressPlacement, CrossIdentityOrZoneDoesNotChangeFrozenEntry) {
    ProgressPlacementBridge bridge([]{return placement;});
    auto a=bridge.attempt(owner(),zone,9,"forest");
    ASSERT_TRUE(a);
    auto c=owner();
    c.user_id="bob";
    EXPECT_FALSE(bridge.attempt(c,zone,9,"forest"));
    c=owner(); ++c.session_epoch;
    EXPECT_FALSE(bridge.attempt(c,zone,9,"forest"));
    EXPECT_FALSE(bridge.attempt(owner(),claim,9,"forest"));
    EXPECT_FALSE(bridge.attempt(owner(),zone,10,"forest"));
    EXPECT_EQ(bridge.outstanding(),0U);
    EXPECT_EQ(bridge.state(auth),RemotePlacementState::prepare);
}
TEST(ProgressPlacement, OnlyExplicitCleanProofClosesZeroAndKeepsIdentityUntilReceipt) {
    for (auto mode:{"valid","unknown-storage","existing-journal","unknown-cleanup"}) {
        SCOPED_TRACE(mode);
        ProgressPlacementBridge bridge([]{return placement;});
        auto a=bridge.attempt(owner(),zone,9,"forest");
        ASSERT_TRUE(a && bridge.begin(*a));
        ASSERT_TRUE(bridge.complete(*a,"Ok")); bridge.release(*a);
        a=bridge.attempt(owner(),zone,9,"forest");
        ASSERT_TRUE(a && bridge.begin(*a));
        ASSERT_TRUE(bridge.complete(*a,"Ok")); bridge.release(*a);
        const std::string_view m=mode;
        auto close=bridge.close_zero(*a,{true,true,true,m=="unknown-storage",m=="existing-journal",m=="unknown-cleanup"});
        if(m!="valid") {
            EXPECT_FALSE(close);
            EXPECT_EQ(bridge.state(auth),RemotePlacementState::recovery);
            continue;
        }
        for(auto failure:{"Busy","Unavailable","Canceled"}) {
            ASSERT_TRUE(close && bridge.begin(*close));
            EXPECT_EQ(bridge.request(*close)->sequence,0);
            EXPECT_EQ(close->placement.placement_id,placement);
            ASSERT_TRUE(bridge.complete(*close,failure)); bridge.release(*close);
            close=bridge.attempt(owner(),zone,9,"forest");
        }
        ASSERT_TRUE(close && bridge.begin(*close));
        ASSERT_TRUE(bridge.complete(*close,"Ok"));
        EXPECT_FALSE(bridge.retire_zero(*close)); bridge.release(*close);
        EXPECT_TRUE(bridge.retire_zero(*close)); EXPECT_FALSE(bridge.state(auth));
        EXPECT_EQ(bridge.pending_entries(),0U);
    }
}
TEST(ProgressPlacement, DefiniteActivateRejectCancelsAndAmbiguousCancelHoldsPlacement) {
    ProgressPlacementBridge bridge([]{return placement;});
    auto a=bridge.attempt(owner(),zone,9,"forest");
    ASSERT_TRUE(a && bridge.begin(*a));
    ASSERT_TRUE(bridge.complete(*a,"Ok")); bridge.release(*a);
    a=bridge.attempt(owner(),zone,9,"forest");
    ASSERT_TRUE(a && bridge.begin(*a));
    ASSERT_TRUE(bridge.complete(*a,"InvalidInput")); bridge.release(*a);
    auto c=owner(); ++c.routing_owner_fencing_token;
    a=bridge.attempt(c,zone,9,"forest");
    ASSERT_TRUE(a && bridge.begin(*a));
    EXPECT_EQ(a->operation,RemotePlacementState::cancel);
    EXPECT_EQ(a->placement.consumer.routing_owner_fencing_token,c.routing_owner_fencing_token);
    ASSERT_TRUE(bridge.complete(*a,"Unavailable")); bridge.release(*a);
    EXPECT_EQ(bridge.state(auth),RemotePlacementState::recovery);
    EXPECT_FALSE(bridge.attempt(c,zone,9,"forest"));
}
}
namespace seamless::gateway {
TEST(ProgressPlacement, PendingBudgetOnlyChargesPendingStates) {
    ProgressPlacementBridge bridge([] { return placement; },1);
    const auto first=owner();
    auto prepare=bridge.attempt(first,zone,9,"forest");
    ASSERT_TRUE(prepare && bridge.begin(*prepare) && bridge.complete(*prepare,"Ok"));
    bridge.release(*prepare);
    auto activate=bridge.attempt(first,zone,9,"forest");
    ASSERT_TRUE(activate && bridge.begin(*activate) && bridge.complete(*activate,"Ok"));
    bridge.release(*activate);
    ASSERT_TRUE(bridge.ready(*activate));
    EXPECT_EQ(bridge.pending_entries(),0U);
    auto second=first;
    second.auth_session_id="00000000-0000-0000-0000-000000000042";
    second.consumer_claim_id="00000000-0000-0000-0000-000000000043";
    auto blocked=bridge.attempt(second,zone,9,"forest");
    ASSERT_TRUE(blocked);
    auto refreshed=first;
    refreshed.consumer_epoch=4;
    refreshed.consumer_claim_id="00000000-0000-0000-0000-000000000041";
    refreshed.gateway_instance_id="gateway-b";
    refreshed.routing_owner_fencing_token=8;
    EXPECT_FALSE(bridge.attempt(refreshed,zone,9,"forest"));
    ASSERT_TRUE(bridge.begin(*blocked) && bridge.complete(*blocked,"Ok"));
    EXPECT_EQ(bridge.outstanding(),1U);
    bridge.release(*blocked);
    EXPECT_EQ(bridge.outstanding(),0U);
    EXPECT_EQ(bridge.pending_entries(),1U);
    activate=bridge.attempt(second,zone,9,"forest");
    ASSERT_TRUE(activate && bridge.begin(*activate) && bridge.complete(*activate,"Ok"));
    EXPECT_EQ(bridge.pending_entries(),0U);
    bridge.release(*activate);
    EXPECT_TRUE(bridge.ready(*activate));
    EXPECT_TRUE(bridge.attempt(refreshed,zone,9,"forest"));
    EXPECT_EQ(bridge.pending_entries(),1U);
}
TEST(ProgressPlacement, NormalCloseRetriesKeepFinalSequenceAndRequireExactReceipt) {
    for(auto outcome:{"Busy","Unavailable","Canceled"}) {
        SCOPED_TRACE(outcome);
        ProgressPlacementBridge bridge([] {return placement;});
        auto prepare=bridge.attempt(owner(),zone,9,"forest");
        ASSERT_TRUE(prepare && bridge.begin(*prepare) && bridge.complete(*prepare,"Ok"));
        bridge.release(*prepare);
        auto active=bridge.attempt(owner(),zone,9,"forest");
        ASSERT_TRUE(active && bridge.begin(*active) && bridge.complete(*active,"Ok"));
        bridge.release(*active);
        ASSERT_TRUE(bridge.ready(*active));
        active->placement.consumer.consumer_epoch=4;
        active->placement.consumer.consumer_claim_id="00000000-0000-0000-0000-000000000066";
        auto close=bridge.close_normal(*active,73);
        ASSERT_TRUE(close && bridge.begin(*close) && bridge.complete(*close,outcome));
        bridge.release(*close);
        auto retry=bridge.attempt(active->placement.consumer,zone,9,"forest");
        ASSERT_TRUE(retry);
        EXPECT_EQ(retry->placement.placement_id,close->placement.placement_id);
        EXPECT_EQ(retry->final_sequence,73);
        ASSERT_TRUE(bridge.begin(*retry) && bridge.complete(*retry,"Ok"));
        bridge.release(*retry);
        EXPECT_FALSE(bridge.retire_normal(*retry,74,claim));
        EXPECT_FALSE(bridge.retire_normal(*retry,73,"not-canonical"));
        auto proof=bridge.retire_normal(*retry,73,claim);
        ASSERT_TRUE(proof);
        EXPECT_TRUE(proof->current());
    }
}
}
namespace seamless::gateway {
TEST(ProgressPlacement, WaitingForAZoneReceiptLeavesBudgetAndForgetDropsOnlyIdleEntries) {
    ProgressPlacementBridge bridge([] { return placement; },1);
    std::optional<RemotePlacementAttempt> a;
    for (int i=0;i<2;++i) {
        a=bridge.attempt(owner(),zone,9,"forest");
        ASSERT_TRUE(a && bridge.begin(*a) && bridge.complete(*a,"Ok"));
        bridge.release(*a);
    }
    ASSERT_TRUE(bridge.ready(*a));
    auto close=bridge.close_normal(*a,5);
    ASSERT_TRUE(close && bridge.begin(*close));
    EXPECT_EQ(bridge.pending_entries(),1U);
    EXPECT_FALSE(bridge.forget(auth,placement)); // Request outstanding.
    ASSERT_TRUE(bridge.complete(*close,"Ok"));
    EXPECT_FALSE(bridge.forget(auth,placement)); // Completion not released yet.
    bridge.release(*close);
    EXPECT_EQ(bridge.pending_entries(),0U);
    EXPECT_EQ(bridge.state(auth),RemotePlacementState::await_receipt);
    EXPECT_TRUE(bridge.forget(auth,claim)); // Another placement: nothing to drop.
    EXPECT_TRUE(bridge.state(auth));
    EXPECT_TRUE(bridge.forget(auth,placement));
    EXPECT_FALSE(bridge.state(auth));
    EXPECT_EQ(bridge.pending_entries(),0U);
    EXPECT_TRUE(bridge.attempt(owner(),zone,10,"forest"));
}
}
