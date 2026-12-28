#include <seamless/gateway/recovery_http_slots.hpp>
#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/recovery_completed_event.hpp>
#include <seamless/gateway/recovery_event.hpp>
#include <seamless/gateway/recovery_lease.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/progress_refresh.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>

namespace seamless::gateway {
using namespace netpacket::packets;
using namespace std::chrono_literals;
struct EventBridge {
    struct Result {
        std::shared_ptr<CompletedZoneEvent> event;
        std::optional<ProgressEventResponse> response;
    };
    std::shared_ptr<RecoveryHttpSlots> workers;
    std::shared_ptr<CompletionQueue<Result>> done=std::make_shared<CompletionQueue<Result>>();
    OrderedIndex<std::string,std::shared_ptr<CompletedZoneEvent>> pending;
    std::shared_ptr<std::atomic_bool> accepting=std::make_shared<std::atomic_bool>(true);
};
namespace {
using Event=std::shared_ptr<CompletedZoneEvent>;
auto utc_ms(common::AuthTime now) {
    return std::chrono::floor<std::chrono::milliseconds>(now).time_since_epoch().count();
}
struct ServiceOrigins {
    std::shared_ptr<OutboxLeaseClient> leases;
    std::string progress, secret;
};
common::HttpCall post(std::string url,std::string payload,std::stop_token stop,std::chrono::steady_clock::time_point deadline) {
    common::HttpCall call;
    call.url=std::move(url);call.method=common::http::verb::post;
    call.headers.set(common::http::field::content_type,"application/json");
    call.body=std::move(payload);call.body_limit=1024*1024;call.cancellation=stop;
    call.timeout=std::chrono::ceil<std::chrono::milliseconds>(deadline-std::chrono::steady_clock::now());
    if(call.timeout<=0ms) call.timeout=0ms;
    return call;
}
std::optional<ProgressEventResponse> execute(const ServiceOrigins &service,CompletedZoneEvent &c,std::stop_token stop) {
    const auto &r=c.request;
    const auto deadline=std::chrono::steady_clock::now()+3s;
    auto proof=OutboxLeaseProof{r.holder_id,r.request_id,r.zone_id,r.runtime_generation,r.user_id,
                               r.session_epoch,r.placement_id,r.mode,r.fencing_token,r.expires_unix_milliseconds};
    if(!service.leases || !c.current() || stop.stop_requested()) return {};
    auto validation=service.leases->validate(std::move(proof),deadline,stop);
    while(validation.wait_until(std::min(deadline,std::chrono::steady_clock::now()+5ms))!=std::future_status::ready) {
        if(stop.stop_requested() || std::chrono::steady_clock::now()>=deadline || !c.current()) return {};
    }
    if(!validation.get() || !c.current() || stop.stop_requested()) return {};
    if(std::chrono::steady_clock::now()>=deadline) return {};
    auto payload=progress_event_body(c.envelope);
    if(payload.size()>4096) return {};
    auto command=post(service.progress+"/api/progress/events",std::move(payload),stop,deadline);
    command.headers.set("X-Progress-Secret",service.secret);
    command.headers.set("X-Progress-Zone-Id",c.registration->zone_manager_id);
    auto response=common::http_request(command);
    if(response.error || !response.response || response.response->result_int()<200 || response.response->result_int()>299 ||
       !c.current()) return {};
    c.response_json=std::move(response.response->body());
    auto result=decode_progress_event_response(c.envelope,c.response_json);
    if(!result.recorded) return {};
    auto &ack=c.ack;
    ack.protocol_version=2;ack.attempt_id=r.attempt_id;ack.runtime_generation=r.runtime_generation;
    ack.fencing_token=r.fencing_token;ack.placement_id=r.placement_id;ack.event_id=c.envelope.event_id;
    ack.event_sequence=c.envelope.event_sequence;ack.event_kind=c.envelope.kind==gameshared::ZoneProgressEventKind::zone_visited?"ZoneVisited":"EnemyKilled";
    ack.saved_bytes_sha256=c.hash;ack.recorded=true;ack.outcome=result.outcome;
    return result;
}
void begin_event(Ports &p,PacketSource from,const ZoneProgressEventRequest2Packet &request) {
    auto l=admission_ledger(p);
    if(!l || !l->events || !gameshared::valid_gateway_control_packet(request)) return;
    auto bridge=l->events;
    auto zone=p.state.zones.retain_by_peer(from.peer);
    if(!zone || !is_current_zone_registration(p,*zone) || request.zone_id!=zone->zone_manager_id ||
       request.mode!="Active" || request.runtime_generation!=zone->zone_generation ||
       request.expires_unix_milliseconds<=utc_ms(p.clock.utc())) return;
    std::string_view bytes(reinterpret_cast<const char*>(request.saved_bytes.data()),request.saved_bytes.size());
    auto decoded=gameshared::decode_zone_progress_event(bytes);
    if(!decoded || decoded->placement_id!=request.placement_id || decoded->user_id!=request.user_id ||
       decoded->session_epoch!=request.session_epoch || decoded->zone_id!=request.zone_id ||
       bridge->pending.get(request.placement_id) || bridge->pending.size()>=48) return;
    auto hash=saved_event_sha256(bytes); if(!hash) return;
    auto c=std::make_shared<CompletedZoneEvent>();
    c->request=request;c->hash=*hash;c->envelope=*decoded;c->registration=zone;
    c->current=[life=bridge->accepting,zone]{return life->load() && zone->registration_is_current.load();};
    ServiceOrigins service{l->outbox_leases,p.config.progress_address,p.config.progress_secret};
    if(service.progress.ends_with('/')) service.progress.pop_back();
    bridge->pending.set(request.placement_id,c);
    auto complete=[c,generation=p.state.generation,queue=bridge->done](std::optional<ProgressEventResponse> reply) {queue->push(generation,{c,std::move(reply)});};
    bridge->workers->submit({[c,service=std::move(service),complete](std::stop_token stop) {
        std::optional<ProgressEventResponse> result;
        try {
            if(!stop.stop_requested()) result=execute(service,*c,stop);
        } catch(const std::exception &) {}
        complete(std::move(result));
    },[complete](auto){complete({});},std::chrono::steady_clock::now()+1s});
}
std::shared_ptr<GatewaySession> find_target(Ports &p,std::string_view user) {
    std::shared_ptr<GatewaySession> result;
    for(auto &s:p.state.sessions.entries()) {
        if(s.user_id!=user || !s.remote_progress_consumer || !s.remote_progress_snapshot || !s.zone_peer ||
           s.remote_batch_sequence_exhaustion!=RemoteBatchSequenceExhaustionState::none || s.remote_batch_sequence==INT64_MAX ||
           p.state.sessions.find_by_client(s.client_peer)!=&s || p.state.sessions.find_by_id(s.session_id)!=&s) continue;
        auto zone=p.state.zones.find_by_peer(*s.zone_peer);
        if(!zone || !p.current_active_admission || !p.current_active_admission(s,*zone)) continue;
        if(s.remote_progress_consumer->user_id!=user || result) return {};
        result=p.state.sessions.retain_by_id(s.session_id);
    }
    return result;
}
void finish_event(Ports &p,const std::shared_ptr<EventBridge> &bridge,EventBridge::Result result) {
    const auto c=result.event;
    const auto &r=c->request;
    if(bridge->pending.get(r.placement_id)!=c) return;
    auto hold=std::shared_ptr<void>(nullptr,[bridge,c](void*) {
        if(bridge->pending.get(c->request.placement_id)==c) bridge->pending.erase(c->request.placement_id);
    });
    if(!result.response || !c->current() || !is_current_zone_registration(p,*c->registration)) return;
    auto *l=admission_ledger(p); if(!l) return;
    const bool transfer_visit_accepted=try_validate_completed_transfer_event(p,*c,[&p](const ValidatedEventCompletion &event) {
        return try_accept_transfer_visit_durable(p,event);
    });
    auto source=l->active.get(r.placement_id);
    if(!source || source->user_id!=r.user_id || source->session_epoch!=r.session_epoch || source->zone_id!=r.zone_id ||
       source->zone_name!=c->registration->zone_name || source->zone_generation!=r.runtime_generation ||
       utc_ms(p.clock.utc())>=r.expires_unix_milliseconds) {
        if(transfer_visit_accepted && c->current()) send_zone_event(p,c->registration->peer,c->ack);
        return;
    }
    auto current=[&p,c,source,hold] {
        auto ledger=admission_ledger(p);
        return ledger && c->current() && is_current_zone_registration(p,*c->registration) &&
               utc_ms(p.clock.utc())<c->request.expires_unix_milliseconds &&
               ledger->active.get(source->placement_id)==source;
    };
    auto consumed=std::make_shared<bool>(false);
    auto terminal=[&p,c,current,consumed] {
        if(std::exchange(*consumed,true) || !current()) return false;
        return send_zone_event(p,c->registration->peer,c->ack);
    };
    auto &reply=*result.response;
    auto target=reply.player ? find_target(p,c->envelope.user_id) : nullptr;
    if(!target) {terminal();return;}
    ProgressRefreshContext ctx;
    ctx.source_current=current;ctx.fail_target=false;
    ctx.target_lost=[terminal]{terminal();};
    ctx.after_projection=[terminal](GatewaySession &){return terminal();};
    ctx.stage=[](Ports &ports,GatewaySession &session,const PlayerSnapshot &snapshot)->ProgressRefreshContext::Publish {
        if(!session.remote_progress_snapshot) return {};
        const auto &old=session.remote_progress_snapshot->fields;
        auto revision=snapshot.fields.at("ProgressRevision").as_int64();
        if(revision==old.at("ProgressRevision").as_int64() && old==snapshot.fields)
            return [](Ports &,GatewaySession &){return true;};
        if(revision<=old.at("ProgressRevision").as_int64()) return {};
        ProgressRefreshContext::Publish publish;
        if(!project_remote_snapshot(ports,session,snapshot,{},ProgressBatchKind::invalidation,{},0,0,&publish)) return {};
        return publish;
    };
    begin_progress_projection_refresh(p,target,reply.revision,std::move(ctx));
}
}
void register_event_bridge(Ports &p) {
    p.on(Start::event_bridge,[&p] {
        auto l=admission_ledger(p); if(!l) return;
        l->events=std::make_shared<EventBridge>();
        l->events->workers=std::make_shared<RecoveryHttpSlots>(p,"zone-event-bridge",16,
            [intake=l->events->accepting]{intake->store(false);});
    });
    p.on(Stop::event_acceptance,[&p]{auto l=admission_ledger(p); if(l && l->events) l->events->accepting->store(false);});
    p.on(Stop::event_bridge,[&p]{if(auto l=admission_ledger(p)) l->events.reset();});
    p.on(Start::packets,[&p] {
        p.subscribe<ZoneProgressEventRequest2Packet>(SocketSide::zone,3,[&p](auto source,const auto &request){
            begin_event(p,source,request);
        });
    });
    p.on(Stage::zone_event_completion,[&p] {
        auto l=admission_ledger(p);if(!l || !l->events) return;
        auto bridge=l->events;
        bridge->done->drain(p.state.generation,[&](auto result){finish_event(p,bridge,std::move(result));});
    });
}
}
