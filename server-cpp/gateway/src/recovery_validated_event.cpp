#include <seamless/gateway/recovery_completed_event.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/common/crypto.hpp>
#include <tuple>

namespace seamless::gateway {
namespace {
bool same_tuple(const ActiveAdmissionSnapshot &a,const ActiveAdmissionSnapshot &b) {
    auto tuple=[](const auto &s) {
        return std::tie(s.session_id,s.user_id,s.auth_session_id,s.session_epoch,s.consumer_epoch,s.consumer_claim_id,
            s.gateway_instance_id,s.routing_owner_fencing_token,s.placement_id,s.zone_id,s.zone_name,s.zone_generation,
            s.admission_attempt_id,s.admission_purpose,s.transfer_id);
    };
    return tuple(a)==tuple(b);
}
}
std::optional<std::string> saved_event_sha256(std::string_view bytes) {
    auto digest=common::sha256(bytes);
    if(!digest) return {};
    constexpr char hex[]="0123456789abcdef";
    std::string out; out.reserve(64);
    for(unsigned char value:*digest) {out.push_back(hex[value>>4]);out.push_back(hex[value&15]);}
    return out;
}
bool try_validate_completed_transfer_event(Ports &p,const CompletedZoneEvent &c,const TransferVisitConsumer &use) {
    const auto &ack=c.ack;
    const auto &req=c.request;
    const auto &zone=c.registration;
    if(!use || !c.current || !c.current() || !zone || !is_current_zone_registration(p,*zone) ||
       !gameshared::acknowledgable_zone_progress_event(ack) || req.mode!="Active" ||
       req.runtime_generation!=zone->zone_generation || req.zone_id!=zone->zone_manager_id) return false;
    auto valid_time=[&p,expires=req.expires_unix_milliseconds] {
        return std::chrono::floor<std::chrono::milliseconds>(p.clock.utc()).time_since_epoch().count()<expires;
    };
    if(!valid_time()) return false;
    std::string_view bytes(reinterpret_cast<const char*>(req.saved_bytes.data()),req.saved_bytes.size());
    auto hash=saved_event_sha256(bytes);
    auto event=gameshared::decode_zone_progress_event(bytes);
    if(!hash || *hash!=c.hash || *hash!=ack.saved_bytes_sha256 || !event || *event!=c.envelope ||
       ack.attempt_id!=req.attempt_id || ack.placement_id!=event->placement_id || ack.runtime_generation!=req.runtime_generation ||
       ack.fencing_token!=req.fencing_token || ack.event_id!=event->event_id || ack.event_sequence!=event->event_sequence ||
       ack.event_kind!=(event->kind==gameshared::ZoneProgressEventKind::enemy_killed ? "EnemyKilled" : "ZoneVisited")) return false;
    auto response=decode_progress_event_response(*event,c.response_json);
    if(!response.recorded || response.event_id!=ack.event_id || response.outcome!=ack.outcome) return false;
    auto *ledger=admission_ledger(p);
    if(!ledger) return false;
    auto active=ledger->active.get(event->placement_id);
    std::shared_ptr<CommitObligation> reserved;
    if(!active) {
        for(const auto &[id,commit]:ledger->commits)
            if(!commit->active && commit->snapshot.placement_id==event->placement_id) {
                if(reserved) return false;
                reserved=commit;
            }
        if(!reserved || reserved->snapshot.admission_purpose!="Transfer" || reserved->snapshot.transfer_id.empty()) return false;
    }
    auto source=active ? *active : reserved->snapshot;
    if(source.user_id!=event->user_id || source.session_epoch!=event->session_epoch || source.zone_id!=event->zone_id ||
       source.zone_name!=zone->zone_name || source.zone_generation!=zone->zone_generation ||
       source.user_id!=req.user_id || source.session_epoch!=req.session_epoch || source.placement_id!=req.placement_id ||
       source.zone_id!=req.zone_id) return false;
    source.zone_peer=zone->peer;
    auto is_current=std::make_shared<std::function<bool()>>([&p,zone,source,active,reserved,valid_time] {
        auto l=admission_ledger(p);
        if(!l || !valid_time() || !is_current_zone_registration(p,*zone)) return false;
        auto a=l->active.get(source.placement_id);
        if(active) return a==active;
        return (a && same_tuple(*a,source)) || (!reserved->active && l->commits.get(source.session_id)==reserved);
    });
    return use(ValidatedEventCompletion(is_current,std::move(source),*event,*hash));
}
}
