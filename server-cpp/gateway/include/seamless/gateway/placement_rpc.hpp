#pragma once
#include <gateway.pb.h>
#include <stop_token>
#include "state.hpp"

namespace seamless::gateway {
namespace zone_rpc = ::gateway::zone_manager::v1;

// Blocking calls: submit immutable inputs to the Gateway worker executor.
zone_rpc::GetZoneReply placement_get_zone(std::string_view address, const zone_rpc::GetZoneRequest &,
    std::string_view session_id, std::optional<QueryFence>, const std::vector<std::string> &excluded,
    bool recovery, std::stop_token cancellation);
int placement_release_zone(std::string_view address, const std::string &session_id,
                           std::int64_t owner, std::int64_t version, std::stop_token cancellation);
zone_rpc::RuntimeZoneTopologyReply placement_get_topology(std::string_view address,
                                                         std::chrono::milliseconds remaining, std::stop_token cancellation);
}

