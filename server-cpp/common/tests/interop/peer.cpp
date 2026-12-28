#include <seamless/common/grpc_web.hpp>
#include <seamless/common/shutdown.hpp>
#include <google/protobuf/wrappers.pb.h>
#include <cstdlib>
#include <fstream>
#include <iostream>

using namespace seamless::common;
using Message = google::protobuf::StringValue;
int main(int argc, char** argv) {
    if (argc != 3) return 2;
    constexpr auto path = "/seamless.test.Echo/Unary";
    if (std::string_view(argv[1]) == "serve") {
        ShutdownSignal signal;
        HttpServerOptions options;
        if (const char* cert = std::getenv("COMMON_TEST_CERT")) options.certificate_pem = cert;
        if (const char* key = std::getenv("COMMON_TEST_KEY")) options.private_key_pem = key;
        const bool tls = !options.certificate_pem.empty();
        HttpServer server(std::move(options));
        register_grpc_unary<Message, Message>(server, path,
            [](const Message& request, Message& reply, GrpcContext& ctx) {
                if (ctx.metadata["test-meta"] != "request") return GrpcStatus{3, "Missing metadata"};
                if (request.value() == "error") return GrpcStatus{7, "拒否 + %"};
                if (!ctx.deadline) return GrpcStatus{3, "Missing deadline"};
                ctx.response_headers.set("test-meta", "response");
                ctx.trailers.set("test-trailer", "end");
                reply = request;
                return GrpcStatus{};
            });
        const auto port = server.start();
        { std::ofstream output(argv[2]); output << (tls ? "https" : "http") << "://127.0.0.1:" << port; }
        signal.wait();
        return 0;
    }
    HttpCall call;
    call.url = std::string(argv[2]) + path;
    call.headers.set("test-meta", "request");
    for (const bool text : {false, true}) {
        Message request, reply;
        request.set_value("雪");
        const auto result = grpc_unary(call, request, reply, text);
        if (result.status.code || reply.value() != request.value() ||
            result.headers["test-meta"] != "response" || result.trailers["test-trailer"] != "end") {
            std::cerr << result.status.code << " " << result.status.message << '\n';
            return 1;
        }
        request.set_value("error");
        const auto failure = grpc_unary(call, request, reply, text);
        if (failure.status.code != 7 || failure.status.message != "拒否 + %") {
            std::cerr << failure.status.code << " " << failure.status.message << '\n';
            return 1;
        }
        std::cout << "C++ to C# " << (text ? "text" : "binary") << ": OK\n";
    }
}
