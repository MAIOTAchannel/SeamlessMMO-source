bool bind_trade_string(const DtoValue& value, Object& target, const char* key) {
    std::optional<std::string> text;
    if (!dto_string(value, text)) return false;
    target[key] = text ? boost::json::value(*text) : boost::json::value(nullptr);
    return true;
}

bool bind_trade_line(const DtoValue& value, boost::json::value& line) {
    if (value.is_null()) return true;
    auto& target = line.emplace_object();
    return bind_dto_object(value, [&](std::string_view key, const DtoValue& member) {
        if (dto_name(key, "StackId")) return bind_trade_string(member, target, "StackId");
        if (dto_name(key, "Quantity")) {
            std::int64_t count{};
            if (!dto_int64(member, count)) return false;
            target["Quantity"] = count;
        }
        return true;
    });
}

bool bind_command(const DtoValue& value, Object& cmd) {
    return bind_dto_object(value, [&](std::string_view key, const DtoValue& member) {
        if (dto_name(key, "Lines")) {
            if (member.is_null()) {
                cmd["Lines"] = nullptr;
                return true;
            }
            if (!member.is_array()) return false;
            auto& lines = cmd["Lines"].emplace_array();
            for (const auto& child : member.children) {
                if (!bind_trade_line(child, lines.emplace_back(nullptr))) return false;
            }
            return true;
        }
        if (dto_name(key, "ProtocolVersion")) {
            std::int32_t version{};
            if (!dto_int32(member, version)) return false;
            cmd["ProtocolVersion"] = version;
            return true;
        }
        for (auto name : {"Operation","TradeId","PeerUserId","OfferHash","EventId"})
            if (dto_name(key, name)) return bind_trade_string(member, cmd, name);
        for (auto name : {"CommandEpoch","Sequence","OfferVersion","Gold"}) {
            if (dto_name(key, name)) {
                std::int64_t number{};
                if (!dto_int64(member, number)) return false;
                cmd[name] = number;
                return true;
            }
        }
        return true;
    });
}

