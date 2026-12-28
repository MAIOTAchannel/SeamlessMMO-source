#include <seamless/common/auth_token.hpp>
#include <seamless/common/config.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/common/grpc_web.hpp>
#include <seamless/common/json.hpp>
#include <seamless/common/log.hpp>
#include <seamless/common/metrics.hpp>
#include <seamless/common/shutdown.hpp>
#include <boost/asio.hpp>
#include <boost/beast/core.hpp>
#include <google/protobuf/wrappers.pb.h>
#include <gtest/gtest.h>
#include <array>
#include <csignal>
#include <future>
#include <thread>

namespace seamless::common {
namespace {
using namespace std::chrono_literals;
constexpr AuthTime now = AuthTime{1700000000s} + AuthTime::duration(1234567);
constexpr std::string_view guid = "01234567-89ab-4def-8123-456789abcdef";
constexpr std::string_view key = "例-test-key";
// In the dev container: mkdir -p /build/common-ref && cp server-cpp/common/tests/reference/* /build/common-ref/
// Run dotnet run --project /build/common-ref/reference.csproj; the first five lines are the vectors below.
TEST(AuthToken, CSharpVectors) {
    constexpr std::array vectors{
        "v1.dXNlcnwxNzAwMDAwMDAwfDE3MDAwMDAwNjA.UH368w0YEmRO8jPTXUWPLNAdRCezDyVGrGemmixtI6Q",
        "v2.dXNlcnzpm6rwn5iAfDE3MDAwMDAwMDB8MTcwMDAwMDA2MA.oIBAgex-3HuoVk-6T02j82ZvbEtI1qjUpmIafAgzuIE",
        "v3.dXNlcnzpm6rwn5iAfDAxMjM0NTY3LTg5YWItNGRlZi04MTIzLTQ1Njc4OWFiY2RlZnwxNzAwMDAwMDAwfDE3MDAwMDAwNjA.cC5HoxUnf_cCsqoGbGzmjAcx-6Z-TO33OeS_P7_EjNk"};
    for (std::size_t i = 0; i < vectors.size(); ++i) {
        const auto version = static_cast<AuthTokenVersion>(i + 1);
        EXPECT_EQ(issue_auth_token(version, "user", "雪😀", guid, now, 60s, key), vectors[i]);
        const auto claims = validate_auth_token(vectors[i], key, now);
        ASSERT_TRUE(claims);
        EXPECT_EQ(claims->user_id, "user");
        EXPECT_EQ(claims->display_name, i ? "雪😀" : "");
        EXPECT_EQ(claims->has_stable_auth_session_id(), i == 2);
        EXPECT_EQ(claims->auth_session_id, i == 2 ? guid : empty_guid);
        EXPECT_FALSE(validate_auth_token(vectors[i], key, AuthTime{1700000060s}));
        EXPECT_FALSE(validate_auth_token(vectors[i], "different", now));
    }
    EXPECT_FALSE(validate_auth_token(std::string(vectors[2]) + "=", key, now));
    EXPECT_FALSE(issue_auth_token(AuthTokenVersion::v3, "user", "", guid, now, 1ms, key));
    EXPECT_FALSE(issue_auth_token(AuthTokenVersion::v3, "user", "\xff", guid, now, 60s, key));
}
TEST(Crypto, CSharpPbkdf2AndBase64) {
    const std::string_view salt("\0\1\2\3\4\5\6\7\x08\x09\x0a\x0b\x0c\x0d\x0e\x0f", 16);
    const auto value = pbkdf2_sha256("雪", salt, 100000, 32);
    ASSERT_TRUE(value);
    EXPECT_EQ(base64_encode(*value), "EzRuh2ScGf1oNCrwbzS1Phw3wi8kfcpbboq3KRDwE0A=");
    EXPECT_EQ(base64_decode(" YQ=\n="), "a");
    EXPECT_FALSE(base64_decode("YQ=Y"));
    EXPECT_EQ(base64url_decode("YQ"), "a");
    EXPECT_FALSE(base64url_decode("YR"));
    EXPECT_EQ(make_guid([](auto) { return true; }), "00000000-0000-4000-8000-000000000000");
}
TEST(StructuredLog, CSharpVector) {
    StructuredEvent event;
    event.level = "full";
    event.source = "雪😀\r\n\t<>&+`\"'";
    event.server_id = "srv\xc2\x85x";
    event.event = "login";
    event.outcome = "ok";
    event.player_id = "u";
    event.zone_id = "　";
    event.event_id = guid;
    event.timestamp = now;
    event.extra = {{"reason", "ok\n!"}, {"elapsed", 1e-6}, {"cached", false}, {"whole", 1e16}, {"boundary", 1e17}};
    constexpr std::string_view expected =
        R"({"seamlessEvent":true,"eventSchema":"seamless.v1","eventId":"01234567-89ab-4def-8123-456789abcdef","ts":"2023-11-14T22:13:20.1234567Z","level":"full","source":"\u96EA\uD83D\uDE00   \u003C\u003E\u0026\u002B\u0060\u0022\u0027","serverId":"srvx","event":"login","outcome":"ok","playerId":"u","reason":"ok !","elapsed":1E-06,"cached":false,"whole":10000000000000000,"boundary":1E+17})";
    write_event(event, [&](std::string_view line) { EXPECT_EQ(line, expected); });
    event.extra["api_KEY_hint"] = 1;
    EXPECT_THROW(format_event(event), std::invalid_argument);
}
TEST(ConfigAndJson, StrictValues) {
    EXPECT_EQ(parse_boolean("　YeS\t"), true);
    EXPECT_EQ(parse_boolean("0"), false);
    EXPECT_FALSE(parse_boolean("ok"));
    boost::json::object input{{"count", 8}};
    EXPECT_TRUE(exact_keys(input, {"count"}));
    EXPECT_FALSE(exact_keys(input, {"count", "extra"}));
    EXPECT_TRUE(required_key(input, "count", boost::json::kind::int64));
    EXPECT_EQ(json_integer(input.at("count"), 1u, 9u), 8u);
    EXPECT_FALSE(json_integer(input.at("count"), 1u, 7u));
    EXPECT_EQ(json_number(input.at("count"), 1, 9), 8);
}
HttpCall call_at(unsigned short port, std::string_view path) {
    HttpCall result;
    result.url = "http://127.0.0.1:" + std::to_string(port) + std::string(path);
    return result;
}
TEST(Http, RouteMiddlewareBodyLimitAndKeepAlive) {
    HttpServerOptions config;
    config.workers = 2;
    config.body_limit = 8;
    HttpServer server(config);
    server.use([](const HttpRequest& req) -> std::optional<HttpResponse> {
        if (req["x-allow"] != "yes") return response(http::status::forbidden);
        return std::nullopt;
    });
    server.route(http::verb::post, "/api/zones/{id}/drain", [](const auto& req, const auto& params) {
        return response(http::status::ok, params.at("id") + ":" + req.body());
    });
    const auto port = server.start();
    auto call = call_at(port, "/api/zones/z%31/drain?sync=1");
    auto initial = http_request(call);
    ASSERT_TRUE(initial.response) << initial.error;
    ASSERT_EQ(initial.response->result(), http::status::forbidden);
    call.headers.set("x-allow", "yes");
    auto method = http_request(call);
    ASSERT_TRUE(method.response) << method.error;
    ASSERT_EQ(method.response->result(), http::status::method_not_allowed);
    EXPECT_EQ((*method.response)[http::field::allow], "POST");
    call.method = http::verb::post;
    call.body = "too large";
    auto oversized = http_request(call);
    ASSERT_TRUE(oversized.response) << oversized.error;
    ASSERT_EQ(oversized.response->result(), http::status::payload_too_large);

    boost::asio::io_context io;
    boost::asio::ip::tcp::socket socket(io);
    socket.connect({boost::asio::ip::make_address("127.0.0.1"), port});
    HttpRequest request(http::verb::post, "/api/zones/z%31/drain?sync=1", 11);
    request.set("x-allow", "yes");
    request.body() = "go";
    request.prepare_payload();
    boost::beast::flat_buffer buffer;
    for (int i = 0; i < 2; ++i) {
        http::write(socket, request);
        HttpResponse reply;
        http::read(socket, buffer, reply);
        EXPECT_TRUE(reply.keep_alive());
        EXPECT_EQ(reply.body(), "z1:go");
    }
    server.stop();
    EXPECT_FALSE(http_request(call).response);
    char byte{};
    boost::system::error_code error;
    EXPECT_EQ(socket.read_some(boost::asio::buffer(&byte, 1), error), 0u);
    EXPECT_EQ(error, boost::asio::error::eof);
}
TEST(Http, ConnectionInfoHeaderStageAndHandlerClose) {
    HttpServerOptions config;
    config.body_limit = 1024;
    HttpServer server(config);
    server.use_header([](const HttpRequestHeader& header) {
        HttpHeaderDecision decision;
        if (header.target() == "/small") decision.body_limit = 4;
        if (header["x-deny"] == "yes") decision.reject = response(http::status::unauthorized);
        return decision;
    });
    server.route(http::verb::post, "/small", [](const auto&, const auto&) { return response(http::status::ok); });
    server.route(http::verb::post, "/peer", [](const auto&, const auto&) {
        const auto* info = current_http_connection();
        auto reply = response(http::status::ok, info ? info->remote_address.to_string() : "none");
        reply.keep_alive(false);
        return reply;
    });
    const auto port = server.start();
    EXPECT_EQ(current_http_connection(), nullptr);

    auto peer = call_at(port, "/peer");
    peer.method = http::verb::post;
    auto peer_result = http_request(peer);
    ASSERT_TRUE(peer_result.response) << peer_result.error;
    EXPECT_EQ(peer_result.response->body(), "127.0.0.1");
    EXPECT_FALSE(peer_result.response->keep_alive());

    auto small = call_at(port, "/small");
    small.method = http::verb::post;
    small.body = "12345";
    auto too_large = http_request(small);
    ASSERT_TRUE(too_large.response) << too_large.error;
    EXPECT_EQ(too_large.response->result(), http::status::payload_too_large);
    EXPECT_FALSE(too_large.response->keep_alive());
    small.body = "1234";
    auto fits = http_request(small);
    ASSERT_TRUE(fits.response) << fits.error;
    EXPECT_EQ(fits.response->result(), http::status::ok);

    small.headers.set("x-deny", "yes");
    auto denied = http_request(small);
    ASSERT_TRUE(denied.response) << denied.error;
    EXPECT_EQ(denied.response->result(), http::status::unauthorized);

    // 経路は大文字小文字、末尾のスラッシュ、パーセント符号化の違いを区別しない。
    for (const char* variant : {"/SMALL", "/small/", "/%73mall"}) {
        auto same = call_at(port, variant);
        same.method = http::verb::post;
        same.body = "1234";
        auto result = http_request(same);
        ASSERT_TRUE(result.response) << variant << " " << result.error;
        EXPECT_EQ(result.response->result(), http::status::ok) << variant;
    }

    // 拒否された要求の本文を読み捨てたあと、同じ接続で次の要求を処理できる。
    boost::asio::io_context io;
    boost::asio::ip::tcp::socket socket(io);
    socket.connect({boost::asio::ip::make_address("127.0.0.1"), port});
    boost::beast::flat_buffer buffer;
    HttpRequest rejected(http::verb::post, "/small", 11);
    rejected.set("x-deny", "yes");
    rejected.body() = "abcd";
    rejected.prepare_payload();
    http::write(socket, rejected);
    HttpResponse first;
    http::read(socket, buffer, first);
    EXPECT_EQ(first.result(), http::status::unauthorized);
    HttpRequest accepted(http::verb::post, "/small", 11);
    accepted.body() = "abcd";
    accepted.prepare_payload();
    http::write(socket, accepted);
    HttpResponse second;
    http::read(socket, buffer, second);
    EXPECT_EQ(second.result(), http::status::ok);
    server.stop();
}

TEST(Http, JsonAsyncAndDeadline) {
    HttpServer server;
    server.route(http::verb::post, "/json", [](const auto& req, const auto&) {
        EXPECT_EQ(req[http::field::content_type], "application/json");
        return response(http::status::ok, req.body(), "application/json");
    });
    server.route(http::verb::get, "/slow", [](const auto&, const auto&) {
        std::this_thread::sleep_for(120ms);
        return response(http::status::ok);
    });
    const auto port = server.start();
    auto result = post_json(call_at(port, "/json"), boost::json::object{{"n", 1}});
    ASSERT_TRUE(result.response) << result.error;
    EXPECT_EQ(result.response->body(), R"({"n":1})");
    auto slow = call_at(port, "/slow");
    slow.timeout = 20ms;
    std::promise<HttpResult> done;
    auto finished = done.get_future();
    HttpClientPool pool(1);
    pool.request(std::move(slow), [&](HttpResult reply) { done.set_value(std::move(reply)); });
    ASSERT_EQ(finished.wait_for(2s), std::future_status::ready);
    auto timeout = finished.get();
    EXPECT_FALSE(timeout.response);
    EXPECT_EQ(timeout.error, boost::asio::error::timed_out);
}
using Message = google::protobuf::StringValue;
TEST(GrpcWeb, BinaryTextStatusAndMetadata) {
    HttpServer server;
    GrpcCors cors;
    cors.allow_origin = [](std::string_view origin) { return origin == "https://example.test"; };
    register_grpc_unary<Message, Message>(server, "/sample.Echo/Call",
        [](const Message& in, Message& out, GrpcContext& ctx) {
            EXPECT_EQ(ctx.metadata["test-meta"], "request");
            EXPECT_TRUE(ctx.deadline);
            ctx.response_headers.set("test-meta", "response");
            ctx.trailers.set("test-trailer", "end");
            if (in.value() == "error") return GrpcStatus{7, "拒否 + %"};
            out.set_value(in.value());
            return GrpcStatus{};
        }, cors);
    const auto port = server.start();
    auto call = call_at(port, "/sample.Echo/Call");
    call.headers.set("test-meta", "request");
    call.headers.set(http::field::origin, "https://example.test");
    Message in, out;
    in.set_value("hello");
    for (const bool text : {false, true}) {
        auto reply = grpc_unary(call, in, out, text);
        ASSERT_EQ(reply.status.code, 0) << reply.status.message;
        EXPECT_EQ(out.value(), "hello");
        EXPECT_EQ(reply.headers["test-meta"], "response");
        EXPECT_EQ(reply.trailers["test-trailer"], "end");
        EXPECT_EQ(reply.headers[http::field::access_control_allow_origin], "https://example.test");
    }
    in.set_value("error");
    const auto failure = grpc_unary(call, in, out);
    EXPECT_EQ(failure.status.code, 7);
    EXPECT_EQ(failure.status.message, "拒否 + %");

    call.method = http::verb::options;
    call.headers.set(http::field::access_control_request_headers, "x-grpc-web, test-meta");
    auto preflight = http_request(call);
    ASSERT_TRUE(preflight.response);
    EXPECT_EQ(preflight.response->result(), http::status::no_content);
    EXPECT_EQ((*preflight.response)[http::field::access_control_allow_headers], "x-grpc-web, test-meta");
}
TEST(GrpcWeb, RejectsInvalidFramesAndExpiredRequest) {
    HttpServer server;
    register_grpc_web(server, "/test", [](auto, auto&, auto&) {
        ADD_FAILURE() << "Invalid or expired requests must not reach the RPC";
        return GrpcStatus{};
    });
    server.route(http::verb::post, "/broken", [](const auto&, const auto&) {
        return response(http::status::ok, std::string("\0\0\0\0\1", 5), "application/grpc-web");
    });
    const auto port = server.start();
    auto call = call_at(port, "/test");
    call.method = http::verb::post;
    call.headers.set(http::field::content_type, "application/grpc-web");
    call.body = std::string("\0\0\0\0\2x", 6);
    auto invalid = http_request(call);
    ASSERT_TRUE(invalid.response);
    EXPECT_TRUE(invalid.response->body().empty());
    EXPECT_EQ((*invalid.response)["grpc-status"], "13");
    EXPECT_EQ((*invalid.response)["grpc-message"], "Incomplete message.");
    call.body = std::string(5, '\0');
    call.headers.set("grpc-timeout", "0m");
    auto expired = http_request(call);
    ASSERT_TRUE(expired.response);
    EXPECT_NE(expired.response->body().find("grpc-status: 4\r\n"), std::string::npos);
    EXPECT_EQ(grpc_web_call(call_at(port, "/broken"), "").status.code, 13);
}
TEST(Metrics, PrometheusTextAndEndpoint) {
    Metrics registry;
    registry.counter("calls_total", "Calls").add(2);
    registry.gauge("connections", "Connections", {"zone"}).set(3, {"zone\n\"1"});
    auto duration = registry.histogram("duration_seconds", "Duration", {0.25, 1});
    duration.observe(0.125);
    duration.observe(2);
    constexpr std::string_view expected =
        "# HELP calls_total Calls\n"
        "# TYPE calls_total counter\n"
        "calls_total 2\n"
        "# HELP connections Connections\n"
        "# TYPE connections gauge\n"
        "connections{zone=\"zone\\n\\\"1\"} 3\n"
        "# HELP duration_seconds Duration\n"
        "# TYPE duration_seconds histogram\n"
        "duration_seconds_sum 2.125\n"
        "duration_seconds_count 2\n"
        "duration_seconds_bucket{le=\"0.25\"} 1\n"
        "duration_seconds_bucket{le=\"1\"} 1\n"
        "duration_seconds_bucket{le=\"+Inf\"} 2\n";
    EXPECT_EQ(registry.render(), expected);
    HttpServer server;
    register_metrics(server, registry);
    const auto result = get_json(call_at(server.start(), "/metrics"));
    ASSERT_TRUE(result.response);
    // The endpoint appends the process_* families after the registry text.
    const auto& body = result.response->body();
    ASSERT_TRUE(body.starts_with(expected));
    const auto process = body.substr(expected.size());
    EXPECT_TRUE(process.starts_with("# HELP process_cpu_seconds_total "));
    for (const auto* family : {"process_cpu_seconds_total", "process_resident_memory_bytes", "process_num_threads"})
        EXPECT_NE(process.find(std::string("\n") + family + ' '), std::string::npos) << family;
}
TEST(Shutdown, SignalAndLateCallbacks) {
    ShutdownSignal signal;
    std::promise<void> stopped;
    auto finished = stopped.get_future();
    signal.on_stop([&] { stopped.set_value(); });
    std::raise(SIGTERM);
    ASSERT_EQ(finished.wait_for(2s), std::future_status::ready);
    signal.wait();
    EXPECT_TRUE(signal.stop_requested());
    bool registered_late = false;
    signal.on_stop([&] { registered_late = true; });
    EXPECT_TRUE(registered_late);
}
}
}
