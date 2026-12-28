#pragma once
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress_http_gate.hpp>
#include <seamless/common/http.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <boost/url/parse.hpp>
namespace seamless::gateway {
class SocialHttpClient {
    using Callback=std::function<void(NormalHttpResult)>;
    struct Waiting {
        common::HttpCall call;
        JoinDeadline deadline;
        Callback callback;
    };
    struct Shared {
        common::HttpClientPool pool{16,32};
        std::stop_source stop;
        std::mutex mutex;
        std::condition_variable idle;
        std::deque<Waiting> waiting;
        unsigned active{}, callbacks{};
        bool closed{};
    };
    std::shared_ptr<Shared> shared_=std::make_shared<Shared>();
    std::string origin_,secret_;
    static void dispatch(const std::shared_ptr<Shared> &shared,Waiting w) {
        w.call.cancellation=shared->stop.get_token();
        auto finish=[shared,callback=std::move(w.callback)](common::HttpResult result) mutable {
            NormalHttpResult response{NormalHttpOutcome::unavailable};
            if (shared->stop.stop_requested()) response.outcome=NormalHttpOutcome::cancelled;
            else if (!result.error && result.response && result.response->result_int()/100==2)
                response={NormalHttpOutcome::response,std::move(result.response->body())};
            {
                std::lock_guard lock(shared->mutex);
                --shared->active;
                ++shared->callbacks;
            }
            pump_shared(shared,std::chrono::steady_clock::now());
            try { callback(std::move(response)); } catch (...) {}
            std::lock_guard lock(shared->mutex);
            --shared->callbacks;
            shared->idle.notify_all();
        };
        try { shared->pool.request(std::move(w.call),finish); }
        catch (...) { finish({}); }
    }
  public:
    SocialHttpClient(Ports &p,std::string name) : origin_(p.config.progress_address),secret_(p.config.progress_secret) {
        auto uri=boost::urls::parse_uri(origin_);
        if (!uri || !uri->has_authority() || uri->host().empty() || (uri->scheme()!="http" && uri->scheme()!="https") ||
            uri->has_userinfo() || uri->has_query() || uri->has_fragment() ||
            (!uri->encoded_path().empty() && uri->encoded_path()!="/") || gameshared::is_null_or_whitespace(secret_))
            throw std::invalid_argument("Invalid social Progress origin or credential");
        if (origin_.ends_with('/')) origin_.pop_back();
        auto shared=shared_;
        p.register_executor(std::move(name),{[shared]{std::lock_guard lock(shared->mutex); shared->closed=true;},[shared]{shared->stop.request_stop();},
            [shared](JoinDeadline end) {
                std::unique_lock lock(shared->mutex);
                return shared->idle.wait_until(lock,end,[&]{return shared->active==0 && shared->callbacks==0;});
            }});
    }
    static void pump_shared(const std::shared_ptr<Shared> &shared,JoinDeadline now) {
        for (;;) {
            Waiting item;
            bool expired;
            {
                std::lock_guard lock(shared->mutex);
                if (shared->closed || shared->waiting.empty()) return;
                expired=now>=shared->waiting.front().deadline;
                if (!expired && shared->active>=16) return;
                item=std::move(shared->waiting.front());
                shared->waiting.pop_front();
                if (!expired) ++shared->active;
            }
            if (expired) item.callback({NormalHttpOutcome::busy});
            else dispatch(shared,std::move(item));
        }
    }
    void pump(JoinDeadline now) const { pump_shared(shared_,now); }
    void post(std::string_view path,std::string body,JoinDeadline now,Callback done) const {
        if (body.size()>4096) { done({NormalHttpOutcome::invalid_input}); return; }
        pump(now);
        common::HttpCall call;
        call.url=origin_+std::string(path);
        call.method=common::http::verb::post;
        call.body=std::move(body);
        call.headers.set(common::http::field::content_type,"application/json");
        call.headers.set("X-Progress-Secret",secret_);
        call.timeout=std::chrono::seconds(3);
        call.body_limit=1024*1024;
        call.skip_non_success_body=true;
        std::optional<NormalHttpOutcome> failure;
        {
            std::lock_guard lock(shared_->mutex);
            if (shared_->closed) failure=NormalHttpOutcome::cancelled;
            else if (shared_->waiting.size()+shared_->active>=48) failure=NormalHttpOutcome::busy;
            else shared_->waiting.push_back({std::move(call),now+std::chrono::seconds(1),std::move(done)});
        }
        if (failure) { done({*failure}); return; }
        pump(now);
    }
    void cancel_waiters() {
        std::deque<Waiting> pending;
        { std::lock_guard lock(shared_->mutex); pending.swap(shared_->waiting); }
        for (auto &w : pending) w.callback({NormalHttpOutcome::cancelled});
    }
};
} // namespace seamless::gateway
