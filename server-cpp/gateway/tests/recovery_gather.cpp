#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress_http.hpp>
#include <seamless/gateway/progress_snapshot.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
TEST(RecoveryGather, BeginUsesFenceAndReleasesLeaseOnDisposal) {
    using Result = GatherPermitBeginResult;
    struct Sink : SendPort {
        bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override { return false; }
        void flush() override {}
    } sink;
    Options config;
    config.max_zones = config.max_placements = 1;
    Ports ports(sink, config);
    using namespace std::chrono_literals;
    NormalProgressHttp http("http://localhost", "test", 1s, 3s, 1, 0,
                            [](auto, auto) { ADD_FAILURE() << "HTTP before permit grant"; });
    ActiveAdmissionSnapshot s{"session", "user", "00000000-0000-0000-0000-000000000011", 1, 1,
        "00000000-0000-0000-0000-000000000012", "gateway", 1, "00000000-0000-0000-0000-000000000013",
        "00000000-0000-0000-0000-000000000014", "zone", 1, "00000000-0000-0000-0000-000000000015",
        "Initial", "", {}};
    gameshared::NormalProgressCommand command;
    command.command_epoch = 3;
    command.sequence = 9;
    command.operation = "Gather";
    command.gather_node_id = "node";
    auto answer = Result::rejected;
    int calls = 0;
    std::weak_ptr<void> retained;
    create_gather_permits(ports, http, [&](const RemoteProgressConsumer &c, auto epoch, auto seq,
                                           std::string_view hash, bool &busy) -> std::shared_ptr<void> {
        ++calls;
        EXPECT_EQ(c.auth_session_id, s.auth_session_id);
        EXPECT_EQ(epoch, 3);
        EXPECT_EQ(seq, 9);
        EXPECT_EQ(hash, gameshared::normal_progress_command_hash(command).value());
        busy = answer == Result::refresh_busy;
        if (answer != Result::started) return {};
        auto lease = std::make_shared<int>(1);
        retained = lease;
        return lease;
    });
    for (auto expected : {Result::rejected, Result::refresh_busy, Result::started}) {
        answer = expected;
        EXPECT_EQ(begin_gather_permit(ports, s, command, 0), expected);
    }
    EXPECT_FALSE(retained.expired());
    EXPECT_EQ(begin_gather_permit(ports, s, command, 0), Result::coalesced);
    EXPECT_EQ(begin_gather_permit(ports, s, command, 1), Result::rejected);
    EXPECT_EQ(calls, 3);
    dispose_progress_gather_permits(ports);
    EXPECT_TRUE(retained.expired());
}
TEST(RecoveryGather, CurrentRegisteredZoneBindingRejectsOtherZoneAndAllowsCurrentReauthentication) {
    constexpr auto zone_a = "00000000-0000-0000-0000-000000000014";
    ZoneConnection registered;
    registered.zone_manager_id = "00000000-0000-0000-0000-000000000019";
    registered.zone_name = "zone-b";
    registered.zone_generation = 2;
    EXPECT_FALSE(matches_gather_zone(registered, zone_a, "zone", 1));
    registered.zone_manager_id = zone_a;
    registered.zone_name = "zone";
    EXPECT_FALSE(matches_gather_zone(registered, zone_a, "zone", 1));
    registered.zone_generation = 1;
    EXPECT_TRUE(matches_gather_zone(registered, zone_a, "zone", 1));
}
}

