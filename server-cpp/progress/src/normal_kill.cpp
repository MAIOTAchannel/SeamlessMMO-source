#include <seamless/progress/routes.hpp>
#include <seamless/progress/input_rules.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/aspnet_json.hpp>
#include <seamless/common/crypto.hpp>
#include "normal_dto.hpp"
#include <limits>
#include "normal_payload.hpp"

namespace seamless::progress {
namespace {
using namespace boost::json;
using I64=std::int64_t;
object reward_response(std::string_view id,std::string_view outcome,std::string_view message) {
    return {{"Outcome",outcome},{"Recorded",false},{"EventId",id},{"ProgressRevision",0},{"ExperienceGranted",0},
            {"EnemyKillCount",0},{"DropItemId",""},{"DropGranted",false},{"Status",nullptr},{"Inventory",array{}},{"Message",message}};
}
std::string reward_hash(const std::string& user,I64 epoch,const std::string& enemy) {
    std::string data;
    auto number=[&](std::uint64_t n,int bytes){while(bytes--) data.push_back(static_cast<char>(n>>(8*bytes)));};
    auto string=[&](const std::string& s){number(s.size(),4);data+=s;};
    number(1,4);string(user);number(static_cast<std::uint64_t>(epoch),8);string(enemy);
    auto digest=common::sha256(data);
    if(!digest) throw DbError("");
    constexpr char hex[]="0123456789abcdef";
    std::string result;
    for(unsigned char c:*digest){result+=hex[c>>4];result+=hex[c&15];}
    return result;
}
const object* find_definition(const object& catalog,const char* collection,const char* key,const std::string& id) {
    for(const auto& v:catalog.at(collection).as_array()) if(v.as_object().at(key)==value(id)) return &v.as_object();
    return nullptr;
}
template<class T=I64>
T number(const Result& rows,int row,int col) {
    auto n=std::stoll(typed_field(rows,row,col,{20,21,23}).value());
    if(!std::in_range<T>(n)) throw std::overflow_error("Integer field is outside its DTO range");
    return static_cast<T>(n);
}
Param numeric(I64 n,Oid type=20){return {type,std::to_string(n)};}
void require_user_catalog(Services& svc,PGconn* c,const Param& user) {
    auto matches=[&](const Result& rows,int i) -> const gameshared::ItemDefinition* {
        auto d=svc.catalogs.item_catalog.find(typed_field(rows,i,0,{25,1042,1043}).value());
        return d && d->definition_version==number<std::int32_t>(rows,i,1)?d:nullptr;
    };
    auto invalid=[&] {svc.pool.mark_catalog_invalid();throw DbError("");};
    auto stacks=query(c,"SELECT item_definition_id,definition_version,quantity,slot_no FROM trade_proof.inventory_stack WHERE user_id=$1;",{user});
    for(int i=0;i<PQntuples(stacks.get());++i) {
        auto d=matches(stacks,i);
        if(!d || number(stacks,i,2)<1 || number(stacks,i,2)>d->max_stack ||
           number<std::int32_t>(stacks,i,3)<0 || number<std::int32_t>(stacks,i,3)>=24) invalid();
    }
    auto equipment=query(c,"SELECT item_definition_id,definition_version,equipment_slot FROM trade_proof.player_equipment WHERE user_id=$1;",{user});
    for(int i=0;i<PQntuples(equipment.get());++i) {
        auto d=matches(equipment,i);auto slot=number<std::int16_t>(equipment,i,2);
        if(!d || slot<0 || slot>2 || d->category!=gameshared::ItemCategory::equipment ||
           !d->equip_slot || static_cast<int>(*d->equip_slot)!=slot) invalid();
    }
    auto discovered=query(c,"SELECT item_definition_id,definition_version FROM trade_proof.player_discovered_item WHERE user_id=$1;",{user});
    for(int i=0;i<PQntuples(discovered.get());++i) if(!matches(discovered,i)) invalid();
}
object apply_reward(Services& svc,PGconn* c,const std::string& user,const std::string& id,
                    I64 epoch,const std::string& enemy,const std::string& hash) {
    Param u{25,user}, e{25,enemy};
    auto fail=[&](auto outcome,auto message){return reward_response(id,outcome,message);};
    auto root=query(c,"SELECT progress_revision,session_epoch FROM trade_proof.player_root WHERE user_id=$1 FOR UPDATE;",{u});
    if(!PQntuples(root.get())) return fail("PlayerNotRegistered","The player has no canonical Progress record.");
    I64 revision=number(root,0,0);
    if(number(root,0,1)!=epoch) return fail("SessionExpired","The session has been superseded.");
    auto reward=find_definition(svc.catalogs.rewards,"rewards","enemyId",enemy);
    if(!reward) return fail("UnknownEnemy","The authoritative reward catalog has no matching enemy.");
    if(revision==std::numeric_limits<I64>::max()) return fail("LimitReached","The progress revision limit was reached.");
    auto status=query(c,"SELECT level,experience_within_level,unspent_skill_points,character_class FROM trade_proof.player_status WHERE user_id=$1 FOR UPDATE;",{u});
    if(!PQntuples(status.get())) {svc.pool.schema_failure_flag()=true;throw DbError("42804");}
    auto character_class=number<std::int16_t>(status,0,3);
    if(character_class<0 || character_class>3) {svc.pool.schema_failure_flag()=true;throw DbError("42804");}
    I64 level=number<std::int32_t>(status,0,0),xp=number(status,0,1),points=number<std::int32_t>(status,0,2);
    require_user_catalog(svc,c,u);
    auto kills=query(c,"SELECT kill_count FROM trade_proof.enemy_kill_count WHERE user_id=$1 AND enemy_id=$2 FOR UPDATE;",{u,e});
    if(PQntuples(kills.get()) && PQftype(kills.get(),0)!=23) {
        svc.pool.schema_failure_flag()=true;
        throw DbError("42804");
    }
    I64 count=PQntuples(kills.get())?number<std::int32_t>(kills,0,0):0;
    I64 grant=reward->at("experience").as_int64();
    if(xp>1000000000000LL-grant || count>=1000000000) return fail("LimitReached","A progress value reached its supported limit.");
    xp+=grant;
    while(xp>=100*level) {
        xp-=100*level;++level;++points;
        if(level>1000000 || points>1000000) return fail("LimitReached","The status limit was reached.");
    }
    auto stacks=query(c,"SELECT stack_id,slot_no,item_definition_id,definition_version,quantity FROM trade_proof.inventory_stack WHERE user_id=$1 ORDER BY slot_no FOR UPDATE;",{u});
    array inventory;
    for(int i=0;i<PQntuples(stacks.get());++i)
        inventory.emplace_back(object{{"StackId",*typed_field(stacks,i,0,{2950})},{"Slot",number<std::int32_t>(stacks,i,1)},{"ItemId",*typed_field(stacks,i,2,{25,1042,1043})},{"DefinitionVersion",number<std::int32_t>(stacks,i,3)},{"Quantity",number(stacks,i,4)}});
    bool granted=false;
    std::string item;
    if(auto drop=reward->if_contains("dropItemId");drop && drop->is_string() && !drop->as_string().empty()) {
        item=drop->as_string();
        I64 version=reward->at("dropDefinitionVersion").as_int64();
        for(auto& v:inventory) {
            auto& stack=v.as_object();
            if(stack.at("ItemId")==value(item) && stack.at("DefinitionVersion")==version &&
               stack.at("Quantity").as_int64()<reward->at("dropMaxStack").as_int64()) {
                ++stack.at("Quantity").as_int64();granted=true;break;
            }
        }
        if(!granted) for(int slot=0;slot<24;++slot) {
            auto position=std::find_if(inventory.begin(),inventory.end(),[&](const value& v){return v.as_object().at("Slot").as_int64()>=slot;});
            if(position!=inventory.end() && position->as_object().at("Slot")==slot) continue;
            auto stack_id=common::make_guid();if(!stack_id) throw DbError("");
            inventory.insert(position,object{{"StackId",*stack_id},{"Slot",slot},{"ItemId",item},{"DefinitionVersion",version},{"Quantity",1}});
            granted=true;break;
        }
    }
    ++revision;++count;
    query(c,"UPDATE trade_proof.player_status SET level=$1,experience_within_level=$2,unspent_skill_points=$3 WHERE user_id=$4;",{numeric(level,23),numeric(xp),numeric(points,23),u});
    query(c,"INSERT INTO trade_proof.enemy_kill_count(user_id,enemy_id,kill_count) VALUES($1,$2,1) ON CONFLICT(user_id,enemy_id) DO UPDATE SET kill_count=$3;",{u,e,numeric(count,23)});
    query(c,"UPDATE trade_proof.player_root SET progress_revision=$1 WHERE user_id=$2;",{numeric(revision),u});
    if(granted) {
        query(c,"DELETE FROM trade_proof.inventory_stack WHERE user_id=$1;",{u});
        for(const auto& v:inventory) {
            const auto& s=v.as_object();
            query(c,"INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES($1,$2,$3,$4,$5,$6);",
                  {{2950,std::string(s.at("StackId").as_string())},u,numeric(s.at("Slot").as_int64(),23),{25,std::string(s.at("ItemId").as_string())},numeric(s.at("DefinitionVersion").as_int64(),23),numeric(s.at("Quantity").as_int64())});
        }
    }
    auto response=reward_response(id,granted?"Applied":"AppliedWithoutDrop","");
    response["Recorded"]=true;response["ProgressRevision"]=revision;response["ExperienceGranted"]=grant;response["EnemyKillCount"]=count;
    response["DropItemId"]=item;response["DropGranted"]=granted;
    response["Status"]=object{{"Level",level},{"Experience",xp},{"UnspentSkillPoints",points},{"CharacterClass",character_class}};
    response["Inventory"]=std::move(inventory);
    query(c,"INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload) VALUES($1,$2,$3,$4,CAST($5 AS jsonb));",
          {{2950,id},u,{25,hash},{25,std::string(response.at("Outcome").as_string())},{25,serialize(response)}});
    return response;
}
object execute_kill(Services& svc,const std::string& user,const std::string& id,I64 epoch,const std::string& enemy) {
    auto lease=svc.pool.acquire();auto c=lease.get();Transaction tx(c);
    bool entered=enter_runtime_gate(c);
    svc.pool.ensure_current_generation(c,svc.generation);
    for(auto& key:{"progress-event:"+id,"trade-user:"+user})
        query(c,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",{{25,key}});
    std::string hash=reward_hash(user,epoch,enemy);
    auto row=query(c,"SELECT user_id,input_hash,outcome,payload::text,event_kind,response_kind,response_version FROM trade_proof.reward_event_result WHERE event_id=$1 FOR UPDATE;",{{2950,id}});
    if(PQntuples(row.get())) {
        const auto response_version=number<std::int32_t>(row,0,6);
        if(typed_field(row,0,1,{25,1042,1043})!=hash) return reward_response(id,"IdempotencyConflict","The event ID was already used with different input.");
        if(typed_field(row,0,0,{25,1042,1043})!=user || typed_field(row,0,4,{25,1042,1043})!="EnemyKilled" || typed_field(row,0,5,{25,1042,1043})!="KillRewardResponse" || response_version!=1) {
            svc.pool.schema_failure_flag()=true;
            return reward_response(id,"Unavailable","The stored result is unavailable.");
        }
        auto reward=find_definition(svc.catalogs.rewards,"rewards","enemyId",enemy);
        auto replay=reward_response("","","");
        stored_result(typed_field(row,0,3,{25,1042,1043}).value_or(""),svc.pool.schema_failure_flag(),[&](const value& body){
            try {
                const auto& raw=body.as_object();auto outcome=typed_field(row,0,2,{25,1042,1043}).value();
                for(auto& member:replay) if(auto v=raw.if_contains(member.key()))member.value()=*v;
                const auto& o=replay;
                auto drop=reward?reward->if_contains("dropItemId"):nullptr;
                if(!reward || (outcome!="Applied" && outcome!="AppliedWithoutDrop") || o.at("Outcome")!=value(outcome) ||
                   o.at("Recorded")!=true || o.at("EventId")!=value(id) || o.at("ProgressRevision").as_int64()<=0 ||
                   o.at("ExperienceGranted")!=reward->at("experience") || o.at("EnemyKillCount").as_int64()<=0 ||
                   o.at("DropItemId")!=(drop?*drop:value("")) || o.at("DropGranted")!=(outcome=="Applied")) return false;
                if(!o.at("Message").is_null() && !o.at("Message").is_string())return false;
                auto s=normal_payload::project_ProgressStatusSnapshot(o.at("Status").as_object());
                if(s.at("Level").as_int64()<=0 || s.at("Experience").as_int64()<0 || s.at("UnspentSkillPoints").as_int64()<0 ||
                   s.at("CharacterClass").as_int64()<0 || s.at("CharacterClass").as_int64()>3) return false;
                replay["Status"]=std::move(s);
                array inventory;
                for(const auto& v:o.at("Inventory").as_array()) {
                    if(v.is_null())inventory.emplace_back(nullptr);
                    else inventory.emplace_back(normal_payload::project_ProgressInventoryStack(v.as_object()));
                }
                replay["Inventory"]=std::move(inventory);
                return true;
            } catch(const std::exception&) {return false;}
        });
        return replay;
    }
    if(!entered || !runtime_allowed(c,svc.proof)) return reward_response(id,"Unavailable","Progress runtime is unavailable.");
    if(!svc.proof || !svc.isolated_reward_proof) return reward_response(id,"LegacyProtocolDisabled","New version 1 rewards require isolated proof mode.");
    auto response=apply_reward(svc,c,user,id,epoch,enemy,hash);
    if(response.at("Recorded")==true) tx.commit();
    return response;
}
}
void register_normal_kill(common::HttpServer& server,Services& svc) {
    server.route(common::http::verb::post,"/api/progress/rewards/kill",[&svc](const common::HttpRequest& http,const auto&){
        std::string utf8;
        if(auto status=read_json_body(http,utf8)) return common::response(*status);
        object dto{{"ProtocolVersion",1},{"EventId",""},{"UserId",""},{"SessionEpoch",0},{"EnemyId",""}};
        if(!normal_dto::read(utf8,dto)) return common::response(common::http::status::bad_request);
        std::string id=dto.at("EventId").is_string()?std::string(dto.at("EventId").as_string()):"";
        if(!valid_kill_reward(dto)) return aspnet_json_reply(common::http::status::bad_request,reward_response(id,"InvalidInput","Invalid kill reward request."));
        id=parse_guid(id).value();std::string user(dto.at("UserId").as_string()),enemy(dto.at("EnemyId").as_string());
        auto response=reward_response(id,"Busy","The per-user queue is full; retry the same event.");
        try {svc.dispatcher.run(user,[&]{response=execute_kill(svc,user,id,dto.at("SessionEpoch").as_int64(),enemy);});}
        catch(const DbError&) {svc.metrics.save_failures.add(1,{"kill_reward"});response=reward_response(id,"Unavailable","The result is unknown; retry the same event.");}
        catch(const std::overflow_error&) {response=reward_response(id,"LimitReached","A progress value reached its supported limit.");}
        return aspnet_json_reply(common::http::status::ok,response);
    });
}
}
