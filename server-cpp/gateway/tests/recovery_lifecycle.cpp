#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <gtest/gtest.h>
#include <seamless/gateway/recovery_lifecycle.hpp>
#include <seamless/gateway/recovery_completed_event.hpp>
#include <seamless/gateway/recovery_offer_diagnostics.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/common/crypto.hpp>
#include <iomanip>
#include <mutex>
#include <sstream>
namespace seamless::gateway {
namespace {
using namespace gameshared;
std::string lifecycle_test_id(unsigned n,bool compact=false) {
    std::ostringstream value;
    value<<std::hex<<std::setw(8)<<std::setfill('0')<<n<<(compact?"000000000000000000000000":"-0000-0000-0000-000000000000");
    return value.str();
}
template<class Packet=netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet> Packet hello_for(std::string manager,std::int64_t expires,unsigned auth_id=1) {
    ZoneLifecycleAuthorityRecord record;
    record.generation=1;record.role=ZoneLifecycleAuthorityRole::main;record.phase=ZoneLifecycleAuthorityPhase::active;
    record.permit_phase=ZoneLifecyclePermitPhase::none;record.operation_intent=ZoneLifecycleOperationIntent::none;
    record.recovery_action=ZoneLifecycleRecoveryAction::none;
    auto &s=record.original_c2;
    s={2,"auth-v3:"+lifecycle_test_id(auth_id),"alice",lifecycle_test_id(auth_id),1,1,lifecycle_test_id(2),"gateway-original",1,
        lifecycle_test_id(3),manager,"forest",1,lifecycle_test_id(5),"Initial",""};
    ZoneLifecyclePlacementIdentity identity{manager,1,"alice",1,s.placement_id};
    record.original_lease={identity,ZoneLifecycleLeaseMode::active,1};
    record.outbox={identity,ZoneLifecycleOutboxSealState::open,0,0,-1};
    if constexpr (requires(Packet p){p.recovery_id;}) {record.generation=2;record.correlations.recovery_id=lifecycle_test_id(6);}
    const auto bytes=ZoneLifecycleAuthorityCodec::encode(record).value();
    Packet h;
    if constexpr (requires {h.recovery_id;}) {h.recovery_id=record.correlations.recovery_id;h.owner_binding_revision=1;
        h.zone_registration_reference="00000001-0000-0000-0000-000000000000";h.zone_connection_attempt=2;h.gateway_host_generation=1;
        h.gateway_instance_id="gateway-original";h.routing_owner_fencing_token=1;}
    h.protocol_version=2;h.bootstrap_attempt_id=lifecycle_test_id(11);h.proof_revision=1;
    h.original_authority_key=lifecycle_original_authority_key(s).value();h.original_authority_sha256=lifecycle_original_authority_hash(s).value();
    h.zone_id=manager;h.zone_name=s.zone_name;h.zone_generation=1;
    h.recovery_lease_holder_id=lifecycle_test_id(9,true);h.recovery_lease_request_id=lifecycle_test_id(10,true);
    h.recovery_lease_zone_id=manager;h.recovery_lease_runtime_generation=1;h.recovery_lease_user_id="alice";h.recovery_lease_session_epoch=1;
    h.recovery_lease_placement_id=s.placement_id;h.recovery_lease_mode="Recovery";h.recovery_lease_fencing_token=11;
    h.recovery_lease_expires_unix_milliseconds=expires;h.current_authority_generation=record.generation;
    h.current_authority_sha256=saved_event_sha256(bytes).value();h.current_authority_base64=common::base64_encode(bytes);
    h.outbox_zone_id=manager;h.outbox_runtime_generation=1;h.outbox_user_id="alice";h.outbox_session_epoch=1;
    h.outbox_placement_id=s.placement_id;h.outbox_seal_state=static_cast<int>(record.outbox.seal_state);h.outbox_final_sequence=-1;
    return h;
}
TEST(RecoveryLifecycle, ConfirmedSwitchMatchesExactActiveOrNeverOpenedDestination) {
    const auto hello=hello_for(lifecycle_test_id(4),10000);
    auto source=ZoneLifecycleAuthorityCodec::decode(*common::base64_decode(hello.current_authority_base64)).value();
    auto destination=source;
    auto& dst=destination.original_c2;
    dst.placement_id=lifecycle_test_id(20);
    dst.zone_id=lifecycle_test_id(21);
    dst.zone_name="town";
    dst.admission_attempt_id=lifecycle_test_id(22);
    dst.transfer_id=lifecycle_test_id(23);
    dst.admission_purpose="Transfer";
    const ZoneLifecyclePlacementIdentity destination_identity{dst.zone_id,dst.zone_generation,dst.user_id,dst.session_epoch,dst.placement_id};
    destination.original_lease.identity=destination_identity;
    destination.outbox.identity=destination_identity;
    destination.generation=4;
    source.generation=12;
    ZoneTransferHandoff handoff;
    handoff.source=source.original_c2;
    handoff.destination=dst;
    handoff.transfer_id=dst.transfer_id;
    handoff.handoff_id=lifecycle_test_id(24);
    source.handoff=ZoneLifecycleSignedHandoff{handoff_bytes(handoff).value(),std::string(64,'a')};
    source.phase=ZoneLifecycleAuthorityPhase::confirmed;
    source.operation_intent=ZoneLifecycleOperationIntent::switch_;
    source.outbox.seal_state=ZoneLifecycleOutboxSealState::sealed;
    source.outbox.final_sequence=0;
    source.correlations={lifecycle_test_id(25),lifecycle_test_id(26),handoff.transfer_id,handoff.handoff_id,source.handoff->payload_hash().value()};
    source.receipt=ZoneLifecycleRetirementReceipt{source.correlations.retirement_id,ZoneLifecycleReceiptReason::switch_,0,lifecycle_test_id(27)};
    destination.correlations.recovery_id=lifecycle_test_id(28);
    ASSERT_TRUE(ZoneLifecycleAuthorityCodec::encode(source));
    ASSERT_TRUE(ZoneLifecycleAuthorityCodec::encode(destination));
    EXPECT_TRUE(is_recovering_switch_destination(source,destination));
    auto different=destination;
    ++different.original_c2.session_epoch;
    EXPECT_FALSE(is_recovering_switch_destination(source,different));
    different=destination;
    different.original_c2.admission_attempt_id=lifecycle_test_id(32);
    EXPECT_FALSE(is_recovering_switch_destination(source,different));
    different=destination;
    different.correlations.recovery_id=source.correlations.recovery_id;
    EXPECT_FALSE(is_recovering_switch_destination(source,different));
    destination.role=ZoneLifecycleAuthorityRole::transfer_prepared;
    destination.phase=ZoneLifecycleAuthorityPhase::ready_authorized;
    destination.outbox.seal_state=ZoneLifecycleOutboxSealState::never_opened;
    destination.correlations={"","",handoff.transfer_id,handoff.handoff_id,source.handoff->payload_hash().value()};
    destination.handoff=source.handoff;
    ASSERT_TRUE(ZoneLifecycleAuthorityCodec::encode(destination));
    EXPECT_TRUE(is_recovering_switch_destination(source,destination));
    destination.outbox.last_issued_sequence=1;
    EXPECT_FALSE(is_recovering_switch_destination(source,destination));
    destination.outbox.last_issued_sequence=0;
    destination.handoff->mac=std::string(64,'b');
    EXPECT_FALSE(is_recovering_switch_destination(source,destination));
}
TEST(CompletedInitialClose, MatchesOnlyTheCapturedSourceAndRecoveryRegistration) {
    const auto hello = hello_for(lifecycle_test_id(24), 10000);
    const auto bytes = common::base64_decode(hello.current_authority_base64);
    ASSERT_TRUE(bytes);
    const auto source = ZoneLifecycleAuthorityCodec::decode(*bytes);
    ASSERT_TRUE(source);
    const auto old = source->original_c2;
    auto zone = std::make_shared<ZoneConnection>();
    zone->zone_generation = old.zone_generation + 1;
    LifecyclePrepared prepared;
    prepared.zone = zone;
    prepared.owner_fence = old.routing_owner_fencing_token;
    auto &r = prepared.authority;
    r = *source;
    r.phase = ZoneLifecycleAuthorityPhase::confirmed;
    r.operation_intent = ZoneLifecycleOperationIntent::close;
    r.receipt.emplace();
    r.receipt->reason = ZoneLifecycleReceiptReason::close;
    const auto hash = *lifecycle_original_authority_hash(old);
    const auto proof = CompletedInitialClose::from_verified(prepared, hash);
    ASSERT_TRUE(proof);
    EXPECT_TRUE(proof->matches(hash, *zone));
    auto changed = old;
    ++changed.consumer_epoch;
    EXPECT_FALSE(proof->matches(*lifecycle_original_authority_hash(changed), *zone));
    changed = old;
    ++changed.routing_owner_fencing_token;
    EXPECT_FALSE(proof->matches(*lifecycle_original_authority_hash(changed), *zone));
    ZoneConnection replacement;
    replacement.zone_generation = zone->zone_generation;
    EXPECT_FALSE(proof->matches(hash, replacement));
    ++zone->zone_generation;
    EXPECT_FALSE(proof->matches(hash, *zone));
    zone->zone_generation = old.zone_generation;
    EXPECT_FALSE(CompletedInitialClose::from_verified(prepared, hash));
    ++zone->zone_generation;
    ++prepared.owner_fence;
    EXPECT_FALSE(CompletedInitialClose::from_verified(prepared, hash));
    --prepared.owner_fence;
    r.phase = ZoneLifecycleAuthorityPhase::active;
    EXPECT_FALSE(CompletedInitialClose::from_verified(prepared, hash));
    r.phase = ZoneLifecycleAuthorityPhase::confirmed;
    r.correlations.transfer_id = lifecycle_test_id(55);
    EXPECT_FALSE(CompletedInitialClose::from_verified(prepared, hash));
    r.correlations.transfer_id.clear();
    r.permit_phase = ZoneLifecyclePermitPhase::granted;
    EXPECT_FALSE(CompletedInitialClose::from_verified(prepared, hash));
}

TEST(RecoveryLifecycle, ExactHelloAcquiresFencedRoutingOwnerAndForeignLineageIsRejected) {
    struct Sink:SendPort {
        bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override {return true;}
        void flush() override {}
    } sink;
    Options config;config.gateway_id="gateway-lifecycle-host";
    Ports p(sink,config);
    register_stores(p);p.start();
    auto z=std::make_shared<ZoneConnection>();
    z->zone_manager_id=lifecycle_test_id(4);z->zone_name="forest";z->zone_id=2;z->zone_generation=1;
    z->peer={SocketSide::zone,test_peer(3),4};z->registration_reference[0]=std::byte{1};
    z->host_generation=static_cast<std::int64_t>(p.state.generation);z->connection_attempt=1;
    p.peer_is_connected=[](PeerKey){return true;};
    p.state.zones.publish_registration({"localhost",12345},z);
    auto expires=std::chrono::floor<std::chrono::milliseconds>(p.clock.utc()+std::chrono::minutes(5)).time_since_epoch().count();
    EXPECT_FALSE(verify_recovery_hello(p,z->peer,hello_for(lifecycle_test_id(24),expires)));
    auto packet=hello_for(z->zone_manager_id,expires);
    auto verified=verify_recovery_hello(p,z->peer,packet);
    ASSERT_TRUE(verified);
    EXPECT_GT(verified->owner_fence,0);
    auto owner=stores(p).session_owners->lookup(lifecycle_test_id(1),config.gateway_id,p.clock.utc());
    EXPECT_EQ(owner.status,SessionOwnershipStatus::owned_by_self);
    EXPECT_EQ(owner.ownership.fencing_token,verified->owner_fence);
    EXPECT_EQ(owner.ownership.zone_id,z->zone_id);
    EXPECT_TRUE(lifecycle_owner_current(p,*verified));
    p.stop();
}
}
}

