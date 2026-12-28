#include <seamless/progress/normal_snapshot.hpp>
#include <seamless/progress/player_store.hpp>
#include <seamless/progress/input_rules.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/aspnet_json.hpp>
#include <seamless/common/crypto.hpp>
#include "normal_dto.hpp"
#include <algorithm>
#include <limits>

namespace seamless::progress {
namespace {
using namespace boost::json;
using I64=std::int64_t;
Param bigint(I64 n){return {20,std::to_string(n)};}
bool changed(const Result& rows){return std::string_view(PQcmdTuples(rows.get()))=="1";}
struct Session {
    std::string user,session,auth,claim,gateway;
    I64 token=0,version=1;
    bool null=false;
};
bool guid(const std::string& id){return common::is_guid_d(id) && id!="00000000-0000-0000-0000-000000000000" && id.find_first_of("ABCDEF")==id.npos;}
object fail(const char* outcome,const char* message) {
    return {{"CatalogVersion",0},{"Outcome",outcome},{"SessionEpoch",0},{"CommandEpoch",0},{"NextSequence",0},
        {"ConsumerEpoch",0},{"CatalogFingerprint",""},{"Player",nullptr},{"RecoveryPlacementHint",nullptr},{"Message",message}};
}
void seed(PGconn* c,const Catalogs& cat,const std::string& user) {
    std::vector<std::string> skills;
    for(const auto& v:cat.skills.at("skills").as_array()){
        const auto& skill=v.as_object();auto p=skill.if_contains("parentSkillId");
        if(!p || p->is_null() || *p=="") skills.emplace_back(skill.at("id").as_string());
    }
    seed_player(c,user,skills);
    Param u{25,user};
    query(c,"INSERT INTO trade_proof.wallet(user_id,balance) VALUES($1,$2);",{u,bigint(cat.item_catalog.starting_gold)});
    int slot=0;
    for(const auto& start:cat.item_catalog.starting_items) {
        const auto& id=start.item_id;
        if(auto d=cat.item_catalog.find(id)) {
            auto stack=common::make_guid();
            if(!stack) throw DbError("");
            query(c,"INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES($1,$2,$3,$4,$5,$6);",
                {{2950,*stack},u,{23,std::to_string(slot++)},{25,id},{23,std::to_string(d->definition_version)},{23,std::to_string(start.count)}});
        }
    }
}
I64 claim_consumer(PGconn* c,const Session& s,I64 epoch) {
    Param u{25,s.user};query(c,"INSERT INTO trade_proof.player_progress_consumer_epoch(user_id,last_consumer_epoch) VALUES($1,0) ON CONFLICT(user_id) DO NOTHING;",{u});
    auto high=typed_field(query(c,"SELECT last_consumer_epoch FROM trade_proof.player_progress_consumer_epoch WHERE user_id=$1 FOR UPDATE;",{u}),0,0,{20});
    if(!high || std::stoll(*high)<0) throw DbError("");
    auto row=query(c,"SELECT auth_session_id,session_epoch,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token FROM trade_proof.player_progress_consumer WHERE user_id=$1 FOR UPDATE;",{u});
    I64 previous=std::stoll(*high);
    if(PQntuples(row.get())) {
        I64 consumer=std::stoll(*typed_field(row,0,2,{20,21,23})),token=std::stoll(*typed_field(row,0,5,{20,21,23}));
        if(previous<consumer || s.token<token) return 0;
        if(s.token==token) return typed_field(row,0,0,{2950})==s.auth && typed_field(row,0,1,{20,21,23})==std::to_string(epoch) &&
            typed_field(row,0,3,{2950})==s.claim && typed_field(row,0,4,{25,1042,1043})==s.gateway?consumer:0;
    }
    if(previous==std::numeric_limits<I64>::max()) return 0;
    I64 next=previous+1;
    if(!changed(query(c,"UPDATE trade_proof.player_progress_consumer_epoch SET last_consumer_epoch=$3,updated_at=clock_timestamp() WHERE user_id=$1 AND last_consumer_epoch=$2;",{u,bigint(previous),bigint(next)}))) return 0;
    auto update=PQntuples(row.get())?"UPDATE trade_proof.player_progress_consumer SET auth_session_id=$2,session_epoch=$3,consumer_epoch=$4,consumer_claim_id=$5,gateway_instance_id=$6,routing_owner_fencing_token=$7,claimed_at=clock_timestamp() WHERE user_id=$1;":
        "INSERT INTO trade_proof.player_progress_consumer(user_id,auth_session_id,session_epoch,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES($1,$2,$3,$4,$5,$6,$7);";
    return changed(query(c,update,{u,{2950,s.auth},bigint(epoch),bigint(next),{2950,s.claim},{25,s.gateway},bigint(s.token)}))?next:0;
}
object registration(Services& svc,const Session& s) {
    auto lease=svc.pool.acquire();auto c=lease.get();Transaction tx(c);
    if(!enter_runtime_gate(c)) return fail("Unavailable","Cutover is in progress.");
    svc.pool.ensure_current_generation(c,svc.generation);
    query(c,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",{{25,"trade-user:"+s.user}});
    if(!runtime_allowed(c,svc.proof)) return fail("Unavailable","Canonical progress cutover is not complete.");
    Param u{25,s.user};
    auto user_rows=[&](const char* sql){return query(c,sql,{u});};
    auto lock_root=[&]{
        auto root=user_rows("SELECT progress_revision,session_epoch,last_issued_command_epoch,current_command_epoch FROM trade_proof.player_root WHERE user_id=$1 FOR UPDATE;");
        for(int column=0;column<4;++column) typed_field(root,0,column,{20,21,23});
        return root;
    };
    if(!svc.proof && PQntuples(user_rows("SELECT 1 FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=$1;").get()))
        return fail("RecoveryRequired","Lifecycle recovery must complete before registration.");
    Param session_id{25,svc.proof?s.session:"auth-v3:"+s.auth},auth{2950,s.auth};
    std::optional<std::string> known;
    if(svc.proof) known=typed_field(query(c,"SELECT session_epoch FROM trade_proof.session_registration WHERE user_id=$1 AND session_id=$2;",{u,session_id}),0,0,{20});
    auto root=lock_root();
    if(!svc.proof) {
        auto legacy=query(c,"SELECT auth_session_id FROM trade_proof.session_registration WHERE user_id=$1 AND session_id=$2 FOR UPDATE;",{u,session_id});
        if(PQntuples(legacy.get()) && !typed_field(legacy,0,0,{2950})) return fail("SessionRegistrationConflict","A legacy registration owns this session identifier.");
        known=typed_field(query(c,"SELECT session_epoch FROM trade_proof.session_registration WHERE user_id=$1 AND auth_session_id=$2 FOR UPDATE;",{u,auth}),0,0,{20});
    }
    I64 epoch=0,consumer=0;
    value hint=nullptr;
    if(known) {
        if(typed_field(root,0,1,{20,21,23})!=known) return fail("SessionExpired","The session was superseded.");
        epoch=std::stoll(*known);
    } else {
        if(!PQntuples(root.get()) && field(query(c,"SELECT pg_catalog.to_regclass('public.player_progress') IS NOT NULL;"),0,0)=="t" &&
           PQntuples(user_rows("SELECT 1 FROM public.player_progress WHERE user_id=$1;").get())) return fail("LegacyMigrationRequired","Explicit legacy import is required.");
        if(!svc.proof && PQntuples(root.get()) && PQntuples(user_rows("SELECT 1 FROM trade_proof.player_zone_placement WHERE user_id=$1 AND state IN ('Prepared','Active');").get()))
            return fail("PlacementDrainRequired","Open placement must drain first.");
        if(changed(user_rows("INSERT INTO trade_proof.player_root(user_id) VALUES($1) ON CONFLICT DO NOTHING;"))) seed(c,svc.catalogs,s.user);
        if(!svc.proof) root=lock_root();
        auto issued=typed_field(user_rows(svc.proof?"UPDATE trade_proof.player_root SET session_epoch=session_epoch+1 WHERE user_id=$1 RETURNING session_epoch;":
            "UPDATE trade_proof.player_root SET session_epoch=session_epoch+1 WHERE user_id=$1 AND session_epoch<9223372036854775807 RETURNING session_epoch;"),0,0,{20});
        if(!issued) return fail("LimitExceeded","Session epoch is exhausted.");
        epoch=std::stoll(*issued);
        if(svc.proof) query(c,"INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch) VALUES($1,$2,$3);",{u,session_id,bigint(epoch)});
        else query(c,"INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES($1,$2,$3,$4);",{u,session_id,bigint(epoch),auth});
    }
    if(!svc.proof) {
        consumer=claim_consumer(c,s,epoch);
        if(!consumer) return fail("ConsumerSuperseded","The consumer owner is newer.");
        if(known) {
            auto retained=user_rows("SELECT placement_id,session_epoch,zone_id,zone_name,state FROM trade_proof.player_zone_placement WHERE user_id=$1 AND state IN ('Prepared','Active') FOR UPDATE;");
            if(PQntuples(retained.get())) {
                auto zone=*typed_field(retained,0,2,{25,1042,1043}),name=*typed_field(retained,0,3,{25,1042,1043});
                if(PQntuples(retained.get())!=1 || typed_field(retained,0,1,{20,21,23})!=known || typed_field(retained,0,4,{25,1042,1043})!="Active" ||
                   zone.size()>128 || name.size()>128 || !valid_user(zone) || !valid_user(name)) return fail("PlacementDrainRequired","Retained placement recovery requires an exact active placement.");
                hint=object{{"State","Active"},{"PlacementId",*typed_field(retained,0,0,{2950})},{"ZoneId",zone},{"ZoneName",name},{"SessionEpoch",epoch}};
            }
        }
    }
    if(!known) root=lock_root();
    auto active=typed_field(root,0,3,{20,21,23});
    I64 cmd=0;
    if(active) {
        auto row=query(c,"SELECT closed,last_sequence,expires_at<=clock_timestamp() FROM trade_proof.command_epoch WHERE user_id=$1 AND epoch=$2 FOR UPDATE;",{u,{20,*active}});
        if(typed_field(row,0,0,{16})=="f" && typed_field(row,0,2,{16})=="f") cmd=std::stoll(*active);
        else if(PQntuples(row.get())) query(c,"UPDATE trade_proof.command_epoch SET closed=true WHERE user_id=$1 AND epoch=$2;",{u,{20,*active}});
    }
    if(!cmd) {
        I64 last=std::stoll(*typed_field(root,0,2,{20,21,23}));
        if(last==std::numeric_limits<I64>::max()) throw std::overflow_error("Command epoch exhausted");
        cmd=last+1;
        query(c,"INSERT INTO trade_proof.command_epoch(user_id,epoch,expires_at) VALUES($1,$2,clock_timestamp()+interval '24 hours');",{u,bigint(cmd)});
        query(c,"UPDATE trade_proof.player_root SET last_issued_command_epoch=$2,current_command_epoch=$2 WHERE user_id=$1;",{u,bigint(cmd)});
    }
    auto last=typed_field(query(c,"SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id=$1 AND epoch=$2;",{u,bigint(cmd)}),0,0,{20});
    I64 seq=std::stoll(last.value_or("0"));auto result=fail("Ok","");
    result["NextSequence"]=seq==std::numeric_limits<I64>::max()?std::numeric_limits<I64>::min():seq+1;
    result["CatalogVersion"]=svc.catalogs.item_catalog.catalog_version;result["CatalogFingerprint"]=svc.fingerprint;
    result["CommandEpoch"]=cmd;result["ConsumerEpoch"]=consumer;result["SessionEpoch"]=epoch;
    result["RecoveryPlacementHint"]=std::move(hint);result["Player"]=normal_load_snapshot(c,svc,s.user);
    tx.commit();return result;
}
}
void register_normal_session(common::HttpServer& server,Services& svc) {
    server.route(common::http::verb::post,"/api/progress/normal/session",[&svc](const common::HttpRequest& req,const auto&){
        std::string utf8;
        if(auto status=read_json_body(req,utf8)) return common::response(*status);
        object dto{{"ProtocolVersion",1},{"UserId",""},{"SessionId",""},{"AuthSessionId",""},
                   {"ConsumerClaimId",""},{"GatewayInstanceId",""},{"RoutingOwnerFencingToken",0}};
        if(!normal_dto::read(utf8,dto)) return common::response(common::http::status::bad_request);
        Session s;
        s.version=dto.at("ProtocolVersion").as_int64();
        s.token=dto.at("RoutingOwnerFencingToken").as_int64();
        s.user=normal_dto::text(dto,"UserId");
        s.session=normal_dto::text(dto,"SessionId");
        s.auth=normal_dto::text(dto,"AuthSessionId");
        s.claim=normal_dto::text(dto,"ConsumerClaimId");
        s.gateway=normal_dto::text(dto,"GatewayInstanceId");
        s.null=std::any_of(dto.begin(),dto.end(),[](const auto& member){return member.value().is_null();});
        bool valid=svc.proof?s.version==1 && valid_session(s.session) && s.auth.empty() && s.claim.empty() && s.gateway.empty() && !s.token:
            s.version==2 && s.session.empty() && guid(s.auth) && guid(s.claim) && valid_user(s.gateway) && s.token>0;
        auto result=fail("InvalidInput",svc.proof?"Invalid normal session registration.":"Invalid canonical session registration.");
        if(valid && !s.null && valid_user(s.user)) try {
            if(!svc.dispatcher.run(s.user,[&]{result=registration(svc,s);})) result=fail("Busy","The user queue is full.");
        } catch(const DbError&) {svc.metrics.save_failures.add(1,{"session_registration"});result=fail("Unavailable","The result is unknown; retry the same request.");}
        return aspnet_json_reply(common::http::status::ok,result);
    });
}
}
