#include <seamless/zonemanager/registry.hpp>
#include <seamless/zonemanager/redis.hpp>
#include <seamless/zonemanager/lease.hpp>
#include <seamless/zonemanager/service.hpp>
#include <seamless/common/grpc_web.hpp>
#include "gateway.pb.h"
#include "zone.pb.h"
#include <boost/json.hpp>
#include <gtest/gtest.h>
#include <atomic>
#include <cstdlib>
#include <thread>

namespace seamless::zonemanager {
namespace {
namespace http = common::http;
namespace json = boost::json;
using namespace std::chrono_literals;

class RegistryTest : public testing::TestWithParam<bool> {
protected:
    Number now = 1'000'000;
    Number generation_limit = maximum_generation;
    static constexpr Number retention = 300;
    std::unique_ptr<Redis> redis;
    std::unique_ptr<Registry> registry;

    void open(Number limit = maximum_generation) {
        generation_limit = limit;
        if (GetParam()) {
            const auto* connection = std::getenv("ZM_TEST_REDIS");
            if (!connection) GTEST_SKIP() << "Set ZM_TEST_REDIS to an isolated Redis instance";
            redis = std::make_unique<Redis>(connection, "zm-gtest-" + common::make_guid().value());
            registry = make_redis_registry(*redis, generation_limit, retention);
        } else {
            registry = make_memory_registry([this] { return now; }, generation_limit, retention);
        }
    }

    void advance(Number ms) {
        if (GetParam()) std::this_thread::sleep_for(std::chrono::milliseconds(ms + 5));
        else now += ms;
    }

    static Zone zone(std::string id, int port = 7050, std::optional<int> runtime = {}, std::string name = "world") {
        return {std::move(id), std::move(name), "127.0.0.1", port, runtime, 123};
    }

