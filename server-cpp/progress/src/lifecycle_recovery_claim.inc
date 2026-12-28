using Json = boost::json::value;

object owner_dto() {
    return {{"GatewayInstanceId",""},{"RoutingOwnerFencingToken",0},{"ZoneRegistrationValidated",false},
        {"RecoveryLeaseValidated",false},{"RedisOwnershipValidated",false}};
}

std::optional<std::string> decode_dto_bytes(std::string encoded) {
    std::erase_if(encoded,[](char ch){ return ch==' ' || ch=='\t' || ch=='\n' || ch=='\r'; });
    if (encoded.empty()) return std::string{};
    return common::base64_decode(encoded);
}

// Use the declared defaults for every occurrence of a nested DTO. A second
// object replaces the first, including members omitted from the second.
bool bind_lifecycle_fields(const DtoValue& input,object& output,bool strict = false) {
    const object defaults = output;
    return bind_dto_object(input,[&](std::string_view supplied,const DtoValue& value) {
        for (const auto& [name,initial] : defaults) {
            if (!dto_name(supplied,name)) continue;
            auto& field = output.at(name);
            if (initial.is_object()) {
                if (value.is_null()) {
                    field = nullptr;
                    return true;
                }
                object child = initial.as_object();
                if (!bind_lifecycle_fields(value,child)) return false;
                field = std::move(child);
            } else if (initial.is_bool()) {
                bool converted;
                if (!dto_bool(value,converted)) return false;
                field = converted;
            } else if (initial.is_string()) {
                std::string converted;
                if (!dto_string(value,converted)) return false;
                if ((name.ends_with("AuthorityRecord") || name=="SavedEventBytes") &&
                    !decode_dto_bytes(converted)) return false;
                field = std::move(converted);
            } else if (name=="ProtocolVersion" || name=="FrozenRequestByteCount") {
                std::int32_t converted;
                if (!dto_int32(value,converted)) return false;
                field = converted;
            } else {
                std::int64_t converted;
                if (!dto_int64(value,converted)) return false;
                field = converted;
            }
            return true;
        }
        return !strict;
    });
}

std::optional<common::http::status> read_lifecycle_dto(const common::HttpRequest& request,object& dto,bool strict = false) {
    std::string body;
    if (auto error = read_json_body(request,body)) return error;
    auto input = parse_dto_json(body);
    if (!input || !bind_lifecycle_fields(*input,dto,strict)) return common::http::status::bad_request;
    return {};
}

bool valid_owner(const object& owner) {
    return valid_user(text(owner,"GatewayInstanceId")) && owner.at("RoutingOwnerFencingToken").as_int64()>0 &&
        owner.at("ZoneRegistrationValidated").as_bool() && owner.at("RecoveryLeaseValidated").as_bool() &&
        owner.at("RedisOwnershipValidated").as_bool();
}

std::optional<std::string> dto_bytes(const object& dto,std::string_view key) {
    return decode_dto_bytes(text(dto,key));
}

std::int64_t number(const Result& row,int col) {
    return std::stoll(typed_field(row,0,col,{20}).value());
}

object lease_from_row(const std::string& user,const Result& row) {
    return {{"UserId",user},{"RecoveryId",field(row,0,0).value()},{"OriginalAuthorityKey",field(row,0,1).value()},
        {"OriginalAuthoritySha256",field(row,0,2).value()},{"GatewayInstanceId",field(row,0,10).value()},
        {"RoutingOwnerFencingToken",number(row,11)},{"RecoveryEpoch",number(row,9)},{"ClaimVersion",number(row,20)},
        {"SidecarGeneration",number(row,12)},{"SidecarSha256",field(row,0,13).value()},
        {"MainPhase",field(row,0,14).value()},{"PermitPhase",field(row,0,15).value()},
        {"RecoveryRole",field(row,0,16).value()},{"OperationIntent",field(row,0,17).value()},
        {"RecoveryAction",field(row,0,18).value()},{"CorrelationId",field(row,0,19).value_or("")}};
}

object claim_ok(Services& services,object lease) {
    lease["Authority"]=claim_signature(services.service_secret,lease);
    return {{"Outcome","Ok"},{"Claim",lease},{"Completion",nullptr},{"Message",""}};
}

