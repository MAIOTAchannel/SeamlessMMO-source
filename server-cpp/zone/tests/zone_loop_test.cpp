#include <seamless/zone/throttled_log.hpp>
#include <sstream>
#include <seamless/zone/connector_settings.hpp>
#include <seamless/zone/host_outbox_probe.hpp>
#include <seamless/zone/agones.hpp>
#include <seamless/zone/prefab_movement.hpp>
#include <seamless/zone/zone_loop.hpp>
#include <seamless/zone/metrics.hpp>
#include <seamless/zone/drain.hpp>
#include <seamless/zone/outbox_retirement_diagnostics.hpp>
#include <gtest/gtest.h>
#include <fstream>
#include <filesystem>

namespace seamless::zone {
TEST(ZoneHost, FixedUpdatePrecedesUpdateAndLateUpdateAcrossLongFrames) {
    std::vector<int> order;
    std::vector<FrameTime> fixed, update;
    FrameSystems s;
    int n=0;
    for(auto* f:{&s.bounded_metrics,&s.admission,&s.respawn,&s.vitals,&s.guardian,&s.drain_wave,
                 &s.interest,&s.boundary,&s.router,&s.enemy_ownership,&s.enemy_registration,&s.movement_input,
                 &s.poll,&s.ai,&s.movement,&s.spawn,&s.combat,&s.skill,&s.projectiles,&s.drain,&s.movement_publish,
                 &s.npc,&s.ghost,&s.flush}) {
        *f=[&,step=n++](const FrameTime& time){
            order.push_back(step);
            if(step==0) fixed.push_back(time);
            if(step==10) update.push_back(time);
        };
    }
    ZoneLoop loop;
    loop.frame(.05,0,s);
    std::vector<int> expected;
    for(int i=0;i<10;++i) expected.push_back(i);
    for(int i=0;i<24;++i) expected.push_back(i);
    EXPECT_EQ(expected,order);
    ASSERT_EQ(fixed.size(),2u);
    EXPECT_FLOAT_EQ(fixed.back().time,.04f);
    EXPECT_FLOAT_EQ(fixed.back().delta,.02f);
    loop.frame(1.,0,s);
    ASSERT_EQ(update.size(),2u);
    EXPECT_FLOAT_EQ(update.back().unscaled_time,1.05f);
    EXPECT_FLOAT_EQ(update.back().delta,.33333334f);
    EXPECT_FLOAT_EQ(update.back().time,.05f+.33333334f);
}
TEST(ZoneHost, StartupMatchesDedicatedServerMonoPrometheusOutput) {
    std::ifstream input(std::filesystem::path(__FILE__).parent_path() / "metrics_startup.prom");
    ASSERT_TRUE(input);
    std::string expected{std::istreambuf_iterator<char>(input),{}};
    expected.erase(std::remove(expected.begin(),expected.end(),'\r'),expected.end());
    EXPECT_EQ(expected,ZoneMetrics{}.render());
}
TEST(ZoneHost, SourceRetirementSnapshotAndFixedMetricFamilies) {
    ZoneMetrics metrics;
    const auto initial=metrics.render();
    EXPECT_NE(initial.find("zoneserver_frame_interval_seconds{stat=\"max\"} 0\n"),initial.npos);
    EXPECT_NE(initial.find("zoneserver_source_retire_snapshot_available 0\n"),initial.npos);
    EXPECT_EQ(initial.find("zoneserver_source_retire_snapshot_sequence"),initial.npos);
    auto stages=std::array<int,16>{};
    stages.back()=3;
    metrics.publish_retirement(stages,2,1);
    SourceRetirementDiagnostics::record(SourceRetirementEvent::ReceiptReady);
    const auto text=metrics.render();
    EXPECT_NE(text.find("zoneserver_source_retire_snapshot_sequence 1\n"),text.npos);
    EXPECT_NE(text.find("zoneserver_source_retire_obligations{stage=\"RecoveryRequired\"} 3\n"),text.npos);
    EXPECT_NE(text.find("zoneserver_source_retire_receipt_retries 1\n"),text.npos);
    EXPECT_NE(text.find("zoneserver_source_retire_events_total{event=\"ReceiptReady\"} " +
        std::to_string(SourceRetirementDiagnostics::snapshot()[static_cast<unsigned>(SourceRetirementEvent::ReceiptReady)])+"\n"),text.npos);
    metrics.publish_retirement({},0,0);
    EXPECT_EQ(metrics.render().find("zoneserver_source_retire_local_leaves"),text.npos);
}
TEST(ZoneHost, SignalDrainWaitsForPopulationThenPumpsForFiveSeconds) {
    Drain drain("http://127.0.0.1");
    int waves=0, stops=0;
    auto update=[&](float now,bool signal){
        return drain.update(now,signal,"",1,[&](bool yes){waves+=yes?1:-1;},[&]{++stops;},[]{return false;});
    };
    EXPECT_FALSE(update(10,true));
    EXPECT_FALSE(update(70,false));
    EXPECT_EQ(0,stops);
    EXPECT_FALSE(update(70.1f,false));
    EXPECT_EQ(1,stops);
    EXPECT_FALSE(update(75.f,false));
    EXPECT_TRUE(update(75.1f,false));
    EXPECT_EQ(1,stops);
    EXPECT_EQ(1,waves);
}
}

