#pragma once
#include <seamless/common/http.hpp>
#include <google/protobuf/message_lite.h>
#include <concepts>
#include <climits>

namespace seamless::common {
struct GrpcStatus {
    int code = 0;
    std::string message;
    // ASP.NET Core sends errors raised before writing a response in HTTP headers.
    bool trailers_only = false;
};
inline GrpcStatus grpc_handler_failure() { return {2, "Exception was thrown by handler.", true}; }
struct GrpcContext {
    const http::fields& metadata;
    http::fields response_headers;
    http::fields trailers;
    std::optional<std::chrono::steady_clock::time_point> deadline;
    // 接続の情報（TCP の接続元など）。HTTP サーバー経由の呼び出しでは必ず入る。
    std::optional<HttpConnectionInfo> connection;
};
struct GrpcReply {
    GrpcStatus status;
    std::optional<std::string> message;
    http::fields headers;
    http::fields trailers;
};
using GrpcHandler = std::function<GrpcStatus(std::string_view, std::string&, GrpcContext&)>;
void register_grpc_web(HttpServer& server, std::string path, GrpcHandler handler);
// Optional per-route policy for preflight and unary responses.
struct GrpcCors {
    std::function<bool(std::string_view)> allow_origin;
    std::string allow_headers = "*";
    std::string expose_headers = "grpc-status, grpc-message, grpc-encoding, grpc-accept-encoding";
    bool allow_credentials = false;
    void apply(const HttpRequest& request, HttpResponse& reply) const;
};
void register_grpc_web(HttpServer& server, std::string path, GrpcHandler handler, GrpcCors cors);
inline constexpr std::size_t grpc_default_max_receive_message_size = 4 * 1024 * 1024;
struct GrpcReceiveOptions {
    std::size_t max_message_size = grpc_default_max_receive_message_size;
};
void register_grpc_web(HttpServer& server, std::string path, GrpcHandler handler, GrpcCors cors,
                       GrpcReceiveOptions limits);
template <std::derived_from<google::protobuf::MessageLite> Request,
          std::derived_from<google::protobuf::MessageLite> Reply, class Function>
void register_grpc_unary(HttpServer& server, std::string path, Function handler,
                         GrpcCors cors, GrpcReceiveOptions limits) {
    register_grpc_web(server, std::move(path),
        [handler = std::move(handler)](std::string_view input, std::string& output, GrpcContext& ctx) {
            Request request;
            Reply reply;
            if (input.size() > static_cast<std::size_t>(INT_MAX) ||
                !request.ParseFromArray(input.data(), static_cast<int>(input.size())))
                return grpc_handler_failure();
            auto status = handler(request, reply, ctx);
            if (status.code == 0 && !reply.SerializeToString(&output))
                return GrpcStatus{13, "Could not serialize protobuf response"};
            return status;
        }, std::move(cors), limits);
}
template <std::derived_from<google::protobuf::MessageLite> Request,
          std::derived_from<google::protobuf::MessageLite> Reply, class Function>
void register_grpc_unary(HttpServer& server, std::string path, Function handler,
                         GrpcCors cors = {}) {
    register_grpc_unary<Request, Reply>(server, std::move(path), std::move(handler), std::move(cors), {});
}
GrpcReply grpc_web_call(HttpCall call, std::string_view message, bool text = false);
template <std::derived_from<google::protobuf::MessageLite> Request,
          std::derived_from<google::protobuf::MessageLite> Reply>
GrpcReply grpc_unary(HttpCall call, const Request& request, Reply& reply, bool text = false) {
    std::string wire;
    if (!request.SerializeToString(&wire)) return {{3, "Invalid protobuf message"}, {}, {}, {}};
    auto result = grpc_web_call(std::move(call), wire, text);
    if (result.status.code == 0 && (!result.message || !reply.ParseFromString(*result.message)))
        result.status = {13, "Invalid protobuf response"};
    return result;
}
}