    static Query request(std::string session, Fence fence = {}, Number ttl = 5000) {
        return {std::move(session), {}, {}, {}, fence, ttl};
    }
};

TEST_P(RegistryTest, SnapshotAndDrainRevisionAreFenced) {
    open();
    if (!registry) return;
    auto original = registry->register_zone(zone("a"), 5000, false);
    ASSERT_TRUE(original.zone);
    EXPECT_EQ(registry->heartbeat("a", 124, 0, 5, 5000).status, Status::stale);
    EXPECT_EQ(registry->heartbeat("a", 123, 1, 5, 5000).status, Status::committed);
    EXPECT_EQ(registry->heartbeat("a", 123, 1, 8, 5000).status, Status::stale);
    EXPECT_EQ(registry->drain("a", 123, original.zone->revision, true).status, Status::stale);
    EXPECT_EQ(original.zone->players, 0);
    auto current = registry->get("a");
    ASSERT_TRUE(current);
    EXPECT_EQ(current->players, 5);
    auto drained = registry->drain("a", 123, current->revision, true);
    ASSERT_TRUE(drained.zone);
    EXPECT_EQ(registry->select(request("client")).status, Status::no_candidate);
    EXPECT_EQ(registry->drain("a", 123, drained.zone->revision, false).status, Status::committed);
    EXPECT_EQ(registry->select(request("client")).status, Status::committed);
}

TEST_P(RegistryTest, RuntimeLineagePersistsThroughExpiryAndCapsGeneration) {
    open(2);
    if (!registry) return;
    constexpr auto ttl = 150;
    auto first = registry->register_zone(zone("a", 7050, 7), ttl, true);
    ASSERT_TRUE(first.zone);
    EXPECT_EQ(first.zone->generation, 1);
    EXPECT_EQ(registry->register_zone(zone("b", 7051, 7), ttl, true).status, Status::duplicate_runtime);
    EXPECT_EQ(registry->register_zone(zone("b", 7051, 7, "different"), ttl, true).status, Status::lineage_mismatch);
    advance(ttl);
    auto second = registry->register_zone(zone("b", 7051, 7), ttl, true);
    ASSERT_TRUE(second.zone);
    EXPECT_EQ(second.zone->id, "a");
    EXPECT_EQ(second.zone->generation, 2);
    EXPECT_EQ(registry->heartbeat("a", 1, 0, 5, ttl).status, Status::stale);
    EXPECT_EQ(registry->register_zone(zone("c", 7052, 7), ttl, true).status, Status::generation_overflow);
}

TEST_P(RegistryTest, ConcurrentRuntimeRegistrationCommitsOneIncarnation) {
    open();
    if (!registry) return;
    std::atomic<int> successes{};
    std::vector<std::jthread> racers;
    for (int index = 0; index < 8; ++index) {
        racers.emplace_back([&, index] {
            if (registry->register_zone(zone(std::to_string(index), 7050 + index, 42), 5000, true).status == Status::committed)
                ++successes;
        });
    }
    racers.clear();
    EXPECT_EQ(successes.load(), 1);
    EXPECT_EQ(registry->snapshot().zones.size(), 1U);
}

TEST_P(RegistryTest, SnapshotDoesNotConsumeSweepAndSweepCleansReservations) {
    open();
    if (!registry) return;
    constexpr auto ttl = 150;
    ASSERT_EQ(registry->register_zone(zone("a", 7050, 7), ttl, false).status, Status::committed);
    ASSERT_EQ(registry->select(request("client")).status, Status::committed);
    advance(ttl);
    EXPECT_TRUE(registry->snapshot().zones.empty());
    EXPECT_TRUE(registry->snapshot().reservations.empty());
    EXPECT_FALSE(registry->reservation("client"));
    EXPECT_EQ(registry->sweep(), 0);
    advance(retention);
    EXPECT_EQ(registry->sweep(), 1);
    EXPECT_EQ(registry->sweep(), 0);
    EXPECT_FALSE(registry->reservation("client"));
    EXPECT_EQ(registry->register_zone(zone("b", 7050, 7), ttl, false).status, Status::committed);
}

TEST_P(RegistryTest, HeartbeatRevivesAnExpiredZoneOfTheSameGenerationWithinRetention) {
    open();
    if (!registry) return;
    constexpr auto ttl = 150;
    ASSERT_EQ(registry->register_zone(zone("a", 7050, 7), ttl, true).status, Status::committed);
    ASSERT_EQ(registry->heartbeat("a", 1, 1, 2, ttl).status, Status::committed);
    advance(ttl);
    // Expired: offline to every reader, but still retained for its own heartbeat.
    EXPECT_TRUE(registry->snapshot().zones.empty());
    EXPECT_FALSE(registry->get("a"));
    ASSERT_TRUE(registry->get_retained("a"));
    EXPECT_EQ(registry->select(request("client")).status, Status::no_candidate);
    EXPECT_EQ(registry->sweep(), 0);
    EXPECT_EQ(registry->heartbeat("a", 2, 2, 2, ttl).status, Status::stale);
    EXPECT_EQ(registry->heartbeat("a", 1, 1, 2, ttl).status, Status::stale);
    auto revived = registry->heartbeat("a", 1, 2, 3, 5000);
    ASSERT_EQ(revived.status, Status::committed);
    EXPECT_EQ(revived.zone->generation, 1);
    ASSERT_TRUE(registry->get("a"));
    EXPECT_EQ(registry->get("a")->players, 3);
    EXPECT_EQ(registry->snapshot().zones.size(), 1U);
}

TEST_P(RegistryTest, ExpiredZoneIsRemovedAfterRetentionOrWhenReplaced) {
    open();
    if (!registry) return;
    constexpr auto ttl = 150;
    ASSERT_EQ(registry->register_zone(zone("a", 7050, 7), ttl, true).status, Status::committed);
    advance(ttl + retention);
    EXPECT_EQ(registry->sweep(), 1);
    EXPECT_FALSE(registry->get_retained("a"));
    EXPECT_EQ(registry->heartbeat("a", 1, 1, 0, ttl).status, Status::not_found);
    // A restarted process registers at once over a retained entry, and the old generation cannot revive.
    ASSERT_EQ(registry->register_zone(zone("x", 7050, 7), ttl, true).status, Status::committed);
    advance(ttl);
    auto replaced = registry->register_zone(zone("x", 7050, 7), ttl, true);
    ASSERT_EQ(replaced.status, Status::committed);
    EXPECT_EQ(replaced.zone->generation, 3);
    EXPECT_EQ(registry->heartbeat("a", 2, 1, 0, ttl).status, Status::stale);
}

TEST_P(RegistryTest, RegistrationResumesTheGenerationOnlyWhileNothingNewerWasIssued) {
    open();
    if (!registry) return;
    constexpr auto ttl = 150;
    auto first = registry->register_zone(zone("a", 7050, 7), ttl, true);
    ASSERT_EQ(first.status, Status::committed);
    // A lost reply: the same live entry comes back instead of a duplicate-runtime refusal.
    auto replay = registry->register_zone(zone("x", 7050, 7), ttl, true, Resume{"a", 1});
    ASSERT_EQ(replay.status, Status::committed);
    EXPECT_EQ(replay.zone->generation, 1);
    EXPECT_EQ(registry->heartbeat("a", 1, 1, 0, ttl).status, Status::committed);
    // The entry is gone (stall past the retention); the live zone resumes generation 1.
    advance(ttl + retention);
    EXPECT_EQ(registry->sweep(), 1);
    auto resumed = registry->register_zone(zone("x", 7050, 7), ttl, true, Resume{"a", 1});
    ASSERT_EQ(resumed.status, Status::committed);
    EXPECT_EQ(resumed.zone->id, "a");
    EXPECT_EQ(resumed.zone->generation, 1);
    EXPECT_EQ(registry->heartbeat("a", 1, 1, 0, ttl).status, Status::committed);
    // Once a newer incarnation exists, the old generation can never be resumed.
    advance(ttl);
    auto restarted = registry->register_zone(zone("x", 7050, 7), ttl, true);
    ASSERT_EQ(restarted.status, Status::committed);
    EXPECT_EQ(restarted.zone->generation, 2);
    advance(ttl);
    auto stale = registry->register_zone(zone("x", 7050, 7), ttl, true, Resume{"a", 1});
    ASSERT_EQ(stale.status, Status::committed);
    EXPECT_EQ(stale.zone->generation, 3);
    EXPECT_EQ(registry->register_zone(zone("x", 7050, 7), ttl, true, Resume{"a", 0}).status, Status::invalid);
}

TEST_P(RegistryTest, RegistrationResumesWhenTheLineageItselfWasLost) {
    open();
    if (!registry) return;
    auto resumed = registry->register_zone(zone("x", 7050, 9), 5000, true, Resume{"kept", 41});
    ASSERT_EQ(resumed.status, Status::committed);
    EXPECT_EQ(resumed.zone->id, "kept");
    EXPECT_EQ(resumed.zone->generation, 41);
    EXPECT_EQ(registry->heartbeat("kept", 41, 1, 0, 5000).status, Status::committed);
}

TEST_P(RegistryTest, HeartbeatCannotBeRemovedByPreviousExpiry) {
    open();
    if (!registry) return;
    auto first = registry->register_zone(zone("a"), 150, false);
    ASSERT_TRUE(first.zone);
    ASSERT_EQ(registry->heartbeat("a", 123, 0, -7, 5000).status, Status::committed);
    advance(150);
    EXPECT_FALSE(registry->remove_expired("a", 123, first.zone->expiry));
    ASSERT_TRUE(registry->get("a"));
    EXPECT_EQ(registry->get("a")->players, 0);
    EXPECT_EQ(registry->sweep(), 0);
}

TEST_P(RegistryTest, SelectionBalancesPlayersAndReservationsAndHonorsExclusions) {
    open();
    if (!registry) return;
    ASSERT_EQ(registry->register_zone(zone("a", 7050, {}, "red"), 5000, false).status, Status::committed);
    ASSERT_EQ(registry->register_zone(zone("b", 7051, {}, "blue"), 5000, false).status, Status::committed);
    auto first = registry->select(request("one"));
    auto second = registry->select(request("two"));
    ASSERT_TRUE(first.zone && second.zone);
    EXPECT_EQ(first.zone->id, "a");
    EXPECT_EQ(second.zone->id, "b");
    auto filtered = request("three");
    filtered.preferred = "red";
    filtered.excluded = "red";
    const auto preferred = registry->select(filtered);
    ASSERT_TRUE(preferred.zone);
    EXPECT_EQ(preferred.zone->id, "a");
    filtered.excluded_ids.insert("a");
    EXPECT_EQ(registry->select(filtered).status, Status::no_candidate);
}

TEST_P(RegistryTest, WatermarkSurvivesReleaseAndFailedSelection) {
    open();
    if (!registry) return;
    ASSERT_EQ(registry->register_zone(zone("a"), 5000, false).status, Status::committed);
    constexpr Fence old_fence{9007199254740993, 9};
    constexpr Fence new_fence{9007199254740994, 1};
    auto old = request("client", old_fence, 150);
    ASSERT_EQ(registry->select(old).status, Status::committed);
    EXPECT_EQ(registry->select(old).status, Status::committed);
    auto next = request("client", new_fence, 150);
    ASSERT_EQ(registry->select(next).status, Status::committed);
    EXPECT_FALSE(registry->release("client", old_fence));
    EXPECT_EQ(registry->select(old).status, Status::stale);
    EXPECT_TRUE(registry->release("client", new_fence));
    EXPECT_EQ(registry->select(next).status, Status::stale);
    next.fence.version = 2;
    next.preferred = "missing";
    EXPECT_EQ(registry->select(next).status, Status::no_candidate);
    EXPECT_EQ(registry->select(next).status, Status::stale);
    advance(150);
    EXPECT_EQ(registry->select(old).status, Status::committed);
}

TEST_P(RegistryTest, LegacyAutoVersionAndStrictRegistrationValidation) {
    open();
    if (!registry) return;
    EXPECT_EQ(registry->register_zone(zone("invalid", 0), 5000, false).status, Status::invalid);
    EXPECT_EQ(registry->register_zone(zone("invalid", 1234, 256), 5000, true).status, Status::invalid);
    EXPECT_EQ(registry->register_zone(zone("invalid", 1234, 0), 5000, true).status, Status::invalid);
    ASSERT_EQ(registry->register_zone(zone("a"), 5000, false).status, Status::committed);
    EXPECT_EQ(registry->register_zone(zone("b"), 5000, false).status, Status::duplicate_endpoint);
    const auto legacy = registry->select(request("client"));
    ASSERT_TRUE(legacy.reservation);
    EXPECT_GT(legacy.reservation->fence.version, 0);
    const auto latest = registry->select(request("client"));
    ASSERT_TRUE(latest.reservation);
    EXPECT_GT(latest.reservation->fence.version, legacy.reservation->fence.version);
    EXPECT_FALSE(registry->release("client", legacy.reservation->fence));
    EXPECT_TRUE(registry->release("client", latest.reservation->fence));
}

INSTANTIATE_TEST_SUITE_P(Stores, RegistryTest, testing::Bool(),
    [](const auto& parameter) { return parameter.param ? "Redis" : "InMemory"; });

TEST(ServiceTest, HeartbeatAfterAStallKeepsTheZoneGeneration) {
    Number now = 1'000'000;
    auto registry = make_memory_registry([&] { return now; });
    common::HttpServer server;
    Service service(*registry, nullptr, false, common::secure_random, [&] { return now; });
    service.routes(server);
    const auto base = "http://127.0.0.1:" + std::to_string(server.start());
    common::HttpCall call;
    call.url = base + "/zone.zone_manager.v1.ZoneAndZoneManager/Register";
    ::zone::zone_manager::v1::RegisterRequest reg;
    ::zone::zone_manager::v1::RegisterReply registration;
    reg.set_zone_name("world");
    reg.set_port(7050);
    reg.set_runtime_zone_id(10);
    ASSERT_EQ(common::grpc_unary(call, reg, registration).status.code, 0);
    ASSERT_TRUE(registration.success());
    // Heartbeats failed to land for longer than the online TTL (a storage stall), then one arrives.
    now += online_ttl + 10'000;
    service.sweep();
    EXPECT_FALSE(registry->get(registration.zone_id()));
    call.url = base + "/zone.zone_manager.v1.ZoneAndZoneManager/UpdateStatus";
    call.headers.set("zone-id", registration.zone_id());
    ::zone::zone_manager::v1::UpdateStatusRequest heartbeat;
    ::zone::zone_manager::v1::UpdateStatusReply response;
    heartbeat.set_zone_generation(registration.zone_generation());
    heartbeat.set_snapshot_sequence(1);
    ASSERT_EQ(common::grpc_unary(call, heartbeat, response).status.code, 0);
    EXPECT_TRUE(response.accepted());
    ASSERT_TRUE(registry->get(registration.zone_id()));
    EXPECT_EQ(registry->get(registration.zone_id())->generation, registration.zone_generation());
    // Past the retention the entry is gone and the zone must register again.
    now += online_ttl + expired_retention;
    service.sweep();
    heartbeat.set_snapshot_sequence(2);
    ASSERT_EQ(common::grpc_unary(call, heartbeat, response).status.code, 0);
    EXPECT_FALSE(response.accepted());
    server.stop();
    server.wait_for_handlers();
}

TEST(ServiceTest, RuntimeRegistrationRequiresGenerationAndLegacyFallbackUsesPeer) {
    auto registry = make_memory_registry();
    common::HttpServer server;
    Service service(*registry);
    service.routes(server);
    const auto base = "http://127.0.0.1:" + std::to_string(server.start());
    common::HttpCall call;
    call.url = base + "/zone.zone_manager.v1.ZoneAndZoneManager/Register";
    ::zone::zone_manager::v1::RegisterRequest reg;
    ::zone::zone_manager::v1::RegisterReply registration;
    reg.set_zone_name("world");
    reg.set_port(7050);
    reg.set_runtime_zone_id(10);
    ASSERT_EQ(common::grpc_unary(call, reg, registration).status.code, 0);
    ASSERT_TRUE(registration.success());
    call.url = base + "/zone.zone_manager.v1.ZoneAndZoneManager/UpdateStatus";
    ::zone::zone_manager::v1::UpdateStatusRequest heartbeat;
    ::zone::zone_manager::v1::UpdateStatusReply response;
    heartbeat.set_player_count(3);
    ASSERT_EQ(common::grpc_unary(call, heartbeat, response).status.code, 0);
    EXPECT_FALSE(response.accepted());
    call.headers.set("zone-id", registration.zone_id());
    ASSERT_EQ(common::grpc_unary(call, heartbeat, response).status.code, 0);
    EXPECT_FALSE(response.accepted());
    heartbeat.set_zone_generation(registration.zone_generation());
    ASSERT_EQ(common::grpc_unary(call, heartbeat, response).status.code, 0);
    EXPECT_TRUE(response.accepted());
    call.headers.clear();
    call.url = base + "/zone.zone_manager.v1.ZoneAndZoneManager/Register";
    reg.clear_runtime_zone_id();
    reg.set_port(7051);
    ASSERT_EQ(common::grpc_unary(call, reg, registration).status.code, 0);
    ASSERT_TRUE(registration.success());
    call.url = base + "/zone.zone_manager.v1.ZoneAndZoneManager/UpdateStatus";
    heartbeat.clear_zone_generation();
    ASSERT_EQ(common::grpc_unary(call, heartbeat, response).status.code, 0);
    EXPECT_TRUE(response.accepted());
    ASSERT_TRUE(registry->get(registration.zone_id()));
    EXPECT_EQ(registry->get(registration.zone_id())->players, 3);
    server.stop();
    server.wait_for_handlers();
}

TEST(RedisRegistryTest, SeparateConnectionsShareAtomicReservationsAndLegacyRecords) {
    const auto* connection = std::getenv("ZM_TEST_REDIS");
    if (!connection) GTEST_SKIP() << "Set ZM_TEST_REDIS to an isolated Redis instance";
    const auto prefix = "zm-gtest-" + common::make_guid().value();
    Redis first(connection, prefix), second(connection, prefix);
    auto a = make_redis_registry(first);
    auto b = make_redis_registry(second);
    const auto expiry = utc_ms() + 10000;
    const auto legacy = json::serialize(json::object{
        {"id", "a"}, {"g", 4}, {"r", 1}, {"n", "world"}, {"ip", "127.0.0.1"},
        {"p", 7050}, {"pc", 0}, {"d", false}, {"e", expiry}});
    first.eval("redis.call('HSET',KEYS[1],'a',ARGV[1]); return redis.call('ZADD',KEYS[2],ARGV[2],'a')",
        {"zones", "zone-expiry"}, {legacy, std::to_string(expiry)});
    const auto entry = b->get("a");
    ASSERT_TRUE(entry);
    EXPECT_FALSE(entry->runtime_id);
    EXPECT_EQ(entry->sequence, 0);
    const auto now = b->heartbeat("a", 4, 1, 0, 5000);
    ASSERT_TRUE(now.zone);
    EXPECT_EQ(a->drain("a", 4, entry->revision, true).status, Status::stale);
    ASSERT_EQ(a->register_zone(Zone{"b", "world", "127.0.0.1", 7051, {}, 4}, 5000, false).status, Status::committed);
    std::vector<std::jthread> callers;
    for (int i = 1; i <= 10; ++i) {
        callers.emplace_back([&, i] {
            const Query query{std::to_string(i), {}, {}, {}, {1, 1}, 5000};
            auto& store = i % 2 ? a : b;
            EXPECT_EQ(store->select(query).status, Status::committed);
        });
    }
    callers.clear();
    int balance = 0;
    const auto snapshot = b->snapshot();
    for (const auto& seat : snapshot.reservations) balance += seat.zone == "a" ? 1 : -1;
    EXPECT_EQ(snapshot.reservations.size(), 10U);
    EXPECT_EQ(balance, 0);
}

TEST(ServiceTest, RequiredRuntimeIdRejectsMissingAndOutOfRangeIds) {
    auto registry = make_memory_registry();
    common::HttpServer server;
    Service service(*registry, nullptr, true);
    service.routes(server);
    common::HttpCall call;
    call.url = "http://127.0.0.1:" + std::to_string(server.start()) +
        "/zone.zone_manager.v1.ZoneAndZoneManager/Register";
    ::zone::zone_manager::v1::RegisterRequest registration;
    ::zone::zone_manager::v1::RegisterReply result;
    registration.set_zone_name("world");
    registration.set_port(7050);
    ASSERT_EQ(common::grpc_unary(call, registration, result).status.code, 0);
    EXPECT_FALSE(result.success());
    for (int invalid : {0, 256}) {
        registration.set_runtime_zone_id(invalid);
        ASSERT_EQ(common::grpc_unary(call, registration, result).status.code, 0);
        EXPECT_FALSE(result.success());
    }
    registration.set_runtime_zone_id(255);
    ASSERT_EQ(common::grpc_unary(call, registration, result).status.code, 0);
    EXPECT_TRUE(result.success());
    server.stop();
    server.wait_for_handlers();
}

TEST(ServiceTest, PartialInvalidAndOverflowingQueryFencesDoNotReleaseReservations) {
    auto registry = make_memory_registry();
    ASSERT_EQ(registry->register_zone(Zone{"zone", "world", "127.0.0.1", 7050, {}, 1}, 5000, false).status, Status::committed);
    common::HttpServer server;
    Service service(*registry);
    service.routes(server);
    const auto base = "http://127.0.0.1:" + std::to_string(server.start()) +
        "/gateway.zone_manager.v1.GatewayAndZoneManager/";
    common::HttpCall call;
    call.url = base + "GetZone";
    call.headers.set("session-id", "client");
    ::gateway::zone_manager::v1::GetZoneRequest query;
    ::gateway::zone_manager::v1::GetZoneReply selection;
    ASSERT_EQ(common::grpc_unary(call, query, selection).status.code, 0);
    ASSERT_TRUE(selection.found());
    call.url = base + "ReleaseZone";
    ::gateway::zone_manager::v1::ReleaseZoneRequest release;
    ::gateway::zone_manager::v1::ReleaseZoneReply result;
    release.set_session_id("client");
    for (const auto& [owner, version] : std::vector<std::pair<std::string, std::string>>{
        {"1", ""}, {"", "1"}, {"0", "1"}, {"1", "0"}, {"-1", "1"}, {"1", "-1"}, {"x", "1"}, {"1", "9223372036854775808"}}) {
        call.headers.clear();
        if (!owner.empty()) call.headers.set("ownership-fencing-token", owner);
        if (!version.empty()) call.headers.set("zone-query-version", version);
        ASSERT_EQ(common::grpc_unary(call, release, result).status.code, 0);
        EXPECT_EQ(result.released(), 0);
    }
    call.headers.clear();
    ASSERT_EQ(common::grpc_unary(call, release, result).status.code, 0);
    EXPECT_EQ(result.released(), 1);
    server.stop();
    server.wait_for_handlers();
}

TEST(ServiceTest, RedisTrafficMetricsExposeOnlyCountsAndConnectionState) {
    const auto* connection = std::getenv("ZM_TEST_REDIS");
    if (!connection) GTEST_SKIP() << "Set ZM_TEST_REDIS to an isolated Redis instance";
    const auto prefix = "zm-gtest-" + common::make_guid().value();
    Redis redis(connection, prefix);
    auto registry = make_redis_registry(redis);
    common::HttpServer server;
    Service service(*registry, &redis);
    service.routes(server);
    service.refresh_metrics();
    common::HttpCall call;
    call.url = "http://127.0.0.1:" + std::to_string(server.start()) + "/metrics";
    const auto metrics = common::http_request(call).response;
    ASSERT_TRUE(metrics);
    EXPECT_EQ(metrics->result(), http::status::ok);
    EXPECT_NE(metrics->body().find("zonemanager_redis_operations_total 1"), std::string::npos);
    EXPECT_NE(metrics->body().find("zonemanager_redis_connected 1"), std::string::npos);
    EXPECT_EQ(metrics->body().find(prefix), std::string::npos);
    EXPECT_EQ(metrics->body().find(connection), std::string::npos);
    server.stop();
    server.wait_for_handlers();
}

TEST(LeaseTest, IdentityEncodingIsCanonicalAndUnambiguous) {
    const LeaseIdentity identity{"ab", "c", "ABCD0000-0000-0000-0000-000000000001", 1, 2};
    auto equivalent = identity;
    equivalent.placement = "abcd0000-0000-0000-0000-000000000001";
    EXPECT_EQ(identity_field(identity), identity_field(equivalent));
    equivalent.zone = "a";
    equivalent.user = "bc";
    EXPECT_NE(identity_field(identity), identity_field(equivalent));
}

class LeaseHttpTest : public testing::Test {
protected:
    std::unique_ptr<Redis> redis;
    std::unique_ptr<Registry> registry;
    common::HttpServer server;
    std::string base;
    json::object body;
    static constexpr auto active = "test-active-credential";
    static constexpr auto recovery = "test-recovery-credential";
    static constexpr auto validator = "test-validation-credential";
    static constexpr auto auth = "X-Zone-Outbox-Lease-Credential";
    static constexpr auto validate_auth = "X-Zone-Outbox-Lease-Validator-Credential";

