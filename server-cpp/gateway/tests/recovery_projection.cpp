#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <packets.hpp>
#include <seamless/gateway/progress_refresh.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <gtest/gtest.h>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/common/http.hpp>
#include <future>

namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
struct ProgressTestSink final: SendPort {
    bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override {return true;}
    void flush() override {}
};
TEST(RecoveryProjection, RecoveredGatherReservationRequiresReleasedReplacementDrain) {
    common::HttpServer service;
    service.route(common::http::verb::post,"/api/progress/normal/session",[](const auto &, const auto &) {
        return common::response(common::http::status::ok,
            R"({"Outcome":"Ok","SessionEpoch":2,"ConsumerEpoch":3,"CommandEpoch":3,"NextSequence":9,"CatalogVersion":1,"CatalogFingerprint":"catalog","Player":{"UserId":"alice","CatalogVersion":1,"CatalogFingerprint":"catalog","ProgressRevision":4,"Status":{"Level":1}}})");
    });
    Options opts;
    opts.gateway_id="gateway-a";
    opts.progress_address="http://127.0.0.1:"+std::to_string(service.start());
    opts.progress_secret="secret";
    opts.handoff_secret="AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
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
    auto lease=acquire_progress_replacement_drain(*ports.progress,consumer);
    ASSERT_TRUE(lease);
    ports.state.sessions.unregister_id(session->session_id,session.get());
    ProgressRefreshContext context;
    context.source_current=[] {return true;};
    context.matches_unindexed_target=[&](const GatewaySession &target,const RemoteProgressConsumer &c) {
        return &target==session.get() && c==consumer;
    };
    context.stage=[](Ports &,GatewaySession &,const PlayerSnapshot &) -> ProgressRefreshContext::Publish {return {};};
    EXPECT_FALSE(begin_progress_projection_refresh(ports,session,4,context));
    lease.reset();
    EXPECT_TRUE(begin_progress_projection_refresh(ports,session,4,context));
    ports.stop();
    service.stop();
    service.wait_for_handlers();
}
}
}

namespace seamless::gateway {
// GatewayServer.cs:4427-4447. Equal snapshots publish only the terminal and preserve the batch.
TEST(RecoveryProjection, EqualGatherSnapshotKeepsBatchAndRequiresOriginalSequence) {
    ProgressTestSink sink;
    Ports ports(sink);
    GatewaySession target;
    target.remote_batch_sequence=17;
    PlayerSnapshot snapshot=decode_player_snapshot({{"ProgressRevision",4},{"UserId","alice"},{"Status",boost::json::object{{"Level",1}}}});
    target.remote_progress_snapshot=std::make_shared<PlayerSnapshot>(snapshot);
    netpacket::packets::ProgressTerminalPacket terminal{2,"Gather","Ok",true,3,8,9,4,""};
    auto publish=prepare_gather_projection(ports,target,snapshot,terminal);
    ASSERT_TRUE(publish);
    EXPECT_TRUE(publish(ports,target));
    EXPECT_EQ(target.remote_batch_sequence,17);
    publish=prepare_gather_projection(ports,target,snapshot,terminal);
    ASSERT_TRUE(publish);
    ++target.remote_batch_sequence;
    EXPECT_FALSE(publish(ports,target));
    PlayerSnapshot different=snapshot;
    different.fields["UserId"]="bob";
    EXPECT_FALSE(prepare_gather_projection(ports,target,different,terminal));
    different.fields["ProgressRevision"]=3;
    EXPECT_FALSE(prepare_gather_projection(ports,target,different,terminal));
}
}

