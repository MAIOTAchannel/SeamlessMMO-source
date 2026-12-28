#include <algorithm>
#include <cmath>
#include <seamless/zone/admin_objects.hpp>
#include <seamless/zone/physx_scene.hpp>
#include <seamless/zone/shape_ids.hpp>

namespace seamless::zone {
namespace {
std::optional<AdminPrimitive> primitive_for(std::string_view key) {
    if (key == "Admin/Builtin/Cube")
        return AdminPrimitive::cube;
    if (key == "Admin/Builtin/Sphere")
        return AdminPrimitive::sphere;
    if (key == "Admin/Builtin/Cylinder")
        return AdminPrimitive::cylinder;
    return {};
}
} // namespace
std::optional<AdminObject> create_admin_object(std::string_view key, Vec3 position, Quat rotation,
                                               Vec3 scale) {
    auto primitive = primitive_for(key);
    if (!primitive)
        return {};
    return AdminObject{*primitive,
                       position,
                       rotation,
                       {std::clamp(scale.x, .05f, 100.f), std::clamp(scale.y, .05f, 100.f),
                        std::clamp(scale.z, .05f, 100.f)}};
}
bool AdminColliders::publish(int handle, const AdminObject &object) {
    Collider body{};
    body.id = runtime_shape_id("admin/"+std::to_string(handle));
    body.pose = {object.position, object.rotation};
    body.scale = object.scale;
    switch (object.primitive) {
    case AdminPrimitive::cube:
        body.geometry = Box{{.5f, .5f, .5f}};
        break;
    case AdminPrimitive::sphere:
        body.geometry = Sphere{.5f};
        break;
    case AdminPrimitive::cylinder:
        body.geometry = LocalCapsule{.5f, .5f, 1};
        break;
    }
    return scene_.add(body);
}
void AdminColliders::destroy(int handle) {
    // NetworkEntitySpawner.Release uses Object.Destroy in PlayMode.
    retired_.push_back(runtime_shape_id("admin/"+std::to_string(handle)));
}
void AdminColliders::finish_frame() {
    for(auto id:retired_)scene_.remove(id);
    retired_.clear();
}
bool valid_admin_placement(const gameshared::AdminWorldPlacementDto &p, std::string &error) {
    error.clear();
    const auto finite = {p.position_x, p.position_y, p.position_z, p.rotation_x, p.rotation_y,
                         p.rotation_z, p.rotation_w, p.scale_x,    p.scale_y,    p.scale_z};
    if (!gameshared::is_admin_identifier(p.object_id) || !gameshared::is_admin_identifier(p.zone_name) ||
        !gameshared::is_admin_payload_json(p.metadata_json) ||
        !std::all_of(finite.begin(), finite.end(), [](float x) { return std::isfinite(x); }) ||
        p.scale_x <= 0 || p.scale_y <= 0 || p.scale_z <= 0 || p.scale_x > 100 || p.scale_y > 100 ||
        p.scale_z > 100) {
        error = "ObjectId、ゾーン、座標またはスケールが不正です。";
        return false;
    }
    const float norm = p.rotation_x * p.rotation_x + p.rotation_y * p.rotation_y +
                       p.rotation_z * p.rotation_z + p.rotation_w * p.rotation_w;
    if (std::abs(norm - 1.f) > .001f) {
        error = "回転は単位クォータニオンで指定してください。";
        return false;
    }
    using Kind = gameshared::AdminWorldPlacementKind;
    if (p.kind == Kind::spawner)
        return gameshared::is_admin_catalog_key(p.enemy_definition_id) && p.spawn_max_alive >= 0 &&
               p.spawn_max_alive <= 10000 && p.spawn_radius >= 0;
    if (p.kind == Kind::npc)
        return gameshared::is_admin_catalog_key(p.enemy_definition_id);
    return primitive_for(p.prefab_id).has_value();
}
} // namespace seamless::zone
