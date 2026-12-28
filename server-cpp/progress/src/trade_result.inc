Result locked_result(PGconn* c,const Params& key) {
    return checked_record(query(c,"SELECT input_hash,operation,trade_id,outcome,payload::text FROM trade_proof.command_result WHERE user_id=$1 AND epoch=$2 AND sequence=$3 FOR UPDATE;",key),{25,25,2950,25,25});
}
Object ordered(const Object& original,std::initializer_list<const char*> fields) {
    Object out;
    for(std::string_view f:fields) {
        auto value=original.if_contains(f);
        bool flag=f=="Recorded" || f=="Tradable" || f=="AcceptedA" || f=="AcceptedB";
        bool collection=f=="Stacks" || f=="LinesA" || f=="LinesB";
        bool nested=f=="Trade" || f=="Player";
        bool text=f=="Outcome" || f=="Message" || f=="NotificationEventId" || f=="TradeId" ||
            f=="State" || f=="OfferHash" || f=="UserA" || f=="UserB" || f=="UserId" || f=="StackId" || f=="ItemId";
        if(!value) {
            if(flag) out[f]=false;
            else if(collection) out[f]=boost::json::array{};
            else if(nested) out[f]=nullptr;
            else if(text) out[f]="";
            else out[f]=0;
            continue;
        }
        bool valid=flag?value->is_bool():collection?value->is_array() || value->is_null():
            nested?value->is_object() || value->is_null():text?value->is_string() || value->is_null():value->is_int64();
        if(!valid || ((f=="Slot" || f=="DefinitionVersion") && !std::in_range<int>(value->as_int64())))
            throw std::invalid_argument("stored property type");
        out[f]=*value;
    }
    return out;
}
Object stored_response(Services& svc,const Result& row,const std::string& user,const gameshared::TradeRequest& cmd,bool mutation) {
    try {
        auto raw=boost::json::parse(field(row,0,4).value()).as_object();
        auto r=ordered(raw,{"Outcome","Recorded","CommandEpoch","NextSequence","Trade","Player","Message","NotificationEventId"});
        auto op=field(row,0,1).value(),outcome=cmd_text(r,"Outcome");
        auto sequence=cmd.sequence;
        if(!trade_mutation(op) || (mutation && op!=cmd.operation) || field(row,0,3)!=outcome ||
           !r.at("Recorded").as_bool() || cmd_number(r,"CommandEpoch")!=cmd.command_epoch ||
           sequence==INT64_MAX || cmd_number(r,"NextSequence")!=sequence+1) throw std::invalid_argument("result identity");
        auto state_for=[&]() -> std::string {
            if(outcome=="Created" && op=="CreateTrade") return "Open";
            if(outcome=="OfferUpdated" && op=="UpdateOffer") return "Open";
            if(outcome=="AcceptedAwaitingPeer" && op=="AcceptOffer") return "Open";
            if(outcome=="OfferChanged" && (op=="UpdateOffer" || op=="AcceptOffer")) return "Open";
            if(outcome=="AssetChanged" && (op=="UpdateOffer" || op=="AcceptOffer")) return op=="UpdateOffer"?"Open":"Rejected";
            if(outcome=="CapacityExceeded" && op=="AcceptOffer") return "Rejected";
            if(op!="CreateTrade" && (outcome=="Cancelled" || outcome=="Rejected" || outcome=="Completed" || outcome=="Expired")) return outcome;
            if(op=="CreateTrade" && (outcome=="InvalidInput" || outcome=="PeerNotFound" || outcome=="ActiveTradeExists")) return "";
            if(op!="CreateTrade" && (outcome=="NotParticipant" || outcome=="NotFound")) return "";
            throw std::invalid_argument("outcome");
        };
        auto state=state_for();
        if(state.empty()) {
            if(field(row,0,2) || !r.at("Trade").is_null() || !r.at("Player").is_null()) throw std::invalid_argument("unexpected trade");
        } else {
            auto t=ordered(r.at("Trade").as_object(),{"TradeId","State","Revision","OfferVersion","OfferHash","UserA","UserB","GoldA","GoldB","LinesA","LinesB","AcceptedA","AcceptedB","ExpiresAtUnixMs"});
            auto p=ordered(r.at("Player").as_object(),{"UserId","Revision","Gold","Stacks"});
            auto a=cmd_text(t,"UserA"),b=cmd_text(t,"UserB");
            if(field(row,0,2)!=cmd_text(t,"TradeId") || cmd_text(t,"State")!=state || a.empty() || b.empty() || a==b ||
                (a!=user && b!=user) || cmd_text(p,"UserId")!=user || cmd_number(p,"Revision")<0) throw std::invalid_argument("result participant");
            for(auto side:{"LinesA","LinesB"}) if(t.at(side).is_array()) for(auto& line:t.at(side).as_array()) if(!line.is_null()) line=ordered(line.as_object(),{"StackId","Quantity"});
            if(p.at("Stacks").is_array()) for(auto& stack:p.at("Stacks").as_array()) if(!stack.is_null()) stack=ordered(stack.as_object(),{"StackId","Slot","ItemId","DefinitionVersion","Quantity","MaxStack","Tradable"});
            r["Trade"]=std::move(t);r["Player"]=std::move(p);
        }
        return r;
    } catch(const std::exception&) {svc.pool.schema_failure_flag()=true;throw DbError("42804");}
}
bool reached(PGconn* c,const Result& epoch) {
    return field(query(c,"SELECT clock_timestamp() >= $1;",{{1184,field(epoch,0,3)}}),0,0)=="t";
}
std::int64_t increment(std::int64_t value) {return value==INT64_MAX?INT64_MIN:value+1;}
Object get_result(Services& svc,PGconn* c,const std::string& user,const Result& root,const gameshared::TradeRequest& cmd) {
    auto e=bigint(cmd.command_epoch);auto seq=cmd.sequence;
    auto r=locked_result(c,{str(user),e,bigint(seq)});
    if(PQntuples(r.get())) return stored_response(svc,r,user,cmd,false);
    auto epoch=epoch_row(c,str(user),e);
    if(!PQntuples(epoch.get())) return command_error(cmd,"ResultUnknown","The command epoch is not available.");
    bool closed=field(epoch,0,1)=="t";bool elapsed=reached(c,epoch);
    auto last=number(epoch,0,2,svc.pool);
    if(seq<=last) return command_error(cmd,closed || elapsed?"ResultExpired":"ResultUnknown","A prior command result is not available.");
    if(closed || elapsed || field(root,0,2)!=e.value) return command_error(cmd,"NotExecuted","This command cannot be executed by its old epoch.");
    if(seq==increment(last)) return command_error(cmd,"RetrySameCommand","The command was not accepted; retry this exact command.");
    return command_error(cmd,"ResultUnknown","No durable result is available yet.");
}
Object run_mutation(Services& svc,PGconn* c,const std::string& user,const Result& root,const gameshared::TradeRequest& cmd,bool entered,bool null_line) {
    auto e=bigint(cmd.command_epoch);auto sequence=cmd.sequence;auto op=cmd.operation;
    if(field(root,0,2)!=e.value) return command_error(cmd,"CommandEpochExpired","Open the current command epoch and retry.");
    auto epoch=epoch_row(c,str(user),e);
    if(!PQntuples(epoch.get()) || field(epoch,0,1)=="t" || reached(c,epoch)) return command_error(cmd,"CommandEpochExpired","The command epoch is closed.");
    // The reference accesses each line while hashing, after its epoch checks.
    if(null_line) throw std::invalid_argument("Null trade line");
    auto next=increment(number(epoch,0,2,svc.pool));auto hash=input_hash(cmd);
    Params key{str(user),e,bigint(sequence)};
    auto stored=locked_result(c,key);
    auto conflict=[&](const char* outcome,const char* message){auto r=command_error(cmd,outcome,message);r["NextSequence"]=next;return r;};
    if(PQntuples(stored.get())) {
        if(field(stored,0,0)!=hash) return conflict("IdempotencyConflict","The sequence was already used with different input.");
        return stored_response(svc,stored,user,cmd,true);
    }
    if(field(query(c,"SELECT EXISTS(SELECT 1 FROM trade_proof.normal_command_result WHERE user_id=$1 AND epoch=$2 AND sequence=$3);",key),0,0)=="t")
        return conflict("IdempotencyConflict","The sequence was already used by a normal progress command.");
    if(!entered || !runtime_allowed(c,svc.proof)) return command_error(cmd,"Unavailable","Progress runtime is unavailable.");
    if(sequence!=next) return conflict("SequenceOutOfOrder","Use the next sequence or retry a known command.");
    if(!svc.dispatcher.accept_mutation(user,op)) return command_error(cmd,"Busy","The user mutation rate limit is full; retry the same command.");
    auto r=mutate(svc,c,user,root,cmd);
    r["Recorded"]=true;r["CommandEpoch"]=cmd.command_epoch;r["NextSequence"]=increment(sequence);
    query(c,"UPDATE trade_proof.command_epoch SET last_sequence=$1 WHERE user_id=$2 AND epoch=$3;",{bigint(sequence),str(user),e});
    std::optional<std::string> id;
    if(r.at("Trade").is_object()) id=cmd_text(r.at("Trade").as_object(),"TradeId");
    query(c,"INSERT INTO trade_proof.command_result(user_id,epoch,sequence,input_hash,operation,trade_id,outcome,payload) VALUES($1,$2,$3,$4,$5,$6,$7,CAST($8 AS jsonb));",
          {str(user),e,bigint(sequence),str(hash),str(op),{2950,id},str(cmd_text(r,"Outcome")),str(boost::json::serialize(r))});
    return r;
}
