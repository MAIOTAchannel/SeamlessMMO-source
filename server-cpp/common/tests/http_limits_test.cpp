#include <seamless/common/crypto.hpp>
#include <seamless/common/grpc_web.hpp>
#include <seamless/common/http.hpp>
#include <boost/asio.hpp>
#include <gtest/gtest.h>
#include <array>
#include <atomic>
#include <future>
#include <filesystem>
#include <cstdio>
#include <cstdlib>
#include <openssl/pem.h>
#include <openssl/x509.h>
#include <poll.h>
#include <thread>

namespace seamless::common {
namespace {
namespace asio = boost::asio;
using asio::ip::tcp;
using namespace std::chrono_literals;
using Clock = std::chrono::steady_clock;

class RawPeer {
public:
    explicit RawPeer(unsigned short port, bool small_buffer = false) : socket_(io_) {
        socket_.open(tcp::v4());
        if (small_buffer) socket_.set_option(asio::socket_base::receive_buffer_size(1024));
        socket_.connect({asio::ip::make_address_v4("127.0.0.1"), port});
    }
    void send(std::string_view text) { asio::write(socket_, asio::buffer(text)); }
    std::string receive_until(std::string_view marker, std::chrono::milliseconds timeout = 1500ms) {
        const auto deadline = Clock::now() + timeout;
        std::string wire;
        while (wire.find(marker) == wire.npos && !closed_) {
            if (!receive(deadline, wire)) break;
        }
        return wire;
    }
    std::pair<bool, std::size_t> receive_to_close(std::chrono::milliseconds timeout = 2500ms) {
        const auto deadline = Clock::now() + timeout;
        std::size_t total = 0;
        while (!closed_) {
            std::string chunk;
            if (!receive(deadline, chunk)) break;
            total += chunk.size();
        }
        return {closed_, total};
    }
private:
    bool receive(Clock::time_point deadline, std::string& wire) {
        const auto remaining = std::chrono::ceil<std::chrono::milliseconds>(deadline - Clock::now());
        if (remaining <= 0ms) return false;
        pollfd descriptor{socket_.native_handle(), POLLIN, 0};
        if (::poll(&descriptor, 1, static_cast<int>(remaining.count())) <= 0) return false;
        std::array<char, 8192> buffer;
        boost::system::error_code ec;
        const auto size = socket_.read_some(asio::buffer(buffer), ec);
        if (ec) closed_ = true;
        else wire.append(buffer.data(), size);
        return !ec;
    }
    asio::io_context io_;
    tcp::socket socket_;
    bool closed_ = false;
};
HttpCall at(unsigned short port, std::string_view path) {
    HttpCall call;
    call.url = "http://127.0.0.1:" + std::to_string(port) + std::string(path);
    return call;
}
void ok_route(HttpServer& server) {
    server.route(http::verb::get, "/", [](const auto&, const auto&) { return response(http::status::ok); });
}
constexpr std::string_view get = "GET / HTTP/1.1\r\nHost: localhost\r\n\r\n";
constexpr std::string_view post = "POST / HTTP/1.1\r\nHost: localhost\r\nContent-Length: 20\r\n\r\n";
TEST(HttpLimits, KestrelHeaderLimits) {
    HttpServer server;
    ok_route(server);
    const auto port = server.start();
    const auto status = [port](std::string request) {
        RawPeer client(port);
        client.send(request);
        return client.receive_until("\r\n");
    };
    // ASP.NET Core 10 reference output from the interop fixture's `limits` mode.
    EXPECT_TRUE(status("GET /" + std::string(8192, 'x') + " HTTP/1.1\r\nHost: localhost\r\n\r\n")
                    .starts_with("HTTP/1.1 414 "));
    EXPECT_TRUE(status("GET / HTTP/1.1\r\nHost: localhost\r\nX-Large: " + std::string(32768, 'x') + "\r\n\r\n")
                    .starts_with("HTTP/1.1 431 "));
    for (const auto size : {8192u, 8193u}) {
        const auto wire = "GET /" + std::string(size - 16, 'x') + " HTTP/1.1\r\nHost: localhost\r\n\r\n";
        EXPECT_TRUE(status(wire).starts_with(size == 8192 ? "HTTP/1.1 404 " : "HTTP/1.1 414 "));
    }
    constexpr std::string_view prefix = "Host: localhost\r\nX-Test: ";
    for (const auto size : {32768u, 32769u}) {
        const auto wire = "GET / HTTP/1.1\r\n" + std::string(prefix) +
            std::string(size - prefix.size() - 2, 'x') + "\r\n\r\n";
        EXPECT_TRUE(status(wire).starts_with(size == 32768 ? "HTTP/1.1 200 " : "HTTP/1.1 431 "));
    }
    std::string headers = "GET / HTTP/1.1\r\nHost: localhost\r\n";
    for (int i = 0; i < 99; ++i) headers += "X-Test: x\r\n";
    EXPECT_TRUE(status(headers + "\r\n").starts_with("HTTP/1.1 200 "));
    EXPECT_TRUE(status(headers + "X-Test: x\r\n\r\n").starts_with("HTTP/1.1 431 "));
}
TEST(HttpLimits, HeaderTrickleBodyTrickleAndKeepAlive) {
    HttpServerOptions options;
    options.request_headers_timeout = 140ms;
    options.keep_alive_timeout = 175ms;
    options.min_request_body_rate = {1000, 180ms};
    HttpServer server(options);
    ok_route(server);
    const auto port = server.start();

    RawPeer header(port);
    header.send("GET ");
    std::this_thread::sleep_for(40ms);
    header.send("/");
    std::this_thread::sleep_for(40ms);
    header.send(" HTTP");
    EXPECT_TRUE(header.receive_until("\r\n").starts_with("HTTP/1.1 408 "));

    RawPeer body(port);
    body.send(post);
    for (int i = 0; i < 3; ++i) {
        std::this_thread::sleep_for(25ms);
        body.send("x");
    }
    EXPECT_TRUE(body.receive_until("\r\n").starts_with("HTTP/1.1 408 "));

    RawPeer idle(port);
    idle.send(get);
    ASSERT_TRUE(idle.receive_until("\r\n\r\n").starts_with("HTTP/1.1 200 "));
    EXPECT_TRUE(idle.receive_to_close(1200ms).first);
}
TEST(HttpLimits, IdleTlsHandshakeExpires) {
    // Generate disposable PEMs inside the CTest build directory.
    std::string directory = "./http-tls-XXXXXX";
    ASSERT_NE(::mkdtemp(directory.data()), nullptr);
    struct Cleanup {
        std::filesystem::path path;
        ~Cleanup() {
            std::error_code ignored;
            std::filesystem::remove(path / "key.pem", ignored);
            std::filesystem::remove(path / "cert.pem", ignored);
            std::filesystem::remove(path, ignored);
        }
    } cleanup{directory};
    const std::unique_ptr<EVP_PKEY, decltype(&EVP_PKEY_free)> key(
        EVP_PKEY_Q_keygen(nullptr, nullptr, "EC", "prime256v1"), EVP_PKEY_free);
    ASSERT_TRUE(key);
    const std::unique_ptr<X509, decltype(&X509_free)> certificate(X509_new(), X509_free);
    ASSERT_TRUE(certificate);
    ASSERT_TRUE(ASN1_INTEGER_set(X509_get_serialNumber(certificate.get()), 1));
    ASSERT_TRUE(X509_gmtime_adj(X509_getm_notBefore(certificate.get()), 0));
    ASSERT_TRUE(X509_gmtime_adj(X509_getm_notAfter(certificate.get()), 3600));
    ASSERT_TRUE(X509_set_pubkey(certificate.get(), key.get()));
    auto* name = X509_get_subject_name(certificate.get());
    ASSERT_TRUE(X509_NAME_add_entry_by_txt(name, "CN", MBSTRING_ASC,
        reinterpret_cast<const unsigned char*>("localhost"), -1, -1, 0));
    ASSERT_TRUE(X509_set_issuer_name(certificate.get(), name));
    ASSERT_GT(X509_sign(certificate.get(), key.get(), EVP_sha256()), 0);
    HttpServerOptions options;
    options.certificate_pem = directory + "/cert.pem";
    options.private_key_pem = directory + "/key.pem";
    options.tls_handshake_timeout = 90ms;
    {
        const auto close_file = [](std::FILE* file) { std::fclose(file); };
        const std::unique_ptr<std::FILE, decltype(close_file)> cert(std::fopen(options.certificate_pem.c_str(), "w"), close_file);
        const std::unique_ptr<std::FILE, decltype(close_file)> pem(std::fopen(options.private_key_pem.c_str(), "w"), close_file);
        ASSERT_TRUE(cert && pem);
        ASSERT_TRUE(PEM_write_X509(cert.get(), certificate.get()));
        ASSERT_TRUE(PEM_write_PrivateKey(pem.get(), key.get(), nullptr, nullptr, 0, nullptr, nullptr));
    }
    HttpServer server(options);
    RawPeer stalled(server.start());
    const auto start = Clock::now();
    EXPECT_TRUE(stalled.receive_to_close(1s).first);
    EXPECT_GE(Clock::now() - start, 40ms);
}
TEST(HttpLimits, ConcurrentConnectionsAndRouteLimit) {
    HttpServerOptions options;
    options.max_concurrent_connections = 1;
    HttpServer server(options);
    server.use_header([](const HttpRequestHeader& header) {
        if (header.method() == http::verb::post) {
            const auto* route = current_http_route();
            EXPECT_NE(route, nullptr);
            if (route) {
                EXPECT_EQ(route->pattern, "/api/{id}/lease");
                EXPECT_EQ(route->method, http::verb::post);
                EXPECT_EQ(route->parameters.at("id"), "zone");
            }
            EXPECT_NE(current_http_connection(), nullptr);
        }
        return HttpHeaderDecision{};
    });
    server.route_with_limit(http::verb::post, "/api/{id}/lease", [](const auto&, const PathParameters& params) {
        EXPECT_EQ(current_http_route()->parameters.at("id"), params.at("id"));
        return response(http::status::ok);
    }, 4);
    const auto port = server.start();
    RawPeer first(port);
    first.send("POST /%61PI/%7Aone/LeAse/ HTTP/1.1\r\nHost: localhost\r\nContent-Length: 4\r\n\r\n1234");
    EXPECT_TRUE(first.receive_until("\r\n\r\n").starts_with("HTTP/1.1 200 "));
    RawPeer overflow(port);
    EXPECT_TRUE(overflow.receive_to_close().first);
    first.send("POST /%61PI/%7Aone/LeAse/ HTTP/1.1\r\nHost: localhost\r\nContent-Length: 5\r\n\r\n");
    EXPECT_TRUE(first.receive_until("\r\n\r\n").starts_with("HTTP/1.1 413 "));
}
TEST(HttpLimits, ResponseRateAndShutdownBoundBlockedWrites) {
    constexpr std::size_t reply_size = 12 * 1024 * 1024;
    for (const bool stop_first : {false, true}) {
        HttpServerOptions options;
        options.min_response_rate = {10000, stop_first ? 5s : 180ms};
        options.shutdown_timeout = 150ms;
        auto started = std::make_shared<std::promise<void>>();
        auto done = started->get_future();
        HttpServer server(options);
        server.route(http::verb::get, "/large", [started](const auto&, const auto&) {
            auto result = response(http::status::ok, std::string(reply_size, 'x'));
            started->set_value();
            return result;
        });
        RawPeer client(server.start(), true);
        client.send("GET /large HTTP/1.1\r\nHost: localhost\r\n\r\n");
        ASSERT_EQ(done.wait_for(2s), std::future_status::ready);
        ASSERT_TRUE(client.receive_until("\r\n\r\n").starts_with("HTTP/1.1 200 "));
        if (stop_first) {
            const auto start = Clock::now();
            server.stop();
            EXPECT_LT(Clock::now() - start, 1s);
        } else {
            std::this_thread::sleep_for(450ms);
        }
        auto [closed, received] = client.receive_to_close();
        EXPECT_TRUE(closed);
        EXPECT_LT(received, reply_size);
    }
}
TEST(HttpLimits, HandlerIsolationOverloadAndShutdownDeadline) {
    HttpServerOptions options;
    options.workers = 1;
    options.handler_workers = 1;
    options.handler_queue_limit = 0;
    options.shutdown_timeout = 120ms;
    HttpServer server(options);
    ok_route(server);
    auto entered = std::make_shared<std::promise<void>>();
    auto started = entered->get_future();
    std::promise<void> finish;
    const auto gate = finish.get_future().share();
    server.route(http::verb::get, "/blocked", [entered, gate](const auto&, const auto&) {
        EXPECT_NE(current_http_connection(), nullptr);
        entered->set_value();
        gate.wait();
        return response(http::status::ok);
    });
    const auto port = server.start();
    RawPeer blocked(port);
    blocked.send("GET /blocked HTTP/1.1\r\nHost: localhost\r\n\r\n");
    EXPECT_EQ(started.wait_for(2s), std::future_status::ready);
    auto health = http_request(at(port, "/"));
    EXPECT_TRUE(health.response && health.response->result() == http::status::ok);
    auto overloaded = http_request(at(port, "/blocked"));
    EXPECT_TRUE(overloaded.response && overloaded.response->result() == http::status::service_unavailable);
    const auto start = Clock::now();
    server.stop();
    EXPECT_LT(Clock::now() - start, 1s);
    EXPECT_TRUE(blocked.receive_to_close().first);
    finish.set_value();
    server.wait_for_handlers();
}
TEST(HttpLimits, WaitingHandlerBodiesShareAByteBudget) {
    HttpServerOptions options;
    options.workers = 2;
    options.handler_workers = 1;
    options.handler_queue_limit = 16;
    options.handler_queue_bytes_limit = 10;
    HttpServer server(options);
    auto entered = std::make_shared<std::promise<void>>();
    auto started = entered->get_future();
    std::promise<void> finish;
    const auto gate = finish.get_future().share();
    server.route(http::verb::get, "/blocked", [entered, gate](const auto&, const auto&) {
        entered->set_value();
        gate.wait();
        return response(http::status::ok);
    });
    server.route(http::verb::post, "/", [](const auto&, const auto&) { return response(http::status::ok); });
    const auto port = server.start();
    RawPeer blocked(port);
    blocked.send("GET /blocked HTTP/1.1\r\nHost: localhost\r\n\r\n");
    ASSERT_EQ(started.wait_for(2s), std::future_status::ready);
    // Two eight-byte bodies arrive behind the running handler. The budget of ten holds one of them.
    RawPeer first(port), second(port);
    constexpr std::string_view body = "POST / HTTP/1.1\r\nHost: localhost\r\nContent-Length: 8\r\n\r\n12345678";
    first.send(body);
    second.send(body);
    std::this_thread::sleep_for(300ms);
    finish.set_value();
    const std::string replies[]{first.receive_until("\r\n"), second.receive_until("\r\n")};
    EXPECT_EQ(std::ranges::count_if(replies, [](const auto& line) { return line.starts_with("HTTP/1.1 200 "); }), 1);
    EXPECT_EQ(std::ranges::count_if(replies, [](const auto& line) { return line.starts_with("HTTP/1.1 503 "); }), 1);
    EXPECT_TRUE(blocked.receive_until("\r\n").starts_with("HTTP/1.1 200 "));
}
TEST(HttpLimits, PipelinedRepliesStayInRequestOrder) {
    HttpServer server;
    server.route(http::verb::get, "/{item}", [](const auto&, const auto& params) {
        return response(http::status::ok, params.at("item"));
    });
    RawPeer peer(server.start());
    peer.send("GET /first HTTP/1.1\r\nHost: localhost\r\n\r\n"
              "GET /second HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
    const auto wire = peer.receive_until("second");
    ASSERT_NE(wire.find("first"), std::string::npos);
    ASSERT_NE(wire.find("second"), std::string::npos);
    EXPECT_LT(wire.find("first"), wire.find("second"));
}
TEST(HttpLimits, RpcDecodedBoundaryAndWireOverflow) {
    HttpServer server;
    register_grpc_web(server, "/grpc", [](std::string_view, std::string&, GrpcContext&) { return GrpcStatus{}; });
    register_grpc_web(server, "/small", [](std::string_view, std::string&, GrpcContext&) { return GrpcStatus{}; },
                      {}, GrpcReceiveOptions{4});
    const auto port = server.start();
    for (const auto format_text : {false, true}) {
        for (const auto& [path, limit] : {std::pair{"/small", 4u}, std::pair{"/grpc", 4194304u}}) {
            auto call = at(port, path);
            call.timeout = 20s;
            const auto accepted = grpc_web_call(call, std::string(limit, 'x'), format_text);
            EXPECT_EQ(accepted.status.code, 0) << accepted.status.message;
            for (const auto size : {limit + 1, limit + 4096}) {
                const auto rejected = grpc_web_call(call, std::string(size, 'x'), format_text);
                EXPECT_EQ(rejected.status.code, 8);
                EXPECT_EQ(rejected.status.message, "Received message exceeds the maximum configured message size.");
            }
        }
    }
}
TEST(HttpLimits, RpcNoDeadlineWithAndWithoutTransportTimeout) {
    HttpServer server;
    register_grpc_web(server, "/grpc", [](auto, auto&, GrpcContext& ctx) {
        if (ctx.metadata.count("grpc-timeout") || ctx.deadline) return GrpcStatus{3, "Unexpected timeout"};
        return GrpcStatus{};
    });
    register_grpc_web(server, "/slow", [](auto, auto&, auto&) {
        std::this_thread::sleep_for(100ms);
        return GrpcStatus{};
    });
    const auto port = server.start();
    auto call = at(port, "/grpc");
    call.send_grpc_timeout = false;
    call.headers.set("grpc-timeout", "1n");
    EXPECT_EQ(grpc_web_call(call, "").status.code, 0);
    call.timeout = no_timeout;
    EXPECT_EQ(grpc_web_call(call, "").status.code, 0);
    call = at(port, "/slow");
    call.timeout = 20ms;
    call.send_grpc_timeout = false;
    EXPECT_EQ(grpc_web_call(call, "").status.code, 4);
}
class StalledPeer {
public:
    explicit StalledPeer(std::string_view wire = {}, bool read_request = true, std::string_view payload = {})
        : acceptor_(io_, {asio::ip::make_address_v4("127.0.0.1"), 0}),
          ready_(arrived_.get_future()), stop_(release_.get_future()), payload_ready_(send_payload_.get_future()),
          thread_([this, wire, read_request, payload] {
              pollfd interest{acceptor_.native_handle(), POLLIN, 0};
              if (::poll(&interest, 1, 3000) <= 0) return;
              tcp::socket socket(io_);
              boost::system::error_code ec;
              acceptor_.accept(socket, ec);
              if (ec) return;
              if (read_request) {
                  asio::streambuf headers;
                  asio::read_until(socket, headers, "\r\n\r\n", ec);
                  if (ec) return;
              }
              if (!wire.empty()) {
                  asio::write(socket, asio::buffer(wire), ec);
                  if (ec) return;
              }
              arrived_.set_value();
              payload_ready_.wait();
              if (send_ && !payload.empty()) asio::write(socket, asio::buffer(payload), ec);
              stop_.wait();
          }) {}
    ~StalledPeer() {
        if (!send_) send_payload_.set_value();
        release_.set_value();
    }
    void send_payload() {
        send_ = true;
        send_payload_.set_value();
    }
    unsigned short port() const { return acceptor_.local_endpoint().port(); }
    bool arrived() { return ready_.wait_for(3s) == std::future_status::ready; }
private:
    asio::io_context io_;
    tcp::acceptor acceptor_;
    std::promise<void> arrived_, release_, send_payload_;
    std::future<void> ready_, stop_, payload_ready_;
    bool send_ = false;
    std::jthread thread_;
};

// .NET 10 HttpClient with ResponseHeadersRead and the Gateway's 1 MiB streamed cap
// produced HttpStatus, ContentLengthTooLarge and BodyTooLarge for these wire responses.
TEST(HttpLimits, NonSuccessCanReturnFromHeadersWithoutReadingBody) {
    constexpr std::string_view wire =
        "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 1048577\r\nX-Probe: header\r\n\r\n";
    StalledPeer peer(wire);
    auto call = at(peer.port(), "/");
    call.body_limit = 1024 * 1024;
    call.skip_non_success_body = true;
    const auto result = get_json(call);
    ASSERT_FALSE(result.error);
    ASSERT_TRUE(result.response);
    EXPECT_EQ(result.response->result(), http::status::service_unavailable);
    EXPECT_EQ((*result.response)["X-Probe"], "header");
    EXPECT_TRUE(result.response->body().empty());
    EXPECT_EQ(result.declared_content_length, 1048577u);

    StalledPeer legacy_peer("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 5\r\n\r\n");
    call.url = at(legacy_peer.port(), "/").url;
    call.skip_non_success_body = false;
    call.timeout = 120ms;
    const auto legacy = http_request(call);
    EXPECT_EQ(legacy.error, asio::error::timed_out);
    EXPECT_FALSE(legacy.response);
    EXPECT_EQ(legacy.declared_content_length, 5u);
}
TEST(HttpLimits, OversizedDeclaredLengthReturnsFromHeaders) {
    StalledPeer peer("HTTP/1.1 200 OK\r\nContent-Length: 1048577\r\nX-Probe: header\r\n\r\n");
    auto call = at(peer.port(), "/");
    call.body_limit = 1024 * 1024;
    call.skip_non_success_body = true;
    const auto result = http_request(call);
    EXPECT_EQ(result.error, http::error::body_limit);
    ASSERT_TRUE(result.response);
    EXPECT_EQ(result.response->result(), http::status::ok);
    EXPECT_EQ((*result.response)["X-Probe"], "header");
    EXPECT_TRUE(result.response->body().empty());
    ASSERT_TRUE(result.declared_content_length);
    EXPECT_GT(*result.declared_content_length, call.body_limit);
}
TEST(HttpLimits, OversizedChunkIsRejectedOnlyAfterPayloadArrives) {
    const std::string payload(1048577, 'x');
    StalledPeer peer("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nX-Probe: header\r\n\r\n100001\r\n",
                     true, payload);
    auto call = at(peer.port(), "/");
    call.body_limit = 1024 * 1024;
    call.skip_non_success_body = true;
    auto request = std::async(std::launch::async, [call] { return http_request(call); });
    EXPECT_TRUE(peer.arrived());
    EXPECT_EQ(request.wait_for(80ms), std::future_status::timeout);
    peer.send_payload();
    ASSERT_EQ(request.wait_for(2s), std::future_status::ready);
    const auto result = request.get();
    EXPECT_EQ(result.error, http::error::body_limit);
    ASSERT_TRUE(result.response);
    EXPECT_EQ(result.response->result(), http::status::ok);
    EXPECT_EQ((*result.response)["X-Probe"], "header");
    EXPECT_TRUE(result.response->body().empty());
    EXPECT_FALSE(result.declared_content_length);
}
TEST(HttpLimits, GrpcWebRetainsTransportBodyLimitError) {
    StalledPeer peer("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 8\r\nGrpc-Status: 7\r\n\r\n");
    auto call = at(peer.port(), "/");
    call.body_limit = 4;
    call.skip_non_success_body = true;
    const auto result = grpc_web_call(call, "");
    EXPECT_EQ(result.status.code, 14);
    EXPECT_EQ(result.status.message, make_error_code(http::error::body_limit).message());
}

TEST(HttpLimits, CancelConnectToFullListenQueue) {
    asio::io_context io;
    tcp::acceptor acceptor(io);
    const auto address = asio::ip::make_address_v4("127.0.0.1");
    acceptor.open(tcp::v4());
    acceptor.bind({address, 0});
    acceptor.listen(0);
    const auto endpoint = acceptor.local_endpoint();
    tcp::socket queued(io);
    queued.connect(endpoint);
    std::stop_source stop;
    auto call = at(endpoint.port(), "/");
    call.timeout = no_timeout;
    call.cancellation = stop.get_token();
    auto result = std::async(std::launch::async, [call] { return http_request(call); });
    EXPECT_EQ(result.wait_for(50ms), std::future_status::timeout);
    stop.request_stop();
    ASSERT_EQ(result.wait_for(1s), std::future_status::ready);
    EXPECT_EQ(result.get().error, boost::system::errc::operation_canceled);
}
TEST(HttpLimits, CancelWhileWaitingForTlsSendHeadersAndBody) {
    for (const int stage : {0, 1, 2, 3}) {
        StalledPeer peer(stage == 2 ? "HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\na" : "", stage == 1 || stage == 2);
        auto call = at(peer.port(), "/");
        if (!stage) call.url.replace(0, 4, "https");
        if (stage == 3) {
            call.method = http::verb::post;
            call.body.resize(12 * 1024 * 1024, 'x');
        }
        std::stop_source stop;
        call.cancellation = stop.get_token();
        call.timeout = no_timeout;
        auto result = std::async(std::launch::async, [call] { return call.method == http::verb::post ? http_request(call) : get_json(call); });
        EXPECT_TRUE(peer.arrived());
        if (stage == 3) {
            EXPECT_EQ(result.wait_for(60ms), std::future_status::timeout);
        }
        stop.request_stop();
        ASSERT_EQ(result.wait_for(1s), std::future_status::ready);
        EXPECT_EQ(result.get().error, boost::system::errc::operation_canceled);
    }
    HttpCall invalid;
    invalid.timeout = -2ms;
    EXPECT_EQ(http_request(invalid).error, boost::system::errc::invalid_argument);
    invalid.timeout = 0ms;
    EXPECT_EQ(http_request(invalid).error, asio::error::timed_out);
    std::stop_source stopped;
    stopped.request_stop();
    invalid.cancellation = stopped.get_token();
    EXPECT_EQ(grpc_web_call(invalid, "").status.code, 1);
}
TEST(HttpLimits, PoolBoundsAndCancelsUnlimitedActiveAndQueuedCallsAtStop) {
    StalledPeer peer;
    auto pending = at(peer.port(), "/");
    pending.timeout = no_timeout;
    std::array<std::promise<HttpResult>, 4> results;
    std::array<std::future<HttpResult>, 4> futures;
    for (std::size_t i = 0; i < results.size(); ++i) futures[i] = results[i].get_future();
    std::atomic<unsigned> callbacks = 0;
    {
        HttpClientPool pool(1, 1);
        const auto submit = [&](HttpCall call, std::size_t slot) {
            pool.request(std::move(call), [&, slot](HttpResult result) {
                ++callbacks;
                results[slot].set_value(std::move(result));
            });
        };
        submit(pending, 0);
        EXPECT_TRUE(peer.arrived());
        std::stop_source queued_cancel;
        auto cancelable = pending;
        cancelable.cancellation = queued_cancel.get_token();
        submit(cancelable, 1);
        submit(pending, 2);
        ASSERT_EQ(futures[2].wait_for(1s), std::future_status::ready);
        EXPECT_EQ(futures[2].get().error, boost::system::errc::no_buffer_space);
        queued_cancel.request_stop();
        ASSERT_EQ(futures[1].wait_for(1s), std::future_status::ready);
        EXPECT_EQ(futures[1].get().error, boost::system::errc::operation_canceled);
        submit(pending, 3);
    }
    EXPECT_EQ(callbacks, 4u);
    for (const auto index : {0u, 3u}) {
        ASSERT_EQ(futures[index].wait_for(1s), std::future_status::ready);
        EXPECT_EQ(futures[index].get().error, boost::system::errc::operation_canceled);
    }
}
TEST(HttpLimits, PoolShutdownWaitsForConcurrentQueuedCancellationCallback) {
    StalledPeer peer;
    auto call = at(peer.port(), "/");
    call.timeout = no_timeout;
    auto pool = std::make_unique<HttpClientPool>(1, 1);
    pool->request(call, [](HttpResult result) {
        EXPECT_EQ(result.error, boost::system::errc::operation_canceled);
    });
    ASSERT_TRUE(peer.arrived());

    std::promise<void> entered, release, finished;
    auto callback_entered = entered.get_future();
    auto callback_release = release.get_future();
    auto callback_finished = finished.get_future();
    std::stop_source stop;
    call.cancellation = stop.get_token();
    pool->request(call, [&](HttpResult result) {
        EXPECT_EQ(result.error, boost::system::errc::operation_canceled);
        entered.set_value();
        callback_release.wait();
        finished.set_value();
    });
    std::jthread cancel([&] { stop.request_stop(); });
    EXPECT_EQ(callback_entered.wait_for(1s), std::future_status::ready);
    auto shutdown = std::async(std::launch::async, [pool = std::move(pool)]() mutable { pool.reset(); });
    EXPECT_EQ(shutdown.wait_for(60ms), std::future_status::timeout);
    release.set_value();
    ASSERT_EQ(shutdown.wait_for(1s), std::future_status::ready);
    shutdown.get();
    EXPECT_EQ(callback_finished.wait_for(0ms), std::future_status::ready);
}
TEST(HttpLimits, ClientCancellationCompletionRaceRunsOneCallbackPerCall) {
    HttpServer server;
    ok_route(server);
    auto call = at(server.start(), "/");
    call.url.replace(7, 9, "localhost"); // Also exercises the asynchronous DNS executor.
    call.timeout = no_timeout;
    constexpr std::size_t calls = 24;
    std::array<std::atomic<unsigned>, calls> counts{};
    std::array<std::stop_source, calls> cancellation;
    {
        HttpClientPool pool(4, calls);
        for (std::size_t i = 0; i < calls; ++i) {
            call.cancellation = cancellation[i].get_token();
            pool.request(call, [&, i](HttpResult result) {
                EXPECT_TRUE(result.response || result.error == boost::system::errc::operation_canceled);
                ++counts[i];
            });
        }
        std::jthread race([&] {
            for (auto& source : cancellation) source.request_stop();
        });
    }
    for (const auto& count : counts) EXPECT_EQ(count, 1u);
}
}
}