    void SetUp() override {
        const auto* connection = std::getenv("ZM_TEST_REDIS");
        if (!connection) GTEST_SKIP() << "Set ZM_TEST_REDIS to an isolated Redis instance";
        redis = std::make_unique<Redis>(connection, "zm-lease-test-" + common::make_guid().value());
        registry = make_redis_registry(*redis);
        ASSERT_EQ(registry->register_zone(
            Zone{"zone", "world", "127.0.0.1", 7050, 1, 1}, 5000, true).status, Status::committed);
        register_lease_routes(server, *redis, {active, recovery, validator});
        base = "http://127.0.0.1:" + std::to_string(server.start()) + "/internal/zone-outbox-leases/";
        body = {{"HolderId", "a0000000000000000000000000000001"}, {"RequestId", "b0000000000000000000000000000001"},
            {"ZoneId", "zone"}, {"RuntimeGeneration", 1}, {"UserId", "player"}, {"SessionEpoch", 2},
            {"PlacementId", "ABCD0000-0000-0000-0000-000000000001"}, {"Mode", "Active"}, {"TtlMilliseconds", 4000}};
    }

    void TearDown() override {
        server.stop();
        server.wait_for_handlers();
    }

    common::HttpResponse post(std::string action, std::string wire, const char* secret = active,
                              const char* header = auth, std::string token = {}) {
        common::HttpCall call;
        call.url = base + action;
        call.method = http::verb::post;
        call.body = std::move(wire);
        call.headers.set(header, secret);
        if (!token.empty()) call.headers.set("X-Zone-Outbox-Fencing-Token", token);
        return common::http_request(call).response.value();
    }

