#pragma once
#include "progress_http.hpp"
#include "progress_snapshot.hpp"
#include <seamless/gameshared/zone_progress_event.hpp>

namespace seamless::gateway {
struct ProgressEventResponse {
    std::string outcome, event_id;
    bool recorded{};
    std::int64_t revision{};
    std::vector<std::string> domains{};
    std::shared_ptr<const PlayerSnapshot> player{};
    std::string message{};
};
ProgressEventResponse decode_progress_event_response(const gameshared::ZoneProgressEvent &,std::string_view);
std::string progress_event_body(const gameshared::ZoneProgressEvent &);
void execute_progress_event(NormalProgressHttp &,std::string_view saved,std::string_view zone,
    std::stop_token,std::chrono::steady_clock::time_point,std::function<void(ProgressEventResponse)>);
}
