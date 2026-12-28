#include <seamless/common/grpc_web.hpp>
#include <google/protobuf/wrappers.pb.h>
#include <gtest/gtest.h>

namespace seamless::common {
namespace {
using Message = google::protobuf::StringValue;

TEST(GrpcWebAspNetCompatibility, ProtocolErrorsAreTrailersOnly) {
    HttpServer server;
    register_grpc_unary<Message, Message>(server, "/test", [](const auto&, auto&, auto&) {
        ADD_FAILURE() << "Malformed requests must not reach the RPC";
        return GrpcStatus{};
    });
    const auto port = server.start();
    HttpCall call;
    call.url = "http://127.0.0.1:" + std::to_string(port) + "/test";
    call.method = http::verb::post;
    call.headers.set(http::field::content_type, "application/grpc-web");

    struct Example {
        std::string_view bytes;
        const char* code;
        const char* message;
    };
    using namespace std::string_view_literals;
    // Raw HTTP/1.1 POSTs against the .NET Auth Login endpoint returned HTTP 200,
    // Content-Length: 0 and the status/message headers below. Before the change
    // common returned status 3 in a body trailer, with Invalid unary request frame
    // or Invalid protobuf message as the detail.
    const Example cases[] = {
        {"", "13", "Incomplete message."},
        {"\0"sv, "13", "Incomplete message."},
        {"\0\0\0\0\2x"sv, "13", "Incomplete message."},
        {"\0\0\0\0\0\0\0\0\0\0"sv, "13", "Additional data after the message received."},
        {"\1\0\0\0\0"sv, "13", "Request did not include grpc-encoding value with compressed message."},
        {"\2\0\0\0\0"sv, "2", "Exception was thrown by handler."},
        {"\0\0\0\0\1\x0f"sv, "2", "Exception was thrown by handler."},
    };
    for (const auto& [bytes, code, message] : cases) {
        SCOPED_TRACE(message);
        call.body = bytes;
        const auto reply = http_request(call);
        ASSERT_TRUE(reply.response);
        EXPECT_EQ(reply.response->result(), http::status::ok);
        EXPECT_EQ((*reply.response)[http::field::content_type], "application/grpc-web");
        EXPECT_EQ((*reply.response)[http::field::content_length], "0");
        EXPECT_EQ((*reply.response)["grpc-status"], code);
        EXPECT_EQ((*reply.response)["grpc-message"], message);
        EXPECT_TRUE(reply.response->body().empty());
    }
}

TEST(GrpcWebAspNetCompatibility, ClientReadsThrownHandlerStatusFromHeaders) {
    HttpServer server;
    register_grpc_web(server, "/test", [](auto, auto&, auto&) -> GrpcStatus {
        throw std::runtime_error("Handler exception detail must stay private");
    });
    HttpCall call;
    call.url = "http://127.0.0.1:" + std::to_string(server.start()) + "/test";
    for (const bool text : {false, true}) {
        const auto reply = grpc_web_call(call, "", text);
        EXPECT_EQ(reply.status.code, 2);
        EXPECT_EQ(reply.status.message, "Exception was thrown by handler.");
        EXPECT_EQ(reply.headers["grpc-status"], "2");
        EXPECT_FALSE(reply.message);
        EXPECT_EQ(reply.trailers.begin(), reply.trailers.end());
    }
}
}
}
