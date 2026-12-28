#include <gtest/gtest.h>
#include <seamless/zone/outbox_lifecycle_registry.hpp>

namespace seamless::zone {
TEST(OutboxLifecycleRegistry, ExactConnectionAndSnapshotAcrossRetirement) {
    OutboxLifecycleRegistry registry(2);
    bool live = true;
    auto peer = std::make_shared<TrustedOutboxConnection>(
        [&](const PlacementTuple *t) { return live && t && t->session_id == "session"; });
    ActiveLifecycle a;
    a.join.session_id = "session";
    a.join.admission_attempt_id = "attempt";
    a.join.placement_id = "placement";
    a.identity = {"zone", 1, "user", 3, "placement"};
    EXPECT_EQ(registry.adopt(a, peer), LifecycleAdoption::adopted);
    EXPECT_EQ(registry.adopt(a, peer), LifecycleAdoption::duplicate_exact);
    live = false;
    EXPECT_EQ(registry.adopt(a, peer), LifecycleAdoption::rejected);
    auto b = a;
    b.join.admission_attempt_id = "other";
    live = true;
    EXPECT_EQ(registry.adopt(b, peer), LifecycleAdoption::adopted);
    EXPECT_TRUE(registry.has_session("session"));
    EXPECT_FALSE(registry.session("session"));
    auto c = b;
    c.join.admission_attempt_id = "full";
    EXPECT_EQ(registry.adopt(c, peer), LifecycleAdoption::full);
    b.join.session_epoch++;
    EXPECT_FALSE(registry.retire(b.join));
    EXPECT_TRUE(registry.retire(a.join));
    EXPECT_EQ(registry.session("session")->zone_id, "zone");
    EXPECT_EQ(registry.count(), 1U);
    registry.dispose();
    EXPECT_FALSE(registry.has_session("session"));
    EXPECT_EQ(registry.adopt(a, peer), LifecycleAdoption::rejected);
}
} // namespace seamless::zone
