#include <seamless/gateway/progress_recorded.hpp>
#include <seamless/gateway/progress_json.hpp>
#include <seamless/gateway/progress_text.hpp>
#include <algorithm>

namespace seamless::gateway {
namespace {
bool valid(const RemoteProgressConsumer &c) {
    return progress_nonblank(c.user_id,512,128) && c.session_epoch>0 && c.consumer_epoch>0 &&
           progress_guid(c.auth_session_id) && progress_guid(c.consumer_claim_id) &&
           progress_nonblank(c.gateway_instance_id,512,128) && c.routing_owner_fencing_token>0;
}
std::string authority(const RemoteProgressConsumer &c, std::string prefix) {
    auto key=[&](std::string_view name){return ",\"" + prefix + std::string(name) + "\":";};
    return key("SessionEpoch")+std::to_string(c.session_epoch)+key("AuthSessionId")+progress_json_string(c.auth_session_id)+
        key("ConsumerEpoch")+std::to_string(c.consumer_epoch)+key("ConsumerClaimId")+progress_json_string(c.consumer_claim_id)+
        key("GatewayInstanceId")+progress_json_string(c.gateway_instance_id)+key("RoutingOwnerFencingToken")+std::to_string(c.routing_owner_fencing_token);
}
// Boost.JSON keeps the final duplicate. A valid JSON document contains precisely one unquoted
// colon per object member; comparing counts before and after parsing detects any collapsed member.
std::size_t members(std::string_view doc) {
    std::size_t count=0;
    bool quoted=false,escape=false;
    for(char c:doc) {
        if(escape) escape=false;
        else if(quoted && c=='\\') escape=true;
        else if(c=='"') quoted=!quoted;
        else if(!quoted && c==':') ++count;
    }
    return count;
}
}
std::optional<std::string> recorded_query_body(const RecordedProgressQuery &q) {
    const auto &c=q.current, &o=q.original;
    if(!valid(c) || !valid(o) || c.user_id!=o.user_id || c.consumer_epoch<=o.consumer_epoch || o.session_epoch>c.session_epoch) return {};
    auto body=std::string("{\"ProtocolVersion\":2,\"UserId\":")+progress_json_string(c.user_id)+authority(c,"Current")+authority(o,"Original");
    if(auto *cmd=std::get_if<gameshared::NormalProgressCommand>(&q.proof)) {
        if(cmd->operation!="Gather" || !valid_progress_command(*cmd)) return {};
        return body+",\"Command\":"+frozen_command_json(*cmd)+"}";
    }
    auto &g=std::get<RecoveredGatherQuery>(q.proof);
    if(c.session_epoch!=o.session_epoch || c.auth_session_id!=o.auth_session_id || !progress_guid(g.placement_id) ||
       g.placement_session_epoch!=c.session_epoch || !progress_nonblank(g.zone_id,128) || !progress_nonblank(g.zone_name,128) ||
       g.command_epoch<=0 || g.sequence<=0 || g.sequence==INT64_MAX || g.operation!="Gather" ||
       g.command_input_hash.size()!=64 || g.command_input_hash.find_first_not_of("0123456789ABCDEF")!=std::string::npos) return {};
    return body+",\"PlacementId\":"+progress_json_string(g.placement_id)+",\"ZoneId\":"+progress_json_string(g.zone_id)+
        ",\"ZoneName\":"+progress_json_string(g.zone_name)+",\"PlacementSessionEpoch\":"+std::to_string(g.placement_session_epoch)+
        ",\"CommandEpoch\":"+std::to_string(g.command_epoch)+",\"Sequence\":"+std::to_string(g.sequence)+
        ",\"Operation\":\"Gather\",\"CommandInputHash\":"+progress_json_string(g.command_input_hash)+"}";
}
RecordedProgressReply decode_recorded_query(const RecordedProgressQuery &q,std::string_view bytes, bool *valid_response) {
    if (valid_response) *valid_response=false;
    RecordedProgressReply invalid;
    if(std::holds_alternative<RecoveredGatherQuery>(q.proof)) invalid.outcome="InvalidResponse";
    try {
        auto doc=boost::json::parse(bytes);
        auto &root=doc.as_object();
        if(root.size()!=3 || members(bytes)!=members(boost::json::serialize(doc))) return invalid;
        RecordedProgressReply reply{std::string(root.at("Outcome").as_string()),std::string(root.at("Message").as_string()),{}};
        auto &record=root.at("RecordedResponse");
        if(reply.outcome!="Recorded") {
            constexpr std::string_view allowed[]{"NotRecorded","InvalidInput","Busy","Unavailable","SessionExpired","ConsumerSuperseded","IdempotencyConflict","InvalidPlacement"};
            if (!record.is_null() || std::ranges::find(allowed,reply.outcome)==std::end(allowed)) return invalid;
            if (valid_response) *valid_response=true;
            return reply;
        }
        auto &r=record.as_object();
        if(r.size()!=8 || !r.at("Recorded").as_bool()) return invalid;
        (void)r.at("Outcome").as_string(); (void)r.at("Message").as_string();
        for(auto name:{"CommandEpoch","NextSequence","ProgressRevision"}) (void)r.at(name).as_int64();
        for(auto &s:r.at("ChangedDomains").as_array()) (void)s.as_string();
        int version=0;
        std::string fingerprint;
        if(auto &p=r.at("Player"); !p.is_null()) {
            auto dto=decode_player_snapshot(p.as_object());
            if(dto.fields!=p.as_object()) return invalid;
            version=static_cast<int>(dto.fields.at("CatalogVersion").as_int64());
            fingerprint=std::string(dto.fields.at("CatalogFingerprint").as_string());
        }
        gameshared::NormalProgressCommand cmd;
        if(auto *original=std::get_if<gameshared::NormalProgressCommand>(&q.proof)) cmd=*original;
        else {
            auto &g=std::get<RecoveredGatherQuery>(q.proof);
            cmd.operation=g.operation; cmd.command_epoch=g.command_epoch; cmd.sequence=g.sequence;
        }
        auto result=decode_normal_command(boost::json::serialize(record),cmd,q.original,version,fingerprint,false);
        if(!result.recorded) return invalid;
        if (valid_response) *valid_response=true;
        reply.recorded=std::move(result);
        return reply;
    } catch(const std::exception &) { return invalid; }
}
void replay_recorded_progress(NormalProgressHttp &client,RecordedProgressQuery query,std::stop_token token,
                              std::chrono::steady_clock::time_point now,std::function<void(RecordedProgressReply)> complete) {
    auto body=recorded_query_body(query);
    if(!body) { complete({"InvalidInput",{}, {}}); return; }
    auto path=std::holds_alternative<RecoveredGatherQuery>(query.proof)?"/api/progress/normal/recovered-gather":"/api/progress/normal/recorded-command";
    client.post(path,std::move(*body),token,now,[query=std::move(query),complete=std::move(complete)](NormalHttpResult response){
        if(response.outcome==NormalHttpOutcome::response) complete(decode_recorded_query(query,response.body,response.valid_response.get()));
        else {
            std::string outcome="Unavailable";
            if(response.outcome==NormalHttpOutcome::busy) outcome="Busy";
            if(response.outcome==NormalHttpOutcome::invalid_input) outcome="InvalidInput";
            if(response.outcome==NormalHttpOutcome::cancelled) outcome="Canceled";
            complete({std::move(outcome),{},{}});
        }
    });
}
}
