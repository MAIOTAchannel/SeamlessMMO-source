#pragma once
#include "progress_command.hpp"
#include "progress_http.hpp"
#include <variant>

namespace seamless::gateway {
// NormalProgressClient.cs:114-141. Recovered queries carry the retained permit identity.
struct RecoveredGatherQuery {
    std::string placement_id, zone_id, zone_name;
    std::int64_t placement_session_epoch{}, command_epoch{}, sequence{};
    std::string operation, command_input_hash;
};
struct RecordedProgressQuery {
    RemoteProgressConsumer current, original;
    std::variant<gameshared::NormalProgressCommand, RecoveredGatherQuery> proof;
};
struct RecordedProgressReply {
    std::string outcome{"Unavailable"}, message;
    std::optional<NormalCommandReply> recorded;
};
std::optional<std::string> recorded_query_body(const RecordedProgressQuery &);
RecordedProgressReply decode_recorded_query(const RecordedProgressQuery &, std::string_view body, bool *valid_response = nullptr);
void replay_recorded_progress(NormalProgressHttp &, RecordedProgressQuery, std::stop_token,
                              std::chrono::steady_clock::time_point, std::function<void(RecordedProgressReply)>);
}
