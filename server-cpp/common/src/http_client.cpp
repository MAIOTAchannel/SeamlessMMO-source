#include <seamless/common/http.hpp>
#include <boost/asio.hpp>
#include <boost/asio/ssl.hpp>
#include <boost/beast/core.hpp>
#include <boost/json/serialize.hpp>
#include <boost/url/parse.hpp>
#include <openssl/ssl.h>
#include <algorithm>
#include <atomic>
#include <charconv>
#include <condition_variable>
#include <deque>
#include <limits>
#include <mutex>
#include <thread>
#include <vector>

namespace seamless::common {
namespace asio = boost::asio;
namespace ssl = asio::ssl;
namespace beast = boost::beast;
using tcp = asio::ip::tcp;
using Error = boost::system::error_code;

namespace {
Error canceled() { return make_error_code(boost::system::errc::operation_canceled); }

// In headers-first mode a chunk declaration does not consume any of the payload
// budget. Limit the bytes passed to the body reader by the HTTP parser.
struct BoundedResponseBody {
    struct value_type {
        std::string text;
        std::size_t limit = 0;
    };
    class reader {
    public:
        template <bool is_request, class Fields>
        reader(http::header<is_request, Fields>&, value_type& body) : body_(body) {}
        void init(boost::optional<std::uint64_t>, Error& error) { error = {}; }
        template <class ConstBufferSequence>
        std::size_t put(const ConstBufferSequence& buffers, Error& error) {
            const auto size = asio::buffer_size(buffers);
            auto& text = body_.text;
            const auto offset = text.size();
            if (size > body_.limit - offset) {
                error = http::error::body_limit;
                return 0;
            }
            text.resize(offset + size);
            asio::buffer_copy(asio::buffer(text.data() + offset, size), buffers);
            error = {};
            return size;
        }
        void finish(Error& error) { error = {}; }
    private:
        value_type& body_;
    };
};

// The OS resolver may still be blocked inside getaddrinfo after cancellation.
// Keep its execution context separate from the call's I/O and disable delivery
// before destroying the call's local executor.
class DnsLookup : public std::enable_shared_from_this<DnsLookup> {
public:
    using Completion = std::function<void(Error, tcp::resolver::results_type)>;
    DnsLookup(asio::io_context& io, Completion done)
        : target_(io.get_executor()), complete_(std::move(done)) {}
    void start(std::string host, std::string port) {
        asio::post(resolver_.get_executor(), [self = shared_from_this(), host = std::move(host),
                                              port = std::move(port)] {
            self->resolver_.async_resolve(host, port,
                [self](Error ec, tcp::resolver::results_type results) {
                    std::lock_guard lock(self->mutex_);
                    if (!self->complete_) return;
                    asio::post(self->target_, [done = std::exchange(self->complete_, {}), ec,
                                               results = std::move(results)]() mutable {
                        done(ec, std::move(results));
                    });
                });
        });
    }
    void cancel() {
        {
            std::lock_guard lock(mutex_);
            complete_ = {};
        }
        asio::post(resolver_.get_executor(), [self = shared_from_this()] { self->resolver_.cancel(); });
    }
private:
    static asio::thread_pool& executor() {
        static asio::thread_pool pool(1);
        return pool;
    }
    tcp::resolver resolver_{asio::make_strand(executor())};
    asio::io_context::executor_type target_;
    std::mutex mutex_;
    Completion complete_;
};
}

HttpResult http_request(const HttpCall& call) {
    if (call.cancellation.stop_requested()) return {{}, canceled()};
    if (call.timeout == std::chrono::milliseconds::zero()) return {{}, asio::error::timed_out};
    if (call.timeout < no_timeout) return {{}, make_error_code(boost::system::errc::invalid_argument)};
    const auto parsed = boost::urls::parse_uri(call.url);
    if (!parsed || !parsed->has_authority() || parsed->has_userinfo() || parsed->has_fragment() ||
        (parsed->scheme() != "http" && parsed->scheme() != "https") || parsed->host().empty())
        return {{}, make_error_code(boost::system::errc::invalid_argument)};
    const bool tls = parsed->scheme() == "https";
    const auto host = parsed->host_address();
    const auto port = parsed->has_port() ? std::string(parsed->port()) : (tls ? "443" : "80");
    HttpRequest request(call.method, "/", 11);
    const auto target = parsed->encoded_target();
    if (!target.empty()) request.target(std::string_view(target).starts_with('/') ? std::string(target) : "/" + std::string(target));
    for (const auto& field : call.headers) request.insert(field.name_string(), field.value());
    if (!request.count(http::field::host)) request.set(http::field::host, parsed->encoded_host_and_port());
    request.keep_alive(false);
    request.body() = call.body;
    if (!request.body().empty() || call.method == http::verb::post) request.prepare_payload();

    asio::io_context io;
    ssl::context context(ssl::context::tls_client);
    Error ec;
    if (tls) {
        context.set_default_verify_paths(ec);
        if (ec) return {{}, ec};
    }
    ssl::stream<tcp::socket> stream(io, context);
    if (tls) {
        stream.set_verify_mode(ssl::verify_peer, ec);
        if (ec) return {{}, ec};
        stream.set_verify_callback(ssl::host_name_verification(host), ec);
        if (ec) return {{}, ec};
        if (!SSL_set_tlsext_host_name(stream.native_handle(), host.c_str()))
            return {{}, make_error_code(boost::system::errc::invalid_argument)};
    }
    asio::steady_timer timer(io);
    auto work = asio::make_work_guard(io);
    beast::flat_buffer buffer;
    http::response_parser<BoundedResponseBody> parser;
    parser.body_limit(boost::none);
    parser.get().body().limit = call.body_limit;
    parser.skip(call.method == http::verb::head);
    HttpResult result;
    bool finished = false;
    std::shared_ptr<DnsLookup> lookup;
    const auto finish = [&](Error error) {
        if (finished) return;
        finished = true;
        result.error = error;
        timer.cancel();
        work.reset();
        if (!error || error == http::error::body_limit) {
            auto message = parser.release();
            result.response.emplace(std::move(message.base()), error ? std::string{} : std::move(message.body().text));
        }
    };
    const auto abort = [&](Error error) {
        if (finished) return;
        if (lookup) lookup->cancel();
        Error ignored;
        stream.next_layer().close(ignored);
        finish(error);
    };
    if (call.timeout != no_timeout) {
        timer.expires_after(call.timeout);
        timer.async_wait([&](Error error) {
            if (!error) abort(asio::error::timed_out);
        });
    }
    std::stop_callback on_cancel(call.cancellation, [&] {
        asio::post(io, [&] { abort(canceled()); });
    });
    const auto exchange = [&](auto& socket) {
        http::async_write(socket, request, [&, socket_ptr = &socket](Error error, std::size_t) {
            if (error || finished) return finish(error);
            http::async_read_header(*socket_ptr, buffer, parser, [&, socket_ptr](Error read_error, std::size_t) {
                if (read_error || finished) return finish(read_error);
                const auto declared = parser.content_length();
                if (declared) result.declared_content_length = *declared;
                const auto status = parser.get().result_int();
                if (parser.is_done() || (call.skip_non_success_body && (status < 200 || status >= 300)))
                    return finish({});
                if (declared && *declared > call.body_limit) return finish(http::error::body_limit);
                if (!call.skip_non_success_body) parser.body_limit(call.body_limit);
                http::async_read(*socket_ptr, buffer, parser, [&](Error body_error, std::size_t) {
                    finish(body_error);
                });
            });
        });
    };
    const auto resolved = [&](Error error, tcp::resolver::results_type endpoints) {
        if (error || finished) return finish(error);
        asio::async_connect(stream.next_layer(), endpoints, [&](Error connect_error, const tcp::endpoint&) {
            if (connect_error || finished) return finish(connect_error);
            if (tls) stream.async_handshake(ssl::stream_base::client, [&](Error handshake_error) {
                if (handshake_error || finished) finish(handshake_error);
                else exchange(stream);
            });
            else exchange(stream.next_layer());
        });
    };
    // Numeric hosts bypass the system name resolver.
    const auto address = asio::ip::make_address(host, ec);
    unsigned port_number = 0;
    const auto parsed_port = std::from_chars(port.data(), port.data() + port.size(), port_number);
    if (!ec && parsed_port.ec == std::errc{} && parsed_port.ptr == port.data() + port.size() && port_number <= 65535) {
        resolved({}, tcp::resolver::results_type::create(
            tcp::endpoint(address, static_cast<unsigned short>(port_number)), host, port));
    } else {
        lookup = std::make_shared<DnsLookup>(io, resolved);
        lookup->start(host, port);
    }
    io.run();
    return result;
}
HttpResult get_json(HttpCall call) {
    call.method = http::verb::get;
    call.headers.set(http::field::accept, "application/json");
    return http_request(call);
}
HttpResult post_json(HttpCall call, const boost::json::value& body) {
    call.method = http::verb::post;
    call.headers.set(http::field::content_type, "application/json");
    call.headers.set(http::field::accept, "application/json");
    call.body = boost::json::serialize(body);
    return http_request(call);
}
namespace {
void notify_client(std::function<void(HttpResult)>& callback, HttpResult result) {
    try { if (callback) callback(std::move(result)); } catch (...) {}
}
struct ClientJob : std::enable_shared_from_this<ClientJob> {
    enum class State { queued, active, completing, finished };
    HttpCall call;
    std::function<void(HttpResult)> callback;
    std::atomic<State> state = State::queued;
    std::stop_source stop;
    std::unique_ptr<std::stop_callback<std::function<void()>>> caller_cancel;

