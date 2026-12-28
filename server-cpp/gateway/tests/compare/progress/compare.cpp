#include <iostream>
#include <seamless/gateway/progress_json.hpp>
#include <seamless/gateway/progress_recorded.hpp>
#include <seamless/gateway/progress_read.hpp>
using namespace seamless::gateway;
int main() {
    const std::string auth="00000000-0000-0000-0000-000000000011", claim="00000000-0000-0000-0000-000000000012";
    std::cout<<normal_session_body("斑😀\"&'+<>\x60\\\t",auth,claim,"gateway-a",INT64_MAX)<<'\n';
    auto snapshot=boost::json::parse(R"({"Quests":[{"QuestId":"quest"}],"UserId":"alice","CatalogVersion":1,"Status":{"Level":1},"CatalogFingerprint":"catalog"})");
    std::cout<<boost::json::serialize(decode_player_snapshot(snapshot.as_object()).fields)<<'\n';
    RemoteProgressConsumer current{"alice",auth,3,5,claim,"gw",7}, original=current;
    --original.consumer_epoch; --original.routing_owner_fencing_token;
    seamless::gameshared::NormalProgressCommand cmd;
    cmd.operation="Gather"; cmd.command_epoch=3; cmd.sequence=5; cmd.expected_progress_revision=2; cmd.gather_node_id="鉱石";
    std::cout<<read_body(ProgressRead::invalidations,current,0)<<'\n'
             <<read_body(ProgressRead::ack,current,15)<<'\n'
             <<read_body(ProgressRead::player,current,0)<<'\n'
             <<normal_command_body(current,frozen_command_json(cmd))<<'\n'
             <<recorded_query_body({current,original,cmd}).value()<<'\n'
             <<recorded_query_body({current,original,RecoveredGatherQuery{claim,"zone-a","Town",3,3,5,"Gather",std::string(64,'A')}}).value()<<'\n';
}