object checkpoint(const VerifiedRecord& record) {
    const auto& r=record.data;
    static constexpr std::string_view phases[]{"","ReadyAuthorized","CommitIntent","Active","DrainIntent","Draining","DrainReady",
        "LifecycleIntent","LifecycleRecorded","RetirementAccepted","ReceiptReady","Confirmed"};
    static constexpr std::string_view permits[]{"","None","GrantIntent","Granted","ReleaseIntent","Released"};
    static constexpr std::string_view roles[]{"","Main","TransferPrepared"};
    static constexpr std::string_view intents[]{"","None","CancelPrepared","Close","Switch"};
    static constexpr std::string_view actions[]{"","None","CancelPrepared","RecoveredActiveForDrain","RecoveryClose"};
    return {{"SidecarGeneration",r.generation},{"SidecarSha256",record.hash},{"MainPhase",phases[static_cast<unsigned>(r.phase)]},
        {"PermitPhase",permits[static_cast<unsigned>(r.permit_phase)]},{"RecoveryRole",roles[static_cast<unsigned>(r.role)]},
        {"OperationIntent",intents[static_cast<unsigned>(r.operation_intent)]},{"RecoveryAction",actions[static_cast<unsigned>(r.recovery_action)]},
        {"CorrelationId",r.correlations.has_transfer()?r.correlations.transfer_id:r.correlations.retirement_id}};
}

bool matches_row(const Result& row,const object& lease,const VerifiedRecord& record) {
    const auto& c2=record.data.original_c2;
    for (const auto& [key,value]:checkpoint(record))
        if (lease.at(key)!=value) return false;
    return field(row,0,0)==record.data.correlations.recovery_id && field(row,0,3)==c2.auth_session_id &&
        number(row,4)==c2.session_epoch && number(row,5)==c2.consumer_epoch && field(row,0,6)==c2.placement_id &&
        field(row,0,7)==c2.zone_id && field(row,0,8)==c2.zone_name && text(lease,"UserId")==c2.user_id;
}

object terminal_takeover(Services& services,const object& dto,const VerifiedRecord& record) {
    const auto user=text(dto,"UserId"),id=text(dto,"RecoveryId");
    const auto& owner=dto.at("NewRecoveryAuthority").as_object();
    const auto gateway=text(owner,"GatewayInstanceId");
    const auto fence=owner.at("RoutingOwnerFencingToken").as_int64();
    auto connection=services.pool.acquire();
    auto* c=connection.get();
    Transaction tx(c);
    if (!enter(services,c,user)) return completion_result("Unavailable");
    auto row=load_claim(c,user);
    if (!PQntuples(row.get())) return completion_result("RecoveryNotFound");
    auto lease=lease_from_row(user,row);
    if (field(row,0,0)!=id || field(row,0,1)!=text(dto,"OriginalAuthorityKey")) return completion_result("RecoveryConflict");
    if (!matches_row(row,lease,record) || text(lease,"MainPhase")!="Confirmed") return completion_result("StaleClaim");
    if (fence==number(row,11) && gateway==text(lease,"GatewayInstanceId")) return claim_ok(services,lease);
    if (fence<=number(row,11)) return completion_result("OwnerNotNewer");
    auto version=number(row,20),epoch=number(row,9);
    if (version<=0 || epoch<=0 || version==INT64_MAX || epoch==INT64_MAX) return completion_result("LimitExceeded");
    auto updated=query(c,R"(UPDATE trade_proof.player_lifecycle_recovery_claim
        SET recovery_epoch=$1,gateway_instance_id=$2,routing_owner_fencing_token=$3,claim_version=$4,updated_at=clock_timestamp()
        WHERE user_id=$5 AND recovery_id=$6 AND claim_version=$7 AND recovery_epoch=$8
          AND gateway_instance_id=$9 AND routing_owner_fencing_token=$10
          AND sidecar_generation=$11 AND sidecar_sha256=$12 AND main_phase='Confirmed';)",
        {{20,std::to_string(epoch+1)},{25,gateway},{20,std::to_string(fence)},{20,std::to_string(version+1)},
         {25,user},{2950,id},{20,std::to_string(version)},{20,std::to_string(epoch)},{25,field(row,0,10)},{20,field(row,0,11)},
         {20,field(row,0,12)},{25,field(row,0,13)}});
    if (std::string_view(PQcmdTuples(updated.get()))!="1") return completion_result("StaleClaim");
    if (!runtime_allowed(c,false)) return completion_result("Unavailable");
    tx.commit();
    lease["RecoveryEpoch"]=epoch+1;
    lease["ClaimVersion"]=version+1;
    lease["GatewayInstanceId"]=gateway;
    lease["RoutingOwnerFencingToken"]=fence;
    return claim_ok(services,lease);
}

template<class Action>
object dispatch_write(Services& svc,const std::string& user,Action action) {
    object result=completion_result("Unavailable");
    if (!svc.dispatcher.run(user,[&] {
        try { result=action(); }
        catch (const DbError&) { svc.metrics.save_failures.add(1,{"lifecycle_recovery"}); }
        catch (const std::bad_optional_access&) {
            svc.pool.schema_failure_flag().store(true);
            svc.metrics.save_failures.add(1,{"lifecycle_recovery"});
        }
    })) return completion_result("Busy");
    return result;
}

