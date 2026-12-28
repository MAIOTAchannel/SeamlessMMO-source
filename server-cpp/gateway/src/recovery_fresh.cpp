#include <seamless/gateway/ports.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/fresh_retirement.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <tuple>

namespace seamless::gateway {
using namespace netpacket::packets;
struct FreshDrain {
    using Phase=FreshDrainPhase;
    Phase phase{Phase::awaiting_ready};
    ActiveAdmissionSnapshot source;
    ReplacementAuthority authority;
    FreshAuthIncoming incoming;
    std::string id, receipt;
    std::int64_t sequence{-1};
    std::optional<RemotePlacementAttempt> close;
    std::shared_ptr<RetiredPlacementProof> proof;
    bool event_retired{}, confirm_pending{}, applied{};
    std::shared_ptr<GatewaySession> queued;
    std::chrono::steady_clock::time_point next;
    unsigned retry{};
};
struct FreshDrains {
    OrderedIndex<std::string,std::shared_ptr<FreshDrain>> users;
};
namespace {
using Phase=FreshDrain::Phase;
using Entry=std::shared_ptr<FreshDrain>;
FreshDrains *drains(Ports &p) {
    auto *ledger=admission_ledger(p);
    return ledger ? ledger->fresh.get() : nullptr;
}
Entry find(Ports &p,std::string_view user) {
    auto *d=drains(p);
    return d ? d->users.get(user) : nullptr;
}
template<class T> auto source_tuple(T &v) {
    return std::tie(v.session_id,v.user_id,v.auth_session_id,v.session_epoch,v.consumer_epoch,v.consumer_claim_id,
        v.gateway_instance_id,v.routing_owner_fencing_token,v.placement_id,v.zone_id,v.zone_name,v.zone_generation,
        v.admission_attempt_id,v.admission_purpose,v.transfer_id);
}
template<class T> T control(const FreshDrain &e) {
    T packet;
    packet.protocol_version=2;
    source_tuple(packet)=source_tuple(e.source);
    packet.retirement_id=e.id;
    if constexpr(requires { packet.retirement_reason; }) {
        packet.retirement_reason="Close";
        packet.final_event_sequence=e.sequence;
    }
    if constexpr(requires { packet.receipt_id; }) packet.receipt_id=e.receipt;
    return packet;
}
bool current(Ports &p,const ReplacementAuthority &a) {
    auto zone=p.state.zones.find_by_manager(a.zone_manager_id);
    return zone && zone->zone_name==a.zone_name && zone->zone_generation==a.zone_generation &&
           zone->peer==a.peer && is_current_zone_registration(p,*zone);
}
bool owner_bound(Ports &p,const FreshDrain &e) {
    auto *l=admission_ledger(p);
    auto active=l->active.get(e.source.placement_id);
    return current(p,e.authority) && active && source_tuple(*active)==source_tuple(e.source) && !l->commits.get(e.source.session_id);
}
template<class T> bool send(Ports &p,const ReplacementAuthority &authority,const T &packet) {
    if(!current(p,authority)) return false;
    try {
        auto n=p.reliable_queue(authority.peer,1,true);
        if(!n || *n>=64) return false;
    } catch(...) { return false; }
    return p.send_control(authority.peer,packet);
}
void schedule(Ports &p,FreshDrain &e) {
    auto now=p.clock.monotonic();
    auto delay=std::chrono::milliseconds(std::min(2000u,100u<<e.retry));
    e.retry=std::min(e.retry+1u,5u);
    e.next=now>decltype(now)::max()-delay ? decltype(now)::max() : now+delay;
}
void close(Ports &p,const Entry &e) {
    if(begin_progress_placement(p,*e->close,[&p,e](const auto &attempt,std::string_view outcome,bool,bool) {
        if(find(p,e->source.user_id)!=e || e->phase!=Phase::closing || !e->close ||
           attempt.attempt_generation!=e->close->attempt_generation) return;
        auto &bridge=progress_placements(p);
        bridge.release(attempt);
        e->retry=0;
        if(outcome=="Ok") {e->phase=Phase::awaiting_receipt;e->next=p.clock.monotonic();return;}
        if(outcome=="Busy" || outcome=="Unavailable" || outcome=="Canceled") {
            e->close=bridge.attempt(attempt.placement.consumer,attempt.placement.zone_id,attempt.zone_generation,attempt.placement.zone_name);
            if(e->close) {close(p,e);return;}
        }
        e->phase=Phase::recovery;
    })) {e->retry=0;e->next=decltype(e->next)::max();}
    else schedule(p,*e);
}
void tick_fresh_drains(Ports &p) {
    auto *d=drains(p); if(!d) return;
    for(const auto &[user,e]:d->users) {
        if(e->phase==Phase::recovery || p.clock.monotonic()<e->next) continue;
        if(e->phase==Phase::awaiting_ready || e->phase==Phase::awaiting_receipt) {
            if(!owner_bound(p,*e)) continue;
            if(e->phase==Phase::awaiting_ready) send(p,e->authority,control<ZoneNormalCloseBegin2Packet>(*e));
            else send(p,e->authority,control<ZoneSourceRetire2Packet>(*e));
            schedule(p,*e);
        } else if(e->phase==Phase::closing && e->close) close(p,e);
        else if(e->confirm_pending && !e->receipt.empty()) {
            if(send(p,e->authority,control<ZoneSourceRetireConfirm2Packet>(*e))) {e->confirm_pending=false;e->retry=0;}
            else schedule(p,*e);
        }
    }
}
template<class T> Entry origin(Ports &p,PacketSource src,const T &pkt) {
    auto e=find(p,pkt.user_id);
    return e && e->id==pkt.retirement_id && e->authority.peer==src.peer && current(p,e->authority) &&
           gameshared::valid_gateway_control_packet(pkt) && source_tuple(pkt)==source_tuple(e->source) ? e : nullptr;
}
void on_ready(Ports &p,PacketSource src,const ZoneNormalCloseReady2Packet &pkt) {
    if(handle_normal_close_ready(p,src.peer,pkt)) return;
    auto e=origin(p,src,pkt);
    if(!e || e->phase!=Phase::awaiting_ready || !owner_bound(p,*e)) return;
    const auto &s=e->source;
    RemotePlacementAttempt active;
    active.placement={{s.user_id,s.auth_session_id,s.session_epoch,s.consumer_epoch,s.consumer_claim_id,
                       s.gateway_instance_id,s.routing_owner_fencing_token},s.placement_id,s.zone_id,s.zone_name};
    active.zone_generation=s.zone_generation;
    e->close=progress_placements(p).close_normal(active,pkt.final_event_sequence);
    if(!e->close) return;
    e->sequence=pkt.final_event_sequence;
    e->phase=Phase::closing;e->retry=0;
    close(p,e);
}
void on_receipt(Ports &p,PacketSource src,const ZoneSourceRetireReceipt2Packet &pkt) {
    if(try_handle_transfer_source_retire_receipt(p,src.peer,pkt)) return;
    if(handle_normal_retire_receipt(p,src.peer,pkt)) return;
    auto e=origin(p,src,pkt);
    if(!e || !e->close || (e->phase!=Phase::awaiting_receipt && !e->event_retired) ||
       pkt.retirement_reason!="Close" || pkt.final_event_sequence!=e->sequence ||
       (!e->receipt.empty() && e->receipt!=pkt.receipt_id)) return;
    e->receipt=pkt.receipt_id;
    if(!e->proof) e->proof=progress_placements(p).retire_normal(*e->close,e->sequence,e->receipt);
    if(!e->proof) return;
    if(!e->event_retired) {
        auto &l=*admission_ledger(p);
        auto active=l.active.get(pkt.placement_id);
        if(!active || source_tuple(*active)!=source_tuple(pkt)) return;
        l.active.erase(pkt.placement_id);
        e->event_retired=true;
    }
    if(accept_fresh_retirement_receipt(e->phase,e->applied,e->confirm_pending) && e->confirm_pending) {
        e->next=p.clock.monotonic();e->retry=0;
    }
}
void on_applied(Ports &p,PacketSource src,const ZoneNormalRetirementApplied2Packet &pkt) {
    if(handle_normal_retire_applied(p,src.peer,pkt)) return;
    auto e=origin(p,src,pkt);
    if(!e || e->receipt.empty() || pkt.retirement_reason!="Close" || pkt.final_event_sequence!=e->sequence ||
       pkt.source_retire_receipt_id!=e->receipt) return;
    e->applied=true;e->confirm_pending=false;
    if(e->phase==Phase::registered && !e->queued) drains(p)->users.erase(pkt.user_id);
    auto ack=control<ZoneNormalRetirementAppliedReceipt2Packet>(*e);
    ack.source_retire_receipt_id=e->receipt;ack.applied_id=pkt.applied_id;
    send(p,e->authority,ack);
}
}
bool has_active(Ports &p,std::string_view user) {return static_cast<bool>(find(p,user));}
bool try_begin(Ports &p,const ActiveAdmissionSnapshot &s,const ReplacementAuthority &a,const FreshAuthIncoming &i) {
    auto *d=drains(p);
    if(!d || s.admission_purpose!="Initial" || !s.transfer_id.empty() || s.auth_session_id==i.auth_session_id ||
       !common::is_guid_d(i.auth_session_id) || s.user_id!=i.user_id || a.zone_manager_id!=s.zone_id ||
       a.zone_generation!=s.zone_generation || a.zone_name!=s.zone_name || a.peer!=s.zone_peer ||
       d->users.get(s.user_id) || d->users.size()>=static_cast<std::size_t>(p.config.max_placements)*
           static_cast<std::size_t>(p.config.max_zones)) return false;
    ZoneAdmissionCommitted2Packet committed;
    committed.protocol_version=2; source_tuple(committed)=source_tuple(s);
    if(!gameshared::valid_gateway_control_packet(committed)) return false;
    auto id=common::make_guid(); if(!id) return false;
    auto e=std::make_shared<FreshDrain>();
    e->source=s;e->authority=a;e->incoming=i;e->id=*id;e->next=p.clock.monotonic();
    d->users.set(s.user_id,e);return true;
}
bool try_reauthenticate(Ports &p,const FreshAuthIncoming &incoming) {
    auto e=find(p,incoming.user_id);
    if(!e || e->phase!=Phase::retired || e->queued || e->incoming.auth_session_id!=incoming.auth_session_id ||
       e->incoming.initial_zone_id!=incoming.initial_zone_id || e->incoming.initial_zone_name!=incoming.initial_zone_name) return false;
    e->incoming=incoming; return true;
}
void notify_fresh_authority(Ports &p,const ZoneConnection &zone) {
    if(auto *d=drains(p)) for(const auto &[user,e]:d->users) {
        if(e->authority.zone_manager_id!=zone.zone_manager_id || e->authority.zone_name!=zone.zone_name) continue;
        if(e->authority.zone_generation!=zone.zone_generation) e->phase=Phase::recovery;
        else if(e->authority.peer!=zone.peer) {e->authority.peer=zone.peer;e->next=p.clock.monotonic();e->retry=0;}
    }
}
void release_fresh_auth_drain_session(Ports &p,GatewaySession &s) {
    auto e=find(p,s.user_id);
    if(e && e->queued.get()==&s) {
        e->queued.reset();
        if(e->phase==Phase::registering) e->phase=Phase::retired;
    }
}
bool complete_fresh_auth(Ports &p,GatewaySession &s) {
    auto e=find(p,s.user_id);
    if(!e || e->queued.get()!=&s) return true;
    e->queued.reset();
    if(e->phase!=Phase::registering) return false;
    e->phase=Phase::registered;
    if(e->applied) drains(p)->users.erase(s.user_id);
    return true;
}
void register_fresh_drains(Ports &p) {
    p.on(Start::fresh_auth,[&p]{if(auto l=admission_ledger(p)) l->fresh=std::make_shared<FreshDrains>();});
    p.on(Stop::fresh_auth,[&p]{if(auto l=admission_ledger(p)) l->fresh.reset();});
    p.on(Stage::fresh_auth,[&p]{tick_fresh_drains(p);});
    p.on(Stage::fresh_auth_drain,[&p] {
        auto *d=drains(p); if(!d) return;
        for(const auto &[user,e]:d->users) {
            if(e->phase!=Phase::retired || e->confirm_pending || e->queued || !e->event_retired ||
               !e->proof || !e->proof->current()) continue;
            auto &i=e->incoming;
            if(!p.peer_connection_state || peer_was_disconnected(p.peer_connection_state(i.peer))) continue;
            auto s=std::make_shared<GatewaySession>();
            s->session_id=i.auth_session_id;s->user_id=i.user_id;s->auth_session_id=i.auth_session_id;
            s->display_name=i.display_name;s->client_peer=i.peer;s->current_zone_id=-1;
            s->remote_initial_zone_name=i.initial_zone_name;s->remote_initial_zone_id=i.initial_zone_id;
            auto c=current_progress_catalog(p);
            if(!c || !try_begin_hello(p,s,{i.user_id,i.auth_session_id,i.display_name},c->first,c->second)) {
                p.send_control(i.peer,SessionRejectedPacket{"RecoveryRequired"});continue;
            }
            e->phase=Phase::registering;e->queued=s;
        }
    });
    p.on(Start::packets,[&p] {
        for(auto side:{SocketSide::client,SocketSide::zone}) {
            p.subscribe<ZoneNormalCloseReady2Packet>(side,1,[&p](auto src,const auto &pkt){on_ready(p,src,pkt);});
            p.subscribe<ZoneSourceRetireReceipt2Packet>(side,1,[&p](auto src,const auto &pkt){on_receipt(p,src,pkt);});
            p.subscribe<ZoneNormalRetirementApplied2Packet>(side,1,[&p](auto src,const auto &pkt){on_applied(p,src,pkt);});
        }
    });
}
}