#include <seamless/gateway/recovery_lifecycle_operation.hpp>
namespace seamless::gateway {
TEST(RecoveryLifecycle, SwitchCompletionValidatesBothLeasesBeforeAndAfterProgress) {
    using namespace std::chrono_literals;
    OutboxLeaseProof source,destination;
    source.placement_id="source";
    destination.placement_id="destination";
    LifecycleOperation op(LifecycleRoute::complete,{},source,destination);
    bool source_live=true,destination_live=false;
    unsigned submissions=0,source_checks=0,destination_checks=0;
    auto validate=[&](const OutboxLeaseProof& proof) {
        std::promise<bool> result;
        if(proof.placement_id=="source") { ++source_checks;result.set_value(source_live); }
        else { EXPECT_EQ(proof.placement_id,"destination");++destination_checks;result.set_value(destination_live); }
        return result.get_future();
    };
    auto submit=[&](LifecycleRoute,const boost::json::object&) {
        ++submissions;
        std::promise<LifecycleHttpReply> reply;
        reply.set_value({"Completed",{}});
        return reply.get_future();
    };
    auto advance=[&](auto delay){return op.advance(common::AuthTime{}+delay,[]{return true;},validate,submit);};
    EXPECT_FALSE(advance(0ms));
    EXPECT_EQ(submissions,0u);
    destination_live=true;
    EXPECT_FALSE(advance(100ms));
    EXPECT_EQ(submissions,1u);
    source_live=false;
    EXPECT_FALSE(advance(101ms));
    source_live=true;
    destination_live=false;
    EXPECT_FALSE(advance(201ms));
    destination_live=true;
    auto result=advance(401ms);
    ASSERT_TRUE(result);
    EXPECT_EQ(result->outcome,"Completed");
    EXPECT_EQ(submissions,1u);
    EXPECT_EQ(source_checks,5u);
    EXPECT_EQ(destination_checks,5u);
}
TEST(RecoveryLifecycle, RejectedPostValidationRetainsResultAndDoesNotRepeatProgress) {
    using namespace std::chrono_literals;
    LifecycleOperation op(LifecycleRoute::lookup, {{"ProtocolVersion",2}}, {});
    int validations=0, submissions=0;
    auto validate=[&](const OutboxLeaseProof &) {
        std::promise<bool> result;
        result.set_value(++validations != 2);
        return result.get_future();
    };
    auto submit=[&](LifecycleRoute route,const boost::json::object &body) {
        EXPECT_EQ(route,LifecycleRoute::lookup);
        EXPECT_EQ(body.at("ProtocolVersion").as_int64(),2);
        ++submissions;
        std::promise<LifecycleHttpReply> result;
        result.set_value({"Ok",{{"SidecarGeneration",7}}});
        return result.get_future();
    };
    bool current=true;
    auto start=common::AuthTime{};
    auto advance=[&](auto delay){return op.advance(start+delay,[&]{return current;},validate,submit);};
    EXPECT_FALSE(advance(0ms));
    EXPECT_EQ(submissions,1);
    EXPECT_FALSE(advance(0ms));
    EXPECT_FALSE(advance(99ms));
    EXPECT_EQ(validations,2);
    current=false;
    EXPECT_FALSE(advance(100ms));
    current=true;
    EXPECT_FALSE(advance(299ms));
    auto result=advance(300ms);
    ASSERT_TRUE(result);
    EXPECT_EQ(result->data.at("SidecarGeneration").as_int64(),7);
    EXPECT_EQ(submissions,1);
    EXPECT_EQ(validations,3);
    EXPECT_FALSE(advance(1s));
}
}

