#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/placement_progress.hpp>
#include <seamless/gateway/progress_http.hpp>
#include <seamless/common/http.hpp>
#include <gtest/gtest.h>
#include <future>

namespace seamless::gateway {
TEST(PlacementProgress, PrepareUsesNormalClientAndPreservesPlacementIdentity) {
    using namespace std::chrono_literals;
    constexpr auto id = "00000000-0000-4000-8000-000000000001";
    std::promise<common::HttpRequest> captured;
    common::HttpServer progress;
    progress.route(common::http::verb::post,"/api/progress/placements/prepare",
        [&](const common::HttpRequest &req,const common::PathParameters &) {
            captured.set_value(req);
            return common::response(common::http::status::ok,
                "{\"Outcome\":\"Ok\",\"PlacementId\":\"00000000-0000-4000-8000-000000000001\"}","application/json");
        });
    auto port = progress.start();
    NormalProgressHttp client("http://127.0.0.1:"+std::to_string(port),"placement-test",1s,2s);
    NormalPlacementTransport transport(client);
    PlacementRequest req;
    req.source.consumer={"user","00000000-0000-4000-8000-000000000002",1,2,
                         "00000000-0000-4000-8000-000000000003","gateway",20};
    req.source.placement_id=id;
    req.source.zone_id="manager";
    req.source.zone_name="StarterTown";
    std::promise<PlacementResponse> completed;
    auto result=completed.get_future();
    std::stop_source control;
    transport.submit(req,control.get_token(),std::chrono::steady_clock::now(),
        [&](PlacementResponse response){completed.set_value(std::move(response));});
    ASSERT_EQ(result.wait_for(3s),std::future_status::ready);
    EXPECT_EQ(result.get().outcome,"Ok");
    auto receive=captured.get_future();
    ASSERT_EQ(receive.wait_for(0s),std::future_status::ready);
    auto http=receive.get();
    EXPECT_EQ(http["X-Progress-Zone-Id"],"manager");
    EXPECT_EQ(http["X-Progress-Secret"],"placement-test");
    auto data=boost::json::parse(http.body()).as_object();
    EXPECT_EQ(data.at("RoutingOwnerFencingToken").as_int64(),20);
    EXPECT_EQ(data.at("PlacementId").as_string(),id);
    progress.stop();
}
TEST(PlacementProgress, NormalClientUsesOperationSpecificPathsAndOutcomes) {
    using namespace std::chrono_literals;
    PlacementRequest req;
    req.source.consumer={"user","00000000-0000-4000-8000-000000000002",1,2,
                         "00000000-0000-4000-8000-000000000003","gateway",20};
    req.source.placement_id="00000000-0000-4000-8000-000000000001";
    req.source.zone_id="manager";
    req.source.zone_name="StarterTown";
    req.destination=req.source;
    req.destination.placement_id="00000000-0000-4000-8000-000000000004";
    req.destination.zone_id="next-manager";
    req.transfer_id="00000000-0000-4000-8000-000000000005";
    req.handoff_id="00000000-0000-4000-8000-000000000006";
    req.payload_hash=std::string(64,'a');
    req.sequence=14;
    req.expired_seconds=31;
    const std::string root="http://127.0.0.1/api/progress/placements/";
    using Op=PlacementOperation;
    struct Case { Op op; std::string path, outcome; };
    for (const Case &row : {Case{Op::prepare,"prepare","IdempotencyConflict"},
                           Case{Op::activate,"activate","ActivePlacementExists"},
                           Case{Op::cancel,"prepared/cancel","InvalidPlacement"},
                           Case{Op::close,"close","FinalSequenceTooLow"},
                           Case{Op::orphan_close,"orphan/close","RecoveryRequired"},
                           Case{Op::switch_zone,"switch","FinalSequenceTooLow"}}) {
        SCOPED_TRACE(row.path);
        req.operation=row.op;
        const auto &id=row.op==Op::switch_zone ? req.destination.placement_id : req.source.placement_id;
        NormalProgressHttp client("http://127.0.0.1","test",1s,2s,1,1,
            [&](common::HttpCall call,auto complete) {
                EXPECT_EQ(call.url,root+row.path);
                auto obj=boost::json::parse(call.body).as_object();
                if (row.op == Op::cancel) {
                    EXPECT_FALSE(obj.contains("ZoneName"));
                }
                if (row.op == Op::close) {
                    EXPECT_EQ(obj.at("FinalSequence").as_int64(),14);
                }
                if (row.op == Op::orphan_close) {
                    EXPECT_EQ(obj.at("ZoneHeartbeatExpiredForSec").as_int64(),31);
                }
                if(row.op==Op::switch_zone) {
                    EXPECT_EQ(obj.at("SourceFinalSequence").as_int64(),14);
                    EXPECT_EQ(call.headers["X-Progress-Destination-Zone-Id"],"next-manager");
                }
                boost::json::object reply{{"Outcome",row.outcome},{"PlacementId",id}};
                complete(common::HttpResult{common::response(common::http::status::ok,boost::json::serialize(reply),"application/json"),{}});
            });
        NormalPlacementTransport transport(client);
        std::optional<PlacementResponse> result;
        transport.submit(req,{},std::chrono::steady_clock::now(),[&](auto reply){ result=std::move(reply); });
        ASSERT_TRUE(result);
        EXPECT_EQ(result->outcome,row.outcome);
        EXPECT_EQ(result->placement_id,id);
    }
}


TEST(PlacementProgress, InvalidDtoAndValidUnavailableHaveDistinctTransportMetrics) {
    using namespace std::chrono_literals;
    struct UnusedSend final : SendPort {
        bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override { return false; }
        void flush() override {}
    } send;
    GatewayMetrics metrics;
    Options options;
    Ports ports(send, options);
    ports.metrics = &metrics;
    PlacementRequest request;
    request.source.consumer = {"user","00000000-0000-4000-8000-000000000002",1,2,
                               "00000000-0000-4000-8000-000000000003","gateway",20};
    request.source.placement_id = "00000000-0000-4000-8000-000000000001";
    request.source.zone_id = "manager";
    request.source.zone_name = "StarterTown";
    std::string dto;
    NormalProgressHttp client("http://127.0.0.1", "test", 1s, 2s, 1, 0,
        [&](common::HttpCall, auto complete) {
            complete(common::HttpResult{common::response(common::http::status::ok, dto, "application/json"), {}});
        });
    client.register_executor(ports);
    NormalPlacementTransport transport(client);
    for (const char *body : {R"({"PlacementId":"00000000-0000-4000-8000-000000000001","Outcome":"Unavailable"})",
                             R"({"PlacementId":"incorrect","Outcome":"Unavailable"})", "{"}) {
        dto = body;
        std::optional<PlacementResponse> response;
        transport.submit(request, {}, std::chrono::steady_clock::now(),
            [&](PlacementResponse result) { response = std::move(result); });
        ASSERT_TRUE(response);
        EXPECT_EQ(response->outcome, "Unavailable");
    }
    const auto rendered = metrics.registry.render();
    const std::string prefix = R"(gateway_route_operations_total{from="gateway",to="progress",category="progress",outcome=")";
    EXPECT_NE(rendered.find(prefix + "ok\"} 1\n"), std::string::npos);
    EXPECT_NE(rendered.find(prefix + "error\"} 2\n"), std::string::npos);
}
}
