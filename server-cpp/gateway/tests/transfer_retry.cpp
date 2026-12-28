#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/transfer_runtime.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <gtest/gtest.h>
namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
struct Sink : SendPort {
    bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override { return true; }
    void flush() override {}
};
struct TestClock : Clock {
    common::AuthTime now{};
    common::AuthTime utc() const override { return now; }
    std::chrono::steady_clock::time_point monotonic() const override { return {}; }
};
struct TransferRetry : testing::Test {
    Sink sink;
    TestClock clock;
    Ports p{sink, {}, &clock};
    std::shared_ptr<RemoteTransfer> t = std::make_shared<RemoteTransfer>();
    std::vector<PlacementRequest> requests;
    std::deque<std::string> results;
    std::shared_ptr<ZoneConnection> zone(int id) {
        auto z = std::make_shared<ZoneConnection>();
        z->zone_id = id;
        z->zone_manager_id = std::to_string(id);
        z->zone_name = z->zone_manager_id;
        z->zone_generation = 1;
        z->host_generation = static_cast<std::int64_t>(p.state.generation);
        z->connection_attempt = 1;
        z->registration_reference[0] = std::byte{1};
        z->peer = {SocketSide::zone, test_peer(id), 1};
        p.state.zones.publish_registration({"localhost", static_cast<std::uint16_t>(id)}, z);
        z->registration_is_current = true;
        return z;
    }
    void SetUp() override {
        p.transfer = std::make_shared<TransferRuntime>();
        p.peer_is_connected = [](PeerKey) { return true; };
        t->source = zone(1);
        t->destination = zone(2);
        t->session = std::make_shared<GatewaySession>();
        t->session->session_id = "session";
        p.state.sessions.register_id(t->session);
        t->session->remote_progress_consumer = std::make_shared<RemoteProgressConsumer>(t->placement.consumer);
        t->placement.identity.transfer_id = "transfer";
        auto &d = t->placement.identity.destination;
        d.zone_id = "zone";
        d.zone_name = "town";
        d.placement_id = "placement";
        p.transfer->ids.set("transfer", t);
        p.transfer->sessions.set("session", t);
        p.transfer->retries.push_back(t);
        p.transfer->skills = std::make_unique<TransferSkillCoordinator>(
            p, *gameshared::TransferSkillCatalogSnapshot::create({}), std::string(32, 'k'), 1);
        p.transfer->submit = [&](const PlacementRequest &req, std::stop_token, auto, auto done) {
            requests.push_back(req);
            ASSERT_FALSE(results.empty());
            auto result = results.front();
            results.pop_front();
            done(PlacementResponse{result, "placement", {}});
        };
    }
};
TEST_F(TransferRetry, PreparedCancelRetriesBusyUnknownAndCanceledWithFrozenBody) {
    results = {"Busy", "Unavailable", "Canceled", "Ok"};
    t->phase = HostTransferPhase::CancelInFlight;
    t->placement.phase = TransferPlacementPhase::cancel_in_flight;
    submit_transfer_placement(p, t, PlacementOperation::cancel);
    for (int i = 0; i < 3; ++i) {
        pump_transfers(p);
        EXPECT_EQ(t->placement.phase, TransferPlacementPhase::cancel_retry);
        EXPECT_EQ(p.transfer->ids.size(), 1u);
        clock.now += 100ms;
        pump_transfers(p);
        EXPECT_EQ(t->phase, HostTransferPhase::CancelInFlight);
    }
    pump_transfers(p);
    ASSERT_EQ(requests.size(), 4u);
    for (const auto &r : requests) {
        EXPECT_EQ(r.source.placement_id, "placement");
        EXPECT_EQ(r.source.zone_id, "zone");
        EXPECT_EQ(r.operation, PlacementOperation::cancel);
    }
    EXPECT_EQ(p.transfer->ids.size(), 0u);
}
TEST_F(TransferRetry, DefinitivePreparedCancelRejectionRequiresRecoveryAndRetainsCapacity) {
    results = {"InvalidPlacement"};
    t->phase = HostTransferPhase::CancelInFlight;
    t->placement.phase = TransferPlacementPhase::cancel_in_flight;
    submit_transfer_placement(p, t, PlacementOperation::cancel);
    pump_transfers(p);
    EXPECT_EQ(t->placement.phase, TransferPlacementPhase::recovery_required);
    EXPECT_EQ(p.transfer->ids.size(), 1u);
}
} // namespace
} // namespace seamless::gateway

namespace seamless::gateway {
namespace {
TEST_F(TransferRetry, BusyAndUnavailableRetryTheImmutableSwitchBody) {
    results = {"Busy", "Unavailable", "Ok"};
    PlacementRequest frozen{};
    frozen.operation = PlacementOperation::switch_zone;
    frozen.destination.placement_id = "placement";
    frozen.source.zone_id = "source";
    frozen.destination.zone_id = "destination";
    frozen.sequence = 3;
    frozen.transfer_id = "transfer";
    frozen.handoff_id = "handoff";
    frozen.payload_hash = std::string(64, 'a');
    t->placement.switch_request = frozen;
    t->phase = HostTransferPhase::SwitchInFlight;
    t->placement.phase = TransferPlacementPhase::switch_in_flight;
    submit_transfer_placement(p, t, PlacementOperation::switch_zone);
    for (int i = 0; i < 2; ++i) {
        pump_transfers(p);
        EXPECT_EQ(t->placement.phase, TransferPlacementPhase::switch_retry);
        clock.now += 100ms;
        pump_transfers(p);
        EXPECT_EQ(t->placement.phase, TransferPlacementPhase::switch_in_flight);
    }
    ASSERT_EQ(requests.size(), 3u);
    for (const auto &r : requests) {
        EXPECT_EQ(r.source.zone_id, frozen.source.zone_id);
        EXPECT_EQ(r.destination.zone_id, frozen.destination.zone_id);
        EXPECT_EQ(r.destination.placement_id, frozen.destination.placement_id);
        EXPECT_EQ(r.sequence, 3);
        EXPECT_EQ(r.transfer_id, frozen.transfer_id);
        EXPECT_EQ(r.handoff_id, frozen.handoff_id);
        EXPECT_EQ(r.payload_hash, frozen.payload_hash);
    }
}
} // namespace
} // namespace seamless::gateway

namespace seamless::gateway {
namespace {
TEST_F(TransferRetry, QueueLookupFailureReturnsFalseWhileSerializationFailurePropagates) {
    ZoneTransferSkillHandoff2Packet packet{};
    packet.protocol_version = 2;
    packet.payload_base64.assign("\xed\xa0\x80", 3);
    p.reliable_queue = [](PeerKey, unsigned, bool) -> std::optional<std::size_t> {
        throw std::runtime_error("peer unavailable");
    };
    EXPECT_FALSE(send_transfer(p, *t->source, packet));
    p.reliable_queue = [](PeerKey, unsigned, bool) { return std::optional<std::size_t>{0}; };
    EXPECT_THROW(send_transfer(p, *t->source, packet), PacketSerializationError);
}
}
}
