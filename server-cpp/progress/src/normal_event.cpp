#include <seamless/progress/normal_events.hpp>
#include <seamless/progress/normal_outbox.hpp>
#include <seamless/progress/normal_snapshot.hpp>
#include <seamless/progress/input_rules.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/aspnet_json.hpp>
#include <seamless/progress/audit.hpp>
#include <seamless/common/crypto.hpp>
#include "normal_payload.hpp"
#include "normal_domain.hpp"
#include "normal_dto.hpp"

namespace seamless::progress {
namespace {
using namespace boost::json;
using normal_dto::text;
object response(std::string_view outcome,const std::string& event){
    return {{"Outcome",outcome},{"Recorded",false},{"EventId",event},{"ProgressRevision",0},{"ChangedDomains",array{}},{"Player",nullptr},{"Message",""}};
}
const object* lookup(const object& catalog,const char* collection,const char* key,const std::string& id) {
    for(auto& v:catalog.at(collection).as_array()) if(v.as_object().at(key)==value(id)) return &v.as_object();
    return nullptr;
}
bool quest_event(PlayerProgress& p,const Catalogs& catalogs,const char* kind,const std::string& target) {
    bool changed=false;
    for(auto& [id,q]:p.quests) {
        if(q.status!=1) continue;
        auto def=lookup(catalogs.quests,"quests","id",id);if(!def) continue;
        const auto& objectives=def->at("objectives").as_array();bool full=true,advanced=false;
        for(std::size_t i=0;i<objectives.size();++i) {
            auto& o=objectives[i].as_object();auto required=o.at("requiredCount").as_int64();
            if(boost::beast::iequals(o.at("kind").as_string(),kind) && o.at("targetId")==value(target) && q.objectives[i]<required) {
                ++q.objectives[i];advanced=true;
            }
            full=full && q.objectives[i]>=required;
        }
        if(advanced) {changed=true;if(full)q.status=2;}
    }
    return changed;
}
object execute(Services& svc,const object& dto,const NormalEventAuthority* authority) {
    const auto user=text(dto,"UserId"),event=text(dto,"EventId"),kind=text(dto,"EventKind"),placement=text(dto,"PlacementId"),enemy=text(dto,"EnemyId");
    const auto seq=dto.at("EventSequence").as_int64();
    Param u{25,user},id{2950,event},pid{2950,placement},sequence{20,std::to_string(seq)};
    auto fail=[&](const char* outcome){return response(outcome,event);};
    try {
        auto lease=svc.pool.acquire();auto c=lease.get();Transaction tx(c);
        bool entered=enter_runtime_gate(c);
        svc.pool.ensure_current_generation(c,svc.generation);
        for(auto& key:{"progress-event:"+event,"trade-user:"+user})
            query(c,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",{{25,key}});
        if(authority && !authority->authorize(c)) return fail("Unavailable");
        object identity{{"Domain","progress-server-event-v2"}};
        for(auto key:{"ProtocolVersion","EventKind","UserId","SessionEpoch","PlacementId","EventSequence","ZoneId","TransferId","EnemyId"}) identity[key]=dto.at(key);
        auto digest=common::sha256(json_reply(common::http::status::ok,identity).body());
        if(!digest) throw DbError("");
        std::string hash;constexpr char hex[]="0123456789ABCDEF";
        for(unsigned char b:*digest){hash+=hex[b>>4];hash+=hex[b&15];}
        auto row=query(c,"SELECT user_id,input_hash,outcome,event_kind,response_kind,response_version,placement_id,event_sequence,payload::text FROM trade_proof.reward_event_result WHERE event_id=$1 FOR UPDATE;",{id});
        if(PQntuples(row.get())) {
            if(typed_field(row,0,1,{25,1042,1043})!=hash) return fail("IdempotencyConflict");
            if(typed_field(row,0,0,{25,1042,1043})!=user || typed_field(row,0,3,{25,1042,1043})!=kind || typed_field(row,0,4,{25,1042,1043})!="ProgressServerEventResponse" || typed_field(row,0,5,{20,21,23})!="2" || typed_field(row,0,6,{2950})!=placement || typed_field(row,0,7,{20,21,23})!=sequence.value){
                svc.pool.schema_failure_flag()=true;return fail("Unavailable");
            }
            auto replay=response("","");
            stored_result(typed_field(row,0,8,{25,1042,1043}).value(),svc.pool.schema_failure_flag(),[&](const value& raw){
                try {
                    for(auto& m:replay)if(auto v=raw.as_object().if_contains(m.key()))m.value()=*v;
                    const auto& o=replay;
                    if(!o.at("Message").is_null() && !o.at("Message").is_string())return false;
                    auto outcome=text(o,"Outcome");auto& domains=o.at("ChangedDomains").as_array();auto& player=o.at("Player");
                    bool needs=outcome=="Ok" || outcome=="NoChange";
                    if(outcome!=typed_field(row,0,2,{25,1042,1043}) || o.at("Recorded")!=true || o.at("EventId")!=value(event) || o.at("ProgressRevision").as_int64()<0 ||
                       needs!=player.is_object() || (!needs && !player.is_null()) || (outcome!="Ok" && !domains.empty())) return false;
                    if(outcome!="Ok" && outcome!="PlacementNotRegistered" && outcome!="PlacementMismatch" && outcome!="PlacementInactive" && outcome!="LimitReached" &&
                       !(kind=="ZoneVisited" && outcome=="NoChange") && !(kind=="EnemyKilled" && outcome=="UnknownEnemy")) return false;
                    if(needs) {
                        auto snap=normal_payload::project_PlayerSnapshot(player.as_object());
                        if(snap.at("UserId")!=value(user) || snap.at("ProgressRevision")!=o.at("ProgressRevision") ||
                           snap.at("CatalogVersion")!=svc.catalogs.item_catalog.catalog_version || snap.at("CatalogFingerprint")!=value(svc.fingerprint)) return false;
                        replay["Player"]=std::move(snap);
                    }
                    if(outcome!="Ok")return true;
                    if(kind=="ZoneVisited") return domains==array{"Quest"};
                    auto reward=lookup(svc.catalogs.rewards,"rewards","enemyId",enemy);if(!reward)return false;
                    std::set<std::string> names;array ordered;
                    for(auto& d:domains){std::string name(d.as_string());if(name!="Compendium" && name!="Inventory" && name!="Quest" && name!="Status") return false;names.insert(name);}
                    for(auto& name:names)ordered.emplace_back(name);
                    return ordered==domains && names.contains("Compendium") && names.contains("Status")== (reward->at("experience").as_int64()>0);
                } catch(const std::exception&) {return false;}
            });
            if(authority && !authority->authorize(c)) return fail("Unavailable");
            return replay;
        }
        if(!entered || svc.proof || !runtime_allowed(c,false)) return fail("Unavailable");
        auto rev=typed_field(query(c,"SELECT progress_revision FROM trade_proof.player_root WHERE user_id=$1 FOR UPDATE;",{u}),0,0,{20});
        if(!rev)return fail("PlayerNotRegistered");
        if(PQntuples(query(c,"SELECT 1 FROM trade_proof.reward_event_result WHERE user_id=$1 AND placement_id=$2 AND event_sequence=$3;",{u,pid,sequence}).get())) return fail("IdempotencyConflict");
        auto revision=std::stoll(*rev);
        auto result=fail("PlacementNotRegistered");result["ProgressRevision"]=revision;
        auto pl=query(c,"SELECT session_epoch,zone_id,state,final_event_sequence,zone_name FROM trade_proof.player_zone_placement WHERE user_id=$1 AND placement_id=$2 FOR UPDATE;",{u,pid});
        bool active=false;std::vector<ItemAcquisition> acquired;
        if(PQntuples(pl.get())) {
            if(typed_field(pl,0,0,{20,21,23})!=std::to_string(dto.at("SessionEpoch").as_int64()) || typed_field(pl,0,1,{25,1042,1043})!=text(dto,"ZoneId")) result["Outcome"]="PlacementMismatch";
            else if(typed_field(pl,0,2,{25,1042,1043})=="Active" || (typed_field(pl,0,2,{25,1042,1043})=="Closed" && typed_field(pl,0,3,{20,21,23}) && seq<=std::stoll(*typed_field(pl,0,3,{20,21,23})))) active=true;
            else result["Outcome"]="PlacementInactive";
        }
        if(active) {
            auto before=normal_load_snapshot(c,svc,user);
            auto valid=[&](const PlayerProgress& p){return normal_valid_progress(p,svc.catalogs);};
            auto state=load_player(c,user,valid);
            if(!state){svc.pool.mark_catalog_invalid();throw DbError("");}
            std::set<std::string> domains;
            std::optional<object> drop;bool existing=false;
            if(kind=="EnemyKilled") {
                auto d=lookup(svc.catalogs.rewards,"rewards","enemyId",enemy);
                if(!d) result["Outcome"]="UnknownEnemy";
                else {
                    if(auto item=d->if_contains("dropItemId");item && item->is_string() && *item!="") {
                        auto version=d->at("dropDefinitionVersion").as_int64();std::set<int> occupied;
                        for(auto& v:before.at("Inventory").as_array()) {
                            auto& s=v.as_object();occupied.insert(static_cast<int>(s.at("Slot").as_int64()));
                            if(s.at("ItemId")==*item && s.at("DefinitionVersion")==version && s.at("Quantity").as_int64()<d->at("dropMaxStack").as_int64()){
                                drop=s;++drop->at("Quantity").as_int64();existing=true;break;
                            }
                        }
                        if(!drop) for(int slot=0;slot<24;++slot) if(!occupied.contains(slot)) {
                            auto stack=common::make_guid();if(!stack)throw DbError("");
                            drop=object{{"StackId",*stack},{"ItemId",*item},{"DefinitionVersion",version},{"Slot",slot},{"Quantity",1}};break;
                        }
                    }
                    const auto* item=drop?svc.catalogs.item_catalog.find(text(*drop,"ItemId")):nullptr;
                    auto effect=normal_domain::enemy_killed(*state,svc.catalogs,enemy,d->at("experience").as_int64(),item);
                    result["Outcome"]=effect.outcome;
                    domains=std::move(effect.domains);
                    if(drop && !domains.empty()) {
                        domains.insert("Inventory");
                        acquired.push_back({text(*drop,"ItemId"),static_cast<int>(drop->at("DefinitionVersion").as_int64()),1});
                    }
                }
            } else if(quest_event(*state,svc.catalogs,"visitZone",*typed_field(pl,0,4,{25,1042,1043}))){domains.insert("Quest");result["Outcome"]="Ok";}
            else {result["Outcome"]="NoChange";result["Player"]=std::move(before);}
            if(!domains.empty() && revision==std::numeric_limits<std::int64_t>::max()){domains.clear();acquired.clear();result["Outcome"]="LimitReached";}
            if(!domains.empty()) {
                if(!normal_has_outbox_capacity(c,user))return fail("OutboxBackpressure");
                save_player(c,user,*state,valid);
                if(drop) {
                    Param stack{2950,text(*drop,"StackId")},q{20,std::to_string(drop->at("Quantity").as_int64())};
                    if(existing)query(c,"UPDATE trade_proof.inventory_stack SET quantity=$1 WHERE user_id=$2 AND stack_id=$3;",{q,u,stack});
                    else query(c,"INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES($1,$2,$3,$4,$5,$6);",
                        {stack,u,{23,std::to_string(drop->at("Slot").as_int64())},{25,text(*drop,"ItemId")},{23,std::to_string(drop->at("DefinitionVersion").as_int64())},q});
                }
                query(c,"UPDATE trade_proof.player_root SET progress_revision=progress_revision+1 WHERE user_id=$1;",{u});
                normal_enqueue_invalidation(c,user,++revision,kind,event);
                result["ProgressRevision"]=revision;
                for(auto& name:domains)result["ChangedDomains"].as_array().emplace_back(name);
                result["Player"]=normal_load_snapshot(c,svc,user);
            }
        }
        result["Recorded"]=true;
        query(c,"INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload,event_kind,response_kind,response_version,placement_id,event_sequence) VALUES($1,$2,$3,$4,CAST($5 AS jsonb),$6,$7,2,$8,$9);",
            {id,u,{25,hash},{25,text(result,"Outcome")},{25,serialize(result)},{25,kind},{25,"ProgressServerEventResponse"},pid,sequence});
        if(authority && !authority->authorize_commit(c))return fail("Unavailable");
        tx.commit();
        if(!acquired.empty())audit_event(user,event,seq,revision,acquired);
        return result;
    } catch(const DbError&){svc.metrics.save_failures.add(1,{"server_event"});return fail("Unavailable");}
}
}
object normal_execute_recovered_event(Services& svc,const object& dto,const NormalEventAuthority& authority){return execute(svc,dto,&authority);}
bool normal_quest_event(PlayerProgress& p,const Catalogs& catalogs,const char* kind,const std::string& target){return quest_event(p,catalogs,kind,target);}
void register_normal_events(common::HttpServer& server,Services& svc) {
    if(svc.proof)return;
    server.route(common::http::verb::post,"/api/progress/events",[&svc](const common::HttpRequest& req,const auto&){
        object dto{{"ProtocolVersion",2},{"EventId",""},{"EventKind",""},{"UserId",""},{"SessionEpoch",0},{"PlacementId",""},{"EventSequence",0},{"ZoneId",""},{"TransferId",""},{"EnemyId",""}};
        std::string utf8;
        if(auto status=read_json_body(req,utf8)) return common::response(*status);
        if(!normal_dto::read(utf8,dto)) return common::response(common::http::status::bad_request);
        auto event=parse_guid(text(dto,"EventId")),placement=parse_guid(text(dto,"PlacementId"));
        auto kind=text(dto,"EventKind");auto transfer=parse_guid(text(dto,"TransferId"));
        if(event)dto["EventId"]=*event;
        if(placement)dto["PlacementId"]=*placement;
        if(kind=="ZoneVisited" && transfer)dto["TransferId"]=*transfer;
        auto id=text(dto,"EventId"),user=text(dto,"UserId"),zone=text(dto,"ZoneId");
        auto range=req.equal_range("X-Progress-Zone-Id");std::string asserted;
        for(auto it=range.first;it!=range.second;++it){if(it!=range.first)asserted+=',';asserted+=it->value();}
        auto reply=response("InvalidInput",id);
        if(dto.at("ProtocolVersion")==2 && event && placement && valid_user(user) && valid_user(zone) && valid_user(asserted) &&
           dto.at("SessionEpoch").as_int64()>0 && dto.at("EventSequence").as_int64()>0 &&
           ((kind=="EnemyKilled" && valid_user(text(dto,"EnemyId")) && dto.at("TransferId")=="") || (kind=="ZoneVisited" && transfer==event && dto.at("EnemyId")==""))) {
            if(zone!=asserted)reply["Outcome"]="ZoneIdentityMismatch";
            else if(!svc.dispatcher.run(user,[&]{reply=execute(svc,dto,nullptr);}))reply["Outcome"]="Busy";
        }
        return aspnet_json_reply(common::http::status::ok,reply);
    });
}
}
