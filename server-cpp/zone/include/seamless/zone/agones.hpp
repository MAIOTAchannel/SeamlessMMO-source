#pragma once
#include <future>
#include <string>
namespace seamless::zone {
class Agones {
public:
    explicit Agones(std::string port);
    void update(float unscaled, bool registered);
    void shutdown();
private:
    std::string base_;
    std::future<bool> health_, ready_;
    bool shutdown_sent_{};
    float next_health_{}, next_ready_{};
    bool announced_{};
    std::future<bool> post(const char* path);
};
}
