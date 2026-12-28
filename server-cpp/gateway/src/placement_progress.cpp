#include <seamless/gateway/placement_progress.hpp>
#include <seamless/gateway/progress_text.hpp>
#include <seamless/gateway/progress_json.hpp>
#include <seamless/gateway/progress_http.hpp>
#include <array>
#include <algorithm>
#include <tuple>

namespace seamless::gateway {
namespace {
using Op = PlacementOperation;
bool valid(const ProgressPlacement &p,bool name) {
    const auto &c = p.consumer;
    return progress_nonblank(c.user_id,512,128) && progress_nonblank(c.gateway_instance_id,512,128) &&
        c.session_epoch>0 && c.consumer_epoch>0 && c.routing_owner_fencing_token>0 &&
        progress_guid(c.auth_session_id) && progress_guid(c.consumer_claim_id) && progress_guid(p.placement_id) &&
        progress_nonblank(p.zone_id,128,128) && (!name || progress_nonblank(p.zone_name,128,128));
}
auto identity(const RemoteProgressConsumer &c) {
    return std::tie(c.user_id,c.session_epoch,c.auth_session_id,c.consumer_epoch,c.consumer_claim_id,
                    c.gateway_instance_id,c.routing_owner_fencing_token);
}
std::string body(const ProgressPlacement &p,bool name) {
    const auto &c = p.consumer;
    auto q = progress_json_string;
    std::string text = "{\"ProtocolVersion\":2,\"UserId\":" + q(c.user_id) +
        ",\"SessionEpoch\":"+std::to_string(c.session_epoch)+",\"AuthSessionId\":"+q(c.auth_session_id)+
        ",\"ConsumerEpoch\":"+std::to_string(c.consumer_epoch)+",\"ConsumerClaimId\":"+q(c.consumer_claim_id)+
        ",\"GatewayInstanceId\":"+q(c.gateway_instance_id)+",\"RoutingOwnerFencingToken\":"+
        std::to_string(c.routing_owner_fencing_token)+",\"PlacementId\":"+q(p.placement_id)+",\"ZoneId\":"+q(p.zone_id);
    if (name) text += ",\"ZoneName\":"+q(p.zone_name);
    return text+"}";
}
bool allowed(Op op,std::string_view result) {
    constexpr std::array common{"Ok","InvalidInput","Busy","Unavailable","PlayerNotRegistered",
                                "SessionExpired","ConsumerSuperseded","ZoneIdentityMismatch","IdempotencyConflict"};
    if (std::ranges::find(common,result)!=common.end()) return true;
    if (result=="InvalidPlacement") return op!=Op::prepare;
    if (result=="ActivePlacementExists") return op==Op::activate || op==Op::switch_zone;
    if (result=="FinalSequenceTooLow") return op==Op::close || op==Op::switch_zone;
    return result=="RecoveryRequired" && op==Op::orphan_close;
}
}
void NormalPlacementTransport::submit(const PlacementRequest &r, std::stop_token stop,
    std::chrono::steady_clock::time_point now,std::function<void(PlacementResponse)> complete) {
    auto op=r.operation;
    auto id=op==Op::switch_zone ? r.destination.placement_id : r.source.placement_id;
    if (!valid(r.source,op!=Op::cancel) || ((op==Op::close || op==Op::switch_zone) && r.sequence<0) ||
        (op==Op::orphan_close && r.expired_seconds<0) || (op==Op::switch_zone &&
        (!valid(r.destination,true) || identity(r.source.consumer)!=identity(r.destination.consumer) ||
         r.source.placement_id==id || !progress_guid(r.transfer_id) || !progress_guid(r.handoff_id) ||
         r.payload_hash.size()!=64 || r.payload_hash.find_first_not_of("0123456789abcdef")!=std::string::npos))) {
        complete({"InvalidInput",id,{}});
        return;
    }
    std::string path="/api/progress/placements/";
    auto payload=body(r.source,op!=Op::cancel);
    std::optional<std::string> destination;
    switch (op) {
    case Op::prepare: path+="prepare"; break;
    case Op::activate: path+="activate"; break;
    case Op::cancel: path+="prepared/cancel"; break;
    case Op::close:
        path+="close";
        payload="{\"Placement\":"+payload+",\"FinalSequence\":"+std::to_string(r.sequence)+"}";
        break;
    case Op::orphan_close:
        path+="orphan/close";
        payload.pop_back();
        payload+=",\"ZoneHeartbeatExpiredForSec\":"+std::to_string(r.expired_seconds)+"}";
        break;
    case Op::switch_zone:
        path+="switch";
        destination=r.destination.zone_id;
        payload="{\"Source\":"+payload+",\"Destination\":"+body(r.destination,true)+
                ",\"SourceFinalSequence\":"+std::to_string(r.sequence)+",\"TransferId\":"+progress_json_string(r.transfer_id)+
                ",\"HandoffId\":"+progress_json_string(r.handoff_id)+",\"HandoffPayloadHash\":"+progress_json_string(r.payload_hash)+"}";
        break;
    }
    client_.post(path,std::move(payload),stop,now,[id,op,complete=std::move(complete)](NormalHttpResult result) {
        PlacementResponse reply{"Unavailable",id,{}};
        if (result.outcome==NormalHttpOutcome::cancelled) reply.outcome="Canceled";
        if (result.outcome==NormalHttpOutcome::busy) reply.outcome="Busy";
        if (result.outcome==NormalHttpOutcome::invalid_input) reply.outcome="InvalidInput";
        if (result.outcome==NormalHttpOutcome::response) {
            bool valid_response = false;
            boost::system::error_code ec;
            auto json=boost::json::parse(result.body,ec);
            if (!ec && json.is_object()) {
                const auto &obj=json.as_object();
                auto *p=obj.if_contains("PlacementId"), *o=obj.if_contains("Outcome"), *m=obj.if_contains("Message");
                if (p && p->is_string() && p->as_string()==id && o && o->is_string() &&
                    allowed(op,o->as_string()) && (!m || m->is_null() || m->is_string())) {
                    valid_response = true;
                    reply.outcome=std::string(o->as_string());
                    if (m && m->is_string()) reply.message=std::string(m->as_string());
                }
            }
            if (!valid_response) result.reject_invalid_response();
        }
        complete(std::move(reply));
    },r.source.zone_id,std::move(destination));
}
}
