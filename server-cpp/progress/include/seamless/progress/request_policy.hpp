#pragma once
#include <seamless/common/http.hpp>

namespace seamless::progress {
bool valid_service_secret(std::string_view secret);
void register_request_policy(common::HttpServer& server, std::string secret);
}
