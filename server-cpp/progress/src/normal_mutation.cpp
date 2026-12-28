#include "normal_dto.hpp"
#include "normal_payload.hpp"
#include "normal_domain.hpp"
#include <seamless/progress/input_rules.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/aspnet_json.hpp>
#include <seamless/progress/normal_outbox.hpp>

namespace seamless::progress {
bool normal_gather_owner(const std::string& node,std::int64_t expected,std::int64_t active,const std::string& zone){
    return normal_domain::gather_owner(node,expected,active,zone);
}
namespace {
using namespace normal_domain;
using namespace boost::json;
const std::map<std::string,std::set<std::string>> failures{
    {"UseItem",{"InvalidState"}},{"DiscardItem",{"InvalidState","NotEnoughItems"}},{"Craft",{"UnknownRecipe","NotEnoughItems","SlotFull"}},
    {"Gather",{"Cooldown","InvalidState","UnknownItem","SlotFull"}},{"Equip",{"InvalidState","SlotFull"}},{"Unequip",{"InvalidState","SlotFull"}},
    {"Buy",{"InvalidState","UnknownItem","NotEnoughGold","SlotFull"}},{"Sell",{"InvalidState","UnknownItem","NotEnoughItems"}},
    {"SetCharacterClass",{"InvalidState","NoChange"}},{"AcceptQuest",{"UnknownQuest","InvalidState","TooManyActive"}},
    {"AbandonQuest",{"UnknownQuest","InvalidState"}},{"ClaimQuestReward",{"UnknownQuest","InvalidState","LimitReached"}},
    {"UnlockSkill",{"UnknownSkill","AlreadyLearned","LevelTooLow","ParentNotLearned","NotEnoughPoints"}},{"AssignSkillLoadout",{"InvalidSlot","UnknownSkill","Locked"}}};
bool domains_valid(const std::string& op,const array& d){
    if(op=="Craft" || op=="Gather")return d==array{"Inventory"} || d==array{"Compendium","Inventory"} || d==array{"Inventory","Quest"} || d==array{"Compendium","Inventory","Quest"};
    if(op=="Equip" || op=="Unequip")return d==array{"Equipment","Inventory"} || (op=="Equip" && d==array{"Equipment","Inventory","Quest"});
    if(op=="Buy" || op=="Sell")return d==array{"Inventory","Wallet"};
    if(op=="SetCharacterClass")return d==array{"Status"};
    if(op=="AcceptQuest" || op=="AbandonQuest")return d==array{"Quest"};
    if(op=="ClaimQuestReward")return d==array{"Quest","Status"};
    if(op=="UnlockSkill")return d==array{"Skill","Status"};
    if(op=="AssignSkillLoadout")return d==array{"Skill"};
    return d==array{"Inventory"};
}
object reply(std::string_view outcome,bool recorded,I64 epoch,I64 next,I64 rev,std::string_view message){
    return {{"Outcome",outcome},{"Recorded",recorded},{"CommandEpoch",epoch},{"NextSequence",next},{"ProgressRevision",rev},{"ChangedDomains",array{}},{"Player",nullptr},{"Message",message}};
}
void save_assets(PGconn* c,const Param& u,const Assets& a){
    query(c,"DELETE FROM trade_proof.player_equipment WHERE user_id=$1;",{u});
    query(c,"DELETE FROM trade_proof.inventory_stack WHERE user_id=$1;",{u});
    query(c,"UPDATE trade_proof.wallet SET balance=$2 WHERE user_id=$1;",{u,{20,std::to_string(a.gold)}});
    for(auto& [slot,item]:a.bag)
        query(c,"INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES($1,$2,$3,$4,$5,$6);",
              {{2950,s(item,"StackId")},u,{23,std::to_string(slot)},{25,s(item,"ItemId")},{23,std::to_string(n(item,"DefinitionVersion"))},{20,std::to_string(n(item,"Quantity"))}});
    for(auto& [slot,item]:a.equipment)
        query(c,"INSERT INTO trade_proof.player_equipment(user_id,equipment_slot,stack_id,item_definition_id,definition_version) VALUES($1,$2,$3,$4,$5);",
              {u,{23,std::to_string(slot)},{2950,s(item,"StackId")},{25,s(item,"ItemId")},{23,std::to_string(n(item,"DefinitionVersion"))}});
}
object execute(Services& svc,const object& dto,const NormalProgressCommand& cmd) {
    const auto user=s(dto,"UserId"),op=cmd.operation;
    const auto epoch=cmd.command_epoch,seq=cmd.sequence,session=n(dto,"SessionEpoch");
    auto lease=svc.pool.acquire();auto c=lease.get();Transaction tx(c);
    bool entered=enter_runtime_gate(c);
    svc.pool.ensure_current_generation(c,svc.generation);
    query(c,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",{{25,"trade-user:"+user}});
    Param u{25,user},e{20,std::to_string(epoch)},q{20,std::to_string(seq)};
    auto root=query(c,"SELECT progress_revision,session_epoch,last_issued_command_epoch,current_command_epoch FROM trade_proof.player_root WHERE user_id=$1 FOR UPDATE;",{u});
    for(int column=0;column<4;++column) typed_field(root,0,column,{20,21,23});
    if(typed_field(root,0,1,{20,21,23})!=std::to_string(session))return reply("SessionExpired",false,epoch,seq,0,"Session is expired.");
    I64 rev=std::stoll(*typed_field(root,0,0,{20,21,23}));
    if(!svc.proof && !PQntuples(query(c,"SELECT 1 FROM trade_proof.session_registration r JOIN trade_proof.player_progress_consumer c ON c.user_id=r.user_id WHERE r.user_id=$1 AND r.auth_session_id=$2 AND r.session_epoch=$3 AND c.auth_session_id=$2 AND c.session_epoch=$3 AND c.consumer_epoch=$4 AND c.consumer_claim_id=$5 AND c.gateway_instance_id=$6 AND c.routing_owner_fencing_token=$7;",
        {u,{2950,s(dto,"AuthSessionId")},{20,std::to_string(session)},{20,std::to_string(n(dto,"ConsumerEpoch"))},{2950,s(dto,"ConsumerClaimId")},{25,s(dto,"GatewayInstanceId")},{20,std::to_string(n(dto,"RoutingOwnerFencingToken"))}}).get()))
        return reply("ConsumerSuperseded",false,epoch,seq,rev,"The consumer owner is newer.");
    if(typed_field(root,0,3,{20,21,23})!=e.value)return reply("CommandEpochExpired",false,epoch,seq,rev,"Open the current epoch.");
    auto epoch_row=query(c,"SELECT closed,last_sequence,expires_at<=clock_timestamp() FROM trade_proof.command_epoch WHERE user_id=$1 AND epoch=$2 FOR UPDATE;",{u,e});
    if(typed_field(epoch_row,0,0,{16})!="f" || typed_field(epoch_row,0,2,{16})!="f")return reply("CommandEpochExpired",false,epoch,seq,rev,"Command epoch is closed.");
    I64 last=std::stoll(*typed_field(epoch_row,0,1,{20,21,23})),next=last==INT64_MAX?INT64_MIN:last+1;
    auto hash=normal_command_hash(cmd);if(!hash)throw DbError("");
    auto row=query(c,"SELECT input_hash,operation,outcome,payload::text FROM trade_proof.normal_command_result WHERE user_id=$1 AND epoch=$2 AND sequence=$3 FOR UPDATE;",{u,e,q});
    if(PQntuples(row.get())){
        tx.commit();
        if(typed_field(row,0,0,{25,1042,1043})!=hash)return reply("IdempotencyConflict",false,epoch,next,rev,"Sequence already has different input.");
        object r;
        stored_result(typed_field(row,0,3,{25,1042,1043}).value_or(""),svc.pool.schema_failure_flag(),[&](const value& raw){
            try {
                r=normal_payload::project_NormalProgressResponse(raw.as_object());
                auto outcome=s(r,"Outcome");auto& d=r.at("ChangedDomains").as_array();
                if(typed_field(row,0,1,{25,1042,1043})!=op || typed_field(row,0,2,{25,1042,1043})!=outcome || r.at("Recorded")!=true || n(r,"CommandEpoch")!=epoch || n(r,"NextSequence")!=seq+1 || n(r,"ProgressRevision")<0)return false;
                if(outcome!="Ok")return (outcome=="StaleRevision" || outcome=="LimitExceeded" || failures.at(op).contains(outcome)) && d.empty() && r.at("Player").is_null();
                auto& player=r.at("Player").as_object();
                return domains_valid(op,d) && s(player,"UserId")==user && n(player,"ProgressRevision")==n(r,"ProgressRevision") && player.at("CatalogVersion")==svc.catalogs.item_catalog.catalog_version && s(player,"CatalogFingerprint")==svc.fingerprint;
            }catch(const std::exception&){return false;}
        });
        return r;
    }
    if(PQntuples(query(c,"SELECT 1 FROM trade_proof.command_result WHERE user_id=$1 AND epoch=$2 AND sequence=$3;",{u,e,q}).get()))return reply("IdempotencyConflict",false,epoch,next,rev,"Trade consumed this sequence.");
    if(!entered || !runtime_allowed(c,svc.proof))return reply("Unavailable",false,epoch,seq,rev,"Canonical progress cutover is not complete.");
    if(next!=seq)return reply("SequenceOutOfOrder",false,epoch,next,rev,"Use the next sequence.");
    if(!normal_has_outbox_capacity(c,user))return reply("OutboxBackpressure",false,epoch,seq,rev,"Refresh and acknowledge the committed snapshot before retrying.");
    auto advance=[&]{query(c,"UPDATE trade_proof.command_epoch SET last_sequence=$3 WHERE user_id=$1 AND epoch=$2;",{u,e,q});};
    auto save=[&](const object& result){
        query(c,"INSERT INTO trade_proof.normal_command_result(user_id,epoch,sequence,input_hash,operation,outcome,payload) VALUES($1,$2,$3,$4,$5,$6,CAST($7 AS jsonb));",
              {u,e,q,{25,*hash},{25,op},{25,s(result,"Outcome")},{25,serialize(result)}});
    };
    auto reject=[&](const std::string& outcome,std::string_view message){
        auto r=reply(outcome,true,epoch,seq+1,rev,message);advance();save(r);tx.commit();return r;
    };
    if(cmd.expected_progress_revision!=rev)return reject("StaleRevision","Saved revision differs.");
    if(!svc.dispatcher.accept_mutation(user,op))return reply("Busy",false,epoch,seq,rev,"Rate limit exceeded.");
    if(rev==INT64_MAX)return reject("LimitExceeded","Command rejected.");
    Assets assets(normal_load_assets(c,svc,user));
    auto before=assets.totals();auto valid=[&](const PlayerProgress& p){return normal_valid_progress(p,svc.catalogs);};
    auto state=load_player(c,user,valid);if(!state){svc.pool.mark_catalog_invalid();throw DbError("");}
    if(op=="Gather"){
        if(town_enabled()){
            auto placement=query(c,"SELECT session_epoch,zone_name FROM trade_proof.player_zone_placement WHERE user_id=$1 AND state='Active' FOR UPDATE;",{u});
            int count=PQntuples(placement.get());
            bool owns=count==1 && normal_gather_owner(cmd.gather_node_id,session,std::stoll(*typed_field(placement,0,0,{20,21,23})),*typed_field(placement,0,1,{25,1042,1043}));
            if(!owns && !(count==0 && !gameshared::find_starter_town_gather(cmd.gather_node_id)))return reject("InvalidState","Gather node does not belong to the active placement.");
        }
        if(PQntuples(query(c,"SELECT 1 FROM trade_proof.player_gather_cooldown WHERE user_id=$1 AND gather_node_id=$2 AND next_available_at>clock_timestamp();",{u,{25,cmd.gather_node_id}}).get()))return reject("Cooldown","Gathering is on cooldown.");
    }
    auto effect=normal_domain::apply(cmd,assets,*state,svc.catalogs);
    if(effect.outcome!="Ok")return reject(effect.outcome,"Command rejected.");
    if(effect.aggregate)save_player(c,user,*state,valid);
    else {
        save_assets(c,u,assets);
        if(!effect.kind.empty() && normal_quest_event(*state,svc.catalogs,effect.kind.c_str(),effect.target)){
            save_player(c,user,*state,valid);effect.domains.insert("Quest");
        }
    }
    if(op=="Gather"){
        query(c,"DELETE FROM trade_proof.player_gather_cooldown WHERE user_id=$1 AND next_available_at<=clock_timestamp();",{u});
        query(c,"INSERT INTO trade_proof.player_gather_cooldown(user_id,gather_node_id,next_available_at) VALUES($1,$2,clock_timestamp()+interval '2 seconds') ON CONFLICT(user_id,gather_node_id) DO UPDATE SET next_available_at=EXCLUDED.next_available_at;",{u,{25,cmd.gather_node_id}});
    }
    if(!effect.discovered.empty()){
        auto item=svc.catalogs.item_catalog.find(effect.discovered);
        if(item && std::string_view(PQcmdTuples(query(c,"INSERT INTO trade_proof.player_discovered_item(user_id,item_definition_id,definition_version) VALUES($1,$2,$3) ON CONFLICT DO NOTHING;",{u,{25,effect.discovered},{23,std::to_string(item->definition_version)}}).get()))=="1") effect.domains.insert("Compendium");
    }
    ++rev;query(c,"UPDATE trade_proof.player_root SET progress_revision=$2 WHERE user_id=$1;",{u,{20,std::to_string(rev)}});advance();
    auto r=reply("Ok",true,epoch,seq+1,rev,"");
    r["Player"]=normal_load_snapshot(c,svc,user);for(auto& domain:effect.domains)r["ChangedDomains"].as_array().emplace_back(domain);
    save(r);normal_enqueue_invalidation(c,user,rev,op,std::nullopt);tx.commit();
    audit_command(user,epoch,seq,rev,before,assets.totals());return r;
}
}
void register_normal_mutation(common::HttpServer& server,Services& svc) {
    server.route(common::http::verb::post,"/api/progress/normal/command",[&](const common::HttpRequest& req,const auto&){
        object dto{{"UserId",""},{"ProtocolVersion",1},{"SessionEpoch",0},{"AuthSessionId",""},{"ConsumerEpoch",0},{"ConsumerClaimId",""},{"GatewayInstanceId",""},{"RoutingOwnerFencingToken",0},{"Command",normal_dto::command()}};
        std::string utf8;
        if(auto status=read_json_body(req,utf8)) return common::response(*status);
        if(!normal_dto::read(utf8,dto))return common::response(common::http::status::bad_request);
        NormalProgressCommand cmd;auto obj=dto.at("Command").if_object();
        if(obj){auto& o=*obj;cmd={s(o,"Operation"),n(o,"CommandEpoch"),n(o,"Sequence"),n(o,"ExpectedProgressRevision"),static_cast<int>(n(o,"SlotIndex")),n(o,"Count"),s(o,"ItemId"),s(o,"RecipeId"),static_cast<int>(n(o,"EquipmentSlot")),s(o,"QuestId"),s(o,"SkillId"),static_cast<int>(n(o,"LoadoutSlot")),static_cast<int>(n(o,"CharacterClass")),s(o,"GatherNodeId")};}
        auto guid=[&](const char* key){auto id=s(dto,key);return common::is_guid_d(id) && id!="00000000-0000-0000-0000-000000000000" && id.find_first_of("ABCDEF")==id.npos;};
        bool valid=svc.proof?n(dto,"ProtocolVersion")==1 && dto.at("AuthSessionId")=="" && dto.at("ConsumerClaimId")=="" && dto.at("GatewayInstanceId")=="" && !n(dto,"ConsumerEpoch") && !n(dto,"RoutingOwnerFencingToken"):
            n(dto,"ProtocolVersion")==2 && guid("AuthSessionId") && guid("ConsumerClaimId") && valid_user(s(dto,"GatewayInstanceId")) && n(dto,"ConsumerEpoch")>0 && n(dto,"RoutingOwnerFencingToken")>0;
        if(obj)for(auto k:{"ItemId","RecipeId","QuestId","SkillId","GatherNodeId"})valid=valid && obj->at(k).is_string() && obj->at(k).as_string().size()<=128;
        auto result=reply("InvalidInput",false,cmd.command_epoch,cmd.sequence,0,"Invalid normal command.");
        if(valid && valid_user(s(dto,"UserId")) && n(dto,"SessionEpoch")>0 && cmd.command_epoch>0 && cmd.sequence>0 && cmd.sequence<INT64_MAX && cmd.expected_progress_revision>=0 && failures.contains(cmd.operation)){
            try {if(!svc.dispatcher.run(s(dto,"UserId"),[&]{result=execute(svc,dto,cmd);}))result=reply("Busy",false,cmd.command_epoch,cmd.sequence,0,"The user queue is full.");}
            catch(const DbError&){svc.metrics.save_failures.add(1,{"normal_command"});result=reply("Unavailable",false,cmd.command_epoch,cmd.sequence,0,"The result is unknown; retry the same command.");}
        }
        return aspnet_json_reply(common::http::status::ok,result);
    });
}
}