namespace seamless::gateway {
namespace {
TEST(RecoveryGather, DueControlsRotateWhenOnlyOneQueuedSendCanSucceedPerTick) {
    using namespace std::chrono_literals;
    struct ClockStub : Clock {
        std::chrono::steady_clock::time_point now{};
        std::chrono::steady_clock::time_point monotonic() const override {return now;}
        common::AuthTime utc() const override {return {};}
    } clock;
    struct Wire : SendPort {
        int budget{};
        std::vector<std::string> requests;
        bool enqueue(PeerKey,lnl::View bytes,unsigned,lnl::DeliveryMethod) override {
            if(budget==0) return false;
            --budget;
            netpacket::NetPacketProcessor decoder;
            decoder.subscribe<netpacket::packets::ZoneGatherPermitRequest2Packet>([&](const auto &request){requests.push_back(request.user_id);});
            netpacket::NetDataReader reader(bytes);
            return decoder.read_all_packets(reader)==netpacket::ReadResult::ok;
        }
        void flush() override {}
    } wire;
    Options opts;opts.max_placements=1;opts.max_zones=2;
    Ports p(wire,opts,&clock);
    NormalProgressHttp http("http://localhost","test",1s,3s,1,0,[](auto,auto){ADD_FAILURE()<<"HTTP before zone grant";});
    create_gather_permits(p,http,[](const auto &,auto,auto,auto,auto &){return std::make_shared<int>(1);});
    register_recovery(p);
    p.state.generation=1;p.peer_is_connected=[](auto){return true;};
    p.reliable_queue=[](auto,auto,auto){return 0u;};
    std::map<std::string,ActiveAdmissionSnapshot> placements;
    p.current_active_admission=[&](const auto &session,const auto &) {
        return std::make_shared<const ActiveAdmissionSnapshot>(placements.at(session.user_id));
    };
    gameshared::NormalProgressCommand cmd;cmd.command_epoch=3;cmd.sequence=9;cmd.operation="Gather";cmd.gather_node_id="node";
    auto add=[&](std::string user,std::string manager,int id){
        auto zone=std::make_shared<ZoneConnection>();
        zone->peer={SocketSide::zone,test_peer(id),1};zone->zone_id=id;zone->zone_name="zone-"+user;
        zone->host_generation=1;zone->zone_generation=1;zone->zone_manager_id=manager;zone->connection_attempt=1;
        zone->registration_reference[0]=std::byte{1};
        p.state.zones.publish_registration({"localhost",static_cast<std::uint16_t>(1000+id)},zone);
        GatewaySession s;s.user_id=user;s.session_id="session-"+user;s.zone_peer=zone->peer;
        s.client_peer={SocketSide::client,test_peer(id),1};
        ASSERT_NE(p.state.sessions.insert(s),nullptr);
        ActiveAdmissionSnapshot a{s.session_id,user,"00000000-0000-0000-0000-000000000011",1,1,
            "00000000-0000-0000-0000-000000000012","gateway",1,"00000000-0000-0000-0000-000000000013",
            manager,zone->zone_name,1,"00000000-0000-0000-0000-000000000015","Initial","",zone->peer};
        placements.emplace(user,a);
        EXPECT_EQ(begin_gather_permit(p,a,cmd,0),GatherPermitBeginResult::started);
    };
    add("alice","00000000-0000-0000-0000-000000000014",1);
    add("bob","00000000-0000-0000-0000-000000000019",2);
    p.run(Stage::gather_permit);
    EXPECT_TRUE(wire.requests.empty());
    wire.budget=1;clock.now+=100ms;p.run(Stage::gather_permit);
    wire.budget=1;clock.now+=200ms;p.run(Stage::gather_permit);
    EXPECT_EQ(wire.requests,(std::vector<std::string>{"bob","alice"}));
    wire.budget=64;
    clock.now+=400ms-1ns;p.run(Stage::gather_permit);
    EXPECT_EQ(wire.requests.size(),2u);
    clock.now+=1ns;p.run(Stage::gather_permit);
    EXPECT_EQ(wire.requests.size(),4u);
    for(int i=0;i<6;++i) {clock.now+=10s;p.run(Stage::gather_permit);}
    EXPECT_EQ(wire.requests.size(),16u);
    clock.now+=2s-1ns;p.run(Stage::gather_permit);
    EXPECT_EQ(wire.requests.size(),16u);
    clock.now+=1ns;p.run(Stage::gather_permit);
    EXPECT_EQ(wire.requests.size(),18u);
    dispose_progress_gather_permits(p);
}
}
}
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/recovery_lease.hpp>
#include <seamless/gateway/stores.hpp>

namespace seamless::gateway {
namespace {
class RecoveryGatherPair : public testing::Test {
protected:
    using Offer=netpacket::packets::ZoneGatherPermitRecoveryOffer2;
    struct Wire:SendPort {
        std::vector<netpacket::packets::ZoneGatherPermitRecoveryClaim2> claims;
        std::vector<netpacket::packets::ZoneGatherPermitRelease2Packet> releases;
        netpacket::NetPacketProcessor decoder;
        Wire() {
            decoder.subscribe<netpacket::packets::ZoneGatherPermitRecoveryClaim2>([this](const auto &c){claims.push_back(c);});
            decoder.subscribe<netpacket::packets::ZoneGatherPermitRelease2Packet>([this](const auto &c){releases.push_back(c);});
        }
        bool enqueue(PeerKey,lnl::View bytes,unsigned,lnl::DeliveryMethod) override {
            netpacket::NetDataReader reader(bytes);
            return decoder.read_all_packets(reader)==netpacket::ReadResult::ok;
        }
        void flush() override {}
    } wire;

