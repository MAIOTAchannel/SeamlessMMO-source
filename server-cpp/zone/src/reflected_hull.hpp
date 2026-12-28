/**
 * @file reflected_hull.hpp
 * @brief 負のスケールを持つ凸メッシュを、点対称に反転して問い合わせるPhysXカスタムジオメトリ。
 */
#pragma once
#include <PxPhysicsAPI.h>
namespace seamless::zone::detail {
/**
 * @brief 凸メッシュの中心反転(点対称)インスタンスを表す PxCustomGeometry のコールバック。
 * @details 下の既存コメントのとおり、凸メッシュは正のスケールしか受け付けない。そこで元の凸形状を保持し、
 *          問い合わせ側(レイ・オーバーラップ・スイープ)の姿勢を反転して元形状に対して評価し、
 *          ヒット結果を元の座標系へ戻す。
 *          静的シーン専用で、接触生成・質量計算・可視化は行わない。
 */
// Convex mesh instances accept only positive PxMeshScale components. Central inversion
// commutes with all rotations, and preserves the shape of every supported query volume.
struct ReflectedHull final : physx::PxCustomGeometry::Callbacks {
    using Transform = physx::PxTransform;
    using Geometry = physx::PxGeometry;
    using Vec = physx::PxVec3;
    physx::PxConvexMeshGeometry hull; ///< 反転前の元の凸メッシュ形状。
    explicit ReflectedHull(physx::PxConvexMeshGeometry value) : hull(value) {}
    physx::PxCustomGeometry::Type getCustomType() const override {
        static physx::PxCustomGeometry::Type type;
        return type;
    }
    /** @brief 問い合わせ形状の姿勢を、反転した形状のローカル空間へ変換する(位置を符号反転)。 */
    static Transform query_pose(const Transform &frame, const Transform &query) {
        Transform local = frame.transformInv(query);
        local.p = -local.p;
        return local;
    }
    /** @brief ヒット結果の位置・法線を、反転空間からワールド側の座標へ戻す(該当フラグがあるものだけ)。 */
    template <class Hit> static void restore(Hit &h, const Transform &frame) {
        if (h.flags & physx::PxHitFlag::ePOSITION)
            h.position = frame.transform(-h.position);
        if (h.flags & physx::PxHitFlag::eNORMAL)
            h.normal = frame.q.rotate(-h.normal);
    }
    physx::PxBounds3 getLocalBounds(const Geometry &) const override {
        physx::PxBounds3 b;
        physx::PxGeometryQuery::computeGeomBounds(b, hull, Transform(physx::PxIdentity));
        return {-b.maximum, -b.minimum};
    }
    physx::PxU32 raycast(const Vec &origin, const Vec &dir, const Geometry &, const Transform &frame,
                         float distance, physx::PxHitFlags flags, physx::PxU32 capacity,
                         physx::PxGeomRaycastHit *hits, physx::PxU32 stride,
                         physx::PxRaycastThreadContext *) const override {
        auto n = physx::PxGeometryQuery::raycast(-frame.transformInv(origin), -frame.q.rotateInv(dir), hull,
                                                 Transform(physx::PxIdentity), distance, flags, capacity,
                                                 hits, stride);
        for (physx::PxU32 i = 0; i < n; ++i)
            restore(*reinterpret_cast<physx::PxGeomRaycastHit *>(reinterpret_cast<char *>(hits) + i * stride),
                    frame);
        return n;
    }
    bool overlap(const Geometry &, const Transform &frame, const Geometry &moving, const Transform &start,
                 physx::PxOverlapThreadContext *) const override {
        return physx::PxGeometryQuery::overlap(moving, query_pose(frame, start), hull,
                                               Transform(physx::PxIdentity));
    }
    bool sweep(const Vec &dir, float distance, const Geometry &, const Transform &frame,
               const Geometry &moving, const Transform &start, physx::PxGeomSweepHit &hit,
               physx::PxHitFlags flags, float inflation, physx::PxSweepThreadContext *) const override {
        if (!physx::PxGeometryQuery::sweep(-frame.q.rotateInv(dir), distance, moving,
                                           query_pose(frame, start), hull, Transform(physx::PxIdentity), hit,
                                           flags, inflation))
            return false;
        restore(hit, frame);
        return true;
    }
    // These shapes belong exclusively to the query-only static scene.
    bool generateContacts(const Geometry &, const Geometry &, const Transform &, const Transform &, float,
                          float, float, physx::PxContactBuffer &) const override {
        return false;
    }
    void visualize(const Geometry &, physx::PxRenderOutput &, const Transform &,
                   const physx::PxBounds3 &) const override {}
    void computeMassProperties(const Geometry &, physx::PxMassProperties &) const override {}
    bool usePersistentContactManifold(const Geometry &, float &) const override { return false; }
};
} // namespace seamless::zone::detail
