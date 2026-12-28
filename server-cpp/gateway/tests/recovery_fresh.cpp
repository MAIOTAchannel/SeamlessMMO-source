#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/fresh_retirement.hpp>
#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress_http.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
TEST(RecoveryFresh, ReceiptReplayPreservesSuccessorAndCannotReopenAppliedRetirement) {
    auto phase=FreshDrainPhase::awaiting_receipt;
    bool confirm=false;
    ASSERT_TRUE(accept_fresh_retirement_receipt(phase,false,confirm));
    EXPECT_EQ(phase,FreshDrainPhase::retired);
    EXPECT_TRUE(confirm);
    for(auto successor:{FreshDrainPhase::registering,FreshDrainPhase::registered}) {
        phase=successor;
        confirm=false;
        EXPECT_TRUE(accept_fresh_retirement_receipt(phase,false,confirm));
        EXPECT_EQ(phase,successor);
        EXPECT_TRUE(confirm);
        EXPECT_TRUE(accept_fresh_retirement_receipt(phase,true,confirm));
        EXPECT_EQ(phase,successor);
        EXPECT_FALSE(confirm);
    }
    phase=FreshDrainPhase::recovery;
    EXPECT_FALSE(accept_fresh_retirement_receipt(phase,false,confirm));
    EXPECT_EQ(phase,FreshDrainPhase::recovery);
    EXPECT_FALSE(confirm);
}

TEST(RecoveryFresh, SameAuthAndTransferSourcesFailClosed) {
    struct Sink : SendPort {
        bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override {return true;}
        void flush() override {}
    } sink;
    Options options;
    options.max_placements=options.max_zones=1;
    Ports ports(sink,options);
    using namespace std::chrono_literals;
    NormalProgressHttp http("http://localhost","test",1s,3s,1,0,[](auto,auto){ADD_FAILURE();});
    create_gather_permits(ports,http,{});
    register_fresh_drains(ports);
    ports.start();
    const PeerKey zone{SocketSide::zone,test_peer(1),1};
    ActiveAdmissionSnapshot source{"old-session","alice","00000000-0000-0000-0000-000000000011",2,3,
        "00000000-0000-0000-0000-000000000013","gateway-a",7,"00000000-0000-0000-0000-000000000016",
        "00000000-0000-0000-0000-000000000014","forest",9,"00000000-0000-0000-0000-000000000015","Initial","",zone};
    ReplacementAuthority authority{source.zone_id,source.zone_name,source.zone_generation,zone};
    FreshAuthIncoming incoming{"alice",source.auth_session_id,"Alice",0,"",{SocketSide::client,test_peer(2),1}};
    EXPECT_FALSE(try_begin(ports,source,authority,incoming));
    incoming.auth_session_id="00000000-0000-0000-0000-000000000012";
    source.admission_purpose="Transfer";
    source.transfer_id="x";
    EXPECT_FALSE(try_begin(ports,source,authority,incoming));
    source.admission_purpose="Initial";
    source.transfer_id.clear();
    EXPECT_TRUE(try_begin(ports,source,authority,incoming));
    EXPECT_TRUE(has_active(ports,"alice"));
    EXPECT_FALSE(try_begin(ports,source,authority,incoming));
    EXPECT_FALSE(try_reauthenticate(ports,incoming));
    ports.stop();
    EXPECT_FALSE(has_active(ports,"alice"));
}
}

namespace seamless::gateway {
TEST(RecoveryAdmission, CurrentActiveAdmissionRequiresUniqueLiveRegistrationAndConsumer) {
    struct Sink : SendPort {
        bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override {return true;}
        void flush() override {}
    } sink;
    Options opt; opt.max_zones=1;opt.max_placements=2;
    Ports p(sink,opt);
    using namespace std::chrono_literals;
    NormalProgressHttp http("http://localhost","test",1s,3s,1,0,[](auto,auto){ADD_FAILURE();});
    create_gather_permits(p,http,{});
    register_admissions(p);
    p.state.generation=5;
    p.peer_is_connected=[](PeerKey){return true;};
    auto z=std::make_shared<ZoneConnection>();
    z->zone_manager_id="zone-id";z->zone_name="forest";z->zone_generation=7;z->zone_id=2;
    z->host_generation=5;z->connection_attempt=1;z->registration_reference[0]=std::byte{1};
    z->peer={SocketSide::zone,test_peer(2),4};
    p.state.zones.publish_registration({"localhost",1234},z);
    GatewaySession s;
    s.user_id="Alice";s.session_id="session";s.zone_peer=z->peer;
    auto consumer=std::make_shared<RemoteProgressConsumer>(RemoteProgressConsumer{"Alice","auth",2,3,"claim","gw",4});
    s.remote_progress_consumer=consumer;
    ActiveAdmissionSnapshot a{"session","Alice","auth",2,3,"claim","gw",4,"placement","zone-id","forest",7,
        "attempt","Initial","",z->peer};
    auto &rows=admission_ledger(p)->active;
    rows.set(a);
    auto original=p.current_active_admission(s,*z);
    ASSERT_TRUE(original);
    EXPECT_EQ(original,rows.get(a.placement_id));
    EXPECT_EQ(original->zone_peer,z->peer);
    auto second=a;second.placement_id="other";
    rows.set(second);
    EXPECT_FALSE(p.current_active_admission(s,*z));
    second.session_id="other-session";
    rows.set(second);
    EXPECT_EQ(p.current_active_admission(s,*z),original);
    rows.erase(second.placement_id);
    auto detached=a;detached.zone_peer.incarnation++;
    rows.set(detached);
    auto rebound=p.current_active_admission(s,*z);
    ASSERT_TRUE(rebound);
    EXPECT_EQ(rebound->zone_peer,z->peer);
    EXPECT_EQ(rows.get(a.placement_id)->zone_peer,detached.zone_peer);
    rows.set(a);
    EXPECT_NE(p.current_active_admission(s,*z),original);
    ++consumer->consumer_epoch;
    EXPECT_FALSE(p.current_active_admission(s,*z));
    --consumer->consumer_epoch;
    z->registration_is_current=false;
    EXPECT_FALSE(p.current_active_admission(s,*z));
    z->registration_is_current=true;
    rows.erase(a.placement_id);
    EXPECT_FALSE(p.current_active_admission(s,*z));
}
}

#include <seamless/gateway/recovery_replacement_diagnostics.hpp>
namespace seamless::gateway {
TEST(RecoveryReplacement, StallWarningIsBoundedPerPhaseAndRearmsOnlyAfterPhaseChanges) {
    using namespace std::chrono_literals;
    using Phase=NormalRetirementPhase;
    ReplacementStallDiagnostic diagnostic;
    auto start=common::AuthTime{};
    EXPECT_FALSE(diagnostic.should_emit(Phase::draining,start));
    EXPECT_FALSE(diagnostic.should_emit(Phase::draining,start+9999ms));
    EXPECT_TRUE(diagnostic.should_emit(Phase::draining,start+10s));
    EXPECT_FALSE(diagnostic.should_emit(Phase::draining,start+1min));
    auto transitioned=start+2min;
    EXPECT_FALSE(diagnostic.should_emit(Phase::ready,transitioned));
    EXPECT_TRUE(diagnostic.should_emit(Phase::ready,transitioned+10s));
}
}