    void subscribe() {
        const auto original = std::exchange(call.cancellation, stop.get_token());
        caller_cancel = std::make_unique<std::stop_callback<std::function<void()>>>(original,
            [weak = weak_from_this()] {
                if (auto self = weak.lock()) self->cancel();
            });
    }
    void reject(Error error) {
        auto expected = State::queued;
        if (state.compare_exchange_strong(expected, State::completing)) complete({{}, error});
    }
    void cancel() {
        stop.request_stop();
        reject(canceled());
    }
    void wait_for_completion() const {
        state.wait(State::completing);
    }
    void run(std::stop_token shutdown) {
        auto expected = State::queued;
        if (!state.compare_exchange_strong(expected, State::active)) return wait_for_completion();
        std::stop_callback cancel_on_shutdown(shutdown, [&] { stop.request_stop(); });
        HttpResult result;
        try { result = http_request(call); }
        catch (...) { result.error = make_error_code(boost::system::errc::io_error); }
        complete(std::move(result));
    }
    void complete(HttpResult result) {
        notify_client(callback, std::move(result));
        state.store(State::finished);
        state.notify_all();
    }
};
}
struct HttpClientPool::Impl {
    Impl(unsigned workers, std::size_t queue_limit) : capacity(std::max(workers, 1u)), limit(queue_limit) {
        try {
            for (unsigned i = 0; i < capacity; ++i) threads.emplace_back([this] { run(); });
        } catch (...) {
            close();
            throw;
        }
    }
    ~Impl() { close(); }
    void close() {
        std::deque<std::shared_ptr<ClientJob>> pending;
        {
            std::lock_guard lock(mutex);
            closed = true;
            queued.swap(pending);
        }
        stopping.request_stop();
        changed.notify_all();
        for (const auto& job : pending) job->cancel();
        for (auto& thread : threads) if (thread.joinable()) thread.join();
        for (const auto& job : pending) job->wait_for_completion();
    }
    void enqueue(std::shared_ptr<ClientJob> job) {
        Error error;
        {
            std::lock_guard lock(mutex);
            std::erase_if(queued, [](const auto& entry) { return entry->state == ClientJob::State::finished; });
            const auto available = capacity - active;
            if (closed) error = canceled();
            else if (queued.size() >= available && queued.size() - available >= limit)
                error = make_error_code(boost::system::errc::no_buffer_space);
            else if (job->state != ClientJob::State::finished) {
                queued.push_back(job);
                changed.notify_one();
            }
        }
        if (error) job->reject(error);
    }
    void run() {
        std::unique_lock lock(mutex);
        while (!closed) {
            changed.wait(lock, [&] { return closed || !queued.empty(); });
            if (closed) return;
            auto job = std::move(queued.front());
            queued.pop_front();
            ++active;
            lock.unlock();
            job->run(stopping.get_token());
            job.reset();
            lock.lock();
            --active;
        }
    }
    unsigned capacity, active = 0;
    std::size_t limit;
    bool closed = false;
    std::mutex mutex;
    std::condition_variable changed;
    std::stop_source stopping;
    std::deque<std::shared_ptr<ClientJob>> queued;
    std::vector<std::thread> threads;
};
HttpClientPool::HttpClientPool(unsigned workers)
    : HttpClientPool(workers, std::numeric_limits<std::size_t>::max()) {}
HttpClientPool::HttpClientPool(unsigned workers, std::size_t queue_limit)
    : impl_(std::make_unique<Impl>(workers, queue_limit)) {}
HttpClientPool::~HttpClientPool() = default;
void HttpClientPool::request(HttpCall call, std::function<void(HttpResult)> callback) {
    auto job = std::make_shared<ClientJob>();
    job->call = std::move(call);
    job->callback = std::move(callback);
    job->subscribe();
    impl_->enqueue(std::move(job));
}
}