#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/progress_http.hpp>
namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
using HelloPacket=netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet;
using OwnerReply=netpacket::packets::ZoneLifecycleRecoveryOwnerBindingReply2Packet;
class LifecycleWire final : public SendPort {
public:
    std::vector<OwnerReply> replies;
    netpacket::NetPacketProcessor decode;
    LifecycleWire() {decode.subscribe<OwnerReply>([this](const auto &pkt){replies.push_back(pkt);});}
    bool enqueue(PeerKey,lnl::View wire,unsigned channel,lnl::DeliveryMethod method) override {
        EXPECT_EQ(channel,1u);
        EXPECT_EQ(method,lnl::DeliveryMethod::reliable_ordered);
        netpacket::NetDataReader reader(wire);
        return decode.read_all_packets(reader)==netpacket::ReadResult::ok;
    }
    void flush() override {}
};
enum class HelloScenario { capacity, round_robin, lost_fence };
void check_bootstrap_hello(HelloScenario scenario) {
    LifecycleWire wire;
    Options cfg;
    cfg.gateway_id="gateway-lifecycle-host";
    cfg.max_placements=cfg.max_zones=1;
    if(scenario==HelloScenario::round_robin) cfg.max_placements=2;
    Ports p(wire,cfg);
    register_stores(p);
    NormalProgressHttp client("http://localhost","test",1s,3s,1,0,[](auto,auto){ADD_FAILURE()<<"Hello contacted Progress";});
    create_gather_permits(p,client,[](const auto &,auto,auto,auto,auto &) -> std::shared_ptr<void> {return {};});
    register_lifecycle_recovery(p);
    p.start();
    auto z=std::make_shared<ZoneConnection>();
    z->zone_manager_id=lifecycle_test_id(4);z->zone_name="forest";z->zone_id=73;z->zone_generation=1;
    z->host_generation=static_cast<std::int64_t>(p.state.generation);z->connection_attempt=2;
    z->registration_reference[0]=std::byte{1};z->peer={SocketSide::zone,test_peer(5),5};
    p.state.zones.publish_registration({"localhost",34567},z);
    p.peer_is_connected=[](auto){return true;};
    p.reliable_queue=[](auto,auto,auto){return 0u;};
    auto hello=hello_for(z->zone_manager_id,std::chrono::floor<std::chrono::milliseconds>(p.clock.utc()+5min).time_since_epoch().count());
    auto deliver=[&](PeerKey peer,const HelloPacket &h) {
        netpacket::NetDataWriter w;
        write_packet_or_throw(w,h);
        EXPECT_EQ(p.receive({peer,1,lnl::DeliveryMethod::reliable_ordered},w.bytes()),netpacket::ReadResult::ok);
    };
    deliver(z->peer,hello);
    deliver({SocketSide::zone,test_peer(8),8},hello);
    deliver(z->peer,hello);
    auto second=hello;second.bootstrap_attempt_id=lifecycle_test_id(99);
    deliver(z->peer,second);
    if(scenario==HelloScenario::lost_fence) {
        unsigned probes=0;
        p.peer_is_connected=[&](PeerKey){return ++probes==1;};
        p.run(Stage::lifecycle_recovery);
        EXPECT_TRUE(wire.replies.empty());
        EXPECT_GE(probes,2u);
        p.peer_is_connected=[](PeerKey){return true;};
    }
    p.run(Stage::lifecycle_recovery);
    ASSERT_EQ(wire.replies.size(),1u);
    auto &reply=wire.replies.front();
    EXPECT_EQ(reply.binding_kind,static_cast<int>(gameshared::LifecycleRecoveryOwnerBindingKind::initial_hello));
    EXPECT_EQ(reply.owner_binding_revision,1);
    EXPECT_EQ(reply.gateway_instance_id,cfg.gateway_id);
    EXPECT_EQ(reply.bootstrap_attempt_id,hello.bootstrap_attempt_id);
    EXPECT_EQ(reply.request_sha256,gameshared::lifecycle_recovery_request_digest(hello,ZoneLifecycleAuthorityCodec::maximum_encoded_authority_record_bytes));
    EXPECT_GT(reply.routing_owner_fencing_token,0);
    EXPECT_EQ(reply.zone_id,z->zone_manager_id);
    EXPECT_EQ(reply.zone_connection_attempt,2);
    EXPECT_EQ(reply.zone_registration_reference,"00000001-0000-0000-0000-000000000000");
    EXPECT_EQ(reply.current_authority_sha256,hello.current_authority_sha256);
    auto owned=stores(p).session_owners->lookup(lifecycle_test_id(1),cfg.gateway_id,p.clock.utc());
    EXPECT_EQ(owned.ownership.fencing_token,reply.routing_owner_fencing_token);
    EXPECT_EQ(owned.ownership.zone_id,73);
    if(scenario==HelloScenario::round_robin) {
        p.run(Stage::lifecycle_recovery);
        ASSERT_EQ(wire.replies.size(),2u);
        EXPECT_EQ(wire.replies.back().bootstrap_attempt_id,second.bootstrap_attempt_id);
        auto third=hello;third.bootstrap_attempt_id=lifecycle_test_id(77);
        deliver(z->peer,third);
        p.run(Stage::lifecycle_recovery);
        EXPECT_EQ(wire.replies.size(),2u);
    }
    p.stop();
    dispose_progress_gather_permits(p);
}
TEST(RecoveryLifecycle, HelloProducesExactOwnerReplyAndCapacityDoesNotEvict) {check_bootstrap_hello(HelloScenario::capacity);}
TEST(RecoveryLifecycle, ControlDeliveryIsRoundRobinAndQueueAcceptanceNeverReleasesAnEntry) {check_bootstrap_hello(HelloScenario::round_robin);}
TEST(RecoveryLifecycle, CapturedControlIsUnsendableAfterItsRegistrationFenceIsLost) {check_bootstrap_hello(HelloScenario::lost_fence);}
}
}
namespace seamless::gateway {
namespace {
enum class FirstLookup { many_offers, per_zone_limit, valid, invalid_lease, wrong_auth, refresh_ack, malformed_wire, retry_create, malformed_create, malformed_inspect, rebind_control, rebind_lookup, rebind_prevalidation, rebind_postvalidation };
void check_recovery_offer(FirstLookup first) {
    using namespace netpacket::packets;
    using J=boost::json::object;
    const auto expires=std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now()+5min).time_since_epoch().count();
    auto o=hello_for<ZoneLifecycleRecoveryOffer2Packet>(lifecycle_test_id(4),expires);
    ASSERT_TRUE(gameshared::validate_lifecycle_recovery(o,ZoneLifecycleAuthorityCodec::maximum_encoded_authority_record_bytes));
    J c{{"AuthSessionId",lifecycle_test_id(1)},{"SessionEpoch",1},{"ConsumerEpoch",1},{"ConsumerClaimId",lifecycle_test_id(2)},
        {"GatewayInstanceId","gateway-original"},{"RoutingOwnerFencingToken",1}};
    J claim{{"UserId","alice"},{"RecoveryId",o.recovery_id},{"OriginalAuthorityKey",o.original_authority_key},{"OriginalAuthoritySha256",o.original_authority_sha256},
        {"GatewayInstanceId","gateway-original"},{"RoutingOwnerFencingToken",1},{"RecoveryEpoch",1},{"ClaimVersion",1},{"SidecarGeneration",2},
        {"SidecarSha256",o.current_authority_sha256},{"MainPhase","Active"},{"PermitPhase","None"},{"RecoveryRole","Main"},{"OperationIntent","None"},
        {"RecoveryAction","None"},{"CorrelationId",""},{"Authority",std::string(43,'a')}};
    std::atomic<int> validations{},lookups{},creates{},inspects{};
    const bool hold_pre=first==FirstLookup::rebind_prevalidation;
    const bool hold_post=first==FirstLookup::rebind_postvalidation;
    std::promise<void> release_validation;
    auto gate=release_validation.get_future().share();
    common::HttpServer service;
    service.route(common::http::verb::post,"/internal/zone-outbox-leases/validate",[&](const auto &request,const auto &) {
        auto validation_number=++validations;
        if((hold_pre && validation_number==1) || (hold_post && validation_number==2)) gate.wait_for(1s);
        auto proof=boost::json::parse(request.body()).as_object();
        return common::response(common::http::status::ok,boost::json::serialize(J{{"Outcome","Valid"},{"FencingToken","11"},{"ExpiresUnixMilliseconds",proof.at("ExpiresUnixMilliseconds")}}),"application/json");
    });
    J lookup={{"Outcome","Ok"},{"UserId","alice"},{"RecoveryId",o.recovery_id},
        {"OriginalAuthorityKey",o.original_authority_key},{"SidecarGeneration",2},{"SidecarSha256",o.current_authority_sha256},{"CurrentOrdinaryConsumer",c}};
    service.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/current-consumer",
        [&,lookup](const auto &,const auto &) {
            auto response=lookup;
            if(++lookups==1) {
                if(first==FirstLookup::invalid_lease) {response["Outcome"]="InvalidLease";response["CurrentOrdinaryConsumer"]=nullptr;}
                if(first==FirstLookup::malformed_wire) response["CurrentOrdinaryConsumer"].as_object()["AuthSessionId"]=lifecycle_test_id(88);
            }
            return common::response(common::http::status::ok,boost::json::serialize(response),"application/json");
        });
    std::mutex create_mutex;
    std::string frozen_create;
    service.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/create",
        [&](const auto &request,const auto &) {
            std::lock_guard lock(create_mutex);
            bool busy=++creates==1 && first==FirstLookup::retry_create;
            if(creates==1) frozen_create=request.body();
            else EXPECT_EQ(request.body(),frozen_create);
            J response{{"Outcome",busy?"Busy":"Ok"},{"Completion",nullptr},{"Message",""}};
            response["Claim"]=busy?boost::json::value(nullptr):boost::json::value(claim);
            if(creates==1 && first==FirstLookup::malformed_create) response["Claim"].as_object()["ClaimVersion"]=2;
            return common::response(common::http::status::ok,boost::json::serialize(response),"application/json");
        });
    J inspection{{"Outcome","Ok"},{"Classification","Active"},{"SourcePlacementId",o.outbox_placement_id},
        {"SourceState","Active"},{"SourceFinalSequence",nullptr},{"SourceCloseReason",""},{"DestinationPlacementId",""},{"DestinationState",""},{"SwitchInputSha256",""}};
    service.route(common::http::verb::post,"/api/progress/lifecycle-recovery/lifecycle/inspect",[&,inspection](const auto &,const auto &) {
        auto reordered=inspection;
        if(++inspects==1 && first==FirstLookup::malformed_inspect) reordered["SourceFinalSequence"]=0;
        return common::response(common::http::status::ok,boost::json::serialize(reordered),"application/json");
    });
    Options config;config.max_zones=config.max_placements=1;config.gateway_id=o.gateway_instance_id;
    if(first==FirstLookup::many_offers) config.max_placements=64;
    if(first==FirstLookup::per_zone_limit) config.max_zones=2;
    config.progress_address=config.zone_manager_address="http://127.0.0.1:"+std::to_string(service.start());
    config.lease_validator_secret="validator";config.progress_secret="test";
    LifecycleWire wire;
    std::vector<std::string> ordered;
    bool rebound=false;
    wire.decode.subscribe<ZoneLifecycleRecoveryCreateClaimAck2Packet>([&](const auto &ack) {
        EXPECT_EQ(ack.request_owner_binding_revision,1);
        EXPECT_EQ(ack.proof_revision,o.proof_revision);
        EXPECT_EQ(ack.owner_binding_revision,1);EXPECT_EQ(ack.claim_version,1);EXPECT_EQ(ack.claim_recovery_epoch,1);
        EXPECT_EQ(ack.claim_gateway_instance_id,config.gateway_id);
        if(rebound) {
            EXPECT_EQ(ack.zone_connection_attempt,3);
            EXPECT_EQ(ack.zone_registration_reference,"00000002-0000-0000-0000-000000000000");
            EXPECT_EQ(ack.recovery_lease_runtime_generation,1);
        }
        EXPECT_EQ(ack.request_sha256,lifecycle_recovery_request_digest(o,ZoneLifecycleAuthorityCodec::maximum_encoded_authority_record_bytes));
        ordered.push_back("claim");
    });
    wire.decode.subscribe<ZoneLifecycleRecoveryCloseBegin2Packet>([&](const auto &command) {
        EXPECT_EQ(command.classification,"Active");EXPECT_EQ(command.source_state,"Active");
        EXPECT_EQ(command.claim_recovery_id,o.recovery_id);EXPECT_EQ(command.source_final_sequence,-1);
        ordered.push_back("close");
    });
    Ports p(wire,config);
    register_stores(p);
    NormalProgressHttp raw(config.progress_address,"test",1s,3s,1,0,[](auto,auto){ADD_FAILURE()<<"Wrong HTTP client";});
    create_gather_permits(p,raw,[](const auto &,auto,auto,auto,auto &) -> std::shared_ptr<void> {return {};});
    register_outbox_validation(p);
    std::unique_ptr<LifecycleHttp> real_client;
    std::promise<LifecycleHttpReply> waiting_lookup;
    std::deque<std::promise<LifecycleHttpReply>> pending_lookups;
    if(first==FirstLookup::many_offers || first==FirstLookup::per_zone_limit) {
        register_lifecycle_recovery(p,[&](LifecycleRoute route,const J &){
            EXPECT_EQ(route,LifecycleRoute::lookup);return pending_lookups.emplace_back().get_future();
        });
    } else if(first==FirstLookup::wrong_auth || first==FirstLookup::invalid_lease || first==FirstLookup::rebind_lookup) {
        real_client=std::make_unique<LifecycleHttp>(p);
        register_lifecycle_recovery(p,[&](LifecycleRoute route,const J &body) {
            if(route==LifecycleRoute::lookup && !lookups.load()) {
                ++lookups;
                if(first==FirstLookup::rebind_lookup) return waiting_lookup.get_future();
                auto response=lookup;
                if(first==FirstLookup::wrong_auth) response.at("CurrentOrdinaryConsumer").as_object()["AuthSessionId"]=lifecycle_test_id(88);
                else response["Outcome"]="InvalidLease";
                std::promise<LifecycleHttpReply> result;
                result.set_value({std::string(response.at("Outcome").as_string()),std::move(response)});
                return result.get_future();
            }
            return real_client->submit(route,body);
        });
    } else register_lifecycle_recovery(p);
    p.start();

    auto z=std::make_shared<ZoneConnection>();z->zone_manager_id=o.zone_id;z->zone_name=o.zone_name;z->zone_id=73;z->zone_generation=1;
    z->host_generation=static_cast<std::int64_t>(p.state.generation);z->connection_attempt=2;
    z->registration_reference[0]=std::byte{1};z->peer={SocketSide::zone,test_peer(5),5};
    p.state.zones.publish_registration({"localhost",34567},z);
    p.peer_is_connected=[](auto){return true;};p.reliable_queue=[](auto,auto,auto){return 0u;};
    if(first==FirstLookup::many_offers || first==FirstLookup::per_zone_limit) {
        const unsigned desired=first==FirstLookup::many_offers ? 49 : 1;
        auto deliver_offer=[&](unsigned n) {
            auto next=o;
            next.bootstrap_attempt_id=lifecycle_test_id(1000+n);
            netpacket::NetDataWriter encoded;write_packet_or_throw(encoded,next);
            EXPECT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},encoded.bytes()),netpacket::ReadResult::ok);
        };
        for(unsigned i=0;i<desired;++i) deliver_offer(i);
        if(first==FirstLookup::per_zone_limit) deliver_offer(1);
        const auto deadline=std::chrono::steady_clock::now()+4s;
        while(pending_lookups.size()<desired && std::chrono::steady_clock::now()<deadline) {
            p.run(Stage::lifecycle_recovery);std::this_thread::sleep_for(1ms);
        }
        EXPECT_EQ(pending_lookups.size(),desired);
        for(unsigned i=0;i<desired;++i) deliver_offer(i);
        for(int i=0;i<4;++i) p.run(Stage::lifecycle_recovery);
        EXPECT_EQ(pending_lookups.size(),desired);EXPECT_TRUE(ordered.empty());
        p.stop();dispose_progress_gather_permits(p);service.stop();service.wait_for_handlers();return;
    }
    netpacket::NetDataWriter w;write_packet_or_throw(w,o);
    EXPECT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},w.bytes()),netpacket::ReadResult::ok);
    if(first==FirstLookup::rebind_control || first==FirstLookup::rebind_lookup || hold_pre || hold_post) {
        p.reliable_queue=[](auto,auto,auto){return 64u;};
        auto limit=std::chrono::steady_clock::now()+2s;
        auto pending=[&] {
            if(hold_pre || hold_post) return validations.load()<(hold_pre?1:2);
            return first==FirstLookup::rebind_control ? !inspects.load() : !lookups.load();
        };
        while(pending() && std::chrono::steady_clock::now()<limit) {
            p.run(Stage::lifecycle_recovery);std::this_thread::sleep_for(1ms);
        }
        EXPECT_EQ(lookups,hold_pre?0:1);
        EXPECT_EQ(creates,first==FirstLookup::rebind_control?1:0);
        EXPECT_TRUE(ordered.empty());
        auto next=std::make_shared<ZoneConnection>();
        next->zone_manager_id=z->zone_manager_id;next->zone_name=z->zone_name;next->zone_id=z->zone_id;next->zone_generation=2;
        next->connection_attempt=3;next->host_generation=p.state.generation;
        next->registration_reference[0]=std::byte{2};next->peer={SocketSide::zone,test_peer(6),1};
        p.state.zones.publish_registration({"localhost",34567},next);
        EXPECT_EQ(p.receive({next->peer,1,lnl::DeliveryMethod::reliable_ordered},w.bytes()),netpacket::ReadResult::ok);
        p.reliable_queue=[peer=next->peer](PeerKey selected,auto,auto){EXPECT_EQ(selected,peer);return 0u;};
        rebound=true;
        if(hold_pre || hold_post) release_validation.set_value();
        if(first==FirstLookup::rebind_lookup) waiting_lookup.set_value({"Ok",lookup});
    }
    if(first==FirstLookup::invalid_lease || first==FirstLookup::wrong_auth) {
        auto limit=std::chrono::steady_clock::now()+2s;
        while(validations<2 && std::chrono::steady_clock::now()<limit) {p.run(Stage::lifecycle_recovery);std::this_thread::sleep_for(1ms);}
        for(int tick=0;tick<150;++tick) {p.run(Stage::lifecycle_recovery);std::this_thread::sleep_for(1ms);}
        EXPECT_EQ(lookups,1); EXPECT_EQ(creates,0); EXPECT_TRUE(ordered.empty());
        if(first==FirstLookup::wrong_auth) {p.stop();dispose_progress_gather_permits(p);service.stop();service.wait_for_handlers();return;}
        EXPECT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},w.bytes()),netpacket::ReadResult::ok);
        p.run(Stage::lifecycle_recovery); EXPECT_EQ(lookups,1);
        ++o.proof_revision;o.recovery_lease_expires_unix_milliseconds+=10000;
        netpacket::NetDataWriter fresh;write_packet_or_throw(fresh,o);
        EXPECT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},fresh.bytes()),netpacket::ReadResult::ok);
    }
    auto until=std::chrono::steady_clock::now()+2s;
    while(std::find(ordered.begin(),ordered.end(),"close")==ordered.end() && std::chrono::steady_clock::now()<until) {
        p.run(Stage::lifecycle_recovery);std::this_thread::sleep_for(1ms);
    }
    if(first==FirstLookup::refresh_ack) {
        ++o.proof_revision;o.recovery_lease_expires_unix_milliseconds+=10000;
        netpacket::NetDataWriter fresh;write_packet_or_throw(fresh,o);
        EXPECT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},fresh.bytes()),netpacket::ReadResult::ok);
        ordered.clear();p.run(Stage::lifecycle_recovery);
        EXPECT_EQ(ordered,(std::vector<std::string>{"claim"}));
    }
    const bool repeated=first==FirstLookup::invalid_lease || first==FirstLookup::malformed_wire;
    EXPECT_EQ(lookups,repeated ? 2 : 1);const bool retried_create=first==FirstLookup::retry_create || first==FirstLookup::malformed_create;EXPECT_EQ(creates,retried_create ? 2 : 1);EXPECT_EQ(inspects,first==FirstLookup::malformed_inspect ? 2 : 1);EXPECT_EQ(validations,(repeated || retried_create || first==FirstLookup::malformed_inspect) ? 8 : 6);
    if(first!=FirstLookup::refresh_ack) {EXPECT_GE(ordered.size(),2u);}
    if(first!=FirstLookup::refresh_ack && !ordered.empty()) {EXPECT_EQ(ordered.front(),"claim");EXPECT_EQ(ordered.back(),"close");}
    p.stop();dispose_progress_gather_permits(p);service.stop();service.wait_for_handlers();
}
void check_superseded_consumer_retries(bool superseded_during_create) {
    using Offer=netpacket::packets::ZoneLifecycleRecoveryOffer2Packet;
    using J=boost::json::object;
    struct ManualClock : Clock {
        common::AuthTime now=SystemClock{}.utc();
        common::AuthTime utc() const override {return now;}
        std::chrono::steady_clock::time_point monotonic() const override {return {};}
    } clock;
    auto expires=std::chrono::floor<std::chrono::milliseconds>(clock.now+5min).time_since_epoch().count();
    auto offer=hello_for<Offer>(lifecycle_test_id(4),expires);
    Options config;
    config.gateway_id=offer.gateway_instance_id;
    config.max_placements=2;
    config.max_zones=1;
    LifecycleWire wire;
    Ports p(wire,config,&clock);
    register_stores(p);
    NormalProgressHttp raw("http://localhost","test",1s,3s,1,0,[](auto,auto){ADD_FAILURE()<<"Unexpected HTTP";});
    create_gather_permits(p,raw,[](const auto &,auto,auto,auto,auto &) -> std::shared_ptr<void> {return {};});
    register_outbox_validation(p);
    unsigned lookups=0,creates=0,validations=0;
    const J consumer{{"AuthSessionId",lifecycle_test_id(1)},{"SessionEpoch",1},{"ConsumerEpoch",1},
        {"ConsumerClaimId",lifecycle_test_id(2)},{"GatewayInstanceId",config.gateway_id},{"RoutingOwnerFencingToken",1}};
    register_lifecycle_recovery(p,[&](LifecycleRoute route,const J &request) {
        J result{{"Outcome","ConsumerSuperseded"},{"UserId",""},{"RecoveryId",""},{"OriginalAuthorityKey",""},
            {"SidecarGeneration",0},{"SidecarSha256",""},{"CurrentOrdinaryConsumer",nullptr}};
        if (route == LifecycleRoute::lookup) {
            ++lookups;
            if (superseded_during_create) {
                result = {{"Outcome","Ok"},{"UserId","alice"},{"RecoveryId",offer.recovery_id},
                    {"OriginalAuthorityKey",offer.original_authority_key},{"SidecarGeneration",offer.current_authority_generation},
                    {"SidecarSha256",offer.current_authority_sha256},{"CurrentOrdinaryConsumer",consumer}};
            }
        } else {
            EXPECT_EQ(route,LifecycleRoute::create);
            EXPECT_TRUE(superseded_during_create);
            ++creates;
            EXPECT_EQ(request.at("CurrentOrdinaryConsumerExpected"),consumer);
            result = {{"Outcome","ConsumerSuperseded"},{"Claim",nullptr},{"Completion",nullptr},{"Message",""}};
        }
        std::promise<LifecycleHttpReply> reply;
        auto outcome=std::string(result.at("Outcome").as_string());
        reply.set_value({std::move(outcome),std::move(result)});
        return reply.get_future();
    },[&](const OutboxLeaseProof &){
        ++validations;
        std::promise<bool> reply;reply.set_value(true);return reply.get_future();
    });
    p.start();
    auto z=std::make_shared<ZoneConnection>();
    z->zone_manager_id=offer.zone_id;z->zone_name=offer.zone_name;z->zone_id=73;z->zone_generation=1;
    z->host_generation=static_cast<std::int64_t>(p.state.generation);z->connection_attempt=2;
    z->registration_reference[0]=std::byte{1};z->peer={SocketSide::zone,test_peer(5),5};
    p.state.zones.publish_registration({"localhost",34567},z);
    p.peer_is_connected=[](auto){return true;};p.reliable_queue=[](auto,auto,auto){return 0u;};
    auto deliver=[&] {
        netpacket::NetDataWriter bytes;write_packet_or_throw(bytes,offer);
        EXPECT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},bytes.bytes()),netpacket::ReadResult::ok);
        for (int i=0; i<4; ++i) p.run(Stage::lifecycle_recovery);
    };
    auto owner=[&] {return stores(p).session_owners->lookup(lifecycle_test_id(1),config.gateway_id,clock.utc()).ownership;};
    std::ostringstream log;
    struct ClogCapture {
        std::streambuf *previous;
        explicit ClogCapture(std::ostream &to):previous(std::clog.rdbuf(to.rdbuf())) {}
        ~ClogCapture() {std::clog.rdbuf(previous);}
    } capture(log);
    auto superseded_lines=[&] {
        std::istringstream lines(log.str());
        std::size_t n=0;
        for(std::string line;std::getline(lines,line);) {
            if(line.find("Lifecycle recovery offer not admitted: reason=superseded_repeat ")==std::string::npos) continue;
            ++n;
            EXPECT_NE(line.find(" user="+offer.recovery_lease_user_id+" "),std::string::npos)<<line;
            EXPECT_NE(line.find(" zoneId="+offer.zone_id+" "),std::string::npos)<<line;
            EXPECT_NE(line.find(" zoneGeneration="+std::to_string(offer.zone_generation)+" "),std::string::npos)<<line;
            EXPECT_NE(line.find(" placement="+offer.recovery_lease_placement_id+" "),std::string::npos)<<line;
            EXPECT_NE(line.find(" entryConsumerSuperseded=1 "),std::string::npos)<<line;
        }
        return n;
    };
    deliver();
    ASSERT_EQ(lookups,1u);
    const unsigned initial_creates = superseded_during_create ? 1u : 0u;
    const unsigned initial_validations = 2u + 2u * initial_creates;
    ASSERT_EQ(creates,initial_creates);
    ASSERT_EQ(validations,initial_validations);
    EXPECT_EQ(superseded_lines(),0u);
    const auto denied=owner();
    ASSERT_GT(denied.fencing_token,0);
    ASSERT_GT(denied.lease_expires_utc,clock.now);
    clock.now+=1s;
    deliver();
    EXPECT_EQ(owner().lease_expires_utc,denied.lease_expires_utc);
    clock.now=denied.lease_expires_utc+1s;
    ++offer.proof_revision;
    offer.recovery_lease_expires_unix_milliseconds+=30000;
    deliver();
    EXPECT_EQ(owner().fencing_token,denied.fencing_token);
    EXPECT_TRUE(owner().is_lease_expired(clock.now));
    EXPECT_EQ(lookups,1u);
    EXPECT_EQ(creates,initial_creates);
    EXPECT_EQ(validations,initial_validations);
    // Two dropped repeats of one (reason,user,attempt) inside the interval log once.
    EXPECT_EQ(superseded_lines(),1u);
    offer.bootstrap_attempt_id=lifecycle_test_id(99);
    deliver();
    EXPECT_GT(owner().fencing_token,denied.fencing_token);
    EXPECT_FALSE(owner().is_lease_expired(clock.now));
    EXPECT_EQ(lookups,2u);
    EXPECT_EQ(creates,initial_creates);
    EXPECT_EQ(validations,initial_validations + 2u);
    EXPECT_EQ(superseded_lines(),1u);
    p.stop();dispose_progress_gather_permits(p);
}
TEST(RecoveryLifecycle, SupersededConsumerRetriesLetRoutingOwnershipExpire) {
    check_superseded_consumer_retries(false);
}
TEST(RecoveryLifecycle, SupersededConsumerDuringCreateLetsRoutingOwnershipExpire) {
    check_superseded_consumer_retries(true);
}
TEST(RecoveryLifecycle, OfferDropLimiterLogsOncePerKeyPerIntervalAndStaysBounded) {
    OfferDropLimiter limiter;
    const std::chrono::steady_clock::time_point t0{};
    EXPECT_TRUE(limiter.allow("a|u|1",t0));
    EXPECT_FALSE(limiter.allow("a|u|1",t0+std::chrono::seconds(29)));
    EXPECT_TRUE(limiter.allow("b|u|1",t0+std::chrono::seconds(29)));
    EXPECT_EQ(limiter.take_suppressed(),1u);
    EXPECT_EQ(limiter.take_suppressed(),0u);
    EXPECT_TRUE(limiter.allow("a|u|1",t0+OfferDropLimiter::interval));
    for(std::size_t i=0;i<OfferDropLimiter::max_keys+10;++i) EXPECT_TRUE(limiter.allow("k"+std::to_string(i),t0));
}
TEST(RecoveryLifecycle, PerZoneBoundRejectsBeforeSecondRequestAndNeverEvicts) {check_recovery_offer(FirstLookup::per_zone_limit);}
TEST(RecoveryLifecycle, ProgressTransportCapacityDoesNotCreateAHiddenFortyEightEntryLimit) {check_recovery_offer(FirstLookup::many_offers);}
TEST(RecoveryLifecycle, SameOwnerRegistrationRebindPreservesPendingPreValidation) {check_recovery_offer(FirstLookup::rebind_prevalidation);}
TEST(RecoveryLifecycle, SameOwnerRegistrationRebindPreservesCompletedLookupDuringPostValidation) {check_recovery_offer(FirstLookup::rebind_postvalidation);}
TEST(RecoveryLifecycle, SameOwnerRegistrationRebindRebuildsPendingControlWithOriginalEvidence) {check_recovery_offer(FirstLookup::rebind_control);}
TEST(RecoveryLifecycle, SameOwnerRegistrationRebindPreservesAnInFlightProgressCall) {check_recovery_offer(FirstLookup::rebind_lookup);}
TEST(RecoveryLifecycle, RecoveryOfferLookupAndCreateReturnOnlyExactTypedSuccessAck) {check_recovery_offer(FirstLookup::valid);}
TEST(RecoveryLifecycle, StrictProofRefreshRebuildsAckWithoutRepeatingProgressMutation) {check_recovery_offer(FirstLookup::refresh_ack);}
TEST(RecoveryLifecycle, RetryableCreateRetainsTheExactFrozenRequestAndDoesNotRepeatLookup) {check_recovery_offer(FirstLookup::retry_create);}
TEST(RecoveryLifecycle, WrongCreateVersionOnWireRetriesTheFrozenRequest) {check_recovery_offer(FirstLookup::malformed_create);}
TEST(RecoveryLifecycle, ActiveInspectionWithFinalSequenceRetriesInspectionBeforeClose) {check_recovery_offer(FirstLookup::malformed_inspect);}
TEST(RecoveryLifecycle, MalformedHttpLookupRetriesBeforeCreatingAClaim) {check_recovery_offer(FirstLookup::malformed_wire);}
TEST(RecoveryLifecycle, InvalidAuthorizedConsumerResponseCannotCreateAClaim) {check_recovery_offer(FirstLookup::wrong_auth);}
TEST(RecoveryLifecycle, InvalidLeaseWaitsForAnExactStrictProofRefreshBeforeReissuingProgress) {check_recovery_offer(FirstLookup::invalid_lease);}
}
}
namespace seamless::gateway {
namespace {
TEST(RecoveryLifecycle, FactorySeparatesImmutableOriginalGenerationFromCurrentRegistration) {
    using namespace std::chrono_literals;
    LifecycleWire wire;
    Options cfg;
    cfg.gateway_id="gateway-lifecycle-host";
    Ports p(wire,cfg);
    register_stores(p);p.start();
    auto z=std::make_shared<ZoneConnection>();
    z->zone_id=73;z->zone_manager_id=lifecycle_test_id(4);z->zone_name="forest";z->zone_generation=3;
    z->host_generation=p.state.generation;z->connection_attempt=6;z->registration_reference[0]=std::byte{4};
    z->peer={SocketSide::zone,test_peer(4),1};
    p.state.zones.publish_registration({"localhost",12345},z);
    p.peer_is_connected=[](PeerKey){return true;};
    auto expires=std::chrono::floor<std::chrono::milliseconds>(p.clock.utc()+1min).time_since_epoch().count();
    auto hello=hello_for(z->zone_manager_id,expires);
    auto verified=verify_recovery_hello(p,z->peer,hello);
    ASSERT_TRUE(verified);
    EXPECT_EQ(verified->authority.original_c2.zone_generation,1);
    EXPECT_EQ(verified->zone->zone_generation,3);
    hello.zone_generation=2;
    EXPECT_FALSE(verify_recovery_hello(p,z->peer,hello));
    hello.zone_generation=1;
    z->zone_generation=0;
    EXPECT_FALSE(verify_recovery_hello(p,z->peer,hello));
    z->zone_generation=3;
    hello.current_authority_sha256=saved_event_sha256("different").value();
    EXPECT_FALSE(verify_recovery_hello(p,z->peer,hello));
    hello=hello_for(z->zone_manager_id,expires-120000);
    EXPECT_FALSE(verify_recovery_hello(p,z->peer,hello));
    p.peer_is_connected=[](PeerKey){return false;};
    EXPECT_FALSE(lifecycle_owner_current(p,*verified));
    p.stop();
}
}
}
#include <seamless/common/grpc_web.hpp>
#include <seamless/gateway/placement_rpc.hpp>
#include <seamless/gateway/stores_connection.hpp>
#include <seamless/gateway/transport.hpp>

