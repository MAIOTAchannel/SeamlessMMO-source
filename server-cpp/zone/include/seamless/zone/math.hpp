#pragma once
#include "types.hpp"
#include <bit>
#include <limits>
#include <numbers>

namespace seamless::zone {
inline constexpr Vec3 up{0, 1, 0}, down{0, -1, 0}, forward{0, 0, 1}, right{1, 0, 0}, one{1, 1, 1}, zero{};
inline constexpr float pi = std::numbers::pi_v<float>, deg_to_rad = pi * 2.f / 360.f,
                       rad_to_deg = 1.f / deg_to_rad;
inline Vec3 project(Vec3 v, Vec3 n) {
    float d = dot(n, n);
    return d < std::numeric_limits<float>::denorm_min() ? zero : n * (dot(v, n) / d);
}
inline Vec3 project_on_plane(Vec3 v, Vec3 n) { return v - project(v, n); }
inline float sin(float x) { return static_cast<float>(std::sin(double(x))); }
inline float cos(float x) { return static_cast<float>(std::cos(double(x))); }
inline float asin(float x) { return static_cast<float>(std::asin(double(x))); }
inline float pow(float x, float y) { return static_cast<float>(std::pow(double(x), double(y))); }
inline float sqrt(float x) { return static_cast<float>(std::sqrt(double(x))); }
inline bool approximately(float a, float b) {
    return std::abs(b - a) <
           std::max(1e-6f * std::max(std::abs(a), std::abs(b)), std::numeric_limits<float>::denorm_min() * 8);
}
inline int to_int(double rounded) {
    if (!(rounded >= INT32_MIN && rounded <= INT32_MAX))
        return INT32_MIN;
    return static_cast<int>(rounded);
}
inline int floor_to_int(float x) { return to_int(std::floor(double(x))); }
inline int round_to_int(float x) { return to_int(std::nearbyint(double(x))); }
inline int next_power_of_two(int x) {
    if (x <= 0)
        return 0;
    return std::bit_cast<int>(std::bit_ceil(static_cast<unsigned>(x)));
}
template <class T> constexpr T min(T a, T b) { return a < b ? a : b; }
template <class T> constexpr T max(T a, T b) { return a > b ? a : b; }
inline float abs(float x) { return std::abs(x); }
template <class T> constexpr T clamp(T x, T lo, T hi) { return x < lo ? lo : (x > hi ? hi : x); }
constexpr float clamp01(float x) { return clamp(x, 0.f, 1.f); }
constexpr float dot(Quat a, Quat b) { return a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w; }
inline Quat normalized(Quat q) {
    float m = sqrt(dot(q, q));
    return m < std::numeric_limits<float>::denorm_min() ? Quat{} : Quat{q.x / m, q.y / m, q.z / m, q.w / m};
}
constexpr Quat operator*(Quat a, Quat b) {
    return {a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y, a.w * b.y + a.y * b.w + a.z * b.x - a.x * b.z,
            a.w * b.z + a.z * b.w + a.x * b.y - a.y * b.x, a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z};
}
constexpr Vec3 operator*(Quat q, Vec3 p) {
    float x = q.x * 2.f, y = q.y * 2.f, z = q.z * 2.f;
    return {(1.f - (q.y * y + q.z * z)) * p.x + (q.x * y - q.w * z) * p.y + (q.x * z + q.w * y) * p.z,
            (q.x * y + q.w * z) * p.x + (1.f - (q.x * x + q.z * z)) * p.y + (q.y * z - q.w * x) * p.z,
            (q.x * z - q.w * y) * p.x + (q.y * z + q.w * x) * p.y + (1.f - (q.x * x + q.y * y)) * p.z};
}
inline Quat inverse(Quat q) {
    float n = dot(q, q);
    return n > 0 ? Quat{-q.x / n, -q.y / n, -q.z / n, q.w / n} : Quat{};
}
inline Quat euler(Vec3 degrees) {
    Vec3 r = degrees * (deg_to_rad * .5f);
    return Quat{0, sin(r.y), 0, cos(r.y)} * Quat{sin(r.x), 0, 0, cos(r.x)} * Quat{0, 0, sin(r.z), cos(r.z)};
}
inline Quat blend(Quat a, Quat b, float wa, float wb) {
    return normalized(
        Quat{a.x * wa + b.x * wb, a.y * wa + b.y * wb, a.z * wa + b.z * wb, a.w * wa + b.w * wb});
}
inline Quat lerp(Quat a, Quat b, float t) {
    t = clamp01(t);
    return blend(a, b, 1 - t, dot(a, b) < 0 ? -t : t);
}
inline Quat rotate_towards(Quat a, Quat b, float max_degrees) {
    float d = dot(a, b);
    float cosine = std::min(std::abs(d), 1.f);
    if (cosine > 1.f - 1e-6f)
        return b;
    float theta = static_cast<float>(std::acos(double(cosine)));
    float t = std::min(1.f, max_degrees / (theta * 2.f * rad_to_deg));
    float wb = sin(t * theta) / sin(theta);
    return blend(a, b, sin((1 - t) * theta) / sin(theta), d < 0 ? -wb : wb);
}
inline Quat from_to_rotation(Vec3 from, Vec3 to) {
    auto a = normalized(from), b = normalized(to);
    if (dot(a, a) == 0 || dot(b, b) == 0)
        return {};
    auto axis = cross(a, b);
    float w = 1.f + dot(a, b);
    if (w < 1e-6f) {
        axis = normalized(cross(a, std::abs(a.x) < .9f ? right : up));
        return {axis.x, axis.y, axis.z, 0};
    }
    return normalized(Quat{axis.x, axis.y, axis.z, w});
}
inline Quat look_rotation(Vec3 direction, Vec3 upwards = up) {
    auto z = normalized(direction), x = normalized(cross(upwards, z));
    if (dot(x, x) == 0)
        return from_to_rotation(forward, z);
    auto y = cross(z, x);
    float trace = x.x + y.y + z.z;
    if (trace > 0) {
        float s = 2 * sqrt(trace + 1);
        return {(y.z - z.y) / s, (z.x - x.z) / s, (x.y - y.x) / s, s * .25f};
    }
    if (x.x >= y.y && x.x >= z.z) {
        float s = 2 * sqrt(1 + x.x - y.y - z.z);
        return {s * .25f, (x.y + y.x) / s, (x.z + z.x) / s, (y.z - z.y) / s};
    }
    if (y.y > z.z) {
        float s = 2 * sqrt(1 + y.y - x.x - z.z);
        return {(x.y + y.x) / s, s * .25f, (y.z + z.y) / s, (z.x - x.z) / s};
    }
    float s = 2 * sqrt(1 + z.z - x.x - y.y);
    return {(x.z + z.x) / s, (y.z + z.y) / s, s * .25f, (x.y - y.x) / s};
}
constexpr Vec3 multiply_vector(const Matrix4 &m, Vec3 p) {
    auto &a = m.columns;
    return {a[0] * p.x + a[4] * p.y + a[8] * p.z, a[1] * p.x + a[5] * p.y + a[9] * p.z,
            a[2] * p.x + a[6] * p.y + a[10] * p.z};
}
inline float sqr_magnitude(Vec3 v) { return dot(v, v); }
inline void normalize(Vec3 &v) { v = normalized(v); }
inline Vec3 euler_angles(Quat q) {
    float sx = clamp(2 * (q.w * q.x - q.y * q.z), -1.f, 1.f);
    float x = asin(sx);
    float y = std::atan2(2 * (q.x * q.z + q.w * q.y), 1 - 2 * (q.x * q.x + q.y * q.y));
    float z = std::atan2(2 * (q.x * q.y + q.w * q.z), 1 - 2 * (q.x * q.x + q.z * q.z));
    if (std::abs(sx) > .999999f) {
        y = std::atan2(2 * (q.w * q.y - q.x * q.z), 1 - 2 * (q.y * q.y + q.z * q.z));
        z = 0;
    }
    auto positive = [](float r) {
        float d = r * rad_to_deg;
        if (d < -.0001f * rad_to_deg)
            d += 360;
        else if (d > 360 - .0001f * rad_to_deg)
            d -= 360;
        return d;
    };
    return {positive(x), positive(y), positive(z)};
}
constexpr Vec3 multiply_point_3x4(const Matrix4 &m, Vec3 p) {
    auto &a = m.columns;
    return {a[0] * p.x + a[4] * p.y + a[8] * p.z + a[12], a[1] * p.x + a[5] * p.y + a[9] * p.z + a[13],
            a[2] * p.x + a[6] * p.y + a[10] * p.z + a[14]};
}
} // namespace seamless::zone
