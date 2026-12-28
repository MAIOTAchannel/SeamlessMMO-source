#include <seamless/progress/routes.hpp>
#include <seamless/gameshared/contracts.hpp>
#include <seamless/progress/trade_hash.hpp>
#include <seamless/progress/input_rules.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/aspnet_json.hpp>
#include <seamless/progress/player_store.hpp>
#include <seamless/common/crypto.hpp>
#include <charconv>
#include <map>
#include <set>

namespace seamless::progress {
namespace {
using namespace trade;
using Params = std::vector<Param>;
using Status = common::http::status;

#include "trade_wire.inc"
Object response(std::string_view outcome, std::string_view message) {
    gameshared::TradeResponse r;
    r.outcome=outcome;r.message=message;
    return wire_response(r);
}
Object registration(std::string_view outcome, std::string_view message) {
    return {{"SessionEpoch",0},{"Response",response(outcome,message)}};
}
std::int64_t scalar_number(const Result& rows, Pool& pool) {
    auto value = typed_field(rows, 0, 0, {20});
    if (!value) {
        pool.schema_failure_flag() = true;
        throw DbError("42804");
    }
    return std::stoll(*value);
}
std::int64_t number(const Result& rows, int row, int col, Pool& pool, Oid type=20) {
    auto value = typed_field(rows, row, col, {20,21,23});
    if (!value) {
        pool.schema_failure_flag() = true;
        throw DbError("42804");
    }
    auto n = std::stoll(*value);
    if (type == 23 && !std::in_range<std::int32_t>(n)) throw std::overflow_error("GetInt32");
    return n;
}
// These projections are materialized as records by Npgsql before their fields are used.
Result checked_record(Result rows, std::initializer_list<Oid> types) {
    if (PQntuples(rows.get())) {
        int column = 0;
        for (auto type : types) {
            if (type == 25) typed_field(rows, 0, column, {25,1043,1042});
            else if (type == 20 || type == 23) typed_field(rows, 0, column, {20,21,23});
            else typed_field(rows, 0, column, {type});
            ++column;
        }
    }
    return rows;
}
Result lock_root(PGconn* c, const std::string& user) {
    return checked_record(query(c,"SELECT session_epoch,last_issued_command_epoch,current_command_epoch,active_trade_id FROM trade_proof.player_root WHERE user_id=$1 FOR UPDATE;",{{25,user}}),{20,20,20,2950});
}
Result epoch_row(PGconn* c, const Param& user, const Param& epoch) {
    return checked_record(query(c,"SELECT expires_at,closed,last_sequence,to_json(expires_at)#>>'{}' FROM trade_proof.command_epoch WHERE user_id=$1 AND epoch=$2 FOR UPDATE;",{user,epoch}),{1184,16,20});
}
Object load_trade_player(Services& svc, PGconn* c, const Param& user) {
    auto rev=scalar_number(query(c,"SELECT progress_revision FROM trade_proof.player_root WHERE user_id=$1;",{user}),svc.pool);
    auto gold=scalar_number(query(c,"SELECT balance FROM trade_proof.wallet WHERE user_id=$1;",{user}),svc.pool);
    auto rows=query(c,"SELECT stack_id,slot_no,item_definition_id,definition_version,quantity FROM trade_proof.inventory_stack WHERE user_id=$1 ORDER BY slot_no;",{user});
    gameshared::TradePlayer player;
    player.user_id=*user.value;player.revision=rev;player.gold=gold;
    for(int i=0;i<PQntuples(rows.get());++i) {
        auto id=typed_field(rows,i,0,{2950}).value(),item=typed_field(rows,i,2,{25,1042,1043}).value();
        auto slot=number(rows,i,1,svc.pool,23),version=number(rows,i,3,svc.pool,23),quantity=number(rows,i,4,svc.pool);
        auto definition=svc.catalogs.item_catalog.find(item);
        if(!gameshared::valid_inventory_stack(svc.catalogs.item_catalog,item,static_cast<int>(version),quantity,static_cast<int>(slot))) {
            svc.pool.mark_catalog_invalid();throw DbError("");
        }
        player.stacks.push_back({id,static_cast<std::int32_t>(slot),item,static_cast<std::int32_t>(version),
            quantity,definition->max_stack,definition->tradable});
    }
    return wire_player(player);
}

std::optional<std::string> open_epoch(Services& svc,PGconn* c,const Param& user,const Result& root) {
    auto current=field(root,0,2);
    bool active=false;
    if(current) {
        Params args{user,{20,current}};
        auto e=epoch_row(c,user,args[1]);
        if(PQntuples(e.get())) {
            active=field(e,0,1)=="f" && field(query(c,"SELECT clock_timestamp()>=$1;",{{1184,field(e,0,3)}}),0,0)=="f";
            if(!active) query(c,"UPDATE trade_proof.command_epoch SET closed=true WHERE user_id=$1 AND epoch=$2;",args);
        }
    }
    if(!active) {
        auto last=number(root,0,1,svc.pool);
        if(last==INT64_MAX) throw std::overflow_error("command epoch");
        current=std::to_string(last+1);
        Params args{user,{20,current}};
        query(c,"INSERT INTO trade_proof.command_epoch(user_id,epoch,expires_at) VALUES($1,$2,clock_timestamp()+interval '24 hours');",args);
        query(c,"UPDATE trade_proof.player_root SET last_issued_command_epoch=$2,current_command_epoch=$2 WHERE user_id=$1;",args);
    }
    return current;
}

Object register_session(Services& svc,const std::string& username,const std::string& session) {
    auto lease=svc.pool.acquire();
    auto c=lease.get();Transaction tx(c);
    const Param user{25,username}, sid{25,session};
    if(!enter_runtime_gate(c)) return registration("Unavailable","Cutover is in progress.");
    svc.pool.ensure_current_generation(c,svc.generation);
    query(c,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",{{25,"trade-user:"+username}});
    if(!runtime_allowed(c,true)) return registration("Unavailable","Progress runtime is unavailable.");
    auto known=query(c,"SELECT session_epoch FROM trade_proof.session_registration WHERE user_id=$1 AND session_id=$2;",{user,sid});
    std::int64_t session_epoch;
    if(PQntuples(known.get())) session_epoch=scalar_number(known,svc.pool);
    else {
        if(!PQntuples(query(c,"SELECT 1 FROM trade_proof.player_root WHERE user_id=$1;",{user}).get()) &&
            field(query(c,"SELECT pg_catalog.to_regclass('public.player_progress') IS NOT NULL;"),0,0)=="t" &&
            field(query(c,"SELECT EXISTS(SELECT 1 FROM public.player_progress WHERE user_id=$1);",{user}),0,0)=="t")
            return registration("LegacyMigrationRequired","Import legacy progress with the explicit migration tool before enabling trade proof mode.");
        auto inserted=query(c,"INSERT INTO trade_proof.player_root(user_id) VALUES ($1) ON CONFLICT DO NOTHING;",{user});
        if(std::string_view(PQcmdTuples(inserted.get()))=="1") {
            std::vector<std::string> roots;
            for(auto& skill:svc.catalogs.skills.at("skills").as_array()) {
                auto parent=skill.as_object().if_contains("parentSkillId");
                if(!parent || parent->is_null() || parent->as_string().empty()) roots.emplace_back(skill.at("id").as_string());
            }
            seed_player(c,username,roots);
            query(c,"INSERT INTO trade_proof.wallet(user_id,balance) VALUES ($1,100);",{user});
            query(c,"INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES ($1,$2,0,'potion_small',1,5);",{{2950,common::make_guid().value()},user});
        }
        session_epoch=scalar_number(query(c,"UPDATE trade_proof.player_root SET session_epoch=session_epoch+1 WHERE user_id=$1 RETURNING session_epoch;",{user}),svc.pool);
        query(c,"INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch) VALUES($1,$2,$3);",{user,sid,{20,std::to_string(session_epoch)}});
    }
    auto root=lock_root(c,username);
    if(number(root,0,0,svc.pool)!=session_epoch)
        return registration("SessionExpired","This session was superseded and cannot be reactivated.");
    auto current=open_epoch(svc,c,user,root);
    auto seq=query(c,"SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id=$1 AND epoch=$2;",{user,{20,current}});
    auto reply=response("Ok","");
    reply["CommandEpoch"]=std::stoll(*current);
    auto last=scalar_number(seq,svc.pool);
    reply["NextSequence"]=last==INT64_MAX ? INT64_MIN : last+1;
    reply["Player"]=load_trade_player(svc,c,user);
    tx.commit();
    return {{"SessionEpoch",session_epoch},{"Response",std::move(reply)}};
}
#include "trade_command.inc"
}

void register_trade_api(common::HttpServer& server, Services& svc) {
    server.route(common::http::verb::post,"/api/progress/session",[&svc](const common::HttpRequest& req,const auto&) {
        std::string utf8;
        if(auto error=read_json_body(req,utf8)) return common::response(*error);
        auto body = parse_dto_json(utf8);
        gameshared::SessionRegistrationRequest registration_request;
        auto& user=registration_request.user_id;auto& session=registration_request.session_id;
        if (!body || !bind_dto_object(*body, [&](std::string_view key, const DtoValue& value) {
            if (dto_name(key, "UserId")) return dto_string(value, user);
            if (dto_name(key, "SessionId")) return dto_string(value, session);
            return true;
        })) return common::response(Status::bad_request);
        if(!valid_user(user) || !valid_session(session))
            return aspnet_json_reply(Status::bad_request,response("InvalidInput","Invalid session registration."));
        if(!svc.proof) return aspnet_json_reply(Status::ok,registration("NormalSessionRequired","Canonical sessions are registered through normal admission."));
        Object result;
        try {
            if(!svc.dispatcher.run(user,[&]{result=register_session(svc,user,session);}))
                result=registration("Busy","Session registration queue is full.");
        } catch(const DbError&) {
            svc.metrics.save_failures.add(1,{"session_registration"});
            result=registration("Unavailable","Session registration is unavailable.");
        }
        return aspnet_json_reply(Status::ok,result);
    });
    server.route(common::http::verb::post,"/api/progress/command",[&svc](const common::HttpRequest& req,const auto&){return handle_command(svc,req);});
}
}
