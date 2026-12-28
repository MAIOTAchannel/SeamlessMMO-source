#pragma once
#include <cstdint>

namespace seamless::zone {
struct FrameTime {
    std::uint64_t frame{}, fixed_tick{};
    float delta{}, time{}, unscaled_time{}, fixed_delta{0.02f};
};
class ZoneClock {
  public:
    virtual ~ZoneClock() = default;
    virtual FrameTime snapshot(bool fixed_phase) const = 0;
    virtual std::int64_t utc_ticks() const = 0;
};
class ManualClock final : public ZoneClock {
  public:
    void advance_frame(float scaled_delta, double elapsed) {
        ++frame_.frame;
        frame_.delta = scaled_delta;
        scaled_ += scaled_delta;
        elapsed_ += elapsed;
    }
    void advance_fixed(float step, double elapsed) {
        ++frame_.fixed_tick;
        frame_.fixed_delta = step;
        fixed_ += step;
        fixed_elapsed_ += elapsed;
    }
    void set_utc_ticks(std::int64_t value) { utc_ = value; }
    std::int64_t utc_ticks() const override { return utc_; }
    FrameTime snapshot(bool fixed_phase) const override {
        auto result = frame_;
        if (fixed_phase)
            result.delta = result.fixed_delta;
        result.time = static_cast<float>(fixed_phase ? fixed_ : scaled_);
        result.unscaled_time = static_cast<float>(fixed_phase ? fixed_elapsed_ : elapsed_);
        return result;
    }

  private:
    FrameTime frame_;
    double scaled_{}, elapsed_{}, fixed_{}, fixed_elapsed_{};
    std::int64_t utc_{};
};
} // namespace seamless::zone
