#include <seamless/gateway/recovery_http_slots.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/canonical.hpp>
#include <seamless/gateway/progress_snapshot.hpp>
#include <seamless/gateway/recovery_completed_event.hpp>
#include <seamless/gameshared/lifecycle_authority.hpp>
#include <seamless/gateway/progress_json.hpp>
#include <seamless/gateway/recovery_lifecycle_http.hpp>
#include <seamless/common/http.hpp>
#include <seamless/common/json.hpp>
#include <seamless/gameshared/lifecycle_recovery.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
namespace seamless::gateway {
namespace {
using O=boost::json::object;
using V=boost::json::value;
using R=LifecycleRoute;
using namespace std::chrono_literals;
std::string_view path(R route) {
    switch(route) {
    case R::lookup:return "claims/current-consumer";
    case R::create:return "claims/create";
    case R::checkpoint:return "claims/checkpoint";
    case R::takeover:return "claims/takeover";
    case R::terminal_takeover:return "claims/terminal-cleanup-takeover";
    case R::complete:return "claims/complete";
    case R::completion_query:return "completions/query";
    case R::inspect:return "lifecycle/inspect";
    case R::advance_close:return "lifecycle/advance-close";
    case R::advance_switch:return "lifecycle/advance-switch";
    case R::prepared_cancel:return "lifecycle/prepared-cancel";
    case R::event_lease:return "recovered-events/lease";
    case R::event_submit:return "recovered-events/submit";
    case R::gather_lease:return "recovered-gather/lease";
    case R::gather_query:return "recovered-gather/query";
    }
    throw std::invalid_argument("Unknown lifecycle route");
}
void append_request_json(std::string &out,const boost::json::value &value,std::string_view key={}) {
    if(value.is_object()) {
        out.push_back('{');
        bool first=true;
        for(const auto &field:value.as_object()) {
            if(!first) out.push_back(',');
            first=false;
            out+=progress_json_string(field.key());
            out.push_back(':');
            append_request_json(out,field.value(),field.key());
        }
        out.push_back('}');
    } else if(value.is_string()) {
        // System.Text.Json writes byte[] with WriteBase64StringValue. Unlike a CLR string,
        // the '+' in a base64 payload stays literal.
        if(key=="SavedEventBytes" || key=="AuthorityRecord" || key=="OldAuthorityRecord" || key=="NewAuthorityRecord" ||
           key=="CurrentAuthorityRecord" || key=="ConfirmedAuthorityRecord")
            out+=boost::json::serialize(value);
        else out+=progress_json_string(value.as_string());
    } else out+=boost::json::serialize(value);
}

std::size_t keys_in_document(const V &v) {
    std::size_t count=0;
    if(v.is_object()) for(const auto &kv:v.as_object()) count+=1+keys_in_document(kv.value());
    if(v.is_array()) for(const auto &element:v.as_array()) count+=keys_in_document(element);
    return count;
}
std::size_t keys_on_wire(std::string_view s) {
    std::size_t count=0;
    bool quoted=false;
    for(std::size_t i=0;i<s.size();++i) {
        if(quoted && s[i]=='\\') {++i;continue;}
        if(s[i]=='"') quoted=!quoted;
        else if(!quoted && s[i]==':') ++count;
    }
    return count;
}
bool nested(const O &o,std::string_view name,std::initializer_list<std::string_view> fields) {
    const auto &v=o.at(name);
    return v.is_null() || (v.is_object() && common::exact_keys(v.as_object(),fields));
}
bool transport(const O &o) {
    return nested(o,"CurrentTransport",{"GatewayInstanceId","RoutingOwnerFencingToken","ZoneRegistrationReference","ZoneConnectionAttempt","ZoneId",
        "ZoneName","ZoneGeneration","GatewayHostGeneration","RecoveryLeaseHolderId","RecoveryLeaseRequestId","RecoveryLeaseZoneId",
        "RecoveryLeaseRuntimeGeneration","RecoveryLeaseUserId","RecoveryLeaseSessionEpoch","RecoveryLeasePlacementId","RecoveryLeaseMode",
        "RecoveryLeaseFencingToken","RecoveryLeaseExpiresUnixMilliseconds","CurrentPeerValidated","CurrentZoneRegistrationValidated","CurrentRecoveryLeaseValidated"});
}
// LifecycleRecoveryProgressClient.ValidCurrentConsumerLookupResponse. The HTTP boundary
// converts malformed positive or negative replies to Unavailable before the coordinator sees them.
bool matches_lookup(const O &request,const O &response) {
    auto outcome=response.at("Outcome").as_string();
    if(outcome!="Ok") {
        auto empty=[&](const char *k){const auto &field=response.at(k);return field.is_null() || field.as_string().empty();};
        return (outcome=="InvalidInput" || outcome=="Busy" || outcome=="Unavailable" || outcome=="ClaimExists" ||
                outcome=="RecoveryAlreadyCompleted" || outcome=="RecoveryConflict" || outcome=="ConsumerSuperseded" || outcome=="LineageMismatch") &&
            empty("UserId") && empty("RecoveryId") && empty("OriginalAuthorityKey") && empty("SidecarSha256") &&
            response.at("SidecarGeneration").as_int64()==0 && response.at("CurrentOrdinaryConsumer").is_null();
    }
    const auto bytes=common::base64_decode(request.at("AuthorityRecord").as_string());
    if(!bytes) return false;
    const auto record=gameshared::ZoneLifecycleAuthorityCodec::decode(*bytes);
    if(!record || response.at("UserId")!=request.at("UserId") || response.at("RecoveryId")!=request.at("RecoveryId") ||
       response.at("OriginalAuthorityKey")!=request.at("OriginalAuthorityKey") || response.at("SidecarGeneration").as_int64()!=record->generation ||
       saved_event_sha256(*bytes)!=std::string_view(response.at("SidecarSha256").as_string())) return false;
    const auto &old=record->original_c2;
    const auto &c=response.at("CurrentOrdinaryConsumer").as_object();
    const auto &owner=request.at("CurrentRecoveryAuthority").as_object();
    const std::string_view gateway=c.at("GatewayInstanceId").as_string(),claim=c.at("ConsumerClaimId").as_string();
    auto epoch=c.at("ConsumerEpoch").as_int64(),fence=c.at("RoutingOwnerFencingToken").as_int64();
    auto current_fence=owner.at("RoutingOwnerFencingToken").as_int64();
    return std::string_view(c.at("AuthSessionId").as_string())==old.auth_session_id && c.at("SessionEpoch").as_int64()==old.session_epoch &&
        progress_guid(claim) && !gameshared::is_null_or_whitespace(gateway) && gateway.size()<=512 && gameshared::utf16_length(gateway)<=128 &&
        fence>0 && (epoch>old.consumer_epoch || (epoch==old.consumer_epoch && claim==old.consumer_claim_id && gateway==old.gateway_instance_id &&
        fence==old.routing_owner_fencing_token)) && (current_fence>fence || (current_fence==fence && owner.at("GatewayInstanceId")==c.at("GatewayInstanceId")));
}

// LifecycleRecoveryProgressClient.cs:290-353. The HTTP envelope and the request's
// immutable authority must agree before a result is handed to the coordinator.
bool claim_response_matches(R route,const O &q,const O &r) {
    std::string_view outcome=r.at("Outcome").as_string();
    if(!r.at("Message").as_string().empty()) return false;
    auto one_of=[outcome](std::initializer_list<std::string_view> values) {
        return std::ranges::find(values,outcome)!=values.end();
    };
    if(outcome!="Ok" && outcome!="Completed") {
        if(!r.at("Claim").is_null() || !r.at("Completion").is_null()) return false;
        if(one_of({"InvalidInput","Busy","Unavailable"})) return true;
        switch(route) {
        case R::create: return one_of({"RecoveryConflict","RecoveryAlreadyCompleted","ConsumerSuperseded","LineageMismatch"});
        case R::checkpoint: return one_of({"InvalidTransition","RecoveryNotFound","InvalidAuthority","StaleClaim","TerminalOnly","LimitExceeded"});
        case R::takeover: return one_of({"InvalidTransition","RecoveryNotFound","RecoveryConflict","TerminalOnly","StaleClaim","OwnerNotNewer","LimitExceeded"});
        case R::terminal_takeover: return one_of({"RecoveryNotFound","RecoveryConflict","StaleClaim","OwnerNotNewer","LimitExceeded"});
        case R::complete: return one_of({"InvalidAuthority","RecoveryNotFound","PlacementStillOpen","CompletionConflict"});
        case R::completion_query: return one_of({"NotFound","CompletionConflict"});
        default: return false;
        }
    }
    auto same=[](const O &a,const O &b,std::initializer_list<const char *> keys) {
        return std::ranges::all_of(keys,[&](auto k){return a.at(k)==b.at(k);});
    };
    if(route==R::complete || route==R::completion_query) {
        if(outcome!="Completed" || !r.at("Claim").is_null()) return false;
        const auto &receipt=r.at("Completion").as_object();
        const auto &identity=route==R::complete?q.at("ExpectedClaim").as_object():q;
        if(receipt.at("Outcome").as_string()!="Completed" || !same(receipt,identity,{"UserId","RecoveryId","OriginalAuthorityKey","OriginalAuthoritySha256"})) return false;
        if(route==R::completion_query) return same(receipt,q,{"ConfirmedGeneration","ConfirmedSha256"});
        auto bytes=common::base64_decode(q.at("ConfirmedAuthorityRecord").as_string());
        auto record=bytes?gameshared::ZoneLifecycleAuthorityCodec::decode(*bytes):std::nullopt;
        return record && receipt.at("ConfirmedGeneration").as_int64()==record->generation &&
               saved_event_sha256(*bytes)==std::string_view(receipt.at("ConfirmedSha256").as_string());
    }
    if(outcome!="Ok" || !r.at("Completion").is_null()) return false;
    const auto &claim=r.at("Claim").as_object();
    bool new_owner=route==R::takeover || route==R::terminal_takeover;
    const auto &owner=q.at(new_owner?"NewRecoveryAuthority":"CurrentRecoveryAuthority").as_object();
    if(!same(claim,owner,{"GatewayInstanceId","RoutingOwnerFencingToken"}) || claim.at("RecoveryEpoch").as_int64()<=0 ||
       claim.at("ClaimVersion").as_int64()<=0 || claim.at("RoutingOwnerFencingToken").as_int64()<=0) return false;
    if(route==R::checkpoint) {
        const auto &old=q.at("ExpectedClaim").as_object();
        auto version=old.at("ClaimVersion").as_int64();
        if(!same(claim,old,{"UserId","RecoveryId","OriginalAuthorityKey","OriginalAuthoritySha256","RecoveryEpoch"}) ||
           version==INT64_MAX || claim.at("ClaimVersion").as_int64()!=version+1) return false;
    } else if(!same(claim,q,{"UserId","OriginalAuthorityKey"}) ||
              (new_owner && claim.at("RecoveryId")!=q.at("RecoveryId")) ||
              (route==R::create && (claim.at("RecoveryEpoch").as_int64()!=1 || claim.at("ClaimVersion").as_int64()!=1))) return false;
    const char *field=route==R::create?"AuthorityRecord":route==R::terminal_takeover?"ConfirmedAuthorityRecord":"NewAuthorityRecord";
    auto bytes=common::base64_decode(q.at(field).as_string());
    auto record=bytes?gameshared::ZoneLifecycleAuthorityCodec::decode(*bytes):std::nullopt;
    return record && lifecycle_claim_matches_record(claim,*record,*bytes);
}
// LifecycleRecoveryProgressClient.cs:468-530. Both lease protocols bind the signed
// evidence to the claim and registration carried by this particular HTTP request.
bool matching_lease_authority(const O &lease,const O &q) {
    auto &claim=q.at("ExpectedClaim").as_object();
    for(auto k:{"UserId","RecoveryId","ClaimVersion","SidecarGeneration","SidecarSha256","OriginalAuthoritySha256"})
        if(lease.at(k)!=claim.at(k)) return false;
    std::string_view signature=lease.at("Authority").as_string();
    return lease.at("CurrentTransport")==q.at("CurrentTransport") && signature.size()==43 &&
           signature.find_first_not_of("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_")==signature.npos;
}
bool lease_failure(std::string_view outcome) {
    return outcome=="InvalidInput" || outcome=="Busy" || outcome=="Unavailable" || outcome=="InvalidAuthority" ||
           outcome=="StaleClaim" || outcome=="LineageMismatch" || outcome=="RecoveryNotFound";
}
bool gather_response_matches(R route,const O &q,const O &r,const gameshared::ZoneLifecycleAuthorityRecord &record) {
    if(!record.latest_permit) return false;
    auto &g=*record.latest_permit;
    std::string_view outcome=r.at("Outcome").as_string(),permit=r.at("PermitId").as_string(),
        hash=r.at("CommandInputHash").as_string(),recorded=r.at("RecordedOutcome").as_string();
    auto epoch=r.at("CommandEpoch").as_int64(),sequence=r.at("Sequence").as_int64();
    if((!permit.empty() && permit!=g.permit_id) || (epoch && epoch!=g.command_epoch) ||
       (sequence && sequence!=g.sequence) || (!hash.empty() && hash!=g.command_input_hash)) return false;
    if(route==R::gather_lease && outcome=="LeaseIssued") {
        auto &lease=r.at("Lease").as_object();
        return recorded.empty() && matching_lease_authority(lease,q) &&
            std::string_view(lease.at("PermitId").as_string())==g.permit_id && lease.at("CommandEpoch").as_int64()==g.command_epoch &&
            lease.at("Sequence").as_int64()==g.sequence && std::string_view(lease.at("CommandInputHash").as_string())==g.command_input_hash &&
            lease.at("FrozenRequestByteCount").as_int64()==g.frozen_request_byte_count;
    }
    if(!r.at("Lease").is_null()) return false;
    if(route==R::gather_query && (outcome=="Recorded" || outcome=="NotRecorded" || outcome=="IdempotencyConflict")) {
        bool valid=recorded=="Ok" || recorded=="StaleRevision" || recorded=="LimitExceeded" || recorded=="Cooldown" ||
            recorded=="InvalidState" || recorded=="UnknownItem" || recorded=="SlotFull";
        return permit==g.permit_id && hash==g.command_input_hash && epoch==g.command_epoch && sequence==g.sequence &&
               (outcome=="Recorded"?valid:recorded.empty());
    }
    return (lease_failure(outcome) || (route==R::gather_query && outcome=="InvalidLease")) &&
           permit.empty() && hash.empty() && !epoch && !sequence && recorded.empty();
}
bool event_response_matches(R route,const O &q,const O &r,const gameshared::ZoneLifecycleAuthorityRecord &record) {
    auto bytes=common::base64_decode(q.at("SavedEventBytes").as_string());
    auto event=bytes?gameshared::decode_zone_progress_event(*bytes):std::nullopt;
    if(!event || event->event_id!=std::string_view(r.at("EventId").as_string())) return false;
    auto hash=saved_event_sha256(*bytes);
    std::string_view observed=r.at("SavedBytesSha256").as_string(),outcome=r.at("Outcome").as_string();
    if(!hash || (!observed.empty() && observed!=*hash)) return false;
    bool recorded=r.at("Recorded").as_bool();
    bool kill=event->kind==gameshared::ZoneProgressEventKind::enemy_killed;
    if(route==R::event_lease && outcome=="LeaseIssued") {
        const auto &lease=r.at("Lease").as_object();
        const auto &s=record.original_c2;
        auto minimum=lease.at("MinimumEventSequence").as_int64(),maximum=lease.at("MaximumEventSequence").as_int64();
        return !recorded && matching_lease_authority(lease,q) &&
            std::string_view(lease.at("OriginalPlacementId").as_string())==s.placement_id &&
            std::string_view(lease.at("OriginalZoneId").as_string())==s.zone_id &&
            std::string_view(lease.at("OriginalZoneName").as_string())==s.zone_name &&
            lease.at("OriginalZoneGeneration").as_int64()==s.zone_generation && lease.at("OriginalSessionEpoch").as_int64()==s.session_epoch &&
            record.outbox.last_acknowledged_sequence<INT64_MAX && minimum==record.outbox.last_acknowledged_sequence+1 &&
            maximum==record.outbox.last_issued_sequence && minimum>0 && event->event_sequence>=minimum && event->event_sequence<=maximum &&
            std::string_view(lease.at("EventKind").as_string())==(kill?"EnemyKilled":"ZoneVisited") &&
            std::string_view(lease.at("TransferId").as_string())==event->transfer_id && lease.at("EventId")==r.at("EventId") &&
            lease.at("EventSequence").as_int64()==event->event_sequence && std::string_view(lease.at("SavedBytesSha256").as_string())==*hash;
    }
    if(!r.at("Lease").is_null()) return false;
    if(recorded) return route==R::event_submit && observed==*hash && (outcome=="Ok" || outcome=="LimitReached" ||
        outcome=="PlacementNotRegistered" || outcome=="PlacementMismatch" || outcome=="PlacementInactive" || outcome==(kill?"UnknownEnemy":"NoChange"));
    return observed.empty() && (lease_failure(outcome) || (route==R::event_submit && (outcome=="InvalidLease" ||
            outcome=="PlayerNotRegistered" || outcome=="IdempotencyConflict" || outcome=="OutboxBackpressure")));
}
// LifecycleRecoveryProgressClient.cs:354-467. Inspect and the three mutations
// accept different classifications even if they refer to the same signed record.
bool placement_response_matches(R route,const O &r,const gameshared::ZoneLifecycleAuthorityRecord &record) {
    using Intent=gameshared::ZoneLifecycleOperationIntent;
    auto field=[&](const char *name)->std::string_view{return r.at(name).as_string();};
    auto outcome=field("Outcome"),kind=field("Classification"),source_id=field("SourcePlacementId"),
        state=field("SourceState"),reason=field("SourceCloseReason"),destination_id=field("DestinationPlacementId"),
        destination_state=field("DestinationState"),hash=field("SwitchInputSha256");
    const auto &final=r.at("SourceFinalSequence");
    bool empty_source=source_id.empty() && state.empty() && reason.empty() && final.is_null();
    bool empty_destination=destination_id.empty() && destination_state.empty();
    if(empty_source && empty_destination && hash.empty() && kind.empty())
        return lease_failure(outcome) || (route!=R::inspect && outcome=="InvalidTransition") ||
               (route==R::advance_switch && outcome=="RecoveryConflict");
    if(!source_id.empty() && source_id!=record.original_c2.placement_id) return false;
    bool source_bound=source_id==record.original_c2.placement_id;
    bool active=source_bound && state=="Active" && final.is_null() && reason.empty();
    bool prepared=source_bound && state=="Prepared" && final.is_null() && reason.empty();
    bool closed=source_bound && state=="Closed" && !final.is_null() && final.as_int64()>=0 &&
                (reason=="Sealed" || reason=="PreparedCanceled");
    bool sealed=closed && reason=="Sealed" && final.as_int64()==record.outbox.final_sequence;
    bool canceled=closed && reason=="PreparedCanceled" && final.as_int64()==0;
    bool source=active || prepared || closed;
    bool no_switch=empty_destination && hash.empty();
    bool switching=false,destination=false;
    if(record.handoff) {
        auto handoff=record.handoff->payload();
        if(!handoff) return false;
        if(!destination_id.empty() && destination_id!=handoff->destination.placement_id) return false;
        destination=destination_id==handoff->destination.placement_id &&
                    (destination_state=="Active" || destination_state=="Prepared" || destination_state=="Closed");
        if(!hash.empty()) {
            auto placement=[](const gameshared::ZoneLifecycleFullC2 &c) {
                return gameshared::ZonePlacementRequest{c.protocol_version,c.user_id,c.session_epoch,c.auth_session_id,c.consumer_epoch,
                    c.consumer_claim_id,c.gateway_instance_id,c.routing_owner_fencing_token,c.placement_id,c.zone_id,c.zone_name};
            };
            switching=gameshared::zone_placement_switch_hash({placement(handoff->source),placement(handoff->destination),
                record.outbox.final_sequence,record.correlations.transfer_id,record.correlations.handoff_id,record.correlations.handoff_payload_hash})==hash;
            if(!switching) return false;
        }
    } else if(!hash.empty() || !destination_id.empty()) return false;
    bool ok=outcome=="Ok",conflict=outcome=="RecoveryConflict",required=outcome=="RecoveryRequired";
    bool active_prepared=active && destination && destination_state=="Prepared";
    bool sealed_active=sealed && destination && destination_state=="Active";
    if(route==R::advance_close && no_switch) {
        if(kind=="RecordedClose") return ok && sealed;
        if(kind=="Conflict") return (conflict && closed) || (outcome=="FinalSequenceTooLow" && active);
        return kind=="RecoveryRequired" && required && prepared;
    }
    if(route==R::prepared_cancel && no_switch) {
        if(kind=="RecordedPreparedCancel") return ok && canceled;
        if(kind=="Conflict") return conflict && closed;
        return kind=="RecoveryRequired" && required && active;
    }
    if(route==R::advance_switch && switching) {
        if(kind=="RecordedSwitchHistorical") return ok && ((empty_source && empty_destination) || sealed_active);
        if(kind=="ConflictingSwitchReceipt") return conflict && empty_source && empty_destination;
        if(kind=="MissingSwitchReceipt") return conflict && sealed_active;
        if(kind=="MissingSwitchPartner") return required && (source || empty_source) && (destination || empty_destination);
        if(kind=="RecoveryRequired") return required && source && destination;
        return kind=="Conflict" && outcome=="FinalSequenceTooLow" && active_prepared;
    }
    if(route!=R::inspect) return false;
    const auto intent=record.operation_intent;
    if(kind=="RecoveryRequired") return required && source && (intent==Intent::switch_ ? destination && switching : no_switch);
    if(intent==Intent::switch_ && switching) {
        if(kind=="PendingSwitch") return ok && active_prepared;
        if(kind=="RecordedSwitchHistorical") return ok && sealed && empty_destination;
        if(kind=="ConflictingSwitchReceipt") return conflict && source && empty_destination;
        if(kind=="MissingSwitchReceipt") return conflict && (active_prepared || sealed_active);
        return kind=="MissingSwitchPartner" && required && source && (destination || empty_destination);
    }
    if(!no_switch) return false;
    if(kind=="Active") return ok && active && (intent==Intent::none || intent==Intent::close);
    if(kind=="Conflict") return conflict && source && (intent==Intent::close || intent==Intent::cancel_prepared);
    if(intent==Intent::close) {
        if(kind=="PendingClose") return ok && active;
        if(kind=="RecordedClose") return ok && sealed;
        return kind=="MissingCloseResult" && conflict && active;
    }
    if(intent==Intent::cancel_prepared) {
        if(kind=="PendingPreparedCancel") return ok && prepared;
        if(kind=="RecordedPreparedCancel") return ok && canceled;
        return kind=="MissingPreparedCancelResult" && conflict && prepared;
    }
    return false;
}
bool response_matches(R route,const O &request,const O &response) {
    if(route==R::lookup) return matches_lookup(request,response);
    if(route==R::create || route==R::checkpoint || route==R::takeover || route==R::terminal_takeover ||
       route==R::complete || route==R::completion_query) return claim_response_matches(route,request,response);
    {
        auto bytes=common::base64_decode(request.at("CurrentAuthorityRecord").as_string());
        auto record=bytes?gameshared::ZoneLifecycleAuthorityCodec::decode(*bytes):std::nullopt;
        if(!record) return false;
        if(route==R::gather_lease || route==R::gather_query) return gather_response_matches(route,request,response,*record);
        if(route==R::event_lease || route==R::event_submit) return event_response_matches(route,request,response,*record);
        return placement_response_matches(route,response,*record);
    }
}
// LifecycleRecoveryProgressClient.cs:211-288. Validate the frozen request locally,
// including its signed record and current registration, before starting HTTP.
bool bounded_name(std::string_view value,std::size_t chars) {
    return !gameshared::is_null_or_whitespace(value) && value.size()<=4*chars && gameshared::utf16_length(value)<=chars;
}
bool request_matches(R route,const O &q) {
    using namespace gameshared;
    const auto field=[](const O &v,const char *key)->std::string_view{return v.at(key).as_string();};
    const auto numeric=[](const O &v,const char *key){return v.at(key).as_int64();};
    const auto hash=[](std::string_view s){return s.size()==64 && s.find_first_not_of("0123456789abcdef")==s.npos;};
    const auto guid_n=[](std::string_view s){return s.size()==32 && s.find_first_not_of("0123456789abcdef")==s.npos &&
                            s.find_first_not_of('0')!=s.npos;};
    if(numeric(q,"ProtocolVersion")!=2) return false;
    if(route==R::completion_query) {
        auto key=field(q,"OriginalAuthorityKey");
        return bounded_name(field(q,"UserId"),128) && progress_guid(field(q,"RecoveryId")) && bounded_name(key,256) &&
            gameshared::trim(key)==key && numeric(q,"ConfirmedGeneration")>0 &&
            hash(field(q,"ConfirmedSha256")) && hash(field(q,"OriginalAuthoritySha256"));
    }
    bool takeover=route==R::takeover || route==R::terminal_takeover;
    auto &owner=q.at(takeover?"NewRecoveryAuthority":"CurrentRecoveryAuthority").as_object();
    if(!bounded_name(field(owner,"GatewayInstanceId"),128) || numeric(owner,"RoutingOwnerFencingToken")<=0 ||
       !owner.at("ZoneRegistrationValidated").as_bool() || !owner.at("RecoveryLeaseValidated").as_bool() ||
       !owner.at("RedisOwnershipValidated").as_bool()) return false;
    auto record_field=(route==R::create || route==R::lookup)?"AuthorityRecord":
        (route==R::checkpoint || route==R::takeover)?"OldAuthorityRecord":
        (route==R::complete || route==R::terminal_takeover)?"ConfirmedAuthorityRecord":"CurrentAuthorityRecord";
    auto decode=[&](const char *name,std::string &bytes)->std::optional<ZoneLifecycleAuthorityRecord>{
        auto raw=common::base64_decode(field(q,name));
        if(!raw || raw->empty() || raw->size()>ZoneLifecycleAuthorityCodec::maximum_encoded_authority_record_bytes) return {};
        auto record=ZoneLifecycleAuthorityCodec::decode(*raw);
        if(!record || ZoneLifecycleAuthorityCodec::encode(*record)!=raw) return {};
        bytes=std::move(*raw);
        return record;
    };
    std::string bytes;
    auto record=decode(record_field,bytes);
    if(!record) return false;
    auto locator=[&](const O &id,const ZoneLifecycleAuthorityRecord &r,bool compare_id) {
        return field(id,"UserId")==r.original_c2.user_id && progress_guid(r.correlations.recovery_id) &&
            (!compare_id || field(id,"RecoveryId")==r.correlations.recovery_id) &&
            lifecycle_original_authority_key(r.original_c2)==field(id,"OriginalAuthorityKey");
    };
    if(route==R::create) {
        auto &c=q.at("CurrentOrdinaryConsumerExpected").as_object();
        return locator(q,*record,false) && numeric(c,"SessionEpoch")>0 && progress_guid(field(c,"AuthSessionId")) &&
               numeric(c,"ConsumerEpoch")>0 && progress_guid(field(c,"ConsumerClaimId")) &&
               bounded_name(field(c,"GatewayInstanceId"),128) && numeric(c,"RoutingOwnerFencingToken")>0;
    }
    if(route==R::lookup) return locator(q,*record,true);
    if(takeover) {
        if(!locator(q,*record,true)) return false;
        if(route==R::terminal_takeover) return record->phase==ZoneLifecycleAuthorityPhase::confirmed;
        auto next=decode("NewAuthorityRecord",bytes);
        return next && locator(q,*next,true);
    }
    auto &claim=q.at("ExpectedClaim").as_object();
    if(!lifecycle_claim_matches_record(claim,*record,bytes) || numeric(claim,"ClaimVersion")<=0 ||
       numeric(claim,"RecoveryEpoch")<=0 || claim.at("GatewayInstanceId")!=owner.at("GatewayInstanceId") ||
       claim.at("RoutingOwnerFencingToken")!=owner.at("RoutingOwnerFencingToken")) return false;
    if(route==R::checkpoint) {
        auto next=decode("NewAuthorityRecord",bytes);
        return next && locator(claim,*next,true);
    }
    if(route==R::complete) {
        if(record->phase!=ZoneLifecycleAuthorityPhase::confirmed || !q.at("NoUnresolvedZoneObligationValidated").as_bool()) return false;
        if(!q.contains("SwitchDestinationAuthorityRecord")) return true;
        auto destination=decode("SwitchDestinationAuthorityRecord",bytes);
        return destination && is_recovering_switch_destination(*record,*destination);
    }
    if(route==R::inspect) return true;
    if(route==R::advance_close || route==R::advance_switch || route==R::prepared_cancel) {
        using Intent=ZoneLifecycleOperationIntent;
        if(record->role!=ZoneLifecycleAuthorityRole::main || record->phase!=ZoneLifecycleAuthorityPhase::lifecycle_intent) return false;
        if(route==R::prepared_cancel) return record->operation_intent==Intent::cancel_prepared &&
            record->recovery_action==ZoneLifecycleRecoveryAction::cancel_prepared && record->outbox.seal_state==ZoneLifecycleOutboxSealState::never_opened;
        return record->outbox.seal_state==ZoneLifecycleOutboxSealState::sealed && !record->correlations.retirement_id.empty() &&
               (route==R::advance_close ? record->operation_intent==Intent::close : record->operation_intent==Intent::switch_ && record->handoff.has_value());
    }
    const auto &s=record->original_c2;
    const auto &t=q.at("CurrentTransport").as_object();
    auto runtime=numeric(t,"RecoveryLeaseRuntimeGeneration");
    auto now=std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now()).time_since_epoch().count();
    if(t.at("GatewayInstanceId")!=owner.at("GatewayInstanceId") || t.at("RoutingOwnerFencingToken")!=owner.at("RoutingOwnerFencingToken") ||
       !progress_guid(field(t,"ZoneRegistrationReference")) || numeric(t,"ZoneConnectionAttempt")<=0 || numeric(t,"GatewayHostGeneration")<=0 ||
       field(t,"ZoneId")!=s.zone_id || field(t,"ZoneName")!=s.zone_name || field(t,"RecoveryLeaseZoneId")!=s.zone_id ||
       runtime!=record->outbox.identity.zone_generation || runtime>=numeric(t,"ZoneGeneration") || field(t,"RecoveryLeaseUserId")!=s.user_id ||
       numeric(t,"RecoveryLeaseSessionEpoch")!=s.session_epoch || field(t,"RecoveryLeasePlacementId")!=s.placement_id ||
       !guid_n(field(t,"RecoveryLeaseHolderId")) || !guid_n(field(t,"RecoveryLeaseRequestId")) ||
       field(t,"RecoveryLeaseMode")!="Recovery" || numeric(t,"RecoveryLeaseFencingToken")<=0 || numeric(t,"RecoveryLeaseExpiresUnixMilliseconds")<=now ||
       !t.at("CurrentPeerValidated").as_bool() || !t.at("CurrentZoneRegistrationValidated").as_bool() || !t.at("CurrentRecoveryLeaseValidated").as_bool()) return false;
    if(route==R::gather_lease) return true;
    if(route==R::gather_query) {
        O issued{{"Outcome","LeaseIssued"},{"PermitId",""},{"CommandEpoch",0},{"Sequence",0},{"CommandInputHash",""},{"RecordedOutcome",""},{"Lease",q.at("Lease")}};
        return gather_response_matches(R::gather_lease,q,issued,*record);
    }
    auto saved=common::base64_decode(field(q,"SavedEventBytes"));
    auto event=saved?decode_zone_progress_event(*saved):std::nullopt;
    if(!event) return false;
    if(route==R::event_lease) return true;
    O issued{{"Outcome","LeaseIssued"},{"Recorded",false},{"EventId",event->event_id},{"SavedBytesSha256",""},{"Lease",q.at("Lease")}};
    return event_response_matches(R::event_lease,q,issued,*record);
}
bool exact_response(R route,const O &o) {
    if(!o.contains("Outcome") || !o.at("Outcome").is_string()) return false;
    switch(route) {
    case R::lookup:
        return common::exact_keys(o,{"Outcome","UserId","RecoveryId","OriginalAuthorityKey","SidecarGeneration","SidecarSha256","CurrentOrdinaryConsumer"}) &&
            nested(o,"CurrentOrdinaryConsumer",{"SessionEpoch","AuthSessionId","ConsumerEpoch","ConsumerClaimId","GatewayInstanceId","RoutingOwnerFencingToken"});
    case R::create:case R::checkpoint:case R::takeover:case R::terminal_takeover:case R::complete:case R::completion_query:
        return common::exact_keys(o,{"Outcome","Claim","Completion","Message"}) && nested(o,"Claim",{"UserId","RecoveryId","OriginalAuthorityKey",
            "OriginalAuthoritySha256","GatewayInstanceId","RoutingOwnerFencingToken","RecoveryEpoch","ClaimVersion","SidecarGeneration","SidecarSha256",
            "MainPhase","PermitPhase","RecoveryRole","OperationIntent","RecoveryAction","CorrelationId","Authority"}) &&
            nested(o,"Completion",{"UserId","RecoveryId","OriginalAuthorityKey","OriginalAuthoritySha256","ConfirmedGeneration","ConfirmedSha256","Outcome"});
    case R::inspect:case R::advance_close:case R::advance_switch:case R::prepared_cancel:
        return common::exact_keys(o,{"Outcome","Classification","SourcePlacementId","SourceState","SourceFinalSequence","SourceCloseReason",
            "DestinationPlacementId","DestinationState","SwitchInputSha256"});
    case R::event_lease:case R::event_submit:
        return common::exact_keys(o,{"Outcome","Recorded","EventId","SavedBytesSha256","Lease"}) && nested(o,"Lease",{"UserId","RecoveryId",
            "OriginalAuthoritySha256","ClaimVersion","SidecarGeneration","SidecarSha256","OriginalPlacementId","OriginalZoneId","OriginalZoneName",
            "OriginalZoneGeneration","OriginalSessionEpoch","MinimumEventSequence","MaximumEventSequence","EventId","EventSequence","EventKind",
            "TransferId","SavedBytesSha256","CurrentTransport","Authority"}) && (o.at("Lease").is_null() || transport(o.at("Lease").as_object()));
    case R::gather_lease:case R::gather_query:
        return common::exact_keys(o,{"Outcome","PermitId","CommandEpoch","Sequence","CommandInputHash","RecordedOutcome","Lease"}) &&
            nested(o,"Lease",{"UserId","RecoveryId","OriginalAuthoritySha256","ClaimVersion","SidecarGeneration","SidecarSha256","PermitId",
                "CommandEpoch","Sequence","CommandInputHash","FrozenRequestByteCount","CurrentTransport","Authority"}) &&
            (o.at("Lease").is_null() || transport(o.at("Lease").as_object()));
    }
    return false;
}
}
bool valid_lifecycle_lookup_response(const boost::json::object &request,const boost::json::object &response) {
    try {return matches_lookup(request,response);}
    catch(const std::exception &) {return false;}
}
std::optional<boost::json::object> lifecycle_response_json(LifecycleRoute route,std::string_view bytes) {
    if(bytes.size()>gameshared::lifecycle_http_max_response_bytes) return {};
    boost::system::error_code error;
    auto value=boost::json::parse(bytes,error);
    if(error || !value.is_object() || keys_in_document(value)!=keys_on_wire(bytes) || !exact_response(route,value.as_object())) return {};
    return std::move(value.as_object());
}
// Only transport jobs enter this FIFO. Gateway session and recovery state stay on the main thread.
struct RecoveryHttpSlots::Queue {
    std::mutex mutex;
    std::condition_variable_any changed;
    std::deque<Job> ready, waiting;
    explicit Queue(unsigned limit):concurrency(limit) {}
    const unsigned concurrency;
    unsigned reserved{};
    bool closed{};

