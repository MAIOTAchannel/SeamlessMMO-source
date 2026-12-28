object transport_dto() {
    return {
        {"GatewayInstanceId",""},
        {"RoutingOwnerFencingToken",0},
        {"ZoneRegistrationReference",""},
        {"ZoneConnectionAttempt",0},
        {"ZoneId",""},
        {"ZoneName",""},
        {"ZoneGeneration",0},
        {"GatewayHostGeneration",0},
        {"RecoveryLeaseHolderId",""},
        {"RecoveryLeaseRequestId",""},
        {"RecoveryLeaseZoneId",""},
        {"RecoveryLeaseRuntimeGeneration",0},
        {"RecoveryLeaseUserId",""},
        {"RecoveryLeaseSessionEpoch",0},
        {"RecoveryLeasePlacementId",""},
        {"RecoveryLeaseMode",""},
        {"RecoveryLeaseFencingToken",0},
        {"RecoveryLeaseExpiresUnixMilliseconds",0},
        {"CurrentPeerValidated",false},
        {"CurrentZoneRegistrationValidated",false},
        {"CurrentRecoveryLeaseValidated",false}
    };
}

object event_lease_dto() {
    return {
        {"UserId",""},
        {"RecoveryId",""},
        {"OriginalAuthoritySha256",""},
        {"ClaimVersion",0},
        {"SidecarGeneration",0},
        {"SidecarSha256",""},
        {"OriginalPlacementId",""},
        {"OriginalZoneId",""},
        {"OriginalZoneName",""},
        {"OriginalZoneGeneration",0},
        {"OriginalSessionEpoch",0},
        {"MinimumEventSequence",0},
        {"MaximumEventSequence",0},
        {"EventId",""},
        {"EventSequence",0},
        {"EventKind",""},
        {"TransferId",""},
        {"SavedBytesSha256",""},
        {"CurrentTransport",transport_dto()},
        {"Authority",""}
    };
}