common::HttpResponse terminal_request(Services& svc,const common::HttpRequest& req) {
    using enum common::http::status;
    object dto{{"ProtocolVersion",2},{"UserId",""},{"RecoveryId",""},{"OriginalAuthorityKey",""},
        {"ConfirmedAuthorityRecord",""},{"NewRecoveryAuthority",owner_dto()}};
    if (auto error = read_lifecycle_dto(req,dto)) return common::response(*error);
    auto bytes=dto_bytes(dto,"ConfirmedAuthorityRecord");
    if (!bytes) return common::response(bad_request);
    auto id=text(dto,"RecoveryId"),user=text(dto,"UserId");
    if (dto.at("ProtocolVersion").as_int64()!=2 || !valid_user(user) || parse_guid(id)!=id ||
        id=="00000000-0000-0000-0000-000000000000" || !valid_authority_key(text(dto,"OriginalAuthorityKey")) ||
        !dto.at("NewRecoveryAuthority").is_object() || !valid_owner(dto.at("NewRecoveryAuthority").as_object()))
        return aspnet_json_reply(ok,completion_result("InvalidInput"));
    auto record=verify_record(*bytes);
    if (!record || record->data.phase!=gameshared::ZoneLifecycleAuthorityPhase::confirmed ||
        record->data.original_c2.user_id!=user || record->data.correlations.recovery_id!=id)
        return aspnet_json_reply(ok,completion_result("InvalidInput"));
    return aspnet_json_reply(ok,dispatch_write(svc,user,[&]{ return terminal_takeover(svc,dto,*record); }));
}
object lease_dto() {
    return {{"UserId",""},{"RecoveryId",""},{"OriginalAuthorityKey",""},{"OriginalAuthoritySha256",""},
        {"GatewayInstanceId",""},{"RoutingOwnerFencingToken",0},{"RecoveryEpoch",0},{"ClaimVersion",0},
        {"SidecarGeneration",0},{"SidecarSha256",""},{"MainPhase",""},{"PermitPhase",""},{"RecoveryRole",""},
        {"OperationIntent",""},{"RecoveryAction",""},{"CorrelationId",""},{"Authority",""}};
}

bool canonical_guid(std::string_view id) {
    return parse_guid(id)==id && id!="00000000-0000-0000-0000-000000000000";
}

bool valid_lease(const object& lease) {
    auto in = [&](std::string_view key,std::initializer_list<std::string_view> values) {
        return std::ranges::find(values,text(lease,key))!=values.end();
    };
    return valid_user(text(lease,"UserId")) && canonical_guid(text(lease,"RecoveryId")) &&
        valid_authority_key(text(lease,"OriginalAuthorityKey")) && lower_hash(text(lease,"OriginalAuthoritySha256")) &&
        valid_user(text(lease,"GatewayInstanceId")) && lease.at("RoutingOwnerFencingToken").as_int64()>0 &&
        lease.at("RecoveryEpoch").as_int64()>0 && lease.at("ClaimVersion").as_int64()>0 &&
        lease.at("SidecarGeneration").as_int64()>0 && lower_hash(text(lease,"SidecarSha256")) &&
        in("MainPhase",{"ReadyAuthorized","CommitIntent","Active","DrainIntent","Draining","DrainReady","LifecycleIntent",
            "LifecycleRecorded","RetirementAccepted","ReceiptReady","Confirmed"}) &&
        in("PermitPhase",{"None","GrantIntent","Granted","ReleaseIntent","Released"}) && in("RecoveryRole",{"Main","TransferPrepared"}) &&
        in("OperationIntent",{"None","CancelPrepared","Close","Switch"}) &&
        in("RecoveryAction",{"None","CancelPrepared","RecoveredActiveForDrain","RecoveryClose"}) &&
        (text(lease,"CorrelationId").empty() || canonical_guid(text(lease,"CorrelationId"))) && gameshared::utf16_length(text(lease,"Authority"))==43;
}

bool owner_matches(const object& lease,const object& owner) {
    return lease.at("GatewayInstanceId")==owner.at("GatewayInstanceId") &&
        lease.at("RoutingOwnerFencingToken")==owner.at("RoutingOwnerFencingToken");
}

bool matches_record(const object& expected,const VerifiedRecord& record) {
    for (const auto& [key,value]:checkpoint(record))
        if (expected.at(key)!=value) return false;
    return text(expected,"UserId")==record.data.original_c2.user_id && text(expected,"RecoveryId")==record.data.correlations.recovery_id;
}

bool signed_claim(Services& svc,const object& expected) {
    auto submitted=text(expected,"Authority");
    std::replace(submitted.begin(),submitted.end(),'-','+');
    std::replace(submitted.begin(),submitted.end(),'_','/');
    auto decoded=common::base64_decode(submitted+"=");
    auto signature=common::base64url_decode(claim_signature(svc.service_secret,expected));
    return decoded && signature && common::fixed_time_equal(*decoded,*signature);
}

