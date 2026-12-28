#include "cooking.hpp"
using namespace physx;
namespace seamless::zone {
PxShape *cook_heightfield(PxPhysics &sdk, PxMaterial &material, const Heightfield &g, Vec3 scale_factors) {
    std::size_t n = g.resolution;
    if (n < 2 || n * n != g.heights.size() || (n - 1) * (n - 1) != g.holes.size() ||
        g.holes.size() != g.diagonals.size())
        return nullptr;
    std::vector<PxHeightFieldSample> samples(n * n);
    for (std::size_t x = 0; x < n; ++x)
        for (std::size_t z = 0; z < n; ++z) {
            auto &sample = samples[x * n + z];
            float h = g.heights[z * n + x];
            if (!(h >= 0 && h <= 1))
                return nullptr;
            sample.height = static_cast<PxI16>(Heightfield::sample_code(h));
            bool cell = x + 1 < n && z + 1 < n;
            auto i = z * (n - 1) + x;
            sample.materialIndex0 = sample.materialIndex1 =
                (cell && g.holes[i]) ? PxHeightFieldMaterial::eHOLE : 0;
            if (cell && g.diagonals[i])
                sample.setTessFlag();
            else
                sample.clearTessFlag();
        }
    PxHeightFieldDesc desc;
    desc.nbRows = desc.nbColumns = g.resolution;
    desc.samples.data = samples.data();
    desc.samples.stride = sizeof(PxHeightFieldSample);
    auto *hf = PxCreateHeightField(desc, sdk.getPhysicsInsertionCallback());
    if (!hf)
        return nullptr;
    Vec3 size = scale(g.size, scale_factors);
    float intervals = static_cast<float>(n - 1);
    auto *shape = sdk.createShape(
        PxHeightFieldGeometry(hf, {}, size.y / Heightfield::height_intervals, size.x / intervals, size.z / intervals), material,
        true, PxShapeFlag::eSCENE_QUERY_SHAPE);
    hf->release();
    return shape;
}
} // namespace seamless::zone
