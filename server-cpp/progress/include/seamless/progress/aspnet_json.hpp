#pragma once

#include <seamless/common/http.hpp>
#include <boost/json/value.hpp>

namespace seamless::progress {
// HTTP JSON written by ASP.NET Results.Ok, Results.Json and Results.BadRequest.
common::HttpResponse aspnet_json_reply(common::http::status status, const boost::json::value& value);
}