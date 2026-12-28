#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/recovery_ready.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
TEST(RecoveryReady, PublishesInOrderAndStopsAtEachFailedFence) {
    struct Sink : SendPort {
        bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override { return false; }
        void flush() override {}
    } sink;
    const std::vector<std::string> order{"presence", "current", "renew", "batch", "mark", "reservation",
        "accepted", "activate", "remove", "join"};
    for (std::size_t fail = 0; fail <= 8; ++fail) {
        SCOPED_TRACE(fail);
        Ports ports(sink);
        GatewaySession session;
        session.session_id = "session";
        session.user_id = "user";
        session.client_peer = {SocketSide::client, test_peer(1), 1};
        ZoneConnection zone;
        zone.zone_id = 2;
        zone.zone_name = "zone";
        zone.peer = {SocketSide::zone, test_peer(2), 1};
        std::vector<std::string> calls;
        auto step = [&](std::string name) {
            calls.push_back(std::move(name));
            return fail == 8 || calls.size()-1 != fail;
        };
        PreparedAdmissionProjection projection{7, 23, 50, [&](Ports &, GatewaySession &s) {
            EXPECT_EQ(s.remote_current_health, 23);
            return step("batch");
        }};
        ReadyAdmissionActions actions{
            [&](const auto &p) {
                EXPECT_FALSE(session.zone_peer.has_value());
                EXPECT_EQ(p.current_health, 23);
                EXPECT_EQ(p.maximum_health, 50);
                return step("presence");
            }, [&] { return step("current"); }, [&] {
                EXPECT_EQ(session.zone_peer, zone.peer);
                EXPECT_EQ(session.remote_batch_sequence, 7);
                EXPECT_EQ(session.remote_current_health, 23);
                EXPECT_EQ(session.remote_maximum_health, 50);
                return step("renew");
            }, [&] { return step("mark"); }, [&] { return step("reservation"); },
            [&] { return step("accepted"); }, [&] { return step("activate"); }, [&] { step("remove"); }
        };
        auto result = publish_ready_admission(ports, session, zone, projection, actions, [&](std::string_view line) {
            EXPECT_NE(line.find("Zone.Join"), line.npos);
            EXPECT_EQ(ports.state.peers.peers(session.client_peer), std::vector<PeerKey>{zone.peer});
            EXPECT_EQ(session.remote_next_invalidation_poll_utc, minimum_utc);
            step("join");
        });
        auto expected = order;
        if (fail < 8) expected.resize(fail + 1);
        EXPECT_EQ(calls, expected);
        EXPECT_EQ(result, fail < 7 ? ReadyAdmissionResult::rejected :
                          fail == 7 ? ReadyAdmissionResult::activation_failed : ReadyAdmissionResult::joined);
        EXPECT_EQ(session.remote_next_invalidation_poll_utc != minimum_utc, fail == 8);
        if (fail == 8) {
            const auto delay = session.remote_next_invalidation_poll_utc - ports.clock.utc();
            EXPECT_GT(delay, std::chrono::seconds(1));
            EXPECT_LE(delay, std::chrono::seconds(4));
        }
    }
}
}

#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/progress_http.hpp>

namespace seamless::gateway {
TEST(RecoveryReady, ExpiresAllQueuedAdmissionsAtTheInclusiveDeadline) {
    struct Sink : SendPort {
        bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override { return true; }
        void flush() override {}
    } sink;
    struct FrozenClock : Clock {
        common::AuthTime utc() const override { return {}; }
        std::chrono::steady_clock::time_point monotonic() const override { return {}; }
    } clock;
    Options config; config.max_placements = config.max_zones = 1;
    Ports ports(sink, config, &clock);
    using namespace std::chrono_literals;
    NormalProgressHttp http("http://localhost", "test", 1s, 3s, 1, 0,
                            [](auto, auto) { ADD_FAILURE() << "Unexpected HTTP"; });
    create_gather_permits(ports, http, [](const auto &, auto, auto, auto, bool &) {return std::shared_ptr<void>{};});
    auto *ledger = admission_ledger(ports);
    ASSERT_NE(ledger, nullptr);
    auto insert = [&](std::string id, std::optional<common::AuthTime> deadline) {
        auto entry = std::make_shared<InitialAdmission>();
        entry->session = std::make_shared<GatewaySession>();
        entry->session->session_id = id;
        entry->attempt.placement.consumer.auth_session_id = id;
        entry->zone = std::make_shared<ZoneConnection>();
        entry->ready_deadline = deadline;
        ledger->pending.set(id, entry);
        return entry;
    };
    auto past = insert("past", clock.utc() - 1ms);
    auto equal = insert("equal", clock.utc());
    auto future = insert("future", clock.utc() + 1ms);
    auto never_queued = insert("not-queued", {});
    expire_remote_ready_deadlines(ports);
    EXPECT_EQ(ledger->pending.size(), 2u);
    EXPECT_EQ(ledger->cleanup.get("past"), past);
    EXPECT_EQ(ledger->cleanup.get("equal"), equal);
    EXPECT_EQ(ledger->pending.get("future"), future);
    EXPECT_EQ(ledger->pending.get("not-queued"), never_queued);
    dispose_progress_gather_permits(ports);
}
}
