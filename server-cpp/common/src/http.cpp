#include <array>
#include <poll.h>
#include <seamless/common/http.hpp>
#include <boost/asio.hpp>
#include <boost/asio/ssl.hpp>
#include <boost/beast/core.hpp>
#include <boost/beast/ssl.hpp>
#include <boost/json/serialize.hpp>
#include <boost/url/parse.hpp>
#include <boost/url/pct_string_view.hpp>
#include <openssl/ssl.h>
#include <algorithm>
#include <atomic>
#include <set>
#include <condition_variable>
#include <mutex>
#include <deque>
#include <thread>
#include <vector>

namespace seamless::common {
namespace asio = boost::asio;
namespace ssl = asio::ssl;
namespace beast = boost::beast;
using tcp = asio::ip::tcp;
using Error = boost::system::error_code;

HttpResponse response(http::status status, std::string body, std::string_view content_type) {
    HttpResponse result(status, 11);
    result.body() = std::move(body);
    if (!content_type.empty()) result.set(http::field::content_type, content_type);
    result.prepare_payload();
    return result;
}

namespace {
std::vector<std::string_view> path_segments(std::string_view path) {
    std::vector<std::string_view> result;
    while (true) {
        const auto slash = path.find('/');
        result.push_back(path.substr(0, slash));
        if (slash == path.npos) return result;
        path.remove_prefix(slash + 1);
    }
}
}
namespace {
using Clock = std::chrono::steady_clock;
using namespace std::chrono_literals;
thread_local const HttpRouteInfo* active_route = nullptr;
thread_local const HttpConnectionInfo* active_connection = nullptr;
struct ConnectionScope {
    explicit ConnectionScope(const HttpConnectionInfo& info, const HttpRouteInfo* route)
        : previous(active_connection), previous_route(active_route) { active_connection = &info; active_route = route; }
    ~ConnectionScope() { active_connection = previous; active_route = previous_route; }
    ConnectionScope(const ConnectionScope&) = delete;
    ConnectionScope& operator=(const ConnectionScope&) = delete;
    const HttpConnectionInfo* previous;
    const HttpRouteInfo* previous_route;
};
boost::asio::ip::address normalize_address(const boost::asio::ip::address& address) {
    if (address.is_v6() && address.to_v6().is_v4_mapped())
        return boost::asio::ip::make_address_v4(boost::asio::ip::v4_mapped, address.to_v6());
    return address;
}
}
const HttpConnectionInfo* current_http_connection() noexcept { return active_connection; }
const HttpRouteInfo* current_http_route() noexcept { return active_route; }
namespace {
struct Route {
    http::verb method;
    std::string pattern;
    HttpHandler handler;
    HttpRouteOptions options;
};
struct Match {
    const Route* route = nullptr;
    PathParameters parameters;
    http::status miss = http::status::not_found;
    std::string allow;
    std::optional<HttpRouteInfo> info() const {
        if (!route) return std::nullopt;
        return HttpRouteInfo{route->method, route->pattern, parameters};
    }
};
struct RequestHandlers {
    std::vector<Route> routes;
    std::vector<HttpMiddleware> middleware;
    std::vector<HttpHeaderMiddleware> header_middleware;
    Match match(const HttpRequestHeader& req) const {
        const auto target = boost::urls::parse_origin_form(req.target());
        if (!target) return {nullptr, {}, http::status::bad_request, {}};
        // 経路の照合は ASP.NET Core に合わせる: 末尾のスラッシュ 1 つは無視し、
        // 各区間はパーセント復号してから、ASCII の大文字小文字を区別せずに比べる。
        auto path = path_segments(target->encoded_path());
        if (path.size() > 2 && path.back().empty()) path.pop_back();
        std::vector<std::string> decoded_path;
        decoded_path.reserve(path.size());
        for (const auto segment : path) {
            const auto view = boost::urls::make_pct_string_view(segment);
            if (!view) return {nullptr, {}, http::status::bad_request, {}};
            decoded_path.push_back(view->decode());
        }
        std::vector<std::string> allowed;
        for (const auto& route : routes) {
            const auto pattern = path_segments(route.pattern);
            if (pattern.size() != path.size()) continue;
            PathParameters params;
            bool matched = true;
            for (std::size_t i = 0; i < path.size(); ++i) {
                const auto segment = pattern[i];
                if (segment.size() > 2 && segment.front() == '{' && segment.back() == '}' && !path[i].empty()) {
                    params.emplace(segment.substr(1, segment.size() - 2), decoded_path[i]);
                } else if (!boost::beast::iequals(segment, decoded_path[i])) {
                    matched = false;
                    break;
                }
            }
            if (!matched) continue;
            if (route.method == req.method()) return {&route, std::move(params), http::status::ok, {}};
            allowed.emplace_back(http::to_string(route.method));
        }
        if (allowed.empty()) return {};
        // 405 には、同じ経路に登録されているメソッドを Allow で返す（ASP.NET Core と同じ）。
        std::sort(allowed.begin(), allowed.end());
        allowed.erase(std::unique(allowed.begin(), allowed.end()), allowed.end());
        std::string allow;
        for (const auto& method : allowed) {
            if (!allow.empty()) allow += ", ";
            allow += method;
        }
        return {nullptr, {}, http::status::method_not_allowed, std::move(allow)};
    }