    void expire() {
        const auto now=std::chrono::steady_clock::now();
        while(!waiting.empty() && waiting.front().deadline<=now) {
            waiting.front().reject(Rejection::timed_out);
            waiting.pop_front();
        }
    }
    void submit(Job job) {
        std::lock_guard lock(mutex);
        if(closed) {job.reject(Rejection::closed);return;}
        expire();
        if(reserved<concurrency) {++reserved;ready.push_back(std::move(job));}
        else waiting.push_back(std::move(job));
        changed.notify_all();
    }
    void run(std::stop_token stop) {
        std::unique_lock lock(mutex);
        while(changed.wait(lock,stop,[&]{return closed || !ready.empty();}) && !closed) {
            auto job=std::move(ready.front());
            ready.pop_front();
            lock.unlock();
            job.send(stop);
            lock.lock();
            expire();
            if(waiting.empty()) --reserved;
            else {
                ready.push_back(std::move(waiting.front()));
                waiting.pop_front();
            }
            changed.notify_all();
        }
    }
    void watch_deadlines(std::stop_token stop) {
        std::unique_lock lock(mutex);
        while(changed.wait(lock,stop,[&]{return closed || !waiting.empty();}) && !closed) {
            const auto deadline=waiting.front().deadline;
            changed.wait_until(lock,stop,deadline,[&]{return closed || waiting.empty() || waiting.front().deadline!=deadline;});
            if(stop.stop_requested()) return;
            expire();
        }
    }
    void close() {
        std::lock_guard lock(mutex);
        closed=true;
        for(auto *queue:{&ready,&waiting}) {
            for(auto &job:*queue) job.reject(Rejection::closed);
            queue->clear();
        }
        changed.notify_all();
    }
};
RecoveryHttpSlots::RecoveryHttpSlots(Ports &p,std::string name,unsigned concurrency,std::function<void()> close_intake)
    :queue_(std::make_shared<Queue>(concurrency)) {
    auto workers=std::make_shared<WorkerExecutor>(concurrency+1);
    for(unsigned i=0;i<concurrency;++i) workers->submit([gate=queue_](std::stop_token stop){gate->run(stop);});
    workers->submit([gate=queue_](std::stop_token stop){gate->watch_deadlines(stop);});
    p.register_executor(std::move(name),{
        [gate=queue_,workers,intake=std::move(close_intake)]{if(intake) intake();gate->close();workers->close_intake();},
        [workers]{workers->request_stop();},
        [workers](JoinDeadline deadline){return workers->join_until(deadline);}});
}