// Complete without a companion journal only when all remaining partners are unused Prepared placements.
// Returns false, leaving every row untouched, when any open placement does not qualify.
bool release_switch_partners(PGconn* c,const std::string& user,const Result& claim) {
    auto open=query(c,"SELECT placement_id,session_epoch,state FROM trade_proof.player_zone_placement "
        "WHERE user_id=$1 AND state IN ('Prepared','Active') ORDER BY placement_id FOR UPDATE;",{{25,user}});
    check_row(open,{2950,20,25});
    if (!PQntuples(open.get())) return true;
    auto root=query(c,"SELECT session_epoch FROM trade_proof.player_root WHERE user_id=$1 FOR UPDATE;",{{25,user}});
    if (!PQntuples(root.get())) return false;
    const auto root_epoch=std::stoll(typed_field(root,0,0,{20,21,23}).value());
    const bool consumer=PQntuples(query(c,"SELECT 1 FROM trade_proof.player_progress_consumer WHERE user_id=$1 FOR UPDATE;",
        {{25,user}}).get())!=0;
    const auto original_placement=field(claim,0,6).value();
    const auto original_epoch=std::stoll(field(claim,0,4).value());
    std::vector<OpenPlacement> partners;
    for (int i=0;i<PQntuples(open.get());++i) {
        if (field(open,i,2)!="Prepared" || field(claim,0,17)=="Switch") return false;
        OpenPlacement p{field(open,i,0).value(),std::stoll(field(open,i,1).value()),0};
        p.reward_events=number(query(c,"SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=$1 AND placement_id=$2;",
            {{25,user},{2950,p.placement_id}}),0);
        if (!releasable_on_completion(p,original_placement,original_epoch,root_epoch,consumer)) return false;
        partners.push_back(std::move(p));
    }
    for (const auto& p:partners) {
        auto closed=query(c,"UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=0,close_reason='PreparedCanceled' "
            "WHERE user_id=$1 AND placement_id=$2 AND state='Prepared';",{{25,user},{2950,p.placement_id}});
        if (std::string_view(PQcmdTuples(closed.get()))!="1") throw DbError("");
    }
    return true;
}

void insert_initial_claim(PGconn* c,const VerifiedRecord& verified,const std::string& key,const std::string& original_hash,const object& owner) {
    const auto& rec=verified.data;
    const auto& c2=rec.original_c2;
    const auto& user=c2.user_id;
    const auto& id=rec.correlations.recovery_id;
    const auto gateway=text(owner,"GatewayInstanceId");
    const auto token=owner.at("RoutingOwnerFencingToken").as_int64();
    const auto cp=checkpoint(verified);
    auto inserted=query(c,R"(INSERT INTO trade_proof.player_lifecycle_recovery_claim(
        user_id,recovery_id,original_authority_key,original_authority_sha256,original_auth_session_id,
        original_session_epoch,original_consumer_epoch,original_placement_id,original_zone_id,original_zone_name,
        recovery_epoch,gateway_instance_id,routing_owner_fencing_token,sidecar_generation,sidecar_sha256,
        main_phase,permit_phase,recovery_role,operation_intent,recovery_action,correlation_id,claim_version)
        VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,1,$11,$12,$13,$14,$15,$16,$17,$18,$19,NULLIF($20,'')::uuid,1);)",
        {{25,user},{2950,id},{25,key},{25,original_hash},{2950,c2.auth_session_id},{20,std::to_string(c2.session_epoch)},
         {20,std::to_string(c2.consumer_epoch)},{2950,c2.placement_id},{25,c2.zone_id},{25,c2.zone_name},
         {25,gateway},{20,std::to_string(token)},{20,std::to_string(rec.generation)},{25,verified.hash},{25,text(cp,"MainPhase")},
         {25,text(cp,"PermitPhase")},{25,text(cp,"RecoveryRole")},{25,text(cp,"OperationIntent")},{25,text(cp,"RecoveryAction")},{25,text(cp,"CorrelationId")}});
    if (std::string_view(PQcmdTuples(inserted.get()))!="1") throw DbError("");
}

bool valid_switch_handoff(PGconn*, const VerifiedRecord&, const VerifiedRecord&);

