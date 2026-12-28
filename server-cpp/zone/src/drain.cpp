#include <boost/json.hpp>
#include <seamless/common/http.hpp>
#include <seamless/zone/drain.hpp>
namespace seamless::zone {
Drain::Drain(std::string address) : base_(std::move(address)) {
    while (base_.ends_with('/'))
        base_.pop_back();
}
bool Drain::update(float now, bool terminate, const std::string &id, std::size_t remaining,
                   const std::function<void(bool)> &set_draining, const std::function<void()> &stop_outbox,
                   const std::function<bool()> &stopped) {
    using namespace std::chrono_literals;
    const auto url = base_ + "/api/zones/" + id + "/drain";
    if (terminate) {
        if (!draining_) {
            draining_ = true;
            began_ = now;
            set_draining(true);
            if (!id.empty())
                report_url_ = url;
        }
        cancellable_ = false;
    }
    if (report_.valid() && report_.wait_for(0s) == std::future_status::ready) {
        if (report_.get() || attempts_ == 3)
            report_url_.clear();
        next_report_ = now + 1.f;
    }
    if (!report_url_.empty() && !report_.valid() && now >= next_report_) {
        ++attempts_;
        report_ = std::async(std::launch::async, [target = report_url_] {
            common::HttpCall call;
            call.url = target;
            auto r = common::post_json(call, boost::json::object{});
            return r.response && r.response->result_int() / 100 == 2;
        });
    }
    if (poll_.valid() && poll_.wait_for(0s) == std::future_status::ready) {
        auto result = poll_.get();
        next_poll_ = now + 3.f;
        if (result && polled_id_ == id && (!draining_ || cancellable_) && *result != draining_) {
            draining_ = *result;
            cancellable_ = *result;
            began_ = now;
            set_draining(*result);
        }
    }
    if (!poll_.valid() && now >= next_poll_) {
        next_poll_ = now + 3.f;
        if ((!draining_ || cancellable_) && !id.empty()) {
            polled_id_ = id;
            poll_ = std::async(std::launch::async, [url]() -> std::optional<bool> {
                common::HttpCall call;
                call.url = url;
                auto r = common::http_request(call);
                if (!r.response || r.response->result_int() / 100 != 2)
                    return {};
                boost::system::error_code error;
                auto json = boost::json::parse(r.response->body(), error);
                if (error || !json.is_object())
                    return {};
                auto v = json.as_object().if_contains("draining");
                if (!v || !v->is_bool())
                    return {};
                return v->as_bool();
            });
        }
    }
    if (!draining_ || (remaining > 0 && now - began_ <= 60.f))
        return false;
    if (!stopping_) {
        stopping_ = true;
        stop_began_ = now;
        stop_outbox();
    }
    return stopped() || now - stop_began_ >= 5.f;
}
} // namespace seamless::zone