    HttpHeaderDecision inspect(const HttpRequestHeader& header, const Match& found,
                               const HttpConnectionInfo& connection) const {
        const auto route = found.info();
        const ConnectionScope scope(connection, route ? &*route : nullptr);
        HttpHeaderDecision result;
        try {
            for (const auto& check : header_middleware) {
                auto decision = check(header);
                if (decision.body_limit) result.body_limit = decision.body_limit;
                if (decision.reject) {
                    result.reject = std::move(decision.reject);
                    break;
                }
            }
        } catch (...) {
            result.reject = response(http::status::internal_server_error);
        }
        return result;
    }
    HttpResponse dispatch(const HttpRequest& req, const Match& found,
                          const HttpConnectionInfo& connection) const {
        const auto route = found.info();
        const ConnectionScope scope(connection, route ? &*route : nullptr);
        try {
            for (const auto& check : middleware)
                if (auto early = check(req)) return std::move(*early);
            if (found.route) return found.route->handler(req, found.parameters);
            auto result = response(found.miss);
            if (!found.allow.empty()) result.set(http::field::allow, found.allow);
            return result;
        } catch (...) {
            return response(http::status::internal_server_error);
        }
    }
};

// Workers retain a self-contained queue after the network deadline. Synchronous C++
// callbacks must return on their own; only the work queue and replies can be cancelled.
class HandlerPool : public std::enable_shared_from_this<HandlerPool> {
public:
    HandlerPool(unsigned workers, std::size_t limit, unsigned maximum = 0, std::size_t byte_limit = 0)
        : workers_(workers), maximum_(std::max(workers, maximum)), limit_(limit), byte_limit_(byte_limit) {}
    void start() {
        const auto self = shared_from_this();
        std::lock_guard lock(mutex_);
        for (unsigned i = 0; i < workers_; ++i) {
            std::thread([self] { self->run(); }).detach();
            ++live_;
        }
    }
    // cost is the request body size the job keeps alive while it waits.
    bool post(std::function<void()> job, std::size_t cost = 0) {
        std::lock_guard lock(mutex_);
        auto available = live_ - active_;
        if (!stopping_ && jobs_.size() >= available && live_ < maximum_) {
            try {
                std::thread([self = shared_from_this()] { self->run(); }).detach();
                ++live_;
                ++available;
            } catch (const std::system_error&) {
                // Still use the bounded queue when the OS cannot start another worker.
            }
        }
        if (stopping_ || (jobs_.size() >= available && jobs_.size() - available >= limit_))
            return false;
        // A job that must wait is also refused once the waiting bodies would exceed the byte budget.
        // The first `available` jobs already have an idle worker and are not waiting.
        if (byte_limit_ && jobs_.size() >= available) {
            std::size_t waiting = 0;
            for (auto i = static_cast<std::size_t>(available); i < jobs_.size(); ++i) waiting += jobs_[i].second;
            if (cost > byte_limit_ - std::min(byte_limit_, waiting)) return false;
        }
        jobs_.emplace_back(std::move(job), cost);
        changed_.notify_one();
        return true;
    }
    void stop() {
        std::unique_lock lock(mutex_);
        stopping_ = true;
        jobs_.clear();
        changed_.notify_all();
        if (active_ == 0) changed_.wait(lock, [&] { return live_ == 0; });
    }
    bool finished() {
        std::lock_guard lock(mutex_);
        return live_ == 0;
    }
    void wait() {
        std::unique_lock lock(mutex_);
        changed_.wait(lock, [&] { return live_ == 0; });
    }
private:
    void run() {
        std::unique_lock lock(mutex_);
        while (!stopping_) {
            if (live_ > workers_ && jobs_.empty()) break;
            changed_.wait(lock, [&] { return stopping_ || !jobs_.empty(); });
            if (stopping_) break;
            auto job = std::move(jobs_.front().first);
            jobs_.pop_front();
            ++active_;
            lock.unlock();
            try { job(); } catch (...) {}
            job = {};
            lock.lock();
            --active_;
        }
        --live_;
        changed_.notify_all();
    }
    const unsigned workers_, maximum_;
    const std::size_t limit_, byte_limit_;
    unsigned active_ = 0, live_ = 0;
    bool stopping_ = false;
    std::mutex mutex_;
    std::condition_variable changed_;
    std::deque<std::pair<std::function<void()>, std::size_t>> jobs_;
};
Clock::duration rate_duration(std::size_t bytes, const HttpDataRate& rate) {
    using Seconds = std::chrono::duration<double>;
    const Seconds value(static_cast<double>(bytes) / static_cast<double>(rate.bytes_per_second));
    return std::chrono::duration_cast<Clock::duration>(std::min(value, Seconds(Clock::duration::max() / 4)));
}
}

struct HttpServer::Impl {
    explicit Impl(HttpServerOptions options) : config(std::move(options)), acceptor(asio::make_strand(io)) {
        if (!config.workers || !config.handler_workers || !config.health_workers)
            throw std::invalid_argument("HTTP worker counts must be positive");
        if (!config.max_request_line_size || !config.max_request_headers_size || !config.max_request_header_count ||
            config.max_request_headers_size > UINT32_MAX - 2 ||
            config.max_request_line_size > UINT32_MAX - 2 - config.max_request_headers_size ||
            config.tls_handshake_timeout <= 0ms || config.request_headers_timeout <= 0ms ||
            config.keep_alive_timeout <= 0ms || config.shutdown_timeout < 0ms ||
            config.min_request_body_rate.grace_period <= 0ms || config.min_response_rate.grace_period <= 0ms)
            throw std::invalid_argument("Invalid HTTP limits");
        if (config.certificate_pem.empty() != config.private_key_pem.empty())
            throw std::invalid_argument("Both TLS PEM paths are required");
        tls = !config.certificate_pem.empty();
        if (tls) {
            context.use_certificate_chain_file(config.certificate_pem);
            context.use_private_key_file(config.private_key_pem, ssl::context::pem);
            if (!SSL_CTX_check_private_key(context.native_handle()))
                throw std::invalid_argument("TLS private key does not match the certificate");
        }
    }


