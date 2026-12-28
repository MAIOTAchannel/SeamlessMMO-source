Param bigint(std::int64_t n) {return {20,std::to_string(n)};}
Param uuid(const std::string& id) {return {2950,id};}
Param str(const std::string& v) {return {25,v};}
std::string new_uuid() {
    auto id=common::make_guid();if(!id) throw DbError("");return *id;
}
Offer load_offer(PGconn* c,const std::string& id,int side) {
    auto r=query(c,"SELECT source_stack_id,item_definition_id,definition_version,quantity FROM trade_proof.trade_offer WHERE trade_id=$1 AND side=$2 ORDER BY line_no;",{uuid(id),{23,std::to_string(side)}});
    Offer out;
    for(int i=0;i<PQntuples(r.get());++i) out.push_back({typed_field(r,i,0,{2950}).value(),typed_field(r,i,1,{25,1042,1043}).value(),std::stoi(typed_field(r,i,2,{20,21,23}).value()),std::stoll(typed_field(r,i,3,{20,21,23}).value())});
    return out;
}
struct TradeRow {
    std::string id,a,b,state,hash,expires;
    std::int64_t version,revision,ga,gb,ms;
    std::optional<std::string> accept_a,accept_b;
    int side(const std::string& user) const {return user==a?0:user==b?1:-1;}
};

std::optional<TradeRow> read_trade(Services& svc,PGconn* c,const std::string& id,bool lock) {
    auto statement=std::string("SELECT trade_id,user_a,user_b,state,offer_version,trade_revision,offer_hash,gold_a,gold_b,expires_at,accepted_a_version,accepted_b_version,"
        "to_json(expires_at)#>>'{}', CASE WHEN pg_typeof(expires_at)='timestamptz'::regtype THEN "
        "floor(extract(epoch FROM (to_json(expires_at)#>>'{}')::timestamptz)*1000)::text "
        "END FROM trade_proof.trade WHERE trade_id=$1")+(lock?" FOR UPDATE;":";");
    auto r=checked_record(query(c,statement.c_str(),{uuid(id)}),{2950,25,25,25,20,20,25,20,20,1184,20,20});
    if(!PQntuples(r.get())) return {};
    const auto epoch = field(r,0,13).value();
    constexpr std::int64_t min_ms = -62135596800000LL, max_ms = 253402300799999LL;
    auto ms = epoch == "Infinity" ? max_ms : epoch == "-Infinity" ? min_ms : std::stoll(epoch);
    if (ms < min_ms || ms > max_ms) { svc.pool.schema_failure_flag() = true; throw DbError("42804"); }
    return TradeRow{field(r,0,0).value(),field(r,0,1).value(),field(r,0,2).value(),field(r,0,3).value(),field(r,0,6).value(),field(r,0,12).value(),
        number(r,0,4,svc.pool),number(r,0,5,svc.pool),number(r,0,7,svc.pool),number(r,0,8,svc.pool),ms,field(r,0,10),field(r,0,11)};
}
Object view(Services& svc,PGconn* c,const std::string& id) {
    auto t=read_trade(svc,c,id,false).value();
    auto lines=[&](int side) {
        std::vector<gameshared::TradeLine> result;
        for(auto& l:load_offer(c,id,side)) result.push_back({l.id,l.quantity});
        return result;
    };
    return wire_trade({id,t.state,t.revision,t.version,t.hash,t.a,t.b,t.ga,t.gb,lines(0),lines(1),
        t.accept_a==std::to_string(t.version),t.accept_b==std::to_string(t.version),t.ms});
}
void notify_trade(PGconn* c,const Object& trade,const std::string& user,std::optional<std::int64_t> revision={}) {
    query(c,"INSERT INTO trade_proof.progress_outbox(event_id,trade_id,recipient_user_id,event_kind,trade_revision,progress_revision,payload) VALUES($1,$2,$3,'TradeChanged',$4,$5,CAST($6 AS jsonb)) ON CONFLICT(trade_id,recipient_user_id,trade_revision,event_kind) DO NOTHING;",
        {uuid(new_uuid()),uuid(cmd_text(trade,"TradeId")),str(user),bigint(cmd_number(trade,"Revision")),{20,revision?std::optional(std::to_string(*revision)):std::nullopt},str(boost::json::serialize(trade))});
}
void notify_both(PGconn* c,const Object& trade) {
    notify_trade(c,trade,cmd_text(trade,"UserA"));notify_trade(c,trade,cmd_text(trade,"UserB"));
}
void terminalize(Services& svc,PGconn* c,const TradeRow& t,const std::string& state) {
    query(c,"UPDATE trade_proof.trade SET state=$1, trade_revision=trade_revision+1 WHERE trade_id=$2 AND state='Open';",{str(state),uuid(t.id)});
    query(c,"UPDATE trade_proof.player_root SET active_trade_id=NULL WHERE user_id IN ($1,$2) AND active_trade_id=$3;",{str(t.a),str(t.b),uuid(t.id)});
    notify_both(c,view(svc,c,t.id));
}
bool expired(Services& svc,PGconn* c,const TradeRow& t) {
    if(t.state!="Open" || field(query(c,"SELECT clock_timestamp() >= $1;",{{1184,t.expires}}),0,0)!="t") return false;
    terminalize(svc,c,t,"Expired");return true;
}
Object with_trade(Services& svc,PGconn* c,const std::string& actor,Object trade,std::string outcome,std::string message={}) {
    auto r=response(outcome,message);r["Trade"]=std::move(trade);r["Player"]=load_trade_player(svc,c,str(actor));return r;
}
Object create_trade(Services& svc,PGconn* c,const std::string& actor,const Result& root,const std::string& peer) {
    if(actor==peer) return response("InvalidInput","A trade requires two users.");
    auto peer_root=lock_root(c,peer);
    if(!PQntuples(peer_root.get())) return response("PeerNotFound","The other user has not registered.");
    for(auto prior:{field(root,0,3),field(peer_root,0,3)}) if(prior) {
        if(auto t=read_trade(svc,c,*prior,true)) expired(svc,c,*t);
    }
    auto a=lock_root(c,actor),b=lock_root(c,peer);
    if(field(a,0,3) || field(b,0,3)) return response("ActiveTradeExists","One of the users already has an active trade.");
    auto id=new_uuid();auto hash=offer_hash(0,0,{},{});
    query(c,"INSERT INTO trade_proof.trade(trade_id,user_a,user_b,state,offer_version,trade_revision,offer_hash,gold_a,gold_b,expires_at) VALUES($1,$2,$3,'Open',0,0,$4,0,0,clock_timestamp()+interval '120 seconds');",{uuid(id),str(actor),str(peer),str(hash)});
    query(c,"UPDATE trade_proof.player_root SET active_trade_id=$1 WHERE user_id IN ($2,$3);",{uuid(id),str(actor),str(peer)});
    auto trade=view(svc,c,id);notify_both(c,trade);return with_trade(svc,c,actor,std::move(trade),"Created");
}
