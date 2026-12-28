#pragma once
#include "types.hpp"
#include <charconv>
#include <optional>
#include <span>
#include <limits>
#include <string_view>

namespace seamless::zone {
inline double parse_origin(std::string_view text, double fallback) {
    constexpr auto whitespace = " \t\n\r\f\v";
    auto first = text.find_first_not_of(whitespace);
    if (first == text.npos)
        return fallback;
    text = text.substr(first, text.find_last_not_of(whitespace) - first + 1);
    if (text.front() == '+') {
        text.remove_prefix(1);
        if (text.starts_with('-'))
            return std::numeric_limits<double>::quiet_NaN();
    }
    double result{};
    auto [end, error] = std::from_chars(text.data(), text.data() + text.size(), result);
    if (error != std::errc{} || end != text.data() + text.size() || !std::isfinite(result))
        return std::numeric_limits<double>::quiet_NaN();
    return result;
}
inline bool translate_scene_roots(std::span<Vec3> roots, WorldOrigin origin) {
    constexpr double limit = std::numeric_limits<float>::max();
    auto fits = [](double x) { return std::abs(x) <= limit; };
    if (!fits(origin.x) || !fits(origin.y) || !fits(origin.z))
        return false;
    Vec3 delta{static_cast<float>(-origin.x), static_cast<float>(-origin.y), static_cast<float>(-origin.z)};
    // ServerZoneCoordinateOrigin.Awake compares delta to zero via Vector3.operator!=.
    if (dot(delta, delta) < 1e-5f * 1e-5f)
        return true;
    for (auto p : roots) {
        if (!fits(double(p.x) + delta.x) || !fits(double(p.y) + delta.y) || !fits(double(p.z) + delta.z))
            return false;
    }
    for (auto &p : roots)
        p = p + delta;
    return true;
}
} // namespace seamless::zone