    struct Session : std::enable_shared_from_this<Session> {
        enum class Phase { idle, header, body, callback, write, drain, handshake, closed };
        // Serialize completion posting with session close and I/O context teardown.
        struct Delivery {
            std::mutex mutex;
            Session* session = nullptr;
        };
        Session(Impl& owner, tcp::socket socket)
            : server(owner), stream(std::move(socket), owner.context) { delivery->session = this; }
        template<class Function>
        void transport(Function action) {
            if (server.tls) action(stream);
            else action(stream.next_layer());
        }
        template<class Function>
        static void deliver(const std::shared_ptr<Delivery>& destination, Function completion) {
            std::lock_guard lock(destination->mutex);
            if (auto* session = destination->session) {
                asio::post(session->stream.get_executor(),
                    [self = session->shared_from_this(), complete = std::move(completion)]() mutable {
                        if (self->phase != Phase::closed) complete(*self);
                    });
            }
        }
        static bool connected(const std::shared_ptr<Delivery>& destination) {
            std::lock_guard lock(destination->mutex);
            return destination->session != nullptr;
        }
        HandlerPool& pool() {
            return *(matched.route && matched.route->options.health_check ? server.health_pool : server.handler_pool);
        }
        void cancel_timeout() {
            ++timer_version;
            timer.cancel();
        }
        template<class Function>
        void expire_at(Clock::time_point deadline, Function expired) {
            const auto version = ++timer_version;
            timer.expires_at(deadline);
            timer.async_wait([self = shared_from_this(), version, expired](Error ec) {
                if (!ec && version == self->timer_version && self->phase != Phase::closed) expired(*self);
            });
        }
        void close_after(Clock::duration timeout) {
            expire_at(Clock::now() + timeout, [](Session& self) { self.close(); });
        }
        void start() {
            if (server.stopping) return close();
            Error ec;
            const auto remote = stream.next_layer().remote_endpoint(ec);
            if (!ec) {
                connection.remote_address = normalize_address(remote.address());
                connection.remote_port = remote.port();
            }
            const auto local = stream.next_layer().local_endpoint(ec);
            if (!ec) {
                connection.local_address = normalize_address(local.address());
                connection.local_port = local.port();
            }
            connection.tls = server.tls;
            if (!server.tls) return read();
            phase = Phase::handshake;
            close_after(server.config.tls_handshake_timeout);
            stream.async_handshake(ssl::stream_base::server,
                [self = shared_from_this()](Error error) {
                    if (error || self->phase == Phase::closed) self->close();
                    else self->read();
                });
        }
        void read() {
            if (server.stopping) return close();
            phase = Phase::idle;
            timed_out = false;
            parser.emplace();
            parser->body_limit(boost::none);
            parser->header_limit(static_cast<std::uint32_t>(
                server.config.max_request_line_size + server.config.max_request_headers_size + 2));
            line_start = scan_from = header_start = header_count = 0;
            drain_before_close = consume_body_after_write = false;
            if (buffer.size()) return inspect_input();
            close_after(server.config.keep_alive_timeout);
            read_header_bytes();
        }
        void read_header_bytes() {
            auto writable = buffer.prepare(4096);
            transport([&](auto& socket) {
                socket.async_read_some(writable, [self = shared_from_this()](Error ec, std::size_t count) {
                    self->buffer.commit(count);
                    if (self->phase == Phase::closed || self->server.stopping) self->close();
                    else if (self->timed_out) self->reject(http::status::request_timeout);
                    else if (ec) self->close();
                    else self->inspect_input();
                });
            });
        }
        void cancel_read_on_timeout() {
            timed_out = true;
            Error unused;
            stream.next_layer().cancel(unused);
        }
        void inspect_input() {
            if (phase == Phase::idle) {
                phase = Phase::header;
                expire_at(Clock::now() + server.config.request_headers_timeout,
                    [](Session& self) { self.cancel_read_on_timeout(); });
            }
            const auto bytes = buffer.data();
            const std::string_view wire(static_cast<const char*>(bytes.data()), bytes.size());
            while (true) {
                const auto line_end = wire.find("\r\n", scan_from);
                const auto end = line_end == wire.npos ? wire.size() : line_end + 2;
                if (!header_start && end > server.config.max_request_line_size)
                    return reject(http::status::uri_too_long);
                if (header_start && end - header_start > server.config.max_request_headers_size + 2)
                    return reject(http::status::request_header_fields_too_large);
                if (line_end == wire.npos) {
                    scan_from = std::max(line_start, wire.size() - 1);
                    return read_header_bytes();
                }
                if (!header_start) header_start = end;
                else if (line_end == line_start) {
                    Error ec;
                    const auto consumed = parser->put(asio::buffer(wire.data(), end), ec);
                    buffer.consume(consumed);
                    if (ec || !parser->is_header_done()) return reject(
                        ec == http::error::header_limit ? http::status::request_header_fields_too_large
                                                       : http::status::bad_request);
                    return on_header();
                } else if (++header_count > server.config.max_request_header_count) {
                    return reject(http::status::request_header_fields_too_large);
                }
                line_start = scan_from = end;
            }
        }
        void on_header() {
            cancel_timeout();
            const auto& header = parser->get().base();
            const auto handlers = server.handlers;
            matched = handlers->match(header);
            if (handlers->header_middleware.empty()) return on_inspected({});
            phase = Phase::callback;
            if (!pool().post([handlers, match = matched, header, info = connection, out = delivery] {
                if (!connected(out)) return;
                auto decision = handlers->inspect(header, match, info);
                deliver(out, [decision = std::move(decision)](Session& self) mutable {
                    self.on_inspected(std::move(decision));
                });
            })) reject(http::status::service_unavailable);
        }
        void on_inspected(HttpHeaderDecision decision) {
            if (server.stopping) return close();
            const auto& header = parser->get().base();
            const auto route_limit = matched.route ? matched.route->options.body_limit : std::nullopt;
            const auto limit = decision.body_limit.value_or(route_limit.value_or(server.config.body_limit));
            const auto length = parser->content_length();
            if (decision.reject) {
                reply = std::move(*decision.reject);
                const bool keep = reply.keep_alive() && parser->get().keep_alive() &&
                                  (!length || *length <= limit);
                reply.version(header.version());
                reply.keep_alive(keep);
                parser->body_limit(limit);
                consume_body_after_write = keep;
                drain_before_close = !keep;
                return write();
            }
            if (length && *length > limit) return reject_body_limit();
            parser->body_limit(limit);
            begin_body(false);
        }
        void begin_body(bool discard) {
            phase = discard ? Phase::drain : Phase::body;
            timed_out = false;
            body_started = Clock::now();
            read_body();
        }
        void read_body() {
            if (parser->is_done()) {
                cancel_timeout();
                if (phase == Phase::drain) return read();
                return on_request();
            }
            if (phase == Phase::drain) {
                expire_at(body_started + 5s, [](Session& self) { self.close(); });
            } else if (const auto& rate = server.config.min_request_body_rate; rate.bytes_per_second) {
                const auto budget = std::max(Clock::duration(rate.grace_period),
                                             rate_duration(parser->get().body().size(), rate));
                expire_at(body_started + budget, [](Session& self) { self.cancel_read_on_timeout(); });
            }
            transport([&](auto& socket) {
                http::async_read_some(socket, buffer, *parser, [self = shared_from_this()](Error ec, std::size_t) {
                    self->cancel_timeout();
                    if (self->phase == Phase::closed || self->server.stopping) return self->close();
                    if (self->phase != Phase::drain) {
                        if (self->timed_out) return self->reject(http::status::request_timeout);
                        if (ec == http::error::body_limit) return self->reject_body_limit();
                    }
                    if (ec) self->close();
                    else self->read_body();
                });
            });
        }
        void observe_disconnect() {
            expire_at(Clock::now() + 50ms, [](Session& self) {
                pollfd fd{self.stream.next_layer().native_handle(), POLLRDHUP, 0};
                if (::poll(&fd, 1, 0) > 0 && (fd.revents & (POLLRDHUP | POLLHUP | POLLERR))) self.close();
                else self.observe_disconnect();
            });
        }
        void on_request() {
            if (server.stopping) return close();
            phase = Phase::callback;
            const auto handlers = server.handlers;
            if (server.config.track_request_cancellation) {
                request_stop.emplace();
                connection.cancellation = request_stop->get_token();
                observe_disconnect();
            }
            const auto method = parser->get().method();
            const bool keep_alive = parser->get().keep_alive();
            const auto version = parser->get().version();
            const std::size_t waiting_bytes = parser->get().body().size();
            if (!pool().post([handlers, match = matched, req = parser->release(),
                              info = connection, out = delivery, method, keep_alive, version] {
                if (!connected(out)) return;
                auto result = handlers->dispatch(req, match, info);
                if (method == http::verb::head) {
                    result.body().clear();
                    result.chunked(false);
                }
                result.version(version);
                result.keep_alive(keep_alive && result.keep_alive());
                deliver(out, [reply = std::move(result)](Session& self) mutable {
                    self.reply = std::move(reply);
                    if (self.server.stopping) self.reply.keep_alive(false);
                    self.write();
                });
            }, waiting_bytes)) reject(http::status::service_unavailable);
        }
        void reject_body_limit() {
            if (!matched.route || !matched.route->options.body_limit_response)
                return reject(http::status::payload_too_large);
            phase = Phase::callback;
            const auto handlers = server.handlers;
            const auto& header = parser->get().base();
            if (!pool().post([handlers, match = matched, header, info = connection, out = delivery] {
                if (!connected(out)) return;
                const auto route = match.info();
                const ConnectionScope scope(info, &*route);
                HttpResponse result;
                try { result = match.route->options.body_limit_response(header); }
                catch (...) { result = response(http::status::internal_server_error); }
                result.version(header.version());
                result.keep_alive(false);
                deliver(out, [reply = std::move(result)](Session& self) mutable {
                    self.reply = std::move(reply);
                    self.drain_before_close = true;
                    self.write();
                });
            })) reject(http::status::service_unavailable);
        }
        void reject(http::status status) {
            reply = response(status);
            reply.keep_alive(false);
            drain_before_close = true;
            write();
        }
        void write() {
            if (request_stop) {
                cancel_timeout();
                request_stop.reset();
            }
            phase = Phase::write;
            serializer.emplace(reply);
            // Bound each write's buffer so the rate does not give an unread large
            // reply a deadline proportional to its entire size.
            const auto& rate = server.config.min_response_rate;
            std::size_t chunk = 16384;
            if (rate.bytes_per_second) {
                const double amount = static_cast<double>(rate.bytes_per_second) *
                    std::chrono::duration<double>(rate.grace_period).count();
                chunk = static_cast<std::size_t>(std::clamp(amount, 1.0, 16384.0));
            }
            serializer->limit(chunk);
            write_deadline = Clock::now() + rate.grace_period;
            write_more();
        }
        void write_more() {
            if (serializer->is_done()) {
                cancel_timeout();
                serializer.reset();
                if (server.stopping) return close();
                if (consume_body_after_write) return begin_body(true);
                if (drain_before_close) return drain();
                if (reply.need_eof()) return close();
                return read();
            }
            if (server.config.min_response_rate.bytes_per_second)
                expire_at(write_deadline, [](Session& self) { self.close(); });
            transport([&](auto& socket) {
                http::async_write_some(socket, *serializer, [self = shared_from_this()](Error error, std::size_t size) {
                    if (error || self->phase == Phase::closed) return self->close();
                    const auto& rate = self->server.config.min_response_rate;
                    if (rate.bytes_per_second)
                        self->write_deadline = std::min(Clock::now() + rate.grace_period,
                            self->write_deadline + rate_duration(size, rate));
                    self->write_more();
                });
            });
        }
        // Let the peer receive an early reply before closing with unread input.
        void drain() {
            phase = Phase::drain;
            Error unused;
            stream.next_layer().shutdown(tcp::socket::shutdown_send, unused);
            close_after(2s);
            drained = 0;
            drain_more();
        }
        void drain_more() {
            stream.next_layer().async_read_some(asio::buffer(drain_buffer),
                [self = shared_from_this()](Error ec, std::size_t size) {
                    self->drained += size;
                    if (ec || self->drained > 1024 * 1024 || self->server.stopping || self->phase == Phase::closed)
                        self->close();
                    else self->drain_more();
                });
        }
        void begin_shutdown() {
            if (phase != Phase::callback && phase != Phase::write) close();
        }
        void close() {
            if (phase == Phase::closed) return;
            phase = Phase::closed;
            if (request_stop) request_stop->request_stop();
            {
                std::lock_guard lock(delivery->mutex);
                delivery->session = nullptr;
            }
            cancel_timeout();
            Error unused;
            stream.next_layer().shutdown(tcp::socket::shutdown_both, unused);
            stream.next_layer().close(unused);
            asio::dispatch(server.acceptor.get_executor(), [self = shared_from_this()] {
                auto& owner = self->server;
                owner.sessions.erase(self);
                if (owner.stopping && owner.sessions.empty()) owner.shutdown_timer.cancel();
            });
        }

