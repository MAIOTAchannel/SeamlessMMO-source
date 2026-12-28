std::int64_t wallet(Services& svc,PGconn* c,const std::string& user) {
    return scalar_number(query(c,"SELECT balance FROM trade_proof.wallet WHERE user_id=$1 FOR UPDATE;",{str(user)}),svc.pool);
}
Object update_offer(Services& svc,PGconn* c,const TradeRow& t,const std::string& actor,const gameshared::TradeRequest& cmd) {
    int side=t.side(actor);
    auto gold=cmd.gold; Offer own;
    auto asset_changed=[&] {return with_trade(svc,c,actor,view(svc,c,t.id),"AssetChanged","The offered assets are no longer available.");};
    if(gold>wallet(svc,c,actor)) return asset_changed();
    for(auto& line:cmd.lines) {
        auto id=parse_guid(line.stack_id).value();
        auto r=query(c,"SELECT stack_id,item_definition_id,definition_version,quantity FROM trade_proof.inventory_stack WHERE stack_id=$1 AND user_id=$2 FOR UPDATE;",{uuid(id),str(actor)});
        if(!PQntuples(r.get())) return asset_changed();
        auto item=typed_field(r,0,1,{25,1042,1043}).value();auto def=svc.catalogs.item_catalog.find(item);
        auto version=number(r,0,2,svc.pool,23),quantity=line.quantity;
        if(!def || !def->tradable || def->definition_version!=version || number(r,0,3,svc.pool)<quantity) return asset_changed();
        own.push_back({typed_field(r,0,0,{2950}).value(),item,version,quantity});
    }
    Param side_param{23,std::to_string(side)};
    query(c,"DELETE FROM trade_proof.trade_offer WHERE trade_id=$1 AND side=$2;",{uuid(t.id),side_param});
    for(std::size_t i=0;i<own.size();++i) {
        auto& l=own[i];
        query(c,"INSERT INTO trade_proof.trade_offer(trade_id,side,line_no,source_stack_id,item_definition_id,definition_version,quantity) VALUES($1,$2,$3,$4,$5,$6,$7);",
            {uuid(t.id),side_param,{23,std::to_string(i)},uuid(l.id),str(l.item),{23,std::to_string(l.version)},bigint(l.quantity)});
    }
    auto a=side==0?own:load_offer(c,t.id,0),b=side==1?own:load_offer(c,t.id,1);
    auto ga=side==0?gold:t.ga,gb=side==1?gold:t.gb;
    if(t.version==INT64_MAX) throw std::overflow_error("offer version");
    query(c,"UPDATE trade_proof.trade SET offer_version=$1, trade_revision=trade_revision+1, offer_hash=$2, gold_a=$3, gold_b=$4, accepted_a_version=NULL, accepted_b_version=NULL WHERE trade_id=$5;",
        {bigint(t.version+1),str(offer_hash(ga,gb,a,b)),bigint(ga),bigint(gb),uuid(t.id)});
    auto trade=view(svc,c,t.id);notify_both(c,trade);return with_trade(svc,c,actor,std::move(trade),"OfferUpdated");
}
struct Stack { std::string id,item;std::int64_t slot,version,quantity; };
struct Chunk {std::string source,destination,item;std::int64_t quantity;};
using Stacks=std::vector<Stack>;
Stacks locked_stacks(Services& svc,PGconn* c,const std::string& user) {
    auto r=query(c,"SELECT stack_id,slot_no,item_definition_id,definition_version,quantity FROM trade_proof.inventory_stack WHERE user_id=$1 ORDER BY slot_no FOR UPDATE;",{str(user)});
    Stacks result;
    for(int i=0;i<PQntuples(r.get());++i) {
        Stack s{typed_field(r,i,0,{2950}).value(),typed_field(r,i,2,{25,1042,1043}).value(),number(r,i,1,svc.pool,23),number(r,i,3,svc.pool,23),number(r,i,4,svc.pool)};
        if(!gameshared::valid_inventory_stack(svc.catalogs.item_catalog,s.item,static_cast<int>(s.version),s.quantity,static_cast<int>(s.slot))) {
            svc.pool.mark_catalog_invalid();throw DbError("");
        }
        result.push_back(s);
    }
    return result;
}
bool remove_offer(Stacks& stacks,const Offer& lines) {
    for(auto& l:lines) {
        auto it=std::ranges::find(stacks,l.id,&Stack::id);
        if(it==stacks.end() || it->item!=l.item || it->version!=l.version || it->quantity<l.quantity) return false;
        it->quantity-=l.quantity;
    }
    std::erase_if(stacks,[](auto& s){return s.quantity==0;});return true;
}
bool add_offer(Services& svc,Stacks& stacks,const Offer& lines,std::vector<Chunk>& moved) {
    for(auto& l:lines) {
        auto d=svc.catalogs.item_catalog.find(l.item);
        if(!d || l.version!=d->definition_version || !d->tradable) return false;
        std::int64_t max=d->max_stack;auto left=l.quantity;
        std::ranges::sort(stacks,{},&Stack::slot);
        for(auto& s:stacks) if(s.item==l.item && s.version==l.version && left) {
            auto n=std::min(max-s.quantity,left);
            if(n>0) {s.quantity+=n;left-=n;moved.push_back({l.id,s.id,l.item,n});}
        }
        while(left>0) {
            int slot=0;
            while(slot<24 && std::ranges::find(stacks,slot,&Stack::slot)!=stacks.end()) ++slot;
            if(slot==24) return false;
            auto n=std::min(left,max);auto id=new_uuid();left-=n;
            stacks.push_back({id,l.item,slot,l.version,n});moved.push_back({l.id,id,l.item,n});
        }
    }
    return true;
}
void save_stacks(PGconn* c,const std::string& user,const Stacks& stacks) {
    query(c,"DELETE FROM trade_proof.inventory_stack WHERE user_id=$1;",{str(user)});
    for(auto& s:stacks) query(c,"INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES($1,$2,$3,$4,$5,$6);",
        {uuid(s.id),str(user),{23,std::to_string(s.slot)},str(s.item),{23,std::to_string(s.version)},bigint(s.quantity)});
}
Object complete_trade(Services& svc,PGconn* c,const TradeRow& t,const std::string& actor) {
    auto ra=lock_root(c,t.a),rb=lock_root(c,t.b);
    if(!PQntuples(ra.get()) || !PQntuples(rb.get())) throw DbError("");
    auto a=locked_stacks(svc,c,t.a),b=locked_stacks(svc,c,t.b);
    auto ga=wallet(svc,c,t.a),gb=wallet(svc,c,t.b);
    auto oa=load_offer(c,t.id,0),ob=load_offer(c,t.id,1);
    auto reject=[&](std::string outcome,std::string message) {
        terminalize(svc,c,t,"Rejected");return with_trade(svc,c,actor,view(svc,c,t.id),outcome,message);
    };
    if(ga<t.ga || gb<t.gb || !remove_offer(a,oa) || !remove_offer(b,ob)) return reject("AssetChanged","Assets changed before completion.");
    ga-=t.ga;gb-=t.gb;
    std::vector<Chunk> da,db;
    if(ga>1000000000-t.gb || gb>1000000000-t.ga || !add_offer(svc,a,ob,da) || !add_offer(svc,b,oa,db))
        return reject("CapacityExceeded","The final inventories cannot hold the trade.");
    save_stacks(c,t.a,a);save_stacks(c,t.b,b);
    query(c,"UPDATE trade_proof.wallet SET balance=$1 WHERE user_id=$2;",{bigint(ga+t.gb),str(t.a)});
    query(c,"UPDATE trade_proof.wallet SET balance=$1 WHERE user_id=$2;",{bigint(gb+t.ga),str(t.b)});
    auto revise=[&](const std::string& u) {return scalar_number(query(c,"UPDATE trade_proof.player_root SET progress_revision=progress_revision+1, active_trade_id=NULL WHERE user_id=$1 RETURNING progress_revision;",{str(u)}),svc.pool);};
    auto va=revise(t.a),vb=revise(t.b);
    query(c,"UPDATE trade_proof.trade SET state='Completed', trade_revision=trade_revision+1, completed_at=clock_timestamp() WHERE trade_id=$1;",{uuid(t.id)});
    auto trade=view(svc,c,t.id);
    query(c,"INSERT INTO trade_proof.trade_result(trade_id,revision_a,revision_b,payload) VALUES($1,$2,$3,CAST($4 AS jsonb));",{uuid(t.id),bigint(va),bigint(vb),str(boost::json::serialize(Object{{"Trade",trade},{"RevisionA",va},{"RevisionB",vb}}))});
    int entry=0;
    auto ledger=[&](const std::string& user,std::int64_t amount,std::optional<std::string> item={},std::optional<std::string> src={},std::optional<std::string> dest={}) {
        query(c,"INSERT INTO trade_proof.asset_ledger(trade_id,entry_no,user_id,asset_kind,definition_id,amount,stack_id,source_stack_id,destination_stack_id) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9);",
            {uuid(t.id),{21,std::to_string(entry++)},str(user),str(item?"Stack":"Gold"),{25,item},bigint(amount),{2950,dest?dest:src},{2950,src},{2950,dest}});
    };
    ledger(t.a,-t.ga);ledger(t.a,t.gb);ledger(t.b,-t.gb);ledger(t.b,t.ga);
    for(auto& l:oa) ledger(t.a,-l.quantity,l.item,l.id);
    for(auto& l:ob) ledger(t.b,-l.quantity,l.item,l.id);
    for(auto& l:da) ledger(t.a,l.quantity,l.item,l.source,l.destination);
    for(auto& l:db) ledger(t.b,l.quantity,l.item,l.source,l.destination);
    notify_trade(c,trade,t.a,va);notify_trade(c,trade,t.b,vb);
    return with_trade(svc,c,actor,std::move(trade),"Completed");
}
Object mutate(Services& svc,PGconn* c,const std::string& actor,const Result& root,const gameshared::TradeRequest& cmd) {
    auto op=cmd.operation;
    if(op=="CreateTrade") return create_trade(svc,c,actor,root,cmd.peer_user_id);
    auto id=parse_guid(cmd.trade_id).value();
    auto t=read_trade(svc,c,id,true);
    if(!t) return response("NotFound","The trade does not exist.");
    auto side=t->side(actor);
    if(side<0) return response("NotParticipant","The user is not in this trade.");
    if(expired(svc,c,*t) || t->state!="Open") {
        auto trade=view(svc,c,id);auto state=cmd_text(trade,"State");return with_trade(svc,c,actor,std::move(trade),state);
    }
    if(op=="CancelTrade") {
        terminalize(svc,c,*t,"Cancelled");return with_trade(svc,c,actor,view(svc,c,id),"Cancelled");
    }
    if(t->version!=cmd.offer_version || (op=="AcceptOffer" && !common::fixed_time_equal(t->hash,cmd.offer_hash)))
        return with_trade(svc,c,actor,view(svc,c,id),"OfferChanged","The offer version or hash is stale.");
    if(op=="UpdateOffer") return update_offer(svc,c,*t,actor,cmd);
    auto statement=std::string("UPDATE trade_proof.trade SET ")+(side==0?"accepted_a_version":"accepted_b_version")+"=$1, trade_revision=trade_revision+1 WHERE trade_id=$2;";
    query(c,statement.c_str(),{bigint(t->version),uuid(id)});
    t=read_trade(svc,c,id,true);
    if(t->accept_a!=std::to_string(t->version) || t->accept_b!=std::to_string(t->version)) {
        auto trade=view(svc,c,id);notify_both(c,trade);return with_trade(svc,c,actor,std::move(trade),"AcceptedAwaitingPeer");
    }
    return complete_trade(svc,c,*t,actor);
}
