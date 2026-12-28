#pragma once
#include "progress_snapshot.hpp"

namespace seamless::gateway {
enum class ProgressRead { invalidations, player, ack };
std::string read_body(ProgressRead, const RemoteProgressConsumer &, std::int64_t revision);
struct ProgressReadReply {
    std::string outcome{"Unavailable"};
    std::int64_t revision{};
    std::shared_ptr<const PlayerSnapshot> player;
    bool coordinator_invalid{};
};
ProgressReadReply decode_read(ProgressRead, std::string_view body, const RemoteProgressConsumer &, int version,
                              std::string_view fingerprint, bool *valid_response = nullptr);
bool valid_coordinator_snapshot(const boost::json::object &);
} // namespace seamless::gateway
