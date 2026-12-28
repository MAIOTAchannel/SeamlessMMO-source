#include <set>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/recovery_connections.hpp>
#include <seamless/gateway/recovery_lease.hpp>
#include <seamless/gateway/progress_recorded.hpp>
#include <seamless/gateway/progress_refresh.hpp>
#include <seamless/gateway/topology.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <seamless/common/crypto.hpp>
namespace seamless::gateway {
namespace {
using namespace netpacket::packets;
using Offer=ZoneGatherPermitRecoveryOffer2;
using namespace std::chrono_literals;
enum class Phase { offer, claim, query, validate_release, release, projection, in_flight, completed, failed };
struct Entry {
    std::string zone;
    std::shared_ptr<GatewaySession> target;
    RemoteProgressConsumer consumer;
    std::optional<RecoveryPlacementHint> hint;
    std::shared_ptr<const ZoneConnection> authority;
    Offer source;
    Phase phase{Phase::offer};
    std::future<bool> validation;
    std::future<RecordedProgressReply> query;
    std::optional<RecordedProgressReply> definitive;
    std::uint64_t generation{};
    bool claimed{},release_queued{},receipt{},current{};
    common::AuthTime next{minimum_utc};
    unsigned retry{};
};
template<class T> auto core(T &s) {
    return std::tie(s.protocol_version,s.session_id,s.user_id,s.auth_session_id,s.session_epoch,s.consumer_epoch,
        s.consumer_claim_id,s.gateway_instance_id,s.routing_owner_fencing_token,s.placement_id,s.zone_id,s.zone_name,
        s.zone_generation,s.admission_attempt_id,s.admission_purpose,s.transfer_id,s.permit_id,s.command_epoch,s.sequence,
        s.operation,s.command_input_hash,s.frozen_request_byte_count);
}
template<class T> auto lease(T &s) {
    return std::tie(s.lease_holder_id,s.lease_request_id,s.lease_mode,s.lease_runtime_generation,s.lease_fencing_token,s.lease_expires_unix_milliseconds);
}
std::string key(const std::string &zone,const std::string &user,const std::string &placement) {return zone+"\n"+user+"\n"+placement;}
bool same(const RemoteProgressConsumer &c,const RecoveryPlacementHint &h,const Offer &o) {
    return c.user_id==o.user_id && c.auth_session_id==o.auth_session_id && c.session_epoch==o.session_epoch &&
        c.consumer_epoch>o.consumer_epoch && h.session_epoch==o.session_epoch && h.placement_id==o.placement_id &&
        h.zone_id==o.zone_id && h.zone_name==o.zone_name;
}
bool target_current(Ports &p,const GatewaySession &s,const RemoteProgressConsumer &c) {
    if(!s.remote_progress_consumer || *s.remote_progress_consumer!=c || !s.remote_recovery_placement_hint ||
       s.user_id!=c.user_id || s.session_id!=c.auth_session_id || s.ownership_fencing_token!=c.routing_owner_fencing_token ||
       p.state.sessions.find_by_client(s.client_peer) || p.state.sessions.find_by_id(s.session_id)) return false;
    auto now=p.clock.utc();auto lookup=lookup_session_ownership_safe(p,s.session_id,now);
    return lookup.status==SessionOwnershipStatus::owned_by_self && lookup.ownership.fencing_token==c.routing_owner_fencing_token &&
        !lookup.ownership.is_lease_expired(now);
}
}
struct GatherRecoveryLedger {
    OrderedIndex<std::string,std::shared_ptr<Entry>> entries;
    OrderedIndex<PeerKey,std::shared_ptr<GhostRuntimeZoneTopologyEntry>> peers;
    std::size_t control_cursor{},projection_cursor{};
};
namespace {
GatherRecoveryLedger *ledger(Ports &p) {
    auto l=admission_ledger(p);return l ? l->recovered_gather.get() : nullptr;
}
std::shared_ptr<Entry> slot(Ports &p,const std::string &zone,const std::string &user,const std::string &placement) {
    auto d=ledger(p);if(!d) return {};
    auto id=key(zone,user,placement);
    if(auto e=d->entries.get(id)) return e;
    int count=0;std::set<std::string> zones;
    for(const auto &[k,e]:d->entries) {zones.insert(e->zone);if(e->zone==zone) ++count;}
    if(d->entries.size()>=static_cast<std::size_t>(p.config.max_zones)*p.config.max_placements ||
       count>=p.config.max_placements || (!count && zones.size()>=static_cast<std::size_t>(p.config.max_zones))) return {};
    auto e=std::make_shared<Entry>();e->zone=zone;d->entries.set(id,e);return e;
}
void validate(Ports &p,Entry &e) {
    auto &o=e.source;
    OutboxLeaseProof proof{o.lease_holder_id,o.lease_request_id,o.zone_id,o.lease_runtime_generation,o.user_id,o.session_epoch,
        o.placement_id,o.lease_mode,o.lease_fencing_token,o.lease_expires_unix_milliseconds};
    auto l=admission_ledger(p);
    if(l && l->outbox_leases) e.validation=l->outbox_leases->validate(std::move(proof));
}
}
bool accept_gather_recovery_offer(Ports &p,PeerKey peer,const Offer &o) {
    auto zone=p.state.zones.retain_by_peer(peer);
    auto now=std::chrono::floor<std::chrono::milliseconds>(p.clock.utc()).time_since_epoch().count();
    if(!zone || !is_current_zone_registration(p,*zone) || !matches_gather_zone(*zone,o.zone_id,o.zone_name,o.zone_generation) ||
       !gameshared::valid_gateway_control_packet(o,now)) return false;
    auto e=slot(p,o.zone_id,o.user_id,o.placement_id);
    if(!e || (e->target && !same(e->consumer,*e->hint,o))) return false;
    if(e->authority) {
        if(core(e->source)!=core(o)) return false;
        if(lease(e->source)==lease(o)) {if(e->authority==zone) return true;}
        else if(e->source.lease_runtime_generation!=o.lease_runtime_generation || e->source.lease_fencing_token>o.lease_fencing_token ||
                e->source.lease_expires_unix_milliseconds>=o.lease_expires_unix_milliseconds) return false;
    }
    ++e->generation;e->authority=std::move(zone);e->source=o;e->current=false;e->claimed=false;e->validation={};
    e->retry=0;e->next=p.clock.utc();
    if(e->phase!=Phase::completed) {
        e->phase=Phase::offer;
        if(e->target) validate(p,*e);
    }
    return true;
}
bool register_recovery_target(Ports &p,const std::shared_ptr<GatewaySession> &s) {
    if(!s || !s->remote_recovery_placement_hint || !s->remote_progress_consumer) return false;
    auto &c=*s->remote_progress_consumer;auto &h=*s->remote_recovery_placement_hint;
    if(s->user_id!=c.user_id || s->session_id!=c.auth_session_id || s->ownership_fencing_token!=c.routing_owner_fencing_token ||
       c.session_epoch<=0 || c.consumer_epoch<=0 || h.session_epoch!=c.session_epoch || !progress_guid(h.placement_id) ||
       h.zone_id.size()>128 || h.zone_name.size()>128 || gameshared::is_null_or_whitespace(h.zone_name) || gameshared::is_null_or_whitespace(h.zone_id)) return false;
    auto e=slot(p,h.zone_id,c.user_id,h.placement_id);
    if(!e || (e->authority && !same(c,h,e->source))) return false;
    if(e->target==s && e->consumer==c && e->hint && e->hint->zone_name==h.zone_name) return true;
    if(e->target && (e->consumer.auth_session_id!=c.auth_session_id || e->consumer.session_epoch!=c.session_epoch ||
                     e->consumer.consumer_epoch>=c.consumer_epoch)) return false;
    ++e->generation;e->target=s;e->consumer=c;e->hint=h;e->current=false;e->query={};e->validation={};e->claimed=false;
    if(e->receipt) e->phase=e->definitive && e->definitive->recorded ? Phase::projection : Phase::completed;
    else {e->definitive.reset();e->phase=Phase::offer;e->next=p.clock.utc();if(e->authority) validate(p,*e);}
    return true;
}
std::vector<std::shared_ptr<GatewaySession>> gather_recovery_target_sessions(Ports &p) {
    std::vector<std::shared_ptr<GatewaySession>> sessions;
    if(auto d=ledger(p)) for(const auto &[id,e]:d->entries) if(e->target && std::ranges::find(sessions,e->target)==sessions.end()) sessions.push_back(e->target);
    return sessions;
}
void remove_gather_recovery_target(Ports &p,const GatewaySession &s) {
    auto d=ledger(p);if(!d) return;
    std::vector<std::string> empty;
    for(const auto &[id,e]:d->entries) {
        if(e->target.get()!=&s) continue;
        ++e->generation;e->target.reset();e->hint.reset();e->current=false;e->query={};e->validation={};
        if(!e->authority) empty.push_back(id);
    }
    for(const auto &id:empty) d->entries.erase(id);
}
bool has_pending_gather_recovery_zone(Ports &p,PeerKey peer) {auto d=ledger(p);return d && d->peers.get(peer);}
void remove_pending_gather_recovery_zone(Ports &p,PeerKey peer) {if(auto d=ledger(p)) d->peers.erase(peer);}
void notify_recovered_gather(Ports &p,const ZoneConnection &zone) {
    auto d=ledger(p);if(!d) return;
    for(const auto &[id,e]:d->entries) {
        if(!e->release_queued || e->receipt || !e->authority || e->authority.get()==&zone ||
           !matches_gather_zone(zone,e->source.zone_id,e->source.zone_name,e->source.zone_generation)) continue;
        ++e->generation;e->authority=p.state.zones.retain_by_peer(zone.peer);e->current=false;e->claimed=false;
        e->validation={};e->phase=Phase::claim;e->retry=0;e->next=p.clock.utc();
    }
}
bool accept_recovered_gather_receipt(Ports &p,PeerKey peer,const ZoneGatherPermitReleaseReceipt2Packet &pkt) {
    auto d=ledger(p);if(!d) return false;
    auto e=d->entries.get(key(pkt.zone_id,pkt.user_id,pkt.placement_id));
    if(!e || !e->target || !e->authority || e->authority!=p.state.zones.retain_by_peer(peer) ||
       !is_current_zone_registration(p,*e->authority) || !e->claimed || !e->definitive || core(e->source)!=core(pkt) ||
       (e->phase!=Phase::claim && e->phase!=Phase::validate_release && e->phase!=Phase::release)) return false;
    e->receipt=true;
    e->phase=e->definitive->recorded ? Phase::projection : Phase::completed;
    return true;
}
namespace {
void retry(Ports &p,Entry &e) {
    e.next=p.clock.utc()+std::chrono::milliseconds(std::min(2000u,100u<<std::min(5u,e.retry)));
    e.retry=std::min(e.retry+1,5u);
}
void start_query(Ports &p,Entry &e) {
    auto &s=e.source;
    RemoteProgressConsumer original{s.user_id,s.auth_session_id,s.session_epoch,s.consumer_epoch,s.consumer_claim_id,
        s.gateway_instance_id,s.routing_owner_fencing_token};
    RecoveredGatherQuery proof{s.placement_id,s.zone_id,s.zone_name,s.session_epoch,s.command_epoch,s.sequence,s.operation,s.command_input_hash};
    auto promise=std::make_shared<std::promise<RecordedProgressReply>>();e.query=promise->get_future();
    e.phase=Phase::query;
    replay_recorded_progress(*recovery_progress_http(p),{e.consumer,original,proof},{},p.clock.monotonic(),
        [promise](auto result){promise->set_value(std::move(result));});
}
void advance(Ports &p,Entry &e) {
    e.current=e.target && e.authority && target_current(p,*e.target,e.consumer) &&
        is_current_zone_registration(p,*e.authority) && matches_gather_zone(*e.authority,e.source.zone_id,e.source.zone_name,e.source.zone_generation);
    if(!e.current) return;
    if(e.validation.valid() && e.validation.wait_for(0s)==std::future_status::ready) {
        bool valid=e.validation.get();
        if(!valid) {retry(p,e);return;}
        e.phase=e.phase==Phase::validate_release ? Phase::release : Phase::claim;
        e.next=p.clock.utc();e.retry=0;
    }
    if(e.query.valid() && e.query.wait_for(0s)==std::future_status::ready) {
        auto reply=e.query.get();
        if(reply.outcome=="NotRecorded" || (reply.outcome=="Recorded" && reply.recorded)) {
            e.definitive=std::move(reply);e.retry=0;
            if(e.claimed) {e.phase=Phase::validate_release;validate(p,e);}
            else if(!e.validation.valid() && e.phase!=Phase::offer) {e.phase=Phase::claim;e.next=p.clock.utc();}
        } else if(reply.outcome=="Busy" || reply.outcome=="Unavailable") {
            e.claimed=false;
            if(e.phase!=Phase::offer) {e.phase=Phase::claim;retry(p,e);}
        } else e.phase=Phase::failed;
    }
    if((e.phase==Phase::offer || e.phase==Phase::validate_release) && !e.validation.valid() && p.clock.utc()>=e.next) validate(p,e);
}
void pump_recovered(Ports &p) {
    auto d=ledger(p);if(!d) return;
    std::vector<std::shared_ptr<Entry>> entries;
    std::set<std::pair<std::string,std::string>> visited;
    for(const auto &[id,e]:d->entries) {
        entries.push_back(e);
        if(!e->target || !e->hint || !visited.emplace(e->zone,e->hint->zone_name).second) continue;
        auto z=p.state.zones.find_by_manager(e->zone);
        if(z && is_current_zone_registration(p,*z) && z->zone_name==e->hint->zone_name) continue;
        auto topology=resolve_global(p,e->zone,e->hint->zone_name,p.clock.utc());
        if(!topology) continue;
        Endpoint endpoint{topology->ip,static_cast<std::uint16_t>(topology->port)};
        if(auto present=p.state.zones.find_by_address(endpoint);present && is_current_zone_registration(p,*present)) continue;
        ensure_recovery_connection(p,e->zone,e->hint->zone_name,endpoint);
        auto it=p.state.zones.pending.find(endpoint);
        if(it!=p.state.zones.pending.end()) d->peers.set(it->second,std::make_shared<GhostRuntimeZoneTopologyEntry>(*topology));
    }
    for(auto &e:entries) advance(p,*e);
    for(std::size_t n=0;n<entries.size();++n) {
        auto index=(d->control_cursor+n)%entries.size();auto &e=*entries[index];
        bool releasing=e.phase==Phase::release && e.claimed && e.definitive.has_value();
        if(!e.current || e.next>p.clock.utc() || (!releasing && e.phase!=Phase::claim && e.phase!=Phase::query)) continue;
        d->control_cursor=(index+1)%entries.size();
        bool sent=false;
        try {
            auto peer=e.authority->peer;auto depth=p.reliable_queue(peer,1,true);
            if(depth && *depth<64 && target_current(p,*e.target,e.consumer) && is_current_zone_registration(p,*e.authority)) {
                if(releasing) {
                    ZoneGatherPermitRelease2Packet packet;core(packet)=core(e.source);sent=p.send_control(peer,packet);
                } else {
                    ZoneGatherPermitRecoveryClaim2 packet;core(packet)=core(e.source);lease(packet)=lease(e.source);
                    packet.current_consumer_epoch=e.consumer.consumer_epoch;
                    packet.current_consumer_claim_id=e.consumer.consumer_claim_id;
                    packet.current_gateway_instance_id=e.consumer.gateway_instance_id;
                    packet.current_routing_owner_fencing_token=e.consumer.routing_owner_fencing_token;
                    sent=p.send_control(peer,packet);
                }
            }
        } catch(const std::exception &) {}
        if(sent) {
            if(releasing) e.release_queued=true;
            if(!e.claimed) {
                e.claimed=true;
                if(!e.definitive && !e.query.valid()) start_query(p,e);
                else if(e.definitive && !releasing) {e.retry=0;e.phase=Phase::validate_release;validate(p,e);}
            }
        }
        retry(p,e);break;
    }
}
}
void drain_gather_permit_recovery_projections(Ports &p) {
    auto d=ledger(p);if(!d) return;
    std::vector<std::shared_ptr<Entry>> entries;
    for(const auto &[id,e]:d->entries) entries.push_back(e);
    auto cursor=d->projection_cursor;
    for(std::size_t n=0;n<entries.size();++n) {
        auto index=(cursor+n)%entries.size();auto e=entries[index];
        if(!e->current || e->phase!=Phase::projection || !e->definitive || !e->definitive->recorded || !e->target) continue;
        d->projection_cursor=(index+1)%entries.size();
        auto s=e->target;auto generation=++e->generation;
        auto response=*e->definitive->recorded;
        ProgressRefreshContext context;
        auto current=[&p,e,generation]{return e->phase==Phase::in_flight && e->generation==generation && e->current && e->target &&
            target_current(p,*e->target,e->consumer);};
        context.source_current=current;
        context.matches_unindexed_target=[e,current](const auto &target,const auto &consumer){
            return e->target.get()==&target && e->consumer==consumer && current();
        };
        context.fail_target=false;
        context.stage=[e,response](Ports &ports,GatewaySession &target,const PlayerSnapshot &snapshot)->ProgressRefreshContext::Publish {
            ProgressTerminalPacket terminal{2,"Gather",response.outcome,response.recorded,response.command_epoch ? response.command_epoch : e->source.command_epoch,
                e->source.sequence,response.next_sequence,response.progress_revision,response.message};
            return prepare_gather_projection(ports,target,snapshot,terminal);
        };
        context.after_projection=[e,response,current](GatewaySession &recipient) {
            if(!current() || &recipient!=e->target.get() || response.command_epoch!=e->source.command_epoch ||
               response.next_sequence<=e->source.sequence) return false;
            recipient.remote_command_epoch=response.command_epoch;recipient.remote_next_sequence=response.next_sequence;e->phase=Phase::completed;
            return true;
        };
        context.target_lost=[e,generation]{if(e->generation==generation && e->phase==Phase::in_flight) e->phase=Phase::projection;};
        e->phase=Phase::in_flight;
        if(!begin_progress_projection_refresh(p,s,response.progress_revision,std::move(context))) e->phase=Phase::projection;
    }
}
void register_recovered_gather(Ports &p) {
    p.on(Start::gather_recovery,[&p]{if(auto l=admission_ledger(p)) l->recovered_gather=std::make_shared<GatherRecoveryLedger>();});
    p.on(Stop::gather_recovery,[&p]{if(auto l=admission_ledger(p)) l->recovered_gather.reset();});
    p.on(Start::packets,[&p]{for(auto side:{SocketSide::client,SocketSide::zone})
        p.subscribe<Offer>(side,1,[&p](auto source,const auto &o){accept_gather_recovery_offer(p,source.peer,o);});});
    p.on(Stage::gather_recovery,[&p]{pump_recovered(p);});
}
}
