#include <seamless/gateway/placement_fence.hpp>

namespace seamless::gateway {
bool valid_zone_query(std::int64_t owner, std::int64_t version) {
    return owner > 0 && version > 0;
}
bool matches_zone_query(QueryFence current, QueryFence response) {
    return current.owner_fencing_token == response.owner_fencing_token &&
           current.query_version == response.query_version;
}
bool can_apply_zone_response(QueryFence current, QueryFence response, std::int64_t owner) {
    return matches_zone_query(current, response) && current.owner_fencing_token == owner;
}
bool try_apply_zone_response(const std::function<SessionOwnershipLookup()> &lookup,
                             std::string_view session, std::string_view gateway,
                             std::int64_t owner, StoreTime now, const std::function<void()> &apply) {
    SessionOwnershipLookup record;
    try {
        record = lookup();
    } catch (...) {
        return false;
    }
    const auto &ownership = record.ownership;
    if (record.status != SessionOwnershipStatus::owned_by_self || ownership.session_id != session ||
        ownership.gateway_id != gateway || ownership.fencing_token != owner || ownership.is_lease_expired(now))
        return false;
    apply();
    return true;
}
}