namespace seamless::gateway {
namespace {
// GatewayLifecycleRecoveryActualHostAcceptanceTests drives the same host callbacks as main().
TEST(RecoveryLifecycleHost, ListedZoneReceivesFencedOwnerBindingThroughUdp) {
    using namespace netpacket::packets;
    const char *redis=std::getenv("GW_STORES_TEST_REDIS");
    if(!redis) GTEST_SKIP()<<"Requires dedicated Redis";
    const std::string manager_id=lifecycle_test_id(4);
    const auto expires=std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now()+2min).time_since_epoch().count();
    lnl::Settings settings;
    settings.channels_count=4;
    lnl::NetManager zone(settings);
    ASSERT_TRUE(zone.start(0));
    const auto zone_port=zone.local_port();
    common::HttpServer manager;
    common::register_grpc_unary<zone_rpc::RuntimeZoneTopologyRequest,zone_rpc::RuntimeZoneTopologyReply>(
        manager,"/gateway.zone_manager.v1.GatewayAndZoneManager/GetRuntimeZoneTopology",
        [&](const auto &,auto &reply,auto &) {
            auto row=reply.add_zones();
            row->set_runtime_zone_id(73);row->set_manager_zone_id(manager_id);row->set_zone_name("forest");
            row->set_generation(1);row->set_ip("127.0.0.1");row->set_port(zone_port);row->set_expires_unix_time_ms(expires);
            return common::GrpcStatus{};
        });
    Options cfg;
    cfg.redis_connection=redis;cfg.redis_prefix="recovery-host-"+common::make_guid().value();
    cfg.zone_manager_address="http://127.0.0.1:"+std::to_string(manager.start());
    cfg.key="recovery-udp";cfg.server_secret="zone-server-secret";cfg.gateway_id="gateway-lifecycle-host";
    cfg.max_placements=2;cfg.max_zones=2;
    cfg.request_timeout=3s;cfg.client_queue_timeout=1s;cfg.coordinator_queue_timeout=1s;
    cfg.handoff_secret="AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=";
    cfg.progress_address="http://127.0.0.1:1";cfg.progress_secret="test-progress-secret";
    cfg.lease_validator_secret="test-validator-secret";
    store_detail::Connection db(redis);
    boost::json::object seed{{"id",manager_id},{"z",73},{"g",1},{"n","forest"},{"ip","127.0.0.1"},{"p",zone_port},{"e",expires}};
    db.command({"HSET",cfg.redis_prefix+":{zone-registry}:zones",manager_id,boost::json::serialize(seed)});
    db.command({"XADD",cfg.redis_prefix+":{zone-registry}:ghost-topology:73:bus","*","data","fixture"});
    Transport transport(cfg.key);
    Ports p(transport,cfg);
    transport.bind(p);
    register_units(p);
    p.start();
    transport.start(0,0);
    const auto hello=hello_for(manager_id,expires);
    const auto digest=gameshared::lifecycle_recovery_request_digest(hello,ZoneLifecycleAuthorityCodec::maximum_encoded_authority_record_bytes);
    std::vector<OwnerReply> replies;
    std::optional<lnl::NetPeer> remote;
    auto send=[&](const auto &packet) {
        ASSERT_TRUE(remote);
        netpacket::NetDataWriter writer;
        write_packet_or_throw(writer,packet);
        EXPECT_TRUE(zone.send(*remote,writer.bytes(),1,lnl::DeliveryMethod::reliable_ordered));
    };
    netpacket::NetPacketProcessor decoder;
    decoder.subscribe<GatewayHelloPacket>([&](const auto &packet){
        EXPECT_EQ(packet.server_secret,cfg.server_secret);
        ZoneRegister4Packet r;
        r.protocol_version=4;r.server_secret=packet.server_secret;r.zone_id=73;r.zone_manager_id=manager_id;
        r.zone_name="forest";r.zone_generation=1;r.boot_lifecycle_id=lifecycle_test_id(40,true);r.coordinate_protocol_version=1;
        send(r);
    });
    decoder.subscribe<ZoneRegisterAckPacket>([&](const auto &ack){ASSERT_TRUE(ack.accepted)<<ack.reason;send(hello);});
    decoder.subscribe<OwnerReply>([&](const auto &reply){replies.push_back(reply);});
    auto pump=[&](auto until,auto done){
        auto next_housekeeping=std::chrono::steady_clock::now();
        while(!done() && std::chrono::steady_clock::now()<until) {
            tick(p);
            if(std::chrono::steady_clock::now()>=next_housekeeping) {
                housekeeping(p);next_housekeeping=std::chrono::steady_clock::now()+15ms;
            }
            transport.flush();
            zone.poll_events([&](const lnl::Event &event){
                if(event.type==lnl::EventType::request) zone.accept_if_key(event,cfg.key);
                if(event.type!=lnl::EventType::received) return;
                remote=event.peer;
                netpacket::NetDataReader reader(event.data);
                decoder.read_all_packets(reader);
            });
            zone.trigger_update();std::this_thread::sleep_for(1ms);
        }
    };
    pump(std::chrono::steady_clock::now()+8s,[&]{return !replies.empty();});
    ASSERT_FALSE(replies.empty());
    auto first=replies.front();
    EXPECT_EQ(first.binding_kind,static_cast<int>(gameshared::LifecycleRecoveryOwnerBindingKind::initial_hello));
    EXPECT_EQ(first.request_sha256,digest);EXPECT_EQ(first.bootstrap_attempt_id,hello.bootstrap_attempt_id);
    EXPECT_EQ(first.owner_binding_revision,1);EXPECT_EQ(first.gateway_instance_id,cfg.gateway_id);
    EXPECT_GT(first.routing_owner_fencing_token,0);EXPECT_EQ(first.zone_id,manager_id);EXPECT_EQ(first.zone_generation,1);
    EXPECT_EQ(first.current_authority_sha256,hello.current_authority_sha256);EXPECT_GT(first.zone_connection_attempt,0);
    EXPECT_TRUE(progress_guid(first.zone_registration_reference));EXPECT_NE(first.zone_registration_reference,lifecycle_test_id(0));
    auto owned=stores(p).session_owners->lookup(lifecycle_test_id(1),cfg.gateway_id,p.clock.utc());
    EXPECT_EQ(owned.status,SessionOwnershipStatus::owned_by_self);EXPECT_EQ(owned.ownership.zone_id,73);
    EXPECT_EQ(owned.ownership.fencing_token,first.routing_owner_fencing_token);
    send(hello);
    pump(std::chrono::steady_clock::now()+3s,[&]{return replies.size()>=2;});
    EXPECT_GE(replies.size(),2u);
    send(hello_for(lifecycle_test_id(24),expires,21));
    pump(std::chrono::steady_clock::now()+150ms,[]{return false;});
    for(const auto &reply:replies) {EXPECT_EQ(reply.request_sha256,digest);EXPECT_EQ(reply.routing_owner_fencing_token,first.routing_owner_fencing_token);}
    EXPECT_EQ(stores(p).session_owners->lookup(lifecycle_test_id(21),cfg.gateway_id,p.clock.utc()).status,SessionOwnershipStatus::unknown);
    p.stop();transport.stop();zone.stop();manager.stop();manager.wait_for_handlers();
}
}
}