namespace seamless::zone {
TEST(ZoneHost, MetricsHttpServesProbeAndScrapeRoutes) {
    ZoneMetrics metrics;
    const auto port = metrics.listen(0);
    for (const auto* path : {"/", "/healthz", "/metrics", "/unknown"}) {
        common::HttpCall call;
        call.url = "http://127.0.0.1:" + std::to_string(port) + path;
        const auto result = common::http_request(call);
        ASSERT_TRUE(result.response) << path;
        if (std::string_view(path) == "/unknown") {
            EXPECT_EQ(404, result.response->result_int());
        } else {
            EXPECT_EQ(200, result.response->result_int());
            // The scrape route appends the process_* families to the zone text.
            if (std::string_view(path) == "/metrics") {
                EXPECT_TRUE(result.response->body().starts_with(metrics.render() + "# HELP process_cpu_seconds_total "));
            } else { EXPECT_EQ("OK\n", result.response->body()); }
        }
    }
}

TEST(ZoneHost, MetricsHttpMatchesPathsForPostAndHead) {
    ZoneMetrics metrics;
    const auto port = metrics.listen(0);
    for (auto method : {common::http::verb::head, common::http::verb::post}) {
        for (auto path : {"/MeTrIcS?query=1", "/HEALTHZ", "/", "/healthz/unknown"}) {
            common::HttpCall call;
            call.method = method;
            call.url = "http://127.0.0.1:" + std::to_string(port) + path;
            const auto response = common::http_request(call);
            ASSERT_TRUE(response.response);
            const bool found = std::string_view(path) != "/healthz/unknown";
            EXPECT_EQ(found ? 200 : 404, response.response->result_int());
            if (method == common::http::verb::head) { EXPECT_TRUE(response.response->body().empty()); }
            else if (found && path[1] == 'M') { EXPECT_TRUE(response.response->body().starts_with(metrics.render())); }
            else if (found) { EXPECT_EQ("OK\n", response.response->body()); }
        }
    }
}
TEST(ZoneHost, AgonesSubmitsShutdownBeforeReturningWithoutWaitingForSdkResponse) {
    using namespace std::chrono_literals;
    std::promise<void> received, release;
    auto received_future = received.get_future();
    auto release_future = release.get_future();
    common::HttpServerOptions options;
    options.port = 0;
    common::HttpServer sdk(options);
    std::string body;
    sdk.route(common::http::verb::post, "/shutdown", [&](const auto& request, const auto&) {
        body = request.body();
        received.set_value();
        release_future.wait_for(3s);
        return common::response(common::http::status::ok);
    });
    const auto port = sdk.start();
    auto done = std::async(std::launch::async, [port] {
        Agones agones(std::to_string(port));
        agones.shutdown();
        agones.shutdown();
    });
    EXPECT_EQ(received_future.wait_for(2s), std::future_status::ready);
    EXPECT_EQ(done.wait_for(500ms), std::future_status::ready);
    release.set_value();
    done.get();
    sdk.stop();
    sdk.wait_for_handlers();
    EXPECT_EQ(body, "{}");
}
TEST(ZoneHost, EnemyCapsuleAndMovementUseSerializedPrefab) {
    const auto* directory = std::getenv("ZONE_ADMIN_TEST_PACK");
    if (!directory) GTEST_SKIP() << "Set ZONE_ADMIN_TEST_PACK to the exported DebugScene_PP pack";
    const auto pack = load_pack(directory);
    const auto cfg = prefab_movement(pack.nodes.at(pack.prefabs.at("Entity/Enemy01")));
    EXPECT_EQ(cfg.filter.layer_mask, static_cast<std::uint32_t>(-65));
    EXPECT_FLOAT_EQ(cfg.probe, .12f);
    EXPECT_FLOAT_EQ(cfg.slope, 50.f);
    EXPECT_FLOAT_EQ(cfg.move_speed, 2.5f);
    EXPECT_FLOAT_EQ(cfg.lossy_scale.y, .7f);
    EXPECT_FLOAT_EQ(cfg.radius, .5f);
    EXPECT_FLOAT_EQ(cfg.height, 2.f);
    EXPECT_EQ(cfg.axis, 1);
}

TEST(ZoneHost, OutboxProbeFlushesOneByteAndCleansUpOrRejectsReadOnlyRoot) {
    auto dir = std::filesystem::temp_directory_path() / common::make_guid().value();
    ASSERT_TRUE(std::filesystem::create_directory(dir));
    EXPECT_NO_THROW(probe_outbox_storage(dir));
    EXPECT_TRUE(std::filesystem::is_empty(dir));
    EXPECT_TRUE(std::filesystem::remove(dir));
    if (const auto* ro = std::getenv("ZONE_ADMIN_TEST_PACK")) {
        try {
            probe_outbox_storage(ro);
            FAIL() << "Expected the pack mount to be read-only";
        } catch (const std::system_error& error) {
            EXPECT_EQ(error.code().value(), EROFS);
        }
    }
}

TEST(ZoneHost, SerializedInterestDistanceTiersAndIntervalsUseUnityBoundaries) {
    boost::json::object fields{{"nearTierMaxDistance", 2}, {"midTierMaxDistance", 4},
        {"nearTierDivisor", 2}, {"midTierDivisor", 4}, {"farTierDivisor", 8},
        {"interestRefreshIntervalSec", .25}, {"visibilityHysteresis", 0},
        {"zoneOutboxMaximumPendingEvents", 13}, {"zoneOutboxStorageRootConfigured", true}};
    ConnectorSettings settings(fields);
    InterestGrid grid;
    settings.apply(grid);
    EXPECT_EQ(settings.limit("zoneOutboxMaximumPendingEvents", 24), 13);
    EXPECT_EQ(settings.limit("zoneOutboxMaximumJournalBytes", 1024), 1024);
    EXPECT_TRUE(settings.configured("zoneOutboxStorageRootConfigured"));
    ASSERT_TRUE(grid.fixed_refresh_due(1.f));
    EXPECT_FALSE(grid.fixed_refresh_due(1.249f));
    EXPECT_TRUE(grid.fixed_refresh_due(1.25f));
    std::vector<InterestActor> actors{{1,VisibleKind::player,{},"player",{}},
        {2,VisibleKind::npc,{2,0,0},"near",{}}, {3,VisibleKind::npc,{4,0,0},"mid",{}},
        {4,VisibleKind::npc,{5,0,0},"far",{}}, {5,VisibleKind::npc,{5.01f,0,0},"outside",{}}};
    InterestViewer viewer{"owner",1,5,1,{}};
    grid.refresh_interest(actors, std::span(&viewer,1), 1);
    EXPECT_EQ(grid.visible_count("owner"), 4u);
    for (int id : {2,3,4}) {
        MovementEmission emission{MovementEmission::Kind::update, id, {}, {}, false};
        grid.publish(emission, 0); // First emission after Spawn is unconditional.
        const unsigned divisor = id==2 ? 2u : id==3 ? 4u : 8u;
        for (unsigned frame=1;frame<=8; ++frame)
            EXPECT_EQ(!grid.publish(emission,frame).empty(), (frame + static_cast<unsigned>(id)) % divisor == 0);
    }
}

TEST(ZoneHost, SerializedCSharpTierDefaultsDoNotOverrideTheGrid) {
    boost::json::object fields{{"nearTierDivisor", 1}, {"midTierDivisor", 3}, {"farTierDivisor", 10}};
    InterestGrid grid;
    ConnectorSettings(fields).apply(grid);
    EXPECT_EQ(grid.near_divisor, 2);
    EXPECT_EQ(grid.mid_divisor, 4);
    EXPECT_EQ(grid.far_divisor, 10);
}

TEST(ZoneHost, WarningAndInfoUseSeparateOneSecondWindowsPerEntity) {
    std::ostringstream output;
    ThrottledLog log;
    log.emit(true, 7, 1, "first", output);
    log.emit(true, 7, 1.999f, "dropped", output);
    log.emit(false, 7, 1.999f, "fallback", output);
    log.emit(true, 8, 1.999f, "other", output);
    log.emit(true, 7, 2, "last", output);
    EXPECT_EQ(output.str(), "first\nfallback\nother\nlast (suppressed 1)\n");
}
}
