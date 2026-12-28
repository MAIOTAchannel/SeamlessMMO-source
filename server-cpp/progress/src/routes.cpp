#include <seamless/progress/routes.hpp>
#include <boost/json.hpp>

namespace seamless::progress {
void register_pending_post(common::HttpServer& server, std::string path) {
    const auto body = boost::json::serialize(boost::json::object{{"Outcome", "NotImplemented"}, {"Api", path}});
    server.route(common::http::verb::post, std::move(path), [body](const auto&, const auto&) {
        return common::response(common::http::status::not_implemented, body, "application/json; charset=utf-8");
    });
}
}