void RecoveryHttpSlots::submit(Job job) const {queue_->submit(std::move(job));}
LifecycleHttp::LifecycleHttp(Ports &p,unsigned concurrency,unsigned queue_capacity,std::chrono::milliseconds queue_timeout,
                             std::chrono::milliseconds request_timeout):origin_(p.config.progress_address),secret_(p.config.progress_secret),
    capacity_(concurrency+queue_capacity),queue_timeout_(queue_timeout),request_timeout_(request_timeout),
    retained_(std::make_shared<std::atomic_uint>(0)) {
    if(!concurrency || concurrency>256 || queue_capacity>4096 || queue_timeout<=0ms || queue_timeout>30s ||
       request_timeout<=0ms || request_timeout>30s) throw std::invalid_argument("Invalid lifecycle HTTP capacity or timeout");
    gate_=std::make_shared<RecoveryHttpSlots>(p,"lifecycle-recovery-progress",concurrency);
}
std::future<LifecycleHttpReply> LifecycleHttp::submit(LifecycleRoute route,boost::json::object request) {
    auto result=std::make_shared<std::promise<LifecycleHttpReply>>();auto future=result->get_future();
    std::string payload;
    append_request_json(payload,request);
    if(payload.size()<2 || payload.size()>gameshared::lifecycle_http_max_request_bytes) {
        result->set_value({"InvalidInput",{}});return future;
    }
    if(retained_->fetch_add(1)>=capacity_) {--*retained_;result->set_value({"Busy",{}});return future;}
    try {
        if(!request_matches(route,request)) {--*retained_;result->set_value({"InvalidInput",{}});return future;}
    } catch(const std::exception &) {--*retained_;result->set_value({"InvalidInput",{}});return future;}
    auto url=origin_;if(!url.empty() && url.back()=='/') url.pop_back();
    url+="/api/progress/lifecycle-recovery/";url+=path(route);
    auto expires=std::chrono::steady_clock::now()+queue_timeout_;
    try {
        gate_->submit({[retained=retained_,result,route,request=std::move(request),url=std::move(url),payload=std::move(payload),secret=secret_,timeout=request_timeout_](std::stop_token token) {
            LifecycleHttpReply reply;
            try {
                if(!token.stop_requested()) {
                    common::HttpCall call;call.method=common::http::verb::post;call.url=url;call.body=payload;
                    call.headers.set(common::http::field::content_type,"application/json");
                    call.headers.set("X-Progress-Secret",secret);call.timeout=timeout;call.body_limit=gameshared::lifecycle_http_max_response_bytes;call.cancellation=token;
                    auto response=common::http_request(call);
                    if(!response.error && response.response && response.response->result_int()>=200 && response.response->result_int()<300) {
                        std::string_view type=response.response->base()[common::http::field::content_type];
                        auto semi=type.find(';');type=gameshared::trim(type.substr(0,semi));
                        if(boost::beast::iequals(type,"application/json")) {
                            if(auto data=lifecycle_response_json(route,response.response->body()); data && response_matches(route,request,*data)) {
                                reply.outcome=std::string(data->at("Outcome").as_string());
                                reply.data=std::move(*data);
                            }
                        }
                    }
                }
            } catch(const std::exception &) {}
            --*retained;result->set_value(std::move(reply));
        },[retained=retained_,result](RecoveryHttpSlots::Rejection reason){
            --*retained;result->set_value({reason==RecoveryHttpSlots::Rejection::timed_out ? "Busy" : "Unavailable",{}});
        },expires});
    } catch(const std::exception &) {--*retained_;result->set_value({});}
    return future;
}
}
