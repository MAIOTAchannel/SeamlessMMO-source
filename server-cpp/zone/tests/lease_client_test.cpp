#include <boost/json.hpp>
#include <gtest/gtest.h>
#include <seamless/common/http.hpp>
#include <seamless/zone/lease_client.hpp>
#include <thread>

namespace seamless::zone {
namespace {
using namespace std::chrono;
using namespace std::chrono_literals;
namespace http = boost::beast::http;
std::int64_t now_ms() {
    return duration_cast<milliseconds>(system_clock::now().time_since_epoch()).count();
}
class LeaseCache : public testing::Test {
  protected:
    std::atomic<std::int64_t> expiry{};
    std::atomic<unsigned> checks{}, renews{};
    std::atomic<bool> deny_check{}, fail_renew{}, taken_over{};
    milliseconds lifetime = 30s;
    milliseconds acquire_delay{}, check_delay{}, renewal_delay{};
    common::HttpServer server;

    static auto reply(const char *outcome, boost::json::value token, std::int64_t expiry_ms) {
        return common::response(http::status::ok,
            boost::json::serialize(boost::json::object{{"Outcome", outcome}, {"FencingToken", std::move(token)},
                                                       {"ExpiresUnixMilliseconds", expiry_ms}}),
            "application/json");
    }