object gather_lease_dto() {
    return {
        {"UserId",""},
        {"RecoveryId",""},
        {"OriginalAuthoritySha256",""},
        {"ClaimVersion",0},
        {"SidecarGeneration",0},
        {"SidecarSha256",""},
        {"PermitId",""},
        {"CommandEpoch",0},
        {"Sequence",0},
        {"CommandInputHash",""},
        {"FrozenRequestByteCount",0},
        {"CurrentTransport",transport_dto()},
        {"Authority",""}
    };
}
bool canonical_n(const std::string& s) {
    return s.size()==32 && s.find_first_not_of("0123456789abcdef")==s.npos && s.find_first_not_of('0')!=s.npos;
}
bool valid_transport(const object& t,const object& owner,const gameshared::ZoneLifecycleAuthorityRecord& r) {
    auto n=[&](const char* key) {return t.at(key).as_int64();};
    const auto& c2=r.original_c2;
    auto now=std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch()).count();
    return t.at("CurrentPeerValidated").as_bool() && t.at("CurrentZoneRegistrationValidated").as_bool() &&
        t.at("CurrentRecoveryLeaseValidated").as_bool() && owner_matches(t,owner) && canonical_guid(text(t,"ZoneRegistrationReference")) &&
        n("ZoneConnectionAttempt")>0 && text(t,"ZoneId")==c2.zone_id && text(t,"ZoneName")==c2.zone_name &&
        n("GatewayHostGeneration")>0 && canonical_n(text(t,"RecoveryLeaseHolderId")) && canonical_n(text(t,"RecoveryLeaseRequestId")) &&
        text(t,"RecoveryLeaseZoneId")==c2.zone_id && n("RecoveryLeaseRuntimeGeneration")==r.outbox.identity.zone_generation &&
        n("RecoveryLeaseRuntimeGeneration")>0 && n("RecoveryLeaseRuntimeGeneration")<n("ZoneGeneration") &&
        text(t,"RecoveryLeaseUserId")==c2.user_id && n("RecoveryLeaseSessionEpoch")==c2.session_epoch &&
        text(t,"RecoveryLeasePlacementId")==c2.placement_id && text(t,"RecoveryLeaseMode")=="Recovery" &&
        n("RecoveryLeaseFencingToken")>0 && n("RecoveryLeaseExpiresUnixMilliseconds")>now;
}
void append_signed_field(std::string& bytes,const Json& value) {
    auto integer_bytes=[&](std::uint64_t n,unsigned width) {
        while (width) bytes.push_back(static_cast<char>(n>>(8*--width)));
    };
    if (value.is_string()) {
        auto& str=value.as_string(); integer_bytes(str.size(),4); bytes.append(str.data(),str.size());
    } else if (value.is_object()) {
        for (auto& member:value.as_object()) append_signed_field(bytes,member.value());
    } else if (value.is_bool()) integer_bytes(value.as_bool()?1:0,8);
    else integer_bytes(static_cast<std::uint64_t>(value.as_int64()),8);
}
std::string ingress_signature(const object& lease,bool event) {
    static const auto key=[] {
        std::array<unsigned char,32> bytes{};
        if (!common::secure_random(bytes)) throw DbError("");
        return std::string(reinterpret_cast<const char*>(bytes.data()),bytes.size());
    }();
    std::string message;
    append_signed_field(message,Json(event?"recovered-zone-event-ingress-v1":"recovered-gather-lifecycle-v1"));
    for (auto& [name,value]:lease) if (name!="Authority") append_signed_field(message,value);
    auto signature=common::hmac_sha256(key,message);
    if (!signature) throw DbError("");
    return common::base64url_encode(*signature);
}
object ingress_result(bool event,std::string_view outcome,std::string_view event_id="") {
    if (event) return {{"Outcome",outcome},{"Recorded",false},{"EventId",event_id},{"SavedBytesSha256",""},{"Lease",nullptr}};
    return {{"Outcome",outcome},{"PermitId",""},{"CommandEpoch",0},{"Sequence",0},{"CommandInputHash",""},{"RecordedOutcome",""},{"Lease",nullptr}};
}
std::string hash_bytes(std::string_view bytes) {
    auto digest=common::sha256(bytes).value();
    constexpr char digits[]="0123456789abcdef";
    std::string hash;
    for (unsigned char b:digest) {hash+=digits[b>>4];hash+=digits[b&15];}
    return hash;
}
bool check_ingress_lease(const object& supplied,const object& expected) {
    for (auto& [key,value]:expected) if (key!="Authority" && supplied.at(key)!=value) return false;
    auto mac=text(supplied,"Authority");
    if (mac.size()!=43 || mac.find_first_not_of("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_")!=mac.npos) return false;
    auto a=common::base64url_decode(mac,false),b=common::base64url_decode(text(expected,"Authority"));
    return a && b && common::fixed_time_equal(*a,*b);
}
bool active_placement(PGconn* c,const C2& t) {
    return PQntuples(query(c,R"(SELECT 1 FROM trade_proof.player_root root
        JOIN trade_proof.session_registration registration ON registration.user_id=root.user_id AND registration.auth_session_id=$1 AND registration.session_epoch=$2
        JOIN trade_proof.player_zone_placement placement ON placement.user_id=root.user_id AND placement.placement_id=$3
        WHERE root.user_id=$4 AND root.session_epoch=$2 AND placement.session_epoch=$2 AND placement.zone_id=$5 AND placement.zone_name=$6
          AND placement.state='Active' FOR UPDATE OF root,registration,placement;)",
        {{2950,t.auth_session_id},{20,std::to_string(t.session_epoch)},{2950,t.placement_id},{25,t.user_id},{25,t.zone_id},{25,t.zone_name}}).get())!=0;
}
common::HttpResponse ingress_request(Services& svc,const common::HttpRequest& req,bool event,bool consume) {
    using enum common::http::status;
    auto dto=lifecycle_request_dto();
    dto["CurrentTransport"]=transport_dto();
    if (event) dto["SavedEventBytes"]="";
    if (consume) dto["Lease"]=event?event_lease_dto():gather_lease_dto();
    if (auto error = read_lifecycle_dto(req,dto,!event && consume)) return common::response(*error);
    auto bytes=dto_bytes(dto,"CurrentAuthorityRecord");
    auto saved=event?dto_bytes(dto,"SavedEventBytes"):std::optional<std::string>("");
    if (!bytes || !saved) return common::response(bad_request);
    auto record=verify_record(*bytes);
    if (dto.at("ProtocolVersion").as_int64()!=2 || !dto.at("ExpectedClaim").is_object() || !valid_lease(dto.at("ExpectedClaim").as_object()) ||
        !dto.at("CurrentRecoveryAuthority").is_object() || !valid_owner(dto.at("CurrentRecoveryAuthority").as_object()) || !record)
        return aspnet_json_reply(ok,ingress_result(event,"InvalidInput"));
    const auto& r=record->data; const auto& t=r.original_c2;
    const auto& claim=dto.at("ExpectedClaim").as_object();
    const auto& owner=dto.at("CurrentRecoveryAuthority").as_object();
    const auto user=text(claim,"UserId");
    std::string event_id;
    object envelope;
    auto lease=event?event_lease_dto():gather_lease_dto();
    for (auto key:{"UserId","RecoveryId","OriginalAuthoritySha256","ClaimVersion"}) lease[key]=claim.at(key);
    lease["SidecarGeneration"]=r.generation; lease["SidecarSha256"]=record->hash;
    if (event) {
        auto e=gameshared::decode_zone_progress_event(*saved);
        if (!e) return aspnet_json_reply(ok,ingress_result(true,"InvalidInput"));
        event_id=e->event_id;
        bool visit=e->kind==gameshared::ZoneProgressEventKind::zone_visited;
        if (r.role!=Role::main || (r.phase!=Phase::drain_intent && r.phase!=Phase::draining) || e->user_id!=t.user_id ||
            e->session_epoch!=t.session_epoch || e->placement_id!=t.placement_id || e->zone_id!=t.zone_id ||
            (visit && (t.admission_purpose!="Transfer" || e->transfer_id!=t.transfer_id)) ||
            (r.outbox.seal_state!=Seal::open && r.outbox.seal_state!=Seal::sealed) ||
            e->event_sequence<=r.outbox.last_acknowledged_sequence || e->event_sequence>r.outbox.last_issued_sequence)
            return aspnet_json_reply(ok,ingress_result(true,"InvalidInput",event_id));
        envelope={{"ProtocolVersion",2},{"EventKind",visit?"ZoneVisited":"EnemyKilled"},{"EventId",event_id},{"UserId",e->user_id},
            {"SessionEpoch",e->session_epoch},{"PlacementId",e->placement_id},{"EventSequence",e->event_sequence},{"ZoneId",e->zone_id},
            {"TransferId",e->transfer_id},{"EnemyId",e->enemy_id}};
        lease["OriginalPlacementId"]=t.placement_id; lease["OriginalZoneId"]=t.zone_id; lease["OriginalZoneName"]=t.zone_name;
        lease["OriginalZoneGeneration"]=t.zone_generation; lease["OriginalSessionEpoch"]=t.session_epoch;
        lease["MinimumEventSequence"]=r.outbox.last_acknowledged_sequence+1; lease["MaximumEventSequence"]=r.outbox.last_issued_sequence;
        for (auto key:{"EventId","EventSequence","EventKind","TransferId"}) lease[key]=envelope.at(key);
        lease["SavedBytesSha256"]=hash_bytes(*saved);
    } else {
        using Permit=gameshared::ZoneLifecyclePermitPhase;
        if (r.role!=Role::main || !r.latest_permit || (r.permit_phase!=Permit::grant_intent && r.permit_phase!=Permit::granted &&
            r.permit_phase!=Permit::release_intent)) return aspnet_json_reply(ok,ingress_result(false,"InvalidInput"));
        auto& p=*r.latest_permit;
        lease["PermitId"]=p.permit_id; lease["CommandEpoch"]=p.command_epoch; lease["Sequence"]=p.sequence;
        lease["CommandInputHash"]=p.command_input_hash; lease["FrozenRequestByteCount"]=p.frozen_request_byte_count;
    }
    if (!dto.at("CurrentTransport").is_object() || !valid_transport(dto.at("CurrentTransport").as_object(),owner,r))
        return aspnet_json_reply(ok,ingress_result(event,"InvalidInput",event_id));
    auto& transport=dto.at("CurrentTransport").as_object();
    lease["CurrentTransport"]=transport;
    lease["Authority"]=ingress_signature(lease,event);
    auto valid_signed=[&]{return dto.at("Lease").is_object() && check_ingress_lease(dto.at("Lease").as_object(),lease);};
    if (consume && !valid_signed()) return aspnet_json_reply(ok,ingress_result(event,"InvalidLease",event_id));
    auto result=ingress_result(event,"Unavailable",event_id);
    if (!svc.dispatcher.run(user,[&] {
        try {
            auto auth=[&](PGconn* c){return authorize_locked(c,svc,claim,owner,*record);};
            if (event && consume) {
                auto check=[&](PGconn* c){return auth(c).empty() && valid_transport(transport,owner,r) && valid_signed();};
                NormalEventAuthority callbacks{check,[&](PGconn* c){return check(c) && runtime_allowed(c,false);}};
                auto response=normal_execute_recovered_event(svc,envelope,callbacks);
                result=ingress_result(true,text(response,"Outcome"),event_id);
                if (response.at("Recorded").as_bool()) {result["Recorded"]=true;result["SavedBytesSha256"]=lease.at("SavedBytesSha256");}
                return;
            }
            auto connection=svc.pool.acquire();auto* c=connection.get();Transaction tx(c);
            bool entered=enter_runtime_gate(c);
            svc.pool.ensure_current_generation(c,svc.generation);
            auto lock=[&](const std::string& key){query(c,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",{{25,key}});};
            if (event) lock("progress-event:"+event_id);
            lock("trade-user:"+user);
            auto denied=auth(c);
            if (!denied.empty()) {result=ingress_result(event,denied,event_id);return;}
            if (!valid_transport(transport,owner,r) || (!event && !active_placement(c,t)) || !entered || !runtime_allowed(c,false)) return;
            if (consume) {
                auto& p=*r.latest_permit;
                auto response=normal_read_lifecycle_gather(c,svc,user,p.permit_id,p.command_epoch,p.sequence,p.command_input_hash);
                if (!auth(c).empty() || !valid_transport(transport,owner,r) || !valid_signed() || !runtime_allowed(c,false)) return;
                tx.commit(); result=std::move(response);
            } else {
                tx.commit(); result=ingress_result(event,"LeaseIssued",event_id);
                if (event) result["SavedBytesSha256"]=lease.at("SavedBytesSha256");
                else for (auto key:{"PermitId","CommandEpoch","Sequence","CommandInputHash"}) result[key]=lease.at(key);
                result["Lease"]=lease;
            }
        } catch (const DbError&) {
            if (!event && !consume) svc.metrics.save_failures.add(1,{"lifecycle_recovery"});
        } catch (const std::bad_optional_access&) {
            svc.pool.schema_failure_flag().store(true);
            if (!event && !consume) svc.metrics.save_failures.add(1,{"lifecycle_recovery"});
        }
    })) result=ingress_result(event,"Busy",event_id);
    return aspnet_json_reply(ok,result);
}
