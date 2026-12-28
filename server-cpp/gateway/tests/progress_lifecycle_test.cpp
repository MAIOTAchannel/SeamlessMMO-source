#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <gtest/gtest.h>
#include <packets.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/progress_command.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/common/http.hpp>
#include <future>

namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
struct ProgressTestSink final: SendPort {
    bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override {return true;}
    void flush() override {}
};
TEST(ProgressLifecycle, StopCancelsRegisterReleasesOwnershipAndJoinsRealPool) {
    std::promise<void> request, resume;
    auto observed=request.get_future();
    auto release=resume.get_future().share();
    common::HttpServer service;
    service.route(common::http::verb::post,"/api/progress/normal/session",
        [&](const common::HttpRequest &,const common::PathParameters &){
            request.set_value();
            release.wait_for(4s);
            return common::response(common::http::status::ok,R"({"Outcome":"Busy"})");
        });
    Options options;
    options.gateway_id="gw";
    options.handoff_secret = common::base64_encode(std::string(32, 'g'));
    options.progress_address="http://127.0.0.1:"+std::to_string(service.start());
    options.progress_secret="secret";
    options.request_timeout=10s;
    options.client_queue_timeout=options.coordinator_queue_timeout=1s;
    ProgressTestSink sink;
    Ports ports(sink,options);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();
    auto session=std::make_shared<GatewaySession>();
    session->session_id="00000000-0000-0000-0000-000000000011";
    session->user_id="alice";
    ASSERT_TRUE(try_begin_hello(ports,session,{"alice",session->session_id,"Alice"},1,"catalog"));
    auto backend=ports.stores;
    EXPECT_GT(session->ownership_fencing_token,0);
    EXPECT_EQ(observed.wait_for(2s),std::future_status::ready);
    ports.stop();
    EXPECT_EQ(session->ownership_fencing_token,0);
    EXPECT_NE(backend->session_owners->lookup(session->session_id,"gw",ports.clock.utc()).status,
              SessionOwnershipStatus::owned_by_self);
    EXPECT_FALSE(ports.progress);
    resume.set_value();
    service.stop();
    service.wait_for_handlers();
}
}
}
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/progress_projection.hpp>
#include <seamless/gateway/progress_refresh.hpp>
namespace seamless::gateway {
TEST(ProgressLifecycle, AdmissionProjectionCapturesBeforeInstallingAndSending) {
    struct Capture final: SendPort {
        int sent{};
        bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override { ++sent; return true; }
        void flush() override {}
    } sink;
    GatewaySession s;
    s.remote_batch_sequence=3;
    s.remote_current_health=80;
    s.remote_maximum_health=100;
    Ports ports(sink);
    register_gameshared(ports);
    ports.start();
    PlayerSnapshot player{boost::json::object{{"Status",boost::json::object{{"Level",2}}}}};
    PreparedAdmissionProjection stage;
    ASSERT_TRUE(prepare_admission_projection(ports,s,player,stage));
    stage={}; // Authority lost before any send.
    EXPECT_EQ(s.remote_batch_sequence,3);
    EXPECT_EQ(s.remote_current_health,80);
    EXPECT_EQ(s.remote_maximum_health,100);
    EXPECT_EQ(sink.sent,0);
    ASSERT_TRUE(prepare_admission_projection(ports,s,player,stage));
    EXPECT_EQ(stage.batch_sequence,4);
    EXPECT_EQ(stage.current_health,100);
    EXPECT_EQ(stage.maximum_health,120);
    s.remote_batch_sequence=stage.batch_sequence;
    s.remote_current_health=stage.current_health;
    s.remote_maximum_health=stage.maximum_health;
    ASSERT_TRUE(stage.send_packets(ports,s));
    EXPECT_GT(sink.sent,0);
}
}
namespace seamless::gateway {
TEST(ProgressLifecycle, UnknownAdmissionAllowsOnlyOriginalClaimToRetry) {
    // RemoteProgressCoordinatorTests.UnknownAdmissionAllowsOnlyTheSameClaimToRetry.
    std::mutex gate;
    std::vector<std::string> bodies;
    common::HttpServer service;
    service.route(common::http::verb::post,"/api/progress/normal/session",
        [&](const common::HttpRequest &request,const common::PathParameters &){
            std::lock_guard lock(gate);
            bodies.push_back(request.body());
            return common::response(common::http::status::ok, R"({"Outcome":"Unavailable"})");
        });
    Options opts;
    opts.gateway_id="gateway-a";
    opts.handoff_secret = common::base64_encode(std::string(32, 'g'));
    opts.progress_address="http://127.0.0.1:"+std::to_string(service.start());
    opts.progress_secret="secret";
    opts.request_timeout=3s;
    opts.coordinator_queue_timeout=opts.client_queue_timeout=1s;
    ProgressTestSink sink;
    Ports ports(sink,opts);
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();
    auto admit=[&](std::string auth) {
        auto s=std::make_shared<GatewaySession>();
        s->session_id=auth; s->user_id="alice";
        ASSERT_TRUE(try_begin_hello(ports,s,{"alice",auth,"Alice"},1,"catalog"));
        auto end=std::chrono::steady_clock::now()+4s;
        while(s->ownership_fencing_token!=0 && std::chrono::steady_clock::now()<end) {
            ports.run(Stage::remote_progress);
            std::this_thread::sleep_for(1ms);
        }
        EXPECT_EQ(s->ownership_fencing_token,0);
    };
    admit("00000000-0000-0000-0000-000000000011");
    admit("00000000-0000-0000-0000-000000000012");
    admit("00000000-0000-0000-0000-000000000011");
    ports.stop();
    service.stop(); service.wait_for_handlers();
    ASSERT_EQ(bodies.size(),2U);
    EXPECT_EQ(bodies[0],bodies[1]);
}
}
namespace seamless::gateway {
TEST(ProgressLifecycle, ReplacementDrainChecksExactConsumerAndRetainsNormalLane) {
    common::HttpServer service;
    std::atomic_uint reads{},queries{},acks{};
    auto count_call=[&](auto &count) {
        return [&count](const auto &, const auto &) {
            ++count;
            return common::response(common::http::status::ok,R"({"Outcome":"Ok","Events":[],"Remaining":false})");
        };
    };
    service.route(common::http::verb::post,"/api/progress/invalidations/read",count_call(reads));
    service.route(common::http::verb::post,"/api/progress/normal/query",count_call(queries));
    service.route(common::http::verb::post,"/api/progress/invalidations/ack",count_call(acks));
    service.route(common::http::verb::post,"/api/progress/normal/session",[](const auto &, const auto &) {
        return common::response(common::http::status::ok,
            R"({"Outcome":"Ok","SessionEpoch":2,"ConsumerEpoch":3,"CommandEpoch":3,"NextSequence":9,"CatalogVersion":1,"CatalogFingerprint":"catalog","Player":{"UserId":"alice","CatalogVersion":1,"CatalogFingerprint":"catalog","ProgressRevision":4,"Status":{"Level":1}}})");
    });
    Options opts;
    opts.gateway_id="gateway-a";
    opts.handoff_secret = common::base64_encode(std::string(32, 'g'));
    opts.progress_address="http://127.0.0.1:"+std::to_string(service.start());
    opts.progress_secret="secret";
    opts.coordinator_queue_timeout=opts.client_queue_timeout=1s;
    opts.request_timeout=3s;
    ProgressTestSink sink;
    Ports ports(sink,opts);
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();
    auto session=std::make_shared<GatewaySession>();
    session->user_id="alice";
    session->session_id="00000000-0000-0000-0000-000000000011";
    ASSERT_TRUE(try_begin_hello(ports,session,{"alice",session->session_id,"Alice"},1,"catalog"));
    const auto end=std::chrono::steady_clock::now()+3s;
    while(!session->remote_progress_consumer && std::chrono::steady_clock::now()<end) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    ASSERT_TRUE(session->remote_progress_consumer);
    const auto consumer=*session->remote_progress_consumer;
    auto wrong=consumer;
    ++wrong.consumer_epoch;
    EXPECT_FALSE(acquire_progress_replacement_drain(*ports.progress,wrong));
    auto lease=acquire_progress_replacement_drain(*ports.progress,consumer);
    ASSERT_TRUE(lease);
    EXPECT_FALSE(acquire_progress_replacement_drain(*ports.progress,consumer));
    EXPECT_TRUE(has_progress_replacement_drain(*ports.progress,consumer.user_id,lease));
    EXPECT_FALSE(has_progress_replacement_drain(*ports.progress,"different",lease));
    gameshared::NormalProgressCommand command;
    command.operation="UseItem";
    command.command_epoch=3;
    command.sequence=9;
    command.expected_progress_revision=1;
    ASSERT_TRUE(try_begin_verified_adventure_command(ports,*session,command));
    cancel_progress_commands(ports,*session);
    EXPECT_TRUE(try_begin_verified_adventure_command(ports,*session,command));
    ++command.sequence;
    EXPECT_FALSE(try_begin_verified_adventure_command(ports,*session,command));
    ports.run(Stage::remote_progress);
    EXPECT_TRUE(try_begin_verified_adventure_command(ports,*session,command));
    ports.run(Stage::remote_progress);
    EXPECT_TRUE(has_progress_replacement_drain(*ports.progress,consumer.user_id,lease));
    bool source_current=true;
    ProgressRefreshContext recovery;
    recovery.source_current=[&]{return source_current;};
    recovery.matches_unindexed_target=[](const GatewaySession &,const RemoteProgressConsumer &){return true;};
    recovery.stage=[](Ports &,GatewaySession &,const PlayerSnapshot &){
        return [](Ports &,GatewaySession &){return true;};
    };
    recovery.fail_target=false;
    EXPECT_FALSE(begin_progress_projection_refresh(ports,session,4,recovery));
    lease.reset();
    EXPECT_TRUE(acquire_progress_replacement_drain(*ports.progress,consumer));
    bool refresh_busy=false;
    auto gather=acquire_progress_gather_fence(*ports.progress,consumer,3,9,"frozen",refresh_busy);
    ASSERT_TRUE(gather);
    EXPECT_TRUE(has_progress_gather_fence(*ports.progress,consumer,gather));
    EXPECT_FALSE(has_progress_gather_fence(*ports.progress,wrong,gather));
    EXPECT_FALSE(has_progress_gather_fence(*ports.progress,consumer,{}));
    EXPECT_FALSE(has_progress_gather_fence(*ports.progress,consumer,std::make_shared<int>(0)));
    auto first_drain=acquire_progress_replacement_drain(*ports.progress,consumer);
    ASSERT_TRUE(first_drain);
    ProgressRefreshContext retired=recovery;
    retired.gather_fence=gather;
    retired.replacement_drain=first_drain;
    ASSERT_TRUE(begin_progress_projection_refresh(ports,session,4,retired));
    auto until=std::chrono::steady_clock::now()+2s;
    while(!reads.load() && std::chrono::steady_clock::now()<until) std::this_thread::sleep_for(1ms);
    ASSERT_EQ(reads.load(),1U);
    first_drain.reset();
    EXPECT_FALSE(acquire_progress_replacement_drain(*ports.progress,consumer));
    std::shared_ptr<void> next_drain;
    while(!next_drain && std::chrono::steady_clock::now()<until) {
        ports.run(Stage::remote_progress);
        next_drain=acquire_progress_replacement_drain(*ports.progress,consumer);
        std::this_thread::sleep_for(1ms);
    }
    ASSERT_TRUE(next_drain);
    EXPECT_EQ(queries.load(),0U);
    EXPECT_EQ(acks.load(),0U);
    EXPECT_FALSE(begin_progress_projection_refresh(ports,session,4,retired));
    next_drain.reset();
    retired.gather_fence.reset();
    gather.reset();
    source_current=false;
    EXPECT_FALSE(begin_progress_projection_refresh(ports,session,4,recovery));
    source_current=true;
    EXPECT_TRUE(begin_progress_projection_refresh(ports,session,4,recovery));
    ports.stop();
}
}
namespace seamless::gateway {
TEST(ProgressLifecycle, PreparedPacketsSerializeAtSendAndPreservePartialDelivery) {
    struct CountingSink : SendPort {
        unsigned sent{};
        bool enqueue(PeerKey,lnl::View,unsigned channel,lnl::DeliveryMethod) override {
            EXPECT_EQ(channel,1U);
            ++sent;
            return true;
        }
        void flush() override {}
    } sink;
    Ports ports(sink);
    register_gameshared(ports);
    ports.start();
    GatewaySession session;
    boost::json::object item{{"Slot",0},{"ItemId",std::string("\xed\xa0\x80",3)},{"Quantity",1}};
    PlayerSnapshot player{boost::json::object{{"Status",boost::json::object{{"Level",1}}},
                                               {"Inventory",boost::json::array{item}}}};
    PreparedAdmissionProjection prepared;
    ASSERT_TRUE(prepare_admission_projection(ports,session,player,prepared));
    EXPECT_EQ(sink.sent,0U);
    session.remote_batch_sequence=prepared.batch_sequence;
    EXPECT_THROW(prepared.send_packets(ports,session),PacketSerializationError);
    EXPECT_EQ(sink.sent,1U);
    ports.stop();
}
}
namespace seamless::gateway {
TEST(ProgressRefresh, PendingCommitBlocksEveryReservationUntilPublicationReleasesIt) {
    ProgressRefreshCommits commits;
    ProgressRefreshContext recovered,event,retired;
    recovered.matches_unindexed_target=[](const GatewaySession &,const RemoteProgressConsumer &){return true;};
    retired.gather_fence=std::make_shared<int>(1);
    retired.matches_unindexed_target=recovered.matches_unindexed_target;
    EXPECT_FALSE(commits.permits_refresh("alice",true,&recovered));
    EXPECT_TRUE(commits.permits_refresh("alice",true,&event));
    EXPECT_TRUE(commits.permits_refresh("alice",true,&retired));
    {
        ProgressRefreshCommits::Lease original(commits,"alice");
        ASSERT_TRUE(original);
        {
            ProgressRefreshCommits::Lease duplicate(commits,"alice");
            EXPECT_FALSE(duplicate);
        }
        EXPECT_FALSE(commits.permits_refresh("alice",false,&recovered));
        EXPECT_FALSE(commits.permits_refresh("alice",false,&event));
        EXPECT_FALSE(commits.permits_refresh("alice",false,&retired));
        EXPECT_TRUE(commits.permits_refresh("bob",false,&recovered));
    }
    EXPECT_TRUE(commits.permits_refresh("alice",false,&recovered));
    EXPECT_FALSE(commits.permits_refresh("alice",true,&recovered));
}
}
namespace seamless::gateway {
TEST(ProgressIntent, GameLogsNameThePodAndFallBackToTheGatewayId) {
    const char *names[]{"POD_NAME","GATEWAY_ID"};
    std::vector<std::optional<std::string>> saved;
    for (auto name:names) {
        auto value=std::getenv(name);
        saved.push_back(value ? std::optional<std::string>(value) : std::nullopt);
    }
    setenv("GATEWAY_ID","0f8fad5b-d9cb-469f-a165-70867728950e",1);
    setenv("POD_NAME","gateway-7c9d-abcde",1);
    EXPECT_EQ(game_log_server_id(),"gateway-7c9d-abcde");
    unsetenv("POD_NAME");
    EXPECT_EQ(game_log_server_id(),"0f8fad5b-d9cb-469f-a165-70867728950e");
    for (std::size_t i=0;i<saved.size();++i)
        if (saved[i]) setenv(names[i],saved[i]->c_str(),1); else unsetenv(names[i]);
}
TEST(ProgressIntent, ZoneJoinEmitsOneSanitizedSeamlessV1LineAndSwallowsSinkFailures) {
    ProgressTestSink send;
    Ports ports(send);
    GatewaySession session;
    session.user_id="player-1\r\ninjected";
    session.session_id="11111111-1111-4111-8111-111111111111";
    ZoneConnection zone;
    zone.zone_id=1; zone.zone_name="starter\ntown"; zone.zone_generation=7;
    std::vector<std::string> lines;
    record_zone_join_event(ports,session,zone,[&](std::string_view line){lines.emplace_back(line);});
    ASSERT_EQ(lines.size(),1U);
    EXPECT_EQ(lines[0].find_first_of("\r\n"),std::string::npos);
    auto doc=boost::json::parse(lines[0]).as_object();
    EXPECT_TRUE(doc.at("seamlessEvent").as_bool());
    EXPECT_EQ(doc.at("eventSchema").as_string(),"seamless.v1");
    EXPECT_EQ(doc.at("level").as_string(),"normal");
    EXPECT_EQ(doc.at("source").as_string(),"gateway");
    EXPECT_EQ(doc.at("event").as_string(),"Zone.Join");
    EXPECT_EQ(doc.at("outcome").as_string(),"accepted");
    EXPECT_EQ(doc.at("playerId").as_string(),"player-1  injected");
    EXPECT_EQ(doc.at("sessionId").as_string(),session.session_id);
    EXPECT_EQ(doc.at("zoneId").as_string(),"1");
    EXPECT_EQ(doc.at("zoneName").as_string(),"starter town");
    EXPECT_EQ(doc.at("zoneGeneration").as_int64(),7);
    EXPECT_TRUE(progress_guid(doc.at("eventId").as_string()));
    EXPECT_TRUE(progress_guid(doc.at("operationId").as_string()));
    EXPECT_NO_THROW(record_zone_join_event(ports,session,zone,[](std::string_view){throw std::runtime_error("broken pipe");}));
}

namespace {
std::string admission_player_json(std::string_view user, int version = 1, std::string_view fingerprint = "catalog",
                                  std::int64_t revision = 4) {
    return "{\"UserId\":\"" + std::string(user) + "\",\"CatalogVersion\":" + std::to_string(version) +
           ",\"CatalogFingerprint\":\"" + std::string(fingerprint) + "\",\"ProgressRevision\":" +
           std::to_string(revision) + ",\"Status\":{\"Level\":1}}";
}
std::string admission_ok_json(std::string_view user, int version = 1, std::string_view fingerprint = "catalog",
                              std::int64_t revision = 4) {
    return "{\"Outcome\":\"Ok\",\"SessionEpoch\":2,\"ConsumerEpoch\":3,\"CommandEpoch\":3,\"NextSequence\":9,"
           "\"CatalogVersion\":" + std::to_string(version) + ",\"CatalogFingerprint\":\"" +
           std::string(fingerprint) + "\",\"Player\":" +
           admission_player_json(user, version, fingerprint, revision) + "}";
}
Options base_progress_options(common::HttpServer &service) {
    Options opts;
    opts.gateway_id = "gateway-a";
    opts.handoff_secret = common::base64_encode(std::string(32, 'g'));
    opts.progress_address = "http://127.0.0.1:" + std::to_string(service.start());
    opts.progress_secret = "secret";
    opts.request_timeout = 3s;
    opts.coordinator_queue_timeout = opts.client_queue_timeout = 1s;
    return opts;
}
} // namespace

TEST(ProgressLifecycle, BackgroundPollFailureGraceAndImmediateFailures) {
    for (const auto &scenario : {std::string("recover"), std::string("busy"), std::string("zero"),
                                 std::string("ConsumerSuperseded"), std::string("SessionExpired"),
                                 std::string("player"), std::string("ack"), std::string("context")}) {
        SCOPED_TRACE(scenario);
        std::atomic_int reads{};
        std::atomic_bool recover{};
        common::HttpServer service;
        service.route(common::http::verb::post, "/api/progress/normal/session", [](const auto &, const auto &) {
            return common::response(common::http::status::ok, admission_ok_json("alice"));
        });
        service.route(common::http::verb::post, "/api/progress/invalidations/read", [&](const auto &, const auto &) {
            ++reads;
            if (scenario == "player" || scenario == "ack")
                return common::response(common::http::status::ok,
                    R"({"Outcome":"Ok","Events":[{"OutboxId":"00000000-0000-0000-0000-000000000099","ProgressRevision":5,"EventKind":"test"}],"Remaining":false})");
            std::string outcome = recover ? "Ok" : scenario == "recover" ? "Unavailable" :
                                  scenario == "busy" || scenario == "zero" || scenario == "context" ? "Busy" : scenario;
            return common::response(common::http::status::ok,
                "{\"Outcome\":\"" + outcome + "\",\"Events\":[],\"Remaining\":false}");
        });
        service.route(common::http::verb::post, "/api/progress/normal/query", [&](const auto &, const auto &) {
            if (scenario == "player") return common::response(common::http::status::ok, R"({"Outcome":"Busy"})");
            return common::response(common::http::status::ok,
                "{\"Outcome\":\"Ok\",\"CatalogVersion\":1,\"CatalogFingerprint\":\"catalog\",\"Player\":" +
                admission_player_json("alice", 1, "catalog", 5) + "}");
        });
        service.route(common::http::verb::post, "/api/progress/invalidations/ack", [](const auto &, const auto &) {
            return common::response(common::http::status::ok, R"({"Outcome":"Busy"})");
        });
        struct Capture final : SendPort {
            std::vector<lnl::Bytes> packets;
            bool enqueue(PeerKey, lnl::View bytes, unsigned, lnl::DeliveryMethod) override {
                packets.emplace_back(bytes.begin(), bytes.end()); return true;
            }
            void flush() override {}
        } sink;
        struct TestClock final : Clock {
            std::chrono::steady_clock::time_point now = std::chrono::steady_clock::now();
            common::AuthTime utc() const override {
                return std::chrono::time_point_cast<common::AuthTime::duration>(std::chrono::system_clock::now());
            }
            std::chrono::steady_clock::time_point monotonic() const override { return now; }
        } clock;
        auto opts = base_progress_options(service);
        if (scenario == "zero") opts.progress_poll_failure_grace = 0s;
        Ports ports(sink, opts, &clock);
        register_gameshared(ports); register_stores(ports); register_placement(ports); register_progress(ports);
        ports.start();
        auto session = std::make_shared<GatewaySession>();
        session->session_id = "00000000-0000-0000-0000-000000000401";
        session->user_id = "alice";
        session->client_peer = {SocketSide::client, test_peer(1), 1};
        ASSERT_TRUE(try_begin_hello(ports, session, {"alice", session->session_id, "Alice"}, 1, "catalog"));
        auto deadline = std::chrono::steady_clock::now() + 5s;
        while (!session->remote_progress_consumer && std::chrono::steady_clock::now() < deadline) {
            ports.run(Stage::remote_progress); std::this_thread::sleep_for(1ms);
        }
        ASSERT_TRUE(session->remote_progress_consumer);
        if (scenario != "context") session->zone_peer = PeerKey{SocketSide::zone, test_peer(2), 1};
        else {
            ProgressRefreshContext ctx;
            ctx.fail_target = true;
            ctx.source_current = [] { return true; };
            ctx.stage = [](Ports &, GatewaySession &, const PlayerSnapshot &) { return [](Ports &, GatewaySession &) { return true; }; };
            ASSERT_TRUE(begin_progress_projection_refresh(ports, session, 4, ctx));
        }
        auto poll = [&](int count) {
            session->remote_next_invalidation_poll_utc = minimum_utc;
            auto end = std::chrono::steady_clock::now() + 3s;
            while (reads.load() < count && std::chrono::steady_clock::now() < end) {
                ports.run(Stage::remote_progress); std::this_thread::sleep_for(1ms);
            }
            for (int i = 0; i < 100; ++i) { ports.run(Stage::remote_progress); std::this_thread::sleep_for(1ms); }
        };
        sink.packets.clear();
        poll(1);
        if (scenario == "recover" || scenario == "busy") {
            EXPECT_EQ(ports.state.sessions.find_by_id(session->session_id), session.get());
            ASSERT_TRUE(session->progress_poll_failure_started);
            EXPECT_TRUE(sink.packets.empty());
            if (scenario == "recover") recover = true;
            else clock.now += 31s;
            poll(2);
        }
        if (scenario == "recover") {
            EXPECT_EQ(ports.state.sessions.find_by_id(session->session_id), session.get());
            EXPECT_FALSE(session->progress_poll_failure_started);
            EXPECT_TRUE(sink.packets.empty());
        } else {
            EXPECT_EQ(ports.state.sessions.find_by_id(session->session_id), nullptr);
            netpacket::NetDataWriter expected;
            const std::string outcome = scenario == "busy" || scenario == "zero" || scenario == "context" ||
                                        scenario == "player" || scenario == "ack" ? "Busy" : scenario;
            ASSERT_TRUE(netpacket::NetPacketProcessor::write(expected, netpacket::packets::SessionRejectedPacket{outcome}));
            EXPECT_EQ(std::ranges::count_if(sink.packets, [&](const auto &packet) {
                return std::ranges::equal(packet, expected.bytes());
            }), 1);
        }
        ports.stop(); service.stop(); service.wait_for_handlers();
    }
}

TEST(ProgressLifecycle, KnownAdmissionRetirementFreesTrackedSlotAfterDisconnectAndFailure) {
    std::atomic_int mode{0}; // 0: delayed Ok (pre-send/post-cancel), 1: InvalidInput, 2: CatalogMismatch, 3: owner-loss Ok
    std::promise<void> first_hit, first_release;
    auto first_hit_future = first_hit.get_future();
    auto release_future = first_release.get_future().share();
    common::HttpServer service;
    service.route(common::http::verb::post, "/api/progress/normal/session",
        [&](const common::HttpRequest &req, const common::PathParameters &) {
            auto user = std::string(boost::json::parse(req.body()).as_object().at("UserId").as_string());
            int current = mode.load();
            if (current == 0 && user == "alice") {
                first_hit.set_value();
                release_future.wait_for(3s);
                return common::response(common::http::status::ok, admission_ok_json("alice"));
            }
            if (current == 1)
                return common::response(common::http::status::ok, R"({"Outcome":"InvalidInput"})");
            if (current == 2)
                return common::response(common::http::status::ok, admission_ok_json(user, 99, "other"));
            return common::response(common::http::status::ok, admission_ok_json(user));
        });
    ProgressTestSink sink;
    Ports ports(sink, base_progress_options(service));
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();
    set_progress_max_tracked_users_for_test(ports, 1);

    // 1. A definitively admitted consumer releases its slot on disconnect.
    auto s1 = std::make_shared<GatewaySession>();
    s1->session_id = "00000000-0000-0000-0000-000000000101";
    s1->user_id = "alice";
    s1->client_peer = {SocketSide::client, test_peer(1), 1};
    ASSERT_TRUE(try_begin_hello(ports, s1, {"alice", s1->session_id, "Alice"}, 1, "catalog"));
    ASSERT_EQ(first_hit_future.wait_for(2s), std::future_status::ready);
    first_release.set_value();
    const auto admitted_by=std::chrono::steady_clock::now()+3s;
    while(!s1->remote_progress_consumer && std::chrono::steady_clock::now()<admitted_by) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    ASSERT_TRUE(s1->remote_progress_consumer);
    disconnect_session(ports,s1);
    auto s2 = std::make_shared<GatewaySession>();
    s2->session_id = "00000000-0000-0000-0000-000000000102";
    s2->user_id = "bob";
    s2->client_peer = {SocketSide::client, test_peer(2), 1};
    auto deadline = std::chrono::steady_clock::now() + 3s;
    mode.store(1);
    bool bob_started = false;
    while (!bob_started && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        bob_started = try_begin_hello(ports, s2, {"bob", s2->session_id, "Bob"}, 1, "catalog");
        std::this_thread::sleep_for(1ms);
    }
    ASSERT_TRUE(bob_started);
    while (s2->ownership_fencing_token != 0 && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(s2->ownership_fencing_token, 0);

    // 2. Known failure (InvalidInput) retired bob, freeing slot for carol (CatalogMismatch).
    mode.store(2);
    auto s3 = std::make_shared<GatewaySession>();
    s3->session_id = "00000000-0000-0000-0000-000000000103";
    s3->user_id = "carol";
    s3->client_peer = {SocketSide::client, test_peer(3), 1};
    ASSERT_TRUE(try_begin_hello(ports, s3, {"carol", s3->session_id, "Carol"}, 1, "catalog"));
    while (s3->ownership_fencing_token != 0 && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(s3->ownership_fencing_token, 0);

    // 3. CatalogMismatch retired carol, freeing slot for dave (succeeds).
    mode.store(3);
    auto s4 = std::make_shared<GatewaySession>();
    s4->session_id = "00000000-0000-0000-0000-000000000104";
    s4->user_id = "dave";
    s4->client_peer = {SocketSide::client, test_peer(4), 1};
    ASSERT_TRUE(try_begin_hello(ports, s4, {"dave", s4->session_id, "Dave"}, 1, "catalog"));
    while (!s4->remote_progress_consumer && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_TRUE(s4->remote_progress_consumer);
    ports.stop();
    service.stop();
    service.wait_for_handlers();
}

TEST(ProgressLifecycle, UnknownAdmissionReHelloAfterDisconnectReplaysFrozenBodyBeforeSuccessor) {
    std::mutex gate;
    std::vector<std::string> bodies;
    common::HttpServer service;
    service.route(common::http::verb::post, "/api/progress/normal/session",
        [&](const common::HttpRequest &req, const common::PathParameters &) {
            std::lock_guard lock(gate);
            bodies.push_back(req.body());
            if (bodies.size() == 1)
                return common::response(common::http::status::service_unavailable, "");
            return common::response(common::http::status::ok, admission_ok_json("alice"));
        });
    ProgressTestSink sink;
    Ports ports(sink, base_progress_options(service));
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();

    const std::string auth = "00000000-0000-0000-0000-000000000201";
    auto s1 = std::make_shared<GatewaySession>();
    s1->session_id = auth;
    s1->user_id = "alice";
    s1->client_peer = {SocketSide::client, test_peer(1), 1};
    ASSERT_TRUE(try_begin_hello(ports, s1, {"alice", auth, "Alice"}, 1, "catalog"));
    auto deadline = std::chrono::steady_clock::now() + 3s;
    while (s1->ownership_fencing_token != 0 && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    disconnect_session(ports, s1);

    auto s2 = std::make_shared<GatewaySession>();
    s2->session_id = auth;
    s2->user_id = "alice";
    s2->client_peer = {SocketSide::client, test_peer(2), 1};
    ASSERT_TRUE(try_begin_hello(ports, s2, {"alice", auth, "Alice"}, 1, "catalog"));
    while (!s2->remote_progress_consumer && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    ASSERT_TRUE(s2->remote_progress_consumer);
    ports.stop();
    service.stop();
    service.wait_for_handlers();

    ASSERT_EQ(bodies.size(), 3U);
    EXPECT_EQ(bodies[0], bodies[1]);
    auto first = boost::json::parse(bodies[0]).as_object();
    auto third = boost::json::parse(bodies[2]).as_object();
    EXPECT_EQ(first.at("ConsumerClaimId").as_string(), third.at("ConsumerClaimId").as_string());
    EXPECT_LT(first.at("RoutingOwnerFencingToken").as_int64(), third.at("RoutingOwnerFencingToken").as_int64());
}

TEST(ProgressCommand, DecodeAcceptsNullMessageAndFlagsInvalidCoordinatorSnapshot) {
    RemoteProgressConsumer consumer{"alice", "00000000-0000-0000-0000-000000000301", 2, 3,
                                    "00000000-0000-0000-0000-000000000302", "gw", 5};
    gameshared::NormalProgressCommand cmd;
    cmd.operation = "Equip";
    cmd.command_epoch = 3;
    cmd.sequence = 1;
    cmd.equipment_slot = 0;
    cmd.item_id = "sword";

    const std::string ok_null_msg =
        R"({"Outcome":"Ok","Message":null,"Recorded":true,"CommandEpoch":3,"NextSequence":2,"ProgressRevision":5,"ChangedDomains":["Equipment","Inventory"],"Player":{"UserId":"alice","CatalogVersion":1,"CatalogFingerprint":"catalog","ProgressRevision":5,"Status":{"Level":1}}})";
    bool valid_http = false;
    auto ok = decode_normal_command(ok_null_msg, cmd, consumer, 1, "catalog", true, &valid_http);
    EXPECT_TRUE(valid_http);
    EXPECT_EQ(ok.outcome, "Ok");
    EXPECT_TRUE(ok.message.empty());
    EXPECT_FALSE(ok.coordinator_invalid);

    const std::string bad_coord =
        R"({"Outcome":"Ok","Message":null,"Recorded":true,"CommandEpoch":3,"NextSequence":2,"ProgressRevision":5,"ChangedDomains":["Equipment","Inventory"],"Player":{"UserId":"alice","CatalogVersion":1,"CatalogFingerprint":"catalog","ProgressRevision":5,"Status":{"Level":1},"Inventory":[{"StackId":"00000000-0000-0000-0000-0000000000AA","Slot":24,"Quantity":1}]}})";
    bool valid_http_bad_coord = false;
    auto rejected = decode_normal_command(bad_coord, cmd, consumer, 1, "catalog", true, &valid_http_bad_coord);
    EXPECT_TRUE(valid_http_bad_coord);
    EXPECT_EQ(rejected.outcome, "Unavailable");
    EXPECT_TRUE(rejected.coordinator_invalid);
}

TEST(ProgressLifecycle, UnknownCommandBlocksDifferentKeyAndRefreshSupersededStopsConsumer) {
    std::atomic_int cmd_calls{0};
    std::atomic_int refresh_mode{0};
    common::HttpServer service;
    service.route(common::http::verb::post, "/api/progress/normal/session",
        [&](const common::HttpRequest &, const common::PathParameters &) {
            return common::response(common::http::status::ok, admission_ok_json("alice"));
        });
    service.route(common::http::verb::post, "/api/progress/normal/command",
        [&](const common::HttpRequest &req, const common::PathParameters &) {
            int n = ++cmd_calls;
            if (n == 1)
                return common::response(common::http::status::service_unavailable, "");
            auto doc = boost::json::parse(req.body()).as_object();
            auto op = std::string(doc.at("Command").as_object().at("Operation").as_string());
            auto seq = doc.at("Command").as_object().at("Sequence").as_int64();
            auto rev = 4 + n;
            return common::response(common::http::status::ok,
                "{\"Outcome\":\"Ok\",\"Message\":null,\"Recorded\":true,\"CommandEpoch\":3,\"NextSequence\":" +
                std::to_string(seq + 1) + ",\"ProgressRevision\":" + std::to_string(rev) +
                ",\"ChangedDomains\":[\"" + (op == "Gather" ? "Inventory" : "Equipment\",\"Inventory") + "\"],\"Player\":" +
                admission_player_json("alice", 1, "catalog", rev) + "}");
        });
    service.route(common::http::verb::post, "/api/progress/invalidations/read",
        [&](const common::HttpRequest &, const common::PathParameters &) {
            if (refresh_mode.load() == 1)
                return common::response(common::http::status::ok, R"({"Outcome":"ConsumerSuperseded","Events":[],"Remaining":false})");
            return common::response(common::http::status::ok, R"({"Outcome":"Ok","Events":[],"Remaining":false})");
        });
    service.route(common::http::verb::post, "/api/progress/normal/query",
        [&](const common::HttpRequest &, const common::PathParameters &) {
            return common::response(common::http::status::ok,
                "{\"Outcome\":\"Ok\",\"CatalogVersion\":1,\"CatalogFingerprint\":\"catalog\",\"Player\":" +
                admission_player_json("alice", 1, "catalog", 4) + "}");
        });
    service.route(common::http::verb::post, "/api/progress/invalidations/ack",
        [&](const common::HttpRequest &, const common::PathParameters &) {
            return common::response(common::http::status::ok, R"({"Outcome":"Ok","Events":[],"Remaining":false})");
        });

    ProgressTestSink sink;
    Ports ports(sink, base_progress_options(service));
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();

    auto s = std::make_shared<GatewaySession>();
    s->session_id = "00000000-0000-0000-0000-000000000401";
    s->user_id = "alice";
    s->client_peer = {SocketSide::client, test_peer(1), 1};

    ASSERT_TRUE(try_begin_hello(ports, s, {"alice", s->session_id, "Alice"}, 1, "catalog"));
    auto deadline = std::chrono::steady_clock::now() + 3s;
    while (!s->remote_progress_consumer && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    ASSERT_TRUE(s->remote_progress_consumer);
    ASSERT_EQ(ports.state.sessions.find_by_client(s->client_peer),s.get());

    gameshared::NormalProgressCommand gather;
    gather.operation = "Gather";
    gather.command_epoch = 3;
    gather.sequence = 9;
    gather.gather_node_id = "oak";
    ASSERT_TRUE(try_begin_verified_adventure_command(ports, *s, gather));
    while (cmd_calls.load() < 1 && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    // Wait for unknown_command fence to be stored after drain_commands.
    for (int i = 0; i < 100; ++i) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }

    EXPECT_FALSE(try_retire_recovered_progress(ports, *s));
    EXPECT_EQ(ports.state.sessions.find_by_id(s->session_id), s.get());

    // Different key ("Equip") must be fenced locally with Outcome="Unknown" without hitting HTTP.
    gameshared::NormalProgressCommand equip;
    equip.operation = "Equip";
    equip.command_epoch = 3;
    equip.sequence = 9;
    equip.equipment_slot = 0;
    equip.item_id = "sword";
    ASSERT_TRUE(try_begin_verified_adventure_command(ports, *s, equip));
    for (int i = 0; i < 40; ++i) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(cmd_calls.load(), 1);

    // Replaying exact same Gather clears unknown fence, allowing subsequent Equip (seq 10) to hit HTTP.
    ASSERT_TRUE(try_begin_verified_adventure_command(ports, *s, gather));
    while (s->remote_next_sequence < 10 && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    ASSERT_EQ(s->remote_next_sequence, 10);
    equip.sequence = 10;
    ASSERT_TRUE(try_begin_verified_adventure_command(ports, *s, equip));
    while (s->remote_next_sequence < 11 && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(s->remote_next_sequence, 11);
    EXPECT_EQ(cmd_calls.load(), 3);

    // Refresh receiving ConsumerSuperseded marks identity stopped and blocks subsequent refresh.
    refresh_mode.store(1);
    ProgressRefreshContext ctx;
    ctx.fail_target = true;
    ctx.source_current = [] { return true; };
    ctx.stage = [](Ports &, GatewaySession &, const PlayerSnapshot &) { return [](Ports &, GatewaySession &) { return true; }; };
    ctx.matches_unindexed_target = [](const GatewaySession &, const RemoteProgressConsumer &) { return true; };
    ASSERT_TRUE(begin_progress_projection_refresh(ports, s, 4, ctx));
    const auto stopped_by=std::chrono::steady_clock::now()+2s;
    while(s->ownership_fencing_token && std::chrono::steady_clock::now()<stopped_by) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(s->ownership_fencing_token,0);
    EXPECT_FALSE(begin_progress_projection_refresh(ports,s,4,ctx));
    ports.stop();
    service.stop();
    service.wait_for_handlers();
}
}

namespace seamless::gateway {
TEST(ProgressLifecycle, GatherProjectionChecksRevisionAndPublishesTerminalBeforeCommittingHealth) {
    struct Sink final : SendPort {
        unsigned calls{}, reject_at{};
        lnl::Bytes last;
        bool enqueue(PeerKey, lnl::View bytes, unsigned, lnl::DeliveryMethod) override {
            last.assign(bytes.begin(), bytes.end());
            return ++calls != reject_at;
        }
        void flush() override {}
    } sink;
    Ports ports(sink);
    register_gameshared(ports);
    ports.start();
    GatewaySession session;
    session.remote_batch_sequence=7;
    session.remote_current_health=80;
    session.remote_maximum_health=100;
    PlayerSnapshot snapshot{boost::json::object{{"ProgressRevision",4},{"Status",boost::json::object{{"Level",2}}}}};
    session.remote_progress_snapshot=std::make_shared<PlayerSnapshot>(snapshot);
    netpacket::packets::ProgressTerminalPacket terminal{};
    auto prepare=[&]{return prepare_gather_projection(ports,session,snapshot,terminal);};
    auto stale=prepare();
    ASSERT_TRUE(stale);
    ++session.remote_batch_sequence;
    EXPECT_FALSE(stale(ports,session));
    EXPECT_EQ(sink.calls,0U);
    snapshot.fields["Gold"]=0; // Explicit DTO default matches the omitted field of the baseline.
    auto same=prepare();
    auto copy=same;
    ASSERT_TRUE(same && same(ports,session));
    EXPECT_FALSE(copy(ports,session));
    EXPECT_EQ(sink.calls,1U);
    const auto terminal_bytes=sink.last;
    EXPECT_EQ(session.remote_batch_sequence,8);
    EXPECT_EQ(session.remote_current_health,80);
    snapshot.fields["ProgressRevision"]=3;
    EXPECT_FALSE(prepare());
    snapshot.fields["ProgressRevision"]=4;
    snapshot.fields["Gold"]=1;
    EXPECT_FALSE(prepare());
    snapshot.fields["ProgressRevision"]=5;
    sink.calls=0;
    auto newer=prepare();
    ASSERT_TRUE(newer && newer(ports,session));
    EXPECT_EQ(session.remote_batch_sequence,9);
    EXPECT_EQ(session.remote_current_health,100);
    ASSERT_GT(sink.calls,2U);
    EXPECT_EQ(sink.last,terminal_bytes);
    sink.reject_at=sink.calls;
    sink.calls=0;
    session.remote_current_health=80;
    session.remote_maximum_health=100;
    auto failed=prepare();
    ASSERT_TRUE(failed);
    EXPECT_FALSE(failed(ports,session));
    EXPECT_EQ(sink.calls,sink.reject_at);
    EXPECT_EQ(sink.last,terminal_bytes);
    EXPECT_EQ(session.remote_batch_sequence,10);
    EXPECT_EQ(session.remote_current_health,80);
    EXPECT_EQ(session.remote_maximum_health,100);
}
}

namespace seamless::gateway {
TEST(ProgressLifecycle, MissingOrMalformedHandoffStopsBeforePlacementConstruction) {
    ProgressTestSink sink;
    for (auto invalid : {"", "not-base64", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="}) {
        Options options;
        options.progress_address="http://127.0.0.1:45123";
        options.client_queue_timeout=options.coordinator_queue_timeout=1s;
        options.request_timeout=3s;
        options.progress_secret="test-progress-credential";
        options.handoff_secret=invalid;
        Ports ports(sink, options);
        register_progress(ports);
        try {
            ports.start();
            FAIL() << "expected remote runtime creation to fail";
        } catch (const std::runtime_error &error) {
            EXPECT_STREQ(error.what(), "Remote progress requires the transfer handoff credential.");
        }
        EXPECT_FALSE(ports.progress);
        EXPECT_FALSE(ports.transfer);
    }
}
}

namespace seamless::gateway {
TEST(ProgressLifecycle, RecoveredConsumerRetirementWaitsForGatherAndReplacementFences) {
    common::HttpServer service;
    service.route(common::http::verb::post, "/api/progress/normal/session",
        [](const common::HttpRequest &, const common::PathParameters &) {
            return common::response(common::http::status::ok, admission_ok_json("alice"));
        });
    ProgressTestSink sink;
    Ports ports(sink, base_progress_options(service));
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();
    auto session = std::make_shared<GatewaySession>();
    session->client_peer = {SocketSide::client, test_peer(1), 1};
    session->session_id = "00000000-0000-0000-0000-000000000601";
    session->user_id = "alice";
    ASSERT_TRUE(try_begin_hello(ports,session,{"alice",session->session_id,"Alice"},1,"catalog"));
    auto deadline = std::chrono::steady_clock::now() + 3s;
    while (!session->remote_progress_consumer && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    ASSERT_TRUE(session->remote_progress_consumer);
    auto &consumer = *session->remote_progress_consumer;
    bool busy = false;
    auto lease = acquire_progress_gather_fence(*ports.progress,consumer,3,9,"hash",busy);
    ASSERT_TRUE(lease);
    EXPECT_FALSE(try_retire_recovered_progress(ports,*session));
    EXPECT_TRUE(has_progress_gather_fence(*ports.progress,consumer,lease));
    lease.reset();
    auto replacement = acquire_progress_replacement_drain(*ports.progress,consumer);
    ASSERT_TRUE(replacement);
    EXPECT_FALSE(try_retire_recovered_progress(ports,*session));
    EXPECT_TRUE(has_progress_replacement_drain(*ports.progress,consumer.user_id,replacement));
    replacement.reset();
    EXPECT_TRUE(try_retire_recovered_progress(ports,*session));
    EXPECT_FALSE(try_retire_recovered_progress(ports,*session));
    service.stop();
    service.wait_for_handlers();
}
TEST(ProgressLifecycle, ReplacedConsumerCannotUseRetainedGatherGrant) {
    common::HttpServer service;
    service.route(common::http::verb::post, "/api/progress/normal/session",
        [](const common::HttpRequest &, const common::PathParameters &) {
            return common::response(common::http::status::ok, admission_ok_json("alice"));
        });
    ProgressTestSink sink;
    Ports ports(sink, base_progress_options(service));
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();
    auto admit=[&](PeerKey peer, std::string auth) {
        auto session=std::make_shared<GatewaySession>();
        session->client_peer=peer;
        session->session_id=auth;
        session->user_id="alice";
        if (!try_begin_hello(ports,session,{"alice",auth,"Alice"},1,"catalog"))
            return std::shared_ptr<const RemoteProgressConsumer>{};
        auto until=std::chrono::steady_clock::now()+3s;
        while(!session->remote_progress_consumer && std::chrono::steady_clock::now()<until) {
            ports.run(Stage::remote_progress);
            std::this_thread::sleep_for(1ms);
        }
        return session->remote_progress_consumer;
    };
    const auto old=admit({SocketSide::client,test_peer(1),1},"00000000-0000-0000-0000-000000000601");
    ASSERT_TRUE(old);
    bool busy=false;
    auto grant=acquire_progress_gather_fence(*ports.progress,*old,3,9,"hash",busy);
    ASSERT_TRUE(grant);
    ASSERT_TRUE(has_progress_gather_fence(*ports.progress,*old,grant));
    GatewaySession retained;
    retained.remote_progress_consumer = old;
    EXPECT_FALSE(try_retire_recovered_progress(ports, retained));
    EXPECT_TRUE(has_progress_gather_fence(*ports.progress, *old, grant));
    EXPECT_FALSE(retire_progress_consumer(*ports.progress,*old));
    const auto successor=admit({SocketSide::client,test_peer(2),1},"00000000-0000-0000-0000-000000000602");
    ASSERT_TRUE(successor);
    EXPECT_FALSE(has_progress_gather_fence(*ports.progress,*old,grant));
    EXPECT_FALSE(retire_progress_consumer(*ports.progress,*old));
    grant.reset();
    auto drain=acquire_progress_replacement_drain(*ports.progress,*successor);
    ASSERT_TRUE(drain);
    const auto disconnected=ports.state.sessions.retain_by_id(successor->auth_session_id);
    ASSERT_TRUE(disconnected);
    disconnect_session(ports,disconnected);
    EXPECT_FALSE(retire_progress_consumer(*ports.progress,*successor));
    drain.reset();
    EXPECT_TRUE(retire_progress_consumer(*ports.progress,*successor));
    EXPECT_FALSE(retire_progress_consumer(*ports.progress,*successor));
    ports.stop();
    service.stop();
    service.wait_for_handlers();
}
}

namespace seamless::gateway {
TEST(ProgressLifecycle, CancelQueuedAdmissionBeforeSendRetainsActiveUserAndFreesOnlyItsSlot) {
    std::promise<void> started, release;
    auto started_future = started.get_future();
    auto release_future = release.get_future();
    std::mutex mutex;
    std::vector<std::string> requests;
    common::HttpServer service;
    service.route(common::http::verb::post, "/api/progress/normal/session",
        [&](const common::HttpRequest &request, const common::PathParameters &) {
            auto fields = boost::json::parse(request.body()).as_object();
            std::string auth(fields.at("AuthSessionId").as_string());
            bool first;
            {
                std::lock_guard lock(mutex);
                first = requests.empty();
                requests.push_back(auth);
            }
            if (first) {
                started.set_value();
                release_future.wait_for(3s);
            }
            return common::response(common::http::status::ok, admission_ok_json("alice"));
        });
    ProgressTestSink sink;
    Ports ports(sink, base_progress_options(service));
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();
    set_progress_max_tracked_users_for_test(ports, 2);
    auto session = [](lnl::NetPeer peer, std::string id) {
        auto s = std::make_shared<GatewaySession>();
        s->session_id = std::move(id);
        s->user_id = "alice";
        s->client_peer = {SocketSide::client, peer, 1};
        return s;
    };
    auto first = session(test_peer(1), "00000000-0000-0000-0000-000000000001");
    auto canceled = session(test_peer(2), "00000000-0000-0000-0000-000000000002");
    auto next = session(test_peer(3), "00000000-0000-0000-0000-000000000003");
    auto begin = [&](const auto &s) {
        return try_begin_hello(ports, s, {"alice", s->session_id, "Alice"}, 1, "catalog");
    };
    ASSERT_TRUE(begin(first));
    ASSERT_EQ(started_future.wait_for(2s), std::future_status::ready);
    ASSERT_TRUE(begin(canceled));
    EXPECT_FALSE(begin(next));
    cancel_peer(ports, canceled->client_peer);
    const auto deadline = std::chrono::steady_clock::now() + 2s;
    bool accepted = false;
    while (!accepted && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        accepted = begin(next);
    }
    EXPECT_TRUE(accepted);
    EXPECT_EQ(canceled->ownership_fencing_token, 0);
    EXPECT_GT(first->ownership_fencing_token, 0);
    release.set_value();
    while (!next->remote_progress_consumer && std::chrono::steady_clock::now() < deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_TRUE(first->remote_progress_consumer);
    EXPECT_TRUE(next->remote_progress_consumer);
    EXPECT_FALSE(canceled->remote_progress_consumer);
    ports.stop();
    service.stop();
    service.wait_for_handlers();
    EXPECT_EQ(requests, (std::vector<std::string>{first->session_id, next->session_id}));
}

TEST(ProgressLifecycle, SaturatedBackgroundPollingDoesNotBlockForegroundClient) {
    std::promise<void> poll_entered, release_polls;
    auto poll_entered_future = poll_entered.get_future();
    auto release_polls_future = release_polls.get_future().share();
    std::once_flag entered_once;
    std::atomic_int blocked_reads{}, dave_reads{}, query_calls{}, ack_calls{}, cmd_calls{};

    common::HttpServerOptions server_options;
    server_options.handler_workers = 16;
    common::HttpServer service(server_options);
    service.route(common::http::verb::post, "/api/progress/normal/session",
        [](const common::HttpRequest &request, const common::PathParameters &) {
            auto fields = boost::json::parse(request.body()).as_object();
            return common::response(common::http::status::ok,
                admission_ok_json(fields.at("UserId").as_string()));
        });
    service.route(common::http::verb::post, "/api/progress/invalidations/read",
        [&](const common::HttpRequest &request, const common::PathParameters &) {
            auto fields = boost::json::parse(request.body()).as_object();
            if (fields.at("UserId").as_string() == "dave") {
                ++dave_reads;
                return common::response(common::http::status::ok,
                    R"({"Outcome":"Ok","Events":[],"Remaining":false})");
            }
            ++blocked_reads;
            std::call_once(entered_once, [&] { poll_entered.set_value(); });
            release_polls_future.wait_for(5s);
            return common::response(common::http::status::ok,
                R"({"Outcome":"Ok","Events":[],"Remaining":false})");
        });
    service.route(common::http::verb::post, "/api/progress/normal/query",
        [&](const common::HttpRequest &, const common::PathParameters &) {
            ++query_calls;
            return common::response(common::http::status::ok,
                "{\"Outcome\":\"Ok\",\"CatalogVersion\":1,\"CatalogFingerprint\":\"catalog\",\"Player\":" +
                admission_player_json("dave", 1, "catalog", 6) + "}");
        });
    service.route(common::http::verb::post, "/api/progress/invalidations/ack",
        [&](const common::HttpRequest &, const common::PathParameters &) {
            ++ack_calls;
            return common::response(common::http::status::ok,
                R"({"Outcome":"Ok","Events":[],"Remaining":false})");
        });
    service.route(common::http::verb::post, "/api/progress/normal/command",
        [&](const common::HttpRequest &, const common::PathParameters &) {
            ++cmd_calls;
            return common::response(common::http::status::ok,
                "{\"Outcome\":\"Ok\",\"Message\":null,\"Recorded\":true,\"CommandEpoch\":3,\"NextSequence\":10,\"ProgressRevision\":5,\"ChangedDomains\":[\"Equipment\",\"Inventory\"],\"Player\":" +
                admission_player_json("dave", 1, "catalog", 5) + "}");
        });

    auto opts = base_progress_options(service);
    opts.client_queue_timeout = 5s;
    opts.progress_poll_client_queue_timeout = 5s;
    opts.coordinator_queue_timeout = 5s;
    opts.progress_poll_http_concurrency = 1;
    opts.progress_poll_http_waiting = 1;
    opts.progress_poll_failure_grace = 30s;
    ProgressTestSink sink;
    Ports ports(sink, opts);
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();

    auto admit_with_zone = [&](std::string user, std::string auth, lnl::NetPeer peer) {
        auto s = std::make_shared<GatewaySession>();
        s->session_id = std::move(auth);
        s->user_id = std::move(user);
        s->client_peer = {SocketSide::client, peer, 1};
        if (!try_begin_hello(ports, s, {s->user_id, s->session_id, s->user_id}, 1, "catalog"))
            return std::shared_ptr<GatewaySession>{};
        const auto deadline = std::chrono::steady_clock::now() + 3s;
        while (!s->remote_progress_consumer && std::chrono::steady_clock::now() < deadline) {
            ports.run(Stage::remote_progress);
            std::this_thread::sleep_for(1ms);
        }
        return s;
    };

    auto alice = admit_with_zone("alice", "00000000-0000-0000-0000-000000000701", test_peer(1));
    auto bob = admit_with_zone("bob", "00000000-0000-0000-0000-000000000702", test_peer(2));
    auto carol = admit_with_zone("carol", "00000000-0000-0000-0000-000000000703", test_peer(3));
    ASSERT_TRUE(alice && alice->remote_progress_consumer);
    ASSERT_TRUE(bob && bob->remote_progress_consumer);
    ASSERT_TRUE(carol && carol->remote_progress_consumer);

    alice->zone_peer = PeerKey{SocketSide::zone, test_peer(10), 1};
    bob->zone_peer = PeerKey{SocketSide::zone, test_peer(10), 1};
    carol->zone_peer = PeerKey{SocketSide::zone, test_peer(10), 1};
    alice->remote_next_invalidation_poll_utc = minimum_utc;
    bob->remote_next_invalidation_poll_utc = minimum_utc;
    carol->remote_next_invalidation_poll_utc = minimum_utc;

    // Trigger background polls: 1 in flight (alice), 1 queued in poll_client (bob), 1 deferred at background_limit=2 (carol).
    ports.run(Stage::remote_progress);
    ASSERT_EQ(poll_entered_future.wait_for(2s), std::future_status::ready);
    EXPECT_EQ(blocked_reads.load(), 1);
    EXPECT_FALSE(carol->progress_poll_failure_started);

    // While poll_client is completely saturated, foreground admission, command, and projection refresh via client all succeed.
    auto dave = admit_with_zone("dave", "00000000-0000-0000-0000-000000000704", test_peer(4));
    ASSERT_TRUE(dave && dave->remote_progress_consumer);

    gameshared::NormalProgressCommand equip;
    equip.operation = "Equip";
    equip.command_epoch = 3;
    equip.sequence = 9;
    equip.equipment_slot = 0;
    equip.item_id = "sword";
    ASSERT_TRUE(try_begin_verified_adventure_command(ports, *dave, equip));
    const auto fg_deadline = std::chrono::steady_clock::now() + 3s;
    while (dave->remote_next_sequence < 10 && std::chrono::steady_clock::now() < fg_deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(dave->remote_next_sequence, 10);
    EXPECT_EQ(cmd_calls.load(), 1);

    bool refreshed = false;
    ProgressRefreshContext ctx;
    ctx.source_current = [] { return true; };
    ctx.stage = [&](Ports &, GatewaySession &, const PlayerSnapshot &) {
        return [&](Ports &, GatewaySession &) {
            refreshed = true;
            return true;
        };
    };
    ASSERT_TRUE(begin_progress_projection_refresh(ports, dave, 6, ctx));
    while (!refreshed && std::chrono::steady_clock::now() < fg_deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_TRUE(refreshed);
    EXPECT_EQ(dave_reads.load(), 1);
    EXPECT_EQ(query_calls.load(), 1);
    EXPECT_EQ(ack_calls.load(), 1);
    EXPECT_EQ(dave->remote_progress_snapshot->fields.at("ProgressRevision").as_int64(), 6);

    release_polls.set_value();
    while (blocked_reads.load() < 3 && std::chrono::steady_clock::now() < fg_deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(blocked_reads.load(), 3);

    ports.stop();
    service.stop();
    service.wait_for_handlers();
}

TEST(ProgressLifecycle, BackgroundPollPromotionKeepsPollClientAndDoesNotExhaustForegroundCap) {
    constexpr std::size_t poll_concurrency = 4;
    constexpr std::size_t poll_waiting = 32;
    constexpr std::size_t background_count = poll_concurrency + poll_waiting; // 36 > foreground 32 cap
    std::promise<void> queries_filled, release_queries;
    auto queries_filled_future = queries_filled.get_future();
    auto release_queries_future = release_queries.get_future().share();
    std::atomic_int bg_reads{}, bg_queries{}, bg_acks{};
    std::atomic_int fg_reads{}, fg_queries{}, fg_acks{};

    common::HttpServerOptions server_options;
    server_options.handler_workers = 16;
    common::HttpServer service(server_options);
    service.route(common::http::verb::post, "/api/progress/normal/session",
        [](const common::HttpRequest &request, const common::PathParameters &) {
            auto fields = boost::json::parse(request.body()).as_object();
            return common::response(common::http::status::ok,
                admission_ok_json(fields.at("UserId").as_string()));
        });
    service.route(common::http::verb::post, "/api/progress/invalidations/read",
        [&](const common::HttpRequest &request, const common::PathParameters &) {
            auto fields = boost::json::parse(request.body()).as_object();
            if (fields.at("UserId").as_string() == "fg-refresh") {
                ++fg_reads;
                return common::response(common::http::status::ok,
                    R"({"Outcome":"Ok","Events":[],"Remaining":false})");
            }
            ++bg_reads;
            return common::response(common::http::status::ok,
                R"({"Outcome":"Ok","Events":[{"OutboxId":"00000000-0000-0000-0000-000000000099","ProgressRevision":5,"EventKind":"test"}],"Remaining":false})");
        });
    service.route(common::http::verb::post, "/api/progress/normal/query",
        [&](const common::HttpRequest &request, const common::PathParameters &) {
            auto fields = boost::json::parse(request.body()).as_object();
            auto user = std::string(fields.at("UserId").as_string());
            if (user == "fg-refresh") {
                ++fg_queries;
                return common::response(common::http::status::ok,
                    "{\"Outcome\":\"Ok\",\"CatalogVersion\":1,\"CatalogFingerprint\":\"catalog\",\"Player\":" +
                    admission_player_json(user, 1, "catalog", 6) + "}");
            }
            if (++bg_queries == static_cast<int>(poll_concurrency))
                queries_filled.set_value();
            release_queries_future.wait_for(8s);
            return common::response(common::http::status::ok,
                "{\"Outcome\":\"Ok\",\"CatalogVersion\":1,\"CatalogFingerprint\":\"catalog\",\"Player\":" +
                admission_player_json(user, 1, "catalog", 5) + "}");
        });
    service.route(common::http::verb::post, "/api/progress/invalidations/ack",
        [&](const common::HttpRequest &request, const common::PathParameters &) {
            auto fields = boost::json::parse(request.body()).as_object();
            if (fields.at("UserId").as_string() == "fg-refresh") ++fg_acks;
            else ++bg_acks;
            return common::response(common::http::status::ok,
                R"({"Outcome":"Ok","Events":[],"Remaining":false})");
        });

    auto opts = base_progress_options(service);
    opts.client_queue_timeout = 5s;
    opts.progress_poll_client_queue_timeout = 10s;
    opts.request_timeout = 10s;
    opts.coordinator_queue_timeout = 10s;
    opts.progress_poll_http_concurrency = poll_concurrency;
    opts.progress_poll_http_waiting = poll_waiting;
    opts.progress_poll_failure_grace = 30s;
    ProgressTestSink sink;
    Ports ports(sink, opts);
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();

    auto make_auth = [](std::size_t index) {
        char buf[64];
        std::snprintf(buf, sizeof(buf), "00000000-0000-0000-0000-%012zu", index);
        return std::string(buf);
    };
    auto admit = [&](std::string user, std::string auth, lnl::NetPeer peer) {
        auto s = std::make_shared<GatewaySession>();
        s->session_id = std::move(auth);
        s->user_id = std::move(user);
        s->client_peer = {SocketSide::client, peer, 1};
        if (!try_begin_hello(ports, s, {s->user_id, s->session_id, s->user_id}, 1, "catalog"))
            return std::shared_ptr<GatewaySession>{};
        const auto deadline = std::chrono::steady_clock::now() + 5s;
        while (!s->remote_progress_consumer && std::chrono::steady_clock::now() < deadline) {
            ports.run(Stage::remote_progress);
            std::this_thread::sleep_for(1ms);
        }
        return s;
    };

    std::vector<std::shared_ptr<GatewaySession>> bg_sessions;
    bg_sessions.reserve(background_count);
    for (std::size_t i = 0; i < background_count; ++i) {
        auto s = admit("bg-" + std::to_string(i), make_auth(i + 1), test_peer(static_cast<int>(i + 1)));
        ASSERT_TRUE(s && s->remote_progress_consumer);
        bg_sessions.push_back(std::move(s));
    }
    auto fg_refresh = admit("fg-refresh", make_auth(1001), test_peer(1001));
    ASSERT_TRUE(fg_refresh && fg_refresh->remote_progress_consumer);

    for (auto &s : bg_sessions) {
        s->zone_peer = PeerKey{SocketSide::zone, test_peer(2000), 1};
        s->remote_next_invalidation_poll_utc = minimum_utc;
    }

    // Wait until all 36 background polls have read revision 5 and entered ProgressRead::player on poll_client.
    const auto pump_deadline = std::chrono::steady_clock::now() + 5s;
    while (bg_reads.load() < static_cast<int>(background_count) && std::chrono::steady_clock::now() < pump_deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(bg_reads.load(), static_cast<int>(background_count));
    ASSERT_EQ(queries_filled_future.wait_for(3s), std::future_status::ready);
    for (int i = 0; i < 20; ++i) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }

    // All 36 (> 32) background refreshes are still active in ProgressRead::player on poll_client.
    // Foreground try_begin_hello and begin_progress_projection_refresh must neither hit the 32 cap nor block on poll_client.
    auto fg_hello = admit("fg-hello", make_auth(1002), test_peer(1002));
    ASSERT_TRUE(fg_hello && fg_hello->remote_progress_consumer);

    bool fg_refreshed = false;
    ProgressRefreshContext ctx;
    ctx.source_current = [] { return true; };
    ctx.stage = [&](Ports &, GatewaySession &, const PlayerSnapshot &) {
        return [&](Ports &, GatewaySession &) {
            fg_refreshed = true;
            return true;
        };
    };
    ASSERT_TRUE(begin_progress_projection_refresh(ports, fg_refresh, 6, ctx));
    const auto fg_deadline = std::chrono::steady_clock::now() + 3s;
    while (!fg_refreshed && std::chrono::steady_clock::now() < fg_deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_TRUE(fg_refreshed);
    EXPECT_EQ(fg_reads.load(), 1);
    EXPECT_EQ(fg_queries.load(), 1);
    EXPECT_EQ(fg_acks.load(), 1);

    release_queries.set_value();
    const auto bg_done_deadline = std::chrono::steady_clock::now() + 5s;
    while (std::ranges::any_of(bg_sessions, [](const auto &s) {
               return !s->remote_progress_snapshot ||
                      s->remote_progress_snapshot->fields.at("ProgressRevision").as_int64() < 5;
           }) &&
           std::chrono::steady_clock::now() < bg_done_deadline) {
        ports.run(Stage::remote_progress);
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(bg_queries.load(), static_cast<int>(background_count));
    EXPECT_EQ(bg_acks.load(), static_cast<int>(background_count));
    for (const auto &s : bg_sessions) {
        ASSERT_TRUE(s->remote_progress_snapshot);
        EXPECT_EQ(s->remote_progress_snapshot->fields.at("ProgressRevision").as_int64(), 5);
    }

    ports.stop();
    service.stop();
    service.wait_for_handlers();
}
}