        Impl& server;
        ssl::stream<tcp::socket> stream;
        asio::steady_timer timer{stream.get_executor()};
        std::shared_ptr<Delivery> delivery = std::make_shared<Delivery>();
        HttpConnectionInfo connection;
        std::optional<std::stop_source> request_stop;
        Phase phase = Phase::idle;
        std::size_t timer_version = 0, line_start = 0, scan_from = 0, header_start = 0, header_count = 0;
        std::size_t drained = 0;
        beast::flat_buffer buffer;
        std::optional<http::request_parser<http::string_body>> parser;
        Match matched;
        HttpResponse reply;
        std::optional<http::response_serializer<http::string_body>> serializer;
        Clock::time_point body_started, write_deadline;
        bool timed_out = false, drain_before_close = false, consume_body_after_write = false;
        std::array<char, 4096> drain_buffer{};
    };
    void accept() {
        acceptor.async_accept(asio::make_strand(io), [this](Error ec, tcp::socket socket) {
            if (!ec && !stopping && (!config.max_concurrent_connections ||
                                    sessions.size() < *config.max_concurrent_connections)) {
                auto session = std::make_shared<Session>(*this, std::move(socket));
                sessions.insert(session);
                asio::dispatch(session->stream.get_executor(), [session] { session->start(); });
            }
            if (!stopping && acceptor.is_open()) accept();
        });
    }

