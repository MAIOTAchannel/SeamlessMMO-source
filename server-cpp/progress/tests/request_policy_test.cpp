#include <seamless/progress/request_policy.hpp>
#include <gtest/gtest.h>
#include <boost/asio.hpp>
#include <boost/beast/core.hpp>

namespace seamless::progress {
TEST(ProgressRequestPolicy, StartupSecretUsesDotnetWhitespace) {
    for (std::string_view blank : {"", " \t\r\n", "\v\f", "\xc2\x85", "\xc2\xa0",
                                  " \xe3\x80\x80\t", "\xe2\x80\xa8\xe2\x80\xaf"})
        EXPECT_FALSE(valid_service_secret(blank));
    for (std::string_view nonblank : {" \tsecret\r\n", "\xc2\xa0" "x", "\xe2\x80\x8b", "\xff"})
        EXPECT_TRUE(valid_service_secret(nonblank));
}
TEST(ProgressRequestPolicy, DeclaredSizePrecedesSecretAndUsesSegmentBoundary) {
    common::HttpServer server;
    register_request_policy(server, "ok");
    const auto port = server.start();
    auto check = [&](std::string path, std::size_t bytes, common::http::status status) {
        common::HttpCall call;
        call.url = "http://127.0.0.1:" + std::to_string(port) + path;
        call.method = common::http::verb::post;
        call.body.assign(bytes, 'x');
        auto result = common::http_request(call);
        ASSERT_TRUE(result.response.has_value()) << result.error.message();
        EXPECT_EQ(result.response->result(), status);
    };
    check("/health", 4096, common::http::status::unauthorized);
    check("/health", 4097, common::http::status::payload_too_large);
    check("/api/progress/lifecycle-recovery/claims/create", 80292, common::http::status::unauthorized);
    check("/api/progress/lifecycle-recovery?x=y", 80293, common::http::status::payload_too_large);
    check("/api/progress/lifecycle-recovery-other", 4097, common::http::status::payload_too_large);
}
TEST(ProgressRequestPolicy, RejectsBeforeBodyAndKeepsConnectionAfterUnauthorized) {
    using namespace common;
    namespace asio = boost::asio;
    HttpServer server;
    register_request_policy(server, "ok");
    server.route(http::verb::get, "/probe", [](const auto&, const auto&) {
        return response(http::status::ok);
    });
    auto port = server.start();
    asio::io_context io;
    asio::ip::tcp::socket socket(io);
    socket.connect({asio::ip::make_address("127.0.0.1"), port});
    boost::beast::flat_buffer buffer;
    auto send = [&](std::string_view bytes) { asio::write(socket, asio::buffer(bytes)); };
    auto read = [&] {
        HttpResponse reply;
        http::read(socket, buffer, reply);
        return reply;
    };
    send("POST /probe HTTP/1.1\r\nHost: localhost\r\nContent-Length: 1\r\n\r\n");
    auto unauthorized = read();
    ASSERT_EQ(unauthorized.result(), http::status::unauthorized);
    ASSERT_TRUE(unauthorized.keep_alive());
    send("xGET /probe HTTP/1.1\r\nHost: localhost\r\nX-Progress-Secret: ok\r\n\r\n");
    EXPECT_EQ(read().result(), http::status::ok);
    send("POST /probe HTTP/1.1\r\nHost: localhost\r\nContent-Length: 4097\r\n\r\n");
    auto oversized = read();
    EXPECT_EQ(oversized.result(), http::status::payload_too_large);
    EXPECT_FALSE(oversized.keep_alive());
    char extra{};
    boost::system::error_code error;
    socket.read_some(asio::buffer(&extra, 1), error);
    EXPECT_EQ(error, asio::error::eof);
}
}