namespace seamless::gateway {
TEST(RecoveryLifecycle, AuthorityLossBetweenSuccessfulPostValidationAndApplyRetainsTheResult) {
    using namespace std::chrono_literals;
    LifecycleOperation op(LifecycleRoute::lookup,{}, {});
    int validations=0,submissions=0,checks=0;
    auto validate=[&](const OutboxLeaseProof &) {
        ++validations;
        std::promise<bool> result;
        result.set_value(true);
        return result.get_future();
    };
    auto submit=[&](LifecycleRoute,const boost::json::object &) {
        ++submissions;
        std::promise<LifecycleHttpReply> result;
        result.set_value({"RecoveryConflict",{}});
        return result.get_future();
    };
    auto advance=[&](auto delay) {
        return op.advance(common::AuthTime{}+delay,[&]{return ++checks!=5;},validate,submit);
    };
    EXPECT_FALSE(advance(0ms));
    EXPECT_FALSE(advance(0ms));
    EXPECT_EQ(checks,5);
    EXPECT_EQ(validations,2);
    EXPECT_FALSE(advance(99ms));
    auto completed=advance(100ms);
    ASSERT_TRUE(completed);
    EXPECT_EQ(completed->outcome,"RecoveryConflict");
    EXPECT_EQ(validations,3);
    EXPECT_EQ(submissions,1);
}
}