namespace seamless::gateway {
TEST(RecoveryGather, InstallingSuccessorRejectsOriginalConsumerWhileOldSessionAndFenceRemainAlive) {
    common::HttpServer service;
    service.route(common::http::verb::post,"/api/progress/normal/session",[](const auto &,const auto &) {
        return common::response(common::http::status::ok,
            R"({"Outcome":"Ok","SessionEpoch":2,"ConsumerEpoch":3,"CommandEpoch":3,"NextSequence":9,"CatalogVersion":1,"CatalogFingerprint":"catalog","Player":{"UserId":"alice","CatalogVersion":1,"CatalogFingerprint":"catalog","ProgressRevision":4,"Status":{"Level":1}}})");
    });
    Options opts;
    opts.gateway_id="gateway-a";
    opts.progress_address="http://127.0.0.1:"+std::to_string(service.start());
    opts.progress_secret="secret";
    opts.handoff_secret="AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    opts.coordinator_queue_timeout=opts.client_queue_timeout=1s;
    opts.request_timeout=3s;
    ProgressTestSink sink;
    Ports ports(sink,opts);
    register_gameshared(ports);
    register_stores(ports);
    register_placement(ports);
    register_progress(ports);
    ports.start();
    auto admit=[&](const char *auth) {
        auto session=std::make_shared<GatewaySession>();
        session->session_id=auth;
        session->user_id="alice";
        EXPECT_TRUE(try_begin_hello(ports,session,{"alice",auth,"Alice"},1,"catalog"));
        const auto deadline=std::chrono::steady_clock::now()+3s;
        while(!session->remote_progress_consumer && std::chrono::steady_clock::now()<deadline) {
            ports.run(Stage::remote_progress);
            std::this_thread::sleep_for(1ms);
        }
        return session;
    };
    auto old=admit("00000000-0000-0000-0000-000000000011");
    ASSERT_TRUE(old->remote_progress_consumer);
    bool busy=false;
    const std::string hash(64,'A');
    auto lease=acquire_progress_gather_fence(*ports.progress,*old->remote_progress_consumer,3,9,hash,busy);
    ASSERT_TRUE(lease);
    EXPECT_TRUE(has_progress_gather_fence(*ports.progress,*old->remote_progress_consumer,lease));
    EXPECT_FALSE(has_progress_gather_fence(*ports.progress,*old->remote_progress_consumer,std::make_shared<int>(0)));
    auto successor=admit("00000000-0000-0000-0000-000000000012");
    ASSERT_TRUE(successor->remote_progress_consumer);
    EXPECT_FALSE(has_progress_gather_fence(*ports.progress,*old->remote_progress_consumer,lease));
    lease.reset();
    ports.stop();
    service.stop();
    service.wait_for_handlers();
}
}

