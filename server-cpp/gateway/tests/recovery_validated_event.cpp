#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/recovery_completed_event.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/common/crypto.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
TEST(RecoveryEvent, TransferVisitProofExpiresOnReturnAndRejectsMixedEchoes) {
    using namespace std::chrono_literals;
    struct Sink : SendPort {
        bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override {return false;}
        void flush() override {}
    } sink;
    Options options; options.max_zones=options.max_placements=1;
    Ports p(sink,options);
    NormalProgressHttp http("http://localhost","secret",1s,3s,1,0,[](auto,auto){ADD_FAILURE();});
    create_gather_permits(p,http,{});
    p.state.generation=1;
    p.peer_is_connected=[](PeerKey){return true;};
    auto zone=std::make_shared<ZoneConnection>();
    zone->zone_id=1;zone->zone_name="forest";zone->zone_manager_id="zone";
    zone->zone_generation=3;zone->host_generation=1;zone->connection_attempt=1;zone->registration_reference[0]=std::byte{1};
    zone->peer={SocketSide::zone,test_peer(3),1};
    p.state.zones.publish_registration({"localhost",1234},zone);
    CompletedZoneEvent c;
    c.registration=zone;c.current=[] {return true;};
    auto &env=c.envelope;
    env.kind=gameshared::ZoneProgressEventKind::zone_visited;
    env.transfer_id=env.event_id="00000000-0000-0000-0000-000000000015";
    env.user_id="alice";env.session_epoch=1;env.event_sequence=1;
    env.placement_id="00000000-0000-0000-0000-000000000013";env.zone_id="zone";
    auto &req=c.request;
    req.attempt_id="00000000-0000-0000-0000-000000000011";req.placement_id=env.placement_id;
    req.zone_id=env.zone_id;req.user_id=env.user_id;req.session_epoch=1;req.mode="Active";req.runtime_generation=3;
    req.fencing_token=4;req.expires_unix_milliseconds=253402300799999;
    auto bytes=gameshared::encode_zone_progress_event(env);
    ASSERT_TRUE(bytes);
    req.saved_bytes.assign(bytes->begin(),bytes->end());
    auto &ack=c.ack;
    ack.protocol_version=2;ack.attempt_id=req.attempt_id;ack.runtime_generation=3;ack.fencing_token=4;
    ack.placement_id=env.placement_id;ack.event_id=env.event_id;ack.event_sequence=1;
    ack.event_kind="ZoneVisited";ack.saved_bytes_sha256=c.hash=saved_event_sha256(*bytes).value();
    ack.recorded=true;ack.outcome="PlacementInactive";
    c.response_json=R"({"Outcome":"PlacementInactive","Recorded":true,"EventId":"00000000-0000-0000-0000-000000000015","ProgressRevision":0,"ChangedDomains":[],"Player":null,"Message":""})";
    ActiveAdmissionSnapshot a;
    a.user_id=env.user_id;a.session_epoch=1;a.placement_id=env.placement_id;a.zone_id="zone";a.zone_name="forest";
    a.zone_generation=3;a.session_id="session";a.admission_purpose="Transfer";a.transfer_id=env.transfer_id;
    auto &ledger=*admission_ledger(p);
    ledger.commits.set("session",std::make_shared<CommitObligation>(CommitObligation{a,false,{}}));
    std::optional<ValidatedEventCompletion> retained;
    auto accept=[&](const ValidatedEventCompletion &value) {
        EXPECT_TRUE(value.current());EXPECT_EQ(value.destination.zone_peer,zone->peer);
        EXPECT_EQ(value.envelope,env);EXPECT_EQ(value.saved_bytes_sha256,c.hash);
        retained.emplace(value);return true;
    };
    EXPECT_TRUE(try_validate_completed_transfer_event(p,c,accept));
    ASSERT_TRUE(retained);EXPECT_FALSE(retained->current());
    ++ack.fencing_token;
    EXPECT_FALSE(try_validate_completed_transfer_event(p,c,accept));
    --ack.fencing_token;
    EXPECT_TRUE(try_validate_completed_transfer_event(p,c,[&](const auto &value) {
        retained.emplace(value);value.dispose();return !retained->current();
    }));
}
}