#include <filesystem>
#include <fstream>

namespace seamless::gateway {
namespace {
class RecoveryLifecycleReference : public testing::TestWithParam<const char *> {};

// Replay packets written by the original C# test fixture. The reply includes the
// Gateway process generation, which is local to the host instance running this test.
TEST_P(RecoveryLifecycleReference, MatchesCSharpProgressRequestAndEntireControlPacket) {
    using namespace netpacket::packets;
    using namespace std::chrono_literals;
    std::ifstream file(std::filesystem::path(__FILE__).parent_path()/"compare/recovery/lifecycle-vectors.json");
    ASSERT_TRUE(file);
    auto cases=boost::json::parse(std::string(std::istreambuf_iterator<char>(file),{})).as_array();
    std::string_view scenario=GetParam();
    const bool mutated=scenario.starts_with("invalid-");
    const bool unrecordable=scenario.starts_with("inspect-");
    const bool overflow=scenario=="owner-overflow";
    auto row=std::ranges::find_if(cases,[&](const auto &v){return v.as_object().at("scenario").as_string()==(mutated || overflow ? "takeover" : unrecordable ? "intent-close" : GetParam());});
    ASSERT_NE(row,cases.end());
    auto &v=row->as_object();
    auto request=common::base64_decode(v.at("request").as_string());
    auto expected=common::base64_decode(v.at("ack").as_string());
    ASSERT_TRUE(request);ASSERT_TRUE(expected);
    const auto *follow=v.if_contains("follow");
    std::atomic<int> calls{},proofs{};
    common::HttpServer service;
    service.route(common::http::verb::post,"/internal/zone-outbox-leases/validate",[&](const auto &req,const auto &) {
        ++proofs;
        auto proof=boost::json::parse(req.body()).as_object();
        return common::response(common::http::status::ok,boost::json::serialize(boost::json::object{{"Outcome","Valid"},
            {"FencingToken",proof.at("FencingToken")},{"ExpiresUnixMilliseconds",proof.at("ExpiresUnixMilliseconds")}}),"application/json");
    });
    const bool has_lookup = !v.at("lookupRequest").is_null();
    if (has_lookup) {
        service.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/current-consumer",[&](const auto &req,const auto &) {
            EXPECT_EQ(boost::json::parse(req.body()),v.at("lookupRequest"));
            EXPECT_EQ(calls.fetch_add(1),0);
            return common::response(common::http::status::ok,boost::json::serialize(v.at("lookupResponse")),"application/json");
        });
    }
    std::string route=v.at("action").as_string()=="Checkpoint"?"checkpoint":"takeover";
    service.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/"+route,[&](const auto &req,const auto &) {
        EXPECT_EQ(boost::json::parse(req.body()),v.at("httpRequest"));
        ++calls;
        return common::response(common::http::status::ok,boost::json::serialize(v.at("response")),"application/json");
    });
    struct Wire:SendPort {
        std::string first,second;
        bool enqueue(PeerKey,lnl::View data,unsigned channel,lnl::DeliveryMethod method) override {
            EXPECT_EQ(channel,1u);EXPECT_EQ(method,lnl::DeliveryMethod::reliable_ordered);
            std::string received(reinterpret_cast<const char *>(data.data()),data.size());
            if(first.empty()) first=received;
            else if(second.empty() && first!=received) second=std::move(received);
            return true;
        }
        void flush() override {}
    } wire;
    Options config;config.max_zones=config.max_placements=2;config.gateway_id="gateway-recovery";
    config.progress_address=config.zone_manager_address="http://127.0.0.1:"+std::to_string(service.start());
    config.progress_secret=config.lease_validator_secret="service";
    Ports p(wire,config);register_stores(p);
    NormalProgressHttp raw(config.progress_address,"test",1s,3s,1,0,[](auto,auto){ADD_FAILURE()<<"unexpected ordinary Progress call";});
    create_gather_permits(p,raw,{});register_outbox_validation(p);
    LifecycleProgressSubmit submit;
    if(mutated) {
        submit=[&](LifecycleRoute kind,const boost::json::object &body){
            EXPECT_EQ(kind,LifecycleRoute::takeover);EXPECT_EQ(body,v.at("httpRequest"));
            ++calls;auto response=v.at("response").as_object();auto &claim=response.at("Claim").as_object();
            if(scenario=="invalid-epoch") claim["RecoveryEpoch"]=3;
            else if(scenario=="invalid-version") claim["ClaimVersion"]=4;
            else if(scenario=="invalid-owner") claim["GatewayInstanceId"]="gateway-old";
            else claim["SidecarSha256"]=std::string(64,'A');
            std::promise<LifecycleHttpReply> result;result.set_value({"Ok",std::move(response)});return result.get_future();
        };
    }
    if(follow) {
        submit=[&](LifecycleRoute kind,const boost::json::object &body){
            const int i=calls.fetch_add(1);
            const auto *step=i>0 && static_cast<std::size_t>(i)<=follow->as_array().size() ? &follow->as_array()[i-1].as_object() : nullptr;
            EXPECT_TRUE(!i || step);
            auto action=step ? step->at("action").as_string() : boost::json::string("Checkpoint");
            EXPECT_EQ(kind,action=="Checkpoint" ? LifecycleRoute::checkpoint : action=="Complete" ? LifecycleRoute::complete :
                action=="Inspect" ? LifecycleRoute::inspect : action=="GatherLease" ? LifecycleRoute::gather_lease :
                action=="GatherQuery" ? LifecycleRoute::gather_query : action=="EventLease" ? LifecycleRoute::event_lease :
                action=="EventSubmit" ? LifecycleRoute::event_submit : LifecycleRoute::advance_close);
            auto expected_request=step ? step->at("request").as_object() : v.at("httpRequest").as_object();
            if(auto transport=expected_request.if_contains("CurrentTransport")) transport->as_object()["GatewayHostGeneration"]=p.state.generation;
            EXPECT_EQ(body,expected_request);
            auto response=step ? step->at("response").as_object() : v.at("response").as_object();
            if(unrecordable && kind==LifecycleRoute::inspect) {
                response["Outcome"]=scenario=="inspect-conflict" ? "RecoveryConflict" : scenario=="inspect-required" ? "RecoveryRequired" : "Ok";
                response["Classification"]=scenario=="inspect-required" ? "RecoveryRequired" : "MissingCloseResult";
            }
            auto outcome=std::string(response.at("Outcome").as_string());
            std::promise<LifecycleHttpReply> result;result.set_value({std::move(outcome),std::move(response)});return result.get_future();
        };
    }
    register_lifecycle_recovery(p,std::move(submit));p.start();
    p.state.generation=1; // The reference process registered its zone in host generation one.
    auto z=std::make_shared<ZoneConnection>();
    z->zone_id=7;z->zone_manager_id=lifecycle_test_id(4);z->zone_name="Recovery Zone 0";z->zone_generation=1;
    z->peer={SocketSide::zone,test_peer(1),1};z->host_generation=p.state.generation;z->connection_attempt=1;
    z->registration_reference[0]=std::byte{8};
    p.state.zones.publish_registration({"localhost",12345},z);
    p.peer_is_connected=[](PeerKey){return true;};p.reliable_queue=[](auto,auto,auto){return 0u;};
    SessionOwnership ownership;
    for(int i=0;i<20;++i)
        ASSERT_TRUE(stores(p).session_owners->try_acquire(lifecycle_test_id(1),config.gateway_id,7,p.clock.utc(),30s,ownership));
    ASSERT_EQ(ownership.fencing_token,20);
    auto view=[](const std::string &data){return lnl::View(reinterpret_cast<const std::uint8_t *>(data.data()),data.size());};
    if(overflow) {
        netpacket::NetPacketProcessor decoder;netpacket::NetDataWriter bytes;
        decoder.subscribe<ZoneLifecycleClaimRecoveryOffer2Packet>([&](auto offer){offer.owner_binding_revision=INT64_MAX;write_packet_or_throw(bytes,offer);});
        netpacket::NetDataReader reader(view(*request));ASSERT_EQ(decoder.read_all_packets(reader),netpacket::ReadResult::ok);
        ASSERT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},bytes.bytes()),netpacket::ReadResult::ok);
        ASSERT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},view(*request)),netpacket::ReadResult::ok);
        for(int i=0;i<15;++i) {p.run(Stage::lifecycle_recovery);std::this_thread::sleep_for(2ms);}
        EXPECT_EQ(proofs.load(),0);EXPECT_EQ(calls.load(),0);EXPECT_TRUE(wire.first.empty());
        p.stop();dispose_progress_gather_permits(p);service.stop();service.wait_for_handlers();return;
    }
    ASSERT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},view(*request)),netpacket::ReadResult::ok);
    auto deadline=std::chrono::steady_clock::now()+2s;
    bool offered_event=false;
    while((unrecordable ? proofs.load()<4 : follow ? wire.second.empty() : wire.first.empty()) && (!mutated || proofs.load()<2) && std::chrono::steady_clock::now()<deadline) {
        p.run(Stage::lifecycle_recovery);std::this_thread::sleep_for(1ms);
        if(!wire.first.empty() && scenario=="recovered-event" && !offered_event) {
            auto offer=common::base64_decode(v.at("secondRequest").as_string());ASSERT_TRUE(offer);
            ASSERT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},view(*offer)),netpacket::ReadResult::ok);
            offered_event=true;
        }
    }
    EXPECT_EQ(calls.load(),unrecordable ? 2 : follow ? 1+static_cast<int>(follow->as_array().size()) : has_lookup ? 2 : 1);
    if(mutated) {
        ASSERT_GE(proofs.load(),2);
        for(int repeat=0;repeat<5;++repeat) {
            ASSERT_EQ(p.receive({z->peer,1,lnl::DeliveryMethod::reliable_ordered},view(*request)),netpacket::ReadResult::ok);
            p.run(Stage::lifecycle_recovery);std::this_thread::sleep_for(2ms);
        }
        EXPECT_TRUE(wire.first.empty());EXPECT_EQ(calls.load(),1);
        p.stop();dispose_progress_gather_permits(p);service.stop();service.wait_for_handlers();return;
    }
    ASSERT_FALSE(wire.first.empty());
    netpacket::NetPacketProcessor decoder;
    std::string expected_for_host;
    auto normalize=[&](auto original) {
        original.gateway_host_generation=z->host_generation;
        netpacket::NetDataWriter encoded;write_packet_or_throw(encoded,original);
        expected_for_host.assign(reinterpret_cast<const char *>(encoded.bytes().data()),encoded.bytes().size());
    };
    decoder.subscribe<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(normalize);
    decoder.subscribe<ZoneLifecycleRecoveryCheckpointAck2Packet>(normalize);
    decoder.subscribe<ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>(normalize);
    decoder.subscribe<ZoneLifecycleRecoveryLocatedClaimAck2Packet>(normalize);
    decoder.subscribe<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(normalize);
    decoder.subscribe<ZoneLifecycleRecoveredGatherResult2Packet>(normalize);
    decoder.subscribe<ZoneLifecycleRecoveredEventAck2Packet>(normalize);
    netpacket::NetDataReader reader(view(*expected));
    ASSERT_EQ(decoder.read_all_packets(reader),netpacket::ReadResult::ok);
    EXPECT_EQ(common::base64_encode(wire.first),common::base64_encode(expected_for_host));
    if(unrecordable) {
        ASSERT_GE(proofs.load(),4);
        for(int i=0;i<6;++i) {p.run(Stage::lifecycle_recovery);std::this_thread::sleep_for(2ms);}
        EXPECT_EQ(calls.load(),2);EXPECT_TRUE(wire.second.empty());
    } else if(follow) {
        auto second=common::base64_decode(v.at("secondAck").as_string());ASSERT_TRUE(second);
        netpacket::NetDataReader next(view(*second));ASSERT_EQ(decoder.read_all_packets(next),netpacket::ReadResult::ok);
        EXPECT_EQ(common::base64_encode(wire.second),common::base64_encode(expected_for_host));
    }
    p.stop();dispose_progress_gather_permits(p);service.stop();service.wait_for_handlers();
}
INSTANTIATE_TEST_SUITE_P(RecoveryWire,RecoveryLifecycleReference,testing::Values("checkpoint","takeover","located-known","located-current-owner","located-new-owner","invalid-epoch","invalid-version","invalid-owner","invalid-record","confirmed","intent-close","recovered-gather","recovered-event","inspect-conflict","inspect-missing","inspect-required","owner-overflow"));

