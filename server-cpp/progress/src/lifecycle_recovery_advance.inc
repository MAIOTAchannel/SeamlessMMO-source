using C2 = gameshared::ZoneLifecycleFullC2;
using Phase = gameshared::ZoneLifecycleAuthorityPhase;
using Intent = gameshared::ZoneLifecycleOperationIntent;
using Role = gameshared::ZoneLifecycleAuthorityRole;
using Seal = gameshared::ZoneLifecycleOutboxSealState;
using Action = gameshared::ZoneLifecycleRecoveryAction;
enum class Advance { inspect, close, switch_zone, cancel };

std::string authorize_locked(PGconn* c,Services& svc,const object& expected,const object& owner,const VerifiedRecord& record) {
    if (!valid_lease(expected) || !valid_owner(owner) || !owner_matches(expected,owner) || !signed_claim(svc,expected))
        return "InvalidAuthority";
    auto user=text(expected,"UserId");
    auto row=load_claim(c,user);
    if (!PQntuples(row.get())) return "RecoveryNotFound";
    auto lease=lease_from_row(user,row);
    for (auto& [key,value]:lease) if (expected.at(key)!=value) return "StaleClaim";
    if (!owner_matches(lease,owner) || !matches_row(row,lease,record)) return "StaleClaim";
    if (gameshared::lifecycle_original_authority_hash(record.data.original_c2)!=text(lease,"OriginalAuthoritySha256") ||
        gameshared::lifecycle_original_authority_key(record.data.original_c2)!=text(lease,"OriginalAuthorityKey")) return "LineageMismatch";
    return "";
}
struct Placement {
    std::string id,state,reason;
    Json final=nullptr;
    bool matches{};
};
Placement load_placement(PGconn* c,const C2& tuple) {
    auto row=query(c,"SELECT session_epoch,zone_id,zone_name,state,final_event_sequence,close_reason FROM trade_proof.player_zone_placement "
        "WHERE user_id=$1 AND placement_id=$2 FOR UPDATE;",{{25,tuple.user_id},{2950,tuple.placement_id}});
    check_row(row,{20,25,25,25,20,25},{4,5});
    if (!PQntuples(row.get())) return {};
    Placement p;
    p.id=tuple.placement_id; p.state=field(row,0,3).value(); p.reason=field(row,0,5).value_or("");
    if (field(row,0,4)) p.final=number(row,4);
    p.matches=number(row,0)==tuple.session_epoch && field(row,0,1)==tuple.zone_id && field(row,0,2)==tuple.zone_name;
    return p;
}
object advance_result(std::string_view outcome,std::string_view classification="",const Placement& source={},
        const Placement& dest={},std::string_view hash="") {
    return {{"Outcome",outcome},{"Classification",classification},{"SourcePlacementId",source.id},{"SourceState",source.state},
        {"SourceFinalSequence",source.final},{"SourceCloseReason",source.reason},{"DestinationPlacementId",dest.id},
        {"DestinationState",dest.state},{"SwitchInputSha256",hash}};
}
bool can_seal(PGconn* c,const C2& tuple,std::int64_t final) {
    auto row=query(c,"SELECT max(event_sequence) FROM trade_proof.reward_event_result WHERE user_id=$1 AND placement_id=$2;",
        {{25,tuple.user_id},{2950,tuple.placement_id}});
    return std::stoll(typed_field(row,0,0,{20}).value_or("0"))<=final;
}
gameshared::ZonePlacementRequest placement_request(const C2& t) {
    return {t.protocol_version,t.user_id,t.session_epoch,t.auth_session_id,t.consumer_epoch,t.consumer_claim_id,
        t.gateway_instance_id,t.routing_owner_fencing_token,t.placement_id,t.zone_id,t.zone_name};
}
void change_one(PGconn* c,const char* sql,const std::vector<Param>& params) {
    auto result=query(c,sql,params);
    if (std::string_view(PQcmdTuples(result.get()))!="1") throw DbError("");
}
void seal(PGconn* c,const C2& t,std::int64_t final) {
    change_one(c,"UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=$1,close_reason='Sealed' "
        "WHERE user_id=$2 AND placement_id=$3 AND state='Active';",{{20,std::to_string(final)},{25,t.user_id},{2950,t.placement_id}});
}
object switch_placement(PGconn* c,const gameshared::ZoneLifecycleAuthorityRecord& rec,bool inspect,Placement source,bool& mutated) {
    const auto handoff=rec.handoff.value().payload().value();
    const auto& s=handoff.source;
    const auto& d=handoff.destination;
    const auto& ids=rec.correlations;
    auto final=rec.outbox.final_sequence;
    gameshared::ZonePlacementSwitchRequest request{placement_request(s),placement_request(d),final,ids.transfer_id,ids.handoff_id,ids.handoff_payload_hash};
    auto hash=gameshared::zone_placement_switch_hash(request).value();
    auto receipt=query(c,R"(SELECT handoff_id,input_hash,handoff_payload_hash,source_placement_id,source_session_epoch,source_zone_id,source_zone_name,
        destination_placement_id,destination_session_epoch,destination_zone_id,destination_zone_name,final_event_sequence,outcome
        FROM trade_proof.player_zone_switch_result WHERE user_id=$1 AND transfer_id=$2 FOR UPDATE;)",{{25,s.user_id},{2950,ids.transfer_id}});
    check_row(receipt,{2950,25,25,2950,20,25,25,2950,20,25,25,20,25});
    if (PQntuples(receipt.get())) {
        bool matches=field(receipt,0,0)==ids.handoff_id && field(receipt,0,1)==hash && field(receipt,0,2)==ids.handoff_payload_hash &&
            field(receipt,0,3)==s.placement_id && number(receipt,4)==s.session_epoch && field(receipt,0,5)==s.zone_id && field(receipt,0,6)==s.zone_name &&
            field(receipt,0,7)==d.placement_id && number(receipt,8)==d.session_epoch && field(receipt,0,9)==d.zone_id && field(receipt,0,10)==d.zone_name &&
            number(receipt,11)==final && field(receipt,0,12)=="Ok";
        return advance_result(matches?"Ok":"RecoveryConflict",matches?"RecordedSwitchHistorical":"ConflictingSwitchReceipt",source,{},hash);
    }
    if (!inspect) {
        auto& t=rec.original_c2;
        auto registration=query(c,R"(SELECT 1 FROM trade_proof.player_root root
            JOIN trade_proof.session_registration registration ON registration.user_id=root.user_id AND registration.auth_session_id=$1 AND registration.session_epoch=$2
            WHERE root.user_id=$3 AND root.session_epoch=$2 FOR UPDATE OF root,registration;)",{{2950,t.auth_session_id},{20,std::to_string(t.session_epoch)},{25,t.user_id}});
        if (!PQntuples(registration.get())) return advance_result("LineageMismatch");
        source=load_placement(c,s);
    }
    auto dest=load_placement(c,d);
    if (!source.matches || !dest.matches) return advance_result("RecoveryRequired","MissingSwitchPartner",source,dest,hash);
    if ((inspect && rec.phase>=Phase::lifecycle_recorded) || (source.state=="Closed" && dest.state=="Active"))
        return advance_result("RecoveryConflict","MissingSwitchReceipt",source,dest,hash);
    if (source.state!="Active" || dest.state!="Prepared") return advance_result("RecoveryRequired","RecoveryRequired",source,dest,hash);
    if (inspect) return advance_result("Ok","PendingSwitch",source,dest,hash);
    if (!can_seal(c,s,final)) return advance_result("FinalSequenceTooLow","Conflict",source,dest,hash);
    seal(c,s,final);
    change_one(c,"UPDATE trade_proof.player_zone_placement SET state='Active' WHERE user_id=$1 AND placement_id=$2 AND state='Prepared';",
        {{25,d.user_id},{2950,d.placement_id}});
    change_one(c,R"(INSERT INTO trade_proof.player_zone_switch_result(
        user_id,transfer_id,handoff_id,input_hash,handoff_payload_hash,source_placement_id,source_session_epoch,source_zone_id,source_zone_name,
        destination_placement_id,destination_session_epoch,destination_zone_id,destination_zone_name,final_event_sequence,outcome)
        VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,'Ok');)",{{25,s.user_id},{2950,ids.transfer_id},
        {2950,ids.handoff_id},{25,hash},{25,ids.handoff_payload_hash},{2950,s.placement_id},{20,std::to_string(s.session_epoch)},
        {25,s.zone_id},{25,s.zone_name},{2950,d.placement_id},{20,std::to_string(d.session_epoch)},{25,d.zone_id},{25,d.zone_name},{20,std::to_string(final)}});
    source.state="Closed"; source.final=final; source.reason="Sealed"; dest.state="Active"; mutated=true;
    return advance_result("Ok","RecordedSwitchHistorical",source,dest,hash);
}
// Hand the exclusive claim to the destination journal. Its recorded results do
// not determine its final sequence: the destination Zone must drain and seal it.
bool valid_switch_handoff(PGconn* c,const VerifiedRecord& source,const VerifiedRecord& destination) {
    const auto& rec=source.data;
    const auto& next=destination.data;
    if (!gameshared::is_recovering_switch_destination(rec,next)) return false;
    const auto& s=rec.original_c2;
    const auto& d=next.original_c2;
    if (!PQntuples(load_lineage(c,d,d.user_id).get()) || PQntuples(load_consumer(c,d.user_id).get())) return false;
    auto src=load_placement(c,s);
    auto dst=load_placement(c,d);
    if (!src.matches || src.state!="Closed" || src.reason!="Sealed" || src.final!=rec.outbox.final_sequence ||
        !dst.matches || dst.state!="Active" || !dst.final.is_null() || !dst.reason.empty()) return false;
    auto open=query(c,"SELECT placement_id FROM trade_proof.player_zone_placement WHERE user_id=$1 AND state IN ('Active','Prepared') FOR UPDATE;",
        {{25,d.user_id}});
    if (PQntuples(open.get())!=1 || field(open,0,0)!=d.placement_id) return false;
    if (next.role==Role::transfer_prepared) {
        if (PQntuples(query(c,"SELECT 1 FROM trade_proof.reward_event_result WHERE user_id=$1 AND placement_id=$2 LIMIT 1;",
            {{25,d.user_id},{2950,d.placement_id}}).get())) return false;
    } else if (PQntuples(query(c,"SELECT 1 FROM trade_proof.player_lifecycle_recovery_completion WHERE user_id=$1 AND recovery_id=$2;",
        {{25,d.user_id},{2950,next.correlations.recovery_id}}).get())) return false;
    bool mutated=false;
    auto receipt=switch_placement(c,rec,true,src,mutated);
    return text(receipt,"Classification")=="RecordedSwitchHistorical";
}