object complete_claim(Services& svc,const object& dto,const VerifiedRecord& record,const std::optional<VerifiedRecord>& destination) {
    const auto& expected=dto.at("ExpectedClaim").as_object();
    if (!matches_record(expected,record)) return completion_result("InvalidAuthority");
    const auto user=text(expected,"UserId"),id=text(expected,"RecoveryId");
    auto connection=svc.pool.acquire();
    auto* c=connection.get();
    Transaction tx(c);
    if (!enter(svc,c,user)) return completion_result("Unavailable");
    auto row=load_claim(c,user);
    if (!PQntuples(row.get()) || field(row,0,0)!=id) return completion_result("RecoveryNotFound");
    auto lease=lease_from_row(user,row);
    if (!signed_claim(svc,expected) || !matches_row(row,lease,record) ||
        !owner_matches(lease,dto.at("CurrentRecoveryAuthority").as_object())) return completion_result("InvalidAuthority");
    for (auto& [key,value]:lease) if (expected.at(key)!=value) return completion_result("InvalidAuthority");
    if (destination) {
        if (!valid_switch_handoff(c,record,*destination)) return completion_result("PlacementStillOpen");
    } else if (!release_switch_partners(c,user,row)) return completion_result("PlacementStillOpen");
    try {
        auto inserted=query(c,R"(INSERT INTO trade_proof.player_lifecycle_recovery_completion(
            user_id,recovery_id,original_authority_key,original_authority_sha256,confirmed_generation,confirmed_sha256,outcome)
            VALUES($1,$2,$3,$4,$5,$6,'Completed');)",{{25,user},{2950,id},{25,field(row,0,1)},{25,field(row,0,2)},
            {20,field(row,0,12)},{25,field(row,0,13)}});
        auto deleted=query(c,R"(DELETE FROM trade_proof.player_lifecycle_recovery_claim
            WHERE user_id=$1 AND recovery_id=$2 AND claim_version=$3 AND recovery_epoch=$4
              AND gateway_instance_id=$5 AND routing_owner_fencing_token=$6
              AND sidecar_generation=$7 AND sidecar_sha256=$8 AND main_phase='Confirmed';)",
            {{25,user},{2950,id},{20,field(row,0,20)},{20,field(row,0,9)},{25,field(row,0,10)},
                {20,field(row,0,11)},{20,field(row,0,12)},{25,field(row,0,13)}});
        if (std::string_view(PQcmdTuples(inserted.get()))!="1" || std::string_view(PQcmdTuples(deleted.get()))!="1") throw DbError("");
        if (destination && destination->data.role==gameshared::ZoneLifecycleAuthorityRole::transfer_prepared) {
            // The recovery Zone verified that the never-opened journal has no issued entries.
            auto closed=query(c,"UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=0,close_reason='PreparedCanceled' "
                "WHERE user_id=$1 AND placement_id=$2 AND state='Active';",{{25,user},{2950,destination->data.original_c2.placement_id}});
            if (std::string_view(PQcmdTuples(closed.get()))!="1") throw DbError("");
        } else if (destination) {
            const auto& tuple=destination->data.original_c2;
            insert_initial_claim(c,*destination,gameshared::lifecycle_original_authority_key(tuple).value(),
                gameshared::lifecycle_original_authority_hash(tuple).value(),dto.at("CurrentRecoveryAuthority").as_object());
        }
        if (!runtime_allowed(c,false)) return completion_result("Unavailable");
        tx.commit();
    } catch (const DbError& error) {
        if (error.state=="23505") return completion_result("CompletionConflict");
        throw;
    }
    object receipt{{"UserId",user},{"RecoveryId",id},{"OriginalAuthorityKey",field(row,0,1).value()},
        {"OriginalAuthoritySha256",field(row,0,2).value()},{"ConfirmedGeneration",record.data.generation},
        {"ConfirmedSha256",record.hash},{"Outcome","Completed"}};
    return completion_result("Completed",std::move(receipt));
}
common::HttpResponse complete_request(Services& svc,const common::HttpRequest& req) {
    using enum common::http::status;
    object dto{{"ProtocolVersion",2},{"ExpectedClaim",lease_dto()},{"ConfirmedAuthorityRecord",""},
        {"CurrentRecoveryAuthority",owner_dto()},{"NoUnresolvedZoneObligationValidated",false},{"SwitchDestinationAuthorityRecord",""}};
    if (auto error = read_lifecycle_dto(req,dto)) return common::response(*error);
    auto bytes=dto_bytes(dto,"ConfirmedAuthorityRecord");
    if (!bytes) return common::response(bad_request);
    if (dto.at("ProtocolVersion").as_int64()!=2 || !dto.at("ExpectedClaim").is_object() ||
        !dto.at("CurrentRecoveryAuthority").is_object() || !dto.at("NoUnresolvedZoneObligationValidated").as_bool())
        return aspnet_json_reply(ok,completion_result("InvalidInput"));
    auto& lease=dto.at("ExpectedClaim").as_object();
    auto& owner=dto.at("CurrentRecoveryAuthority").as_object();
    if (!valid_lease(lease) || !valid_owner(owner) || !owner_matches(lease,owner)) return aspnet_json_reply(ok,completion_result("InvalidInput"));
    auto record=verify_record(*bytes);
    if (!record || record->data.phase!=gameshared::ZoneLifecycleAuthorityPhase::confirmed) return aspnet_json_reply(ok,completion_result("InvalidInput"));
    std::optional<VerifiedRecord> destination;
    if (!text(dto,"SwitchDestinationAuthorityRecord").empty()) {
        auto raw=dto_bytes(dto,"SwitchDestinationAuthorityRecord");
        if (!raw || !(destination=verify_record(*raw))) return aspnet_json_reply(ok,completion_result("InvalidInput"));
    }
    return aspnet_json_reply(ok,dispatch_write(svc,text(lease,"UserId"),[&]{ return complete_claim(svc,dto,*record,destination); }));
}
object consumer_dto() {
    return {{"SessionEpoch",0},{"AuthSessionId",""},{"ConsumerEpoch",0},{"ConsumerClaimId",""},
        {"GatewayInstanceId",""},{"RoutingOwnerFencingToken",0}};
}

