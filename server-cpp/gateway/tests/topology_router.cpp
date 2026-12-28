#include <gtest/gtest.h>
#include <seamless/gateway/topology_router.hpp>

namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
using K = GhostEnvelopeKind;
using R = GhostRouteResult;
class TopologyRouter : public testing::Test {
  protected:
    common::AuthTime now = std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now());
    GhostTopologyLease s{GhostLeaseRole::relay, {7, "source", 10}, "gateway-a", 11, now + 1min};
    GhostTopologyLease d{GhostLeaseRole::delivery, {8, "target", 20}, "gateway-b", 12, now + 1min};
    GhostRelayRouter router{"gateway-b"};
    bool accept = true;
    std::vector<std::vector<GhostBusEnvelope>> applied;
    GhostBusEnvelope make(std::string id, K k, std::uint64_t generation, std::uint64_t seq) {
        return {std::move(id),
                k,
                s.gateway_id,
                s.zone.zone_id,
                s.zone.zone_manager_id,
                s.zone.generation,
                s.fencing_token,
                d.zone.zone_id,
                d.zone.zone_manager_id,
                d.zone.generation,
                d.fencing_token,
                generation,
                seq,
                k < K::snapshot_begin ? std::vector<std::uint8_t>{1} : std::vector<std::uint8_t>{},
                now,
                now + 1min};
    }
    R send(const GhostBusEnvelope &e) {
        return router.route(e, s, d, now, [&](const auto &items) {
            if (accept)
                applied.push_back(items);
            return accept;
        });
    }
    R send(std::string id, K k, std::uint64_t generation, std::uint64_t seq) {
        return send(make(std::move(id), k, generation, seq));
    }
};
TEST_F(TopologyRouter, RejectsSelfDuplicateExpiryAndOldFences) {
    auto e = make("m1", K::update, 1, 1);
    EXPECT_EQ(send(e), R::applied);
    EXPECT_EQ(send(e), R::rejected);
    auto bad = e;
    bad.message_id = "self";
    bad.source_gateway_id = "gateway-b";
    EXPECT_EQ(send(bad), R::rejected);
    bad = e;
    bad.message_id = "expired";
    bad.expires_utc = now - common::AuthTime::duration{1};
    EXPECT_EQ(send(bad), R::rejected);
    bad = e;
    bad.message_id = "old";
    --bad.source_relay_fence;
    EXPECT_EQ(send(bad), R::rejected);
    EXPECT_EQ(applied.size(), 1u);
}
TEST_F(TopologyRouter, AllowsSameGatewayToOwnRelayAndDelivery) {
    s.gateway_id = d.gateway_id;
    EXPECT_EQ(send("same-gateway", K::update, 1, 1), R::applied);
}
TEST_F(TopologyRouter, SnapshotAppliesOnlyOnMatchingEndAndRetriesTheSameBatch) {
    EXPECT_EQ(send("begin", K::snapshot_begin, 100, 1), R::buffered);
    EXPECT_EQ(send("u1", K::update, 100, 2), R::buffered);
    EXPECT_EQ(send("bad-end", K::snapshot_end, 101, 3), R::desynchronized);
    EXPECT_EQ(send("replacement", K::snapshot_begin, 200, 1), R::buffered);
    EXPECT_EQ(send("u2", K::update, 200, 2), R::buffered);
    accept = false;
    EXPECT_EQ(send("end", K::snapshot_end, 200, 3), R::retry);
    EXPECT_TRUE(applied.empty());
    accept = true;
    EXPECT_EQ(send("end", K::snapshot_end, 200, 3), R::applied);
    ASSERT_EQ(applied.size(), 1u);
    ASSERT_EQ(applied.front().size(), 1u);
    EXPECT_EQ(applied.front().front().message_id, "u2");
}
TEST_F(TopologyRouter, TimeoutAndIdentityMismatchRequireNewBegin) {
    auto begin = make("begin", K::snapshot_begin, 100, 1);
    begin.expires_utc = now + 1s;
    EXPECT_EQ(send(begin), R::buffered);
    now += 2s;
    EXPECT_EQ(send("late", K::update, 100, 2), R::desynchronized);
    EXPECT_TRUE(applied.empty());
    EXPECT_EQ(send("restart", K::snapshot_begin, 101, 1), R::buffered);
    ++s.zone.generation;
    ++s.fencing_token;
    EXPECT_EQ(send("mixed", K::update, 101, 2), R::desynchronized);
    EXPECT_EQ(send("blocked", K::update, 102, 1), R::desynchronized);
    EXPECT_EQ(send("new-begin", K::snapshot_begin, 102, 1), R::buffered);
}
TEST_F(TopologyRouter, StandaloneOrderingRemoveTombstoneAndSnapshotControl) {
    EXPECT_EQ(send("u2", K::update, 1, 2), R::applied);
    EXPECT_EQ(send("u1", K::update, 1, 1), R::rejected);
    EXPECT_EQ(send("remove", K::remove, 1, 3), R::applied);
    EXPECT_EQ(send("resurrect", K::update, 1, 4), R::rejected);
    auto e = make("request", K::snapshot_request, 2, 1);
    int controls = 0;
    EXPECT_EQ(router.route(
                  e, s, d, now, [](const auto &) { return false; },
                  [&](const auto &) {
                      ++controls;
                      return true;
                  }),
              R::control);
    EXPECT_EQ(controls, 1);
    EXPECT_EQ(applied.size(), 2u);
}
TEST_F(TopologyRouter, OnlyTheCurrentGenerationKeepsItsMarkAndLateRowsStayRefused) {
    for (std::uint64_t g = 1; g <= 1000; ++g) {
        const auto id = std::to_string(g);
        ASSERT_EQ(send("b" + id, K::snapshot_begin, g, 1), R::buffered);
        ASSERT_EQ(send("u" + id, K::update, g, 2), R::buffered);
        ASSERT_EQ(send("e" + id, K::snapshot_end, g, 3), R::applied);
        ASSERT_EQ(send("r" + id, K::remove, g, 4), R::applied);
    }
    EXPECT_EQ(router.mark_count(), 1u);
    const auto before = applied.size();
    // Late rows of a generation whose mark is gone, as updates and as a whole snapshot.
    EXPECT_NE(send("late-1", K::update, 999, 5), R::applied);
    EXPECT_NE(send("late-2", K::update, 999, 6), R::applied);
    EXPECT_EQ(send("late-b", K::snapshot_begin, 999, 7), R::rejected);
    EXPECT_NE(send("late-3", K::update, 999, 8), R::applied);
    EXPECT_NE(send("late-e", K::snapshot_end, 999, 9), R::applied);
    // The removal of the current generation also still holds.
    EXPECT_NE(send("same", K::update, 1000, 5), R::applied);
    EXPECT_EQ(applied.size(), before);
    EXPECT_EQ(send("next-b", K::snapshot_begin, 1001, 1), R::buffered);
    EXPECT_EQ(send("next-e", K::snapshot_end, 1001, 2), R::applied);
    EXPECT_EQ(send("next-u", K::update, 1001, 3), R::applied);
    EXPECT_EQ(router.mark_count(), 1u);
}
TEST_F(TopologyRouter, RejectsInvalidStreamKindPayloadAndLifetime) {
    auto e = make("valid", K::update, 1, 1), bad = e;
    bad.stream_generation = 0;
    EXPECT_EQ(send(bad), R::rejected);
    bad = e;
    bad.stream_sequence = 0;
    EXPECT_EQ(send(bad), R::rejected);
    bad = e;
    bad.message_id = " bad";
    EXPECT_EQ(send(bad), R::rejected);
    bad = e;
    bad.kind = K::snapshot_begin;
    EXPECT_EQ(send(bad), R::rejected);
    bad = e;
    bad.expires_utc = e.created_utc;
    EXPECT_EQ(send(bad), R::rejected);
    bad = e;
    bad.payload.resize(65 * 1024);
    EXPECT_EQ(send(bad), R::rejected);
}
TEST_F(TopologyRouter, UnsignedSequenceWrap) {
    EXPECT_EQ(send("max", K::update, 1, UINT64_MAX), R::applied);
    EXPECT_EQ(send("wrapped", K::update, 1, 1), R::applied);
}
TEST_F(TopologyRouter, PendingSnapshotRejectsStaleBeginAndAllowsWrapAwareReplacement) {
    EXPECT_EQ(send("begin", K::snapshot_begin, 100, 10), R::buffered);
    EXPECT_EQ(send("update", K::update, 100, 11), R::buffered);
    EXPECT_EQ(send("older", K::snapshot_begin, 100, 9), R::rejected);
    EXPECT_EQ(send("same", K::snapshot_begin, 100, 10), R::rejected);
    EXPECT_EQ(send("end", K::snapshot_end, 100, 12), R::applied);
    ASSERT_EQ(applied.front().size(), 1u);
    EXPECT_EQ(applied.front().front().message_id, "update");
    router = GhostRelayRouter("gateway-b");
    EXPECT_EQ(send("max-begin", K::snapshot_begin, 200, UINT64_MAX), R::buffered);
    EXPECT_EQ(send("wrapped-begin", K::snapshot_begin, 200, 1), R::buffered);
}
TEST_F(TopologyRouter, PendingSnapshotRejectsOlderGenerationAndPreservesItems) {
    EXPECT_EQ(send("begin", K::snapshot_begin, 200, 10), R::buffered);
    EXPECT_EQ(send("item", K::update, 200, 11), R::buffered);
    EXPECT_EQ(send("old", K::snapshot_begin, 199, 12), R::rejected);
    EXPECT_EQ(send("end", K::snapshot_end, 200, 12), R::applied);
    ASSERT_EQ(applied.front().size(), 1u);
    EXPECT_EQ(applied.front().front().message_id, "item");
}
TEST_F(TopologyRouter, NewLeaseFenceCanRestartStreamGeneration) {
    EXPECT_EQ(send("old", K::snapshot_begin, 500, 1), R::buffered);
    EXPECT_EQ(send("old-end", K::snapshot_end, 500, 2), R::applied);
    ++s.fencing_token;
    EXPECT_EQ(send("new", K::snapshot_begin, 3, 1), R::buffered);
    EXPECT_EQ(send("new-end", K::snapshot_end, 3, 2), R::applied);
}
} // namespace
} // namespace seamless::gateway
