#pragma once
#include <seamless/common/auth_token.hpp>
#include <boost/json/object.hpp>
#include <functional>
#include <initializer_list>

namespace seamless::common {
using LogSink = std::function<void(std::string_view)>;
void plain_log(std::string_view level, std::string_view message, const LogSink& sink = {});
std::string sanitize(std::string_view value);
void assert_safe_key(std::string_view key);
std::string resolve_server_id(std::string_view prefix, std::initializer_list<const char*> names);
struct StructuredEvent {
    std::string level = "normal";
    std::string source, server_id, event, outcome;
    std::string player_id, subject_player_id, operation_id, session_id, zone_id, actor;
    std::optional<std::string> event_id;
    std::optional<AuthTime> timestamp;
    boost::json::object extra;
};
std::string format_event(const StructuredEvent& event);
void write_event(const StructuredEvent& event, const LogSink& sink = {});
}