object create_claim(Services& svc,const object& dto,const VerifiedRecord& verified,const std::string& original_hash) {
    const auto& rec=verified.data;
    const auto& c2=rec.original_c2;
    const auto& user=c2.user_id;
    const auto& id=rec.correlations.recovery_id;
    const auto key=text(dto,"OriginalAuthorityKey");
    const auto& owner=dto.at("CurrentRecoveryAuthority").as_object();
    const auto gateway=text(owner,"GatewayInstanceId");
    const auto token=owner.at("RoutingOwnerFencingToken").as_int64();
    auto connection=svc.pool.acquire();
    auto* c=connection.get();
    Transaction tx(c);
    if (!enter(svc,c,user)) return completion_result("Unavailable");
    auto row=load_claim(c,user);
    if (PQntuples(row.get())) {
        auto lease=lease_from_row(user,row);
        if (text(lease,"RecoveryId")==id && text(lease,"OriginalAuthorityKey")==key &&
            text(lease,"OriginalAuthoritySha256")==original_hash && number(row,9)==1 && number(row,20)==1 &&
            owner_matches(lease,owner) && matches_row(row,lease,verified)) return claim_ok(svc,lease);
        return completion_result("RecoveryConflict");
    }
    if (PQntuples(query(c,"SELECT 1 FROM trade_proof.player_lifecycle_recovery_completion WHERE user_id=$1 AND recovery_id=$2;",
        {{25,user},{2950,id}}).get())) return completion_result("RecoveryAlreadyCompleted");
    if (!PQntuples(load_lineage(c,c2,user).get())) return completion_result("LineageMismatch");
    auto current=load_consumer(c,user);
    const auto& expected=dto.at("CurrentOrdinaryConsumerExpected").as_object();
    if (!PQntuples(current.get())) return completion_result("ConsumerSuperseded");
    auto auth=field(current,0,0).value(), claim=field(current,0,3).value(), old_gateway=field(current,0,4).value();
    auto session=number(current,1),epoch=number(current,2),fence=number(current,5);
    if (auth!=text(expected,"AuthSessionId") || session!=expected.at("SessionEpoch").as_int64() ||
        epoch!=expected.at("ConsumerEpoch").as_int64() || claim!=text(expected,"ConsumerClaimId") ||
        old_gateway!=text(expected,"GatewayInstanceId") || fence!=expected.at("RoutingOwnerFencingToken").as_int64() ||
        auth!=c2.auth_session_id || session!=c2.session_epoch || epoch<c2.consumer_epoch ||
        (epoch==c2.consumer_epoch && (claim!=c2.consumer_claim_id || old_gateway!=c2.gateway_instance_id || fence!=c2.routing_owner_fencing_token)) ||
        token<fence || (token==fence && gateway!=old_gateway)) return completion_result("ConsumerSuperseded");
    auto high=query(c,"SELECT last_consumer_epoch FROM trade_proof.player_progress_consumer_epoch WHERE user_id=$1 FOR UPDATE;",{{25,user}});
    if (!PQntuples(high.get()) || number(high,0)<epoch) {
        svc.pool.schema_failure_flag().store(true);
        throw DbError("42804");
    }
    auto deleted=query(c,R"(DELETE FROM trade_proof.player_progress_consumer
        WHERE user_id=$1 AND auth_session_id=$2 AND session_epoch=$3 AND consumer_epoch=$4
          AND consumer_claim_id=$5 AND gateway_instance_id=$6 AND routing_owner_fencing_token=$7;)",
        {{25,user},{2950,auth},{20,std::to_string(session)},{20,std::to_string(epoch)},{2950,claim},{25,old_gateway},{20,std::to_string(fence)}});
    if (std::string_view(PQcmdTuples(deleted.get()))!="1") return completion_result("ConsumerSuperseded");
    auto cp=checkpoint(verified);
    insert_initial_claim(c,verified,key,original_hash,owner);
    if (!runtime_allowed(c,false)) return completion_result("Unavailable");
    tx.commit();
    object lease{{"UserId",user},{"RecoveryId",id},{"OriginalAuthorityKey",key},{"OriginalAuthoritySha256",original_hash},
        {"GatewayInstanceId",gateway},{"RoutingOwnerFencingToken",token},{"RecoveryEpoch",1},{"ClaimVersion",1}};
    for (auto& [k,v]:cp) lease[k]=v;
    return claim_ok(svc,lease);
}

