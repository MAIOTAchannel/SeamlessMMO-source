#pragma once
#include "stores.hpp"
#include <functional>

namespace seamless::gateway {
// GatewayState.cs:16-55. ReleaseZone carries a 64-bit reservation query version.
bool valid_zone_query(std::int64_t owner, std::int64_t version);
bool matches_zone_query(QueryFence current, QueryFence response);
bool can_apply_zone_response(QueryFence current, QueryFence response, std::int64_t owner);
bool try_apply_zone_response(const std::function<SessionOwnershipLookup()> &lookup,
                             std::string_view session, std::string_view gateway,
                             std::int64_t owner, StoreTime now, const std::function<void()> &apply);
}
