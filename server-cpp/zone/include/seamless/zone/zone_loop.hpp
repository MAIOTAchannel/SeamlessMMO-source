#pragma once
#include "frame_time.hpp"
#include <functional>
#include <string_view>
namespace seamless::zone {
struct FrameSystems {
    using Tick = std::function<void(const FrameTime&)>;
    Tick bounded_metrics, admission, respawn, vitals, guardian, drain_wave, interest, boundary, router, enemy_ownership;
    Tick enemy_registration, movement_input, poll, ai, movement, spawn, combat, skill, projectiles, drain;
    Tick movement_publish, npc, ghost, flush;
    std::function<void(std::string_view,double)> measure_span;
};
class ZoneLoop {
public:
    void frame(double elapsed, std::int64_t utc_ticks, const FrameSystems&);
private:
    ManualClock clock_;
    double accumulator_{};
};
}
