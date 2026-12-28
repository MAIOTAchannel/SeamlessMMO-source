#include <seamless/zone/world_scene.hpp>
#include <seamless/zone/math.hpp>
#include <bit>
#include <stdexcept>

namespace seamless::zone {
namespace {
using Value = boost::json::value;
using Columns = std::array<Vec3, 3>;
std::string string(const Value &value) { return std::string(value.as_string()); }
Vec3 vec(const Value &value) {
    return {value.at(0).to_number<float>(), value.at(1).to_number<float>(), value.at(2).to_number<float>()};
}
Quat quat(const Value &value) {
    auto p = vec(value);
    return {p.x, p.y, p.z, value.at(3).to_number<float>()};
}
Vec3 apply_columns(const Columns &c, Vec3 v) { return c[0] * v.x + c[1] * v.y + c[2] * v.z; }
Pose compose(Pose parent, Pose child) {
    return {parent.position + parent.rotation * child.position, parent.rotation * child.rotation};
}
Pose relative(Pose parent, Pose child) {
    auto q = inverse(parent.rotation);
    return {q * (child.position - parent.position), q * child.rotation};
}

const world_chunk &chunk(const world_pack &p, const Value &index, unsigned kind, unsigned stride) {
    auto &c = p.geometry.at(index.to_number<unsigned>());
    if (c.kind != kind || c.stride != stride || c.bytes.size() != std::size_t(c.count) * stride)
        throw std::runtime_error("invalid geometry chunk");
    return c;
}
std::uint32_t word(const world_chunk &c, std::size_t index) {
    std::uint32_t value{};
    for (unsigned k = 0; k < 4; ++k)
        value |= std::uint32_t(c.bytes.at(index * 4 + k)) << (8 * k);
    return value;
}
float real(const world_chunk &c, std::size_t i) { return std::bit_cast<float>(word(c, i)); }
using MeshCache = std::map<std::tuple<std::string, bool, int>, std::shared_ptr<Mesh>>;
std::shared_ptr<Mesh> read_mesh(const world_pack &p, const boost::json::object &data, MeshCache &cache) {
    auto id = string(data.at("mesh"));
    bool convex = data.at("convex").as_bool();
    int flags = data.at("cooking").to_number<int>();
    auto key = std::tuple{id, convex, flags};
    if (auto it = cache.find(key); it != cache.end())
        return it->second;
    auto mesh = std::make_shared<Mesh>();
    mesh->convex = convex;
    mesh->recipe.clean = (flags & 4) != 0;
    mesh->recipe.weld = (flags & 8) != 0;
    mesh->recipe.favor_simulation = (flags & 2) != 0;
    mesh->recipe.fast_midphase = (flags & 16) != 0;
    auto &a = p.assets.at(id);
    auto &vertices = chunk(p, a.at("vertex"), 1, 12);
    auto &triangles = chunk(p, a.at("triangle"), 2, 12);
    mesh->vertices.reserve(vertices.count);
    for (std::size_t i = 0; i < vertices.count; ++i)
        mesh->vertices.push_back(
            {real(vertices, 3 * i), real(vertices, 3 * i + 1), real(vertices, 3 * i + 2)});
    mesh->triangles.reserve(std::size_t(triangles.count) * 3);
    for (std::size_t i = 0; i < std::size_t(triangles.count) * 3; ++i)
        mesh->triangles.push_back(word(triangles, i));
    cache.emplace(key, mesh);
    return mesh;
}
Heightfield read_terrain(const world_pack &p, const Value &asset) {
    Heightfield f{};
    f.size = vec(asset.at("size"));
    f.resolution = asset.at("n").to_number<unsigned>();
    auto n = std::size_t(f.resolution);
    auto &heights = chunk(p, asset.at("height"), 4, 4);
    auto &holes = chunk(p, asset.at("holes"), 5, 1);
    auto &centers = chunk(p, asset.at("centerHeight"), 6, 4);
    if (n < 2 || heights.count != n * n || centers.count != (n - 1) * (n - 1) ||
        holes.bytes.size() != (centers.count + 7ull) / 8)
        throw std::runtime_error("terrain dimensions");
    f.heights.reserve(heights.count);
    for (std::size_t i = 0; i < heights.count; ++i)
        f.heights.push_back(real(heights, i));
    for (std::size_t z = 0; z < n - 1; ++z)
        for (std::size_t x = 0; x < n - 1; ++x) {
            auto i = z * (n - 1) + x, j = z * n + x;
            f.holes.push_back((holes.bytes[i / 8] >> (i % 8)) & 1u);
            float ac = (f.heights[j] + f.heights[j + n + 1]) * f.size.y * .5f;
            float bd = (f.heights[j + 1] + f.heights[j + n]) * f.size.y * .5f;
            float center = real(centers, i);
            f.diagonals.push_back(std::abs(ac - center) < std::abs(bd - center));
        }
    return f;
}
std::shared_ptr<Mesh> triangulate(const Heightfield &f) {
    auto m = std::make_shared<Mesh>();
    unsigned n = f.resolution;
    if (std::uint64_t(n) * n > UINT32_MAX)
        throw std::runtime_error("terrain too large");
    const float height_scale = f.size.y / Heightfield::height_intervals;
    for (unsigned z = 0; z < n; ++z)
        for (unsigned x = 0; x < n; ++x)
            m->vertices.push_back({f.size.x * float(x) / float(n - 1),
                                   height_scale * Heightfield::sample_code(f.heights[z * n + x]),
                                   f.size.z * float(z) / float(n - 1)});
    for (unsigned z = 0; z < n - 1; ++z)
        for (unsigned x = 0; x < n - 1; ++x) {
            unsigned i = z * (n - 1) + x, a = z * n + x, b = a + 1, d = a + n, c = d + 1;
            if (f.holes[i])
                continue;
            auto triangle = f.diagonals[i] ? std::array{a, d, c, a, c, b} : std::array{a, d, b, b, d, c};
            m->triangles.insert(m->triangles.end(), triangle.begin(), triangle.end());
        }
    return m;
}
struct Decoder {
    const world_pack &p;
    MeshCache meshes;
    std::map<std::string, Quat> rotations;
    Quat rotation(const world_node &n) {
        if (auto it = rotations.find(n.id); it != rotations.end())
            return it->second;
        std::vector<const world_node *> path;
        const world_node *cur = &n;
        while (!rotations.contains(cur->id)) {
            path.push_back(cur);
            if (cur->parent.empty())
                break;
            cur = &p.nodes.at(cur->parent);
        }
        Quat result = rotations.contains(cur->id) ? rotations.at(cur->id) : Quat{};
        for (auto it = path.rbegin(); it != path.rend(); ++it) {
            result = normalized(result * quat((*it)->properties.at("rotation")));
            rotations.emplace((*it)->id, result);
        }
        return result;
    }
    // Rebuild the local-to-world transform for a prefab whose root scale was replaced.
    // Child rotations compose with nonuniform ancestor scales, including shear.
    struct Affine { Vec3 origin; Columns columns; };
    Affine scaled_transform(const world_node& node, Vec3 root_scale) {
        const auto& props = node.properties;
        const Quat q = quat(props.at("rotation"));
        const Vec3 scale = node.parent.empty() ? root_scale : vec(props.at("scale"));
        Affine local{vec(props.at("position")), {q * right * scale.x, q * up * scale.y, q * forward * scale.z}};
        if (node.parent.empty()) return local;
        const auto parent = scaled_transform(p.nodes.at(node.parent), root_scale);
        local.origin = parent.origin + apply_columns(parent.columns, local.origin);
        for (auto& axis : local.columns) axis = apply_columns(parent.columns, axis);
        return local;
    }
    bool instance_active(const world_node &node) const {
        for (auto current = &node; current->active; current = &p.nodes.at(current->parent)) {
            if (current->parent.empty()) return true;
        }
        return false;
    }
    Collider decode(const world_node &node, const world_shape &s, std::string &kind,
                    std::optional<Vec3> root_scale, bool active) {
        Collider c;
        c.contact_offset = s.contact_offset;
        c.layer = node.layer;
        c.trigger = s.trigger;
        c.enabled = s.enabled && active;
        auto &m = node.matrix;
        Columns columns{Vec3{m[0], m[4], m[8]}, Vec3{m[1], m[5], m[9]}, Vec3{m[2], m[6], m[10]}};
        c.pose = {{m[3], m[7], m[11]}, rotation(node)};
        if (root_scale) {
            const auto transform = scaled_transform(node, *root_scale);
            columns = transform.columns;
            c.pose.position = transform.origin;
        }
        c.scale = {magnitude(columns[0]), magnitude(columns[1]), magnitude(columns[2])};
        auto &d = s.dimensions;
        kind = s.type;
        if (s.type == "MeshCollider") {
            auto asset = read_mesh(p, d, meshes);
            kind = asset->convex ? "ConvexMesh" : "TriangleMesh";
            c.pose.rotation = {};
            c.scale = one;
            c.geometry = MeshInstance{asset, columns};
            return c;
        }
        if (s.type == "TerrainCollider") {
            auto f = read_terrain(p, p.assets.at(string(d.at("terrain"))));
            bool aligned = true;
            for (unsigned i = 0; i < 3; ++i) {
                auto dir = std::array{right, up, forward}[i];
                aligned &= dot(normalized(columns[i]), c.pose.rotation * dir) > .999999f;
            }
            if (aligned)
                c.geometry = std::move(f);
            else {
                c.terrain_mesh = true;
                c.geometry = MeshInstance{triangulate(f), columns};
                c.scale = one;
                c.pose.rotation = {};
            }
            return c;
        }
        c.pose.position = c.pose.position + apply_columns(columns, vec(d.at("center")));
        if (s.type == "BoxCollider")
            c.geometry = Box{vec(d.at("size")) * .5f};
        else if (s.type == "SphereCollider")
            c.geometry = Sphere{d.at("radius").to_number<float>()};
        else if (s.type == "CapsuleCollider") {
            float r = d.at("radius").to_number<float>();
            c.geometry = LocalCapsule{r, d.at("height").to_number<float>() * .5f - r,
                                      d.at("direction").to_number<unsigned>()};
        } else
            throw std::runtime_error("unknown collider type");
        return c;
    }
};
SceneRegistration populate(const world_pack &p, PhysxScene &scene, std::string scope, const world_node *root,
                           EntityId entity, Pose spawn, std::optional<Vec3> root_scale = {}) {
    SceneRegistration result;
    std::vector<ShapeId> added;
    std::string context = scope;
    try {
        Decoder decoder{p, {}, {}};
        if (!root)
            result.ids = pack_shape_ids(p);
        Pose authored{};
        if (root)
            authored = {{root->matrix[3], root->matrix[7], root->matrix[11]}, decoder.rotation(*root)};
        auto before = scene.mesh_cooks();
        for (auto &[node_id, n] : p.nodes) {
            if (n.scope != scope) {
                if (!root)
                    for (auto &s : n.shapes)
                        result.skipped.emplace(s.id, p.prefabs.contains(n.scope) ? "prefab template"
                                                                                 : "other scene");
                continue;
            }
            if (n.shapes.empty())
                result.skipped.emplace(node_id, "no Collider");
            for (auto &s : n.shapes) {
                context = s.id;
                std::string kind;
                auto c = decoder.decode(n, s, kind, root_scale, root ? decoder.instance_active(n) : n.active_in_hierarchy);
                std::string key = s.id;
                if (root) {
                    key = "entity/" + std::to_string(entity.value) + "/" + s.id;
                    c.id = runtime_shape_id(key);
                    result.ids.emplace(key, c.id);
                    auto local = relative(authored, c.pose);
                    result.local_poses.emplace(key, local);
                    c.pose = compose(spawn, local);
                } else
                    c.id = result.ids.at(key);
                if (!scene.add(c))
                    throw std::runtime_error("PhysX rejected geometry, transform or duplicate ID");
                added.push_back(c.id);
                ++result.counts[kind];
                result.registered.emplace(key, c.enabled ? (c.trigger ? "trigger" : "enabled")
                                                         : (c.trigger ? "disabled trigger" : "disabled"));
                if (auto bound = scene.bounds(c.id)) {
                    if (!result.bounds)
                        result.bounds = *bound;
                    else
                        for (unsigned end = 0; end < 2; ++end) {
                            auto &v = (*result.bounds)[end];
                            auto b = (*bound)[end];
                            auto op = end == 0 ? static_cast<float (*)(float, float)>(std::fmin)
                                               : static_cast<float (*)(float, float)>(std::fmax);
                            v = {op(v.x, b.x), op(v.y, b.y), op(v.z, b.z)};
                        }
                }
            }
        }
        result.meshes_cooked = scene.mesh_cooks() - before;
        return result;
    } catch (const std::exception &e) {
        for (auto id : added)
            scene.remove(id);
        SceneRegistration failed;
        failed.error = context + ": " + e.what();
        return failed;
    }
}
} // namespace
SceneRegistration build_scene(const world_pack &p, PhysxScene &scene, std::string_view guid) {
    try {
        auto &scenes = p.manifest.at("scenes").as_array();
        if (guid.empty() && scenes.empty())
            return populate(p, scene, "", nullptr, {}, {});
        for (auto &s : scenes) {
            auto id = string(s.at("guid"));
            if (id == guid || (guid.empty() && scenes.size() == 1))
                return populate(p, scene, id, nullptr, {}, {});
        }
        throw std::runtime_error("select a scene GUID from manifest.scenes");
    } catch (const std::exception &e) {
        SceneRegistration failed;
        failed.error = e.what();
        return failed;
    }
}
SceneRegistration register_prefab(const world_pack &p, PhysxScene &scene, std::string_view key, EntityId id,
                                  Pose pose) {
    auto *root = lookup_prefab(p, std::string(key));
    if (!root) {
        SceneRegistration failed;
        failed.error = "unknown prefab: " + std::string(key);
        return failed;
    }
    return populate(p, scene, root->scope, root, id, pose);
}
SceneRegistration register_prefab(const world_pack &p, PhysxScene &scene, std::string_view key, EntityId id,
                                  Pose pose, Vec3 root_scale) {
    auto* root = lookup_prefab(p, std::string(key));
    if (!root) return register_prefab(p, scene, key, id, pose);
    return populate(p, scene, root->scope, root, id, pose, root_scale);
}
bool move_prefab(PhysxScene &scene, const SceneRegistration &instance, Pose root) {
    if (!instance)
        return false;
    std::vector<std::pair<ShapeId, Pose>> changes;
    changes.reserve(instance.local_poses.size());
    for (auto &[key, local] : instance.local_poses)
        changes.emplace_back(instance.ids.at(key), compose(root, local));
    return scene.stage_poses(changes);
}
void remove_prefab(PhysxScene &scene, const SceneRegistration &instance) {
    for (auto &[key, local] : instance.local_poses)
        scene.remove(instance.ids.at(key));
}
} // namespace seamless::zone
