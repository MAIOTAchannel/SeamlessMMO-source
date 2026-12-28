#pragma once
#include <seamless/common/crypto.hpp>
#include <cstdint>
#include <string>
#include <string_view>
#include <seamless/progress/database.hpp>
#include <seamless/progress/input_rules.hpp>

namespace seamless::progress::lifecycle_recovery {
inline bool valid_authority_key(std::string_view key) {
    if (!valid_session(key)) return false;

    std::size_t next = 1;
    while (next < key.size() && (static_cast<unsigned char>(key[next]) & 0xc0) == 0x80) ++next;
    auto last = key.size() - 1;
    while ((static_cast<unsigned char>(key[last]) & 0xc0) == 0x80) --last;
    return valid_user(key.substr(0,next)) && valid_user(key.substr(last));
}

// A placement left open when a lifecycle recovery reaches Confirmed.
struct OpenPlacement {
    std::string placement_id;
    std::int64_t session_epoch{};
    std::int64_t reward_events{};
};

// A non-Switch close may cancel an unused Prepared placement in the same
// session. An Active placement always requires its own Zone journal evidence.
inline bool releasable_on_completion(const OpenPlacement& open,std::string_view original_placement_id,
        std::int64_t original_session_epoch,std::int64_t root_session_epoch,bool consumer_present) {
    return open.placement_id!=original_placement_id && open.session_epoch==original_session_epoch &&
        root_session_epoch==original_session_epoch && !consumer_present && open.reward_events==0;
}

inline std::string claim_signature(std::string_view secret,const boost::json::object& lease) {
    std::string message;
    auto append_number = [&](std::uint64_t value,unsigned count) {
        while (count) message.push_back(static_cast<char>(value >> (8 * --count)));
    };
    auto append_string = [&](std::string_view value) {
        append_number(value.size(),4);
        message.append(value);
    };
    append_string("lifecycle-recovery-claim-authority-v1");
    for (auto key : {"UserId","RecoveryId","OriginalAuthorityKey","OriginalAuthoritySha256","GatewayInstanceId"})
        append_string(lease.at(key).as_string());
    for (auto key : {"RoutingOwnerFencingToken","RecoveryEpoch","ClaimVersion","SidecarGeneration"})
        append_number(static_cast<std::uint64_t>(lease.at(key).as_int64()),8);
    for (auto key : {"SidecarSha256","MainPhase","PermitPhase","RecoveryRole","OperationIntent","RecoveryAction","CorrelationId"})
        append_string(lease.at(key).as_string());
    std::string key_material="lifecycle-recovery-claim-v1";
    key_material.push_back('\0');
    key_material.append(secret);
    auto key=common::sha256(key_material);
    if (!key) throw DbError("");
    auto mac=common::hmac_sha256(*key,message);
    if (!mac) throw DbError("");
    return common::base64url_encode(*mac);
}
}
