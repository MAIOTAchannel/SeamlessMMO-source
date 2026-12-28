#include <seamless/gateway/placement_rpc.hpp>
#include <seamless/gateway/placement_fence.hpp>
#include <seamless/common/grpc_web.hpp>

namespace seamless::gateway {
namespace {
common::HttpCall rpc_call(std::string_view address, std::string_view method) {
    common::HttpCall call;
    if (address.ends_with('/')) address.remove_suffix(1);
    call.url = std::string(address) + "/gateway.zone_manager.v1.GatewayAndZoneManager/" + std::string(method);
    return call;
}
void set_fence(common::HttpCall &call, std::int64_t owner, std::int64_t version) {
    call.headers.set("ownership-fencing-token", std::to_string(owner));
    call.headers.set("zone-query-version", std::to_string(version));
}
template<class Reply, class Request>
Reply invoke(common::HttpCall call, const Request &request) {
    Reply reply;
    auto result = common::grpc_unary(std::move(call), request, reply);
    if (result.status.code != 0) throw std::runtime_error(result.status.message);
    return reply;
}
}
zone_rpc::GetZoneReply placement_get_zone(std::string_view address, const zone_rpc::GetZoneRequest &request,
        std::string_view session_id, std::optional<QueryFence> fence, const std::vector<std::string> &excluded,
        bool recovery, std::stop_token cancellation) {
    auto call = rpc_call(address, "GetZone");
    call.cancellation = cancellation;
    call.timeout = std::chrono::seconds(recovery ? 3 : 12);
    call.headers.set("session-id", std::string(session_id));
    if (fence) set_fence(call, fence->owner_fencing_token, fence->query_version);
    for (const auto &id : excluded) call.headers.insert("excluded-zone-id", id);
    return invoke<zone_rpc::GetZoneReply>(std::move(call), request);
}
int placement_release_zone(std::string_view address, const std::string &session_id,
                           std::int64_t owner, std::int64_t version, std::stop_token cancellation) {
    if (!valid_zone_query(owner, version)) return 0;
    auto call = rpc_call(address, "ReleaseZone");
    // Bound the local call without changing the wire-level timeout header.
    call.send_grpc_timeout = false;
    if (!cancellation.stop_possible()) throw std::invalid_argument("ReleaseZone requires cancellation");
    call.cancellation = cancellation;
    call.timeout = std::chrono::seconds(5);
    set_fence(call, owner, version);
    zone_rpc::ReleaseZoneRequest request;
    request.set_session_id(session_id);
    return invoke<zone_rpc::ReleaseZoneReply>(std::move(call), request).released();
}
zone_rpc::RuntimeZoneTopologyReply placement_get_topology(std::string_view address,
                                                         std::chrono::milliseconds remaining, std::stop_token cancellation) {
    auto call = rpc_call(address, "GetRuntimeZoneTopology");
    call.cancellation = cancellation;
    call.timeout = remaining;
    return invoke<zone_rpc::RuntimeZoneTopologyReply>(std::move(call), zone_rpc::RuntimeZoneTopologyRequest{});
}
}


