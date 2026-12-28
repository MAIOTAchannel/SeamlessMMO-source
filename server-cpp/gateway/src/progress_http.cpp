#include <seamless/gateway/progress_text.hpp>
#include <boost/url/parse.hpp>
#include <seamless/gateway/progress_diagnostics.hpp>
#include <boost/asio/error.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress_http.hpp>
#include <thread>

namespace seamless::gateway {
NormalProgressHttp::NormalProgressHttp(std::string origin, std::string secret,
                                       std::chrono::milliseconds queue_timeout,
                                       std::chrono::milliseconds request_timeout, unsigned concurrency,
                                       unsigned waiting, Transport transport)
    : origin_(std::move(origin)), secret_(std::move(secret)), queue_timeout_(queue_timeout),
      timeout_(request_timeout), concurrency_(concurrency), capacity_(concurrency + waiting) {
    if (!concurrency || concurrency > 256 || waiting > 4096)
        throw std::invalid_argument("Invalid Normal HTTP capacity");
    life_->concurrency = concurrency;
    life_->queue_timeout = queue_timeout;
    life_->transport = std::move(transport);
    if (!life_->transport) {
        // This class already limits what is in flight. A completion submits the next request
        // while its own worker still counts as busy, so the pool must be able to hold one
        // queued request for each worker on top of the configured waiting room.
        // A request takes a temporary reference, so the last reference can be dropped on a pool
        // worker after a completion started the next request. The deleter therefore destroys the
        // pool on its own thread (the destructor joins the workers) and reports it to the join hook.
        auto destroyed = std::make_shared<std::promise<void>>();
        life_->pool_stopped = destroyed->get_future();
        life_->pool = std::shared_ptr<common::HttpClientPool>(
            new common::HttpClientPool(concurrency, std::size_t{waiting} + concurrency),
            [destroyed](common::HttpClientPool *pool) {
                auto finish = [destroyed, pool] {
                    delete pool;
                    destroyed->set_value();
                };
                try {
                    std::thread(finish).detach();
                } catch (const std::system_error &) {
                    finish();
                }
            });
        // The Lifetime owns this callback, so it refers back without owning. No lock is held
        // across request(): a synchronous rejection may re-enter this object, even its stop hook.
        life_->transport = [life = life_.get()](common::HttpCall call, std::function<void(common::HttpResult)> complete) {
            std::shared_ptr<common::HttpClientPool> pool;
            {
                std::lock_guard lock(life->pool_mutex);
                pool = life->pool;
            }
            if (pool) return pool->request(std::move(call), std::move(complete));
            complete({{}, boost::system::errc::make_error_code(boost::system::errc::operation_canceled)});
        };
    }
    auto uri = boost::urls::parse_uri(origin_);
    if (!uri || !uri->has_authority() || uri->host().empty() ||
        (uri->scheme() != "http" && uri->scheme() != "https") || uri->has_userinfo() || uri->has_query() ||
        uri->has_fragment() || (!uri->encoded_path().empty() && uri->encoded_path() != "/"))
        throw std::invalid_argument("A Progress HTTP origin is required");
    if (queue_timeout.count() <= 0 || queue_timeout > std::chrono::seconds(30) ||
        !progress_nonblank(secret_) || timeout_.count() <= 0 ||
        timeout_ > std::chrono::seconds(30))
        throw std::invalid_argument("Invalid Progress HTTP options");
    if (origin_.ends_with('/'))
        origin_.pop_back();
}

void NormalProgressHttp::register_executor(Ports &ports, std::string name) {
    auto life = life_;
    if (ports.metrics) {
        auto operations=ports.metrics->at("gateway_route_operations_total");
        auto duration=ports.metrics->at("gateway_route_operation_duration_seconds");
        life->record_route=[operations,duration](std::string_view outcome,double seconds) {
            operations.add(1,{"gateway","progress","progress",std::string(outcome)});
            duration.observe(seconds,{"gateway","progress","progress"});
        };
    }
    ports.register_executor(
        std::move(name),
        {[life] {
             // Under the queue lock, so a concurrent advance() has either counted its request
             // in life->active already or will see intake closed.
             std::lock_guard lock(life->queue_mutex);
             life->accepting = false;
         }, [life] {
             life->stop.request_stop();
             std::shared_ptr<common::HttpClientPool> pool;
             {
                 std::lock_guard lock(life->pool_mutex);
                 pool = std::move(life->pool);
             }
             // The deleter runs once the last in-flight request lets go; it never blocks here.
             pool.reset();
         },
         [life](JoinDeadline deadline) {
             std::unique_lock lock(life->mutex);
             if (!life->done.wait_until(lock, deadline, [&] { return life->active.load() == 0; }))
                 return false;
             lock.unlock();
             return !life->pool_stopped.valid() || life->pool_stopped.wait_until(deadline) == std::future_status::ready;
         }});
}
// NormalProgressClient.cs:399-420. Non-success status takes precedence over body size.
static NormalHttpResult classify_response(common::HttpResult response, std::stop_token cancel,
    std::string_view path, std::chrono::steady_clock::time_point started, std::string_view &metric) {
    metric = "error";
    if (response.error == boost::system::errc::operation_canceled && cancel.stop_requested())
        return {NormalHttpOutcome::cancelled};
    if (response.error == boost::system::errc::no_buffer_space) {
        metric = "dropped";
        return {NormalHttpOutcome::busy};
    }
    if (response.response) {
        const auto status = response.response->result_int();
        if (status < 200 || status >= 300) {
            if (status >= 400 && status < 500) metric = "rejected";
            log_progress_failure("client","HttpStatus",path,started,std::to_string(status));
            return {NormalHttpOutcome::unavailable};
        }
    }
    if (response.declared_content_length && *response.declared_content_length > 1024 * 1024)
        log_progress_failure("client","ContentLengthTooLarge",path,started);
    else if (response.error == common::http::error::body_limit)
        log_progress_failure("client","BodyTooLarge",path,started);
    else if (response.error == boost::asio::error::timed_out)
        log_progress_failure("client","Timeout",path,started);
    else if (response.error || !response.response)
        log_progress_failure("client","TransportException",path,started,"HttpRequestException");
    else {
        metric = "ok";
        return {NormalHttpOutcome::response,std::move(response.response->body())};
    }
    return {NormalHttpOutcome::unavailable};
}
// The caller has already counted this request in life->active.
void NormalProgressHttp::send(const std::shared_ptr<Lifetime> &life_, Pending request) {
    struct Linked {
        std::stop_source stop;
        std::stop_callback<std::function<void()>> request, host;
        Linked(std::stop_token own, std::stop_token global)
            : request(own, [this] { stop.request_stop(); }), host(global, [this] { stop.request_stop(); }) {}
    };
    auto linked = std::make_shared<Linked>(request.call.cancellation, life_->stop.get_token());
    auto cancel = linked->stop.get_token();
    request.call.cancellation = cancel;
    auto complete = std::move(request.complete);
    try {
        life_->transport(std::move(request.call),
                   [life = life_, cancel, linked, complete, path=request.path, started=request.started](common::HttpResult response) {
                       struct Release {
                           const std::shared_ptr<Lifetime> &life;
                           ~Release() {
                               {
                                   std::lock_guard lock(life->mutex);
                                   --life->active;
                                   life->done.notify_all();
                               }
                               // A destructor must not throw. A failed start is reported to that
                               // waiter by send(); anything else waits for the next pump().
                               try { advance(life); } catch (...) {}
                           }
                       } release{life};
                       std::string_view metric;
                       auto result = classify_response(std::move(response),cancel,path,started,metric);
                       auto valid = result.outcome == NormalHttpOutcome::response ? std::make_shared<bool>(true) : nullptr;
                       result.valid_response = valid;
                       try { complete(std::move(result)); } catch (...) { metric="error"; }
                       if (valid && !*valid) {
                           metric="error";
                           log_progress_failure("client","InvalidResponse",path,started);
                       }
                       if(life->record_route)
                           life->record_route(metric,std::chrono::duration<double>(Clock::now()-started).count());
                   });
    } catch (...) {
        {
            std::lock_guard lock(life_->mutex);
            --life_->active;
            life_->done.notify_all();
        }
        complete({NormalHttpOutcome::unavailable});
    }
}
void NormalProgressHttp::post(std::string_view path, std::string payload, std::stop_token cancellation,
                              Clock::time_point now, Completion complete, std::optional<std::string> zone,
                              std::optional<std::string> destination) {
    if (!life_->accepting) {
        complete({NormalHttpOutcome::cancelled});
        return;
    }
    if (payload.size() > 4096) {
        complete({NormalHttpOutcome::invalid_input});
        return;
    }
    pump(now);
    bool full;
    {
        std::lock_guard lock(life_->queue_mutex);
        full = life_->pending.size() + life_->active.load() >= capacity_;
    }
    if (full) {
        if(life_->record_route) life_->record_route("dropped",0);
        complete({NormalHttpOutcome::busy});
        return;
    }
    if (cancellation.stop_requested()) {
        complete({NormalHttpOutcome::cancelled});
        return;
    }
    common::HttpCall call;
    call.url = origin_ + std::string(path);
    call.method = common::http::verb::post;
    call.headers.set(common::http::field::content_type, "application/json");
    call.headers.set("X-Progress-Secret", secret_);
    if (zone)
        call.headers.set("X-Progress-Zone-Id", *zone);
    if (destination)
        call.headers.set("X-Progress-Destination-Zone-Id", *destination);
    call.body = std::move(payload);
    call.timeout = timeout_;
    call.body_limit = 1024 * 1024;
    call.skip_non_success_body = true;
    call.cancellation = cancellation;
    {
        std::lock_guard lock(life_->queue_mutex);
        life_->pending.push_back(
            {std::move(call), now + queue_timeout_, std::move(complete), std::string(path), Clock::now()});
    }
    pump(now);
}
// Starts waiters while a slot is free. Runs on the gateway loop and on HTTP worker threads.
// Waiters that were cancelled or have waited past the queue timeout stay for pump(), which
// reports them on the gateway loop.
void NormalProgressHttp::advance(const std::shared_ptr<Lifetime> &life) {
    std::unique_lock lock(life->queue_mutex);
    if (life->advancing) return; // The running pass re-reads the queue after each send.
    life->advancing = true;
    while (life->accepting && life->active.load() < life->concurrency) {
        const auto real_now = Clock::now();
        auto it = std::ranges::find_if(life->pending, [&](const Pending &waiter) {
            return !waiter.call.cancellation.stop_requested() && real_now - waiter.started < life->queue_timeout;
        });
        if (it == life->pending.end()) break;
        auto next = std::move(*it);
        life->pending.erase(it);
        ++life->active;
        lock.unlock();
        send(life, std::move(next));
        lock.lock();
    }
    life->advancing = false;
}
void NormalProgressHttp::pump(Clock::time_point now) {
    std::vector<std::pair<Pending, bool>> finished;
    {
        std::lock_guard lock(life_->queue_mutex);
        for (auto it = life_->pending.begin(); it != life_->pending.end();) {
            auto cancelled = it->call.cancellation.stop_requested();
            if (cancelled || now >= it->expires) {
                finished.emplace_back(std::move(*it), cancelled);
                it = life_->pending.erase(it);
            } else
                ++it;
        }
    }
    for (auto &[waiter, cancelled] : finished) {
        if(life_->record_route) life_->record_route(cancelled?"error":"dropped",std::chrono::duration<double>(Clock::now()-waiter.started).count());
        waiter.complete({cancelled ? NormalHttpOutcome::cancelled : NormalHttpOutcome::busy});
    }
    advance(life_);
}
void NormalProgressHttp::cancel_waiters() {
    std::deque<Pending> pending;
    {
        std::lock_guard lock(life_->queue_mutex);
        pending.swap(life_->pending);
    }
    for (auto &request : pending)
        request.complete({NormalHttpOutcome::cancelled});
}
} // namespace seamless::gateway
