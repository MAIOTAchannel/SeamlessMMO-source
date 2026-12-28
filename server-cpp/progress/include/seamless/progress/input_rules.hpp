#pragma once
#include <boost/json.hpp>
#include <string_view>
#include <optional>
namespace seamless::progress {
bool valid_user(std::string_view utf8);
bool valid_session(std::string_view utf8);
std::optional<std::string> parse_guid(std::string_view text);
bool valid_guid(std::string_view text);
bool valid_kill_reward(const boost::json::object&);
bool trade_mutation(std::string_view operation);
std::optional<std::string> validate_trade(const boost::json::object& command);
}

