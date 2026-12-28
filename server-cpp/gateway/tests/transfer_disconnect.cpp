#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/transfer_runtime.hpp>
#include <gtest/gtest.h>
namespace seamless::gateway {
namespace {
struct Sink : SendPort {
    bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override { return true; }
    void flush() override {}
};
TEST(TransferStartup, InvalidCredentialsFailBeforePublishingRuntime) {
    Sink sink;
    Ports p(sink);
    try {
        create_progress_transfer_placements(p, {});
        FAIL() << "Expected missing credential rejection";
    } catch (const std::runtime_error &error) {
        EXPECT_STREQ(error.what(), "Remote progress requires the transfer handoff credential.");
    }
    EXPECT_FALSE(p.transfer);
    EXPECT_THROW(create_progress_transfer_placements(p, {}, "short"), std::invalid_argument);
    EXPECT_FALSE(p.transfer);
    std::string binary_key(32, '\0');
    create_progress_transfer_placements(p, {}, binary_key);
    ASSERT_TRUE(p.transfer);
    EXPECT_EQ(p.transfer->key, binary_key);
}
// GatewayServer.cs:6547-6553 and HostBinding.cs:714-715.
TEST(TransferDisconnect, ExactSessionCancelsDeferredIntentAndReportsRecoveryPhase) {
    Sink sink;
    Ports p(sink);
    p.transfer = std::make_shared<TransferRuntime>();
    auto t = std::make_shared<RemoteTransfer>();
    t->session = std::make_shared<GatewaySession>();
    t->session->session_id = "session";
    GatewaySession replacement;
    replacement.session_id = "session";
    t->deferred.emplace();
    p.transfer->sessions.set("session", t);
    EXPECT_EQ(consume_transfer_obligation_for_disconnect(p, replacement),
              DisconnectTransferDisposition::absent);
    EXPECT_TRUE(t->deferred);
    EXPECT_EQ(consume_transfer_obligation_for_disconnect(p, *t->session),
              DisconnectTransferDisposition::pending);
    EXPECT_FALSE(t->deferred);
    t->phase = HostTransferPhase::RecoveryRequired;
    t->deferred.emplace();
    EXPECT_EQ(consume_transfer_obligation_for_disconnect(p, *t->session),
              DisconnectTransferDisposition::recovery_required);
    EXPECT_FALSE(t->deferred);
}
} // namespace
} // namespace seamless::gateway

namespace seamless::gateway {
TEST(TransferDisconnect, OwnerObservationPreservesDeferredIntentAndPhase) {
    Sink sink;
    Ports p(sink);
    p.transfer = std::make_shared<TransferRuntime>();
    auto t = std::make_shared<RemoteTransfer>();
    auto s = t->session = std::make_shared<GatewaySession>();
    s->session_id = "session";
    t->placement.consumer = {"user", "auth", 1, 2, "claim", "gateway", 3};
    s->remote_progress_consumer = std::make_shared<RemoteProgressConsumer>(t->placement.consumer);
    s->ownership_fencing_token = 3;
    p.state.sessions.register_id(s);
    p.transfer->sessions.set(s->session_id, t);
    t->deferred.emplace();
    EXPECT_FALSE(has_lost_transfer_session_owner(p, *s));
    s->ownership_fencing_token = 4;
    EXPECT_TRUE(has_lost_transfer_session_owner(p, *s));
    GatewaySession replacement;
    replacement.session_id = s->session_id;
    EXPECT_FALSE(has_lost_transfer_session_owner(p, replacement));
    EXPECT_TRUE(t->deferred);
    EXPECT_EQ(t->phase, HostTransferPhase::PrepareInFlight);
}
} // namespace seamless::gateway
