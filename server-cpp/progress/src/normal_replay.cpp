#include "normal_dto.hpp"
#include <seamless/progress/routes.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/aspnet_json.hpp>
#include <seamless/progress/input_rules.hpp>
#include <seamless/progress/normal_command.hpp>
#include <seamless/common/crypto.hpp>

namespace seamless::progress {
boost::json::object normal_decode_gather(const Result&,Services&,const std::string&,std::int64_t,std::int64_t);
namespace {
using namespace boost::json;
using normal_dto::text;
using I64=std::int64_t;
I64 n(const object& o,std::string_view key){return o.at(key).as_int64();}
bool guid(const std::string& id){return common::is_guid_d(id) && id!="00000000-0000-0000-0000-000000000000" && id.find_first_of("ABCDEF")==id.npos;}
object contract(bool recovered) {
    object dto{{"ProtocolVersion",2},{"UserId",""}};
    for(std::string p:{"Original","Current"}) {
        for(auto key:{"SessionEpoch","ConsumerEpoch","RoutingOwnerFencingToken"}) dto[p+key]=0;
        for(auto key:{"ConsumerClaimId","AuthSessionId","GatewayInstanceId"}) dto[p+key]="";
    }
    if(recovered) {
        for(auto key:{"CommandEpoch","Sequence","PlacementSessionEpoch"}) dto[key]=0;
        for(auto key:{"PlacementId","ZoneId","ZoneName","Operation","CommandInputHash"}) dto[key]="";
    } else dto["Command"]=normal_dto::command();
    return dto;
}
bool valid(const object& dto,bool recovered) {
    if(n(dto,"ProtocolVersion")!=2 || !valid_user(text(dto,"UserId"))) return false;
    for(std::string p:{"Original","Current"})
        if(n(dto,p+"SessionEpoch")<=0 || n(dto,p+"ConsumerEpoch")<=0 || n(dto,p+"RoutingOwnerFencingToken")<=0 ||
           !guid(text(dto,p+"AuthSessionId")) || !guid(text(dto,p+"ConsumerClaimId")) || !valid_user(text(dto,p+"GatewayInstanceId"))) return false;
    const object* cmd=recovered?&dto:dto.at("Command").if_object();
    if(!cmd || text(*cmd,"Operation")!="Gather" || n(*cmd,"CommandEpoch")<=0 || n(*cmd,"Sequence")<=0 ||
       n(*cmd,"Sequence")==std::numeric_limits<I64>::max()) return false;
    if(!recovered) {
        for(auto key:{"ItemId","RecipeId","QuestId","SkillId","GatherNodeId"}) if(!cmd->at(key).is_string() || text(*cmd,key).size()>128) return false;
        return n(*cmd,"ExpectedProgressRevision")>=0;
    }
    auto hash=text(dto,"CommandInputHash"),zone=text(dto,"ZoneId"),name=text(dto,"ZoneName");
    return n(dto,"CurrentSessionEpoch")==n(dto,"OriginalSessionEpoch") && dto.at("CurrentAuthSessionId")==dto.at("OriginalAuthSessionId") &&
        n(dto,"CurrentConsumerEpoch")>n(dto,"OriginalConsumerEpoch") && guid(text(dto,"PlacementId")) && n(dto,"PlacementSessionEpoch")==n(dto,"CurrentSessionEpoch") &&
        zone.size()<=128 && valid_user(zone) && name.size()<=128 && valid_user(name) && hash.size()==64 && hash.find_first_not_of("0123456789ABCDEF")==hash.npos;
}
object answer(const char* outcome,const char* message){return {{"Outcome",outcome},{"RecordedResponse",nullptr},{"Message",message}};}
object execute(Services& svc,const object& dto,bool recovered) {
    auto user=text(dto,"UserId");
    Param u{25,user},session{20,std::to_string(n(dto,"CurrentSessionEpoch"))},auth{2950,text(dto,"CurrentAuthSessionId")};
    auto lease=svc.pool.acquire();auto c=lease.get();Transaction tx(c,TransactionMode::read_only);
    bool entered=enter_runtime_gate(c);
    query(c,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",{{25,"trade-user:"+user}});
    svc.pool.ensure_current_generation(c,svc.generation,false);
    auto root=query(c,"SELECT progress_revision,session_epoch,last_issued_command_epoch,current_command_epoch FROM trade_proof.player_root WHERE user_id=$1;",{u});
    for(int column=0;column<4;++column) typed_field(root,0,column,{20,21,23});
    if(typed_field(root,0,1,{20,21,23})!=session.value) return answer("SessionExpired","The current session is expired.");
    auto current=query(c,"SELECT auth_session_id,session_epoch,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token FROM trade_proof.player_progress_consumer WHERE user_id=$1;",{u});
    if(typed_field(current,0,0,{2950})!=auth.value || typed_field(current,0,1,{20,21,23})!=session.value || typed_field(current,0,2,{20,21,23})!=std::to_string(n(dto,"CurrentConsumerEpoch")) ||
       typed_field(current,0,3,{2950})!=text(dto,"CurrentConsumerClaimId") || typed_field(current,0,4,{25,1042,1043})!=text(dto,"CurrentGatewayInstanceId") ||
       typed_field(current,0,5,{20,21,23})!=std::to_string(n(dto,"CurrentRoutingOwnerFencingToken")) ||
       !PQntuples(query(c,"SELECT 1 FROM trade_proof.session_registration WHERE user_id=$1 AND auth_session_id=$2 AND session_epoch=$3;",{u,auth,session}).get()) ||
       n(dto,"CurrentConsumerEpoch")<=n(dto,"OriginalConsumerEpoch") || n(dto,"OriginalSessionEpoch")>n(dto,"CurrentSessionEpoch"))
        return answer("ConsumerSuperseded","The original consumer is not proven superseded.");
    if(recovered) {
        auto placement=query(c,"SELECT session_epoch,zone_id,zone_name,state FROM trade_proof.player_zone_placement WHERE user_id=$1 AND placement_id=$2;",{u,{2950,text(dto,"PlacementId")}});
        if(typed_field(placement,0,3,{25,1042,1043})!="Active" || typed_field(placement,0,0,{20,21,23})!=session.value || typed_field(placement,0,1,{25,1042,1043})!=text(dto,"ZoneId") || typed_field(placement,0,2,{25,1042,1043})!=text(dto,"ZoneName"))
            return answer("InvalidPlacement","The active placement is not exact.");
    }
    if(!entered || !runtime_allowed(c,svc.proof)) return answer("Unavailable","Canonical progress cutover is not complete.");
    const auto& cmd=recovered?dto:dto.at("Command").as_object();
    I64 epoch=n(cmd,"CommandEpoch"),seq=n(cmd,"Sequence");
    auto row=query(c,"SELECT input_hash,operation,outcome,payload::text FROM trade_proof.normal_command_result WHERE user_id=$1 AND epoch=$2 AND sequence=$3;",
        {u,{20,std::to_string(epoch)},{20,std::to_string(seq)}});
    if(!PQntuples(row.get())) {tx.commit();return answer("NotRecorded","The normal command is not recorded.");}
    auto hash=recovered?std::optional<std::string>(text(dto,"CommandInputHash")):
        normal_command_hash({"Gather",epoch,seq,n(cmd,"ExpectedProgressRevision"),static_cast<int>(n(cmd,"SlotIndex")),n(cmd,"Count"),
            text(cmd,"ItemId"),text(cmd,"RecipeId"),static_cast<int>(n(cmd,"EquipmentSlot")),text(cmd,"QuestId"),text(cmd,"SkillId"),
            static_cast<int>(n(cmd,"LoadoutSlot")),static_cast<int>(n(cmd,"CharacterClass")),text(cmd,"GatherNodeId")});
    if(typed_field(row,0,0,{25,1042,1043})!=hash || typed_field(row,0,1,{25,1042,1043})!="Gather") return answer("IdempotencyConflict","The sequence has different input.");
    auto result=answer("Recorded","");
    result["RecordedResponse"]=normal_decode_gather(row,svc,user,epoch,seq);
    tx.commit();return result;
}
}
void register_normal_replays(common::HttpServer& server,Services& svc) {
    for(bool recovered:{false,true}) server.route(common::http::verb::post,recovered?"/api/progress/normal/recovered-gather":"/api/progress/normal/recorded-command",
        [&svc,recovered](const common::HttpRequest& req,const auto&){
            std::string utf8;
            if(auto status=read_json_body(req,utf8)) return common::response(*status);
            auto dto=contract(recovered);
            if(!normal_dto::read(utf8,dto)) return common::response(common::http::status::bad_request);
            auto result=answer("InvalidInput",recovered?"Invalid recovered Gather query.":"Invalid recorded normal command query.");
            if(valid(dto,recovered)) try {
                if(!svc.dispatcher.run(text(dto,"UserId"),[&]{result=execute(svc,dto,recovered);})) result=answer("Busy","The user queue is full.");
            } catch(const DbError&) {result=answer("Unavailable",recovered?"The result is unknown; retry the recovered Gather query.":"The result is unknown; retry the recorded query.");}
            return aspnet_json_reply(common::http::status::ok,result);
        });
}
}
