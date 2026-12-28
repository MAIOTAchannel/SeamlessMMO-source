#pragma once
#include <boost/json.hpp>
#include <cstdint>
#include <memory>
#include <string>

namespace seamless::gateway {
struct RemoteProgressConsumer {
    std::string user_id, auth_session_id;
    std::int64_t session_epoch{}, consumer_epoch{};
    std::string consumer_claim_id, gateway_instance_id;
    std::int64_t routing_owner_fencing_token{};
    bool operator==(const RemoteProgressConsumer &) const = default;
};
struct PlayerSnapshot {
    boost::json::object fields;
};
struct RecoveryPlacementHint {
    std::string placement_id, zone_id, zone_name;
    std::int64_t session_epoch{};
};
struct NormalAdmissionResponse {
    std::string outcome{"Unavailable"};
    std::int64_t session_epoch{}, consumer_epoch{}, command_epoch{}, next_sequence{};
    std::shared_ptr<const PlayerSnapshot> player;
    std::shared_ptr<const RecoveryPlacementHint> hint;
};
PlayerSnapshot decode_player_snapshot(const boost::json::object &); // ProgressionContracts.cs:191-207
bool valid_progress_player(const boost::json::object &, std::string_view user, int version,
                           std::string_view fingerprint);
bool progress_guid(std::string_view id);
NormalAdmissionResponse decode_normal_admission(std::string_view bytes, std::string_view user, int version,
                                                std::string_view fingerprint, bool *valid_response = nullptr, bool canonical = true);
} // namespace seamless::gateway
