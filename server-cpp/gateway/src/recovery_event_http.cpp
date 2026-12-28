#include <seamless/gateway/recovery_event_http.hpp>
#include <seamless/gateway/progress_json.hpp>
#include <seamless/common/json.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <algorithm>

namespace seamless::gateway {
namespace {
using Event=gameshared::ZoneProgressEvent;
using Kind=gameshared::ZoneProgressEventKind;
std::string_view kind(const Event &event) {
    return event.kind==Kind::enemy_killed ? "EnemyKilled" : "ZoneVisited";
}
std::string event_body(const Event &e) {
    return "{\"ProtocolVersion\":2,\"EventId\":"+progress_json_string(e.event_id)+
        ",\"EventKind\":"+progress_json_string(kind(e))+",\"UserId\":"+progress_json_string(e.user_id)+
        ",\"SessionEpoch\":"+std::to_string(e.session_epoch)+",\"PlacementId\":"+progress_json_string(e.placement_id)+
        ",\"EventSequence\":"+std::to_string(e.event_sequence)+",\"ZoneId\":"+progress_json_string(e.zone_id)+
        ",\"TransferId\":"+progress_json_string(e.transfer_id)+",\"EnemyId\":"+progress_json_string(e.enemy_id)+"}";
}
std::size_t property_count(std::string_view text) {
    bool string=false, escaped=false;
    std::size_t n=0;
    for(char c:text) {
        if(escaped) escaped=false;
        else if(string && c=='\\') escaped=true;
        else if(c=='"') string=!string;
        else if(!string && c==':') ++n;
    }
    return n;
}
}
std::string progress_event_body(const gameshared::ZoneProgressEvent &event) {return event_body(event);}
ProgressEventResponse decode_progress_event_response(const Event &e,std::string_view bytes) {
    ProgressEventResponse unavailable{"Unavailable",e.event_id};
    try {
        auto doc=boost::json::parse(bytes);
        if(property_count(bytes)!=property_count(boost::json::serialize(doc))) return unavailable;
        auto &root=doc.as_object();
        if(!common::exact_keys(root,{"Outcome","Recorded","EventId","ProgressRevision","ChangedDomains","Player","Message"})) return unavailable;
        ProgressEventResponse result{std::string(root.at("Outcome").as_string()),std::string(root.at("EventId").as_string()),
            root.at("Recorded").as_bool(),root.at("ProgressRevision").as_int64()};
        if(!result.recorded || result.event_id!=e.event_id || result.revision<0 ||
           !gameshared::known_zone_event_terminal_outcome(kind(e),result.outcome)) return unavailable;
        for(const auto &value:root.at("ChangedDomains").as_array()) result.domains.emplace_back(value.as_string());
        result.message=root.at("Message").as_string();
        const auto &raw=root.at("Player");
        if(result.outcome!="Ok" && result.outcome!="NoChange") {
            if(!raw.is_null() || !result.domains.empty()) return unavailable;
            return result;
        }
        const auto &fields=raw.as_object();
        auto player=decode_player_snapshot(fields);
        if(player.fields!=fields || fields.at("ProgressRevision").as_int64()!=result.revision ||
           !valid_progress_player(fields,e.user_id,static_cast<int>(fields.at("CatalogVersion").as_int64()),
                                  fields.at("CatalogFingerprint").as_string())) return unavailable;
        if(e.kind==Kind::zone_visited) {
            if(result.outcome=="Ok" ? result.domains!=std::vector<std::string>{"Quest"} : !result.domains.empty()) return unavailable;
        } else if(!std::ranges::is_sorted(result.domains) ||
                  std::adjacent_find(result.domains.begin(),result.domains.end())!=result.domains.end() ||
                  std::ranges::find(result.domains,"Compendium")==result.domains.end() ||
                  !std::ranges::all_of(result.domains,[](auto &x){return x=="Compendium" || x=="Inventory" || x=="Quest" || x=="Status";}))
            return unavailable;
        result.player=std::make_shared<PlayerSnapshot>(std::move(player)); return result;
    } catch(const std::exception &) {return unavailable;}
}
void execute_progress_event(NormalProgressHttp &http,std::string_view saved,std::string_view zone,
    std::stop_token stop,std::chrono::steady_clock::time_point now,std::function<void(ProgressEventResponse)> done) {
    auto event=gameshared::decode_zone_progress_event(saved);
    if(!event || event->zone_id!=zone) {done({"InvalidInput",event ? event->event_id : ""});return;}
    auto payload=event_body(*event);
    if(payload.size()>4096) {done({"InvalidInput",event->event_id});return;}
    http.post("/api/progress/events",std::move(payload),stop,now,[event=*event,done=std::move(done)](auto reply){
        if(reply.outcome==NormalHttpOutcome::response) done(decode_progress_event_response(event,reply.body));
        else done({reply.outcome==NormalHttpOutcome::busy ? "Busy" : "Unavailable",event.event_id});
    },std::string(zone));
}
}
