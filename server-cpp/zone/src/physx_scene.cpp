#include <seamless/zone/physx_scene.hpp>
#include "cooking.hpp"
#include "reflected_hull.hpp"
#include <map>
#include <cstdio>
#include <cstring>
#include <tuple>
#include <stdexcept>
#include <limits>
using namespace physx;
namespace seamless::zone {
namespace {
PxVec3 px(Vec3 v) { return {v.x, v.y, v.z}; }
Vec3 vec(PxVec3 v) { return {v.x, v.y, v.z}; }
PxTransform px(Pose p) {
    return {px(p.position), PxQuat(p.rotation.x, p.rotation.y, p.rotation.z, p.rotation.w)};
}
struct ErrorReporter final : PxErrorCallback {
    void reportError(PxErrorCode::Enum code, const char *message, const char *file, int line) override {
        std::fprintf(stderr, "PhysX %d: %s (%s:%d)\n", static_cast<int>(code), message, file, line);
    }
};
struct Runtime {
    PxDefaultAllocator allocator;
    ErrorReporter errors;
    PxFoundation *foundation = PxCreateFoundation(PX_PHYSICS_VERSION, allocator, errors);
    PxPhysics *sdk =
        foundation ? PxCreatePhysics(PX_PHYSICS_VERSION, *foundation, PxTolerancesScale()) : nullptr;
    ~Runtime() {
        if (sdk)
            sdk->release();
        if (foundation)
            foundation->release();
    }
};
Runtime &runtime() {
    static Runtime shared;
    return shared;
}
struct Entry {
    ShapeId id;
    unsigned layer;
    bool trigger;
    PxRigidStatic *actor;
    bool terrain;
    std::optional<Pose> pending{};
    std::unique_ptr<detail::ReflectedHull> reflection{};
};
enum class Kind { ray, sweep, overlap };
bool contains_interior(const PxGeometry &geometry, PxVec3 p) {
    switch (geometry.getType()) {
    case PxGeometryType::eBOX: {
        auto h = static_cast<const PxBoxGeometry &>(geometry).halfExtents;
        auto a = p.abs();
        return a.x < h.x && a.y < h.y && a.z < h.z;
    }
    case PxGeometryType::eSPHERE: {
        float r = static_cast<const PxSphereGeometry &>(geometry).radius;
        return p.magnitudeSquared() < r * r;
    }
    case PxGeometryType::eCAPSULE: {
        auto &c = static_cast<const PxCapsuleGeometry &>(geometry);
        p.x -= std::clamp(p.x, -c.halfHeight, c.halfHeight);
        return p.magnitudeSquared() < c.radius * c.radius;
    }
    case PxGeometryType::eCUSTOM: {
        auto *reflected =
            static_cast<detail::ReflectedHull *>(static_cast<const PxCustomGeometry &>(geometry).callbacks);
        return contains_interior(reflected->hull, -p);
    }
    case PxGeometryType::eCONVEXMESH: {
        auto *mesh = static_cast<const PxConvexMeshGeometry &>(geometry).convexMesh;
        auto mesh_scale = static_cast<const PxConvexMeshGeometry &>(geometry).scale;
        p = mesh_scale.getInverse().transform(p);
        for (PxU32 i = 0; i < mesh->getNbPolygons(); ++i) {
            PxHullPolygon face;
            mesh->getPolygonData(i, face);
            auto &n = face.mPlane;
            if (n[0] * p.x + n[1] * p.y + n[2] * p.z + n[3] >= 0)
                return false;
        }
        return true;
    }
    default:
        return false;
    }
}
struct Filter final : PxQueryFilterCallback {
    QueryFilter query;
    Kind kind;
    bool multi;
    Vec3 origin;
    const PxGeometry *moving{};
    PxTransform start{PxIdentity};
    Filter(QueryFilter q, Kind k, bool m = false, Vec3 o = {}) : query(q), kind(k), multi(m), origin(o) {}
    PxQueryHitType::Enum accepted() const { return multi ? PxQueryHitType::eTOUCH : PxQueryHitType::eBLOCK; }
    PxQueryHitType::Enum preFilter(const PxFilterData &, const PxShape *shape, const PxRigidActor *actor,
                                   PxHitFlags &) override {
        auto &entry = *static_cast<Entry *>(actor->userData);
        if (!(query.layer_mask & (1u << entry.layer)) || entry.id == query.ignore ||
            (entry.trigger && !query.hit_triggers))
            return PxQueryHitType::eNONE;
        auto &geometry = shape->getGeometry();
        if (kind == Kind::ray &&
            contains_interior(geometry, PxShapeExt::getGlobalPose(*shape, *actor).transformInv(px(origin))))
            return PxQueryHitType::eNONE;
        return accepted();
    }
    PxQueryHitType::Enum postFilter(const PxFilterData &, const PxQueryHit &hit, const PxShape *shape,
                                    const PxRigidActor *actor) override {
        if (kind == Kind::sweep && static_cast<const PxSweepHit &>(hit).hadInitialOverlap()) {
            PxVec3 direction;
            float depth{};
            auto frame = PxShapeExt::getGlobalPose(*shape, *actor);
            auto *geom = &shape->getGeometry();
            auto from = start;
            if (geom->getType() == PxGeometryType::eCUSTOM) {
                auto *reflected = static_cast<detail::ReflectedHull *>(
                    static_cast<const PxCustomGeometry *>(geom)->callbacks);
                geom = &reflected->hull;
                from = reflected->query_pose(frame, start);
                frame = PxTransform(PxIdentity);
            }
            if (PxGeometryQuery::computePenetration(direction, depth, *moving, from, *geom, frame) &&
                depth > 0)
                return PxQueryHitType::eNONE;
        }
        return accepted();
    }
    PxQueryFilterData data() const {
        PxQueryFilterData d;
        d.flags = PxQueryFlag::eSTATIC | PxQueryFlag::ePREFILTER;
        if (kind == Kind::sweep)
            d.flags |= PxQueryFlag::ePOSTFILTER;
        return d;
    }
};
template <class H> Hit convert(const H &h) {
    const auto &entry = *static_cast<const Entry *>(h.actor->userData);
    auto face = h.faceIndex;
    auto &geometry = h.shape->getGeometry();
    if (entry.terrain)
        face = UINT32_MAX;
    else if (geometry.getType() == PxGeometryType::eTRIANGLEMESH) {
        auto *mesh = static_cast<const PxTriangleMeshGeometry &>(geometry).triangleMesh;
        if (face < mesh->getNbTriangles() && mesh->getTrianglesRemap())
            face = mesh->getTrianglesRemap()[face];
    }
    return {entry.id, vec(h.position), vec(h.normal), h.distance, face, h.faceIndex};
}
ShapeId convert(const PxOverlapHit &hit) { return static_cast<Entry *>(hit.actor->userData)->id; }
template <class Native, class Output> struct BoundedHits final : PxHitCallback<Native> {
    std::span<Output> output;
    std::size_t count{};
    BoundedHits(Native (&scratch)[32], std::span<Output> out)
        : PxHitCallback<Native>(scratch, 32), output(out) {}
    PxAgain processTouches(const Native *batch, PxU32 n) override {
        for (PxU32 i = 0; i < n && count < output.size(); ++i)
            output[count++] = convert(batch[i]);
        return count < output.size();
    }
};
constexpr auto flags = PxHitFlag::eDEFAULT;
struct CapsuleQuery {
    PxTransform pose;
    PxGeometryHolder geometry;
    explicit CapsuleQuery(Capsule c) : pose(px((c.end_a + c.end_b) * .5f)) {
        auto axis = px(c.end_b - c.end_a);
        float length = axis.normalize();
        if (length == 0)
            geometry.storeAny(PxSphereGeometry(c.radius));
        else {
            pose.q = PxShortestRotation(PxVec3(1, 0, 0), axis);
            geometry.storeAny(PxCapsuleGeometry(c.radius, length * .5f));
        }
    }
};
} // namespace
struct PhysxScene::Impl {
    PxPhysics *sdk = runtime().sdk;
    PxDefaultCpuDispatcher *dispatcher = PxDefaultCpuDispatcherCreate(0);
    PxScene *scene{};
    PxMaterial *material{};
    std::map<std::uint64_t, Entry> entries;
    using MeshKey = std::shared_ptr<const Mesh>;
    struct MeshLess {
        bool operator()(const MeshKey &a, const MeshKey &b) const {
            if (a == b)
                return false;
            auto metadata = [](const Mesh &m) {
                auto &r = m.recipe;
                return std::tuple{m.convex,
                                  r.clean,
                                  r.weld,
                                  r.fast_midphase,
                                  r.favor_simulation,
                                  r.weld_tolerance,
                                  m.vertices.size(),
                                  m.triangles.size()};
            };
            auto ma = metadata(*a), mb = metadata(*b);
            if (ma != mb)
                return ma < mb;
            static_assert(sizeof(Vec3) == 3 * sizeof(float));
            if (!a->vertices.empty()) {
                int cmp =
                    std::memcmp(a->vertices.data(), b->vertices.data(), a->vertices.size() * sizeof(Vec3));
                if (cmp)
                    return cmp < 0;
            }
            return a->triangles < b->triangles;
        }
    };
    std::map<MeshKey, PxShape *, MeshLess> meshes;
    std::size_t cook_count{};
    bool add_mesh_instance(PxRigidStatic &actor, const MeshInstance &instance, bool enabled,
                           std::unique_ptr<detail::ReflectedHull> &reflection) {
        if (!instance.asset)
            return false;
        PxMat33 basis(px(instance.columns[0]), px(instance.columns[1]), px(instance.columns[2]));
        // Polar decomposition. PxMeshScale carries the symmetric stretch and actor pose the rigid part.
        bool mirrored = basis.getDeterminant() < 0;
        if (mirrored)
            basis = basis * (-1.f);
        PxQuat axes;
        auto eigen = PxDiagonalize(basis.getTranspose() * basis, axes);
        if (eigen.minElement() <= 0)
            return false;
        PxMeshScale stretch(PxVec3(std::sqrt(eigen.x), std::sqrt(eigen.y), std::sqrt(eigen.z)),
                            axes.getConjugate());
        PxQuat rigid(basis * stretch.getInverse().toMat33());
        rigid.normalize();
        MeshKey key = instance.asset;
        auto it = meshes.find(key);
        if (it == meshes.end()) {
            auto *cooked = cook_mesh(*sdk, *material, *instance.asset, {1, 1, 1});
            if (!cooked)
                return false;
            it = meshes.emplace(key, cooked).first;
            ++cook_count;
        }
        PxGeometryHolder geometry(it->second->getGeometry());
        if (instance.asset->convex) {
            geometry.convexMesh().scale = stretch;
            if (mirrored) {
                reflection = std::make_unique<detail::ReflectedHull>(geometry.convexMesh());
                geometry.storeAny(PxCustomGeometry(*reflection));
            }
        } else {
            if (mirrored)
                stretch.scale = -stretch.scale;
            geometry.triangleMesh().scale = stretch;
        }
        auto *shape = sdk->createShape(geometry.any(), *material, true, PxShapeFlag::eSCENE_QUERY_SHAPE);
        if (!shape)
            return false;
        shape->setLocalPose(PxTransform(rigid));
        shape->setFlag(PxShapeFlag::eSCENE_QUERY_SHAPE, enabled);
        bool attached = actor.attachShape(*shape);
        shape->release();
        return attached;
    }
    Impl() {
        if (!sdk || !dispatcher)
            throw std::runtime_error("PhysX initialization failed");
        PxSceneDesc d(sdk->getTolerancesScale());
        d.cpuDispatcher = dispatcher;
        d.filterShader = PxDefaultSimulationFilterShader;
        scene = sdk->createScene(d);
        material = sdk->createMaterial(.5f, .5f, 0);
        if (!scene || !material)
            throw std::runtime_error("PhysX scene initialization failed");
    }
    ~Impl() {
        for (auto &[id, e] : entries)
            e.actor->release();
        for (auto &cached : meshes)
            cached.second->release();
        scene->release();
        material->release();
        dispatcher->release();
    }
};
PhysxScene::PhysxScene() : impl_(std::make_unique<Impl>()) {}
PhysxScene::~PhysxScene() = default;
bool PhysxScene::add(const Collider &c) {
    auto &s = *impl_;
    if (c.layer >= 32 || s.entries.contains(c.id.value) || !px(c.pose).isValid())
        return false;
    auto *actor = s.sdk->createRigidStatic(px(c.pose));
    if (!actor)
        return false;
    auto attach = [&](const PxGeometry &geom, PxQuat rotation = PxQuat(PxIdentity)) {
        auto *shape = s.sdk->createShape(geom, *s.material, true, PxShapeFlag::eSCENE_QUERY_SHAPE);
        if (!shape)
            return false;
        shape->setLocalPose(PxTransform(rotation));
        shape->setFlag(PxShapeFlag::eSCENE_QUERY_SHAPE, c.enabled);
        bool ok = actor->attachShape(*shape);
        shape->release();
        return ok;
    };
    std::unique_ptr<detail::ReflectedHull> reflection;
    auto scales = px(c.scale).abs();
    bool ok = std::visit(
        [&](auto const &g) -> bool {
            using T = std::decay_t<decltype(g)>;
            if constexpr (std::is_same_v<T, MeshInstance>)
                return s.add_mesh_instance(*actor, g, c.enabled, reflection);
            if constexpr (std::is_same_v<T, Box>)
                return attach(PxBoxGeometry(px(g.half_extents).multiply(scales)));
            if constexpr (std::is_same_v<T, Sphere>)
                return attach(PxSphereGeometry(g.radius * scales.maxElement()));
            if constexpr (std::is_same_v<T, LocalCapsule>) {
                if (g.axis > 2)
                    return false;
                PxVec3 axis(0);
                axis[g.axis] = 1;
                float r = g.radius * std::max(scales[(g.axis + 1) % 3], scales[(g.axis + 2) % 3]);
                float half = std::max(0.f, (g.segment_half_length + g.radius) * scales[g.axis] - r);
                if (half == 0)
                    return attach(PxSphereGeometry(r));
                return attach(PxCapsuleGeometry(r, half), PxShortestRotation(PxVec3(1, 0, 0), axis));
            }
            if constexpr (std::is_same_v<T, Mesh> || std::is_same_v<T, Heightfield>) {
                PxShape *shape{};
                if constexpr (std::is_same_v<T, Mesh>)
                    shape = cook_mesh(*s.sdk, *s.material, g, c.scale);
                else
                    shape = cook_heightfield(*s.sdk, *s.material, g, c.scale);
                if (!shape)
                    return false;
                shape->setFlag(PxShapeFlag::eSCENE_QUERY_SHAPE, c.enabled);
                bool added = actor->attachShape(*shape);
                shape->release();
                return added;
            }
        },
        c.geometry);
    if (!ok) {
        actor->release();
        return false;
    }
    PxShape *installed{};
    actor->getShapes(&installed, 1);
    if (c.contact_offset > 0)
        installed->setContactOffset(c.contact_offset);
    const bool terrain = c.terrain_mesh || std::holds_alternative<Heightfield>(c.geometry);
    auto entry = s.entries.emplace(c.id.value, Entry{c.id, c.layer, c.trigger, actor, terrain}).first;
    entry->second.reflection = std::move(reflection);
    actor->userData = &entry->second;
    s.scene->addActor(*actor);
    return true;
}
bool PhysxScene::remove(ShapeId id) {
    auto &entries = impl_->entries;
    auto it = entries.find(id.value);
    if (it == entries.end())
        return false;
    it->second.actor->release();
    entries.erase(it);
    return true;
}
std::size_t PhysxScene::mesh_cooks() const { return impl_->cook_count; }
std::optional<std::array<Vec3, 2>> PhysxScene::bounds(ShapeId id) const {
    auto it = impl_->entries.find(id.value);
    if (it == impl_->entries.end())
        return {};
    auto b = it->second.actor->getWorldBounds(1.f);
    return std::array{vec(b.minimum), vec(b.maximum)};
}
bool PhysxScene::set_enabled(ShapeId id, bool enabled) {
    auto it = impl_->entries.find(id.value);
    if (it == impl_->entries.end())
        return false;
    PxShape *shape{};
    if (it->second.actor->getShapes(&shape, 1) != 1)
        return false;
    shape->setFlag(PxShapeFlag::eSCENE_QUERY_SHAPE, enabled);
    return true;
}
bool PhysxScene::stage_pose(ShapeId id, Pose pose) {
    auto it = impl_->entries.find(id.value);
    if (it == impl_->entries.end() || !px(pose).isValid())
        return false;
    it->second.pending = pose;
    return true;
}
bool PhysxScene::stage_poses(std::span<const std::pair<ShapeId, Pose>> changes) {
    for (auto &[id, pose] : changes)
        if (!impl_->entries.contains(id.value) || !px(pose).isValid())
            return false;
    for (auto &[id, pose] : changes)
        impl_->entries.at(id.value).pending = pose;
    return true;
}
void PhysxScene::sync_transforms() {
    for (auto &[id, e] : impl_->entries)
        if (e.pending) {
            e.actor->setGlobalPose(px(*e.pending));
            e.pending.reset();
        }
}
std::optional<Hit> PhysxScene::ray(Vec3 o, Vec3 d, float len, QueryFilter q) const {
    Filter f(q, Kind::ray, false, o);
    PxRaycastBuffer b;
    impl_->scene->raycast(px(o), px(d), std::min(len, std::numeric_limits<float>::max()), b, flags, f.data(),
                          &f);
    if (b.hasBlock)
        return convert(b.block);
    return {};
}
std::optional<Hit> PhysxScene::sweep(Capsule c, Vec3 d, float len, QueryFilter q) const {
    CapsuleQuery geom(c);
    Filter f(q, Kind::sweep);
    PxSweepBuffer b;
    f.moving = &geom.geometry.any();
    f.start = geom.pose;
    impl_->scene->sweep(geom.geometry.any(), geom.pose, px(d),
                        std::min(len, std::numeric_limits<float>::max()), b, flags, f.data(), &f);
    if (b.hasBlock)
        return convert(b.block);
    return {};
}
bool PhysxScene::overlaps(Capsule c, QueryFilter q) const {
    CapsuleQuery geom(c);
    Filter f(q, Kind::overlap);
    PxOverlapBuffer b;
    auto data = f.data();
    data.flags |= PxQueryFlag::eANY_HIT;
    return impl_->scene->overlap(geom.geometry.any(), geom.pose, b, data, &f);
}
std::size_t PhysxScene::sphere_hits(Vec3 o, float radius, Vec3 d, float len, QueryFilter q,
                                    std::span<Hit> out) const {
    if (out.empty())
        return 0;
    PxSweepHit scratch[32];
    BoundedHits<PxSweepHit, Hit> b(scratch, out);
    Filter f(q, Kind::sweep, true);
    PxSphereGeometry sphere(radius);
    f.moving = &sphere;
    f.start = PxTransform(px(o));
    impl_->scene->sweep(sphere, f.start, px(d), std::min(len, std::numeric_limits<float>::max()), b, flags,
                        f.data(), &f);
    return b.count;
}
std::size_t PhysxScene::oriented_box_overlaps(Vec3 center, Vec3 half, Quat rotation, QueryFilter q,
                                              std::span<ShapeId> out) const {
    if (out.empty())
        return 0;
    PxOverlapHit scratch[32];
    BoundedHits<PxOverlapHit, ShapeId> b(scratch, out);
    Filter f(q, Kind::overlap, true);
    impl_->scene->overlap(PxBoxGeometry(px(half)), px(Pose{center, rotation}), b, f.data(), &f);
    return b.count;
}
} // namespace seamless::zone
