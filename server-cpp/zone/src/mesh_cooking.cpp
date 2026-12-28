#include "cooking.hpp"
using namespace physx;
namespace seamless::zone {
PxShape *cook_mesh(PxPhysics &sdk, PxMaterial &material, const Mesh &g, Vec3 scale_factors) {
    if (g.vertices.size() > UINT32_MAX || g.triangles.size() / 3 > UINT32_MAX || g.triangles.size() % 3)
        return nullptr;
    std::vector<PxVec3> v;
    for (auto p : g.vertices)
        v.push_back(PxVec3(p.x * scale_factors.x, p.y * scale_factors.y, p.z * scale_factors.z));
    PxBoundedData points;
    points.count = static_cast<PxU32>(v.size());
    points.data = v.data();
    points.stride = sizeof(PxVec3);
    PxCookingParams params(sdk.getTolerancesScale());
    params.midphaseDesc.setToDefault(g.recipe.fast_midphase ? PxMeshMidPhase::eBVH34
                                                            : PxMeshMidPhase::eBVH33);
    if (g.recipe.fast_midphase)
        params.midphaseDesc.mBVH34Desc.buildStrategy =
            g.recipe.favor_simulation ? PxBVH34BuildStrategy::eSAH : PxBVH34BuildStrategy::eFAST;
    else
        params.midphaseDesc.mBVH33Desc.meshCookingHint = g.recipe.favor_simulation
                                                             ? PxMeshCookingHint::eSIM_PERFORMANCE
                                                             : PxMeshCookingHint::eCOOKING_PERFORMANCE;
    params.meshWeldTolerance = g.recipe.weld_tolerance;
    if (!g.recipe.clean)
        params.meshPreprocessParams |= PxMeshPreprocessingFlag::eDISABLE_CLEAN_MESH;
    if (g.recipe.weld)
        params.meshPreprocessParams |= PxMeshPreprocessingFlag::eWELD_VERTICES;
    if (g.convex) {
        PxConvexMeshDesc desc;
        desc.points = points;
        desc.flags = PxConvexFlag::eCOMPUTE_CONVEX;
        auto *mesh = PxCreateConvexMesh(params, desc, sdk.getPhysicsInsertionCallback());
        if (!mesh)
            return nullptr;
        auto *shape =
            sdk.createShape(PxConvexMeshGeometry(mesh), material, true, PxShapeFlag::eSCENE_QUERY_SHAPE);
        mesh->release();
        return shape;
    }
    for (auto index : g.triangles)
        if (index >= v.size())
            return nullptr;
    PxTriangleMeshDesc desc;
    desc.points = points;
    desc.triangles.data = g.triangles.data();
    desc.triangles.count = static_cast<PxU32>(g.triangles.size() / 3);
    desc.triangles.stride = 3 * sizeof(PxU32);
    auto *mesh = PxCreateTriangleMesh(params, desc, sdk.getPhysicsInsertionCallback());
    if (!mesh)
        return nullptr;
    auto *shape =
        sdk.createShape(PxTriangleMeshGeometry(mesh), material, true, PxShapeFlag::eSCENE_QUERY_SHAPE);
    mesh->release();
    return shape;
}
} // namespace seamless::zone
