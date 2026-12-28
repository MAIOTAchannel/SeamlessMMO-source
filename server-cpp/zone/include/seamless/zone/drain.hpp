#pragma once
#include <future>
#include <functional>
#include <optional>
#include <string>
namespace seamless::zone {
class Drain {
public:
    explicit Drain(std::string address);
    bool update(float unscaled, bool terminate, const std::string& zone_id, std::size_t remaining,
                const std::function<void(bool)>& set_draining, const std::function<void()>& stop_outbox,
                const std::function<bool()>& stopped);
private:
    std::string base_, polled_id_, report_url_;
    std::future<std::optional<bool>> poll_;
    std::future<bool> report_;
    int attempts_{};
    float next_poll_{3}, next_report_{}, began_{}, stop_began_{};
    bool draining_{}, cancellable_{}, stopping_{};
};
}