class ConfirmedClaimRestart : public testing::TestWithParam<std::string> {};

TEST_P(ConfirmedClaimRestart, ResumesOnlyWithAnExactClaimAndUsableBinding) {
    using namespace netpacket::packets;
    using J=boost::json::object;
    std::ifstream file(std::filesystem::path(__FILE__).parent_path()/"compare/recovery/lifecycle-vectors.json");
    ASSERT_TRUE(file);
    auto vectors=boost::json::parse(std::string(std::istreambuf_iterator<char>(file),{})).as_array();
    auto fixture=[&](std::string_view name) -> const J& {
        for(const auto &v:vectors) if(v.as_object().at("scenario").as_string()==name) return v.as_object();
        throw std::runtime_error("Missing lifecycle fixture: "+std::string(name));
    };
    const auto &scenario=GetParam();
    const bool known_old=scenario=="CompletedWithKnownOldClaim";
    const bool old_owner=scenario=="CompletedWithOldOwner";
    const bool old_connection=scenario=="CompletedWithOldConnection";
    const bool rotate=scenario=="CompletesAfterOwnerChange";
    const auto &located=fixture(old_owner || rotate ? "located-new-owner" : "located-current-owner");
    const auto &confirmed=fixture("confirmed");
    const auto &complete=confirmed.at("follow").as_array().front().as_object();
    const auto &complete_request=complete.at("request").as_object();
    const auto &claim=complete_request.at("ExpectedClaim").as_object();
    auto record_bytes=common::base64_decode(complete_request.at("ConfirmedAuthorityRecord").as_string());
    ASSERT_TRUE(record_bytes);
    auto record=ZoneLifecycleAuthorityCodec::decode(*record_bytes);
    ASSERT_TRUE(record);
    auto located_wire=common::base64_decode((known_old ? fixture("takeover") : located).at("request").as_string());
    ASSERT_TRUE(located_wire);
    netpacket::NetPacketProcessor reader;
    netpacket::NetDataWriter request;
    auto prepare_offer=[&](auto offer) {
        offer.current_authority_base64=common::base64_encode(*record_bytes);
        offer.current_authority_generation=record->generation;
        offer.current_authority_sha256=saved_event_sha256(*record_bytes).value();
        offer.has_previous_authority=false;
        offer.previous_authority_generation=0;
        offer.previous_authority_sha256.clear();
        offer.previous_authority_base64.clear();
        offer.outbox_seal_state=static_cast<int>(record->outbox.seal_state);
        offer.outbox_final_sequence=record->outbox.final_sequence;
        offer.outbox_last_issued_sequence=record->outbox.last_issued_sequence;
        offer.outbox_last_acknowledged_sequence=record->outbox.last_acknowledged_sequence;
        if(old_connection) ++offer.zone_connection_attempt;
        if constexpr(requires {offer.claim_version;}) {
            offer.claim_version=claim.at("ClaimVersion").as_int64();
            offer.claim_sidecar_generation=record->generation;
            offer.claim_sidecar_sha256=offer.current_authority_sha256;
            offer.claim_main_phase="Confirmed";
            offer.claim_operation_intent="Close";
            offer.claim_recovery_action="RecoveryClose";
            offer.claim_correlation_id=record->correlations.retirement_id;
        }
        write_packet_or_throw(request,offer);
    };
    reader.subscribe<ZoneLifecycleRecoveryOffer2Packet>(prepare_offer);
    reader.subscribe<ZoneLifecycleClaimRecoveryOffer2Packet>(prepare_offer);
    netpacket::NetDataReader input(lnl::View(reinterpret_cast<const std::uint8_t*>(located_wire->data()),located_wire->size()));
    ASSERT_EQ(reader.read_all_packets(input),netpacket::ReadResult::ok);

    const bool racing=scenario=="CompletedConcurrently" || scenario=="ConflictingCompletion" ||
                      old_owner || old_connection || known_old;
    const bool refused=scenario=="OwnerNotNewer" || scenario=="StaleClaim";
    std::atomic<int> calls{},validations{};
    common::HttpServer service;
    service.route(common::http::verb::post,"/internal/zone-outbox-leases/validate",[&](const auto &req,const auto &) {
        auto proof=boost::json::parse(req.body()).as_object();
        ++validations;
        return common::response(common::http::status::ok,boost::json::serialize(J{{"Outcome","Valid"},
            {"FencingToken",proof.at("FencingToken")},{"ExpiresUnixMilliseconds",proof.at("ExpiresUnixMilliseconds")}}),"application/json");
    });
    auto step=[&](int index,std::string path,J expected,J response) {
        service.route(common::http::verb::post,"/api/progress/lifecycle-recovery/"+path,
            [&,index,expected=std::move(expected),response=std::move(response)](const auto &req,const auto &) {
                EXPECT_EQ(calls++,index);
                EXPECT_EQ(boost::json::parse(req.body()),expected);
                return common::response(common::http::status::ok,boost::json::serialize(response),"application/json");
            });
    };
    auto lookup=located.at("lookupRequest").as_object();
    const auto &authority=complete_request.at("ConfirmedAuthorityRecord");
    lookup["AuthorityRecord"]=authority;
    int index=0;
    if(!known_old) step(index++,"claims/current-consumer",lookup,located.at("lookupResponse").as_object());
    auto takeover=located.at("httpRequest").as_object();
    takeover["OldAuthorityRecord"]=authority;
    takeover["NewAuthorityRecord"]=authority;
    auto failure=[](std::string_view reason) {
        return J{{"Outcome",reason},{"Claim",nullptr},{"Completion",nullptr},{"Message",""}};
    };
    step(index++,"claims/takeover",takeover,failure("TerminalOnly"));
    takeover.erase("OldAuthorityRecord");
    takeover.erase("NewAuthorityRecord");
    takeover["ConfirmedAuthorityRecord"]=authority;
    step(index++,"claims/terminal-cleanup-takeover",takeover,
         refused ? failure(scenario) : racing ? failure("RecoveryNotFound") : confirmed.at("response").as_object());
    if(racing) {
        auto query=complete.at("response").as_object().at("Completion").as_object();
        query.erase("Outcome");
        query["ProtocolVersion"]=2;
        step(index++,"completions/query",std::move(query),scenario=="ConflictingCompletion" ?
             failure("CompletionConflict") : complete.at("response").as_object());
    } else if(!refused) {
        step(index++,"claims/complete",complete_request,complete.at("response").as_object());
    }

    Options config;config.max_zones=config.max_placements=2;config.gateway_id="gateway-recovery";
    config.progress_address=config.zone_manager_address="http://127.0.0.1:"+std::to_string(service.start());
    config.progress_secret=config.lease_validator_secret="service";
    LifecycleWire wire;
    bool located_ack=false,completed=false;
    wire.decode.subscribe<ZoneLifecycleRecoveryLocatedClaimAck2Packet>([&](const auto &ack){
        EXPECT_EQ(ack.claim_sidecar_sha256,std::string_view(claim.at("SidecarSha256").as_string()));
        EXPECT_EQ(ack.claim_routing_owner_fencing_token,20);
        EXPECT_EQ(ack.owner_binding_revision,ack.request_owner_binding_revision+(rotate ? 1 : 0));
        located_ack=true;
    });
    wire.decode.subscribe<ZoneLifecycleRecoveryLifecycleResultAck2Packet>([&](const auto &ack){
        EXPECT_TRUE(located_ack);
        EXPECT_EQ(ack.classification,"Completed");
        EXPECT_EQ(ack.claim_recovery_id,record->correlations.recovery_id);
        completed=true;
    });
    Ports p(wire,config);
    register_stores(p);
    NormalProgressHttp raw(config.progress_address,"test",1s,3s,1,0,[](auto,auto){ADD_FAILURE()<<"unexpected ordinary Progress call";});
    create_gather_permits(p,raw,{});register_outbox_validation(p);register_lifecycle_recovery(p);
    p.start();
    p.state.generation=1;
    auto zone=std::make_shared<ZoneConnection>();
    zone->zone_manager_id=record->original_c2.zone_id;zone->zone_name=record->original_c2.zone_name;
    zone->zone_generation=1;zone->zone_id=7;zone->host_generation=p.state.generation;zone->connection_attempt=1;
    zone->registration_reference[0]=std::byte{8};zone->peer={SocketSide::zone,test_peer(1),1};
    p.state.zones.publish_registration({"localhost",12345},zone);
    p.peer_is_connected=[](auto){return true;};p.reliable_queue=[](auto,auto,auto){return 0u;};
    SessionOwnership owner;
    for(int i=0;i<20;++i)
        ASSERT_TRUE(stores(p).session_owners->try_acquire(record->original_c2.auth_session_id,config.gateway_id,7,p.clock.utc(),30s,owner));
    ASSERT_EQ(p.receive({zone->peer,1,lnl::DeliveryMethod::reliable_ordered},request.bytes()),netpacket::ReadResult::ok);
    auto deadline=std::chrono::steady_clock::now()+2s;
    const bool expect_silence=refused || (racing && scenario!="CompletedConcurrently");
    while(std::chrono::steady_clock::now()<deadline && !completed && wire.replies.empty() &&
          !(expect_silence && validations>=2*index)) {
        p.run(Stage::lifecycle_recovery);
        std::this_thread::sleep_for(1ms);
    }
    for(int i=0;i<10;++i) {p.run(Stage::lifecycle_recovery);std::this_thread::sleep_for(1ms);}
    EXPECT_EQ(calls.load(),index);
    EXPECT_EQ(located_ack,!racing && !refused);
    EXPECT_EQ(completed,!racing && !refused);
    if(scenario=="CompletedConcurrently") {
        ASSERT_FALSE(wire.replies.empty());
        EXPECT_EQ(wire.replies.front().binding_kind,static_cast<int>(LifecycleRecoveryOwnerBindingKind::recovery_completed));
        EXPECT_EQ(wire.replies.front().recovery_id,record->correlations.recovery_id);
    } else EXPECT_TRUE(wire.replies.empty());
    p.stop();dispose_progress_gather_permits(p);service.stop();service.wait_for_handlers();
}
INSTANTIATE_TEST_SUITE_P(RecoveryWire,ConfirmedClaimRestart,
    testing::Values("Completes","CompletesAfterOwnerChange","CompletedConcurrently","OwnerNotNewer","StaleClaim","ConflictingCompletion",
                    "CompletedWithOldOwner","CompletedWithOldConnection","CompletedWithKnownOldClaim"),
    [](const auto &info){return info.param;});
}
}