    void SetUp() override {
        const std::string route = "/internal/zone-outbox-leases/";
        server.route(http::verb::post, route + "acquire", [this](const auto &, const auto &) {
            std::this_thread::sleep_for(acquire_delay);
            expiry = now_ms() + lifetime.count();
            return reply("Acquired", 7, expiry.load());
        });
        server.route(http::verb::post, route + "check", [this](const auto &, const auto &) {
            ++checks;
            std::this_thread::sleep_for(check_delay);
            if (taken_over)
                return reply("Invalid", "", 0); // The exact body of zonemanager's lease_reply("Invalid", 0, 0, true).
            return reply(deny_check ? "Rejected" : "Valid", "7", expiry.load());
        });
        server.route(http::verb::post, route + "renew", [this](const auto &, const auto &) {
            ++renews;
            std::this_thread::sleep_for(renewal_delay);
            if (fail_renew)
                return reply("Unavailable", 0, 0);
            if (taken_over)
                return reply("Fenced", 0, 0);
            expiry = now_ms() + 30000;
            return reply("Renewed", 7, expiry.load());
        });
        server.route(http::verb::post, route + "release", [this](const auto &, const auto &) {
            return reply("Released", 7, expiry.load());
        });
    }
    std::unique_ptr<OutboxLease> acquire(milliseconds cache = 1000ms) {
        LeaseClient client("http://127.0.0.1:" + std::to_string(server.start()),
                           "fixture-active-credential", "fixture-recovery-credential", 2s, cache);
        return client.acquire({"zone", 1, "user", 1, "placement"}, LeaseMode::active);
    }
};
TEST_F(LeaseCache, ReusesVerificationAndChecksAgainAfterTtl) {
    auto lease = acquire(1000ms);
    for (int i = 0; i < 7; ++i)
        ASSERT_TRUE(lease->refresh(5s));
    EXPECT_EQ(checks, 0u);
    ASSERT_TRUE(lease->refresh(5s, true));
    EXPECT_EQ(checks, 1u);
    std::this_thread::sleep_for(1010ms);
    ASSERT_TRUE(lease->refresh(5s));
    ASSERT_TRUE(lease->refresh(5s));
    EXPECT_EQ(checks, 2u);
    deny_check = true;
    EXPECT_FALSE(lease->refresh(5s, true));
    EXPECT_FALSE(lease->refresh(5s));
    EXPECT_EQ(checks, 4u);
}
TEST_F(LeaseCache, ZeroTtlChecksEveryTime) {
    auto lease = acquire(0ms);
    ASSERT_TRUE(lease->refresh(5s));
    ASSERT_TRUE(lease->refresh(5s));
    EXPECT_EQ(checks, 2u);
}
TEST_F(LeaseCache, RenewsNearExpiryEvenWithFreshVerification) {
    lifetime = 9s;
    auto lease = acquire();
    const auto old_expiry = expiry.load();
    const auto renewed = lease->refresh(11s);
    ASSERT_TRUE(renewed);
    EXPECT_GT(renewed->expiry_ms, old_expiry);
    EXPECT_EQ(renews, 1u);
    ASSERT_TRUE(lease->refresh(11s));
    EXPECT_EQ(checks, 0u);
}
TEST_F(LeaseCache, RejectsRenewalThatReturnsAfterThePriorDeadline) {
    lifetime = 1s;
    renewal_delay = 1100ms;
    auto lease = acquire();
    EXPECT_FALSE(lease->refresh(0ms));
    EXPECT_EQ(renews, 1u);
    EXPECT_FALSE(lease->current());
    EXPECT_FALSE(lease->refresh(0ms));
    EXPECT_EQ(renews, 1u);
    EXPECT_EQ(checks, 0u);
}
TEST_F(LeaseCache, NeverOutlivesTheDeadlineEvenWithALongTtlAndFailingRenewals) {
    lifetime = 5400ms;
    fail_renew = true;
    auto lease = acquire(1h);
    const auto acquired = lease->refresh(0ms);
    ASSERT_TRUE(acquired);
    EXPECT_EQ(checks + renews, 0u); // Served from the cache.
    const auto limit = steady_clock::now() + 8s;
    bool lost = false;
    while (!lost && steady_clock::now() < limit) {
        const auto before = now_ms();
        const auto proof = lease->refresh(0ms);
        if (proof) {
            ASSERT_LT(before, proof->expiry_ms);
            EXPECT_EQ(proof->expiry_ms, acquired->expiry_ms);
        } else
            lost = true;
        std::this_thread::sleep_for(20ms);
    }
    EXPECT_TRUE(lost);
    EXPECT_GE(now_ms(), acquired->expiry_ms - 1);
    EXPECT_GT(renews, 0u); // The last five seconds always ask ZoneManager.
    EXPECT_FALSE(lease->refresh(0ms));
    EXPECT_FALSE(lease->current());
}
TEST_F(LeaseCache, ASlowReplyDoesNotExtendTheCache) {
    acquire_delay = check_delay = 700ms;
    auto lease = acquire(1000ms);
    std::this_thread::sleep_for(400ms); // 1100 ms after the acquire request, 400 ms after its reply.
    ASSERT_TRUE(lease->refresh(5s));
    EXPECT_EQ(checks, 1u);
    std::this_thread::sleep_for(400ms); // The same for the check.
    ASSERT_TRUE(lease->refresh(5s));
    EXPECT_EQ(checks, 2u);
}
// Pins today's behaviour; it is not an endorsement. After a takeover by recovery, or when this zone's
// registration lapses, ZoneManager answers "check" with "Invalid" and an empty token. send() drops a reply
// without our token, so refresh() treats it as no answer. Honouring it would fail every placement on a brief
// registration lapse, so changing it is a separate decision. The deadline still holds in every case.
TEST_F(LeaseCache, AnInvalidCheckKeepsTheProofUntilRenewalIsRefusedOrTheDeadlinePasses) {
    lifetime = 7s;
    auto lease = acquire();
    taken_over = true;
    const auto proof = lease->refresh(0ms, true);
    ASSERT_TRUE(proof);
    ASSERT_TRUE(lease->refresh(0ms, true));
    EXPECT_EQ(checks, 2u); // Asked both times, and the "Invalid" answer was not cached as good.
    EXPECT_EQ(renews, 0u);
    const auto wait_until = [&](std::int64_t at) { std::this_thread::sleep_for(milliseconds(at - now_ms())); };
    wait_until(proof->expiry_ms - 3000); // Inside the last five seconds refresh() renews instead.
    fail_renew = true;
    EXPECT_TRUE(lease->refresh(0ms, true)); // No answer: still ours to use.
    fail_renew = false;
    EXPECT_FALSE(lease->refresh(0ms, true)); // "Fenced" is honoured.
    EXPECT_EQ(renews, 2u);
    EXPECT_TRUE(lease->current());
    fail_renew = true;
    wait_until(proof->expiry_ms + 50);
    EXPECT_FALSE(lease->current());
    EXPECT_FALSE(lease->refresh(0ms, true));
    EXPECT_EQ(renews, 2u); // Past the deadline it does not even ask.
}
TEST_F(LeaseCache, ReleaseInvalidatesAFreshCacheEntry) {
    auto lease = acquire(1h);
    ASSERT_TRUE(lease->refresh(5s));
    EXPECT_TRUE(lease->release());
    EXPECT_FALSE(lease->refresh(5s));
    EXPECT_EQ(checks, 0u);
}
} // namespace
} // namespace seamless::zone
