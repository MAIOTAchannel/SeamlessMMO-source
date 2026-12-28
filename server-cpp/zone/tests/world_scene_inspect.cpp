#include <seamless/zone/world_scene.hpp>
#include <iostream>
#include <charconv>

using namespace seamless::zone;
namespace {
float coordinate(std::string_view s) {
    float n{};
    auto [p, e] = std::from_chars(s.data(), s.data() + s.size(), n);
    if (e != std::errc{} || p != s.data() + s.size() || !std::isfinite(n))
        throw std::runtime_error("invalid point coordinate");
    return n;
}
void print_vec(Vec3 v) { std::cout << v.x << "," << v.y << "," << v.z; }
void report(const SceneRegistration &r, bool list) {
    if (!r)
        throw std::runtime_error(r.error);
    std::cout << "registered=" << r.registered.size() << " mesh_cooks=" << r.meshes_cooked;
    for (auto &[kind, count] : r.counts)
        std::cout << " " << kind << "=" << count;
    if (r.bounds) {
        std::cout << " bounds=[";
        print_vec((*r.bounds)[0]);
        std::cout << "][";
        print_vec((*r.bounds)[1]);
        std::cout << "]";
    }
    std::cout << "\n";
    if (list) {
        for (auto &[key, status] : r.registered)
            std::cout << "registered " << key << " " << r.ids.at(key).value << " " << status << "\n";
        for (auto &[key, status] : r.skipped)
            std::cout << "skipped " << key << " " << status << "\n";
    }
}
} // namespace
int main(int argc, char **argv) try {
    if (argc < 2)
        throw std::runtime_error(
            "zone_scene_inspect PACK [--scene GUID] [--point X Y Z] [--list] [--prefabs]");
    auto p = load_pack(argv[1]);
    std::vector<Vec3> points;
    std::string guid;
    bool list = false, prefabs = false;
    for (int i = 2; i < argc; ++i) {
        std::string_view arg = argv[i];
        if (arg == "--point" && i + 3 < argc) {
            points.push_back({coordinate(argv[i + 1]), coordinate(argv[i + 2]), coordinate(argv[i + 3])});
            i += 3;
        } else if (arg == "--scene" && i + 1 < argc)
            guid = argv[++i];
        else if (arg == "--list")
            list = true;
        else if (arg == "--prefabs")
            prefabs = true;
        else
            throw std::runtime_error("unknown or incomplete argument");
    }
    std::vector<std::string> scopes;
    if (!guid.empty())
        scopes.push_back(guid);
    else
        for (auto &s : p.manifest.at("scenes").as_array())
            scopes.emplace_back(s.at("guid").as_string());
    if (scopes.empty())
        scopes.emplace_back();
    for (auto &id : scopes) {
        PhysxScene scene;
        auto r = build_scene(p, scene, id);
        std::cout << "scene " << id << " ";
        report(r, list);
        auto probes = points;
        if (probes.empty() && r.bounds) {
            auto lo = (*r.bounds)[0], hi = (*r.bounds)[1];
            for (float t : {.25f, .5f, .75f})
                probes.push_back({std::lerp(lo.x, hi.x, t), hi.y + 1, std::lerp(lo.z, hi.z, t)});
        }
        for (auto o : probes) {
            std::cout << "down ";
            print_vec(o);
            auto h = scene.ray(o, {0, -1, 0}, std::numeric_limits<float>::max(), {~0u});
            if (h) {
                std::cout << " shape=" << h->shape.value << " distance=" << h->distance << " point=";
                print_vec(h->point);
            } else
                std::cout << " miss";
            std::cout << "\n";
        }
    }
    if (prefabs)
        for (auto &[key, root] : p.prefabs) {
            PhysxScene scene;
            auto r = register_prefab(p, scene, key, {1}, {});
            std::cout << "prefab " << key << " ";
            report(r, true);
        }
} catch (const std::exception &e) {
    std::cerr << e.what() << "\n";
    return 1;
}
