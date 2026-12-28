#include <seamless/gateway/recovery_disconnect.hpp>
#include <gtest/gtest.h>
namespace seamless::gateway {
TEST(RecoveryDisconnect, TransferClearsDeferredIntentAndBlocksRetirementOnlyWhilePending) {
    using D=DisconnectTransferDisposition;
    for(auto disposition:{D::absent,D::pending,D::recovery_required}) {
        int calls=0;
        bool recovery=false;
        const bool proceed=continue_disconnect_retirement(recovery,[&]{++calls;return disposition;});
        EXPECT_EQ(calls,1);
        EXPECT_EQ(proceed,disposition==D::absent);
        EXPECT_EQ(recovery,disposition==D::recovery_required);
    }
}
TEST(RecoveryDisconnect, OwnershipProbeObservesOnlyPendingTransfers) {
    for(bool lost:{false,true}) for(bool pending:{false,true}) for(bool recorded:{false,true}) {
        int calls=0;
        EXPECT_EQ(disconnect_owner_lost(recorded,pending,[&]{++calls;return lost;}),recorded || (pending && lost));
        EXPECT_EQ(calls,static_cast<int>(pending && !recorded));
    }
}
}
