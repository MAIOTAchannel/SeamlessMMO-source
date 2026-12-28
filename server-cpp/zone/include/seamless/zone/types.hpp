#pragma once
#include <array>
#include <cmath>
#include <algorithm>
#include <cstdint>

namespace seamless::zone {
struct Vec3 {
    float x{}, y{}, z{};
};
struct Quat {
    float x{}, y{}, z{}, w{1};
};
struct Matrix4 {
    std::array<float, 16> columns{};
};
struct WorldOrigin {
    double x{}, y{}, z{};
};
struct EntityId {
    std::int32_t value{};
    bool operator==(const EntityId &) const = default;
};
struct ShapeId {
    std::uint64_t value{};
    bool operator==(const ShapeId &) const = default;
};

constexpr Vec3 operator+(Vec3 a, Vec3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
constexpr Vec3 operator-(Vec3 a, Vec3 b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
constexpr Vec3 operator*(Vec3 a, float b) { return {a.x * b, a.y * b, a.z * b}; }
constexpr Vec3 operator/(Vec3 a, float b) { return {a.x / b, a.y / b, a.z / b}; }
constexpr float dot(Vec3 a, Vec3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
constexpr Vec3 cross(Vec3 a, Vec3 b) {
    return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x};
}
constexpr Vec3 scale(Vec3 a, Vec3 b) { return {a.x * b.x, a.y * b.y, a.z * b.z}; }
inline float magnitude(Vec3 v) { return std::sqrt(dot(v, v)); }
inline float distance(Vec3 a, Vec3 b) { return magnitude(a - b); }
inline Vec3 normalized(Vec3 v) {
    float m = magnitude(v);
    return m > 1e-5f ? v / m : Vec3{};
}
inline float angle(Vec3 a, Vec3 b) {
    float denominator = std::sqrt(dot(a, a) * dot(b, b));
    if (denominator < 1e-15f)
        return 0;
    return static_cast<float>(std::acos(double(std::clamp(dot(a, b) / denominator, -1.f, 1.f)))) * 57.29578f;
}
constexpr Vec3 reflect(Vec3 direction, Vec3 normal) {
    return normal * (-2.f * dot(normal, direction)) + direction;
}
} // namespace seamless::zone
