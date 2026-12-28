#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/topology.hpp>
#include <seamless/gateway/metrics.hpp>
#include <seamless/gateway/recovery_connections.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/recovery_ready.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gameshared/catalogs.hpp>
#include <tuple>
namespace seamless::gateway {
namespace {
using namespace netpacket::packets;
using Pending = std::shared_ptr<InitialAdmission>;
bool current(Ports &p, const InitialAdmission &i) {
    auto &s=*i.session;
    auto &a=i.attempt;
    return (p.state.sessions.find_by_id(s.session_id)==&s || retain_normal_replacement_successor(p,s)==i.session) &&
        s.remote_attempt_generation==i.generation && i.fence>0 && s.ownership_fencing_token==i.fence &&
        s.remote_progress_consumer && *s.remote_progress_consumer==a.placement.consumer && !s.zone_peer &&
        is_current_zone_registration(p,*i.zone) && i.zone->zone_manager_id==a.placement.zone_id &&
        i.zone->zone_generation==a.zone_generation;
}
void reject(Ports &p, const std::shared_ptr<GatewaySession> &s, std::string reason) {
    terminate_session(p,s);
    p.send_control(s->client_peer,SessionRejectedPacket{std::move(reason)});
}
ActiveAdmissionSnapshot identity(const InitialAdmission &i) {
    const auto &a=i.attempt;
    const auto &c=a.placement.consumer;
    return {i.session->session_id,c.user_id,c.auth_session_id,c.session_epoch,c.consumer_epoch,c.consumer_claim_id,
        c.gateway_instance_id,c.routing_owner_fencing_token,a.placement.placement_id,a.placement.zone_id,
        a.placement.zone_name,a.zone_generation,i.admission_id,"Initial","",i.zone->peer};
}
template<class T> auto tuple(T &s) {
    return std::tie(s.session_id,s.user_id,s.auth_session_id,s.session_epoch,s.consumer_epoch,s.consumer_claim_id,
        s.gateway_instance_id,s.routing_owner_fencing_token,s.placement_id,s.zone_id,s.zone_name,s.zone_generation,
        s.admission_attempt_id,s.admission_purpose,s.transfer_id);
}
template<class T> T from_snapshot(const ActiveAdmissionSnapshot &s) {
    T packet;
    packet.protocol_version=2;
    tuple(packet)=tuple(s);
    return packet;
}
struct Combat { int hp, maximum, mana, attack, defense, character_class; };
std::optional<Combat> combat(Ports &p, const GatewaySession &s) {
    if (!s.remote_progress_snapshot) return {};
    try {
        const auto &f=s.remote_progress_snapshot->fields;
        const auto &status=f.at("Status").as_object();
        auto level=status.at("Level").as_int64();
        if(level<1 || level>1+(INT_MAX-100)/20) return {};
        int offset=static_cast<int>(level)-1;
        Combat c{0,100+20*offset,50+10*offset,10+2*offset,0,0};
        if(auto *v=status.if_contains("CharacterClass")) c.character_class=static_cast<int>(v->as_int64());
        c.hp=s.remote_current_health<0 ? c.maximum : static_cast<int>(std::clamp<std::int64_t>(
            c.maximum-std::max<std::int64_t>(0,static_cast<std::int64_t>(s.remote_maximum_health)-s.remote_current_health),0,c.maximum));
        if(auto *v=f.if_contains("Equipment")) for(const auto &value:v->as_array()) {
            const auto &stack=value.as_object();
            if(stack.at("EquipmentSlot").as_int64()!=static_cast<int>(gameshared::EquipmentSlot::body)) continue;
            auto *item=progress_catalogs(p).items.find(stack.at("ItemId").as_string());
            if(item && item->category==gameshared::ItemCategory::equipment && item->equip_slot==gameshared::EquipmentSlot::body) {
                c.defense=std::max(0,item->flat_defense); break;
            }
        }
        return c;
    } catch(const std::exception &) {return {};}
}
bool submit(Ports &p, const Pending &i) {
    return begin_progress_placement(p,i->attempt,[&p,i](const auto &a, std::string_view outcome, bool, bool ready) {
        auto *l=admission_ledger(p);
        if(!l || l->pending.get(i->session->session_id)!=i) return;
        auto fail=[&] {l->pending.erase(i->session->session_id); reject(p,i->session,"ProgressUnavailable");};
        if(!current(p,*i)) {
            if(p.state.sessions.find_by_id(i->session->session_id)==i->session.get()) fail();
            return;
        }
        auto &bridge=progress_placements(p);
        if(a.operation==RemotePlacementState::prepare && outcome=="Ok") {
            // C# releases the Prepare completion before creating Activate. Release is identity-scoped and idempotent.
            bridge.release(a);
            auto next=bridge.attempt(a.placement.consumer,a.placement.zone_id,a.zone_generation,a.placement.zone_name);
            if(!next) {fail();return;}
            i->attempt=*next;
            if(!submit(p,i)) fail();
            return;
        }
        auto stats=combat(p,*i->session);
        if(!ready || !bridge.accept(a) || !stats) {fail();return;}
        auto join=from_snapshot<ClientJoin2Packet>(identity(*i));
        join.current_health=stats->hp; join.max_health=stats->maximum; join.attack=stats->attack; join.flat_defense=stats->defense;
        if(!p.send_control(i->zone->peer,join)) {fail();return;}
        if(!i->ready_deadline) i->ready_deadline=p.clock.utc()+std::chrono::seconds(8);
    });
}
}
std::vector<std::shared_ptr<PendingRemoteZoneAdmission>> pending_remote_zone_admissions(Ports &p) {
    std::vector<std::shared_ptr<PendingRemoteZoneAdmission>> out;
    if(auto l=admission_ledger(p)) for(const auto &[id,entry]:l->pending) out.push_back(entry);
    return out;
}
std::shared_ptr<PendingRemoteZoneAdmission> pending_remote_zone_admission(Ports &p,std::string_view id) {
    auto l=admission_ledger(p); return l ? l->pending.get(id) : nullptr;
}
std::size_t remote_initial_cleanup_slots_used(Ports &p) {
    auto l=admission_ledger(p); if(!l) return 0;
    auto used=l->pending.size()+l->cleanup.size();
    for(const auto &[id,entry]:l->commits) if(entry->active) ++used;
    return used;
}
void dispatch_remote_initial_placement(Ports &p,GatewaySession &s,const ZoneConnection &z) {
    auto session=p.state.sessions.retain_by_id(s.session_id);
    if(session.get()!=&s) session=retain_normal_replacement_successor(p,s);
    if(!session) return;
    auto l=admission_ledger(p);
    auto zone=p.state.zones.retain_by_peer(z.peer);
    if(!l || remote_initial_cleanup_slots_used(p)>=32 || !p.progress || !s.remote_progress_consumer ||
       !s.remote_progress_snapshot || zone.get()!=&z || z.zone_generation<=0) {reject(p,session,"ProgressUnavailable");return;}
    auto a=progress_placements(p).attempt(*s.remote_progress_consumer,z.zone_manager_id,z.zone_generation,z.zone_name);
    auto id=common::make_guid();
    if(!a || !id) {reject(p,session,"ProgressUnavailable");return;}
    auto i=std::make_shared<InitialAdmission>();
    i->session=session; i->zone=zone; i->attempt=*a; i->generation=s.remote_attempt_generation;
    i->fence=s.ownership_fencing_token; i->admission_id=*id;
    if(p.peer_endpoint) i->origin_endpoint=p.peer_endpoint(z.peer);
    if(!submit(p,i)) {reject(p,session,"ProgressUnavailable");return;}
    l->pending.set(s.session_id,i);
}
namespace {
bool renew(Ports &p,const GatewaySession &s) {
    SessionOwnership out;
    return s.ownership_fencing_token && try_renew_session_ownership(p,s.session_id,s.ownership_fencing_token,
        s.current_zone_id,p.clock.utc(),out);
}
const ZoneConnection *resolve(Ports &p,const ActiveAdmissionSnapshot &s) {
    auto *z=p.state.zones.find_by_manager(s.zone_id);
    return z && z->zone_generation==s.zone_generation && z->zone_name==s.zone_name &&
        is_current_zone_registration(p,*z) ? z : nullptr;
}
bool reserve(Ports &p, AdmissionLedger &l,const ActiveAdmissionSnapshot &s) {
    if(!gameshared::valid_gateway_control_packet(from_snapshot<ZoneAdmissionCommitted2Packet>(s)) || !resolve(p,s)) return false;
    if(auto existing=l.commits.get(s.session_id)) return tuple(existing->snapshot)==tuple(s);
    if(l.commits.size()>=32) return false;
    std::map<std::string,std::string> projected;
    for(const auto &[id,active]:l.active) {
        if(id==s.placement_id && tuple(*active)!=tuple(s)) return false;
        projected.emplace(id,active->zone_id);
    }
    for(const auto &[id,commit]:l.commits) {
        if(commit->snapshot.placement_id==s.placement_id) return false;
        projected[commit->snapshot.placement_id]=commit->snapshot.zone_id;
    }
    projected[s.placement_id]=s.zone_id;
    if(projected.size()>static_cast<std::size_t>(p.config.max_placements)*static_cast<std::size_t>(p.config.max_zones) ||
       std::ranges::count_if(projected,[&](const auto &row){return row.second==s.zone_id;})>p.config.max_placements) return false;
    l.commits.set(s.session_id,std::make_shared<CommitObligation>(CommitObligation{s,false,p.clock.monotonic()}));
    return true;
}
void ready(Ports &p,PacketSource src,const ZoneInitialAdmissionResult2Packet &packet) {
    if(try_handle_transfer_ready(p,src.peer,packet)) return;
    auto l=admission_ledger(p);
    if(!l || packet.protocol_version!=2 || packet.outcome!="Ready") return;
    auto i=l->pending.get(packet.session_id);
    if(!i || !i->ready_deadline || !current(p,*i) || i->zone->peer!=src.peer) return;
    auto s=identity(*i);
    if(tuple(s)!=tuple(packet)) return;
    auto &session=*i->session;
    auto fail=[&] {auto e=l->commits.get(s.session_id); if(e && !e->active && tuple(e->snapshot)==tuple(s)) l->commits.erase(s.session_id);
        fail_remote_zone_admission(p,i,"ProgressUnavailable");};
    PreparedAdmissionProjection projection;
    if(!reserve(p,*l,s) || !renew(p,session) || !session.remote_progress_snapshot ||
       !prepare_admission_projection(p,session,*session.remote_progress_snapshot,projection)) {fail();return;}
    auto stats=combat(p,session);
    if(!stats) {fail();return;}
    auto commit=l->commits.get(s.session_id);
    const auto &zone=*i->zone;
    ReadyAdmissionActions actions{
        [&](const auto &v) {
            auto now=p.clock.utc();
            return try_upsert_presence_immediate(p,PlayerPresence{s.user_id,s.session_id,p.config.gateway_id,
                session.ownership_fencing_token,s.zone_id,s.zone_name,v.current_health,v.maximum_health,stats->mana,
                stats->mana,stats->character_class,now+p.config.lease},now);
        },[&]{return current(p,*i);},[&]{return renew(p,session);},
        [&]{return progress_placements(p).ready(i->attempt);},
        [&]{return l->commits.get(s.session_id)==commit && resolve(p,s)==&zone;},
        [&]{
            SessionAcceptedPacket accepted;
            accepted.session_id=s.session_id; accepted.zone_id=zone.zone_id; accepted.protocol_version=2;
            accepted.command_epoch=session.remote_command_epoch; accepted.next_sequence=session.remote_next_sequence;
            const auto &fields=session.remote_progress_snapshot->fields;
            if(auto *revision=fields.if_contains("ProgressRevision")) accepted.progress_revision=revision->as_int64();
            return p.send_control(session.client_peer,accepted);
        },[&]{
            if(l->commits.get(s.session_id)!=commit) return false;
            commit->active=true; commit->next=p.clock.monotonic(); commit->retry=0;
            l->active.set(s); return true;
        },[&]{
            l->pending.erase(s.session_id);
            if(retain_normal_replacement_successor(p,session)==i->session) p.state.sessions.publish_session(i->session);
        }
    };
    auto result=publish_ready_admission(p,session,zone,projection,actions);
    if(result==ReadyAdmissionResult::rejected) {fail();return;}
    if(result==ReadyAdmissionResult::activation_failed) {terminate_session(p,i->session);p.disconnect(session.client_peer);return;}
    begin_admitted_guild_reads(p,session);
    session.is_initial_zone_ready=true; session.is_initial_full_sync_sent=true;
    send_binding(session,zone,p.entropy,p.clock,p.send);
    start_retired_gather_projection(p,session);
}
void receipt(Ports &p,PacketSource src,const ZoneAdmissionCommittedReceipt2Packet &packet) {
    auto l=admission_ledger(p);
    if(!l || !gameshared::valid_gateway_control_packet(packet)) return;
    auto c=l->commits.get(packet.session_id);
    if(!c || !c->active || tuple(c->snapshot)!=tuple(packet)) return;
    auto zone=resolve(p,c->snapshot);
    if(!zone || zone->peer!=src.peer) return;
    l->commits.erase(packet.session_id);
    auto bind=[&](GatewaySession &s) {
        ActiveAdmissionSnapshot frozen;
        if(s.zone_peer || !try_get_frozen_active_admission(p,s,frozen) || tuple(frozen)!=tuple(packet)) return;
        s.zone_peer=src.peer;
        if(p.peer_is_connected && p.peer_is_connected(s.client_peer)) p.state.peers.link(s.client_peer,src.peer);
    };
    p.state.sessions.for_each_by_id(bind);
    for(auto &s:retained_normal_replacement_sources(p)) bind(*s);
}
}
static std::shared_ptr<const ActiveAdmissionSnapshot> current_admission(Ports &,const GatewaySession &,const ZoneConnection &);
void register_cleanup_handlers(Ports &);
void register_admissions(Ports &p) {
    p.current_active_admission=[&p](const auto &s,const auto &z){return current_admission(p,s,z);};
    p.on(Start::packets,[&p] {
        for(auto side:{SocketSide::client,SocketSide::zone}) {
            p.subscribe<ZoneInitialAdmissionResult2Packet>(side,1,[&p](auto src,const auto &pkt){ready(p,src,pkt);});
        }
        register_cleanup_handlers(p);
        for(auto side:{SocketSide::client,SocketSide::zone}) {
            p.subscribe<ZoneAdmissionCommittedReceipt2Packet>(side,1,[&p](auto src,const auto &pkt){receipt(p,src,pkt);});
        }
    });
    p.on(Stage::zone_event_tick,[&p] {
        auto l=admission_ledger(p); if(!l) return;
        for(const auto &[id,c]:l->commits) {
            auto now=p.clock.monotonic();
            if(!c->active || now<c->next) continue;
            auto z=resolve(p,c->snapshot);
            if(z) {
                auto queued=p.reliable_queue(z->peer,1,true);
                if(queued && *queued<64) p.send_control(z->peer,from_snapshot<ZoneAdmissionCommitted2Packet>(c->snapshot));
            }
            auto delay=std::chrono::milliseconds(std::min(2000u,100u<<c->retry));
            c->retry=std::min(5u,c->retry+1);
            auto max=std::chrono::steady_clock::time_point::max();
            c->next=now>max-delay ? max : now+delay;
        }
    });
}
}
namespace seamless::gateway {
void ActiveAdmissions::set(const ActiveAdmissionSnapshot &snapshot) {
    auto previous = by_placement_.get(snapshot.placement_id);
    auto row = std::make_shared<const ActiveAdmissionSnapshot>(snapshot);
    auto user_row = by_user_.emplace(snapshot.user_id, row);
    try {
        auto session_row = by_session_.emplace(snapshot.session_id, row);
        try {
            by_placement_.set(snapshot.placement_id, row);
        } catch (...) {
            by_session_.erase(session_row);
            throw;
        }
    } catch (...) {
        by_user_.erase(user_row);
        throw;
    }
    if (previous) {
        erase_session_row(previous);
        erase_user_row(previous);
    }
}
void ActiveAdmissions::erase(const std::string &placement) {
    if (auto previous = by_placement_.get(placement)) {
        by_placement_.erase(placement);
        erase_session_row(previous);
        erase_user_row(previous);
    }
}
void ActiveAdmissions::erase_session_row(const Snapshot &snapshot) {
    auto [first, last] = by_session_.equal_range(snapshot->session_id);
    for (auto it = first; it != last; ++it) {
        if (it->second == snapshot) {
            by_session_.erase(it);
            return;
        }
    }
}
void ActiveAdmissions::erase_user_row(const Snapshot &snapshot) {
    auto [first, last] = by_user_.equal_range(snapshot->user_id);
    for (auto it = first; it != last; ++it) {
        if (it->second == snapshot) {
            by_user_.erase(it);
            return;
        }
    }
}
bool ActiveAdmissions::has_user(std::string_view user) const {
    return by_user_.find(std::string(user)) != by_user_.end();
}
ActiveAdmissions::Snapshot ActiveAdmissions::unique_for_user(std::string_view user) const {
    auto [first, last] = by_user_.equal_range(std::string(user));
    if (first == last) return {};
    auto found = first->second;
    return ++first == last ? found : Snapshot{};
}
bool has_active_admission_by_user(Ports &p,std::string_view user) {
    auto l = admission_ledger(p);
    return l && l->active.has_user(user);
}
namespace {
std::shared_ptr<const ActiveAdmissionSnapshot> unique(Ports &p,std::string_view user) {
    auto l = admission_ledger(p);
    return l ? l->active.unique_for_user(user) : nullptr;
}
bool consumer_matches(const ActiveAdmissionSnapshot &s,const RemoteProgressConsumer &c) {
    return s.auth_session_id==c.auth_session_id && s.session_epoch==c.session_epoch && s.consumer_epoch==c.consumer_epoch &&
        s.consumer_claim_id==c.consumer_claim_id && s.gateway_instance_id==c.gateway_instance_id &&
        s.routing_owner_fencing_token==c.routing_owner_fencing_token;
}
}
bool try_get_unique_active_admission_by_user(Ports &p,std::string_view user,ActiveAdmissionSnapshot &out) {
    out={}; auto snapshot=unique(p,user); if(!snapshot) return false;
    auto zone=resolve(p,*snapshot); if(!zone) return false;
    out=*snapshot;out.zone_peer=zone->peer;return true;
}
bool try_get_frozen_active_admission(Ports &p,const GatewaySession &s,ActiveAdmissionSnapshot &out) {
    out={};auto found=unique(p,s.user_id);
    if(!found || !s.remote_progress_consumer || found->session_id!=s.session_id ||
       !consumer_matches(*found,*s.remote_progress_consumer) || found->zone_id!=s.current_zone_manager_id ||
       found->zone_name!=s.current_zone_name) return false;
    out=*found;return true;
}
void fail_remote_zone_admission(Ports &p,const std::shared_ptr<PendingRemoteZoneAdmission> &entry,std::string_view reason) {
    if(!entry || !entry->session) return;
    auto l=admission_ledger(p);
    auto &s=*entry->session;
    if(auto i=l ? l->pending.get(s.session_id) : nullptr; i && i==entry) {
        auto snapshot=identity(*i);
        if(i->ready_deadline && l->cleanup.size()<32 && !l->cleanup.get(snapshot.auth_session_id)) {
            i->proof_created=p.clock.utc();
            i->proof_deadline=i->proof_created+std::chrono::minutes(10);
            l->cleanup.set(snapshot.auth_session_id,i);
        }
        auto cancel=from_snapshot<ZoneInitialAdmissionCancel2Packet>(snapshot);
        cancel.reason=reason=="ZoneReadyTimeout" ? "ReadyDeadline" : std::string(reason);
        p.send_control(i->zone->peer,cancel);
        l->pending.erase(s.session_id);
    }
    if(p.state.sessions.find_by_id(s.session_id)==&s || retain_normal_replacement_successor(p,s)==entry->session)
        reject(p,entry->session,std::string(reason));
}
static std::shared_ptr<const ActiveAdmissionSnapshot> current_admission(Ports &p,const GatewaySession &s,const ZoneConnection &z) {
    if(s.zone_peer!=z.peer || !s.remote_progress_consumer || s.remote_progress_consumer->user_id!=s.user_id ||
       !is_current_zone_registration(p,z)) return {};
    auto l=admission_ledger(p); if(!l) return {};
    const std::shared_ptr<const ActiveAdmissionSnapshot> *result=nullptr;
    for(const auto &[id,a]:l->active.for_session(s.session_id)) {
        if(a->user_id!=s.user_id || !consumer_matches(*a,*s.remote_progress_consumer) ||
           a->zone_id!=z.zone_manager_id || a->zone_generation!=z.zone_generation) continue;
        if(result) return {};
        result=&a;
    }
    if(!result || (*result)->zone_name!=z.zone_name) return {};
    if((*result)->zone_peer==z.peer) return *result;
    // A zone can reconnect within the same admission. Report the live peer
    // without modifying the stored snapshot used by the recovery ledger.
    auto rebound=**result;
    rebound.zone_peer=z.peer;
    return std::make_shared<const ActiveAdmissionSnapshot>(std::move(rebound));
}
}
namespace seamless::gateway {
namespace {
using Clean=InitialAdmission::Cleanup;
bool same_cleanup_session(const InitialAdmission &i,const GatewaySession &s) {
    const auto &c=i.attempt.placement.consumer;
    auto fresh=s.remote_progress_consumer;
    return fresh && i.session->session_id==s.session_id && i.session->user_id==s.user_id &&
           fresh->user_id==c.user_id && fresh->auth_session_id==c.auth_session_id && fresh->session_epoch==c.session_epoch;
}
bool staged_current(Ports &p,const InitialAdmission &i) {
    return i.staged && same_cleanup_session(i,*i.staged) &&
        (p.state.sessions.find_by_id(i.staged->session_id)==i.staged.get() ||
         retain_normal_replacement_successor(p,*i.staged)==i.staged);
}
}
void pump_orphan_closes(Ports &);
void pump_initial_cleanup(Ports &p) {
    auto l=admission_ledger(p); if(!l) return;
    for(const auto &[id,i]:l->cleanup) {
        i->last=std::max(i->last,p.clock.utc());
        auto *z=p.state.zones.find_by_manager(i->zone->zone_manager_id);
        if(i->phase==Clean::receipt && !z && i->origin_endpoint) {
            ensure_recovery_connection(p,i->zone->zone_manager_id,i->zone->zone_name,*i->origin_endpoint);
            continue;
        }
        if(i->last<i->next || !staged_current(p,*i)) continue;
        if(i->phase==Clean::receipt) {
            if(!renew(p,*i->staged) || !z || z->zone_name!=i->zone->zone_name || z->zone_generation!=i->zone->zone_generation) continue;
            auto packet=from_snapshot<ZoneInitialAdmissionCleanupAck2Packet>(identity(*i));
            packet.receipt_id=i->receipt_id;
            if(p.peer_is_connected && p.peer_is_connected(z->peer)) {
                try {auto queued=p.reliable_queue(z->peer,1,true);
                    if(queued && *queued<64) p.send_control(z->peer,packet);
                } catch(...) {}
            }
            i->next=i->last+std::chrono::milliseconds(std::min(2000u,100u<<i->retries));
            i->retries=std::min(5u,i->retries+1);
        } else if(i->phase==Clean::retry && i->proof) {
            if(!z || z->zone_name!=i->zone->zone_name || z->zone_generation!=i->zone->zone_generation) continue;
            auto a=i->attempt; a.placement.consumer=*i->staged->remote_progress_consumer;
            auto &bridge=progress_placements(p);
            auto close=bridge.state(a.placement.consumer.auth_session_id)==RemotePlacementState::close_zero ?
                bridge.attempt(a.placement.consumer,a.placement.zone_id,a.zone_generation,a.placement.zone_name) :
                bridge.close_zero(a,*i->proof);
            if(!close || !begin_progress_placement(p,*close,[&p,i](const auto &,std::string_view outcome,bool,bool) {
                auto ledger=admission_ledger(p);
                if(!ledger || ledger->cleanup.get(i->attempt.placement.consumer.auth_session_id)!=i || i->phase!=Clean::closing) return;
                if(outcome=="Ok") {i->phase=Clean::receipt;i->receipt_id=common::make_guid().value();i->next=minimum_utc;i->retries=0;}
                else if(outcome=="Busy" || outcome=="Unavailable" || outcome=="Canceled") {
                    i->phase=Clean::retry;i->close.reset();i->next=p.clock.utc()+std::chrono::milliseconds(100);
                } else i->phase=Clean::recovery;
            })) {i->next=i->last+std::chrono::milliseconds(100);continue;}
            i->close=std::move(close);i->phase=Clean::closing;
        }
    }
    pump_orphan_closes(p);
}
bool stage_initial_cleanup_if_needed(Ports &p,const std::shared_ptr<GatewaySession> &s) {
    auto l=admission_ledger(p); if(!l || !s || !s->remote_progress_consumer) return false;
    auto i=l->cleanup.get(s->remote_progress_consumer->auth_session_id);
    if(!i || !same_cleanup_session(*i,*s)) return false;
    i->staged=s;
    if(i->phase==Clean::receipt) {i->next=minimum_utc;i->retries=0;}
    pump_initial_cleanup(p);return true;
}
void request_initial_cleanup_ack_retry_for_zone(Ports &p,const ZoneConnection &zone) {
    if(auto l=admission_ledger(p)) for(const auto &[id,i]:l->cleanup)
        if(i->phase==Clean::receipt && i->zone->zone_manager_id==zone.zone_manager_id &&
           i->zone->zone_generation==zone.zone_generation && i->zone->zone_name==zone.zone_name) {
            i->next=minimum_utc;i->retries=0;
        }
}
void register_cleanup_handlers(Ports &p) {
    auto origin=[&p](PacketSource src,const auto &packet)->Pending {
        auto l=admission_ledger(p); if(!l || packet.protocol_version!=2) return {};
        auto z=p.state.zones.find_by_peer(src.peer);auto i=l->cleanup.get(packet.auth_session_id); if(!i) return {}; auto expected=identity(*i);
        if(!z || !i || z->zone_manager_id!=i->zone->zone_manager_id || z->zone_name!=i->zone->zone_name ||
           z->zone_generation!=i->zone->zone_generation || tuple(packet)!=tuple(expected)) return {};
        return i;
    };
    for(auto side:{SocketSide::client,SocketSide::zone}) {
        p.subscribe<ZoneInitialAdmissionCleanupProof2Packet>(side,1,[&p,origin](auto src,const auto &pkt) {
            auto i=origin(src,pkt); if(!i || i->phase!=Clean::proof) return;
            PlacementCleanupProof proof{pkt.create_new_succeeded,pkt.event_path_never_opened,pkt.local_seal_close_succeeded,
                pkt.storage_unknown,pkt.existing_journal,pkt.cleanup_unknown};
            if(!proof.clean()) {i->phase=Clean::recovery;return;}
            i->proof=proof;i->phase=Clean::retry;i->next=minimum_utc;pump_initial_cleanup(p);
        });
        p.subscribe<ZoneInitialAdmissionCleanupAckReceipt2Packet>(side,1,[&p,origin](auto src,const auto &pkt) {
            auto i=origin(src,pkt); if(!i || i->phase!=Clean::receipt || !i->close || pkt.receipt_id!=i->receipt_id ||
               !staged_current(p,*i) || !renew(p,*i->staged) || !progress_placements(p).retire_zero(*i->close)) return;
            admission_ledger(p)->cleanup.erase(pkt.auth_session_id);
            if(staged_current(p,*i) && !i->staged->zone_peer) query_initial_zone(p,*i->staged);
        });
    }
}
void expire_remote_ready_deadlines(Ports &p) {
    auto now=p.clock.utc();
    for(auto &entry:pending_remote_zone_admissions(p)) {
        auto i=std::static_pointer_cast<InitialAdmission>(entry);
        if(i->ready_deadline && now>=*i->ready_deadline) fail_remote_zone_admission(p,i,"ZoneReadyTimeout");
    }
}
}