    Options config;
    NormalProgressHttp http{"http://localhost","test",std::chrono::seconds(1),std::chrono::seconds(3),1,0,[](auto,auto){ADD_FAILURE();}};
    std::unique_ptr<Ports> ports;
    std::shared_ptr<ZoneConnection> zone;
    static std::string id(int index) {
        auto digits=std::to_string(index);
        return "00000000-0000-0000-0000-"+std::string(12-digits.size(), '0')+digits;
    }
    virtual void configure_services() {}
    virtual void register_services() {}
    virtual NormalProgressHttp &progress_client() {return http;}
    void SetUp() override {
        config.max_placements=config.max_zones=2;
        configure_services();
        ports=std::make_unique<Ports>(wire,config);register_services();
        create_gather_permits(*ports,progress_client(),{});
        register_recovered_gather(*ports);ports->start();
        ports->peer_is_connected=[](auto){return true;};
        zone=std::make_shared<ZoneConnection>();
        zone->zone_id=1;zone->zone_name="zone-0";zone->zone_manager_id=id(600);zone->zone_generation=4;
        zone->peer={SocketSide::zone,test_peer(1),1};zone->connection_attempt=1;zone->host_generation=ports->state.generation;zone->registration_reference[0]=std::byte{1};
        ports->state.zones.publish_registration({"localhost",12345},zone);
    }
    static std::shared_ptr<GatewaySession> target(int index,int zone_index,std::int64_t epoch=3) {
        auto s=std::make_shared<GatewaySession>();
        s->user_id="user-"+std::to_string(index);s->session_id=id(11);s->ownership_fencing_token=9;
        s->remote_progress_consumer=std::make_shared<RemoteProgressConsumer>(s->user_id,s->session_id,2,epoch,id(200+index),"gateway-new",9);
        s->remote_recovery_placement_hint=std::make_shared<RecoveryPlacementHint>(id(100+index),id(600+zone_index),"zone-"+std::to_string(zone_index),2);
        return s;
    }
    Offer offer(int i) {
        Offer o;o.protocol_version=2;o.session_id="session-"+std::to_string(i);o.user_id="user-"+std::to_string(i);o.auth_session_id=id(11);
        o.session_epoch=2;o.consumer_epoch=1;o.consumer_claim_id=id(300+i);o.gateway_instance_id="gateway-old";o.routing_owner_fencing_token=8;
        o.placement_id=id(100+i);o.zone_id=zone->zone_manager_id;o.zone_name=zone->zone_name;o.zone_generation=4;o.admission_attempt_id=id(400+i);
        o.admission_purpose="Initial";o.permit_id=id(500+i);o.command_epoch=5;o.sequence=7;o.operation="Gather";o.command_input_hash=std::string(64,'A');
        o.frozen_request_byte_count=100;o.lease_holder_id=std::string(31,'0')+"1";o.lease_request_id=std::string(31,'0')+"2";
        o.lease_mode="Active";o.lease_runtime_generation=4;o.lease_fencing_token=3;
        o.lease_expires_unix_milliseconds=std::chrono::floor<std::chrono::milliseconds>(ports->clock.utc()+std::chrono::minutes(5)).time_since_epoch().count();
        return o;
    }
};
TEST_F(RecoveryGatherPair, SharedCapacityChargesEachTargetOfferPairOnlyOncePerZoneAndGlobally) {
    auto first=target(0,0);auto o=offer(0);
    EXPECT_TRUE(register_recovery_target(*ports,first));
    EXPECT_TRUE(accept_gather_recovery_offer(*ports,zone->peer,o));
    EXPECT_TRUE(register_recovery_target(*ports,first));
    EXPECT_TRUE(accept_gather_recovery_offer(*ports,zone->peer,o));
    EXPECT_TRUE(register_recovery_target(*ports,target(1,0)));
    EXPECT_TRUE(accept_gather_recovery_offer(*ports,zone->peer,offer(1)));
    EXPECT_FALSE(register_recovery_target(*ports,target(2,0)));
    EXPECT_TRUE(register_recovery_target(*ports,target(2,1)));
    EXPECT_TRUE(register_recovery_target(*ports,target(3,1)));
    EXPECT_FALSE(register_recovery_target(*ports,target(4,2)));
    EXPECT_EQ(gather_recovery_target_sessions(*ports).size(),4u);
}
TEST_F(RecoveryGatherPair, SourceAndTargetMustShareTheExactAuthenticationSessionInEitherArrivalOrder) {
    auto bad=offer(0);bad.auth_session_id=id(99);
    EXPECT_TRUE(register_recovery_target(*ports,target(0,0)));
    EXPECT_FALSE(accept_gather_recovery_offer(*ports,zone->peer,bad));
    bad=offer(1);bad.auth_session_id=id(99);
    EXPECT_TRUE(accept_gather_recovery_offer(*ports,zone->peer,bad));
    EXPECT_FALSE(register_recovery_target(*ports,target(1,0)));
    auto changed=offer(0);++changed.session_epoch;
    EXPECT_FALSE(accept_gather_recovery_offer(*ports,zone->peer,changed));
}
class RecoveryGatherControls : public RecoveryGatherPair {
protected:
    common::HttpServer validator;
    std::atomic<bool> valid{true};
    std::atomic<unsigned> proofs{};
    std::vector<std::string> queries;
    std::function<void(common::HttpResult)> response;
    NormalProgressHttp tracked{"http://localhost","test",std::chrono::seconds(1),std::chrono::seconds(3),1,0,
        [this](common::HttpCall c,auto done){queries.push_back(c.body);response=std::move(done);}};
    void configure_services() override {
        config.gateway_id="gateway-new";
        config.lease_validator_secret="test";
        validator.route(common::http::verb::post,"/internal/zone-outbox-leases/validate",
            [this](const auto &req,const auto &) {
                auto proof=boost::json::parse(req.body()).as_object();
                boost::json::object body{{"Outcome",valid.load()?"Valid":"InvalidLease"},
                    {"FencingToken",proof.at("FencingToken")},{"ExpiresUnixMilliseconds",proof.at("ExpiresUnixMilliseconds")}};
                ++proofs;
                return common::response(common::http::status::ok,boost::json::serialize(body),"application/json");
            });
        config.zone_manager_address="http://127.0.0.1:"+std::to_string(validator.start());
    }
    void register_services() override {register_stores(*ports);register_outbox_validation(*ports);}
    NormalProgressHttp &progress_client() override {return tracked;}
    void TearDown() override {ports->stop();validator.stop();validator.wait_for_handlers();}
    void register_pair(Offer &source,bool wait_for_query=true) {
        ports->reliable_queue=[](auto,auto,auto){return 0u;};
        auto s=target(0,0);
        SessionOwnership owned;
        ASSERT_TRUE(stores(*ports).session_owners->try_acquire(s->session_id,config.gateway_id,1,ports->clock.utc(),std::chrono::seconds(30),owned));
        s->ownership_fencing_token=owned.fencing_token;
        auto current=std::make_shared<RemoteProgressConsumer>(*s->remote_progress_consumer);
        current->routing_owner_fencing_token=owned.fencing_token;
        s->remote_progress_consumer=current;
        ASSERT_TRUE(register_recovery_target(*ports,s));
        ASSERT_TRUE(accept_gather_recovery_offer(*ports,zone->peer,source));
        if(wait_for_query) { ASSERT_TRUE(pump_until([&]{return !!response;})); }
    }
    template<class F> bool pump_until(F condition) {
        using namespace std::chrono_literals;
        auto deadline=std::chrono::steady_clock::now()+1500ms;
        while(!condition() && std::chrono::steady_clock::now()<deadline) {
            ports->run(Stage::gather_recovery);
            std::this_thread::sleep_for(1ms);
        }
        return condition();
    }
    void answer(std::string outcome) {
        auto done=std::exchange(response,{});
        ASSERT_TRUE(done);
        done({common::response(common::http::status::ok,boost::json::serialize(boost::json::object{
            {"Outcome",outcome},{"RecordedResponse",nullptr},{"Message",""}}),"application/json"),{},{}});
    }
};
TEST_F(RecoveryGatherControls, RefreshedProofKeepsDefinitiveReadAndRequiresNewClaimBeforeRelease) {
    auto source=offer(0);
    ASSERT_NO_FATAL_FAILURE(register_pair(source));
    ASSERT_EQ(wire.claims.size(),1u);
    auto original=source;
    source.lease_expires_unix_milliseconds+=10000;
    ASSERT_TRUE(accept_gather_recovery_offer(*ports,zone->peer,source));
    EXPECT_FALSE(accept_gather_recovery_offer(*ports,zone->peer,original));
    answer("NotRecorded");
    ASSERT_TRUE(pump_until([&]{return !wire.releases.empty();}));
    ASSERT_EQ(wire.claims.size(),2u);
    EXPECT_EQ(wire.claims.back().lease_expires_unix_milliseconds,source.lease_expires_unix_milliseconds);
    EXPECT_EQ(queries.size(),1u);
    EXPECT_EQ(proofs,3u);
}
class RecoveryGatherUncertain : public RecoveryGatherControls, public testing::WithParamInterface<const char *> {};
TEST_P(RecoveryGatherUncertain, UncertainRecoveryQueryRetriesExactClaimWithoutChangingFrozenBody) {
    auto source=offer(0);
    ASSERT_NO_FATAL_FAILURE(register_pair(source));
    answer(GetParam());
    ASSERT_TRUE(pump_until([&]{return queries.size()==2;}));
    EXPECT_EQ(queries[0],queries[1]);
    EXPECT_EQ(wire.claims.size(),2u);
    EXPECT_TRUE(wire.releases.empty());
    answer("NotRecorded");
    ASSERT_TRUE(pump_until([&]{return !wire.releases.empty();}));
}
INSTANTIATE_TEST_SUITE_P(RecoveryGather,RecoveryGatherUncertain,testing::Values("Busy","Unavailable"));
TEST_F(RecoveryGatherControls, RejectedReleaseProofCannotUsePreviouslyValidatedProof) {
    auto source=offer(0);
    ASSERT_NO_FATAL_FAILURE(register_pair(source));
    valid=false;
    answer("NotRecorded");
    ASSERT_TRUE(pump_until([&]{return proofs.load()>=3;}));
    EXPECT_TRUE(wire.releases.empty());
    EXPECT_EQ(queries.size(),1u);
    valid=true;
    ASSERT_TRUE(pump_until([&]{return !wire.releases.empty();}));
    EXPECT_EQ(wire.claims.size(),1u);
}
TEST_F(RecoveryGatherControls, UnknownOwnerKeepsBoundedTargetInertAndResumesWithOriginalFence) {
    auto source=offer(0);
    ASSERT_NO_FATAL_FAILURE(register_pair(source,false));
    auto &owners=stores(*ports).session_owners;
    auto original=std::exchange(owners,make_in_memory_stores()->session_owners);
    ASSERT_TRUE(pump_until([&]{return proofs.load()==1;}));
    ports->run(Stage::gather_recovery);
    EXPECT_TRUE(queries.empty());
    EXPECT_TRUE(wire.claims.empty());
    EXPECT_EQ(gather_recovery_target_sessions(*ports).size(),1u);
    owners=original;
    ASSERT_TRUE(pump_until([&]{return !!response;}));
    EXPECT_EQ(queries.size(),1u);
    EXPECT_EQ(wire.claims.size(),1u);
    owners=make_in_memory_stores()->session_owners;
    answer("NotRecorded");
    ports->run(Stage::gather_recovery);
    EXPECT_EQ(proofs.load(),1u);
    EXPECT_TRUE(wire.releases.empty());
    owners=std::move(original);
    ASSERT_TRUE(pump_until([&]{return !wire.releases.empty();}));
    EXPECT_EQ(proofs.load(),2u);
    EXPECT_EQ(queries.size(),1u);
}
TEST_F(RecoveryGatherControls, QueuedReleaseRequiresReplayedClaimBeforeReceiptFromReboundZone) {
    auto source=offer(0);
    ASSERT_NO_FATAL_FAILURE(register_pair(source));
    answer("NotRecorded");
    ASSERT_TRUE(pump_until([&]{return !wire.releases.empty();}));
    const auto &r=wire.releases.front();
    netpacket::packets::ZoneGatherPermitReleaseReceipt2Packet receipt{
        r.protocol_version,r.session_id,r.user_id,r.auth_session_id,r.session_epoch,r.consumer_epoch,r.consumer_claim_id,
        r.gateway_instance_id,r.routing_owner_fencing_token,r.placement_id,r.zone_id,r.zone_name,r.zone_generation,
        r.admission_attempt_id,r.admission_purpose,r.transfer_id,r.permit_id,r.command_epoch,r.sequence,r.operation,
        r.command_input_hash,r.frozen_request_byte_count};
    auto next=std::make_shared<ZoneConnection>();
    next->zone_id=zone->zone_id;next->zone_name=zone->zone_name;next->zone_manager_id=zone->zone_manager_id;
    next->zone_generation=zone->zone_generation;next->host_generation=zone->host_generation;
    next->peer={SocketSide::zone,test_peer(2),1};next->connection_attempt=2;next->registration_reference[0]=std::byte{2};
    ports->state.zones.publish_registration({"localhost",12345},next);
    notify_recovered_gather(*ports,*next);
    EXPECT_FALSE(accept_recovered_gather_receipt(*ports,next->peer,receipt));
    ++source.lease_expires_unix_milliseconds;
    source.lease_request_id=std::string(30,'0')+"92";
    ASSERT_TRUE(accept_gather_recovery_offer(*ports,next->peer,source));
    ASSERT_TRUE(pump_until([&]{return wire.claims.size()==2;}));
    EXPECT_EQ(wire.claims.back().lease_request_id,source.lease_request_id);
    EXPECT_EQ(queries.size(),1u);
    EXPECT_FALSE(accept_recovered_gather_receipt(*ports,zone->peer,receipt));
    EXPECT_TRUE(accept_recovered_gather_receipt(*ports,next->peer,receipt));
    EXPECT_FALSE(accept_recovered_gather_receipt(*ports,next->peer,receipt));
}
class RecoveryGatherDefinitive : public RecoveryGatherControls, public testing::WithParamInterface<const char *> {};
TEST_P(RecoveryGatherDefinitive, RejectionStopsControlLeaseAndQueryRetries) {
    auto source=offer(0);
    ASSERT_NO_FATAL_FAILURE(register_pair(source));
    if(std::string_view(GetParam())=="CorruptRecorded") {
        auto done=std::exchange(response,{});ASSERT_TRUE(done);
        done({common::response(common::http::status::ok,R"({"Outcome":"Recorded","RecordedResponse":{"Outcome":"Ok","Recorded":false},"Message":""})","application/json"),{},{}});
    } else answer(GetParam());
    auto until=std::chrono::steady_clock::now()+std::chrono::milliseconds(250);
    do {
        ports->run(Stage::gather_recovery);
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    } while(std::chrono::steady_clock::now()<until);
    EXPECT_EQ(queries.size(),1u);
    EXPECT_EQ(proofs.load(),1u);
    EXPECT_EQ(wire.claims.size(),1u);
    EXPECT_TRUE(wire.releases.empty());
}
INSTANTIATE_TEST_SUITE_P(RecoveryGather,RecoveryGatherDefinitive,testing::Values(
    "SessionExpired","ConsumerSuperseded","InvalidPlacement","IdempotencyConflict","InvalidInput","InvalidResponse","CorruptRecorded"),
    [](const auto &case_info){return std::string(case_info.param);});
}
}

