#pragma once
#include "types.hpp"
#include <limits>
#include <optional>
#include <random>
namespace seamless::zone {
struct Vec2 {
    float x{}, y{};
};
class Random {
  public:
    virtual ~Random() = default;
    virtual int range(int minimum, int maximum) = 0;
    virtual float range(float minimum, float maximum) = 0;
    virtual Vec2 inside_unit_circle() = 0;
};
class SeededRandom final : public Random {
  public:
    explicit SeededRandom(std::uint32_t seed) : engine_(seed) {}
    int range(int minimum, int maximum) override {
        if (minimum == maximum)
            return minimum;
        if (minimum > maximum)
            return std::uniform_int_distribution<int>(maximum + 1, minimum)(engine_);
        return std::uniform_int_distribution<int>(minimum, maximum - 1)(engine_);
    }
    float range(float minimum, float maximum) override {
        double t = static_cast<double>(engine_()) / engine_.max();
        return static_cast<float>(std::lerp(static_cast<double>(minimum), static_cast<double>(maximum), t));
    }
    Vec2 inside_unit_circle() override {
        for (;;) {
            Vec2 p{range(-1.f, 1.f), range(-1.f, 1.f)};
            if (p.x * p.x + p.y * p.y <= 1.f)
                return p;
        }
    }

  private:
    std::mt19937 engine_;
};
} // namespace seamless::zone
