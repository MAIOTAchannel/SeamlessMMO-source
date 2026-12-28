#include <seamless/progress/routes.hpp>
#include <seamless/progress/normal_outbox.hpp>
#include <seamless/progress/normal_snapshot.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/progress/input_rules.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/aspnet_json.hpp>
#include "normal_dto.hpp"
#include <algorithm>

namespace seamless::progress {
bool normal_has_outbox_capacity(PGconn* connection,const std::string& user) {
    auto rows=query(connection,"SELECT 1 FROM trade_proof.player_progress_outbox WHERE user_id=$1 AND delivered_at IS NULL ORDER BY progress_revision OFFSET 1023 LIMIT 1;",{{25,user}});
    return PQntuples(rows.get())==0;
}
void normal_enqueue_invalidation(PGconn* connection,const std::string& user,
                                 std::int64_t revision,const std::string& kind,
                                 const std::optional<std::string>& event_id) {
    auto id=common::make_guid();
    if(!id) throw DbError("");
    query(connection,"INSERT INTO trade_proof.player_progress_outbox(outbox_id,user_id,progress_revision,event_kind,event_id) VALUES($1,$2,$3,$4,$5);",
          {{2950,*id},{25,user},{20,std::to_string(revision)},{25,kind},{2950,event_id}});
}
namespace {
using namespace boost::json;
struct Request {
    std::string user, auth, claim, gateway, query_kind="Player";
    int64_t version=1, epoch=0, consumer=0, token=0, revision=0;
    bool null_string=false;
};
bool read(std::string_view utf8,Request& r,bool player_query=false) {
    object dto{{"ProtocolVersion",1},{"UserId",""},{"SessionEpoch",0},{"AuthSessionId",""},
               {"ConsumerEpoch",0},{"ConsumerClaimId",""},{"GatewayInstanceId",""},{"RoutingOwnerFencingToken",0}};
    if(player_query) dto["QueryKind"]="Player";
    else dto["AckThroughRevision"]=0;
    if(!normal_dto::read(utf8,dto)) return false;
    r.version=dto.at("ProtocolVersion").as_int64();
    r.epoch=dto.at("SessionEpoch").as_int64();
    r.consumer=dto.at("ConsumerEpoch").as_int64();
    r.token=dto.at("RoutingOwnerFencingToken").as_int64();
    r.user=normal_dto::text(dto,"UserId");
    r.auth=normal_dto::text(dto,"AuthSessionId");
    r.claim=normal_dto::text(dto,"ConsumerClaimId");
    r.gateway=normal_dto::text(dto,"GatewayInstanceId");
    if(player_query) r.query_kind=normal_dto::text(dto,"QueryKind");
    else r.revision=dto.at("AckThroughRevision").as_int64();
    r.null_string=std::any_of(dto.begin(),dto.end(),[](const auto& member){return member.value().is_null();});
    return true;
}
object result(std::string_view outcome) {
    return {{"Outcome",outcome},{"Events",array{}},{"Remaining",false}};
}
bool canonical_guid(const std::string& s) {
    return common::is_guid_d(s) && s!="00000000-0000-0000-0000-000000000000" &&
        s.find_first_of("ABCDEF")==std::string::npos;
}
object execute(Services& svc,const Request& r,bool ack,bool player_query=false) {
    auto answer=[&](const char* outcome)->object{
        if(!player_query) return result(outcome);
        return {{"CatalogVersion",0},{"CatalogFingerprint",""},{"Outcome",outcome},{"Player",nullptr},{"Message",""}};
    };
    auto lease=svc.pool.acquire();
    auto c=lease.get();
    Transaction tx(c,ack ? TransactionMode::read_write : TransactionMode::read_only);
    if(!enter_runtime_gate(c) || (!player_query && svc.pool.has_catalog_failure())) return answer("Unavailable");
    if(ack) svc.pool.ensure_current_generation(c,svc.generation,true);
    query(c,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",{{25,"trade-user:"+r.user}});
    if(!ack) svc.pool.ensure_current_generation(c,svc.generation,false);
    if(!runtime_allowed(c,svc.proof)) return answer("Unavailable");
    Param user{25,r.user}, epoch{20,std::to_string(r.epoch)}, revision{20,std::to_string(r.revision)};
    auto root_sql=std::string(player_query?"SELECT progress_revision,session_epoch,last_issued_command_epoch,current_command_epoch FROM trade_proof.player_root WHERE user_id=$1 FOR UPDATE;":"SELECT session_epoch,progress_revision FROM trade_proof.player_root WHERE user_id=$1 FOR UPDATE;");
    if (!ack) root_sql.erase(root_sql.find(" FOR UPDATE"),11);
    auto root=query(c,root_sql.c_str(),{user});
    if(player_query) {
        for(int column=0;column<4;++column) typed_field(root,0,column,{20,21,23});
    }
    if(typed_field(root,0,player_query?1:0,{20,21,23})!=epoch.value) return answer("SessionExpired");
    const auto current_revision=player_query?0:std::stoll(typed_field(root,0,1,{20,21,23}).value());
    if(!svc.proof) {
        auto owner=query(c,R"(SELECT 1 FROM trade_proof.session_registration r
            JOIN trade_proof.player_progress_consumer c ON c.user_id=r.user_id
            WHERE r.user_id=$1 AND r.auth_session_id=$2 AND r.session_epoch=$3
              AND c.auth_session_id=$2 AND c.session_epoch=$3 AND c.consumer_epoch=$4
              AND c.consumer_claim_id=$5 AND c.gateway_instance_id=$6 AND c.routing_owner_fencing_token=$7;)",
            {user,{2950,r.auth},epoch,{20,std::to_string(r.consumer)},{2950,r.claim},{25,r.gateway},{20,std::to_string(r.token)}});
        if(!PQntuples(owner.get())) return answer("ConsumerSuperseded");
    }
    if(player_query) {
        auto response=answer("Ok");
        response["CatalogVersion"]=svc.catalogs.item_catalog.catalog_version;
        response["CatalogFingerprint"]=svc.fingerprint;
        response["Player"]=normal_load_snapshot(c,svc,r.user,false);
        tx.commit();
        return response;
    }
    auto response=result("Ok");
    if(ack) {
        if(r.revision>current_revision) return result("InvalidInput");
        query(c,R"(WITH batch AS (
            SELECT outbox_id FROM trade_proof.player_progress_outbox
            WHERE user_id=$1 AND delivered_at IS NULL AND progress_revision<=$2
            ORDER BY progress_revision LIMIT 256 FOR UPDATE)
            UPDATE trade_proof.player_progress_outbox o SET delivered_at=clock_timestamp()
            FROM batch WHERE o.outbox_id=batch.outbox_id;)",{user,revision});
        query(c,R"(WITH batch AS (
            SELECT outbox_id FROM trade_proof.player_progress_outbox
            WHERE delivered_at<clock_timestamp()-interval '24 hours'
            ORDER BY delivered_at,event_sequence LIMIT 256 FOR UPDATE SKIP LOCKED)
            DELETE FROM trade_proof.player_progress_outbox o USING batch WHERE o.outbox_id=batch.outbox_id;)");
        auto pending=query(c,"SELECT 1 FROM trade_proof.player_progress_outbox WHERE user_id=$1 AND delivered_at IS NULL AND progress_revision<=$2 LIMIT 1;",{user,revision});
        response["Remaining"]=PQntuples(pending.get())!=0;
    } else {
        auto rows=query(c,"SELECT outbox_id,progress_revision,event_kind,event_id FROM trade_proof.player_progress_outbox WHERE user_id=$1 AND delivered_at IS NULL ORDER BY progress_revision LIMIT 65;",{user});
        for(int i=0;i<std::min(64,PQntuples(rows.get()));++i)
            response["Events"].as_array().push_back(object{{"OutboxId",typed_field(rows,i,0,{2950}).value()},{"ProgressRevision",std::stoll(typed_field(rows,i,1,{20,21,23}).value())},{"EventKind",typed_field(rows,i,2,{25,1042,1043}).value()},{"EventId",typed_field(rows,i,3,{2950}).value_or("")}});
        response["Remaining"]=PQntuples(rows.get())>64;
    }
    tx.commit();
    return response;
}
}
void register_normal_invalidations(common::HttpServer& server,Services& svc) {
    server.route(common::http::verb::post,"/api/progress/normal/query",[&svc](const common::HttpRequest& http,const auto&) {
        std::string utf8;
        if(auto status=read_json_body(http,utf8)) return common::response(*status);
        Request r;
        if(!read(utf8,r,true)) return common::response(common::http::status::bad_request);
        bool valid=svc.proof ? r.version==1 && r.auth.empty() && r.claim.empty() && r.gateway.empty() && r.consumer==0 && r.token==0 :
            r.version==2 && r.epoch>0 && canonical_guid(r.auth) && canonical_guid(r.claim) && valid_user(r.gateway) && r.consumer>0 && r.token>0;
        object reply{{"CatalogVersion",0},{"CatalogFingerprint",""},{"Outcome","InvalidInput"},{"Player",nullptr},{"Message",""}};
        if(valid && !r.null_string && r.query_kind=="Player" && valid_user(r.user)) {
            try {if(!svc.dispatcher.run(r.user,[&]{reply=execute(svc,r,false,true);})) reply["Outcome"]="Busy";}
            catch(const DbError&) {reply["Outcome"]="Unavailable";}
        }
        return aspnet_json_reply(common::http::status::ok,reply);
    });
    for(bool ack:{false,true}) server.route(common::http::verb::post,ack?"/api/progress/invalidations/ack":"/api/progress/invalidations/read",
        [&svc,ack](const common::HttpRequest& http,const auto&) {
            std::string utf8;
            if(auto status=read_json_body(http,utf8)) return common::response(*status);
            Request r;
            if(!read(utf8,r)) return common::response(common::http::status::bad_request);
            bool valid=svc.proof ? r.version==1 && r.auth.empty() && r.claim.empty() && r.gateway.empty() && r.consumer==0 && r.token==0 :
                r.version==2 && canonical_guid(r.auth) && canonical_guid(r.claim) && valid_user(r.gateway) && r.consumer>0 && r.token>0;
            auto reply=result("InvalidInput");
            if(valid && !r.null_string && valid_user(r.user) && r.epoch>0 && r.revision>=0 && (ack || r.revision==0)) {
                try {if(!svc.dispatcher.run(r.user,[&]{reply=execute(svc,r,ack);})) reply=result("Busy");}
                catch(const DbError&) {reply=result("Unavailable");}
            }
            return aspnet_json_reply(common::http::status::ok,reply);
        });
}
}
