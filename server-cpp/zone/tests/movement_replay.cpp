#include "seamless/zone/physx_scene.hpp"
#include "seamless/zone/player_movement.hpp"
#include "seamless/zone/shape_ids.hpp"
#include <bit>
#include <boost/json.hpp>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iostream>
#include <seamless/common/crypto.hpp>
#include <seamless/zone/world_scene.hpp>
#include <set>
namespace json = boost::json;
using namespace seamless::zone;
namespace {
using J = json::value;
using O = json::object;
float f(const J &j) { return j.to_number<float>(); }
Vec3 vec(const J &j) {
  auto &a = j.as_array();
  if (a.size() != 3)
    throw std::runtime_error("invalid xyz");
  return {f(a[0]), f(a[1]), f(a[2])};
}
Quat quat(const J &j) {
  auto &a = j.as_array();
  if (a.size() != 4)
    throw std::runtime_error("invalid quaternion");
  return {f(a[0]), f(a[1]), f(a[2]), f(a[3])};
}
struct Mismatch : std::runtime_error {
  using std::runtime_error::runtime_error;
};
void check(bool ok, const char *why) {
  if (!ok)
    throw Mismatch(why);
}
struct Queries final : PhysicsQueries {
  const json::array &queries;
  PhysxScene *scene;
  mutable size_t index{};
  int frame{}, tick{};
  Queries(const json::array &q, PhysxScene *s) : queries(q), scene(s) {}
  const J &next(const char *kind, QueryFilter filter) const {
    actual_hit = nullptr;
    check(index < queries.size(), "extra query");
    const auto &q = queries[index++];
    check(q.at("kind").as_string() == kind &&
              q.at("frame").to_number<int>() == frame &&
              q.at("tick").to_number<int>() == tick,
          "query order");
    check(q.at("mask").to_number<uint32_t>() == filter.layer_mask,
          "layer mask");
    auto ignore = q.as_object().if_contains("ignore");
    check((ignore ? std::optional<ShapeId>{{ignore->to_number<uint64_t>()}}
                  : std::nullopt) == filter.ignore,
          "ignore");
    auto triggers = q.as_object().if_contains("triggers");
    check((triggers && triggers->as_bool()) == filter.hit_triggers,
          "trigger filter");
    if (scene) {
      if (auto poses = q.as_object().if_contains("poses")) {
        for (const auto &pose : poses->as_array())
          if (!scene->stage_pose(
                  {pose.at("shape").to_number<uint64_t>()},
                  {vec(pose.at("position")), quat(pose.at("rotation"))}))
            throw std::runtime_error("unknown staged shape");
      }
      if (auto sync = q.as_object().if_contains("sync");
          sync && sync->as_bool())
        scene->sync_transforms();
    }
    return q;
  }
  static void cmp(const J &q, const char *k, Vec3 v) {
    check(distance(vec(q.at(k)), v) <= .00001f, k);
  }
  static void cmp(const J &q, const char *k, float v) {
    check(abs(f(q.at(k)) - v) <= .00001f, k);
  }
  static void capsule_args(const J &q, Capsule c) {
    cmp(q, "a", c.end_a);
    cmp(q, "b", c.end_b);
    cmp(q, "radius", c.radius);
  }
  mutable J actual_hit;
  mutable std::map<std::string, size_t> differences;
  mutable J first_geometry;
  void note(const J &q, const char *field) const {
    ++differences[field];
    if (first_geometry.is_null() && std::string_view(field) != "face")
      first_geometry = O{{"index", index - 1},
                         {"query", q},
                         {"actual", actual_hit},
                         {"reason", field}};
  }
  std::optional<Hit> result(const J &q, std::optional<Hit> actual) const {
    auto xyz = [](Vec3 v) { return json::array{v.x, v.y, v.z}; };
    actual_hit = nullptr;
    if (actual)
      actual_hit = O{{"shape", actual->shape.value},
                     {"face", actual->face},
                     {"distance", actual->distance},
                     {"normal", xyz(actual->normal)},
                     {"point", xyz(actual->point)}};
    auto &e = q.at("expected");
    if (e.is_null()) {
      if (actual)
        note(q, "unexpected");
      check(!actual, "unexpected hit");
      return {};
    }
    Hit h{{e.at("shape").to_number<uint64_t>()},
          vec(e.at("point")),
          vec(e.at("normal")),
          f(e.at("distance")),
          e.at("face").to_number<uint32_t>()};
    if (!scene)
      return h;
    float tol = f(q.at("tolerance"));
    if (!actual)
      note(q, "missing");
    else {
      if (actual->shape != h.shape)
        note(q, "shape");
      if (actual->face != h.face)
        note(q, "face");
      if (distance(actual->point, h.point) > tol)
        note(q, "point");
      if (distance(actual->normal, h.normal) > tol)
        note(q, "normal");
      if (abs(actual->distance - h.distance) > tol)
        note(q, "distance");
    }
    check(actual && actual->shape == h.shape && actual->face == h.face &&
              distance(actual->point, h.point) <= tol &&
              distance(actual->normal, h.normal) <= tol &&
              abs(actual->distance - h.distance) <= tol,
          "hit");
    return actual;
  }
  std::optional<Hit> ray(Vec3 o, Vec3 d, float l,
                         QueryFilter filter) const override {
    auto &q = next("ray", filter);
    cmp(q, "origin", o);
    cmp(q, "dir", d);
    cmp(q, "length", l);
    return result(q, scene ? scene->ray(o, d, l, filter) : std::nullopt);
  }
  std::optional<Hit> sweep(Capsule c, Vec3 d, float l,
                           QueryFilter filter) const override {
    auto &q = next("sweep", filter);
    capsule_args(q, c);
    cmp(q, "dir", d);
    cmp(q, "length", l);
    return result(q, scene ? scene->sweep(c, d, l, filter) : std::nullopt);
  }
  bool overlaps(Capsule c, QueryFilter filter) const override {
    auto &q = next("overlap", filter);
    capsule_args(q, c);
    bool expected = q.at("expected").as_bool();
    if (scene) {
      actual_hit = scene->overlaps(c, filter);
      if (actual_hit.as_bool() != expected)
        note(q, "overlap");
      check(actual_hit.as_bool() == expected, "overlap");
    }
    return expected;
  }
  size_t sphere_hits(Vec3, float, Vec3, float, QueryFilter,
                     std::span<Hit>) const override {
    throw Mismatch("sphere");
  }
  size_t oriented_box_overlaps(Vec3, Vec3, Quat, QueryFilter,
                               std::span<ShapeId>) const override {
    throw Mismatch("box");
  }
};
void configure(PlayerMovement &m, const O &cfg) {
  auto &c = m.config;
  for (auto [name, field] :
       std::initializer_list<std::pair<const char *, float *>>{
           {"moveSpeed", &c.move_speed},
           {"sprintSpeed", &c.sprint_speed},
           {"acceleration", &c.acceleration},
           {"deceleration", &c.deceleration},
           {"gravity", &c.gravity},
           {"jumpSpeed", &c.jump_speed},
           {"groundStickVelocity", &c.stick},
           {"jumpBufferTime", &c.buffer},
           {"coyoteTime", &c.coyote},
           {"skinWidth", &c.skin},
           {"groundProbeDistance", &c.probe},
           {"maxSlopeAngle", &c.slope},
           {"height", &c.height},
           {"radius", &c.radius}})
    if (auto p = cfg.if_contains(name))
      *field = f(*p);
  if (auto p = cfg.if_contains("axis"))
    c.axis = p->to_number<int>();
  if (auto p = cfg.if_contains("maxSlideIterations"))
    c.slides = p->to_number<int>();
  if (auto p = cfg.if_contains("center"))
    c.center = vec(*p);
  if (auto p = cfg.if_contains("scale"))
    c.lossy_scale = vec(*p);
  if (auto p = cfg.if_contains("rotation"))
    m.rotation = quat(*p);
  if (auto p = cfg.if_contains("mask"))
    c.filter.layer_mask = p->to_number<uint32_t>();
  if (auto p = cfg.if_contains("ignore"))
    c.filter.ignore = ShapeId{p->to_number<uint64_t>()};
}
} // namespace
int main(int argc, char **argv) try {
  if (argc < 3 || argc > 4)
    throw std::runtime_error("usage: movement_replay inject|physics|world "
                             "recording.json [pack-directory]");
  std::string mode = argv[1];
  if ((mode != "inject" && mode != "physics" && mode != "world") ||
      ((mode == "world") != (argc == 4)))
    throw std::runtime_error("unknown replay mode");
  std::ifstream in(argv[2]);
  if (!in)
    throw std::runtime_error("cannot open recording");
  auto data = json::parse(std::string(std::istreambuf_iterator<char>(in), {}));
  std::set<uint64_t> ids;
  for (auto &entry : data.at("runtimeShapeIds").as_object()) {
    auto id = entry.value().to_number<uint64_t>();
    if (id != runtime_shape_id(std::string_view(entry.key())).value ||
        !ids.insert(id).second)
      throw std::runtime_error("runtime shape ID mismatch");
  }
  bool audit = std::getenv("MOVEMENT_REPLAY_AUDIT") != nullptr;
  std::unique_ptr<PhysxScene> scene;
  if (mode == "world") {
    std::filesystem::path path = argv[3];
    std::ifstream manifest(path / "manifest.json", std::ios::binary);
    if (!manifest)
      throw std::runtime_error("cannot read pack manifest");
    auto hash = seamless::common::sha256(
        std::string(std::istreambuf_iterator<char>(manifest), {}));
    if (!hash)
      throw std::runtime_error("digest failed");
    constexpr char hex[] = "0123456789abcdef";
    std::string digest;
    for (char c : *hash) {
      auto b = static_cast<unsigned char>(c);
      digest += hex[b >> 4];
      digest += hex[b & 15];
    }
    if (data.at("packDigest").as_string() != digest)
      throw std::runtime_error("pack digest mismatch");
    auto pack = load_pack(path);
    // Diagnostic equivalent of rounding H*32766 and using size.y/32766.
    // Adjust only the in-memory copy; preserve world heights for the diagonal
    // estimator.
    if (audit && std::getenv("MOVEMENT_REPLAY_PROBE_32766")) {
      std::set<size_t> changed;
      for (auto &entry : pack.assets) {
        auto &a = entry.value().as_object();
        auto kind = a.if_contains("kind");
        if (!kind || *kind != "terrain")
          continue;
        auto chunk = a.at("height").to_number<size_t>();
        if (changed.insert(chunk).second) {
          auto &bytes = pack.geometry.at(chunk).bytes;
          if (bytes.size() % 4 != 0)
            throw std::runtime_error("invalid height samples");
          for (size_t i = 0; i < bytes.size(); i += 4) {
            uint32_t bits{};
            std::memcpy(&bits, bytes.data() + i, 4);
            float h = std::bit_cast<float>(bits) * 32766.f / 32767.f;
            std::memcpy(bytes.data() + i, &h, 4);
          }
        }
        auto &y = a.at("size").as_array()[1];
        y = f(y) * 32767.f / 32766.f;
      }
    }
    if (const char *option = std::getenv("MOVEMENT_REPLAY_PROBE_DIAGONAL");
        audit && option) {
      std::string_view diagonal(option);
      if (diagonal != "ac" && diagonal != "bd")
        throw std::runtime_error("expected ac or bd");
      for (auto &entry : pack.assets) {
        auto &a = entry.value().as_object();
        if (!a.if_contains("kind") || a.at("kind") != "terrain")
          continue;
        size_t n = a.at("n").to_number<size_t>();
        float sy = f(a.at("size").as_array()[1]);
        auto &h = pack.geometry.at(a.at("height").to_number<size_t>()).bytes;
        auto &centers =
            pack.geometry.at(a.at("centerHeight").to_number<size_t>()).bytes;
        auto height = [&](size_t i) {
          float v;
          std::memcpy(&v, h.data() + 4 * i, 4);
          return v;
        };
        if (n < 2 || n > h.size() / 4 / n ||
            n - 1 > centers.size() / 4 / (n - 1))
          throw std::runtime_error("invalid terrain grid");
        for (size_t z = 0; z < n - 1; ++z)
          for (size_t x = 0; x < n - 1; ++x) {
            size_t j = z * n + x;
            float sum = diagonal == "ac" ? height(j) + height(j + n + 1)
                                         : height(j + 1) + height(j + n);
            float center = sum * sy * .5f;
            std::memcpy(centers.data() + 4 * (z * (n - 1) + x), &center, 4);
          }
      }
    }
    auto table = pack_shape_ids(pack);
    auto &recorded = data.at("packShapeIds").as_object();
    if (table.size() != recorded.size())
      throw std::runtime_error("pack table size mismatch");
    for (auto &[key, id] : table)
      if (recorded.at(key).to_number<uint64_t>() != id.value)
        throw std::runtime_error("pack ID mismatch " + key);
    scene = std::make_unique<PhysxScene>();
    auto registration = build_scene(
        pack, *scene, std::string_view(data.at("sceneGuid").as_string()));
    if (!registration)
      throw std::runtime_error(registration.error);
  }
  if (mode == "physics") {
    if (!data.at("packDigest").is_null())
      throw std::runtime_error("real pack requires world replay");
    scene = std::make_unique<PhysxScene>();
    for (auto &s : data.at("shapes").as_array()) {
      Collider c{};
      c.id = {s.at("id").to_number<uint64_t>()};
      if (!ids.contains(c.id.value))
        throw std::runtime_error("unknown shape ID");
      c.pose.position = vec(s.at("center"));
      if (auto p = s.as_object().if_contains("rotation"))
        c.pose.rotation = quat(*p);
      if (auto p = s.as_object().if_contains("layer"))
        c.layer = p->to_number<unsigned>();
      c.geometry = Box{vec(s.at("half"))};
      if (!scene->add(c))
        throw std::runtime_error("invalid box");
    }
  }
  Queries q(data.at("queries").as_array(), scene.get());
  J first_raw = nullptr;
  if (mode == "physics" || (audit && scene)) {
    if (q.queries.empty())
      throw std::runtime_error("empty query recording");
    for (auto &raw : q.queries) {
      q.frame = raw.at("frame").to_number<int>();
      q.tick = raw.at("tick").to_number<int>();
      QueryFilter filter{raw.at("mask").to_number<uint32_t>()};
      if (auto p = raw.as_object().if_contains("ignore"))
        filter.ignore = ShapeId{p->to_number<uint64_t>()};
      try {
        auto kind = raw.at("kind").as_string();
        if (kind == "ray")
          q.ray(vec(raw.at("origin")), vec(raw.at("dir")), f(raw.at("length")),
                filter);
        else {
          Capsule c{vec(raw.at("a")), vec(raw.at("b")), f(raw.at("radius"))};
          if (kind == "overlap")
            q.overlaps(c, filter);
          else if (kind == "sweep")
            q.sweep(c, vec(raw.at("dir")), f(raw.at("length")), filter);
          else
            throw std::runtime_error("invalid movement query");
        }
      } catch (const Mismatch &e) {
        if (audit) {
          if (first_raw.is_null())
            first_raw = O{{"index", q.index - 1},
                          {"query", raw},
                          {"actual", q.actual_hit},
                          {"reason", e.what()}};
          continue;
        }
        std::cerr << "mismatch frame " << q.frame << " tick " << q.tick << " "
                  << e.what() << " query " << raw << " actual " << q.actual_hit;
        for (auto &frame : data.at("frames").as_array())
          if (frame.at("frame") == raw.at("frame"))
            std::cerr << " input " << frame.at("input");
        std::cerr << '\n';
        return 1;
      }
    }
    if (!audit) {
      std::cout << q.index << " physics queries matched\n";
      return 0;
    }
    q.index = 0;
  }
  PlayerMovement m(audit && scene ? static_cast<const PhysicsQueries &>(*scene)
                                  : q);
  json::array samples;
  configure(m, data.at("config").as_object());
  auto &initial = data.at("initial");
  m.position = vec(initial.at("position"));
  m.velocity = vec(initial.at("velocity"));
  m.horizontal = vec(initial.at("horizontal"));
  m.grounded = initial.at("grounded").as_bool();
  m.normal = vec(initial.at("normal"));
  m.buffer_remaining = f(initial.at("buffer"));
  m.coyote_remaining = f(initial.at("coyote"));
  auto &frames = data.at("frames").as_array();
  if (frames.empty())
    throw std::runtime_error("empty recording");
  for (auto &frame : frames) {
    q.frame = frame.at("frame").to_number<int>();
    q.tick = frame.at("tick").to_number<int>();
    try {
      auto &input = frame.at("input");
      m.set_input(f(input.at("x")), f(input.at("z")),
                  input.at("jump").as_bool(), input.at("sprint").as_bool());
      m.update(f(frame.at("dt")));
      auto &e = frame.at("state");
      if (audit) {
        samples.emplace_back(
            O{{"frame", q.frame},
              {"p", json::array{m.position.x, m.position.y, m.position.z}},
              {"v", json::array{m.velocity.x, m.velocity.y, m.velocity.z}},
              {"g", m.grounded},
              {"j", m.jump_consumed}});
        continue;
      }
      Queries::cmp(e, "position", m.position);
      Queries::cmp(e, "velocity", m.velocity);
      Queries::cmp(e, "normal", m.normal);
      Queries::cmp(e, "horizontal", m.horizontal);
      Queries::cmp(e, "buffer", m.buffer_remaining);
      Queries::cmp(e, "coyote", m.coyote_remaining);
      check(e.at("grounded").as_bool() == m.grounded &&
                e.at("jump").as_bool() == m.jump_consumed,
            "grounded/jump");
      check(q.index == q.queries.size() ||
                q.queries[q.index].at("frame").to_number<int>() != q.frame,
            "unconsumed query");
    } catch (const Mismatch &e) {
      std::cerr << "mismatch frame " << q.frame << " tick " << q.tick << " "
                << e.what() << " input " << frame.at("input");
      if (q.index)
        std::cerr << " last query " << q.queries[q.index - 1] << " returned "
                  << q.actual_hit;
      if (q.index < q.queries.size())
        std::cerr << " next query " << q.queries[q.index];
      std::cerr << '\n';
      return 1;
    }
  }
  if (audit) {
    std::cout << O{{"firstRaw", first_raw},
                   {"samples", samples},
                   {"firstGeometry", q.first_geometry},
                   {"differences", json::value_from(q.differences)}}
              << '\n';
    return 0;
  }
  check(q.index == q.queries.size(), "trailing queries");
  std::cout << frames.size() << " frames, " << q.index << " queries matched\n";
} catch (const Mismatch &e) {
  std::cerr << e.what() << '\n';
  return 1;
} catch (const std::exception &e) {
  std::cerr << e.what() << '\n';
  return 2;
}