Object command_error(const gameshared::TradeRequest& cmd,std::string_view outcome,std::string_view message) {
    auto reply=response(outcome,message);
    reply["CommandEpoch"]=cmd.command_epoch;
    reply["NextSequence"]=cmd.sequence;
    return reply;
}
std::optional<Result> command_root(PGconn* c,const std::string& actor,const gameshared::TradeRequest& cmd) {
    auto lock_user=[&](const std::string& user){
        query(c,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",{{25,"trade-user:"+user}});
    };
    auto op=cmd.operation;
    if(!trade_mutation(op) && op!="GetTrade" && op!="GetActiveTrade") {
        lock_user(actor);return lock_root(c,actor);
    }
    std::set<std::string,Ordinal> users{actor};
    if(op=="CreateTrade") users.insert(cmd.peer_user_id);
    auto active=[&](const std::string& user){
        return typed_field(query(c,"SELECT active_trade_id FROM trade_proof.player_root WHERE user_id=$1;",{{25,user}}),0,0,{2950});
    };
    auto add_users=[&](const std::optional<std::string>& id) {
        if(!id) return;
        auto r=checked_record(query(c,"SELECT user_a,user_b FROM trade_proof.trade WHERE trade_id=$1;",{{2950,id}}),{25,25});
        if(PQntuples(r.get())) {users.insert(field(r,0,0).value());users.insert(field(r,0,1).value());}
    };
    auto id=op=="GetActiveTrade"?active(actor):parse_guid(cmd.trade_id);
    add_users(id);
    std::map<std::string,std::optional<std::string>> snapshot;
    for(auto& user:users) snapshot[user]=active(user);
    if(op=="GetActiveTrade") snapshot[actor]=id;
    if(op=="CreateTrade") {
        std::set<std::string> seen;
        for(auto& [_,prior]:snapshot) if(prior && seen.insert(*prior).second) add_users(prior);
    }
    for(auto& user:users) if(!snapshot.contains(user)) snapshot[user]=active(user);
    for(auto& user:users) lock_user(user);
    std::optional<Result> root;
    bool changed=false;
    for(auto& user:users) {
        auto r=lock_root(c,user);
        if(snapshot.at(user)!=field(r,0,3)) changed=true;
        if(user==actor) root.emplace(std::move(r));
    }
    if(changed) return {};
    return root;
}

#include "trade_offer.inc"
#include "trade_settlement.inc"
#include "trade_result.inc"

Object execute_command(Services& svc,const std::string& username,std::int64_t session,const gameshared::TradeRequest& cmd,bool null_line) {
    auto lease=svc.pool.acquire();auto c=lease.get();Transaction tx(c);
    bool entered=enter_runtime_gate(c);
    svc.pool.ensure_current_generation(c,svc.generation);
    auto root=command_root(c,username,cmd);
    if(!root) return command_error(cmd,"Busy","Trade participants changed; retry the same command.");
    if(!PQntuples(root->get()) || number(*root,0,0,svc.pool)!=session)
        return command_error(cmd,"SessionExpired","The session has been superseded.");
    auto op=cmd.operation;
    if(trade_mutation(op)) {
        auto r=run_mutation(svc,c,username,*root,cmd,entered,null_line);tx.commit();return r;
    }
    if(op=="GetCommandResult") {
        auto r=get_result(svc,c,username,*root,cmd);
        if(r.at("Recorded").as_bool()) {tx.commit();return r;}
    }
    if(!entered || !runtime_allowed(c,svc.proof)) return command_error(cmd,"Unavailable","Progress runtime is unavailable.");
    const Param user{25,username};
    auto epoch=op=="GetOrOpenCommandEpoch"?open_epoch(svc,c,user,*root):field(*root,0,2);
    auto reply=response("Ok","");
    if(op=="GetCommandResult") {
        reply=get_result(svc,c,username,*root,cmd);tx.commit();return reply;
    } else if(op=="GetTrade" || op=="GetActiveTrade") {
        auto id=op=="GetTrade"?parse_guid(cmd.trade_id):field(*root,0,3);
        if(!id) {reply=response("NoActiveTrade","");reply["Player"]=load_trade_player(svc,c,user);}
        else {
            auto trade=read_trade(svc,c,*id,true);
            if(!trade || trade->side(username)<0) reply=response("NotParticipant","The trade is not available.");
            else {expired(svc,c,*trade);reply=with_trade(svc,c,username,view(svc,c,*id),"Ok");}
        }
    } else if(op=="ReadOutbox") {
        auto r=checked_record(query(c,"SELECT event_id,trade_id FROM trade_proof.progress_outbox WHERE recipient_user_id=$1 AND delivered_at IS NULL ORDER BY event_sequence LIMIT 1 FOR UPDATE;",{user}),{2950,2950});
        if(!PQntuples(r.get())) reply=response("NoNotification","");
        else {
            reply=response("Notification","");
            auto id=field(*root,0,3).value_or(field(r,0,1).value());
            auto trade=read_trade(svc,c,id,false);
            if(trade && trade->side(username)>=0) reply["Trade"]=view(svc,c,id);
            reply["NotificationEventId"]=field(r,0,0).value();
        }
        reply["Player"]=load_trade_player(svc,c,user);
    } else if(op=="AckOutbox") {
        auto event=cmd.event_id;
        auto updated=query(c,"UPDATE trade_proof.progress_outbox SET delivered_at=COALESCE(delivered_at,clock_timestamp()) WHERE event_id=$1 AND recipient_user_id=$2;",{{2950,parse_guid(event)},user});
        if(std::string_view(PQcmdTuples(updated.get()))=="0") reply=response("NotFound","The notification is not available.");
        else {reply=response("NotificationAcknowledged","");reply["NotificationEventId"]=event;}
    } else reply["Player"]=load_trade_player(svc,c,user);
    if(epoch) {
        reply["CommandEpoch"]=std::stoll(*epoch);
        auto seq=query(c,"SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id=$1 AND epoch=$2;",{user,{20,epoch}});
        auto last=PQntuples(seq.get())?scalar_number(seq,svc.pool):0;
        reply["NextSequence"]=last==INT64_MAX?INT64_MIN:last+1;
    }
    tx.commit();return reply;
}

common::HttpResponse handle_command(Services& svc,const common::HttpRequest& req) {
    std::string utf8;
    if(auto error=read_json_body(req,utf8)) return common::response(*error);
    auto json = parse_dto_json(utf8);
    gameshared::ProgressCommandRequest envelope;Object raw;bool null_cmd=false;
    auto& user=envelope.user_id;auto& session=envelope.session_epoch;auto& cmd=envelope.command;
    if (!json || !bind_dto_object(*json, [&](std::string_view key, const DtoValue& member) {
        if (dto_name(key, "UserId")) return dto_string(member, user);
        if (dto_name(key, "SessionEpoch")) return dto_int64(member, session);
        if (dto_name(key, "Command")) {
            null_cmd = member.is_null();
            raw.clear();
            return null_cmd || bind_command(member, raw);
        }
        return true;
    })) return common::response(Status::bad_request);
    if(!valid_user(user) || null_cmd) return aspnet_json_reply(Status::bad_request,response("InvalidInput","Invalid command envelope."));
    cmd.operation=cmd_text(raw,"Operation");
    cmd.trade_id=cmd_text(raw,"TradeId");
    cmd.peer_user_id=cmd_text(raw,"PeerUserId");
    cmd.offer_hash=cmd_text(raw,"OfferHash");
    cmd.event_id=cmd_text(raw,"EventId");
    cmd.command_epoch=cmd_number(raw,"CommandEpoch");
    cmd.sequence=cmd_number(raw,"Sequence");
    cmd.offer_version=cmd_number(raw,"OfferVersion");
    cmd.gold=cmd_number(raw,"Gold");
    if(auto invalid=validate_trade(raw)) return aspnet_json_reply(Status::ok,command_error(cmd,*invalid,"The command is invalid."));
    if(auto version=raw.if_contains("ProtocolVersion")) cmd.protocol_version=static_cast<int>(version->as_int64());
    bool null_line=false;
    if(auto lines=raw.if_contains("Lines")) for(auto& v:lines->as_array()) {
        if(v.is_null()) null_line=true;
        else cmd.lines.push_back({cmd_text(v.as_object(),"StackId"),cmd_number(v.as_object(),"Quantity")});
    }
    Object reply;
    try {
        if(!svc.dispatcher.run(user,[&]{reply=execute_command(svc,user,session,cmd,null_line);}))
            reply=command_error(cmd,"Busy","The user queue or rate limit is full; retry the same command.");
    } catch(const DbError&) {
        if(trade_mutation(cmd.operation)) svc.metrics.save_failures.add(1,{"trade_command"});
        reply=command_error(cmd,"Unavailable","The result is unknown; retry the same command.");
    }
    return aspnet_json_reply(Status::ok,reply);
}