    HttpServerOptions config;
    asio::io_context io;
    ssl::context context{ssl::context::tls_server};
    tcp::acceptor acceptor;
    asio::steady_timer shutdown_timer{acceptor.get_executor()};
    bool tls = false;
    std::atomic<bool> stopping = false;
    std::set<std::shared_ptr<Session>> sessions;
    std::vector<std::thread> threads;
    std::shared_ptr<RequestHandlers> handlers = std::make_shared<RequestHandlers>();
    std::shared_ptr<HandlerPool> handler_pool, health_pool;
    void require_inactive() {
        if (!threads.empty()) throw std::logic_error("HTTP server is already running");
        if (handler_pool && !handler_pool->finished()) throw std::logic_error("Previous HTTP callbacks are still running");
        if (health_pool && !health_pool->finished()) throw std::logic_error("Previous HTTP callbacks are still running");
    }
};

HttpServer::HttpServer(HttpServerOptions options) : impl_(std::make_unique<Impl>(std::move(options))) {}
HttpServer::~HttpServer() { stop(); }
void HttpServer::route(http::verb method, std::string pattern, HttpHandler handler) {
    const bool health = method == http::verb::get && (pattern == "/" || pattern == "/healthz" ||
        pattern == "/readyz" || pattern == "/health" || pattern == "/health/guild");
    route_with_options(method, std::move(pattern), std::move(handler), {{}, health, {}});
}
void HttpServer::route_with_limit(http::verb method, std::string pattern, HttpHandler handler, std::size_t limit) {
    route_with_options(method, std::move(pattern), std::move(handler), {limit, false, {}});
}
void HttpServer::route_with_options(http::verb method, std::string pattern, HttpHandler handler,
                                    HttpRouteOptions options) {
    impl_->require_inactive();
    if (!pattern.starts_with('/') || !handler) throw std::invalid_argument("Invalid route");
    impl_->handlers->routes.push_back({method, std::move(pattern), std::move(handler), options});
}
void HttpServer::use(HttpMiddleware middleware) {
    impl_->require_inactive();
    if (!middleware) throw std::invalid_argument("Invalid middleware");
    impl_->handlers->middleware.push_back(std::move(middleware));
}
void HttpServer::use_header(HttpHeaderMiddleware middleware) {
    impl_->require_inactive();
    if (!middleware) throw std::invalid_argument("Invalid middleware");
    impl_->handlers->header_middleware.push_back(std::move(middleware));
}
unsigned short HttpServer::start() {
    auto& impl = *impl_;
    impl.require_inactive();
    auto endpoint = tcp::endpoint(asio::ip::make_address(impl.config.address), impl.config.port);
    impl.acceptor.open(endpoint.protocol());
    try {
        impl.acceptor.set_option(tcp::acceptor::reuse_address(true));
        impl.acceptor.bind(endpoint);
        impl.acceptor.listen();
        const auto port = impl.acceptor.local_endpoint().port();
        impl.handler_pool = std::make_shared<HandlerPool>(impl.config.handler_workers, impl.config.handler_queue_limit,
                                                          impl.config.max_handler_workers,
                                                          impl.config.handler_queue_bytes_limit);
        impl.health_pool = std::make_shared<HandlerPool>(impl.config.health_workers, impl.config.health_queue_limit);
        impl.handler_pool->start();
        impl.health_pool->start();
        impl.stopping = false;
        impl.io.restart();
        impl.accept();
        for (unsigned i = 0; i < impl.config.workers; ++i)
            impl.threads.emplace_back([&impl] { impl.io.run(); });
        return port;
    } catch (...) {
        if (!impl.threads.empty()) stop();
        else {
            impl.stopping = true;
            Error unused;
            impl.acceptor.close(unused);
            impl.io.poll();
            if (impl.handler_pool) impl.handler_pool->stop();
            if (impl.health_pool) impl.health_pool->stop();
        }
        throw;
    }
}
void HttpServer::stop() {
    auto& impl = *impl_;
    if (impl.threads.empty()) return;
    const auto deadline = Clock::now() + impl.config.shutdown_timeout;
    impl.stopping = true;
    asio::post(impl.acceptor.get_executor(), [&impl, deadline] {
        Error unused;
        impl.acceptor.close(unused);
        if (impl.sessions.empty()) return;
        impl.shutdown_timer.expires_at(deadline);
        impl.shutdown_timer.async_wait([&impl](Error ec) {
            if (!ec) for (const auto& session : impl.sessions)
                asio::post(session->stream.get_executor(), [session] { session->close(); });
        });
        for (const auto& session : impl.sessions)
            asio::post(session->stream.get_executor(), [session] { session->begin_shutdown(); });
    });
    for (auto& thread : impl.threads) thread.join();
    impl.handler_pool->stop();
    impl.health_pool->stop();
    impl.threads.clear();
}
void HttpServer::wait_for_handlers() {
    if (!impl_->threads.empty()) throw std::logic_error("Stop the HTTP server before waiting for handlers");
    if (impl_->handler_pool) impl_->handler_pool->wait();
    if (impl_->health_pool) impl_->health_pool->wait();
}
}