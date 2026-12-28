#pragma once
#include <cstddef>
#include <stdexcept>
namespace seamless::gateway {
// Waiting entries only (RemoteProgressCoordinator.cs:1069-1075). Owned by the main loop.
class ProgressUserLane {
    std::size_t count_{}, bytes_{};

  public:
    bool reserve(std::size_t bytes) {
        if (count_ >= 8 || bytes > 32768 - bytes_)
            return false;
        ++count_;
        bytes_ += bytes;
        return true;
    }
    void leave_wait(std::size_t bytes) {
        if (!count_ || bytes > bytes_)
            throw std::logic_error("Progress queue accounting underflow");
        --count_;
        bytes_ -= bytes;
    }
    bool empty() const { return !count_; }
};
} // namespace seamless::gateway
