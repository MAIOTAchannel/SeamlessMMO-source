#include <seamless/gameshared/canonical.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/gameshared/zone_progress_event.hpp>
#include <seamless/gateway/recovery_lifecycle_operation.hpp>
#include <seamless/gateway/progress_snapshot.hpp>
#include <seamless/gateway/recovery_connections.hpp>
#include <seamless/gateway/topology.hpp>
#include <set>
#include <iostream>
#include <seamless/gateway/recovery_lifecycle.hpp>
#include <seamless/gateway/recovery_completed_event.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/transfer_wire.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <seamless/gateway/recovery_offer_diagnostics.hpp>
namespace seamless::gateway {
namespace {
using namespace gameshared;
using namespace netpacket::packets;
using Hello=ZoneLifecycleRecoveryBootstrapHello2Packet;
using Record=ZoneLifecycleAuthorityRecord;
constexpr auto max_authority=static_cast<std::int32_t>(ZoneLifecycleAuthorityCodec::maximum_encoded_authority_record_bytes);
bool canonical(std::string_view body,std::int64_t generation,std::string_view hash,std::string &bytes,Record &record) {
    auto raw=common::base64_decode(body);
    if(!raw || common::base64_encode(*raw)!=body || saved_event_sha256(*raw)!=hash) return false;
    auto decoded=ZoneLifecycleAuthorityCodec::decode(*raw);
    if(!decoded || decoded->generation!=generation || ZoneLifecycleAuthorityCodec::encode(*decoded)!=raw) return false;
    bytes=std::move(*raw); record=std::move(*decoded);return true;
}
bool owner(Ports &p,const LifecyclePrepared &state) {
    auto &s=state.authority.original_c2;
    if(!p.stores || !p.stores->session_owners || state.owner_fence<=0 || gameshared::is_null_or_whitespace(s.auth_session_id)) return false;
    SessionOwnership renewed;
    return p.stores->session_owners->try_renew_preserving_zone(s.auth_session_id,p.config.gateway_id,state.owner_fence,
               p.clock.utc(),p.config.lease,renewed) && renewed.gateway_id==p.config.gateway_id && renewed.fencing_token==state.owner_fence;
}
bool live(Ports &p,const LifecyclePrepared &s) {
    return is_current_zone_registration(p,*s.zone) && s.expires>std::chrono::floor<std::chrono::milliseconds>(p.clock.utc()).time_since_epoch().count();
}
bool acquire(Ports &p,LifecyclePrepared &prepared) {
    const auto &auth=prepared.authority.original_c2.auth_session_id;
    auto zone=prepared.zone->zone_id;
    if(zone<1 || zone>255 || gameshared::is_null_or_whitespace(auth) || !p.stores || !p.stores->session_owners) return false;
    auto now=p.clock.utc();
    auto &owners=*p.stores->session_owners;
    auto existing=owners.lookup(auth,p.config.gateway_id,now);
    SessionOwnership acquired;
    if(existing.status==SessionOwnershipStatus::owned_by_self && existing.ownership.fencing_token>0 &&
       owners.try_renew_preserving_zone(auth,p.config.gateway_id,existing.ownership.fencing_token,now,p.config.lease,acquired) &&
       acquired.gateway_id==p.config.gateway_id && acquired.fencing_token==existing.ownership.fencing_token) {
        prepared.owner_fence=acquired.fencing_token;return true;
    }
    if(!owners.try_acquire(auth,p.config.gateway_id,zone,now,p.config.lease,acquired) || acquired.gateway_id!=p.config.gateway_id ||
       acquired.fencing_token<=0) return false;
    prepared.owner_fence=acquired.fencing_token;
    return true;
}
}
bool lifecycle_owner_current(Ports &p,const LifecyclePrepared &verified) {
    try {return live(p,verified) && owner(p,verified);} catch(const std::exception &) {return false;}
}
// why, when given, names the first failed check. It is used for diagnostics only.
template<class Packet> std::optional<LifecyclePrepared> verify_evidence(Ports &p,PeerKey peer,const Packet &pkt,const char **why=nullptr) {
    auto fail=[why](const char *reason) {if(why) *why=reason;return std::optional<LifecyclePrepared>{};};
    if(!validate_lifecycle_recovery(pkt,max_authority)) return fail("invalid_packet");
    auto zone=p.state.zones.retain_by_peer(peer);
    if(!zone || !is_current_zone_registration(p,*zone)) return fail("zone_not_current");
    LifecyclePrepared result;
    result.zone=zone;
    if(!canonical(pkt.current_authority_base64,pkt.current_authority_generation,pkt.current_authority_sha256,
                  result.current_bytes,result.authority)) return fail("authority_not_canonical");
    const auto &s=result.authority.original_c2;
    auto &out=result.authority.outbox;
    if(s.zone_id!=pkt.zone_id || s.zone_name!=pkt.zone_name || s.zone_generation!=pkt.zone_generation ||
       s.user_id!=pkt.recovery_lease_user_id || s.session_epoch!=pkt.recovery_lease_session_epoch || s.placement_id!=pkt.recovery_lease_placement_id ||
       out.identity.zone_id!=pkt.outbox_zone_id || out.identity.zone_generation!=pkt.outbox_runtime_generation ||
       out.identity.user_id!=pkt.outbox_user_id || out.identity.session_epoch!=pkt.outbox_session_epoch ||
       out.identity.placement_id!=pkt.outbox_placement_id || static_cast<int>(out.seal_state)!=pkt.outbox_seal_state ||
       out.last_issued_sequence!=pkt.outbox_last_issued_sequence || out.last_acknowledged_sequence!=pkt.outbox_last_acknowledged_sequence ||
       out.final_sequence!=pkt.outbox_final_sequence || lifecycle_original_authority_key(s)!=pkt.original_authority_key ||
       lifecycle_original_authority_hash(s)!=pkt.original_authority_sha256) return fail("evidence_mismatch");
    if(pkt.has_previous_authority) {
        Record previous;
        if(!canonical(pkt.previous_authority_base64,pkt.previous_authority_generation,pkt.previous_authority_sha256,result.previous_bytes,previous) ||
           !ZoneLifecycleAuthorityValidator::is_legal_descendant(previous,result.authority)) return fail("previous_authority_invalid");
    }
    if(zone->zone_manager_id!=s.zone_id || zone->zone_name!=s.zone_name || s.zone_generation<=0 || s.zone_generation>zone->zone_generation ||
       pkt.recovery_lease_mode!="Recovery" || pkt.recovery_lease_zone_id!=s.zone_id ||
       pkt.recovery_lease_runtime_generation!=out.identity.zone_generation) return fail("registration_mismatch");
    result.expires=pkt.recovery_lease_expires_unix_milliseconds;
    if constexpr (requires {pkt.recovery_id;}) {
        if (pkt.recovery_id.empty() || pkt.recovery_id!=result.authority.correlations.recovery_id) return fail("recovery_id_mismatch");
    }
    try {
        if (!live(p,result)) return fail("lease_expired_or_zone_stale");
        if (!acquire(p,result)) return fail("owner_acquire_failed");
        if constexpr (requires {pkt.routing_owner_fencing_token;}) {
            if (result.owner_fence < pkt.routing_owner_fencing_token ||
                (result.owner_fence == pkt.routing_owner_fencing_token && pkt.gateway_instance_id != p.config.gateway_id)) return fail("owner_fence_mismatch");
        }
        if (owner(p,result) && lifecycle_owner_current(p,result)) return result;
    } catch(const std::exception &) {return fail("exception");}
    return fail("owner_not_current");
}
std::optional<LifecyclePrepared> verify_recovery_hello(Ports &p,PeerKey peer,const Hello &pkt) {
    return verify_evidence(p,peer,pkt);
}
}
namespace seamless::gateway {
namespace {
using Offer=netpacket::packets::ZoneLifecycleRecoveryOffer2Packet;
using Reply=netpacket::packets::ZoneLifecycleRecoveryOwnerBindingReply2Packet;
struct BootstrapEntry {
    LifecyclePrepared prepared;
    Hello hello;
    std::optional<Offer> offer;
    std::optional<LifecycleOperation> operation;
    LifecycleRoute route{LifecycleRoute::lookup};
    boost::json::object request;
    bool send_reply{true};
    bool terminal{};
    bool consumer_superseded{};
    bool awaiting_proof_refresh{};
    bool awaiting_switch_destination{};
    std::shared_ptr<BootstrapEntry> switch_destination;
    bool completion_observed{};
    std::optional<CompletedInitialClose> completed_initial_close;
    unsigned progress_retry{};
    common::AuthTime progress_due{minimum_utc};
    std::optional<boost::json::object> authorized;
    std::optional<boost::json::object> claim;
    std::optional<boost::json::object> prior_claim;
    std::int64_t bound_revision{};
    bool checkpoint{}, tried_previous{};
    std::optional<gameshared::ZoneProgressEvent> event;
    std::string event_hash,event_outcome;
    std::function<bool(Ports &,PeerKey)> send_claim;
    std::function<bool(Ports &,PeerKey)> send_command;
    void (*rebuild_claim)(BootstrapEntry &,const boost::json::object &,bool){};
    bool claim_rotated{};
    bool control_queued{};
    unsigned command_retry{};
    common::AuthTime command_due{minimum_utc};
    std::string retirement,classification,source_state,recorded_outcome;
    std::int64_t final_sequence{-1};
    Reply reply;
    std::string hash;
    common::AuthTime next{};
    unsigned retry{};
};
std::string registration_guid(const ZoneConnection &zone) {
    constexpr unsigned positions[]{3,2,1,0,5,4,7,6,8,9,10,11,12,13,14,15};
    constexpr char hex[]="0123456789abcdef";
    std::string out;
    for(unsigned n=0;n<16;++n) {
        if(n==4 || n==6 || n==8 || n==10) out+='-';
        auto b=std::to_integer<unsigned>(zone.registration_reference[positions[n]]);
        out+=hex[b>>4];out+=hex[b&15];
    }
    return out;
}
Reply binding_reply(Ports &p,const BootstrapEntry &entry,LifecycleRecoveryOwnerBindingKind kind=LifecycleRecoveryOwnerBindingKind::initial_hello) {
    Reply reply;
    const auto &hello=entry.hello;
    reply.original_authority_key=hello.original_authority_key;
    reply.original_authority_sha256=hello.original_authority_sha256;
    reply.zone_id=hello.zone_id;
    reply.zone_name=hello.zone_name;
    reply.zone_generation=hello.zone_generation;
    reply.recovery_lease_holder_id=hello.recovery_lease_holder_id;
    reply.recovery_lease_request_id=hello.recovery_lease_request_id;
    reply.recovery_lease_zone_id=hello.recovery_lease_zone_id;
    reply.recovery_lease_runtime_generation=hello.recovery_lease_runtime_generation;
    reply.recovery_lease_user_id=hello.recovery_lease_user_id;
    reply.recovery_lease_session_epoch=hello.recovery_lease_session_epoch;
    reply.recovery_lease_placement_id=hello.recovery_lease_placement_id;
    reply.recovery_lease_mode=hello.recovery_lease_mode;
    reply.recovery_lease_fencing_token=hello.recovery_lease_fencing_token;
    reply.recovery_lease_expires_unix_milliseconds=hello.recovery_lease_expires_unix_milliseconds;
    reply.current_authority_generation=hello.current_authority_generation;
    reply.current_authority_sha256=hello.current_authority_sha256;
    reply.has_previous_authority=hello.has_previous_authority;
    reply.previous_authority_generation=hello.previous_authority_generation;
    reply.previous_authority_sha256=hello.previous_authority_sha256;
    reply.outbox_zone_id=hello.outbox_zone_id;
    reply.outbox_runtime_generation=hello.outbox_runtime_generation;
    reply.outbox_user_id=hello.outbox_user_id;
    reply.outbox_session_epoch=hello.outbox_session_epoch;
    reply.outbox_placement_id=hello.outbox_placement_id;
    reply.outbox_seal_state=hello.outbox_seal_state;
    reply.outbox_last_issued_sequence=hello.outbox_last_issued_sequence;
    reply.outbox_last_acknowledged_sequence=hello.outbox_last_acknowledged_sequence;
    reply.outbox_final_sequence=hello.outbox_final_sequence;
    reply.protocol_version=hello.protocol_version;
    reply.bootstrap_attempt_id=hello.bootstrap_attempt_id;
    reply.proof_revision=hello.proof_revision;
    reply.owner_binding_revision=hello.owner_binding_revision;
    reply.binding_kind=static_cast<std::int32_t>(kind);
    reply.request_sha256=entry.hash;
    if(kind!=LifecycleRecoveryOwnerBindingKind::claimed_same_owner_rebind) {
        if(hello.owner_binding_revision==INT64_MAX) throw std::overflow_error("Owner binding revision overflow");
        ++reply.owner_binding_revision;
    }
    reply.gateway_instance_id=p.config.gateway_id;
    reply.routing_owner_fencing_token=entry.prepared.owner_fence;
    reply.zone_registration_reference=registration_guid(*entry.prepared.zone);
    reply.zone_connection_attempt=entry.prepared.zone->connection_attempt;
    reply.gateway_host_generation=entry.prepared.zone->host_generation;
    return reply;
}
}
struct LifecycleLedger {
    LifecycleLedger(Ports &p,LifecycleProgressSubmit supplied,LifecycleOperation::Validate validation):submit(std::move(supplied)),validate(std::move(validation)) {
        if(!submit) {
            http.emplace(p);
            submit=[this](auto route,const auto &request){return http->submit(route,request);};
        }
    }
    std::optional<LifecycleHttp> http;
    LifecycleProgressSubmit submit;
    LifecycleOperation::Validate validate;
    OrderedIndex<std::string,std::shared_ptr<BootstrapEntry>> entries;
    std::size_t cursor{};
    OfferDropLimiter offer_drops;
};
namespace {
template<class Packet> Hello offer_echo(const Packet &o) {
    Hello h;
    h.current_authority_base64=o.current_authority_base64;
    h.previous_authority_base64=o.previous_authority_base64;
    h.original_authority_key=o.original_authority_key;
    h.original_authority_sha256=o.original_authority_sha256;
    h.zone_id=o.zone_id;
    h.zone_name=o.zone_name;
    h.zone_generation=o.zone_generation;
    h.recovery_lease_holder_id=o.recovery_lease_holder_id;
    h.recovery_lease_request_id=o.recovery_lease_request_id;
    h.recovery_lease_zone_id=o.recovery_lease_zone_id;
    h.recovery_lease_runtime_generation=o.recovery_lease_runtime_generation;
    h.recovery_lease_user_id=o.recovery_lease_user_id;
    h.recovery_lease_session_epoch=o.recovery_lease_session_epoch;
    h.recovery_lease_placement_id=o.recovery_lease_placement_id;
    h.recovery_lease_mode=o.recovery_lease_mode;
    h.recovery_lease_fencing_token=o.recovery_lease_fencing_token;
    h.recovery_lease_expires_unix_milliseconds=o.recovery_lease_expires_unix_milliseconds;
    h.current_authority_generation=o.current_authority_generation;
    h.current_authority_sha256=o.current_authority_sha256;
    h.has_previous_authority=o.has_previous_authority;
    h.previous_authority_generation=o.previous_authority_generation;
    h.previous_authority_sha256=o.previous_authority_sha256;
    h.outbox_zone_id=o.outbox_zone_id;
    h.outbox_runtime_generation=o.outbox_runtime_generation;
    h.outbox_user_id=o.outbox_user_id;
    h.outbox_session_epoch=o.outbox_session_epoch;
    h.outbox_placement_id=o.outbox_placement_id;
    h.outbox_seal_state=o.outbox_seal_state;
    h.outbox_last_issued_sequence=o.outbox_last_issued_sequence;
    h.outbox_last_acknowledged_sequence=o.outbox_last_acknowledged_sequence;
    h.outbox_final_sequence=o.outbox_final_sequence;
    h.protocol_version=o.protocol_version;
    h.bootstrap_attempt_id=o.bootstrap_attempt_id;
    h.proof_revision=o.proof_revision;
    h.owner_binding_revision=o.owner_binding_revision;
    return h;
}
}
namespace {
using Json=boost::json::object;
template<class Packet> auto lease_fields(const Packet &v) {
    return std::tie(v.recovery_lease_holder_id,v.recovery_lease_request_id,v.recovery_lease_zone_id,
            v.recovery_lease_runtime_generation,v.recovery_lease_user_id,v.recovery_lease_session_epoch,
            v.recovery_lease_placement_id,v.recovery_lease_mode,v.recovery_lease_fencing_token);
}
template<class Packet> OutboxLeaseProof outbox_proof(const Packet &v) {
    return {v.recovery_lease_holder_id,v.recovery_lease_request_id,v.recovery_lease_zone_id,
            v.recovery_lease_runtime_generation,v.recovery_lease_user_id,v.recovery_lease_session_epoch,
            v.recovery_lease_placement_id,v.recovery_lease_mode,v.recovery_lease_fencing_token,v.recovery_lease_expires_unix_milliseconds};
}
Json recovery_authority(const Ports &p,const LifecyclePrepared &v) {
    return {{"GatewayInstanceId",p.config.gateway_id},{"RoutingOwnerFencingToken",v.owner_fence},
            {"ZoneRegistrationValidated",true},{"RecoveryLeaseValidated",true},{"RedisOwnershipValidated",true}};
}
void begin_operation(BootstrapEntry &e,LifecycleRoute route,Json request) {
    e.route=route;
    e.request=std::move(request);
    e.switch_destination.reset();
    e.awaiting_switch_destination=false;
    e.operation.emplace(route,e.request,outbox_proof(*e.offer));
}
bool can_add(const Ports &p,const LifecycleLedger &ledger,const std::string &zone) {
    auto max_zone=static_cast<std::size_t>(p.config.max_zones);
    auto max_per=static_cast<std::size_t>(p.config.max_placements);
    if(ledger.entries.size()>=max_zone*max_per) return false;
    std::set<std::string> zones;
    std::size_t count=0;
    for(const auto &[id,e]:ledger.entries) {
        zones.insert(e->hello.zone_id);
        if(e->hello.zone_id==zone) ++count;
    }
    return count<max_per && (count>0 || zones.size()<max_zone);
}
bool continues_hello(const Ports &p,const BootstrapEntry &old,const Offer &o,const LifecyclePrepared &v) {
    const auto &before=old.prepared;
    if(old.offer || old.reply.owner_binding_revision!=o.owner_binding_revision || old.hello.original_authority_key!=o.original_authority_key ||
       old.hello.original_authority_sha256!=o.original_authority_sha256 || before.owner_fence!=v.owner_fence ||
       p.config.gateway_id!=o.gateway_instance_id || o.routing_owner_fencing_token!=before.owner_fence ||
       o.zone_registration_reference!=registration_guid(*before.zone) || o.zone_connection_attempt!=before.zone->connection_attempt ||
       o.gateway_host_generation!=before.zone->host_generation || lease_fields(old.hello)!=lease_fields(o)) return false;
    if(before.authority.correlations.recovery_id.empty())
        return before.current_bytes==v.previous_bytes && before.expires==v.expires &&
            gameshared::ZoneLifecycleAuthorityValidator::is_legal_descendant(before.authority,v.authority);
    return before.authority.correlations.recovery_id==o.recovery_id && before.current_bytes==v.current_bytes && v.expires>=before.expires;
}
bool may_replace_registration(const LifecyclePrepared &old,const LifecyclePrepared &next) {
    const auto &a=*old.zone,&b=*next.zone;
    return a.zone_id==b.zone_id && a.zone_manager_id==b.zone_manager_id && a.zone_name==b.zone_name &&
           a.zone_generation>0 && b.zone_generation>=a.zone_generation && next.owner_fence>=old.owner_fence;
}
auto frozen_binding(const Offer &o) {
    return std::tie(o.gateway_instance_id,o.routing_owner_fencing_token,o.zone_registration_reference,o.zone_connection_attempt,o.gateway_host_generation);
}
bool same_evidence(const BootstrapEntry &old,const Offer &o,const LifecyclePrepared &next) {
    return old.hello.bootstrap_attempt_id==o.bootstrap_attempt_id && old.hello.original_authority_key==o.original_authority_key &&
           old.hello.original_authority_sha256==o.original_authority_sha256 && old.prepared.current_bytes==next.current_bytes &&
           old.prepared.previous_bytes==next.previous_bytes && lease_fields(old.hello)==lease_fields(o) && may_replace_registration(old.prepared,next);
}
bool rebind_retained(Ports &p,BootstrapEntry &old,const Offer &o,const LifecyclePrepared &next,const std::string &hash) {
    if (!old.offer || old.terminal || old.hash!=hash || !same_evidence(old,o,next) || old.prepared.owner_fence!=next.owner_fence ||
        frozen_binding(*old.offer)!=frozen_binding(o) || old.prepared.expires!=next.expires) return false;
    if(lifecycle_owner_current(p,old.prepared)) return true;
    old.prepared=next;
    if(old.send_reply) {
        old.reply.zone_registration_reference=registration_guid(*next.zone);
        old.reply.zone_connection_attempt=next.zone->connection_attempt;old.reply.gateway_host_generation=next.zone->host_generation;
        old.next=minimum_utc;old.retry=0;
    }
    return true;
}
bool refreshed_offer(const BootstrapEntry &old,const Offer &o,const LifecyclePrepared &next) {
    if(!old.offer || !same_evidence(old,o,next) || old.offer->recovery_id!=o.recovery_id || old.terminal) return false;
    const auto &v=*old.offer;
    if(old.awaiting_proof_refresh && o.proof_revision<=v.proof_revision) return false;
    if(old.authorized && old.reply.binding_kind==static_cast<int>(LifecycleRecoveryOwnerBindingKind::pre_claim_rebind) &&
       o.owner_binding_revision==old.bound_revision && o.routing_owner_fencing_token==old.prepared.owner_fence &&
       o.zone_registration_reference==old.reply.zone_registration_reference && o.zone_connection_attempt==old.reply.zone_connection_attempt &&
       o.gateway_host_generation==old.reply.gateway_host_generation && o.gateway_instance_id==old.reply.gateway_instance_id &&
       old.prepared.expires==next.expires) return true;
    return frozen_binding(v)==frozen_binding(o) && v.owner_binding_revision==o.owner_binding_revision &&
           ((v.proof_revision==o.proof_revision && old.prepared.expires==next.expires) ||
           (v.proof_revision!=INT64_MAX && o.proof_revision==v.proof_revision+1 && next.expires>old.prepared.expires));
}

bool refresh_success_ack(Ports &p,BootstrapEntry &old,const Offer &offer,LifecyclePrepared &next,const std::string &hash) {
    if(!old.claim || !old.rebuild_claim || offer.proof_revision<=old.offer->proof_revision ||
       old.claim->at("GatewayInstanceId").as_string()!=p.config.gateway_id ||
       old.claim->at("RoutingOwnerFencingToken").as_int64()!=next.owner_fence || !refreshed_offer(old,offer,next)) return false;
    old.offer=offer;old.hello=offer_echo(offer);old.prepared=std::move(next);old.hash=hash;
    const bool pending=old.operation.has_value() || old.awaiting_proof_refresh;
    old.operation.reset();old.awaiting_proof_refresh=false;
    if(!old.completion_observed && (old.route==LifecycleRoute::complete ||
       (pending && (old.route==LifecycleRoute::completion_query || old.route==LifecycleRoute::inspect)))) {
        auto request=old.request;
        request.erase("SwitchDestinationAuthorityRecord");
        begin_operation(old,old.route,std::move(request));
    }
    old.rebuild_claim(old,*old.claim,old.claim_rotated);
    return true;
}

bool repeats_superseded_offer(Ports &p,PeerKey peer,const BootstrapEntry &old,const Offer &offer,const std::string &hash) {
    if(!old.consumer_superseded || !old.offer || old.prepared.zone->peer!=peer ||
       !is_current_zone_registration(p,*old.prepared.zone)) return false;
    if(old.hash==hash) return true;
    const auto &previous=*old.offer;
    if(offer.proof_revision<=previous.proof_revision ||
       offer.recovery_lease_expires_unix_milliseconds<=previous.recovery_lease_expires_unix_milliseconds) return false;
    // A refreshed proof changes only its revision and expiry. All other evidence
    // and the original registration must still match the rejected request.
    auto normalized=offer;
    normalized.proof_revision=previous.proof_revision;
    normalized.recovery_lease_expires_unix_milliseconds=previous.recovery_lease_expires_unix_milliseconds;
    return gameshared::lifecycle_recovery_request_digest(normalized,max_authority)==old.hash;
}

void accept_offer(Ports &p,PeerKey peer,const Offer &o) {
    auto l=admission_ledger(p);
    if(!l || !l->lifecycle || !l->outbox_leases) return;
    auto &d=*l->lifecycle;
    // Diagnostics only: names why an offer did not start a new entry. Rate-limited per (reason,user,attempt).
    std::shared_ptr<BootstrapEntry> old;
    auto skipped=[&](std::string_view level,std::string_view reason) {
        try {
            std::string key;
            key.append(reason).append("|").append(o.recovery_lease_user_id).append("|").append(o.bootstrap_attempt_id);
            if(!d.offer_drops.allow(std::move(key),p.clock.monotonic())) return;
            std::clog<<'['<<level<<"] Lifecycle recovery offer not admitted: reason="<<reason<<" user="<<o.recovery_lease_user_id
                     <<" zoneId="<<o.zone_id<<" zoneName="<<o.zone_name<<" zoneGeneration="<<o.zone_generation
                     <<" leaseRuntimeGeneration="<<o.recovery_lease_runtime_generation<<" recoveryId="<<o.recovery_id
                     <<" attempt="<<o.bootstrap_attempt_id<<" placement="<<o.recovery_lease_placement_id
                     <<" proofRevision="<<o.proof_revision<<" ownerBindingRevision="<<o.owner_binding_revision
                     <<" ownerGatewayMatches="<<(o.gateway_instance_id==p.config.gateway_id ? "true" : "false")
                     <<" entries="<<d.entries.size();
            if(old) std::clog<<" entryTerminal="<<old->terminal<<" entryConsumerSuperseded="<<old->consumer_superseded
                             <<" entryHasClaim="<<old->claim.has_value()<<" entryHasPriorClaim="<<old->prior_claim.has_value()
                             <<" entryRoute="<<static_cast<int>(old->route)<<" entrySendReply="<<old->send_reply
                             <<" entryCompletionObserved="<<old->completion_observed;
            std::clog<<" suppressedSinceLast="<<d.offer_drops.take_suppressed()<<std::endl;
        } catch(...) {}
    };
    auto hash=gameshared::lifecycle_recovery_request_digest(o,max_authority);
    if(!hash) {skipped("WARN","invalid_digest");return;}
    old=d.entries.get(o.bootstrap_attempt_id);
    if(old && repeats_superseded_offer(p,peer,*old,o,*hash)) {skipped("INFO","superseded_repeat");return;}
    if(!old && !can_add(p,d,o.zone_id)) {skipped("WARN","capacity");return;}
    const char *why="unknown";
    auto v=verify_evidence(p,peer,o,&why);
    if(!v) {skipped("WARN",std::string("evidence_rejected:")+why);return;}
    if(old && rebind_retained(p,*old,o,*v,*hash)) {skipped("INFO","retained_entry_rebound");return;}
    if(old && !old->prior_claim && refresh_success_ack(p,*old,o,*v,*hash)) {skipped("INFO","refresh_ack");return;}
    if(old && !continues_hello(p,*old,o,*v) && (old->prior_claim || !refreshed_offer(*old,o,*v))) {skipped("WARN","attempt_not_continued");return;}
    auto e=std::make_shared<BootstrapEntry>();
    e->hash=*hash;
    e->prepared=std::move(*v);
    e->offer=o;
    e->bound_revision=o.owner_binding_revision;
    e->hello=offer_echo(o);
    e->send_reply=false;
    if(old && old->authorized && o.owner_binding_revision==old->bound_revision && o.gateway_instance_id==p.config.gateway_id && o.routing_owner_fencing_token==e->prepared.owner_fence) {
        begin_operation(*e,LifecycleRoute::create,{{"ProtocolVersion",2},{"UserId",e->prepared.authority.original_c2.user_id},
            {"OriginalAuthorityKey",o.original_authority_key},{"AuthorityRecord",o.current_authority_base64},
            {"CurrentOrdinaryConsumerExpected",*old->authorized},{"CurrentRecoveryAuthority",recovery_authority(p,e->prepared)}});
        d.entries.set(o.bootstrap_attempt_id,e);return;
    }
    begin_operation(*e,LifecycleRoute::lookup,{{"ProtocolVersion",2},{"UserId",e->prepared.authority.original_c2.user_id},
        {"RecoveryId",o.recovery_id},{"OriginalAuthorityKey",o.original_authority_key},{"AuthorityRecord",o.current_authority_base64},
        {"CurrentRecoveryAuthority",recovery_authority(p,e->prepared)}});
    d.entries.set(o.bootstrap_attempt_id,e);
}

void accept_bootstrap(Ports &p,PeerKey peer,const Hello &packet) {
    auto *ledger=admission_ledger(p);
    if(!ledger || !ledger->lifecycle) return;
    auto &entries=ledger->lifecycle->entries;
    auto hash=gameshared::lifecycle_recovery_request_digest(packet,max_authority);
    if(!hash) return;
    auto previous=entries.get(packet.bootstrap_attempt_id);
    if(previous && previous->offer) return;
    if(!previous) {
        if(entries.size()>=static_cast<std::size_t>(p.config.max_zones)*p.config.max_placements) return;
        int count=0;std::set<std::string> zones;
        for(const auto &[id,e]:entries) {if(e->hello.zone_id==packet.zone_id) ++count;zones.insert(e->hello.zone_id);}
        if(count>=p.config.max_placements || (!count && zones.size()>=static_cast<std::size_t>(p.config.max_zones))) return;
    } else if(previous->hash==*hash && lifecycle_owner_current(p,previous->prepared)) return;
    auto prepared=verify_recovery_hello(p,peer,packet);
    if(!prepared) return;
    if(previous) {
        auto &old=previous->hello;
        if(packet.original_authority_key!=old.original_authority_key || packet.original_authority_sha256!=old.original_authority_sha256 ||
           prepared->current_bytes!=previous->prepared.current_bytes || prepared->previous_bytes!=previous->prepared.previous_bytes ||
           packet.recovery_lease_holder_id!=old.recovery_lease_holder_id || packet.recovery_lease_request_id!=old.recovery_lease_request_id ||
           packet.recovery_lease_fencing_token!=old.recovery_lease_fencing_token || prepared->expires<previous->prepared.expires ||
           (previous->prepared.zone->zone_id!=prepared->zone->zone_id || prepared->zone->zone_generation<previous->prepared.zone->zone_generation) ||
           (previous->hash!=*hash && (old.proof_revision==INT64_MAX || packet.proof_revision!=old.proof_revision+1 ||
             prepared->expires<=previous->prepared.expires || old.owner_binding_revision || packet.owner_binding_revision))) return;
    }
    auto entry=std::make_shared<BootstrapEntry>();
    entry->prepared=std::move(*prepared);entry->hello=packet;entry->hash=*hash;
    entry->reply=binding_reply(p,*entry);entry->next=p.clock.utc();
    entries.set(packet.bootstrap_attempt_id,entry);
}
std::string str(const Json &o,std::string_view k) {return std::string(o.at(k).as_string());}
std::int64_t num(const Json &o,std::string_view k) {return o.at(k).as_int64();}
bool empty_lookup(const Json &r) {
    auto empty=[&](std::string_view k){return r.at(k).is_null() || str(r,k).empty();};
    return empty("UserId") && empty("RecoveryId") && empty("OriginalAuthorityKey") && num(r,"SidecarGeneration")==0 &&
           empty("SidecarSha256") && r.at("CurrentOrdinaryConsumer").is_null();
}
void offer_reply(Ports &p,BootstrapEntry &e,LifecycleRecoveryOwnerBindingKind kind) {
    e.reply=binding_reply(p,e,kind);
    e.reply.recovery_id=e.offer->recovery_id;
    e.bound_revision=e.reply.owner_binding_revision;
    e.next=p.clock.utc();
    e.retry=0;
    e.send_reply=true;
    e.control_queued=false;
}
void start_completion_query(BootstrapEntry &e) {
    const auto &o=*e.offer;
    if(e.prepared.authority.phase!=ZoneLifecycleAuthorityPhase::confirmed) {e.terminal=true;return;}
    e.progress_retry=0;
    begin_operation(e,LifecycleRoute::completion_query,{{"ProtocolVersion",2},{"UserId",e.prepared.authority.original_c2.user_id},
        {"RecoveryId",o.recovery_id},{"OriginalAuthorityKey",o.original_authority_key},{"OriginalAuthoritySha256",o.original_authority_sha256},
        {"ConfirmedGeneration",o.current_authority_generation},{"ConfirmedSha256",o.current_authority_sha256}});
}
void finish_consumer_superseded(BootstrapEntry &entry, std::string_view operation) {
    entry.terminal = true;
    entry.consumer_superseded = true;
    std::clog << "[INFO] Lifecycle recovery " << operation << " ended: ConsumerSuperseded\n";
}
void finish_lookup(Ports &p,BootstrapEntry &e,const LifecycleHttpReply &reply) {
    const auto &o=*e.offer;
    const auto &s=e.prepared.authority.original_c2;
    if(reply.outcome=="Ok") {
        if(!valid_lifecycle_lookup_response(e.request,reply.data)) throw std::invalid_argument("Invalid current consumer");
        auto c=reply.data.at("CurrentOrdinaryConsumer").as_object();
        if(o.gateway_instance_id!=p.config.gateway_id || o.routing_owner_fencing_token!=e.prepared.owner_fence) {
            offer_reply(p,e,LifecycleRecoveryOwnerBindingKind::pre_claim_rebind);
            e.reply.has_current_ordinary_consumer=true;
            e.reply.current_consumer_session_epoch=num(c,"SessionEpoch");
            e.reply.current_consumer_auth_session_id=str(c,"AuthSessionId");
            e.reply.current_consumer_epoch=num(c,"ConsumerEpoch");
            e.reply.current_consumer_claim_id=str(c,"ConsumerClaimId");
            e.reply.current_consumer_gateway_instance_id=str(c,"GatewayInstanceId");
            e.reply.current_consumer_routing_owner_fencing_token=num(c,"RoutingOwnerFencingToken");
            e.authorized=std::move(c);
        } else {
            begin_operation(e,LifecycleRoute::create,{{"ProtocolVersion",2},{"UserId",s.user_id},
                {"OriginalAuthorityKey",o.original_authority_key},{"AuthorityRecord",o.current_authority_base64},
                {"CurrentOrdinaryConsumerExpected",std::move(c)},{"CurrentRecoveryAuthority",recovery_authority(p,e.prepared)}});
        }
        return;
    }
    if(!empty_lookup(reply.data)) throw std::invalid_argument("Invalid lookup failure");
    if(reply.outcome=="ClaimExists") {
        if(o.owner_binding_revision==INT64_MAX && (o.gateway_instance_id!=p.config.gateway_id || o.routing_owner_fencing_token!=e.prepared.owner_fence)) {
            e.terminal=true;return;
        }
        begin_operation(e,LifecycleRoute::takeover,{{"ProtocolVersion",2},{"UserId",s.user_id},{"RecoveryId",o.recovery_id},
            {"OriginalAuthorityKey",o.original_authority_key},{"OldAuthorityRecord",o.current_authority_base64},
            {"NewAuthorityRecord",o.current_authority_base64},{"NewRecoveryAuthority",recovery_authority(p,e.prepared)}});
    } else if(reply.outcome=="RecoveryAlreadyCompleted" && e.prepared.authority.phase==ZoneLifecycleAuthorityPhase::confirmed) {
        start_completion_query(e);
    } else if(reply.outcome=="ConsumerSuperseded") {
        finish_consumer_superseded(e, "lookup");
    } else {
        e.terminal=true;
    }
}
void retry_operation(Ports &p,BootstrapEntry &e) {
    e.operation.emplace(e.route,e.request,outbox_proof(*e.offer),
        e.switch_destination ? std::optional{outbox_proof(e.switch_destination->hello)} : std::nullopt);
    e.progress_due=p.clock.utc()+std::chrono::milliseconds(std::min(2000u,100u<<std::min(e.progress_retry,5u)));
    e.progress_retry=std::min(e.progress_retry+1,5u);
}
}
bool lifecycle_claim_matches_record(const Json &claim,const Record &record,std::string_view bytes) {
    const auto &s=record.original_c2;
    auto authority=str(claim,"Authority");
    return str(claim,"UserId")==s.user_id && str(claim,"RecoveryId")==record.correlations.recovery_id &&
        str(claim,"OriginalAuthorityKey")==lifecycle_original_authority_key(s) && str(claim,"OriginalAuthoritySha256")==lifecycle_original_authority_hash(s) &&
        num(claim,"SidecarGeneration")==record.generation && str(claim,"SidecarSha256")==saved_event_sha256(bytes) &&
        str(claim,"MainPhase")==lifecycle_wire_name(record.phase) && str(claim,"PermitPhase")==lifecycle_wire_name(record.permit_phase) &&
        str(claim,"RecoveryRole")==lifecycle_wire_name(record.role) && str(claim,"OperationIntent")==lifecycle_wire_name(record.operation_intent) &&
        str(claim,"RecoveryAction")==lifecycle_wire_name(record.recovery_action) &&
        str(claim,"CorrelationId")==lifecycle_correlation_id(record) &&
        authority.size()==43 && authority.find_first_not_of("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_")==std::string::npos;
}
namespace {
template<class Packet> Json wire_claim(const Packet &o) {
    return {{"UserId",o.claim_user_id},{"RecoveryId",o.claim_recovery_id},{"OriginalAuthorityKey",o.claim_original_authority_key},
        {"OriginalAuthoritySha256",o.claim_original_authority_sha256},{"GatewayInstanceId",o.claim_gateway_instance_id},
        {"RoutingOwnerFencingToken",o.claim_routing_owner_fencing_token},{"RecoveryEpoch",o.claim_recovery_epoch},{"ClaimVersion",o.claim_version},
        {"SidecarGeneration",o.claim_sidecar_generation},{"SidecarSha256",o.claim_sidecar_sha256},{"MainPhase",o.claim_main_phase},
        {"PermitPhase",o.claim_permit_phase},{"RecoveryRole",o.claim_recovery_role},{"OperationIntent",o.claim_operation_intent},
        {"RecoveryAction",o.claim_recovery_action},{"CorrelationId",o.claim_correlation_id},{"Authority",o.claim_authority}};
}
template<class Packet> Offer bound_offer(const Packet &p) {
    Offer o;
    o.current_authority_base64=p.current_authority_base64;
    o.previous_authority_base64=p.previous_authority_base64;
    o.original_authority_key=p.original_authority_key;
    o.original_authority_sha256=p.original_authority_sha256;
    o.zone_id=p.zone_id;
    o.zone_name=p.zone_name;
    o.zone_generation=p.zone_generation;
    o.recovery_lease_holder_id=p.recovery_lease_holder_id;
    o.recovery_lease_request_id=p.recovery_lease_request_id;
    o.recovery_lease_zone_id=p.recovery_lease_zone_id;
    o.recovery_lease_runtime_generation=p.recovery_lease_runtime_generation;
    o.recovery_lease_user_id=p.recovery_lease_user_id;
    o.recovery_lease_session_epoch=p.recovery_lease_session_epoch;
    o.recovery_lease_placement_id=p.recovery_lease_placement_id;
    o.recovery_lease_mode=p.recovery_lease_mode;
    o.recovery_lease_fencing_token=p.recovery_lease_fencing_token;
    o.recovery_lease_expires_unix_milliseconds=p.recovery_lease_expires_unix_milliseconds;
    o.current_authority_generation=p.current_authority_generation;
    o.current_authority_sha256=p.current_authority_sha256;
    o.has_previous_authority=p.has_previous_authority;
    o.previous_authority_generation=p.previous_authority_generation;
    o.previous_authority_sha256=p.previous_authority_sha256;
    o.outbox_zone_id=p.outbox_zone_id;
    o.outbox_runtime_generation=p.outbox_runtime_generation;
    o.outbox_user_id=p.outbox_user_id;
    o.outbox_session_epoch=p.outbox_session_epoch;
    o.outbox_placement_id=p.outbox_placement_id;
    o.outbox_seal_state=p.outbox_seal_state;
    o.outbox_last_issued_sequence=p.outbox_last_issued_sequence;
    o.outbox_last_acknowledged_sequence=p.outbox_last_acknowledged_sequence;
    o.outbox_final_sequence=p.outbox_final_sequence;
    o.protocol_version=p.protocol_version;
    o.bootstrap_attempt_id=p.bootstrap_attempt_id;
    o.proof_revision=p.proof_revision;
    o.owner_binding_revision=p.owner_binding_revision;
    o.recovery_id=p.recovery_id;o.gateway_instance_id=p.gateway_instance_id;o.routing_owner_fencing_token=p.routing_owner_fencing_token;
    o.zone_registration_reference=p.zone_registration_reference;o.zone_connection_attempt=p.zone_connection_attempt;
    o.gateway_host_generation=p.gateway_host_generation;return o;
}
bool claim_continues(const BootstrapEntry &e,const Offer &o,const Json &claim) {
    auto &s=*e.prepared.zone;
    return !e.terminal && e.claim && *e.claim==claim && e.bound_revision==o.owner_binding_revision &&
        e.hello.original_authority_key==o.original_authority_key && e.hello.original_authority_sha256==o.original_authority_sha256 &&
        s.zone_manager_id==o.zone_id && registration_guid(s)==o.zone_registration_reference &&
        s.connection_attempt==o.zone_connection_attempt && s.host_generation==o.gateway_host_generation;
}
template<class Ack> void queue_claim(BootstrapEntry &,const Json &,bool);
template<class Packet> void accept_claimed(Ports &p,PeerKey peer,const Packet &packet) {
    auto *ledger=admission_ledger(p);
    if(!ledger || !ledger->lifecycle || !ledger->outbox_leases) return;
    auto &d=*ledger->lifecycle;
    auto hash=gameshared::lifecycle_recovery_request_digest(packet,max_authority);
    if(!hash) return;
    auto previous=d.entries.get(packet.bootstrap_attempt_id);
    if(!previous && !can_add(p,d,packet.zone_id)) return;
    auto v=verify_evidence(p,peer,packet);
    if(!v) return;
    constexpr bool checkpoint=std::is_same_v<Packet,ZoneLifecycleRecoveryCheckpointRequest2Packet>;
    const auto &bytes=checkpoint?v->previous_bytes:v->current_bytes;
    const auto record=ZoneLifecycleAuthorityCodec::decode(bytes);
    const auto claim=wire_claim(packet);
    if(!record || !lifecycle_claim_matches_record(claim,*record,bytes) || packet.claim_recovery_id!=packet.recovery_id ||
       packet.claim_gateway_instance_id!=packet.gateway_instance_id || packet.claim_routing_owner_fencing_token!=packet.routing_owner_fencing_token) return;
    auto o=bound_offer(packet);
    if(previous && previous->terminal) {
        if constexpr(!checkpoint) {
            if(previous->completion_observed && previous->claim==claim && previous->hello.original_authority_key==o.original_authority_key &&
               previous->hello.original_authority_sha256==o.original_authority_sha256 && previous->hello.zone_id==o.zone_id &&
               o.gateway_instance_id==p.config.gateway_id && o.routing_owner_fencing_token==v->owner_fence) {
                if(previous->hash==*hash && previous->prepared.zone->peer==peer && lifecycle_owner_current(p,previous->prepared)) return;
                previous->hash=*hash;previous->prepared=std::move(*v);previous->offer=o;previous->hello=offer_echo(o);
                previous->send_claim={};previous->prior_claim=claim;previous->checkpoint=false;
                offer_reply(p,*previous,LifecycleRecoveryOwnerBindingKind::claimed_same_owner_rebind);
                queue_claim<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(*previous,claim,false);
            }
        }
        return;
    }
    if(previous && rebind_retained(p,*previous,o,*v,*hash)) return;
    if(previous && previous->prior_claim==claim && previous->checkpoint==checkpoint && refresh_success_ack(p,*previous,o,*v,*hash)) return;
    if(previous && !claim_continues(*previous,o,claim) && !(previous->prior_claim && *previous->prior_claim==claim && previous->checkpoint==checkpoint && refreshed_offer(*previous,o,*v))) return;
    auto e=std::make_shared<BootstrapEntry>();
    e->hash=*hash;e->offer=o;e->hello=offer_echo(o);e->prepared=std::move(*v);
    e->claim=claim;e->prior_claim=claim;e->bound_revision=o.owner_binding_revision;e->checkpoint=checkpoint;e->send_reply=false;
    bool owner_changed=o.gateway_instance_id!=p.config.gateway_id || o.routing_owner_fencing_token!=e->prepared.owner_fence;
    if(owner_changed && o.owner_binding_revision==INT64_MAX) {
        e->terminal=true;d.entries.set(o.bootstrap_attempt_id,e);return;
    }
    if(checkpoint && !owner_changed) {
        begin_operation(*e,LifecycleRoute::checkpoint,{{"ProtocolVersion",2},{"ExpectedClaim",claim},{"OldAuthorityRecord",o.previous_authority_base64},
            {"NewAuthorityRecord",o.current_authority_base64},{"CurrentRecoveryAuthority",recovery_authority(p,e->prepared)}});
    } else {
        begin_operation(*e,LifecycleRoute::takeover,{{"ProtocolVersion",2},{"UserId",packet.claim_user_id},{"RecoveryId",o.recovery_id},
            {"OriginalAuthorityKey",o.original_authority_key},{"OldAuthorityRecord",o.current_authority_base64},
            {"NewAuthorityRecord",o.current_authority_base64},{"NewRecoveryAuthority",recovery_authority(p,e->prepared)}});
    }
    d.entries.set(o.bootstrap_attempt_id,e);
}

template<class Ack> void queue_claim(BootstrapEntry &e,const Json &c,bool rotates) {
    const auto &o=*e.offer;
    Ack ack;
    ack.protocol_version=2;
    ack.bootstrap_attempt_id=o.bootstrap_attempt_id;
    ack.proof_revision=o.proof_revision;
    ack.request_sha256=e.hash;
    ack.request_owner_binding_revision=o.owner_binding_revision;
    if(rotates && o.owner_binding_revision==INT64_MAX) throw std::overflow_error("Owner binding revision");
    ack.owner_binding_revision=o.owner_binding_revision+static_cast<int>(rotates);
    if constexpr (!requires {ack.classification;}) e.bound_revision=ack.owner_binding_revision;
    if(e.prior_claim && !e.event && !requires {ack.classification;}) {
        ack.previous_recovery_epoch=num(*e.prior_claim,"RecoveryEpoch");
        ack.previous_claim_version=num(*e.prior_claim,"ClaimVersion");
        ack.previous_sidecar_generation=num(*e.prior_claim,"SidecarGeneration");
        ack.previous_sidecar_sha256=str(*e.prior_claim,"SidecarSha256");
    }
    ack.gateway_instance_id=str(c,"GatewayInstanceId");
    ack.routing_owner_fencing_token=num(c,"RoutingOwnerFencingToken");
    ack.zone_registration_reference=registration_guid(*e.prepared.zone);
    ack.zone_connection_attempt=e.prepared.zone->connection_attempt;
    ack.gateway_host_generation=e.prepared.zone->host_generation;
    ack.recovery_lease_holder_id=o.recovery_lease_holder_id;
    ack.recovery_lease_request_id=o.recovery_lease_request_id;
    ack.recovery_lease_zone_id=o.recovery_lease_zone_id;
    ack.recovery_lease_runtime_generation=o.recovery_lease_runtime_generation;
    ack.recovery_lease_user_id=o.recovery_lease_user_id;
    ack.recovery_lease_session_epoch=o.recovery_lease_session_epoch;
    ack.recovery_lease_placement_id=o.recovery_lease_placement_id;
    ack.recovery_lease_mode=o.recovery_lease_mode;
    ack.recovery_lease_fencing_token=o.recovery_lease_fencing_token;
    ack.recovery_lease_expires_unix_milliseconds=o.recovery_lease_expires_unix_milliseconds;
    ack.current_authority_generation=o.current_authority_generation;
    ack.current_authority_sha256=o.current_authority_sha256;
    ack.claim_user_id=str(c,"UserId");
    ack.claim_recovery_id=str(c,"RecoveryId");
    ack.claim_original_authority_key=str(c,"OriginalAuthorityKey");
    ack.claim_original_authority_sha256=str(c,"OriginalAuthoritySha256");
    ack.claim_gateway_instance_id=str(c,"GatewayInstanceId");
    ack.claim_routing_owner_fencing_token=num(c,"RoutingOwnerFencingToken");
    ack.claim_recovery_epoch=num(c,"RecoveryEpoch");
    ack.claim_version=num(c,"ClaimVersion");
    ack.claim_sidecar_generation=num(c,"SidecarGeneration");
    ack.claim_sidecar_sha256=str(c,"SidecarSha256");
    ack.claim_main_phase=str(c,"MainPhase");
    ack.claim_permit_phase=str(c,"PermitPhase");
    ack.claim_recovery_role=str(c,"RecoveryRole");
    ack.claim_operation_intent=str(c,"OperationIntent");
    ack.claim_recovery_action=str(c,"RecoveryAction");
    ack.claim_correlation_id=str(c,"CorrelationId");
    ack.claim_authority=str(c,"Authority");
    if constexpr (requires {ack.event_sequence;}) {
        ack.event_id=e.event->event_id;ack.event_sequence=e.event->event_sequence;
        ack.event_kind=e.event->kind==ZoneProgressEventKind::enemy_killed?"EnemyKilled":"ZoneVisited";
        ack.recorded=true;ack.outcome=e.event_outcome;ack.saved_bytes_sha256=e.event_hash;
    }
    if constexpr (requires {ack.classification;}) {
        ack.owner_binding_revision=e.bound_revision;
        ack.request_owner_binding_revision=e.bound_revision;
        ack.classification=e.classification;ack.retirement_id=e.retirement;
        ack.source_state=e.source_state;ack.source_final_sequence=e.final_sequence;
        if constexpr (requires {ack.permit_id;}) {
            auto &permit=*e.prepared.authority.latest_permit;
            ack.permit_id=permit.permit_id;ack.command_epoch=permit.command_epoch;ack.sequence=permit.sequence;
            ack.command_input_hash=permit.command_input_hash;ack.recorded_outcome=e.recorded_outcome;
        }
        e.send_command=[ack=std::move(ack)](Ports &p,PeerKey peer) mutable {
            auto z=p.state.zones.retain_by_peer(peer);if(!z) return false;
            ack.zone_registration_reference=registration_guid(*z);ack.zone_connection_attempt=z->connection_attempt;ack.gateway_host_generation=z->host_generation;
            return p.send_control(peer,ack);
        };
        e.command_due=minimum_utc;e.command_retry=0;
        return;
    }
    e.rebuild_claim=&queue_claim<Ack>;
    e.claim_rotated=rotates;
    e.send_claim=[ack=std::move(ack)](Ports &p,PeerKey peer) mutable {
            auto z=p.state.zones.retain_by_peer(peer);if(!z) return false;
            ack.zone_registration_reference=registration_guid(*z);ack.zone_connection_attempt=z->connection_attempt;ack.gateway_host_generation=z->host_generation;
            return p.send_control(peer,ack);
        };
    e.send_reply=true;
    e.control_queued=false;
    e.next=minimum_utc;e.retry=0;
}
void finish_claim(Ports &p,BootstrapEntry &e,const Json &r) {
    if(!str(r,"Message").empty() || !r.at("Completion").is_null()) throw std::invalid_argument("Invalid claim response");
    const auto &c=r.at("Claim").as_object();
    if(!lifecycle_claim_matches_record(c,e.prepared.authority,e.prepared.current_bytes) || str(c,"GatewayInstanceId")!=p.config.gateway_id ||
       num(c,"RoutingOwnerFencingToken")!=e.prepared.owner_fence) throw std::invalid_argument("Mismatched recovery claim");
    if(e.route==LifecycleRoute::create) {
        if(num(c,"RecoveryEpoch")!=1 || num(c,"ClaimVersion")!=1) throw std::invalid_argument("Invalid initial claim");
        queue_claim<ZoneLifecycleRecoveryCreateClaimAck2Packet>(e,c,false);
    } else if(e.prior_claim) {
        const auto &old=*e.prior_claim;
        const auto old_epoch=num(old,"RecoveryEpoch"),old_version=num(old,"ClaimVersion");
        const auto epoch=num(c,"RecoveryEpoch"),version=num(c,"ClaimVersion");
        bool rotated=e.offer->gateway_instance_id!=p.config.gateway_id || e.offer->routing_owner_fencing_token!=e.prepared.owner_fence;
        if(e.route==LifecycleRoute::checkpoint) {
            if(epoch!=old_epoch || old_version==INT64_MAX || version!=old_version+1) throw std::invalid_argument("Checkpoint version");
            queue_claim<ZoneLifecycleRecoveryCheckpointAck2Packet>(e,c,false);
        } else if(!rotated) {
            if(c!=old) throw std::invalid_argument("Conflicting retained claim");
            offer_reply(p,e,LifecycleRecoveryOwnerBindingKind::claimed_same_owner_rebind);
            e.reply.owner_binding_revision=e.offer->owner_binding_revision;e.bound_revision=e.reply.owner_binding_revision;
        } else {
            if(epoch<=old_epoch || version<=old_version) throw std::invalid_argument("Stale takeover");
            if(epoch==old_epoch+1 && version==old_version+1)
                queue_claim<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(e,c,true);
            else queue_claim<ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>(e,c,true);
        }
    } else {
        if(num(c,"RecoveryEpoch")<=0 || num(c,"ClaimVersion")<=0) throw std::invalid_argument("Invalid located claim");
        queue_claim<ZoneLifecycleRecoveryLocatedClaimAck2Packet>(e,c,e.offer->gateway_instance_id!=p.config.gateway_id ||
                                                                  e.offer->routing_owner_fencing_token!=e.prepared.owner_fence);
    }
    e.claim=c;
}

Json recovery_transport(const Ports &p,const BootstrapEntry &e) {
    const auto &s=*e.prepared.zone;
    const auto &o=*e.offer;
    return {{"GatewayInstanceId",p.config.gateway_id},{"RoutingOwnerFencingToken",e.prepared.owner_fence},
        {"ZoneRegistrationReference",registration_guid(s)},{"ZoneConnectionAttempt",s.connection_attempt},
        {"ZoneId",s.zone_manager_id},{"ZoneName",s.zone_name},{"ZoneGeneration",s.zone_generation},{"GatewayHostGeneration",s.host_generation},
        {"RecoveryLeaseHolderId",o.recovery_lease_holder_id},{"RecoveryLeaseRequestId",o.recovery_lease_request_id},
        {"RecoveryLeaseZoneId",o.recovery_lease_zone_id},{"RecoveryLeaseRuntimeGeneration",o.recovery_lease_runtime_generation},
        {"RecoveryLeaseUserId",o.recovery_lease_user_id},{"RecoveryLeaseSessionEpoch",o.recovery_lease_session_epoch},
        {"RecoveryLeasePlacementId",o.recovery_lease_placement_id},{"RecoveryLeaseMode",o.recovery_lease_mode},
        {"RecoveryLeaseFencingToken",o.recovery_lease_fencing_token},{"RecoveryLeaseExpiresUnixMilliseconds",o.recovery_lease_expires_unix_milliseconds},
        {"CurrentPeerValidated",true},{"CurrentZoneRegistrationValidated",true},{"CurrentRecoveryLeaseValidated",true}};
}
void accept_recovered_event(Ports &p,PeerKey peer,const ZoneLifecycleRecoveredEventOffer2Packet &pkt) {
    auto l=admission_ledger(p);
    if(!l || !l->lifecycle || !l->outbox_leases) return;
    auto &entries=l->lifecycle->entries;
    auto hash=lifecycle_recovery_request_digest(pkt,max_authority);
    if(!hash) return;
    auto v=verify_evidence(p,peer,pkt);
    if(!v) return;
    auto o=bound_offer(pkt);
    auto c=wire_claim(pkt);
    if(!lifecycle_claim_matches_record(c,v->authority,v->current_bytes) || pkt.claim_gateway_instance_id!=o.gateway_instance_id ||
       pkt.claim_routing_owner_fencing_token!=o.routing_owner_fencing_token) return;
    auto prior=entries.get(pkt.bootstrap_attempt_id);
    if(!prior || prior->terminal || prior->hash==*hash || !claim_continues(*prior,o,c)) return;
    const auto &r=v->authority;
    const auto &s=r.original_c2;
    auto view=std::string_view(reinterpret_cast<const char*>(pkt.saved_event_bytes.data()),pkt.saved_event_bytes.size());
    auto event=decode_zone_progress_event(view);
    if(!event || r.phase!=ZoneLifecycleAuthorityPhase::draining || r.outbox.seal_state==ZoneLifecycleOutboxSealState::never_opened ||
       pkt.event_sequence<=r.outbox.last_acknowledged_sequence || pkt.event_sequence>r.outbox.last_issued_sequence ||
       event->event_sequence!=pkt.event_sequence || event->event_id!=pkt.event_id || event->user_id!=s.user_id ||
       event->session_epoch!=s.session_epoch || event->placement_id!=s.placement_id || event->zone_id!=s.zone_id) return;
    auto e=std::make_shared<BootstrapEntry>();
    e->prepared=std::move(*v);e->hash=*hash;e->offer=o;e->hello=offer_echo(o);e->claim=c;
    e->bound_revision=o.owner_binding_revision;e->event=std::move(event);e->event_hash=saved_event_sha256(view).value();e->send_reply=false;
    begin_operation(*e,LifecycleRoute::event_lease,{{"ProtocolVersion",2},{"ExpectedClaim",c},{"CurrentAuthorityRecord",o.current_authority_base64},
        {"CurrentRecoveryAuthority",recovery_authority(p,e->prepared)},{"CurrentTransport",recovery_transport(p,*e)},{"SavedEventBytes",common::base64_encode(view)}});
    entries.set(o.bootstrap_attempt_id,e);
}
void finish_event(Ports &p,BootstrapEntry &e,const LifecycleHttpReply &reply) {
    const auto &r=reply.data;
    const auto &event=*e.event;
    if(e.route==LifecycleRoute::event_lease) {
        if(reply.outcome!="LeaseIssued" || str(r,"EventId")!=event.event_id || !r.at("Lease").is_object() ||
           num(r.at("Lease").as_object(),"EventSequence")!=event.event_sequence) {e.terminal=true;return;}
        auto request=e.request;request["Lease"]=r.at("Lease");e.progress_retry=0;
        begin_operation(e,LifecycleRoute::event_submit,std::move(request));return;
    }
    if(reply.outcome=="InvalidLease") {
        auto request=e.request;request.erase("Lease");e.progress_retry=0;
        begin_operation(e,LifecycleRoute::event_lease,std::move(request));return;
    }
    if(reply.outcome=="OutboxBackpressure") {retry_operation(p,e);return;}
    if(!r.at("Recorded").as_bool() || str(r,"EventId")!=event.event_id || str(r,"SavedBytesSha256")!=e.event_hash) {
        e.terminal=true;return;
    }
    e.event_outcome=reply.outcome;e.progress_retry=0;
    queue_claim<ZoneLifecycleRecoveredEventAck2Packet>(e,*e.claim,false);
}

void start_follow_up(Ports &p,BootstrapEntry &e) {
    const auto &r=e.prepared.authority;
    if(r.role!=ZoneLifecycleAuthorityRole::main) return;
    Json request{{"ProtocolVersion",2},{"ExpectedClaim",*e.claim},{"CurrentAuthorityRecord",e.offer->current_authority_base64},
        {"CurrentRecoveryAuthority",recovery_authority(p,e.prepared)}};
    if(r.phase==ZoneLifecycleAuthorityPhase::confirmed && !r.correlations.recovery_id.empty()) {
        request.erase("CurrentAuthorityRecord");request["ConfirmedAuthorityRecord"]=e.offer->current_authority_base64;
        request["NoUnresolvedZoneObligationValidated"]=true;
        begin_operation(e,LifecycleRoute::complete,std::move(request));return;
    }
    if((r.phase==ZoneLifecycleAuthorityPhase::drain_intent || r.phase==ZoneLifecycleAuthorityPhase::draining) &&
       (r.permit_phase==ZoneLifecyclePermitPhase::grant_intent || r.permit_phase==ZoneLifecyclePermitPhase::granted) &&
       r.latest_permit && !r.correlations.recovery_id.empty()) {
        request["CurrentTransport"]=recovery_transport(p,e);
        begin_operation(e,LifecycleRoute::gather_lease,std::move(request));return;
    }
    if((r.phase==ZoneLifecycleAuthorityPhase::active && r.operation_intent==ZoneLifecycleOperationIntent::none &&
       (r.recovery_action==ZoneLifecycleRecoveryAction::none || r.recovery_action==ZoneLifecycleRecoveryAction::recovered_active_for_drain)) ||
       (r.phase==ZoneLifecycleAuthorityPhase::lifecycle_intent && r.operation_intent!=ZoneLifecycleOperationIntent::none))
        begin_operation(e,LifecycleRoute::inspect,std::move(request));
}
// GatewayLifecycleRecoveryBootstrapCoordinator.CompleteLifecycleProgress. The HTTP
// client already validated the typed response against the complete frozen request.
void finish_lifecycle(BootstrapEntry &e,const Json &r) {
    using Intent=ZoneLifecycleOperationIntent;
    using Phase=ZoneLifecycleAuthorityPhase;
    const auto &record=e.prepared.authority;
    const auto classification=str(r,"Classification");
    const bool inspect=e.route==LifecycleRoute::inspect;
    e.progress_retry=0;
    if(inspect && classification=="Active" && record.phase==Phase::active && record.operation_intent==Intent::none) {
        if(e.retirement.empty()) e.retirement=record.correlations.retirement_id.empty()?common::make_guid().value():record.correlations.retirement_id;
    } else {
        if(inspect) {
            if(classification=="PendingClose" && record.operation_intent==Intent::close) {
                begin_operation(e,LifecycleRoute::advance_close,e.request);return;
            }
            if(classification=="PendingSwitch" && record.operation_intent==Intent::switch_) {
                begin_operation(e,LifecycleRoute::advance_switch,e.request);return;
            }
            if(classification=="PendingPreparedCancel" && record.operation_intent==Intent::cancel_prepared) {
                begin_operation(e,LifecycleRoute::prepared_cancel,e.request);return;
            }
        }
        const bool recorded=(classification=="RecordedClose" && record.operation_intent==Intent::close) ||
            (classification=="RecordedSwitchHistorical" && record.operation_intent==Intent::switch_) ||
            (classification=="RecordedPreparedCancel" && record.operation_intent==Intent::cancel_prepared);
        if(!recorded || record.phase!=Phase::lifecycle_intent) {e.terminal=true;return;}
        e.retirement=record.correlations.retirement_id;
    }
    e.classification=classification;
    e.source_state=r.at("SourceState").is_null() ? std::string{} : str(r,"SourceState");
    e.final_sequence=r.at("SourceFinalSequence").is_null() ? -1 : num(r,"SourceFinalSequence");
    if(classification=="Active") queue_claim<ZoneLifecycleRecoveryCloseBegin2Packet>(e,*e.claim,false);
    else queue_claim<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(e,*e.claim,false);
}
void finish_gather(BootstrapEntry &e,const LifecycleHttpReply &response) {
    auto &r=response.data;
    const auto &g=*e.prepared.authority.latest_permit;
    if(response.outcome=="InvalidLease" && e.route==LifecycleRoute::gather_query) {
        e.progress_retry=0;
        auto body=e.request;body.erase("Lease");begin_operation(e,LifecycleRoute::gather_lease,std::move(body));return;
    }
    if(e.route==LifecycleRoute::gather_lease && response.outcome=="LeaseIssued") {
        auto lease=r.at("Lease").as_object();
        if(str(lease,"PermitId")!=g.permit_id) {e.terminal=true;return;}
        e.progress_retry=0;
        auto body=e.request;body["Lease"]=std::move(lease);begin_operation(e,LifecycleRoute::gather_query,std::move(body));return;
    }
    if(e.route==LifecycleRoute::gather_query && (response.outcome=="Recorded" || response.outcome=="NotRecorded") &&
       str(r,"PermitId")==g.permit_id && num(r,"CommandEpoch")==g.command_epoch &&
       num(r,"Sequence")==g.sequence && str(r,"CommandInputHash")==g.command_input_hash) {
        e.progress_retry=0;
        e.recorded_outcome=response.outcome=="Recorded" ? str(r,"RecordedOutcome") : std::string{};
        e.classification="RecoveredGather";e.retirement.clear();e.source_state=response.outcome;e.final_sequence=-1;
        queue_claim<ZoneLifecycleRecoveredGatherResult2Packet>(e,*e.claim,false);
        return;
    }
    e.terminal=true;
}

bool can_deliver_queried_completion(const Ports &p,const BootstrapEntry &e) {
    // A completion receipt cannot rotate a claim or establish a new Zone binding.
    if(e.claim) {
        return str(*e.claim,"GatewayInstanceId")==p.config.gateway_id &&
            num(*e.claim,"RoutingOwnerFencingToken")==e.prepared.owner_fence &&
            lifecycle_claim_matches_record(*e.claim,e.prepared.authority,e.prepared.current_bytes);
    }
    const auto &zone=*e.prepared.zone;
    return frozen_binding(*e.offer)==std::tuple{p.config.gateway_id,e.prepared.owner_fence,
        registration_guid(zone),zone.connection_attempt,zone.host_generation};
}
void advance_operation(Ports &p,AdmissionLedger &ledger,BootstrapEntry &e) {
    if(e.terminal || p.clock.utc()<e.progress_due) return;
    if(e.awaiting_switch_destination) {
        e.progress_due=p.clock.utc()+std::chrono::milliseconds(250);
        if(!lifecycle_owner_current(p,e.prepared)) return;
        for(const auto &[id,entry]:ledger.lifecycle->entries) {
            if(((!entry->offer || entry->terminal) && entry->prepared.authority.role!=ZoneLifecycleAuthorityRole::transfer_prepared) ||
               entry->prepared.owner_fence!=e.prepared.owner_fence ||
               entry->prepared.authority.original_c2.user_id!=e.prepared.authority.original_c2.user_id ||
               !gameshared::is_recovering_switch_destination(e.prepared.authority,entry->prepared.authority) ||
               !lifecycle_owner_current(p,entry->prepared)) continue;
            e.switch_destination=entry;
            e.request["SwitchDestinationAuthorityRecord"]=entry->hello.current_authority_base64;
            e.operation.emplace(e.route,e.request,outbox_proof(*e.offer),outbox_proof(entry->hello));
            e.awaiting_switch_destination=false;
            break;
        }
    }
    if(!e.operation) return;
    if(auto dest=e.switch_destination; dest && (ledger.lifecycle->entries.get(dest->hello.bootstrap_attempt_id)!=dest ||
        !lifecycle_owner_current(p,dest->prepared))) {
        // The destination may have renewed its lease or already advanced after
        // a lost HTTP reply. Retry the original completion with fresh evidence.
        e.request.erase("SwitchDestinationAuthorityRecord");
        e.switch_destination.reset();
        retry_operation(p,e);
        return;
    }
    auto result=e.operation->advance(p.clock.utc(),[&]{return lifecycle_owner_current(p,e.prepared) &&
        (!e.switch_destination || lifecycle_owner_current(p,e.switch_destination->prepared));},
        [&](const auto &proof){return ledger.lifecycle->validate ? ledger.lifecycle->validate(proof) : ledger.outbox_leases->validate(proof);},
        [&](auto route,const Json &request){return ledger.lifecycle->submit(route,request);});
    if(!result) return;
    e.operation.reset();
    if(result->outcome=="InvalidLease" && e.route!=LifecycleRoute::event_submit && e.route!=LifecycleRoute::event_lease &&
       e.route!=LifecycleRoute::gather_query && e.route!=LifecycleRoute::gather_lease) {
        if(e.offer->proof_revision==INT64_MAX) e.terminal=true;
        else e.awaiting_proof_refresh=true;
        return;
    }
    if(result->outcome=="Busy" || result->outcome=="Unavailable") {retry_operation(p,e);return;}
    try {
        const bool confirmed=e.prepared.authority.phase==ZoneLifecycleAuthorityPhase::confirmed &&
            !e.prepared.authority.correlations.recovery_id.empty();
        if(e.route==LifecycleRoute::complete && result->outcome=="PlacementStillOpen" &&
           e.prepared.authority.operation_intent==ZoneLifecycleOperationIntent::switch_ && e.prepared.authority.handoff) {
            e.awaiting_switch_destination=true;
            e.switch_destination.reset();
            e.request.erase("SwitchDestinationAuthorityRecord");
            e.progress_due=p.clock.utc()+std::chrono::milliseconds(500);
            return;
        }
        if(e.route==LifecycleRoute::takeover && result->outcome=="TerminalOnly" && confirmed) {
            const auto &o=*e.offer;
            e.progress_retry=0;
            begin_operation(e,LifecycleRoute::terminal_takeover,{{"ProtocolVersion",2},{"UserId",e.prepared.authority.original_c2.user_id},
                {"RecoveryId",o.recovery_id},{"OriginalAuthorityKey",o.original_authority_key},
                {"ConfirmedAuthorityRecord",o.current_authority_base64},{"NewRecoveryAuthority",recovery_authority(p,e.prepared)}});
            return;
        }
        if((e.route==LifecycleRoute::complete && (result->outcome=="RecoveryNotFound" || result->outcome=="CompletionConflict")) ||
           ((e.route==LifecycleRoute::takeover || e.route==LifecycleRoute::terminal_takeover) &&
            confirmed && (result->outcome=="RecoveryNotFound" || result->outcome=="RecoveryConflict"))) {
            start_completion_query(e);return;
        }
        if(e.route==LifecycleRoute::takeover && e.checkpoint && !e.tried_previous && result->outcome=="StaleClaim") {
            auto request=e.request;request["OldAuthorityRecord"]=e.offer->previous_authority_base64;e.tried_previous=true;
            begin_operation(e,e.route,std::move(request));return;
        }
        if(e.route==LifecycleRoute::lookup) {e.progress_retry=0;finish_lookup(p,e,*result);return;}
        if(e.route==LifecycleRoute::create && result->outcome=="ConsumerSuperseded") {
            finish_consumer_superseded(e, "create");
            return;
        }
        if(e.route==LifecycleRoute::gather_query || e.route==LifecycleRoute::gather_lease) {finish_gather(e,*result);return;}
        if(e.route==LifecycleRoute::inspect || e.route==LifecycleRoute::advance_close || e.route==LifecycleRoute::advance_switch || e.route==LifecycleRoute::prepared_cancel) {
            if(result->outcome=="Ok") finish_lifecycle(e,result->data);else e.terminal=true;
            return;
        }
        if(e.route==LifecycleRoute::event_lease || e.route==LifecycleRoute::event_submit) {finish_event(p,e,*result);return;}
        if ((e.route==LifecycleRoute::create || e.route==LifecycleRoute::checkpoint || e.route==LifecycleRoute::takeover ||
             e.route==LifecycleRoute::terminal_takeover) && result->outcome=="Ok") {
            finish_claim(p,e,result->data);start_follow_up(p,e);return;
        }
        if((e.route==LifecycleRoute::complete || e.route==LifecycleRoute::completion_query) && result->outcome=="Completed") {
            const auto &r=result->data;
            const auto &c=r.at("Completion").as_object();
            const auto &o=*e.offer;
            if(!str(r,"Message").empty() || !r.at("Claim").is_null() || str(c,"Outcome")!="Completed" ||
               str(c,"UserId")!=e.prepared.authority.original_c2.user_id || str(c,"RecoveryId")!=o.recovery_id ||
               str(c,"OriginalAuthorityKey")!=o.original_authority_key || str(c,"OriginalAuthoritySha256")!=o.original_authority_sha256 ||
               num(c,"ConfirmedGeneration")!=o.current_authority_generation || str(c,"ConfirmedSha256")!=o.current_authority_sha256)
                throw std::invalid_argument("Invalid completion");
            if(e.route==LifecycleRoute::completion_query && !can_deliver_queried_completion(p,e)) {
                e.terminal=true;
                return;
            }
            e.switch_destination.reset();
            e.completion_observed=true;
            e.completed_initial_close=CompletedInitialClose::from_verified(e.prepared,o.original_authority_sha256);
            if(e.claim) {
                if(!e.send_reply && e.prior_claim && !e.checkpoint && e.offer->gateway_instance_id==p.config.gateway_id &&
                   e.offer->routing_owner_fencing_token==e.prepared.owner_fence)
                    offer_reply(p,e,LifecycleRecoveryOwnerBindingKind::claimed_same_owner_rebind);
                e.classification="Completed";e.source_state="Completed";e.retirement=e.prepared.authority.correlations.retirement_id;
                e.final_sequence=e.prepared.authority.outbox.final_sequence;
                queue_claim<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(e,*e.claim,false);
            } else offer_reply(p,e,LifecycleRecoveryOwnerBindingKind::recovery_completed);
        }
        e.terminal=true;
    } catch(const std::invalid_argument &) {e.terminal=true;}
    catch(const std::overflow_error &) {e.terminal=true;}
    catch(const std::exception &) {retry_operation(p,e);}
}

void send_bootstrap(Ports &p) {
    auto l=admission_ledger(p);
    if(!l || !l->lifecycle) return;
    auto &d=*l->lifecycle;
    std::vector<std::shared_ptr<BootstrapEntry>> snapshot;
    for(const auto &[id,e]:d.entries) snapshot.push_back(e);
    for (const auto &entry : snapshot) advance_operation(p,*l,*entry);
    std::ranges::sort(snapshot,{},[](const auto &entry){return entry->hello.bootstrap_attempt_id;});
    for(std::size_t n=0;n<snapshot.size();++n) {
        auto index=(d.cursor+n)%snapshot.size();
        auto e=snapshot[index];
        if(!e->send_reply || p.clock.utc()<e->next || !lifecycle_owner_current(p,e->prepared)) continue;
        d.cursor=(index+1)%snapshot.size();
        const auto peer=e->prepared.zone->peer;
        try {
            const auto depth=lifecycle_owner_current(p,e->prepared) && is_current_zone_registration(p,*e->prepared.zone)
                ? p.reliable_queue(peer,1,true) : std::nullopt;
            if(depth && *depth<gameshared::lifecycle_control_queue_limit) {
                if(e->send_claim) e->control_queued |= e->send_claim(p,peer);
                else e->control_queued |= p.send_control(peer,e->reply);
            }
        } catch(const std::exception &) {}
        if(!lifecycle_owner_current(p,e->prepared)) return;
        if(e->completion_observed && !e->claim && e->retry>=5) {e->send_reply=false;return;}
        e->next=p.clock.utc()+std::chrono::milliseconds(std::min(2000u,100u<<std::min(5u,e->retry)));
        e->retry=std::min(5u,e->retry+1);
        return;
    }
    for(std::size_t n=0;n<snapshot.size();++n) {
        auto e=snapshot[(d.cursor+n)%snapshot.size()];
        if(!e->send_command || (e->send_reply && !e->control_queued) || p.clock.utc()<e->command_due ||
           !lifecycle_owner_current(p,e->prepared)) continue;
        const auto peer=e->prepared.zone->peer;
        try {
            auto depth=lifecycle_owner_current(p,e->prepared) && is_current_zone_registration(p,*e->prepared.zone)
                ? p.reliable_queue(peer,1,true) : std::nullopt;
            if(depth && *depth<gameshared::lifecycle_control_queue_limit) e->send_command(p,peer);
        } catch(const std::exception &) {}
        if(!lifecycle_owner_current(p,e->prepared)) return;
        if(e->completion_observed && e->command_retry>=5) e->send_command={};
        else {
            e->command_due=p.clock.utc()+std::chrono::milliseconds(std::min(2000u,100u<<std::min(e->command_retry,5u)));
            e->command_retry=std::min(e->command_retry+1,5u);
        }
        return;
    }
}
}
std::optional<CompletedInitialClose> CompletedInitialClose::from_verified(const LifecyclePrepared &verified, std::string hash) {
    const auto &record = verified.authority;
    const auto &old = record.original_c2;
    if (!verified.zone || old.admission_purpose != "Initial" || !old.transfer_id.empty() ||
        verified.zone->zone_generation <= old.zone_generation || verified.owner_fence != old.routing_owner_fencing_token ||
        record.role != ZoneLifecycleAuthorityRole::main || record.phase != ZoneLifecycleAuthorityPhase::confirmed ||
        record.operation_intent != ZoneLifecycleOperationIntent::close || record.permit_phase != ZoneLifecyclePermitPhase::none ||
        record.latest_permit || record.handoff || record.correlations.has_transfer() || !record.receipt ||
        record.receipt->reason != ZoneLifecycleReceiptReason::close)
        return std::nullopt;
    return CompletedInitialClose{std::move(hash), verified.zone, verified.zone->zone_generation};
}

bool CompletedInitialClose::matches(std::string_view hash, const ZoneConnection &current) const {
    return original_authority_sha256 == hash && registration.get() == &current &&
        recovery_zone_generation == current.zone_generation;
}

bool has_completed_initial_close(Ports &p, const ActiveAdmissionSnapshot &old, const ZoneConnection &current) {
    auto ledger = admission_ledger(p);
    if (!ledger || !ledger->lifecycle)
        return false;
    gameshared::ZoneTransferAdmissionTuple source{};
    source.protocol_version = gameshared::zone_control_protocol_version;
    transfer_wire::fields(source) = transfer_wire::fields(old);
    auto hash = gameshared::lifecycle_original_authority_hash(source);
    if (!hash)
        return false;
    for (const auto &[id, entry] : ledger->lifecycle->entries) {
        if (entry->completed_initial_close && entry->completed_initial_close->matches(*hash, current))
            return true;
    }
    return false;
}

void register_lifecycle_recovery(Ports &p,LifecycleProgressSubmit submit,LifecycleOperation::Validate validate) {
    p.on(Start::lifecycle_recovery,[&p,submit=std::move(submit),validate=std::move(validate)]{if(auto l=admission_ledger(p)) l->lifecycle=std::make_shared<LifecycleLedger>(p,submit,validate);});
    p.on(Stop::lifecycle_recovery,[&p]{if(auto l=admission_ledger(p)) l->lifecycle.reset();});
    p.on(Start::packets,[&p] {
        for(auto side:{SocketSide::client,SocketSide::zone}) {
            p.subscribe<ZoneLifecycleClaimRecoveryOffer2Packet>(side,1,[&p](auto src,const auto &packet){
                try {accept_claimed(p,src.peer,packet);} catch(const std::exception &) {}
            });
            p.subscribe<ZoneLifecycleRecoveryCheckpointRequest2Packet>(side,1,[&p](auto src,const auto &packet){
                try {accept_claimed(p,src.peer,packet);} catch(const std::exception &) {}
            });
            p.subscribe<Offer>(side,1,[&p](auto src,const auto &packet) {
                try {accept_offer(p,src.peer,packet);} catch(const std::exception &) {}
            });
            p.subscribe<ZoneLifecycleRecoveredEventOffer2Packet>(side,1,[&p](auto src,const auto &packet){
                try {accept_recovered_event(p,src.peer,packet);} catch(const std::exception &) {}
            });
            p.subscribe<Hello>(side,1,[&p](auto src,const auto &packet){
                try {accept_bootstrap(p,src.peer,packet);} catch(const std::exception &) {}
            });
        }
    });
    p.on(Stage::lifecycle_recovery, [&p] {
        auto *ledger = admission_ledger(p);
        if (!ledger || !ledger->lifecycle) return;
        const auto now = p.clock.utc();
        if (p.topology && now >= ledger->next_lifecycle_connect) {
            ledger->next_lifecycle_connect = now + std::chrono::seconds(2);
            for (const auto &row : snapshot_global(p, now)) {
                ensure_recovery_connection(p, row.zone.zone_manager_id, row.zone_name,
                                           {row.ip, static_cast<std::uint16_t>(row.port)});
            }
        }
        send_bootstrap(p);
    });
}
}