namespace seamless::gateway {
namespace {
class RecoveryOrdinaryGather : public RecoveryGatherPair {
protected:
    using Request=netpacket::packets::ZoneGatherPermitRequest2Packet;
    using Grant=netpacket::packets::ZoneGatherPermitGrant2Packet;
    using Receipt=netpacket::packets::ZoneGatherPermitReleaseReceipt2Packet;
    struct ManualClock : Clock {
        std::chrono::steady_clock::time_point now{};
        std::chrono::steady_clock::time_point monotonic() const override {return now;}
        common::AuthTime utc() const override {return {};}
    } clock;
    std::vector<Request> requests;
    std::vector<netpacket::packets::ProgressTerminalPacket> terminals;
    std::vector<std::string> posted;
    std::weak_ptr<void> fence;
    std::function<void(common::HttpResult)> finish;
    NormalProgressHttp client{"http://localhost","test",std::chrono::seconds(1),std::chrono::seconds(3),1,0,
        [this](auto call,auto complete){posted.push_back(call.body);finish=std::move(complete);}};
    ActiveAdmissionSnapshot admission;
    gameshared::NormalProgressCommand command;
    bool current=true;
    void SetUp() override {
        config.max_placements=config.max_zones=1;
        ports=std::make_unique<Ports>(wire,config,&clock);
        register_stores(*ports);register_recovery(*ports);
        create_gather_permits(*ports,client,[&](const auto &,auto,auto,auto,auto &){
            auto token=std::make_shared<int>(1);fence=token;return token;
        },[&](const auto &,const auto &token){return current && token==fence.lock();});
        ports->start();
        wire.decoder.subscribe<Request>([&](const auto &r){requests.push_back(r);});
        wire.decoder.subscribe<netpacket::packets::ProgressTerminalPacket>([&](const auto &t){terminals.push_back(t);});
        ports->peer_is_connected=[](auto){return true;};
        ports->reliable_queue=[](auto,auto,auto){return 0u;};
        zone=std::make_shared<ZoneConnection>();
        zone->peer={SocketSide::zone,test_peer(1),1};zone->zone_id=1;zone->zone_manager_id=id(600);zone->zone_name="zone";
        zone->zone_generation=1;zone->connection_attempt=1;zone->host_generation=ports->state.generation;
        zone->registration_reference[0]=std::byte{1};ports->state.zones.publish_registration({"localhost",12345},zone);
        auto s=target(0,0);
        s->client_peer={SocketSide::client,test_peer(1),1};s->zone_peer=zone->peer;
        ASSERT_NE(ports->state.sessions.insert(*s),nullptr);
        const auto &c=*s->remote_progress_consumer;
        admission={s->session_id,c.user_id,c.auth_session_id,c.session_epoch,c.consumer_epoch,c.consumer_claim_id,
            c.gateway_instance_id,c.routing_owner_fencing_token,id(13),zone->zone_manager_id,zone->zone_name,1,id(15),"Initial","",zone->peer};
        ports->current_active_admission=[&](const auto &,const auto &) {
            return std::make_shared<const ActiveAdmissionSnapshot>(admission);
        };
        command.command_epoch=3;command.sequence=9;command.operation="Gather";command.gather_node_id="node";
        ASSERT_EQ(begin_gather_permit(*ports,admission,command,0),GatherPermitBeginResult::started);
        tick();ASSERT_EQ(requests.size(),1u);ASSERT_TRUE(posted.empty());
    }
    void TearDown() override {ports->stop();dispose_progress_gather_permits(*ports);}
    void tick(){ports->run(Stage::gather_permit);}
    template<class Packet> Packet control() {
        const auto &r=requests.front();
        return {r.protocol_version,r.session_id,r.user_id,r.auth_session_id,r.session_epoch,r.consumer_epoch,
            r.consumer_claim_id,r.gateway_instance_id,r.routing_owner_fencing_token,r.placement_id,r.zone_id,r.zone_name,
            r.zone_generation,r.admission_attempt_id,r.admission_purpose,r.transfer_id,r.permit_id,r.command_epoch,
            r.sequence,r.operation,r.command_input_hash,r.frozen_request_byte_count};
    }
    template<class Packet> void receive(const Packet &packet) {
        netpacket::NetDataWriter bytes;write_packet_or_throw(bytes,packet);
        EXPECT_EQ(ports->receive({zone->peer,1,lnl::DeliveryMethod::reliable_ordered},bytes.bytes()),netpacket::ReadResult::ok);
    }
    void answer(std::string outcome) {
        auto complete=std::exchange(finish,{});ASSERT_TRUE(complete);
        complete({common::response(common::http::status::ok,boost::json::serialize(boost::json::object{
            {"Outcome",outcome},{"CommandEpoch",3},{"NextSequence",9},{"ProgressRevision",0}}),"application/json"),{},{}});
    }
};
TEST_F(RecoveryOrdinaryGather, RefreshBusyRetryRequiresTheExactLiveGrantBeforeFrozenHttp) {
    auto grant=control<Grant>();
    std::vector<std::function<void(Grant &)>> substitutions{
        [](auto &v){v.protocol_version=3;},[](auto &v){v.session_id=id(999);},[](auto &v){v.user_id+="x";},
        [](auto &v){v.auth_session_id=id(999);},[](auto &v){++v.session_epoch;},[](auto &v){++v.consumer_epoch;},
        [](auto &v){v.consumer_claim_id=id(999);},[](auto &v){v.gateway_instance_id+="x";},
        [](auto &v){++v.routing_owner_fencing_token;},[](auto &v){v.placement_id=id(999);},[](auto &v){v.zone_id=id(999);},
        [](auto &v){v.zone_name+="x";},[](auto &v){++v.zone_generation;},[](auto &v){v.admission_attempt_id=id(999);},
        [](auto &v){v.admission_purpose="Transfer";},[](auto &v){v.transfer_id=id(999);},[](auto &v){v.permit_id=id(999);},
        [](auto &v){++v.command_epoch;},[](auto &v){++v.sequence;},[](auto &v){v.operation="UseItem";},
        [](auto &v){v.command_input_hash=std::string(64,'A');},[](auto &v){++v.frozen_request_byte_count;}
    };
    for(std::size_t i=0;i<substitutions.size();++i) {
        SCOPED_TRACE(i);
        auto wrong=grant;substitutions[i](wrong);receive(wrong);EXPECT_TRUE(posted.empty());
    }
    current=false;receive(grant);EXPECT_TRUE(posted.empty());
    current=true;receive(grant);receive(grant);
    ASSERT_EQ(posted.size(),1u);
    EXPECT_EQ(posted.front().size(),static_cast<std::size_t>(grant.frozen_request_byte_count));
}
TEST_F(RecoveryOrdinaryGather, UnavailableRetriesFrozenBytesAndReleaseReceiptRetainsSlotUntilTerminal) {
    using namespace std::chrono_literals;
    receive(control<Grant>());ASSERT_EQ(posted.size(),1u);
    answer("Unavailable");tick();clock.now+=200ms-1ns;tick();EXPECT_EQ(posted.size(),1u);
    clock.now+=1ns;tick();ASSERT_EQ(posted.size(),2u);EXPECT_EQ(posted.front(),posted.back());
    answer("InvalidInput");tick();tick();ASSERT_EQ(wire.releases.size(),1u);
    auto receipt=control<Receipt>();auto wrong=receipt;++wrong.frozen_request_byte_count;
    receive(wrong);clock.now+=100ms-1ns;tick();EXPECT_EQ(wire.releases.size(),1u);
    clock.now+=1ns;tick();EXPECT_EQ(wire.releases.size(),2u);
    receive(receipt);clock.now+=2s;tick();EXPECT_EQ(wire.releases.size(),2u);
    EXPECT_FALSE(fence.expired());EXPECT_TRUE(terminals.empty());
    EXPECT_EQ(begin_gather_permit(*ports,admission,command,0),GatherPermitBeginResult::coalesced);
    drain_gather_projection_candidates(*ports);
    ASSERT_EQ(terminals.size(),1u);EXPECT_EQ(terminals.front().outcome,"InvalidInput");
    EXPECT_TRUE(fence.expired());
}
TEST_F(RecoveryOrdinaryGather, StaleReplacementReplayUsesNewestConsumerAndProjectsItsLiveRevision) {
    auto *session=ports->state.sessions.find_by_id(admission.session_id);
    ASSERT_NE(session,nullptr);
    auto replace=[&](std::int64_t epoch) {
        auto consumer=std::make_shared<RemoteProgressConsumer>(*session->remote_progress_consumer);
        consumer->consumer_epoch=epoch;consumer->consumer_claim_id=id(static_cast<int>(200+epoch));
        session->remote_progress_consumer=consumer;
        admission.consumer_epoch=epoch;admission.consumer_claim_id=consumer->consumer_claim_id;
        ports->run(Stage::gather_authority);
    };
    auto not_recorded=[&] {
        auto done=std::exchange(finish,{});ASSERT_TRUE(done);
        done({common::response(common::http::status::ok,R"({"Outcome":"NotRecorded","RecordedResponse":null,"Message":""})","application/json"),{},{}});
    };
    auto original=admission.consumer_epoch;
    replace(original+1);ASSERT_EQ(posted.size(),1u);
    replace(original+2);ASSERT_EQ(posted.size(),1u);
    not_recorded();tick();ASSERT_EQ(posted.size(),2u);EXPECT_TRUE(wire.releases.empty());
    auto query=boost::json::parse(posted.back()).as_object();
    EXPECT_EQ(query.at("CurrentConsumerEpoch").as_int64(),original+2);
    EXPECT_EQ(query.at("OriginalConsumerEpoch").as_int64(),original);
    EXPECT_EQ(std::string(query.at("CurrentConsumerClaimId").as_string()),admission.consumer_claim_id);
    not_recorded();tick();tick();ASSERT_EQ(wire.releases.size(),1u);
    EXPECT_EQ(wire.releases.front().consumer_epoch,original);
    receive(control<Receipt>());
    auto snapshot=std::make_shared<PlayerSnapshot>();snapshot->fields["ProgressRevision"]=37;
    session->remote_progress_snapshot=snapshot;
    drain_gather_projection_candidates(*ports);
    ASSERT_EQ(terminals.size(),1u);
    EXPECT_EQ(terminals.front().outcome,"ConsumerSuperseded");
    EXPECT_EQ(terminals.front().progress_revision,37);
    EXPECT_EQ(terminals.front().next_sequence,command.sequence);
    EXPECT_TRUE(fence.expired());
}
}
}
