#pragma once
#include <chrono>
#include <functional>
#include <memory>
#include <stop_token>
#include <string>
namespace seamless::gateway {
class Ports;
// Transport slots shared by the three independent recovery HTTP queues. Each instance
// owns its own concurrency limit and waiting deadlines (the C# clients' WaitAsync).
class RecoveryHttpSlots {
public:
    enum class Rejection { timed_out, closed };
    struct Job {
        std::function<void(std::stop_token)> send;
        std::function<void(Rejection)> reject;
        std::chrono::steady_clock::time_point deadline;
    };
    RecoveryHttpSlots(Ports &,std::string name,unsigned concurrency,std::function<void()> close_intake={});
    void submit(Job job) const;
private:
    struct Queue;
    std::shared_ptr<Queue> queue_;
};
}
