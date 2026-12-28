#pragma once
#include <seamless/zone/physx_scene.hpp>
#include <PxPhysicsAPI.h>
namespace seamless::zone {
physx::PxShape *cook_mesh(physx::PxPhysics &, physx::PxMaterial &, const Mesh &, Vec3 scale);
physx::PxShape *cook_heightfield(physx::PxPhysics &, physx::PxMaterial &, const Heightfield &, Vec3 scale);
} // namespace seamless::zone
