#pragma once
#include <functional>
#include <memory>

namespace seamless::common {
// Keep this process-wide listener alive until service shutdown finishes.
class ShutdownSignal {
public:
    ShutdownSignal();
    ~ShutdownSignal();
    void request_stop();
    bool stop_requested() const;
    void wait() const;
    void on_stop(std::function<void()> callback);
private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};
}
