#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/placement_rpc.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/common/grpc_web.hpp>
#include <gtest/gtest.h>
#include <future>
#include <mutex>
#include <thread>

namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
void check_zone_response(bool replace_session) {
    struct Sink : SendPort {
        bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override { return true; }
        void flush() override {}
    } sink;
    std::promise<void> received;
    std::string preferred, session_header, version_header;
    common::HttpServer manager;
    common::register_grpc_unary<zone_rpc::GetZoneRequest,zone_rpc::GetZoneReply>(manager,
        "/gateway.zone_manager.v1.GatewayAndZoneManager/GetZone",
        [&](const auto &req,auto &reply,common::GrpcContext &ctx) {
            preferred = req.preferred_zone_name();
            session_header = std::string(ctx.metadata["session-id"]);
            version_header = std::string(ctx.metadata["zone-query-version"]);
            reply.set_found(true);
            auto *zone = reply.mutable_zone();
            zone->set_zone_id("manager");
            zone->set_ip("127.0.0.1");
            zone->set_port(3000);
            received.set_value();
            return common::GrpcStatus{};
        });
    Options config;
    config.zone_manager_address = "http://127.0.0.1:" + std::to_string(manager.start());
    config.gateway_id = "gateway";
    config.initial_zone = "StarterTown";
    Ports ports(sink,config);
    register_player_zone_queries(ports);
    install_stores(ports,make_in_memory_stores());
    ports.start();
    PeerKey destination{SocketSide::zone,test_peer(1),1};
    ports.connect_zone = [&](const std::string &ip, std::uint16_t port) -> std::optional<PeerKey> {
        EXPECT_EQ(ip,"127.0.0.1"); EXPECT_EQ(port,3000); return destination;
    };
    GatewaySession session;
    session.session_id = "session";
    session.user_id = "user";
    session.auth_session_id = "auth";
    session.remote_initial_zone_id = 1;
    SessionOwnership owner;
    ASSERT_TRUE(stores(ports).session_owners->try_acquire("session","gateway",1,ports.clock.utc(),30s,owner));
    session.ownership_fencing_token = owner.fencing_token;
    auto *current = ports.state.sessions.insert(session);
    query_initial_zone(ports,*current);
    ASSERT_EQ(received.get_future().wait_for(3s),std::future_status::ready);
    EXPECT_EQ(preferred,"StarterTown"); EXPECT_EQ(session_header,"session"); EXPECT_EQ(version_header,"1");
    // Both objects have the same session, auth, user, generation and fencing token.
    // GatewayServer.cs IsPendingJoinCurrent compares the object reference as well.
    auto original = ports.state.sessions.retain_by_id(session.session_id);
    if (replace_session) {
        auto replacement = std::make_shared<GatewaySession>(*original);
        ports.state.sessions.publish_session(replacement);
        auto deadline = std::chrono::steady_clock::now()+3s;
        std::size_t processed = 0;
        while (!processed && std::chrono::steady_clock::now()<deadline) {
            processed = process_completed_zone_queries(ports);
            std::this_thread::yield();
        }
        ASSERT_EQ(processed,1u);
        EXPECT_EQ(replacement->zone_reservation_query_version,0);
        EXPECT_EQ(original->zone_reservation_query_version,0);
        EXPECT_TRUE(ports.state.routes.handoffs.empty());
        ports.stop();
        manager.stop();
        return;
    }
    auto until = std::chrono::steady_clock::now()+3s;
    while (ports.state.routes.handoffs.empty() && std::chrono::steady_clock::now()<until) {
        ports.run(Stage::player_query);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(current->zone_reservation_owner_fencing_token,owner.fencing_token);
    EXPECT_EQ(current->zone_reservation_query_version,1);
    EXPECT_FALSE(ports.state.routes.queries.contains("session"));
    ASSERT_TRUE(ports.state.routes.handoffs.contains(destination));
    EXPECT_TRUE(ports.state.routes.handoffs.at(destination).front().initial);
    ports.stop();
    manager.stop();
}
TEST(PlacementQuery, RegisteredSessionReservesOnlyItsMatchingGetZoneResponse) { check_zone_response(false); }
TEST(PlacementQuery, ReplacementCannotAcquireReservationsFromItsPredecessor) { check_zone_response(true); }
TEST(PlacementQuery, InitialJoinRetriesOnceWithExcludedZoneIdWhenFirstConnectFails) {
    struct Sink : SendPort {
        std::vector<Frame> frames;
        bool enqueue(PeerKey peer, lnl::View bytes, unsigned ch, lnl::DeliveryMethod method) override {
            frames.push_back({peer, {bytes.begin(), bytes.end()}, ch, method});
            return true;
        }
        void flush() override {}
    } sink;
    std::vector<std::vector<std::string>> excluded_calls;
    std::mutex calls_mutex;
    common::HttpServer manager;
    common::register_grpc_unary<zone_rpc::GetZoneRequest, zone_rpc::GetZoneReply>(
        manager, "/gateway.zone_manager.v1.GatewayAndZoneManager/GetZone",
        [&](const auto &, auto &reply, common::GrpcContext &ctx) {
            auto [begin, end] = ctx.metadata.equal_range("excluded-zone-id");
            std::vector<std::string> excluded;
            for (auto it = begin; it != end; ++it) excluded.emplace_back(it->value());
            {
                std::lock_guard lock(calls_mutex);
                excluded_calls.push_back(excluded);
            }
            reply.set_found(true);
            auto *zone = reply.mutable_zone();
            if (excluded.empty()) {
                zone->set_zone_id("dead-zone");
                zone->set_ip("127.0.0.1");
                zone->set_port(3001);
            } else {
                zone->set_zone_id("live-zone");
                zone->set_ip("127.0.0.1");
                zone->set_port(3002);
            }
            return common::GrpcStatus{};
        });
    Options config;
    config.zone_manager_address = "http://127.0.0.1:" + std::to_string(manager.start());
    config.gateway_id = "gateway";
    config.initial_zone = "StarterTown";
    Ports ports(sink, config);
    register_player_zone_queries(ports);
    install_stores(ports, make_in_memory_stores());
    ports.start();
    PeerKey live_peer{SocketSide::zone, test_peer(2), 2};
    ports.connect_zone = [&](const std::string &, std::uint16_t port) -> std::optional<PeerKey> {
        if (port == 3001) return std::nullopt;
        return live_peer;
    };
    GatewaySession session;
    session.session_id = "session";
    session.user_id = "user";
    session.auth_session_id = "auth";
    session.remote_initial_zone_id = 1;
    SessionOwnership owner;
    ASSERT_TRUE(stores(ports).session_owners->try_acquire("session", "gateway", 1, ports.clock.utc(), 30s, owner));
    session.ownership_fencing_token = owner.fencing_token;
    auto *current = ports.state.sessions.insert(session);
    query_initial_zone(ports, *current);
    auto until = std::chrono::steady_clock::now() + 3s;
    while (ports.state.routes.handoffs.empty() && std::chrono::steady_clock::now() < until) {
        ports.run(Stage::player_query);
        std::this_thread::sleep_for(1ms);
    }
    {
        std::lock_guard lock(calls_mutex);
        ASSERT_EQ(excluded_calls.size(), 2u);
        EXPECT_TRUE(excluded_calls[0].empty());
        EXPECT_EQ(excluded_calls[1], (std::vector<std::string>{"dead-zone"}));
    }
    ASSERT_TRUE(ports.state.routes.handoffs.contains(live_peer));
    EXPECT_EQ(current->zone_reservation_query_version, 2);
    ports.stop();
    manager.stop();
}
TEST(PlacementRecovery, BeginRecoveryQueriesWithExcludedManagerAndAbandonsAtDeadline) {
    struct FakeClock final : Clock {
        common::AuthTime now_utc{std::chrono::seconds(1'700'000'000)};
        std::chrono::steady_clock::time_point now_mono{std::chrono::seconds(100)};
        common::AuthTime utc() const override { return now_utc; }
        std::chrono::steady_clock::time_point monotonic() const override { return now_mono; }
    } clock;
    struct Sink : SendPort {
        std::vector<Frame> frames;
        bool enqueue(PeerKey peer, lnl::View bytes, unsigned ch, lnl::DeliveryMethod method) override {
            frames.push_back({peer, {bytes.begin(), bytes.end()}, ch, method});
            return true;
        }
        void flush() override {}
    } sink;
    std::vector<std::string> excluded_from_rpc;
    std::string preferred_from_rpc;
    std::promise<void> queried;
    common::HttpServer manager;
    common::register_grpc_unary<zone_rpc::GetZoneRequest, zone_rpc::GetZoneReply>(
        manager, "/gateway.zone_manager.v1.GatewayAndZoneManager/GetZone",
        [&](const auto &req, auto &reply, common::GrpcContext &ctx) {
            preferred_from_rpc = req.preferred_zone_name();
            auto [begin, end] = ctx.metadata.equal_range("excluded-zone-id");
            for (auto it = begin; it != end; ++it) excluded_from_rpc.emplace_back(it->value());
            reply.set_found(false);
            queried.set_value();
            return common::GrpcStatus{};
        });
    Options config;
    config.zone_manager_address = "http://127.0.0.1:" + std::to_string(manager.start());
    config.gateway_id = "gateway";
    Ports ports(sink, config, &clock);
    std::vector<PeerKey> disconnected;
    ports.disconnect = [&](PeerKey peer) {
        disconnected.push_back(peer);
        return true;
    };
    register_gameshared(ports);
    register_player_zone_queries(ports);
    install_stores(ports, make_in_memory_stores());
    ports.start();

    GatewaySession session;
    session.session_id = "session";
    session.user_id = "user";
    session.auth_session_id = "auth";
    session.client_peer = {SocketSide::client, test_peer(5), 1};
    session.current_zone_name = "Zone_A";
    SessionOwnership owner;
    ASSERT_TRUE(stores(ports).session_owners->try_acquire("session", "gateway", 1, clock.utc(), 30s, owner));
    session.ownership_fencing_token = owner.fencing_token;
    auto *active = ports.state.sessions.insert(session);

    ZoneConnection failed;
    failed.zone_name = "Zone_A";
    failed.zone_manager_id = "failed-zm";
    begin_recovery(ports, *active, &failed);
    EXPECT_TRUE(active->is_recovering);
    EXPECT_EQ(active->recovery_generation, 1);
    EXPECT_TRUE(active->recovery_excluded_zone_manager_ids.contains_key("failed-zm"));

    ports.run(Stage::recovery_attempt);
    ASSERT_EQ(queried.get_future().wait_for(3s), std::future_status::ready);
    EXPECT_EQ(preferred_from_rpc, "Zone_A");
    EXPECT_EQ(excluded_from_rpc, (std::vector<std::string>{"failed-zm"}));
    auto until = std::chrono::steady_clock::now() + 3s;
    while (active->recovery_retry_count == 0 && std::chrono::steady_clock::now() < until) {
        ports.run(Stage::player_query);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(active->recovery_retry_count, 1);

    clock.now_mono += 20s;
    ports.run(Stage::recovery_attempt);
    EXPECT_FALSE(active->is_recovering);
    EXPECT_NE(active->recovery_disconnect_utc, minimum_utc);
    EXPECT_TRUE(disconnected.empty());

    clock.now_utc += 300ms;
    ports.run(Stage::recovery_disconnect);
    EXPECT_EQ(disconnected, (std::vector<PeerKey>{session.client_peer}));
    ports.stop();
    manager.stop();
}
}
}
