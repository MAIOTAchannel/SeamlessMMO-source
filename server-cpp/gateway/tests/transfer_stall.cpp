#include <seamless/gateway/transfer_stall.hpp>
#include <gtest/gtest.h>
namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
TEST(TransferStall, SamePhaseWarnsOnceAtTenSecondBoundaryWithoutIdentityData) {
    TransferStallDiagnostic d;
    common::AuthTime now{};
    EXPECT_FALSE(d.observe(71, 72, "Prepared", true, "None", now));
    EXPECT_FALSE(d.observe(71, 72, "Prepared", true, "None", now + 9999ms));
    EXPECT_EQ(d.observe(71, 72, "Prepared", true, "None", now + 10s),
              "[WARN] Remote transfer stalled: sourceZone=71, destinationZone=72, phase=Prepared, "
              "destinationReady=True.");
    EXPECT_FALSE(d.observe(71, 72, "Prepared", true, "None", now + 1min));
}
TEST(TransferStall, PhaseChangeStartsASeparateBoundedWarningWindow) {
    common::AuthTime now{};
    TransferStallDiagnostic d{"Prepared", now - 10s, true};
    EXPECT_FALSE(d.observe(3, 4, "HandoffSent", false, "None", now));
    EXPECT_EQ(d.observed_phase, "HandoffSent");
    EXPECT_FALSE(d.emitted);
    EXPECT_EQ(d.observe(3, 4, "HandoffSent", false, "None", now + 10s),
              "[WARN] Remote transfer stalled: sourceZone=3, destinationZone=4, phase=HandoffSent, "
              "destinationReady=False.");
}
TEST(TransferStall, RecoveryWarningIncludesOnlyTheBoundedFailureReason) {
    common::AuthTime now{};
    TransferStallDiagnostic d;
    EXPECT_FALSE(d.observe(4, 2, "RecoveryRequired", true, "PlacementAdoptionRejected", now));
    EXPECT_EQ(d.observe(4, 2, "RecoveryRequired", true, "PlacementAdoptionRejected", now + 10s),
              "[WARN] Remote transfer stalled: sourceZone=4, destinationZone=2, phase=RecoveryRequired, "
              "destinationReady=True, reason=PlacementAdoptionRejected.");
}
} // namespace
} // namespace seamless::gateway
