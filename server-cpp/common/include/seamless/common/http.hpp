#pragma once
#include <boost/asio/ip/address.hpp>
#include <boost/beast/http.hpp>
#include <boost/json/value.hpp>
#include <chrono>
#include <cstdint>
#include <functional>
#include <map>
#include <memory>
#include <optional>
#include <string>
#include <stop_token>

namespace seamless::common {
namespace http = boost::beast::http;
using HttpRequest = http::request<http::string_body>;
using HttpResponse = http::response<http::string_body>;
using PathParameters = std::map<std::string, std::string, std::less<>>;
using HttpHandler = std::function<HttpResponse(const HttpRequest&, const PathParameters&)>;
using HttpMiddleware = std::function<std::optional<HttpResponse>(const HttpRequest&)>;
// 処理中の要求が届いた接続の情報。プロキシ信頼や IP 別の制限は、ヘッダではなくこの値を起点に判定する。
struct HttpConnectionInfo {
    boost::asio::ip::address remote_address;  // TCP の接続元。IPv4 射影の IPv6 は IPv4 に直してある
    unsigned short remote_port = 0;
    boost::asio::ip::address local_address;
    unsigned short local_port = 0;
    bool tls = false;  // このサーバー自身が TLS を終端した接続か
    std::stop_token cancellation{};
};
// ハンドラとミドルウェアの実行中だけ有効。それ以外で呼ぶと nullptr を返す。
const HttpConnectionInfo* current_http_connection() noexcept;
// ヘッダを読み終えた時点（本文を読む前）に呼ばれる。
// reject を返すと本文を待たずにその返信を送る。そのあと残りの本文を上限内で読み捨てられれば
// 接続は使い続ける。返信に Connection: close を付けた場合と、読み捨てに失敗した場合は閉じる。
// body_limit を返すと、その要求の本文上限を差し替える（経路ごとの上限に使う）。
// Content-Length が上限を超える要求は、本文を待たずに 413 を返して接続を閉じる。
struct HttpHeaderDecision {
    std::optional<HttpResponse> reject;
    std::optional<std::size_t> body_limit;
};
using HttpRequestHeader = http::request_header<>;
using HttpHeaderMiddleware = std::function<HttpHeaderDecision(const HttpRequestHeader&)>;
HttpResponse response(http::status status, std::string body = {}, std::string_view content_type = {});
struct HttpRouteInfo {
    http::verb method;
    std::string_view pattern;
    const PathParameters& parameters;
};
// Available in header middleware and full-request callbacks for a matched route.
const HttpRouteInfo* current_http_route() noexcept;
struct HttpRouteOptions {
    std::optional<std::size_t> body_limit;
    bool health_check = false;
    // Optional protocol-specific response when the wire body limit is exceeded.
    std::function<HttpResponse(const HttpRequestHeader&)> body_limit_response{};
};
struct HttpDataRate {
    std::size_t bytes_per_second = 240; // Zero disables this rate limit.
    std::chrono::milliseconds grace_period{5000};
};
struct HttpServerOptions {
    std::string address = "127.0.0.1";
    unsigned short port = 0;
    unsigned workers = 1;
    std::size_t body_limit = 1024 * 1024;
    std::string certificate_pem, private_key_pem;
    std::chrono::milliseconds tls_handshake_timeout{10000};
    std::chrono::milliseconds request_headers_timeout{30000};
    std::chrono::milliseconds keep_alive_timeout{130000};
    HttpDataRate min_request_body_rate;
    HttpDataRate min_response_rate;
    std::size_t max_request_line_size = 8192;
    std::size_t max_request_headers_size = 32768;
    std::size_t max_request_header_count = 100;
    std::optional<std::size_t> max_concurrent_connections;
    std::chrono::milliseconds shutdown_timeout{30000};
    unsigned handler_workers = 4;
    std::size_t handler_queue_limit = 128;
    // Total request-body bytes that waiting (not yet running) handler jobs may hold. Zero is unlimited.
    std::size_t handler_queue_bytes_limit = 0;
    unsigned health_workers = 2;
    std::size_t health_queue_limit = 16;
    bool track_request_cancellation = false;
    // Opt-in spare threads for synchronous callbacks waiting on application admission.
    // Additional threads are created on demand and retire once the queue drains.
    unsigned max_handler_workers = 0;
};
class HttpServer {
public:
    explicit HttpServer(HttpServerOptions options = {});
    ~HttpServer();
    void route(http::verb method, std::string pattern, HttpHandler handler);
    void route_with_options(http::verb method, std::string pattern, HttpHandler handler,
                            HttpRouteOptions options);
    void route_with_limit(http::verb method, std::string pattern, HttpHandler handler, std::size_t limit);
    void use(HttpMiddleware middleware);
    void use_header(HttpHeaderMiddleware middleware);
    unsigned short start();
    // Call stop from the owning thread. At the shutdown deadline remaining connections close.
    // A running synchronous callback may outlive stop(); give its captures shared ownership
    // or call wait_for_handlers() before destroying the objects it refers to.
    void stop();
    // Call after stop() if callbacks borrow service state. This can wait past the network deadline.
    void wait_for_handlers();
private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};
struct HttpCall {
    std::string url;
    http::verb method = http::verb::get;
    std::string body;
    http::fields headers;
    // no_timeout disables the transport timer, zero expires immediately,
    // and other negative values are invalid.
    std::chrono::milliseconds timeout{5000};
    std::size_t body_limit = 8 * 1024 * 1024;
    std::stop_token cancellation{};
    bool send_grpc_timeout{true}; // False suppresses the grpc-timeout header only.
    // Return non-2xx responses as soon as their headers arrive, with an empty body.
    // For chunked successes in this mode, count received payload bytes toward body_limit.
    bool skip_non_success_body{false};
};
inline constexpr std::chrono::milliseconds no_timeout{-1};
struct HttpResult {
    std::optional<HttpResponse> response;
    boost::system::error_code error;
    // Value of Content-Length from a valid response header, including on body_limit errors.
    // On body_limit, response retains the status and headers with an empty body.
    // A declaration above HttpCall::body_limit distinguishes a header-stage rejection.
    std::optional<std::uint64_t> declared_content_length{};
};
HttpResult http_request(const HttpCall& call);
HttpResult get_json(HttpCall call);
HttpResult post_json(HttpCall call, const boost::json::value& body);
class HttpClientPool {
public:
    explicit HttpClientPool(unsigned workers);
    HttpClientPool(unsigned workers, std::size_t queue_limit);
    ~HttpClientPool();
    // Full queues report no_buffer_space. Cancellation reports operation_canceled.
    // Rejection or queued cancellation may complete on the calling thread.
    void request(HttpCall call, std::function<void(HttpResult)> callback);
private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};
}