common::HttpResponse create_request(Services& svc,const common::HttpRequest& req) {
    using enum common::http::status;
    object dto{{"ProtocolVersion",2},{"UserId",""},{"OriginalAuthorityKey",""},{"AuthorityRecord",""},
        {"CurrentOrdinaryConsumerExpected",consumer_dto()},{"CurrentRecoveryAuthority",owner_dto()}};
    if (auto error = read_lifecycle_dto(req,dto)) return common::response(*error);
    auto bytes=dto_bytes(dto,"AuthorityRecord");
    if (!bytes) return common::response(bad_request);
    auto invalid=[] { return aspnet_json_reply(ok,completion_result("InvalidInput")); };
    const auto user=text(dto,"UserId"),key=text(dto,"OriginalAuthorityKey");
    if (dto.at("ProtocolVersion").as_int64()!=2 || !valid_user(user) || !valid_authority_key(key) ||
        !dto.at("CurrentOrdinaryConsumerExpected").is_object() || !dto.at("CurrentRecoveryAuthority").is_object() ||
        !valid_owner(dto.at("CurrentRecoveryAuthority").as_object())) return invalid();
    auto& ordinary=dto.at("CurrentOrdinaryConsumerExpected").as_object();
    if (ordinary.at("SessionEpoch").as_int64()<=0 || !canonical_guid(text(ordinary,"AuthSessionId")) ||
        ordinary.at("ConsumerEpoch").as_int64()<=0 || !canonical_guid(text(ordinary,"ConsumerClaimId")) ||
        !valid_user(text(ordinary,"GatewayInstanceId")) || ordinary.at("RoutingOwnerFencingToken").as_int64()<=0) return invalid();
    auto record=verify_record(*bytes);
    if (!record || !canonical_guid(record->data.correlations.recovery_id) || user!=record->data.original_c2.user_id ||
        gameshared::lifecycle_original_authority_key(record->data.original_c2)!=key) return invalid();
    auto original_hash=gameshared::lifecycle_original_authority_hash(record->data.original_c2);
    if (!original_hash) return invalid();
    return aspnet_json_reply(ok,dispatch_write(svc,user,[&]{return create_claim(svc,dto,*record,*original_hash);}));
}
bool legal_descendant(const VerifiedRecord& old,const VerifiedRecord& next) {
    return gameshared::ZoneLifecycleAuthorityValidator::is_legal_descendant(old.data,next.data);
}
object change_claim(Services& svc,const object& dto,const VerifiedRecord& old,const VerifiedRecord& next,bool takeover) {
    const auto& owner=dto.at(takeover?"NewRecoveryAuthority":"CurrentRecoveryAuthority").as_object();
    const auto user=takeover?text(dto,"UserId"):text(dto.at("ExpectedClaim").as_object(),"UserId");
    const auto& id=next.data.correlations.recovery_id;
    auto fence=owner.at("RoutingOwnerFencingToken").as_int64();
    const auto gateway=text(owner,"GatewayInstanceId");
    const object* expected=takeover?nullptr:&dto.at("ExpectedClaim").as_object();
    if (takeover) {
        if (!(old.data.generation==next.data.generation && old.hash==next.hash) &&
            !(old.data.generation<next.data.generation && legal_descendant(old,next))) return completion_result("InvalidTransition");
    } else {
        if (!matches_record(*expected,old) || id!=text(*expected,"RecoveryId") || next.data.original_c2.user_id!=user ||
            !legal_descendant(old,next)) return completion_result("InvalidTransition");
        if (expected->at("ClaimVersion").as_int64()==INT64_MAX) return completion_result("LimitExceeded");
    }
    auto connection=svc.pool.acquire(); auto* c=connection.get(); Transaction tx(c);
    if (!enter(svc,c,user)) return completion_result("Unavailable");
    auto row=load_claim(c,user);
    if (!PQntuples(row.get())) return completion_result("RecoveryNotFound");
    auto lease=lease_from_row(user,row);
    auto version=number(row,20),epoch=number(row,9);
    auto cp=checkpoint(next);
    if (takeover) {
        if (field(row,0,0)!=id || field(row,0,1)!=text(dto,"OriginalAuthorityKey")) return completion_result("RecoveryConflict");
        if (text(lease,"MainPhase")=="Confirmed") return completion_result("TerminalOnly");
        if (owner_matches(lease,owner) && matches_row(row,lease,next)) return claim_ok(svc,lease);
        if (!matches_row(row,lease,old)) return completion_result("StaleClaim");
        if (fence<=number(row,11)) return completion_result("OwnerNotNewer");
        if (version<=0 || epoch<=0 || version==INT64_MAX || epoch==INT64_MAX) return completion_result("LimitExceeded");
        ++epoch;
    } else {
        if (!signed_claim(svc,*expected)) return completion_result("InvalidAuthority");
        bool replay=owner_matches(lease,owner) && epoch==expected->at("RecoveryEpoch").as_int64() &&
            version==expected->at("ClaimVersion").as_int64()+1;
        for (auto key:{"UserId","RecoveryId","OriginalAuthorityKey","OriginalAuthoritySha256"})
            replay=replay && lease.at(key)==expected->at(key);
        for (auto& [key,value]:cp) replay=replay && lease.at(key)==value;
        if (replay) return claim_ok(svc,lease);
        for (auto& [key,value]:lease) if (expected->at(key)!=value) return completion_result("StaleClaim");
        if (!matches_row(row,lease,old)) return completion_result("StaleClaim");
        if (old.data.phase==gameshared::ZoneLifecycleAuthorityPhase::confirmed) return completion_result("TerminalOnly");
        if (!owner_matches(lease,owner)) return completion_result("InvalidAuthority");
    }
    ++version;
    auto updated=query(c,R"(UPDATE trade_proof.player_lifecycle_recovery_claim SET
        recovery_epoch=$1,gateway_instance_id=$2,routing_owner_fencing_token=$3,
        sidecar_generation=$4,sidecar_sha256=$5,main_phase=$6,permit_phase=$7,
        recovery_role=$8,operation_intent=$9,recovery_action=$10,
        correlation_id=NULLIF($11,'')::uuid,claim_version=$12,updated_at=clock_timestamp()
        WHERE user_id=$13 AND recovery_id=$14 AND recovery_epoch=$15 AND claim_version=$16
          AND gateway_instance_id=$17 AND routing_owner_fencing_token=$18 AND sidecar_generation=$19 AND sidecar_sha256=$20;)",
        {{20,std::to_string(epoch)},{25,gateway},{20,std::to_string(fence)},{20,std::to_string(next.data.generation)},{25,next.hash},
         {25,text(cp,"MainPhase")},{25,text(cp,"PermitPhase")},{25,text(cp,"RecoveryRole")},{25,text(cp,"OperationIntent")},
         {25,text(cp,"RecoveryAction")},{25,text(cp,"CorrelationId")},{20,std::to_string(version)},{25,user},{2950,id},
         {20,field(row,0,9)},{20,field(row,0,20)},{25,field(row,0,10)},{20,field(row,0,11)},{20,field(row,0,12)},{25,field(row,0,13)}});
    if (std::string_view(PQcmdTuples(updated.get()))!="1") return completion_result("StaleClaim");
    if (!runtime_allowed(c,false)) return completion_result("Unavailable");
    tx.commit();
    lease["GatewayInstanceId"]=gateway; lease["RoutingOwnerFencingToken"]=fence;
    lease["RecoveryEpoch"]=epoch; lease["ClaimVersion"]=version;
    for (auto& [key,value]:cp) lease[key]=value;
    return claim_ok(svc,lease);
}
common::HttpResponse change_request(Services& svc,const common::HttpRequest& req,bool takeover) {
    using enum common::http::status;
    object dto{{"ProtocolVersion",2},{"OldAuthorityRecord",""},{"NewAuthorityRecord",""}};
    auto owner_key=takeover?"NewRecoveryAuthority":"CurrentRecoveryAuthority";
    dto[owner_key]=owner_dto();
    if (takeover) {
        dto["UserId"]=""; dto["RecoveryId"]=""; dto["OriginalAuthorityKey"]="";
    } else dto["ExpectedClaim"]=lease_dto();
    if (auto error = read_lifecycle_dto(req,dto)) return common::response(*error);
    auto a=dto_bytes(dto,"OldAuthorityRecord"),b=dto_bytes(dto,"NewAuthorityRecord");
    if (!a || !b) return common::response(bad_request);
    auto invalid=[] {return aspnet_json_reply(ok,completion_result("InvalidInput"));};
    if (dto.at("ProtocolVersion").as_int64()!=2 || !dto.at(owner_key).is_object() || !valid_owner(dto.at(owner_key).as_object())) return invalid();
    auto old=verify_record(*a), next=verify_record(*b);
    if (!old || !next) return invalid();
    std::string user;
    if (takeover) {
        user=text(dto,"UserId"); auto id=text(dto,"RecoveryId");
        if (!valid_user(user) || !canonical_guid(id) || !valid_authority_key(text(dto,"OriginalAuthorityKey")) ||
            user!=old->data.original_c2.user_id || user!=next->data.original_c2.user_id ||
            id!=old->data.correlations.recovery_id || id!=next->data.correlations.recovery_id) return invalid();
    } else {
        if (!dto.at("ExpectedClaim").is_object()) return invalid();
        auto& lease=dto.at("ExpectedClaim").as_object();
        if (!valid_lease(lease) || !owner_matches(lease,dto.at(owner_key).as_object())) return invalid();
        user=text(lease,"UserId");
    }
    return aspnet_json_reply(ok,dispatch_write(svc,user,[&]{return change_claim(svc,dto,*old,*next,takeover);}));
}