    static json::object parse(const common::HttpResponse& reply) {
        EXPECT_EQ(reply.result(), http::status::ok);
        return json::parse(reply.body()).as_object();
    }

    json::object proof(const json::object& lease) {
        auto result = body;
        result.erase("TtlMilliseconds");
        result["FencingToken"] = std::to_string(lease.at("FencingToken").as_int64());
        result["ExpiresUnixMilliseconds"] = lease.at("ExpiresUnixMilliseconds");
        return result;
    }
};

TEST_F(LeaseHttpTest, ActiveExclusiveReplayAndTupleCas) {
    const auto request = json::serialize(body);
    auto acquired = parse(post("acquire", request));
    EXPECT_EQ(acquired.at("Outcome").as_string(), "Acquired");
    const auto token = std::to_string(acquired.at("FencingToken").as_int64());
    EXPECT_EQ(parse(post("acquire", request)).at("Outcome").as_string(), "Replay");
    auto foreign = body;
    foreign["RequestId"] = "c0000000000000000000000000000001";
    EXPECT_EQ(parse(post("acquire", json::serialize(foreign))).at("Outcome").as_string(), "Conflict");
    EXPECT_EQ(parse(post("renew", json::serialize(foreign), active, auth, token)).at("Outcome").as_string(), "Fenced");
    EXPECT_EQ(parse(post("release", json::serialize(foreign), active, auth, token)).at("Outcome").as_string(), "Fenced");
    EXPECT_EQ(parse(post("release", request, active, auth, token)).at("Outcome").as_string(), "Released");
    EXPECT_EQ(parse(post("release", request, active, auth, token)).at("Outcome").as_string(), "Fenced");
}

TEST_F(LeaseHttpTest, ValidationIsReadOnlyAndRenewFencesOldProof) {
    const auto request = json::serialize(body);
    const auto acquired = parse(post("acquire", request));
    const auto original = proof(acquired);
    const auto token = std::string(original.at("FencingToken").as_string());
    const auto validated = parse(post("validate", json::serialize(original), validator, validate_auth));
    EXPECT_EQ(validated.at("Outcome").as_string(), "Valid");
    EXPECT_EQ(validated.at("ExpiresUnixMilliseconds"), acquired.at("ExpiresUnixMilliseconds"));
    EXPECT_EQ(parse(post("check", json::serialize(original))).at("Outcome").as_string(), "Valid");
    EXPECT_EQ(post("check", json::serialize(original), validator, validate_auth).result(), http::status::forbidden);
    const std::vector<std::pair<std::string, json::value>> changes{
        {"HolderId", "c0000000000000000000000000000001"}, {"RequestId", "c0000000000000000000000000000001"},
        {"ZoneId", "different"}, {"UserId", "different"}, {"RuntimeGeneration", 2}, {"SessionEpoch", 3},
        {"PlacementId", "abcd0000-0000-0000-0000-000000000002"}, {"Mode", "Recovery"},
        {"FencingToken", json::string(std::to_string(acquired.at("FencingToken").as_int64() + 1))},
        {"ExpiresUnixMilliseconds", acquired.at("ExpiresUnixMilliseconds").as_int64() + 1}};
    for (const auto& [field, value] : changes) {
        auto wrong = original;
        wrong[field] = value;
        EXPECT_EQ(parse(post("check", json::serialize(wrong), field == "Mode" ? recovery : active))
            .at("Outcome").as_string(), "Invalid") << field;
    }
    body["TtlMilliseconds"] = 8000;
    const auto renewed = parse(post("renew", json::serialize(body), active, auth, token));
    EXPECT_EQ(renewed.at("Outcome").as_string(), "Renewed");
    EXPECT_EQ(parse(post("check", json::serialize(original))).at("Outcome").as_string(), "Invalid");
    EXPECT_EQ(parse(post("check", json::serialize(proof(renewed)))).at("Outcome").as_string(), "Valid");
}

TEST_F(LeaseHttpTest, StrictJsonCredentialAndBodyLength) {
    const auto request = json::serialize(body);
    EXPECT_EQ(post("acquire", request, recovery).result(), http::status::forbidden);
    auto invalid = body;
    invalid["SessionEpoch"] = 0;
    EXPECT_EQ(post("acquire", json::serialize(invalid)).result(), http::status::forbidden);
    invalid = body;
    std::string multibyte;
    for (int i = 0; i < 43; ++i) multibyte += "\xe6\x97\xa5";
    invalid["UserId"] = multibyte;
    EXPECT_EQ(post("acquire", json::serialize(invalid)).result(), http::status::forbidden);
    EXPECT_EQ(post("renew", request).result(), http::status::bad_request);
    EXPECT_EQ(post("release", request).result(), http::status::forbidden);
    EXPECT_EQ(post("acquire", request + std::string(4096 - request.size(), ' ')).result(), http::status::ok);
    EXPECT_EQ(post("acquire", request + std::string(4097 - request.size(), ' ')).result(), http::status::forbidden);
    EXPECT_EQ(post("acquire", "{\"Mode\":\"Active\"," + request.substr(1)).result(), http::status::forbidden);
    body["Extra"] = 1;
    EXPECT_EQ(post("acquire", json::serialize(body)).result(), http::status::forbidden);
}

TEST_F(LeaseHttpTest, RecoveryWaitsForRegistrySweepAndRetainsExactCounter) {
    constexpr Number heartbeat_ttl = 200;
    constexpr Number retention = 500;
    registry = make_redis_registry(*redis, maximum_generation, retention);
    redis->eval("return redis.call('SET',KEYS[1],ARGV[1])", {"outbox-fencing-counter"}, {"9007199254740992"});
    ASSERT_EQ(registry->heartbeat("zone", 1, 0, 0, heartbeat_ttl).status, Status::committed);
    const auto heartbeat_done = std::chrono::steady_clock::now();
    auto active_reply = parse(post("acquire", json::serialize(body)));
    EXPECT_EQ(active_reply.at("FencingToken").as_int64(), 9007199254740993);
    auto active_proof = proof(active_reply);
    body["Mode"] = "Recovery";
    const auto request = json::serialize(body);
    EXPECT_EQ(parse(post("acquire", request, recovery)).at("Outcome").as_string(), "Conflict");
    std::this_thread::sleep_until(heartbeat_done + std::chrono::milliseconds(heartbeat_ttl) + 20ms);
    ASSERT_FALSE(registry->get("zone"));
    ASSERT_EQ(registry->sweep(), 0);
    EXPECT_EQ(parse(post("acquire", request, recovery)).at("Outcome").as_string(), "Conflict");
    EXPECT_EQ(parse(post("validate", json::serialize(active_proof), validator, validate_auth)).at("Outcome").as_string(), "Valid");

    std::this_thread::sleep_until(heartbeat_done + std::chrono::milliseconds(heartbeat_ttl + retention) + 20ms);
    ASSERT_EQ(registry->sweep(), 1);
    auto acquired = parse(post("acquire", request, recovery));
    ASSERT_EQ(acquired.at("Outcome").as_string(), "Acquired");
    EXPECT_EQ(acquired.at("FencingToken").as_int64(), 9007199254740994);
    EXPECT_EQ(parse(post("acquire", request, recovery)).at("Outcome").as_string(), "Replay");
    EXPECT_EQ(parse(post("validate", json::serialize(active_proof), validator, validate_auth)).at("Outcome").as_string(), "Invalid");
    const auto recovery_proof = json::serialize(proof(acquired));
    EXPECT_EQ(parse(post("check", recovery_proof, recovery)).at("Outcome").as_string(), "Valid");
    EXPECT_EQ(post("check", recovery_proof, active).result(), http::status::forbidden);
}

TEST_F(LeaseHttpTest, CounterOverflowIsUnavailableAndLeavesNoLease) {
    redis->eval("return redis.call('SET',KEYS[1],ARGV[1])", {"outbox-fencing-counter"}, {"9223372036854775807"});
    EXPECT_EQ(parse(post("acquire", json::serialize(body))).at("Outcome").as_string(), "Unavailable");
    EXPECT_EQ(redis->eval("return redis.call('HLEN',KEYS[1])", {"outbox-leases"}).as_int64(), 0);
}

TEST_F(LeaseHttpTest, RegistryBecomingLiveFencesRecoveryValidationAndRenewal) {
    body["ZoneId"] = "recovering";
    body["Mode"] = "Recovery";
    const auto request = json::serialize(body);
    const auto acquired = parse(post("acquire", request, recovery));
    const auto original = proof(acquired);
    const auto token = std::string(original.at("FencingToken").as_string());
    ASSERT_EQ(acquired.at("Outcome").as_string(), "Acquired");
    ASSERT_EQ(registry->register_zone(Zone{"recovering", "world", "127.0.0.1", 7051, {}, 1}, 5000, false).status, Status::committed);
    EXPECT_EQ(parse(post("validate", json::serialize(original), validator, validate_auth)).at("Outcome").as_string(), "Invalid");
    EXPECT_EQ(parse(post("renew", request, recovery, auth, token)).at("Outcome").as_string(), "Fenced");
}

TEST_F(LeaseHttpTest, ValidationRejectsExpiredLease) {
    body["TtlMilliseconds"] = 100;
    auto acquired = parse(post("acquire", json::serialize(body)));
    auto request = json::serialize(proof(acquired));
    std::this_thread::sleep_for(120ms);
    EXPECT_EQ(parse(post("validate", request, validator, validate_auth)).at("Outcome").as_string(), "Invalid");
}
}
}
