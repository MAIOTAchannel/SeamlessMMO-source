#include <seamless/common/grpc_web.hpp>
#include <seamless/common/crypto.hpp>
#include <boost/url/parse.hpp>
#include <boost/url/pct_string_view.hpp>
#include <algorithm>
#include <charconv>
#include <limits>
#include <cstdint>

namespace seamless::common {
namespace {
enum class Format { binary, proto, text };
constexpr std::string_view content_type(Format format) {
    switch (format) {
    case Format::binary: return "application/grpc-web";
    case Format::proto: return "application/grpc-web+proto";
    case Format::text: return "application/grpc-web-text";
    }
    return {};
}
std::string_view strip(std::string_view text) {
    while (text.starts_with(' ') || text.starts_with('\t')) text.remove_prefix(1);
    while (text.ends_with(' ') || text.ends_with('\t')) text.remove_suffix(1);
    return text;
}
std::optional<Format> parse_format(std::string_view value) {
    value = strip(value.substr(0, value.find(';')));
    for (auto format : {Format::binary, Format::proto, Format::text})
        if (boost::beast::iequals(value, content_type(format))) return format;
    if (boost::beast::iequals(value, "application/grpc-web-text+proto")) return Format::text;
    return std::nullopt;
}
std::string frame(unsigned flags, std::string_view data) {
    if (data.size() > UINT32_MAX) throw std::length_error("gRPC frame too large");
    std::string result(5, '\0');
    result[0] = static_cast<char>(flags);
    for (unsigned i = 0; i < 4; ++i)
        result[i + 1] = static_cast<char>((data.size() >> (24 - 8 * i)) & 255);
    result += data;
    return result;
}
struct Frames {
    std::optional<std::string_view> message, trailers;
};
constexpr std::size_t frame_header_size = 5;
std::uint32_t frame_size(std::string_view body) {
    std::uint32_t size = 0;
    for (std::size_t i = 1; i < frame_header_size; ++i)
        size = (size << 8) | static_cast<unsigned char>(body[i]);
    return size;
}
std::optional<Frames> parse_frames(std::string_view body) {
    Frames frames;
    while (!body.empty()) {
        if (body.size() < frame_header_size || frames.trailers) return std::nullopt;
        const auto size = frame_size(body);
        if (size > body.size() - frame_header_size) return std::nullopt;
        if (body[0] == 0 && !frames.message) frames.message = body.substr(frame_header_size, size);
        else if (static_cast<unsigned char>(body[0]) == 0x80) frames.trailers = body.substr(frame_header_size, size);
        else return std::nullopt;
        body.remove_prefix(frame_header_size + static_cast<std::size_t>(size));
    }
    return frames;
}
GrpcStatus receive_limit_status() {
    return {8, "Received message exceeds the maximum configured message size.", true};
}
GrpcStatus read_request_frame(std::string_view body, const http::fields& headers,
                              std::string_view& message, std::size_t limit) {
    if (body.size() < frame_header_size) return {13, "Incomplete message.", true};
    if (body[0] != 0 && body[0] != 1) return grpc_handler_failure();
    const auto size = frame_size(body);
    if (size > limit) return receive_limit_status();
    if (size > body.size() - frame_header_size) return {13, "Incomplete message.", true};
    if (body[0] == 1) {
        if (headers["grpc-encoding"].empty())
            return {13, "Request did not include grpc-encoding value with compressed message.", true};
        return {3, "Invalid unary request frame"};
    }
    if (size < body.size() - frame_header_size)
        return {13, "Additional data after the message received.", true};
    message = body.substr(frame_header_size, size);
    return {};
}
std::optional<std::string> decode_text(std::string_view text) {
    // A text stream can contain padding between independently flushed chunks.
    std::string output;
    std::string_view::size_type start = 0;
    while (start < text.size()) {
        const auto pad = text.find('=', start);
        const auto end = pad == text.npos ? text.size() : start + ((pad - start) / 4 + 1) * 4;
        if (end > text.size()) return std::nullopt;
        auto bytes = base64_decode(text.substr(start, end - start));
        if (!bytes) return std::nullopt;
        output += *bytes;
        start = end;
    }
    return output;
}
std::string encode_status(std::string_view message, bool allow_space = false) {
    constexpr std::string_view hex = "0123456789ABCDEF";
    std::string out;
    for (const unsigned char byte : message) {
        if (byte >= (allow_space ? 32 : 33) && byte <= 126 && byte != '%') out += static_cast<char>(byte);
        else { out += '%'; out += hex[byte >> 4]; out += hex[byte & 15]; }
    }
    return out;
}
bool safe_field(std::string_view name, std::string_view value) {
    return !name.empty() && std::ranges::all_of(name, [](char ch) {
        return (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
               (ch >= '0' && ch <= '9') || std::string_view("!#$%&'*+-.^_`|~").find(ch) != std::string_view::npos;
    }) && std::ranges::none_of(value, [](unsigned char ch) {
        return (ch < 32 && ch != '\t') || ch == 127;
    });
}
std::optional<http::fields> parse_trailers(std::string_view value) {
    http::fields result;
    while (!value.empty()) {
        const auto line_end = value.find("\r\n");
        if (line_end == value.npos) return std::nullopt;
        const auto line = value.substr(0, line_end);
        const auto colon = line.find(':');
        if (colon == line.npos || !safe_field(line.substr(0, colon), line.substr(colon + 1)))
            return std::nullopt;
        result.insert(line.substr(0, colon), strip(line.substr(colon + 1)));
        value.remove_prefix(line_end + 2);
    }
    return result;
}
std::optional<GrpcStatus> parse_status(const http::fields& fields) {
    if (fields.count("grpc-status") != 1 || fields.count("grpc-message") > 1) return std::nullopt;
    const auto value = fields["grpc-status"];
    int code = 0;
    const auto parsed = std::from_chars(value.data(), value.data() + value.size(), code);
    if (parsed.ec != std::errc{} || parsed.ptr != value.data() + value.size() || code < 0 || code > 16)
        return std::nullopt;
    auto message = boost::urls::make_pct_string_view(fields["grpc-message"]);
    if (!message) return std::nullopt;
    boost::urls::encoding_opts options;
    options.space_as_plus = false;
    return GrpcStatus{code, message->decode(options)};
}
std::optional<std::chrono::nanoseconds> parse_timeout(std::string_view timeout) {
    if (timeout.size() < 2 || timeout.size() > 9) return std::nullopt;
    const auto unit = timeout.back();
    timeout.remove_suffix(1);
    unsigned number = 0;
    const auto parsed = std::from_chars(timeout.data(), timeout.data() + timeout.size(), number);
    if (parsed.ec != std::errc{} || parsed.ptr != timeout.data() + timeout.size()) return std::nullopt;
    using namespace std::chrono;
    switch (unit) {
    case 'H': return duration_cast<nanoseconds>(hours(std::min(number, 1000000u)));
    case 'M': return duration_cast<nanoseconds>(minutes(number));
    case 'S': return seconds(number);
    case 'm': return milliseconds(number);
    case 'u': return microseconds(number);
    case 'n': return nanoseconds(number);
    default: return std::nullopt;
    }
}
HttpResponse grpc_response(Format format, GrpcStatus status, std::string_view data, const GrpcContext& ctx) {
    if (status.code < 0 || status.code > 16) status = {13, "Invalid handler status"};
    if (status.trailers_only && status.code != 0) {
        auto result = response(http::status::ok, {}, content_type(format));
        result.set("grpc-status", std::to_string(status.code));
        if (!status.message.empty()) result.set("grpc-message", encode_status(status.message, true));
        return result;
    }
    std::string trailers = "grpc-status: " + std::to_string(status.code) + "\r\n";
    if (!status.message.empty()) trailers += "grpc-message: " + encode_status(status.message) + "\r\n";
    for (const auto& entry : ctx.trailers) {
        std::string name(entry.name_string());
        for (auto& ch : name) if (ch >= 'A' && ch <= 'Z') ch = static_cast<char>(ch + 32);
        if (name == "grpc-status" || name == "grpc-message" || !safe_field(name, entry.value())) continue;
        trailers += name + ": " + std::string(entry.value()) + "\r\n";
    }
    std::string body;
    if (status.code == 0) body = frame(0, data);
    body += frame(0x80, trailers);
    if (format == Format::text) body = base64_encode(body);
    auto result = response(http::status::ok, std::move(body), content_type(format));
    for (const auto& entry : ctx.response_headers) {
        const auto name = entry.name_string();
        if (entry.name() != http::field::content_type && entry.name() != http::field::content_length &&
            entry.name() != http::field::transfer_encoding && safe_field(name, entry.value()) &&
            !boost::beast::iequals(name, "grpc-status") && !boost::beast::iequals(name, "grpc-message"))
            result.insert(name, entry.value());
    }
    return result;
}
int http_status_to_grpc(unsigned status) {
    switch (status) {
    case 400: return 13;
    case 401: return 16;
    case 403: return 7;
    case 404: return 12;
    case 429: case 502: case 503: case 504: return 14;
    default: return 2;
    }
}
}
void GrpcCors::apply(const HttpRequest& request, HttpResponse& reply) const {
    const auto origin = request[http::field::origin];
    if (origin.empty() || !allow_origin || !allow_origin(origin)) return;
    reply.insert(http::field::vary, "Origin");
    reply.set(http::field::access_control_allow_origin, origin);
    if (allow_credentials) reply.set(http::field::access_control_allow_credentials, "true");
    if (request.method() == http::verb::options) {
        const auto requested = request[http::field::access_control_request_headers];
        reply.set(http::field::access_control_allow_methods, "POST");
        reply.set(http::field::access_control_allow_headers,
            allow_headers == "*" && !requested.empty() ? std::string_view(requested) : std::string_view(allow_headers));
        reply.insert(http::field::vary, "Access-Control-Request-Headers");
    } else reply.set(http::field::access_control_expose_headers, expose_headers);
}
void register_grpc_web(HttpServer& server, std::string path, GrpcHandler handler) {
    register_grpc_web(server, std::move(path), std::move(handler), {});
}
void register_grpc_web(HttpServer& server, std::string path, GrpcHandler handler, GrpcCors cors) {
    register_grpc_web(server, std::move(path), std::move(handler), std::move(cors), {});
}
void register_grpc_web(HttpServer& server, std::string path, GrpcHandler handler, GrpcCors cors,
                       GrpcReceiveOptions limits) {
    if (limits.max_message_size > (std::numeric_limits<std::size_t>::max() / 4) - 6 ||
        limits.max_message_size > INT_MAX)
        throw std::invalid_argument("Invalid gRPC receive limit");
    if (cors.allow_origin) server.route(http::verb::options, path, [cors](const auto& req, const auto&) {
        auto result = response(http::status::no_content);
        cors.apply(req, result);
        return result;
    });
    HttpRouteOptions route_options;
    // Independently padded text chunks can spend four wire bytes per decoded byte.
    // The extra byte lets the RPC layer distinguish the first oversized payload.
    route_options.body_limit = std::max(std::size_t{4096}, 4 * (limits.max_message_size + 6));
    route_options.body_limit_response = [cors](const HttpRequestHeader& header) {
        const auto input = parse_format(header[http::field::content_type]);
        if (!input) return response(http::status::payload_too_large);
        const auto output = parse_format(header[http::field::accept]).value_or(*input);
        GrpcContext ctx{header, {}, {}, {}, {}};
        auto reply = grpc_response(output, receive_limit_status(), {}, ctx);
        HttpRequest request;
        request.base() = header;
        cors.apply(request, reply);
        return reply;
    };
    server.route_with_options(http::verb::post, std::move(path),
        [handler = std::move(handler), cors = std::move(cors), limits]
        (const HttpRequest& req, const PathParameters&) {
        const auto input = parse_format(req[http::field::content_type]);
        if (!input) {
            auto unsupported = response(http::status::unsupported_media_type);
            cors.apply(req, unsupported);
            return unsupported;
        }
        const auto output = parse_format(req[http::field::accept]).value_or(*input);
        GrpcContext ctx{req.base(), {}, {}, {}, {}};
        if (const auto* connection = current_http_connection()) ctx.connection = *connection;
        std::optional<std::string> decoded;
        if (*input == Format::text) decoded = decode_text(req.body());
        GrpcStatus status;
        std::string message;
        if (req.count("grpc-timeout")) {
            const auto timeout = parse_timeout(req["grpc-timeout"]);
            if (!timeout) status = {3, "Invalid grpc-timeout"};
            else {
                const auto now = std::chrono::steady_clock::now();
                ctx.deadline = now + std::min(*timeout, std::chrono::steady_clock::time_point::max() - now);
            }
        }
        if (!status.code) {
            std::string_view request;
            status = *input == Format::text && !decoded ? grpc_handler_failure() :
                read_request_frame(decoded ? std::string_view(*decoded) : std::string_view(req.body()), req.base(), request, limits.max_message_size);
            if (!status.code && ctx.deadline && std::chrono::steady_clock::now() >= *ctx.deadline)
                status = {4, "Deadline exceeded"};
            if (!status.code) {
                try { status = handler(request, message, ctx); }
                catch (...) { status = grpc_handler_failure(); }
                if (ctx.deadline && std::chrono::steady_clock::now() >= *ctx.deadline)
                    status = {4, "Deadline exceeded"};
            }
        }
        auto reply = grpc_response(output, std::move(status), message, ctx);
        cors.apply(req, reply);
        return reply;
    }, std::move(route_options));
}
GrpcReply grpc_web_call(HttpCall call, std::string_view message, bool text) {
    if (call.cancellation.stop_requested()) return {{1, "Cancelled"}, {}, {}, {}};
    if (message.size() > UINT32_MAX) return {{8, "gRPC frame too large"}, {}, {}, {}};
    if (call.timeout.count() == 0) return {{4, "Deadline exceeded"}, {}, {}, {}};
    if (call.timeout < no_timeout) return {{3, "Invalid timeout"}, {}, {}, {}};
    call.method = http::verb::post;
    call.body = frame(0, message);
    if (text) call.body = base64_encode(call.body);
    const auto type = content_type(text ? Format::text : Format::proto);
    call.headers.set(http::field::content_type, type);
    call.headers.set(http::field::accept, type);
    call.headers.set("x-grpc-web", "1");
    if (call.send_grpc_timeout && call.timeout != no_timeout) {
        const auto millis = call.timeout.count();
        const auto timeout = millis <= 99999999 ? std::to_string(millis) + "m" :
            std::to_string(std::min((millis - 1) / 1000 + 1, std::int64_t{99999999})) + "S";
        call.headers.set("grpc-timeout", timeout);
    } else call.headers.erase("grpc-timeout");
    call.skip_non_success_body = false;
    auto http_result = http_request(call);
    if (http_result.error || !http_result.response) {
        if (http_result.error == boost::system::errc::operation_canceled)
            return {{1, "Cancelled"}, {}, {}, {}};
        const bool timeout_error = http_result.error == boost::system::errc::make_error_condition(boost::system::errc::timed_out);
        return {{timeout_error ? 4 : 14, http_result.error.message()}, {}, {}, {}};
    }
    auto& result = *http_result.response;
    GrpcReply reply{{13, "Invalid gRPC-Web response"}, {}, result.base(), {}};
    const auto format = parse_format(result[http::field::content_type]);
    if (result.result() != http::status::ok || !format) {
        reply.status = parse_status(reply.headers).value_or(
            GrpcStatus{http_status_to_grpc(result.result_int()), "Unexpected HTTP response"});
        return reply;
    }
    std::optional<std::string> decoded;
    if (*format == Format::text) {
        decoded = decode_text(result.body());
        if (!decoded) return reply;
    }
    const auto frames = parse_frames(decoded ? *decoded : result.body());
    if (!frames) return reply;
    if (frames->trailers) {
        auto trailers = parse_trailers(*frames->trailers);
        if (!trailers) return reply;
        reply.trailers = std::move(*trailers);
    } else if (frames->message) return reply;
    auto status = parse_status(frames->trailers ? reply.trailers : reply.headers);
    if (!status || (status->code == 0 && !frames->message)) return reply;
    reply.status = std::move(*status);
    if (frames->message) reply.message = std::string(*frames->message);
    return reply;
}
}
