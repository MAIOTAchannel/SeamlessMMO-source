#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/placement_releases.hpp>
#include <seamless/gateway/placement.hpp>
#include <packets.hpp>
#include <seamless/gateway/placement_rpc.hpp>
#include <seamless/common/grpc_web.hpp>
#include <gtest/gtest.h>
#include <future>
#include <ranges>

namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
struct Sink final : SendPort {
    bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override { return true; }
    void flush() override {}
};
TEST(PlacementRelease, SilentRpcHasFiniteTimeout) {
    std::promise<void> allow_reply;
    auto gate = allow_reply.get_future().share();
    common::HttpServer manager;
    common::register_grpc_unary<zone_rpc::ReleaseZoneRequest, zone_rpc::ReleaseZoneReply>(
        manager, "/gateway.zone_manager.v1.GatewayAndZoneManager/ReleaseZone",
        [&](const auto &, auto &, common::GrpcContext &) {
            gate.wait_for(10s);
            return common::GrpcStatus{};
        });
    auto address = "http://127.0.0.1:" + std::to_string(manager.start());
    std::stop_source cancellation;
    auto start = std::chrono::steady_clock::now();
    EXPECT_THROW(placement_release_zone(address, "session", 20, 4, cancellation.get_token()), std::exception);
    auto elapsed = std::chrono::steady_clock::now() - start;
    EXPECT_GE(elapsed, 4s);
    EXPECT_LT(elapsed, 9s);
    allow_reply.set_value();
    manager.stop();
}
TEST(PlacementRelease, SilentReleaseDoesNotBlockGetZoneOrGatewayStop) {
    std::promise<void> received;
    std::atomic_bool timeout_header{}, first_release{true};
    std::promise<void> allow_reply;
    auto gate = allow_reply.get_future().share();
    common::HttpServerOptions options;
    options.handler_workers = 8; // Four stay blocked in ReleaseZone.
    common::HttpServer manager(options);
    const std::string path = "/gateway.zone_manager.v1.GatewayAndZoneManager/";
    common::register_grpc_unary<zone_rpc::ReleaseZoneRequest, zone_rpc::ReleaseZoneReply>(
        manager, path + "ReleaseZone", [&](const auto &, auto &, common::GrpcContext &ctx) {
            timeout_header = ctx.metadata.count("grpc-timeout") != 0;
            if (first_release.exchange(false)) received.set_value();
            gate.wait_for(10s); // Bounds teardown even if cancellation regresses.
            return common::GrpcStatus{};
        });
    common::register_grpc_unary<zone_rpc::GetZoneRequest, zone_rpc::GetZoneReply>(
        manager, path + "GetZone", [](const auto &, auto &result, auto &) {
            result.set_found(true);
            return common::GrpcStatus{};
        });
    Options config;
    config.zone_manager_address = "http://127.0.0.1:" + std::to_string(manager.start());
    Sink sink;
    Ports ports(sink, config);
    auto releases = register_placement_releases(ports);
    ports.start();
    GatewaySession session;
    session.session_id = "session";
    session.zone_reservation_owner_fencing_token = 20;
    session.zone_reservation_query_version = 4;
    ASSERT_EQ(releases->submit(ports, session),PlacementReleases::Submission::accepted);
    ASSERT_EQ(received.get_future().wait_for(3s), std::future_status::ready);
    EXPECT_FALSE(timeout_header);
    for (unsigned i=1;i<PlacementReleases::outstanding_limit;++i) {
        session.session_id="queued-"+std::to_string(i);
        ASSERT_EQ(releases->submit(ports,session),PlacementReleases::Submission::accepted);
    }
    session.session_id="overflow";
    EXPECT_EQ(releases->submit(ports,session),PlacementReleases::Submission::full);
    auto queried = std::make_shared<std::promise<bool>>();
    auto result = queried->get_future();
    ports.workers.submit([queried, address = config.zone_manager_address](std::stop_token stop) {
        try {
            queried->set_value(placement_get_zone(address, {}, "session",
                                                 QueryFence{20, 5}, {}, false, stop).found());
        } catch (...) { queried->set_exception(std::current_exception()); }
    });
    ASSERT_EQ(result.wait_for(3s), std::future_status::ready);
    EXPECT_TRUE(result.get());
    auto before = std::chrono::steady_clock::now();
    testing::internal::CaptureStderr();
    ports.stop();
    const auto shutdown_log=testing::internal::GetCapturedStderr();
    EXPECT_NE(shutdown_log.find("incomplete for 128 reservation(s); relying on TTL"),std::string::npos);
    EXPECT_EQ(releases->submit(ports,session),PlacementReleases::Submission::closed);
    EXPECT_LT(std::chrono::steady_clock::now() - before, 3s);
    allow_reply.set_value();
    manager.stop();
}
TEST(PlacementRelease, BoundedWorkersDrainAcceptedJobsAndKeepNewerFence) {
    std::promise<void> four_started, allow_reply;
    auto reached=four_started.get_future();
    auto gate=allow_reply.get_future().share();
    std::atomic_uint active{}, entered{};
    common::HttpServerOptions options;
    options.handler_workers = 8; // Four stay blocked in ReleaseZone.
    common::HttpServer manager(options);
    common::register_grpc_unary<zone_rpc::ReleaseZoneRequest,zone_rpc::ReleaseZoneReply>(
        manager,"/gateway.zone_manager.v1.GatewayAndZoneManager/ReleaseZone",
        [&](const auto &,auto &reply,common::GrpcContext &ctx) {
            EXPECT_EQ(ctx.metadata["ownership-fencing-token"],"20");
            EXPECT_EQ(ctx.metadata["zone-query-version"],"4");
            EXPECT_LE(++active,PlacementReleases::concurrency);
            if (++entered==PlacementReleases::concurrency) four_started.set_value();
            gate.wait_for(10s);
            reply.set_released(1);
            --active;
            return common::GrpcStatus{};
        });
    Options config;
    config.zone_manager_address="http://127.0.0.1:"+std::to_string(manager.start());
    Sink sink;
    Ports ports(sink,config);
    auto releases=register_placement_releases(ports);
    ports.start();
    std::vector<GatewaySession *> sessions;
    for (unsigned i=0;i<PlacementReleases::outstanding_limit;++i) {
        GatewaySession session;
        session.session_id="session-"+std::to_string(i);
        session.client_peer={SocketSide::client,test_peer(static_cast<int>(i)+1),1};
        session.zone_reservation_owner_fencing_token=20;
        session.zone_reservation_query_version=4;
        sessions.push_back(ports.state.sessions.insert(session));
        ASSERT_EQ(releases->submit(ports,*sessions.back()),PlacementReleases::Submission::accepted);
    }
    ASSERT_EQ(reached.wait_for(3s),std::future_status::ready);
    EXPECT_EQ(entered,PlacementReleases::concurrency);
    EXPECT_EQ(releases->submit(ports,*sessions.front()),PlacementReleases::Submission::accepted);
    GatewaySession overflow;
    overflow.session_id="overflow";
    overflow.zone_reservation_owner_fencing_token=20;
    overflow.zone_reservation_query_version=4;
    EXPECT_EQ(releases->submit(ports,overflow),PlacementReleases::Submission::full);

    sessions.front()->zone_reservation_query_version=5;
    allow_reply.set_value();
    const auto deadline=std::chrono::steady_clock::now()+5s;
    while (std::chrono::steady_clock::now()<deadline) {
        releases->drain(ports);
        if (std::ranges::all_of(sessions | std::views::drop(1),[](const GatewaySession *s) {
            return s->zone_reservation_query_version==0;
        })) break;
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(entered,PlacementReleases::outstanding_limit);
    EXPECT_EQ(sessions.front()->zone_reservation_query_version,5);
    for (const auto *s:sessions | std::views::drop(1)) {
        EXPECT_EQ(s->zone_reservation_owner_fencing_token,0);
        EXPECT_EQ(s->zone_reservation_query_version,0);
    }
    ports.stop();
    manager.stop();
    manager.wait_for_handlers();
}
TEST(PlacementRelease, TimedOutReleaseIsReportedKeepsItsFenceAndCanBeRepeated) {
    std::promise<void> allow_reply;
    auto gate=allow_reply.get_future().share();
    std::atomic_uint calls{};
    common::HttpServerOptions options;
    common::HttpServer manager(options);
    common::register_grpc_unary<zone_rpc::ReleaseZoneRequest,zone_rpc::ReleaseZoneReply>(
        manager,"/gateway.zone_manager.v1.GatewayAndZoneManager/ReleaseZone",
        [&](const auto &,auto &reply,common::GrpcContext &) {
            if (++calls==1) gate.wait_for(15s);
            reply.set_released(1);
            return common::GrpcStatus{};
        });
    Options config;
    config.zone_manager_address="http://127.0.0.1:"+std::to_string(manager.start());
    Sink sink;
    Ports ports(sink,config);
    auto releases=register_placement_releases(ports);
    ports.start();
    GatewaySession value;
    value.session_id="session";
    value.zone_reservation_owner_fencing_token=20;
    value.zone_reservation_query_version=4;
    auto *session=ports.state.sessions.insert(value);
    ASSERT_EQ(releases->submit(ports,*session),PlacementReleases::Submission::accepted);

    std::string log;
    const auto timeout=std::chrono::steady_clock::now()+9s;
    while (log.empty() && std::chrono::steady_clock::now()<timeout) {
        testing::internal::CaptureStderr();
        releases->drain(ports);
        log=testing::internal::GetCapturedStderr();
        std::this_thread::sleep_for(5ms);
    }
    EXPECT_NE(log.find("incomplete for 1 reservation(s); relying on TTL"),std::string::npos);
    // The outcome is unknown, so the reservation must not be recorded as released.
    EXPECT_EQ(session->zone_reservation_owner_fencing_token,20);
    EXPECT_EQ(session->zone_reservation_query_version,4);

    ASSERT_EQ(releases->submit(ports,*session),PlacementReleases::Submission::accepted);
    const auto deadline=std::chrono::steady_clock::now()+3s;
    while (session->zone_reservation_query_version && std::chrono::steady_clock::now()<deadline) {
        releases->drain(ports);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(calls,2u);
    EXPECT_EQ(session->zone_reservation_owner_fencing_token,0);
    allow_reply.set_value();
    ports.stop();
    manager.stop();
    manager.wait_for_handlers();
}
enum class HangingCall { player, npc, topology };
class PlacementCancellation : public testing::TestWithParam<HangingCall> {};
TEST_P(PlacementCancellation, StopCancelsInFlightRequest) {
    std::promise<void> received, allow_reply;
    auto gate = allow_reply.get_future().share();
    common::HttpServer manager;
    auto held = [&](const auto &, auto &, common::GrpcContext &) {
        received.set_value();
        gate.wait_for(10s);
        return common::GrpcStatus{};
    };
    const std::string path = "/gateway.zone_manager.v1.GatewayAndZoneManager/";
    common::register_grpc_unary<zone_rpc::GetZoneRequest,zone_rpc::GetZoneReply>(manager,path+"GetZone",held);
    common::register_grpc_unary<zone_rpc::RuntimeZoneTopologyRequest,zone_rpc::RuntimeZoneTopologyReply>(
        manager,path+"GetRuntimeZoneTopology",held);
    Options config;
    config.zone_manager_address = "http://127.0.0.1:"+std::to_string(manager.start());
    Sink sink;
    Ports ports(sink,config);
    register_placement(ports);
    ports.start();
    switch (GetParam()) {
    case HangingCall::player: {
        GatewaySession session;
        session.session_id = "session";
        auto *s = ports.state.sessions.insert(session);
        query_initial_zone(ports,*s);
        break;
    }
    case HangingCall::npc: {
        auto source = std::make_shared<ZoneConnection>();
        source->peer = {SocketSide::zone,test_peer(1),1};
        source->zone_name = "source";
        ports.state.zones.publish_registration({"127.0.0.1",3000},source);
        netpacket::packets::NpcTransferPacket npc;
        npc.target_zone_name = "missing";
        netpacket::NetDataWriter writer;
        ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer,npc));
        ASSERT_EQ(ports.receive({source->peer,1,lnl::DeliveryMethod::reliable_ordered},writer.bytes()),
                  netpacket::ReadResult::ok);
        break;
    }
    case HangingCall::topology:
        submit_zone_query(ports, [address = config.zone_manager_address](std::stop_token stop) {
            try { placement_get_topology(address,10s,stop); } catch (const std::exception &) {}
        });
        break;
    }
    ASSERT_EQ(received.get_future().wait_for(3s),std::future_status::ready);
    auto start = std::chrono::steady_clock::now();
    ports.stop();
    EXPECT_LT(std::chrono::steady_clock::now()-start,2s);
    allow_reply.set_value();
    manager.stop();
}
INSTANTIATE_TEST_SUITE_P(Rpc,PlacementCancellation,
    testing::Values(HangingCall::player,HangingCall::npc,HangingCall::topology));

}
}