namespace seamless::gateway {
TEST(RecoveryLifecycleHttp, QueueTimeoutFreesCapacityWhileEveryRequestSlotIsStillRunning) {
    using namespace std::chrono_literals;
    std::ifstream input(std::filesystem::path(__FILE__).parent_path()/"compare/recovery/lifecycle-vectors.json");
    ASSERT_TRUE(input);
    auto vector=boost::json::parse(std::string(std::istreambuf_iterator<char>(input),{})).as_array().front().as_object();
    auto request=vector.at("httpRequest").as_object();
    std::promise<void> release;
    auto released=release.get_future().share();
    std::atomic<unsigned> calls{};
    common::HttpServer service;
    service.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/checkpoint",[&](const auto &,const auto &){
        ++calls;
        released.wait_for(3s);
        return common::response(common::http::status::ok,boost::json::serialize(vector.at("response")),"application/json");
    });
    struct Sink:SendPort {
        bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override{return false;}
        void flush() override{}
    } sink;
    Options config;config.progress_address="http://127.0.0.1:"+std::to_string(service.start());config.progress_secret="service";
    Ports ports(sink,config);
    LifecycleHttp http(ports,1,1,100ms,3s);
    auto first=http.submit(LifecycleRoute::checkpoint,request);
    auto waiting=http.submit(LifecycleRoute::checkpoint,request);
    auto full=http.submit(LifecycleRoute::checkpoint,request);
    ASSERT_EQ(full.wait_for(0s),std::future_status::ready);
    EXPECT_EQ(full.get().outcome,"Busy");
    ASSERT_EQ(waiting.wait_for(1s),std::future_status::ready);
    EXPECT_EQ(waiting.get().outcome,"Busy");EXPECT_EQ(first.wait_for(0s),std::future_status::timeout);
    auto successor=http.submit(LifecycleRoute::checkpoint,request);
    release.set_value();
    EXPECT_EQ(first.get().outcome,"Ok");EXPECT_EQ(successor.get().outcome,"Ok");
    EXPECT_EQ(calls.load(),2u);
    ports.stop();service.stop();service.wait_for_handlers();
}
}

#include <seamless/gateway/recovery_http_slots.hpp>

namespace seamless::gateway {
TEST(RecoveryHttpSlots, HostStopClosesQueuedAcceptanceBeforeCancellingTheRunningCall) {
    using namespace std::chrono_literals;
    struct Sink:SendPort {
        bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override{return false;}
        void flush() override{}
    } sink;
    Ports p(sink);p.start();
    std::atomic_bool closed{},cancelled_after_close{};
    RecoveryHttpSlots slots(p,"test-recovery-transport",1,[&]{closed=true;});
    std::promise<void> entered;
    auto started=entered.get_future();
    std::promise<RecoveryHttpSlots::Rejection> rejected;
    auto waiting=rejected.get_future();
    const auto deadline=std::chrono::steady_clock::now()+2s;
    auto stop_before_locals=std::shared_ptr<void>(nullptr,[&](void *){p.stop();});
    slots.submit({[&](std::stop_token token){
        std::mutex mutex;std::condition_variable_any changed;
        std::unique_lock lock(mutex);
        entered.set_value();
        changed.wait_until(lock,token,deadline,[]{return false;});
        cancelled_after_close=token.stop_requested() && closed.load();
    },[](auto){ADD_FAILURE()<<"active call was rejected";},deadline});
    ASSERT_EQ(started.wait_for(1s),std::future_status::ready);
    slots.submit({[](auto){ADD_FAILURE()<<"queued call was sent";},[&](auto why){rejected.set_value(why);},deadline});
    p.stop();
    ASSERT_EQ(waiting.wait_for(0s),std::future_status::ready);
    EXPECT_EQ(waiting.get(),RecoveryHttpSlots::Rejection::closed);EXPECT_TRUE(cancelled_after_close);
}
}