namespace seamless::gateway {
void notify_zone_event_registration(Ports &p,const ZoneConnection &zone) {
    auto *l=admission_ledger(p);
    if(!l) return;
    auto matches=[&](const ActiveAdmissionSnapshot &s) {
        return s.zone_id==zone.zone_manager_id && s.zone_name==zone.zone_name && s.zone_generation==zone.zone_generation;
    };
    auto now=p.clock.monotonic();
    for(const auto &[id,c]:l->commits) {
        if(matches(c->snapshot)) {c->next=now;c->retry=0;}
    }
    for(const auto &[id,active]:l->active) {
        if(matches(*active) && !l->commits.get(active->session_id))
            l->commits.set(active->session_id,std::make_shared<CommitObligation>(CommitObligation{*active,true,now}));
    }
}
}
namespace seamless::gateway {
void pump_orphan_closes(Ports &p) {
    auto l=admission_ledger(p);
    auto *http=recovery_progress_http(p);
    if(!l || !http) return;
    const auto now=p.clock.utc();
    std::vector<Pending> pending;
    for(const auto &[auth,i]:l->cleanup) if(i->phase==Clean::proof && !i->proof) pending.push_back(i);
    for(const auto &i:pending) {
        const auto &auth=i->attempt.placement.consumer.auth_session_id;
        if(l->cleanup.get(auth)!=i) continue;
        try {
            if(i->orphan.valid()) {
                if(i->orphan.wait_for(std::chrono::seconds(0))!=std::future_status::ready) continue;
                auto result=i->orphan.get();
                std::string metric;
                if(result.outcome=="Ok" || result.outcome=="ConsumerSuperseded") {
                    metric=result.outcome=="Ok" ? "closed" : "refused";
                    l->cleanup.erase(auth);
                } else if(result.outcome=="RecoveryRequired" || result.outcome=="InvalidPlacement") {
                    metric="recovery";
                    i->phase=Clean::recovery;
                } else {
                    metric="transient"; i->next_orphan=now+std::chrono::seconds(30);
                }
                if(p.metrics) p.metrics->at("gateway_orphan_placement_closes_total").add(1,{metric});
                continue;
            }
            if(now<i->proof_deadline || now<i->next_orphan || is_current_zone_registration(p,*i->zone)) continue;
            auto global=resolve_global(p,i->zone->zone_manager_id,i->zone->zone_name,now);
            if(global && global->zone.generation==i->zone->zone_generation) continue;
            auto seconds=std::chrono::duration_cast<std::chrono::seconds>(now-i->proof_created).count();
            if(seconds<300) continue;
            PlacementRequest request;
            request.operation=PlacementOperation::orphan_close;
            request.source=i->attempt.placement;
            request.expired_seconds=seconds;
            auto completion=std::make_shared<std::promise<PlacementResponse>>();
            i->orphan=completion->get_future();
            NormalPlacementTransport(*http).submit(request,{},p.clock.monotonic(),
                [completion](PlacementResponse response){completion->set_value(std::move(response));});
        } catch(const std::exception &) {
            i->orphan={};i->next_orphan=now+std::chrono::seconds(30);
        }
    }
}
}
namespace seamless::gateway {
bool reserve_transfer_destination(Ports &p,const ActiveAdmissionSnapshot &s,const ZoneConnection &zone) {
    auto l=admission_ledger(p);
    return l && resolve(p,s)==&zone && reserve(p,*l,s);
}
bool activate_transfer_destination(Ports &p,const ActiveAdmissionSnapshot &s,const ZoneConnection &zone) {
    auto l=admission_ledger(p);
    if(!l || !is_current_zone_registration(p,zone)) return false;
    auto commit=l->commits.get(s.session_id);
    if(!commit || commit->active || tuple(commit->snapshot)!=tuple(s)) return false;
    if(auto active=l->active.get(s.placement_id); active && tuple(*active)!=tuple(s)) return false;
    l->active.set(s);
    l->commits.erase(s.session_id);
    return true;
}
bool retire_transfer_source(Ports &p,const ActiveAdmissionSnapshot &s) {
    auto l=admission_ledger(p);
    auto active=l ? l->active.get(s.placement_id) : nullptr;
    if(!active || tuple(*active)!=tuple(s)) return false;
    l->active.erase(s.placement_id);return true;
}
bool resolve_transfer_combat(Ports &p,GatewaySession &session,int &hp,int &maximum,int &attack,int &defense) {
    hp=maximum=attack=defense=0;
    auto stats=combat(p,session);
    if(!stats) return false;
    maximum=stats->maximum;
    hp=session.remote_current_health<0 ? maximum : std::clamp(session.remote_current_health,0,maximum);
    session.remote_current_health=hp;
    session.remote_maximum_health=maximum;
    attack=stats->attack;
    defense=stats->defense;
    return true;
}
}
