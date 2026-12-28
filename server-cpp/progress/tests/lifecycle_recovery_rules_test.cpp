#include "../src/lifecycle_recovery_rules.hpp"
#include <gtest/gtest.h>

namespace seamless::progress::lifecycle_recovery {
TEST(ProgressLifecycleRecovery, OriginalAuthorityKeyLengthAndWhitespace) {
    EXPECT_TRUE(valid_authority_key("original"));
    EXPECT_FALSE(valid_authority_key(" a"));
    EXPECT_FALSE(valid_authority_key("a\u00a0"));
    EXPECT_TRUE(valid_authority_key("🌿"));
    EXPECT_TRUE(valid_authority_key(std::string(256,'x')));
    EXPECT_FALSE(valid_authority_key(std::string(257,'x')));
}

TEST(ProgressLifecycleRecovery, CompletionCanCancelUnusedPreparedPartner) {
    const std::string original="00000000-0000-4000-8000-000000000001";
    const OpenPlacement partner{"00000000-0000-4000-8000-000000000002",4,0};
    // Unused Prepared destination left by a Close recovery.
    EXPECT_TRUE(releasable_on_completion(partner,original,4,4,false));
    // The recovered placement itself is never closed here.
    EXPECT_FALSE(releasable_on_completion({original,4,0},original,4,4,false));
    // A placement of another session belongs to someone else.
    EXPECT_FALSE(releasable_on_completion({partner.placement_id,3,0},original,4,4,false));
    // A newer session or a live consumer means the player is back.
    EXPECT_FALSE(releasable_on_completion(partner,original,4,5,false));
    EXPECT_FALSE(releasable_on_completion(partner,original,4,4,true));
    // Rewards recorded against the placement are never discarded.
    EXPECT_FALSE(releasable_on_completion({partner.placement_id,4,1},original,4,4,false));
}

TEST(ProgressLifecycleRecovery, ConfirmedClaimAuthorityMatchesReference) {
    const std::string original="acf775c08e6618d658cc5e4a6838ddf78cffeef945f884f4a8eb49526d26bcbc";
    boost::json::object claim{
        {"UserId","user"},{"RecoveryId","abcdef01-0102-0304-0506-1234567890ab"},
        {"OriginalAuthorityKey","lifecycle-recovery-original-v1:"+original},{"OriginalAuthoritySha256",original},
        {"GatewayInstanceId","gateway-new"},{"RoutingOwnerFencingToken",4},{"RecoveryEpoch",1},{"ClaimVersion",1},
        {"SidecarGeneration",1},{"SidecarSha256","0a7ddebbaef39cc89510ed704da02866fb58bdfb8f220518fc003a14892f241f"},
        {"MainPhase","Confirmed"},{"PermitPhase","None"},{"RecoveryRole","Main"},{"OperationIntent","CancelPrepared"},
        {"RecoveryAction","CancelPrepared"},{"CorrelationId",""}};
    EXPECT_EQ(claim_signature("compare",claim),"qaIXXk5T3mjvf8z4325doc1hEDiFU_xcIHONuyy4eZ0");
}
}
