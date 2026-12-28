#pragma once
#include "types.hpp"
#include <optional>
#include <seamless/gameshared/zone_geometry.hpp>

namespace seamless::zone {
inline std::optional<Vec3> translate_frame(WorldOrigin from, WorldOrigin to, Vec3 point) {
    using Frame = gameshared::ZoneCoordinateFrame;
    auto source = Frame::create(Frame::current_protocol_version, {from.x, from.y, from.z});
    auto target = Frame::create(Frame::current_protocol_version, {to.x, to.y, to.z});
    if (!source || !target)
        return {};
    auto result = source->translate_to(*target, {point.x, point.y, point.z});
    if (!result)
        return {};
    return Vec3{(*result)[0], (*result)[1], (*result)[2]};
}
inline std::optional<Vec3> to_local(WorldOrigin origin, Vec3 world) {
    return translate_frame({}, origin, world);
}
inline std::optional<Vec3> to_world(WorldOrigin origin, Vec3 local) {
    return translate_frame(origin, {}, local);
}
} // namespace seamless::zone
