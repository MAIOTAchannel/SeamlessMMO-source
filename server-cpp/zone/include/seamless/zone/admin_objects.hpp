#pragma once
#include <optional>
#include <seamless/gameshared/contracts.hpp>
#include <seamless/zone/types.hpp>
#include <string_view>
#include <vector>

namespace seamless::zone {
class PhysxScene;
enum class AdminPrimitive { cube, sphere, cylinder };
struct AdminObject {
    AdminPrimitive primitive;
    Vec3 position;
    Quat rotation;
    Vec3 scale;
};
std::optional<AdminObject> create_admin_object(std::string_view key, Vec3 position, Quat rotation,
                                               Vec3 scale);
class AdminColliders {
public:
    explicit AdminColliders(PhysxScene& scene) : scene_(scene) {}
    bool publish(int handle, const AdminObject& object);
    void destroy(int handle);
    void finish_frame();
private:
    PhysxScene& scene_;
    std::vector<ShapeId> retired_;
};
bool valid_admin_placement(const gameshared::AdminWorldPlacementDto &, std::string &error);
} // namespace seamless::zone
