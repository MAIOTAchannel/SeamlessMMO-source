#pragma once
#include "player_movement.hpp"
#include "world_pack.hpp"

namespace seamless::zone {
inline MovementConfig prefab_movement(const world_node &root) {
    MovementConfig config;
    auto vector = [](const boost::json::value& value) {
        const auto& a = value.as_array();
        return Vec3{a.at(0).to_number<float>(), a.at(1).to_number<float>(), a.at(2).to_number<float>()};
    };
    config.lossy_scale = vector(root.properties.at("scale"));
    for (const auto &shape : root.shapes) {
        if (shape.type != "CapsuleCollider") continue;
        config.center = vector(shape.dimensions.at("center"));
        config.height = shape.dimensions.at("height").to_number<float>();
        config.radius = shape.dimensions.at("radius").to_number<float>();
        config.axis = shape.dimensions.at("direction").to_number<int>();
        break;
    }
    for (const auto &script : root.properties.at("scripts").as_array()) {
        if (script.at("type").as_string() != "PlayerMovement") continue;
        const auto &fields = script.at("fields");
        config.move_speed = fields.at("moveSpeed").to_number<float>();
        config.sprint_speed = fields.at("sprintSpeed").to_number<float>();
        config.acceleration = fields.at("acceleration").to_number<float>();
        config.deceleration = fields.at("deceleration").to_number<float>();
        config.gravity = fields.at("gravity").to_number<float>();
        config.jump_speed = fields.at("jumpSpeed").to_number<float>();
        config.stick = fields.at("groundStickVelocity").to_number<float>();
        config.buffer = fields.at("jumpBufferTime").to_number<float>();
        config.coyote = fields.at("coyoteTime").to_number<float>();
        config.skin = fields.at("skinWidth").to_number<float>();
        config.probe = fields.at("groundProbeDistance").to_number<float>();
        config.slope = fields.at("maxSlopeAngle").to_number<float>();
        config.slides = fields.at("maxSlideIterations").to_number<int>();
        config.filter.layer_mask = static_cast<std::uint32_t>(fields.at("collisionMask").to_number<std::int32_t>());
        break;
    }
    return config;
}
} // namespace seamless::zone
