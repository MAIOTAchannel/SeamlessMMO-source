#include <seamless/zone/physx_scene.hpp>
#include <boost/json.hpp>
#include <fstream>
#include <iostream>
using namespace seamless::zone;
namespace json = boost::json;
namespace {
using Object = json::object;
float number(const json::value &v) { return v.to_number<float>(); }
Vec3 vector(const json::value &v) {
    auto &a = v.as_array();
    if (a.size() != 3)
        throw std::runtime_error("expected vec3");
    return {number(a[0]), number(a[1]), number(a[2])};
}
Quat rotation(const json::value &v) {
    auto &a = v.as_array();
    if (a.size() != 4)
        throw std::runtime_error("expected quaternion");
    return {number(a[0]), number(a[1]), number(a[2]), number(a[3])};
}
bool match(const Hit &h, const Object &e, float tolerance) {
    return h.shape.value == e.at("shape").to_number<std::uint64_t>() &&
           h.face == e.at("face").to_number<std::uint32_t>() &&
           std::abs(h.distance - number(e.at("distance"))) <= tolerance &&
           distance(h.point, vector(e.at("point"))) <= tolerance &&
           distance(h.normal, vector(e.at("normal"))) <= tolerance;
}
bool replay(PhysxScene &scene, const Object &q) {
    auto kind = q.at("kind").as_string();
    QueryFilter filter{q.at("mask").to_number<std::uint32_t>()};
    if (auto p = q.if_contains("ignore"))
        filter.ignore = ShapeId{p->to_number<std::uint64_t>()};
    if (auto p = q.if_contains("triggers"))
        filter.hit_triggers = p->as_bool();
    auto v = [&](const char *key) { return vector(q.at(key)); };
    auto f = [&](const char *key) { return number(q.at(key)); };
    auto capsule = [&] { return Capsule{v("a"), v("b"), f("radius")}; };
    auto &expected = q.at("expected");
    if (kind == "overlap")
        return scene.overlaps(capsule(), filter) == expected.as_bool();
    if (kind == "box") {
        std::vector<ShapeId> ids(q.at("capacity").to_number<unsigned>());
        auto n = scene.oriented_box_overlaps(v("center"), v("half"), rotation(q.at("rotation")), filter, ids);
        if (n != expected.as_array().size())
            return false;
        std::vector<std::uint64_t> got, want;
        for (size_t i = 0; i < n; ++i) {
            got.push_back(ids[i].value);
            want.push_back(expected.as_array()[i].to_number<std::uint64_t>());
        }
        std::sort(got.begin(), got.end());
        std::sort(want.begin(), want.end());
        return got == want;
    }
    if (kind == "sphere") {
        std::vector<Hit> hits(q.at("capacity").to_number<unsigned>());
        auto n = scene.sphere_hits(v("origin"), f("radius"), v("dir"), f("length"), filter, hits);
        if (n != expected.as_array().size())
            return false;
        for (auto &e : expected.as_array()) {
            auto it = std::find_if(hits.begin(), hits.begin() + static_cast<std::ptrdiff_t>(n),
                                   [&](auto &h) { return match(h, e.as_object(), f("tolerance")); });
            if (it == hits.begin() + static_cast<std::ptrdiff_t>(n))
                return false;
            *it = hits[--n];
        }
        return true;
    }
    std::optional<Hit> hit;
    if (kind == "ray")
        hit = scene.ray(v("origin"), v("dir"), f("length"), filter);
    else if (kind == "sweep")
        hit = scene.sweep(capsule(), v("dir"), f("length"), filter);
    else
        throw std::runtime_error("unknown query");
    return expected.is_null() ? !hit : hit && match(*hit, expected.as_object(), f("tolerance"));
}
} // namespace
int main(int argc, char **argv) try {
    if (argc != 2)
        throw std::runtime_error("usage: zone_query_replay recording.json");
    std::ifstream in(argv[1]);
    if (!in)
        throw std::runtime_error("cannot open recording");
    std::string body{std::istreambuf_iterator<char>(in), {}};
    auto data = json::parse(body);
    PhysxScene scene;
    for (auto &v : data.at("shapes").as_array()) {
        auto &o = v.as_object();
        Collider c;
        c.id = {o.at("id").to_number<std::uint64_t>()};
        c.pose.position = vector(o.at("center"));
        auto kind = o.if_contains("kind") ? o.at("kind").as_string() : json::string("box");
        if (kind == "box")
            c.geometry = Box{vector(o.at("half"))};
        else if (kind == "sphere")
            c.geometry = Sphere{number(o.at("radius"))};
        else if (kind == "capsule")
            c.geometry = LocalCapsule{number(o.at("radius")), number(o.at("segment_half")),
                                      o.at("axis").to_number<unsigned>()};
        else if (kind == "mesh" || kind == "convex") {
            Mesh mesh;
            mesh.convex = kind == "convex";
            for (auto &vertex : o.at("vertices").as_array())
                mesh.vertices.push_back(vector(vertex));
            if (auto t = o.if_contains("triangles"))
                for (auto &index : t->as_array())
                    mesh.triangles.push_back(index.to_number<std::uint32_t>());
            if (auto recipe = o.if_contains("recipe")) {
                mesh.recipe.clean = recipe->at("clean").as_bool();
                mesh.recipe.weld = recipe->at("weld").as_bool();
                mesh.recipe.fast_midphase = recipe->at("fast_midphase").as_bool();
                mesh.recipe.favor_simulation = recipe->at("favor_simulation").as_bool();
                mesh.recipe.weld_tolerance = number(recipe->at("weld_tolerance"));
            }
            c.geometry = std::move(mesh);
        } else if (kind == "heightfield") {
            Heightfield field{};
            field.resolution = o.at("resolution").to_number<unsigned>();
            field.size = vector(o.at("size"));
            for (auto &e : o.at("heights").as_array())
                field.heights.push_back(number(e));
            for (auto &e : o.at("holes").as_array())
                field.holes.push_back(e.as_bool());
            for (auto &e : o.at("diagonals").as_array())
                field.diagonals.push_back(e.as_bool());
            c.geometry = std::move(field);
        } else
            throw std::runtime_error("unknown shape");
        if (auto p = o.if_contains("scale"))
            c.scale = vector(*p);
        if (auto p = o.if_contains("enabled"))
            c.enabled = p->as_bool();
        if (auto p = o.if_contains("rotation"))
            c.pose.rotation = rotation(*p);
        if (auto p = o.if_contains("layer"))
            c.layer = p->to_number<unsigned>();
        if (auto p = o.if_contains("trigger"))
            c.trigger = p->as_bool();
        if (!scene.add(c))
            throw std::runtime_error("bad shape");
    }
    auto &queries = data.at("queries").as_array();
    if (queries.empty())
        throw std::runtime_error("empty recording");
    for (auto &q : queries) {
        (void)q.at("frame").to_number<std::uint64_t>();
        (void)q.at("tick").to_number<std::uint64_t>();
        if (auto poses = q.as_object().if_contains("poses")) {
            for (auto &p : poses->as_array()) {
                if (!scene.stage_pose({p.at("shape").to_number<std::uint64_t>()},
                                      {vector(p.at("position")), rotation(p.at("rotation"))}))
                    throw std::runtime_error("invalid staged pose");
            }
        }
        if (auto sync = q.as_object().if_contains("sync"); sync && sync->as_bool())
            scene.sync_transforms();
        if (!replay(scene, q.as_object())) {
            std::cerr << "mismatch frame " << q.at("frame") << " tick " << q.at("tick") << " query " << q
                      << '\n';
            return 1;
        }
    }
    std::cout << queries.size() << " queries matched\n";
} catch (const std::exception &e) {
    std::cerr << e.what() << '\n';
    return 2;
}