object advance_placement(PGconn* c,const gameshared::ZoneLifecycleAuthorityRecord& r,Advance op,bool& mutated) {
    if (op==Advance::switch_zone) return switch_placement(c,r,false,{},mutated);
    auto& t=r.original_c2;
    auto p=load_placement(c,t);
    if (!p.matches) return advance_result("LineageMismatch");
    if (r.operation_intent==Intent::switch_ && r.handoff) return switch_placement(c,r,true,p,mutated);
    bool close=r.operation_intent==Intent::close;
    bool cancel=r.operation_intent==Intent::cancel_prepared;
    if (!close && !cancel) {
        if (r.role!=Role::transfer_prepared && r.phase!=Phase::commit_intent && p.state=="Active")
            return advance_result("Ok","Active",p);
        return advance_result("RecoveryRequired","RecoveryRequired",p);
    }
    const auto final=close?r.outbox.final_sequence:0;
    const auto reason=close?"Sealed":"PreparedCanceled";
    const auto recorded=close?"RecordedClose":"RecordedPreparedCancel";
    if (p.state=="Closed") {
        bool match=p.reason==reason && p.final==final;
        return advance_result(match?"Ok":"RecoveryConflict",match?recorded:"Conflict",p);
    }
    if (p.state!=(close?"Active":"Prepared")) return advance_result("RecoveryRequired","RecoveryRequired",p);
    if (op==Advance::inspect) {
        if (r.phase>=Phase::lifecycle_recorded) return advance_result("RecoveryConflict",close?"MissingCloseResult":"MissingPreparedCancelResult",p);
        return advance_result("Ok",cancel?"PendingPreparedCancel":r.phase==Phase::lifecycle_intent?"PendingClose":"Active",p);
    }
    if (close) {
        if (!can_seal(c,t,final)) return advance_result("FinalSequenceTooLow","Conflict",p);
        seal(c,t,final);
    } else {
        auto events=query(c,"SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=$1 AND placement_id=$2;",{{25,t.user_id},{2950,t.placement_id}});
        if (number(events,0)!=0) return advance_result("RecoveryConflict","Conflict",p);
        change_one(c,"UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=0,close_reason='PreparedCanceled' "
            "WHERE user_id=$1 AND placement_id=$2 AND state='Prepared';",{{25,t.user_id},{2950,t.placement_id}});
    }
    p.state="Closed"; p.reason=reason; p.final=final; mutated=true;
    return advance_result("Ok",recorded,p);
}
object lifecycle_request_dto() {
    return {{"ProtocolVersion",2},{"ExpectedClaim",lease_dto()},{"CurrentAuthorityRecord",""},{"CurrentRecoveryAuthority",owner_dto()}};
}
common::HttpResponse advance_request(Services& svc,const common::HttpRequest& req,Advance op) {
    using enum common::http::status;
    object dto=lifecycle_request_dto();
    if (auto error = read_lifecycle_dto(req,dto)) return common::response(*error);
    auto bytes=dto_bytes(dto,"CurrentAuthorityRecord");
    if (!bytes) return common::response(bad_request);
    auto record=verify_record(*bytes);
    if (dto.at("ProtocolVersion").as_int64()!=2 || !dto.at("ExpectedClaim").is_object() || !valid_lease(dto.at("ExpectedClaim").as_object()) ||
        !dto.at("CurrentRecoveryAuthority").is_object() || !valid_owner(dto.at("CurrentRecoveryAuthority").as_object()) || !record)
        return aspnet_json_reply(ok,advance_result("InvalidInput"));
    auto& r=record->data;
    if (op!=Advance::inspect) {
        bool legal=r.role==Role::main && r.phase==Phase::lifecycle_intent;
        if (op==Advance::cancel) legal=legal && r.operation_intent==Intent::cancel_prepared && r.recovery_action==Action::cancel_prepared && r.outbox.seal_state==Seal::never_opened;
        else legal=legal && r.outbox.seal_state==Seal::sealed && !r.correlations.retirement_id.empty() &&
            (op==Advance::close?r.operation_intent==Intent::close:r.operation_intent==Intent::switch_ && r.handoff.has_value());
        if (!legal) return aspnet_json_reply(ok,advance_result("InvalidTransition"));
    }
    auto& expected=dto.at("ExpectedClaim").as_object();
    const auto user=text(expected,"UserId");
    object result=advance_result("Unavailable");
    if (!svc.dispatcher.run(user,[&] {
        try {
            auto lease=svc.pool.acquire(); auto* c=lease.get(); Transaction tx(c);
            if (!enter(svc,c,user)) return;
            auto denied=authorize_locked(c,svc,expected,dto.at("CurrentRecoveryAuthority").as_object(),*record);
            if (!denied.empty()) { result=advance_result(denied); return; }
            bool mutated=false;
            auto response=advance_placement(c,r,op,mutated);
            if (mutated) {
                if (!runtime_allowed(c,false)) return;
                tx.commit();
            }
            result=std::move(response);
        } catch (const DbError& e) {
            if (e.state=="23505") result=advance_result("RecoveryConflict");
            else if (op!=Advance::inspect) svc.metrics.save_failures.add(1,{"lifecycle_recovery"});
        } catch (const std::bad_optional_access&) {
            svc.pool.schema_failure_flag().store(true);
            if (op!=Advance::inspect) svc.metrics.save_failures.add(1,{"lifecycle_recovery"});
        }
    })) result=advance_result("Busy");
    return aspnet_json_reply(ok,result);
}
