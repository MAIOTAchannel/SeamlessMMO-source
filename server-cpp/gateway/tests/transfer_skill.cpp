#include <seamless/gateway/transfer_skill.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <gtest/gtest.h>
#include <format>

namespace seamless::gateway {
namespace {
struct Sink : SendPort {
    bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override { return true; }
    void flush() override {}
};
std::string id(int n) { return std::format("00000000-0000-0000-0000-{:012x}", n); }
gameshared::ZoneTransferAdmissionTuple tuple(int serial, bool destination) {
    return {2,
            "session",
            "user",
            id(1),
            1,
            1,
            id(2),
            "gateway",
            1,
            id(10 + serial),
            id(20 + serial),
            "zone",
            serial,
            id(30 + serial),
            destination ? "Transfer" : "Initial",
            destination ? id(80) : ""};
}
TEST(TransferSkill, ConflictingBindingLeavesExactReservationIntact) {
    Sink sink;
    Ports ports(sink);
    TransferSkillCoordinator coordinator(ports, *gameshared::TransferSkillCatalogSnapshot::create({}),
                                         std::string(32, 'k'), 1);
    auto source = tuple(1, false);
    auto destination = tuple(2, true);
    std::string handoff, reason;
    auto wrong = destination;
    wrong.gateway_instance_id = "other-g";
    EXPECT_FALSE(coordinator.reserve(source, wrong, id(80), handoff, reason));
    EXPECT_EQ(reason, "MismatchedBinding");
    ASSERT_TRUE(coordinator.reserve(source, destination, id(80), handoff, reason));
    auto original = handoff;
    EXPECT_FALSE(coordinator.reserve(source, tuple(3, true), id(80), handoff, reason));
    EXPECT_EQ(reason, "ConflictingDrain");
    EXPECT_TRUE(coordinator.reserve(source, destination, id(80), handoff, reason));
    EXPECT_EQ(handoff, original);
    EXPECT_FALSE(coordinator.can_complete(source, id(80)));
    EXPECT_FALSE(coordinator.release(source, id(99), false));
}
TEST(TransferSkill, ReservationConsumesCapacityBeforeFreeze) {
    Sink sink;
    Ports ports(sink);
    TransferSkillCoordinator coordinator(ports, *gameshared::TransferSkillCatalogSnapshot::create({}),
                                         std::string(32, 'k'), 1);
    auto source = tuple(1, false);
    auto destination = tuple(2, true);
    std::string handoff, reason;
    ASSERT_TRUE(coordinator.reserve(source, destination, id(80), handoff, reason));
    source.session_id = destination.session_id = "session-2";
    source.user_id = destination.user_id = "user-2";
    destination.transfer_id = id(81);
    EXPECT_FALSE(coordinator.reserve(source, destination, id(81), handoff, reason));
    EXPECT_EQ(reason, "HandoffCapacity");
}
} // namespace
} // namespace seamless::gateway

namespace seamless::gateway {
TEST(TransferSkill, FrozenRetriesReturnTheSamePayloadAndMacUntilExactRelease) {
    Sink sink;
    Ports ports(sink);
    register_gameshared(ports);
    ports.start();
    std::string key(32, 'k'), mac, retry_mac, reason;
    TransferSkillCoordinator coordinator(ports, *gameshared::TransferSkillCatalogSnapshot::create({}), key, 1);
    auto source = tuple(1, false), dest = tuple(2, true);
    gameshared::ZoneTransferHandoff payload, duplicate;
    common::AuthTime now{};
    ASSERT_TRUE(coordinator.freeze(source, dest, id(80), now, payload, mac, reason)) << reason;
    EXPECT_TRUE(gameshared::verify_handoff(payload, mac, key));
    ASSERT_TRUE(
        coordinator.freeze(source, dest, id(80), now + std::chrono::seconds(1), duplicate, retry_mac, reason));
    EXPECT_EQ(gameshared::handoff_hash(payload), gameshared::handoff_hash(duplicate));
    EXPECT_EQ(mac, retry_mac);
    duplicate.source.user_id = "changed";
    EXPECT_TRUE(coordinator.can_complete(source, id(80)));
    EXPECT_FALSE(coordinator.release(source, id(99), true));
    EXPECT_TRUE(coordinator.release(source, id(80), true));
    EXPECT_FALSE(coordinator.release(source, id(80), true));
}
} // namespace seamless::gateway