#include <seamless/gateway/recovery_admission.hpp>
namespace seamless::gateway {
static void check_retirement(bool disconnect,bool hold_progress_fence=false) {
    common::HttpServer service;
    service.route(common::http::verb::post,"/api/progress/normal/session",[](const auto &,const auto &) {
        return common::response(common::http::status::ok,
            R"({"Outcome":"Ok","SessionEpoch":2,"ConsumerEpoch":3,"CommandEpoch":3,"NextSequence":9,"CatalogVersion":1,"CatalogFingerprint":"catalog","Player":{"UserId":"alice","CatalogVersion":1,"CatalogFingerprint":"catalog","ProgressRevision":4,"Status":{"Level":1}}})");
    });
    std::atomic<int> closes{};
    service.route(common::http::verb::post,"/api/progress/placements/close",[&](const auto &request,const auto &) {
        ++closes;auto body=boost::json::parse(request.body()).as_object();
        return common::response(common::http::status::ok,boost::json::serialize(boost::json::object{{"Outcome","Ok"},{"PlacementId",body.at("Placement").as_object().at("PlacementId")}}),"application/json");
    });
    Options opts;
    opts.max_placements=opts.max_zones=2;
    opts.gateway_id="gateway-a";opts.progress_address="http://127.0.0.1:"+std::to_string(service.start());
    opts.progress_secret="secret";opts.handoff_secret="AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    opts.coordinator_queue_timeout=opts.client_queue_timeout=1s;opts.request_timeout=3s;
    struct CloseSink : SendPort {
        std::vector<netpacket::packets::ZoneNormalCloseBegin2Packet> begins;
        int retires{};
        bool enqueue(PeerKey,lnl::View data,unsigned,lnl::DeliveryMethod) override {
            netpacket::NetPacketProcessor decoder;
            decoder.subscribe<netpacket::packets::ZoneNormalCloseBegin2Packet>([&](auto &packet){begins.push_back(packet);});
            decoder.subscribe<netpacket::packets::ZoneSourceRetire2Packet>([&](const auto &){++retires;});
            decoder.subscribe<netpacket::packets::ZoneSourceRetireConfirm2Packet>([](const auto &){});
            decoder.subscribe<netpacket::packets::ZoneNormalRetirementAppliedReceipt2Packet>([](const auto &){});
            netpacket::NetDataReader reader(data);return decoder.read_all_packets(reader)==netpacket::ReadResult::ok;
        }
        void flush() override {}
    } sink;
    Ports ports(sink,opts);register_gameshared(ports);register_stores(ports);register_placement(ports);register_progress(ports);ports.start();
    auto source=std::make_shared<GatewaySession>();
    source->session_id="00000000-0000-0000-0000-000000000011";source->user_id="alice";
    ASSERT_TRUE(try_begin_hello(ports,source,{"alice",source->session_id,"Alice"},1,"catalog"));
    auto until=std::chrono::steady_clock::now()+3s;
    while(!source->remote_progress_consumer && std::chrono::steady_clock::now()<until) {
        ports.run(Stage::remote_progress);std::this_thread::sleep_for(1ms);
    }
    ASSERT_TRUE(source->remote_progress_consumer);
    const auto consumer=*source->remote_progress_consumer;
    auto z=std::make_shared<ZoneConnection>();z->zone_manager_id="00000000-0000-0000-0000-000000000014";
    z->zone_name="forest";z->zone_id=1;z->zone_generation=1;z->connection_attempt=1;z->host_generation=ports.state.generation;
    z->registration_reference[0]=std::byte{1};z->peer={SocketSide::zone,test_peer(2),1};
    ports.state.zones.publish_registration({"localhost",12345},z);
    ports.peer_is_connected=[](auto){return true;};ports.reliable_queue=[](auto,auto,auto){return 0u;};
    ActiveAdmissionSnapshot s{source->session_id,consumer.user_id,consumer.auth_session_id,consumer.session_epoch,consumer.consumer_epoch,
        consumer.consumer_claim_id,consumer.gateway_instance_id,consumer.routing_owner_fencing_token,"00000000-0000-0000-0000-000000000013",
        z->zone_manager_id,z->zone_name,z->zone_generation,"00000000-0000-0000-0000-000000000015","Initial","",z->peer};
    auto &bridge=progress_placements(ports);
    auto a=bridge.attempt(consumer,s.zone_id,1,s.zone_name);ASSERT_TRUE(a);
    ASSERT_TRUE(bridge.begin(*a));ASSERT_TRUE(bridge.complete(*a,"Ok"));bridge.release(*a);
    a=bridge.attempt(consumer,s.zone_id,1,s.zone_name);ASSERT_TRUE(a);ASSERT_TRUE(bridge.begin(*a));
    ASSERT_TRUE(bridge.complete(*a,"Ok"));ASSERT_TRUE(bridge.accept(*a));bridge.release(*a);ASSERT_TRUE(bridge.ready(*a));
    s.placement_id=a->placement.placement_id;
    ASSERT_TRUE(reserve_transfer_destination(ports,s,*z));
    ASSERT_TRUE(activate_transfer_destination(ports,s,*z));
    ReplacementAuthority authority{z->zone_manager_id,z->zone_name,z->zone_generation,z->peer};
    ReplacementIncoming next{"incoming","alice","00000000-0000-0000-0000-000000000017","forest",{SocketSide::client,test_peer(8),1}};
    std::string id,duplicate;
    std::shared_ptr<void> held_fence;
    if(hold_progress_fence) {
        bool busy=false;
        held_fence=acquire_progress_gather_fence(*ports.progress,consumer,3,9,std::string(64,'A'),busy);
        ASSERT_TRUE(held_fence);
    }
    if(disconnect) {
        ASSERT_EQ(begin_disconnect_retirement(ports,s,authority,source,id),ReplacementBeginResult::started);
    } else {
    ASSERT_EQ(try_begin(ports,s,authority,next,source,id),ReplacementBeginResult::started);
    EXPECT_EQ(try_begin(ports,s,authority,next,source,duplicate),ReplacementBeginResult::coalesced);
    EXPECT_EQ(id,duplicate);
    EXPECT_EQ(begin_disconnect_retirement(ports,s,authority,source,duplicate),ReplacementBeginResult::rejected);
    EXPECT_TRUE(duplicate.empty());
    }
    pump_normal_replacements(ports);
    ASSERT_EQ(sink.begins.size(),1u);
    EXPECT_EQ(sink.begins.front().retirement_id,id);
    EXPECT_EQ(sink.begins.front().auth_session_id,source->session_id);
    EXPECT_EQ(sink.begins.front().routing_owner_fencing_token,consumer.routing_owner_fencing_token);
    {
        auto identified=[&]<class Packet>() {
            Packet pkt;
            pkt.protocol_version=2;pkt.session_id=s.session_id;pkt.user_id=s.user_id;pkt.auth_session_id=s.auth_session_id;
            pkt.session_epoch=s.session_epoch;pkt.consumer_epoch=s.consumer_epoch;pkt.consumer_claim_id=s.consumer_claim_id;
            pkt.gateway_instance_id=s.gateway_instance_id;pkt.routing_owner_fencing_token=s.routing_owner_fencing_token;
            pkt.placement_id=s.placement_id;pkt.zone_id=s.zone_id;pkt.zone_name=s.zone_name;pkt.zone_generation=s.zone_generation;
            pkt.admission_attempt_id=s.admission_attempt_id;pkt.admission_purpose=s.admission_purpose;pkt.transfer_id=s.transfer_id;
            pkt.retirement_id=id;pkt.final_event_sequence=17;
            if constexpr(requires {pkt.retirement_reason;}) pkt.retirement_reason="Close";
            return pkt;
        };
        auto ready=identified.template operator()<netpacket::packets::ZoneNormalCloseReady2Packet>();
        auto check_identity=[&](auto exact,auto handle) {
            for(auto field:{&decltype(exact)::session_id,&decltype(exact)::user_id,&decltype(exact)::auth_session_id,
                &decltype(exact)::consumer_claim_id,&decltype(exact)::gateway_instance_id,&decltype(exact)::placement_id,
                &decltype(exact)::zone_id,&decltype(exact)::zone_name,&decltype(exact)::admission_attempt_id,
                &decltype(exact)::admission_purpose,&decltype(exact)::transfer_id,&decltype(exact)::retirement_id}) {
                auto wrong=exact;wrong.*field="00000000-0000-0000-0000-000000000077";
                EXPECT_FALSE(handle(ports,z->peer,wrong));
            }
            for(auto field:{&decltype(exact)::session_epoch,&decltype(exact)::consumer_epoch,&decltype(exact)::routing_owner_fencing_token,
                            &decltype(exact)::zone_generation}) {
                auto wrong=exact;++(wrong.*field);EXPECT_FALSE(handle(ports,z->peer,wrong));
            }
        };
        check_identity(ready,handle_normal_close_ready);
        EXPECT_EQ(closes,0);
        ASSERT_TRUE(handle_normal_close_ready(ports,z->peer,ready));
        auto deadline=std::chrono::steady_clock::now()+3s;
        while(!sink.retires && std::chrono::steady_clock::now()<deadline) {
            ports.run(Stage::remote_progress);pump_normal_replacements(ports);std::this_thread::sleep_for(1ms);
        }
        ASSERT_EQ(closes,1);ASSERT_GE(sink.retires,1);
        auto receipt=identified.template operator()<netpacket::packets::ZoneSourceRetireReceipt2Packet>();
        receipt.receipt_id="00000000-0000-0000-0000-000000000088";
        check_identity(receipt,handle_normal_retire_receipt);
        ports.state.routes.queries[s.session_id]={1,INT32_MAX};
        EXPECT_FALSE(handle_normal_retire_receipt(ports,z->peer,receipt));
        EXPECT_TRUE(admission_ledger(ports)->active.get(s.placement_id));
        ports.state.routes.queries.erase(s.session_id);
        auto foreign=receipt;foreign.receipt_id="00000000-0000-0000-0000-000000000099";
        EXPECT_FALSE(handle_normal_retire_receipt(ports,z->peer,foreign));
        ASSERT_TRUE(handle_normal_retire_receipt(ports,z->peer,receipt));
        EXPECT_FALSE(admission_ledger(ports)->active.get(s.placement_id));
        pump_normal_replacements(ports);
        auto applied=identified.template operator()<netpacket::packets::ZoneNormalRetirementApplied2Packet>();
        applied.source_retire_receipt_id=receipt.receipt_id;applied.applied_id=foreign.receipt_id;
        ASSERT_TRUE(handle_normal_retire_applied(ports,z->peer,applied));
        if(hold_progress_fence) {
            EXPECT_TRUE(handle_normal_retire_applied(ports,z->peer,applied));
            EXPECT_TRUE(has_active_replacement(ports,s.user_id));
            pump_normal_replacements(ports);
            EXPECT_TRUE(has_active_replacement(ports,s.user_id));
            held_fence.reset();
            pump_normal_replacements(ports);
        }
        EXPECT_EQ(has_active_replacement(ports,s.user_id), !disconnect);
        check_identity(applied,handle_normal_retire_applied);
        auto changed_receipt=applied;
        changed_receipt.source_retire_receipt_id=applied.applied_id;
        EXPECT_FALSE(handle_normal_retire_applied(ports,z->peer,changed_receipt));
        auto changed_applied=applied;
        changed_applied.applied_id=receipt.receipt_id;
        EXPECT_FALSE(handle_normal_retire_applied(ports,z->peer,changed_applied));
        auto changed_sequence=applied;
        ++changed_sequence.final_event_sequence;
        EXPECT_FALSE(handle_normal_retire_applied(ports,z->peer,changed_sequence));
        EXPECT_TRUE(handle_normal_retire_applied(ports,z->peer,applied));
        EXPECT_EQ(closes,1);
    }
    ports.stop();service.stop();service.wait_for_handlers();
}
TEST(RecoveryReplacement, ReplacementFirstRejectsDisconnectAndKeepsOriginalIncomingContract) {check_retirement(false);}
TEST(RecoveryReplacement, DisconnectAppliedCacheDoesNotHideFailedLocalCompletionFromTickRetry) {check_retirement(true,true);}
TEST(RecoveryReplacement, CleanupExceptionRetriesOnlyRemainingDetachAndKeepsOwnerBoundProof) {check_retirement(true);}
}
