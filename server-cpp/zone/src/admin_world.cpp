#include <boost/json.hpp>
#include <cmath>
#include <fstream>
#include <limits>
#include <seamless/common/crypto.hpp>
#include <seamless/zone/admin_objects.hpp>
#include <seamless/zone/admin_world.hpp>
#include <set>
#include <strings.h>

namespace seamless::zone {
namespace {
namespace json = boost::json;
using namespace gameshared;
template <class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminWorldZoneSpecificationDto *) {
    return visit("ZoneName", v.zone_name) && visit("ClientScene", v.client_scene) &&
           visit("ServerScene", v.server_scene);
}

template <class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminWorldPlacementDto *) {
    return visit("ObjectId", v.object_id) && visit("ZoneName", v.zone_name) && visit("Kind", v.kind) &&
           visit("Persistent", v.persistent) && visit("PrefabId", v.prefab_id) &&
           visit("EnemyDefinitionId", v.enemy_definition_id) && visit("SpawnMaxAlive", v.spawn_max_alive) &&
           visit("SpawnRadius", v.spawn_radius) && visit("PositionX", v.position_x) &&
           visit("PositionY", v.position_y) && visit("PositionZ", v.position_z) &&
           visit("RotationX", v.rotation_x) && visit("RotationY", v.rotation_y) &&
           visit("RotationZ", v.rotation_z) && visit("RotationW", v.rotation_w) &&
           visit("ScaleX", v.scale_x) && visit("ScaleY", v.scale_y) && visit("ScaleZ", v.scale_z) &&
           visit("MetadataJson", v.metadata_json);
}

template <class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminEnemyTuningOverrideDto *) {
    return visit("ZoneName", v.zone_name) && visit("Scope", v.scope) && visit("TargetId", v.target_id) &&
           visit("EnemyDefinitionId", v.enemy_definition_id) && visit("MaxHealth", v.max_health) &&
           visit("AttackDamage", v.attack_damage) && visit("MoveSpeed", v.move_speed) &&
           visit("DetectionRadius", v.detection_radius) &&
           visit("AttackCooldownSec", v.attack_cooldown_sec) &&
           visit("ExperienceReward", v.experience_reward) && visit("RespawnDelaySec", v.respawn_delay_sec);
}

template <class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminWorldDocumentDto *) {
    return visit("SchemaVersion", v.schema_version) && visit("WorldId", v.world_id) &&
           visit("SaveId", v.save_id) && visit("Revision", v.revision) &&
           visit("SourceRevision", v.source_revision) &&
           visit("SavedAtUnixMilliseconds", v.saved_at_unix_milliseconds) &&
           visit("ZoneSpecifications", v.zone_specifications) && visit("Placements", v.placements) &&
           visit("EnemyTuningOverrides", v.enemy_tuning_overrides);
}

template <class T> bool decode(const json::object &, T &);
template <class T> bool read_value(const json::value &v, T &out) {
    if constexpr (std::is_same_v<T, std::string>) {
        if (v.is_null())
            out.clear();
        else if (auto *s = v.if_string())
            out.assign(s->data(), s->size());
        else
            return false;
    } else if constexpr (std::is_same_v<T, bool>) {
        if (!v.is_bool())
            return false;
        out = v.as_bool();
    } else if constexpr (std::is_enum_v<T>) {
        std::underlying_type_t<T> number{};
        if (!read_value(v, number))
            return false;
        out = static_cast<T>(number);
    } else if constexpr (std::is_integral_v<T>) {
        if (!v.is_int64() || !std::in_range<T>(v.as_int64()))
            return false;
        out = static_cast<T>(v.as_int64());
    } else if constexpr (std::is_floating_point_v<T>) {
        if (!v.is_number())
            return false;
        const auto number = v.to_number<double>();
        out = static_cast<T>(number);
    } else if constexpr (requires { out.emplace_back(); }) {
        const auto *items = v.if_array();
        if (!items)
            return false;
        for (const auto &item : *items)
            if (!read_value(item, out.emplace_back()))
                return false;
    } else {
        const auto *object = v.if_object();
        return object && decode(*object, out);
    }
    return true;
}
template <class T> bool decode(const json::object &object, T &dto) {
    return visit_fields(
        dto,
        [&](const char *name, auto &field) {
            const auto *value = object.if_contains(name);
            return !value || read_value(*value, field);
        },
        static_cast<const T *>(nullptr));
}
template <class T> json::object encode(const T &);
template <class T> json::value write_value(const T &field) {
    if constexpr (std::is_enum_v<T>)
        return static_cast<std::underlying_type_t<T>>(field);
    else if constexpr (std::is_same_v<T, std::string> || std::is_arithmetic_v<T>)
        return json::value(field);
    else if constexpr (requires {
                           field.begin();
                           field.end();
                       }) {
        json::array values;
        for (const auto &item : field)
            values.push_back(write_value(item));
        return values;
    } else
        return encode(field);
}
template <class T> json::object encode(const T &dto) {
    json::object object;
    visit_fields(
        dto,
        [&](const char *name, const auto &field) {
            object.emplace(name, write_value(field));
            return true;
        },
        static_cast<const T *>(nullptr));
    return object;
}
json::value read_file(const std::filesystem::path &path) {
    std::ifstream file(path, std::ios::binary);
    if (!file)
        throw std::runtime_error("Cannot open " + path.string());
    std::string contents{std::istreambuf_iterator<char>(file), {}};
    std::string_view input(contents);
    if (input.starts_with("\xef\xbb\xbf"))
        input.remove_prefix(3);
    return json::parse(input);
}
std::string str(const json::object &obj, const char *key) {
    const auto *value = obj.if_contains(key);
    return value && value->is_string() ? std::string(value->as_string()) : "";
}
bool tuning_valid(const AdminTuning &t) {
    return is_admin_catalog_key(t.enemy_definition_id) && t.max_health >= 1 && t.max_health <= 1000000 &&
           t.attack_damage >= 0 && t.attack_damage <= 1000000 && t.experience_reward >= 0 &&
           t.experience_reward <= 1000000 && t.move_speed >= 0 && t.move_speed <= 1000 &&
           t.detection_radius >= 0 && t.detection_radius <= 10000 && t.attack_cooldown_sec >= 0 &&
           t.attack_cooldown_sec <= 300 && t.respawn_delay_sec >= 0 && t.respawn_delay_sec <= 86400 &&
           (t.scope == "Type" || ((t.scope == "Entity" || t.scope == "Spawner") &&
                                  t.target_id.find_first_not_of(" \r\n\t") != t.target_id.npos));
}
} // namespace
AdminCatalog AdminCatalog::load(const std::filesystem::path &dir) {
    auto data = read_file(dir / "admin-catalog.json");
    if (data.at("version").as_int64() != 1)
        throw std::runtime_error("Unsupported admin catalog version");
    AdminCatalog result;
    for (const auto &row : data.at("enemies").as_array())
        result.enemies.emplace_back(std::string(row.at("enemyId").as_string()),
                                    std::string(row.at("assetId").as_string()));
    for (const auto &row : data.at("scenes").as_array())
        result.scenes.push_back({std::string(row.at("zoneName").as_string()),
                                 std::string(row.at("clientScene").as_string()),
                                 std::string(row.at("serverScene").as_string())});
    return result;
}
std::string AdminCatalog::definition(std::string_view enemy) const {
    for (const auto &[id, key] : enemies)
        if (id == enemy)
            return key;
    return {};
}
void AdminWorldRuntime::configure(std::string zone, std::string scene, AdminCatalog cat,
                                  AdminWorldHooks hooks) {
    zone_ = std::move(zone);
    scene_ = std::move(scene);
    catalog_ = std::move(cat);
    hooks_ = std::move(hooks);
}
std::optional<AdminSpec> AdminWorldRuntime::snapshot_binding() const {
    for (const auto &spec : specs_)
        if (spec.zone_name == zone_)
            return spec;
    return {};
}
std::string AdminWorldRuntime::client_scene() const {
    auto binding = snapshot_binding();
    return binding ? binding->client_scene : "";
}
bool AdminWorldRuntime::load_world(std::string &error) {
    if (!std::filesystem::exists(path_))
        return true;
    try {
        auto json = read_file(path_);
        AdminDocument doc;
        if (!decode(json.as_object(), doc)) {
            error = "InvalidWorld";
            return false;
        }
        return apply(doc, error);
    } catch (const std::exception &e) {
        error = e.what();
        return false;
    }
}
bool AdminWorldRuntime::apply(const AdminDocument &doc, std::string &error) {
    error = gameshared::validate_admin_world_document(&doc);
    if (!error.empty())
        return false;
    if (doc.placements.size() > 2000) {
        error = "ワールド文書のヘッダーまたは配置数が不正です。";
        return false;
    }
    std::set<std::string> ids;
    for (const auto &p : doc.placements) {
        if (!valid_admin_placement(p, error) || !ids.insert(p.object_id).second) {
            if (error.empty())
                error = "ObjectId が重複しています。";
            return false;
        }
    }
    auto rounded = doc.enemy_tuning_overrides;
    for (auto &t : rounded) {
        t.max_health = std::nearbyint(t.max_health);
        t.attack_damage = std::nearbyint(t.attack_damage);
    }
    for (const auto &t : rounded)
        if (!tuning_valid(t)) {
            error = "敵調整が不正です。";
            return false;
        }
    for (const auto &p : doc.placements) {
        if (p.kind == gameshared::AdminWorldPlacementKind::npc) {
            error = "一時 NPC は保存ワールドに含められません。";
            return false;
        }
        if (p.kind == gameshared::AdminWorldPlacementKind::spawner &&
            catalog_.definition(p.enemy_definition_id).empty()) {
            error = "保存ワールドの EnemyDefinition が見つかりません。";
            return false;
        }
    }
    std::vector<Object> prepared;
    for (const auto &p : doc.placements) {
        if (p.zone_name != zone_)
            continue;
        auto handle = hooks_.stage(p);
        if (!handle) {
            for (auto &obj : prepared)
                hooks_.release(obj.handle, false);
            error = "配置オブジェクトの生成に失敗しました。";
            return false;
        }
        prepared.push_back({*handle, p});
    }
    for (auto &[id, obj] : objects_)
        hooks_.release(obj.handle, true);
    objects_.clear();
    tuning_.clear();
    for (auto &obj : prepared) {
        hooks_.activate(obj.handle, obj.placement);
        objects_.insert_or_assign(obj.placement.object_id, obj);
    }
    for (const auto &t : rounded)
        if (t.zone_name == zone_) {
            tuning_.push_back(t);
            hooks_.tune(t);
        }
    world_ = doc.world_id;
    revision_ = std::max(revision_, doc.revision);
    specs_ = doc.zone_specifications;
    return true;
}
AdminDocument AdminWorldRuntime::snapshot(bool transient, std::int64_t now) {
    if (!snapshot_binding())
        for (auto spec : catalog_.scenes)
            if (std::filesystem::path(spec.server_scene).stem() == scene_) {
                spec.zone_name = zone_;
                specs_ = {spec};
                break;
            }
    AdminDocument doc;
    doc.world_id = world_;
    doc.revision = revision_;
    doc.source_revision = revision_;
    doc.saved_at_unix_milliseconds = now;
    if (auto spec = snapshot_binding())
        doc.zone_specifications.push_back(*spec);
    for (const auto &[id, obj] : objects_)
        if (transient || obj.placement.persistent)
            doc.placements.push_back(obj.placement);
    for (const auto &t : tuning_)
        if (t.zone_name == zone_ && strcasecmp(t.scope.c_str(), "Entity") != 0)
            doc.enemy_tuning_overrides.push_back(t);
    return doc;
}
void AdminWorldRuntime::poll_spawn(AdminClock::time_point now) {
    using namespace std::chrono_literals;
    auto ready = [](const auto &future) { return future.wait_for(0s) == std::future_status::ready; };
    std::erase_if(late_, ready);
    if (!pending_ || (!ready(pending_->asset) && now < pending_->deadline))
        return;
    auto work = std::move(*pending_);
    auto outcome = Preparation::timed_out;
    if (ready(work.asset)) {
        try {
            const auto result = work.asset.get();
            if (result.finished <= work.deadline)
                outcome = result.available ? Preparation::ready : Preparation::missing;
        } catch (const std::exception &) {
            outcome = Preparation::failed;
        }
    } else
        late_.push_back(std::move(work.asset));
    auto result = work.finish(outcome);
    pending_.reset();
    if (work.deliver)
        work.deliver(result);
}
std::optional<AdminResult> AdminWorldRuntime::apply_admin_request(const AdminCommand &p,
                                                                  const std::string &instance,
                                                                  const std::string &boot, std::int64_t now,
                                                                  Deliver deliver,
                                                                  AdminClock::time_point started) {
    using Op = gameshared::AdminOperation;
    const auto op = static_cast<Op>(p.operation);
    auto reply = [this, id = p.request_id, nonce = p.command_nonce](
                     bool ok, std::string code, std::string message, std::string payload = "{}") {
        if (!gameshared::is_admin_payload_json(payload)) {
            ok = false;
            code = "PayloadTooLarge";
            message = "応答が制御パケット上限を超えています。";
            payload = "{}";
        }
        return AdminResult{id,     ok,        std::move(code),    std::move(message),
                           world_, revision_, std::move(payload), nonce};
    };
    if (p.target_zone_name != zone_ || p.target_zone_instance_id != instance ||
        p.target_zone_boot_lifecycle_id != boot)
        return reply(false, "TargetZoneMismatch", "対象ゾーンがこの実行体と一致しません。");
    std::size_t units = 0;
    for (unsigned char c : p.request_id)
        if ((c & 0xc0) != 0x80)
            units += c >= 0xf0 ? 2 : 1;
    if (!units || units > 96 || p.request_id.find_first_not_of(" \r\n\t") == p.request_id.npos)
        return reply(false, "InvalidRequestId", "RequestId が不正です。");
    const auto fingerprint = p.admin_user_id + "|" + std::to_string(p.operation) + "|" + zone_ + "|" +
                             instance + "|" + boot + "|" + std::to_string(p.expected_revision) + "|" +
                             p.payload_json;
    if (auto i = completed_.find(p.request_id); i != completed_.end()) {
        if (i->second.fingerprint != fingerprint)
            return reply(false, "RequestIdConflict", "同じ RequestId に異なる操作内容は指定できません。");
        i->second.result.command_nonce = p.command_nonce;
        return i->second.result;
    }
    auto cache = [this, id = p.request_id, fingerprint](AdminResult result) {
        completed_[id] = {fingerprint, result};
        completed_order_.push_back(id);
        if (completed_order_.size() > 256) {
            completed_.erase(completed_order_.front());
            completed_order_.pop_front();
        }
        return result;
    };
    const bool mutation = op != Op::get_snapshot && op != Op::list_worlds && op != Op::get_world_metadata &&
                          op != Op::get_catalog && op != Op::observe;
    if (mutation && pending_)
        return reply(false, "MutationInFlight", "先行する管理変更の完了を待ってください。");
    if (mutation && p.expected_revision >= 0 && p.expected_revision != revision_)
        return cache(
            reply(false, "RevisionConflict", "ワールドが他の操作で更新されています。再取得してください。"));
    try {
        if (op == Op::get_snapshot || op == Op::list_worlds || op == Op::get_world_metadata)
            return cache(reply(true, "", "Snapshot", json::serialize(encode(snapshot(true, now)))));
        if (op == Op::get_catalog)
            return cache(reply(
                true, "", "Catalog",
                R"({"objects":["Admin/Builtin/Cube","Admin/Builtin/Sphere","Admin/Builtin/Cylinder"]})"));
        auto value = json::parse(p.payload_json);
        const auto &obj = value.as_object();
        std::string error;
        if (op == Op::delete_world_object) {
            auto id = str(obj, "ObjectId");
            Object old{};
            if (!objects_.try_get_value(id, old))
                return cache(reply(false, "ObjectNotFound", "削除対象が見つかりません。"));
            objects_.remove(id);
            hooks_.release(old.handle, true);
            ++revision_;
            return cache(reply(true, "", "WorldObjectDeleted"));
        }
        if (op == Op::save_world) {
            auto id = str(obj, "WorldId");
            if (id.find_first_not_of(" \t\r\n") != id.npos) {
                if (!gameshared::is_admin_identifier(id))
                    return cache(reply(false, "InvalidWorld", "WorldId が共有契約を満たしません。"));
                world_ = id;
            }
            auto doc = snapshot(false, now);
            error = gameshared::validate_admin_world_document(&doc);
            if (!error.empty())
                return cache(reply(false, error, "保存対象ワールドが共有契約を満たしません。"));
            return cache(reply(true, "", "WorldSnapshot", json::serialize(encode(doc))));
        }
        if (op == Op::load_world) {
            AdminDocument doc;
            if (!decode(obj, doc))
                return cache(reply(false, "InvalidWorld", ""));
            error = gameshared::validate_admin_world_document(&doc);
            if (!error.empty())
                return cache(reply(false, error, ""));
            if (!apply(doc, error))
                return cache(reply(false, "LoadRejected", error));
            ++revision_;
            return cache(reply(true, "", "WorldLoaded", json::serialize(encode(snapshot(false, now)))));
        }
        if (op == Op::update_enemy_tuning) {
            AdminTuning tuning;
            if (!decode(obj, tuning))
                return cache(reply(false, "InvalidTuning", "敵パラメータが許容範囲外です。"));
            tuning.max_health = std::nearbyint(tuning.max_health);
            tuning.attack_damage = std::nearbyint(tuning.attack_damage);
            if (!tuning_valid(tuning))
                return cache(reply(false, "InvalidTuning", "敵パラメータが許容範囲外です。"));
            tuning.zone_name = zone_;
            int affected = hooks_.tune(tuning);
            if (tuning.scope != "Type" && !affected)
                return cache(
                    reply(false, "TuningTargetNotFound", "指定した敵またはスポナーが見つかりません。"));
            std::erase_if(tuning_, [&](auto &t) {
                return t.scope == tuning.scope && t.target_id == tuning.target_id &&
                       t.enemy_definition_id == tuning.enemy_definition_id;
            });
            tuning_.push_back(tuning);
            ++revision_;
            auto fields = encode(tuning);
            fields.erase("EnemyDefinitionId");
            fields["EnemyTypeId"] = tuning.enemy_definition_id;
            return cache(reply(true, "", "EnemyTuningUpdated", json::serialize(fields)));
        }
        if (op == Op::transfer_player) {
            if (!hooks_.transfer(str(obj, "PlayerUserId"), str(obj, "DestinationZoneId")))
                return cache(
                    reply(false, "TransferRejected", "対象プレイヤーまたは移動先を確認してください。"));
            return cache(reply(true, "", "TransferRequested"));
        }
        if (op == Op::observe) {
            auto number = [&](const char *name) {
                auto *v = obj.if_contains(name);
                return v ? v->to_number<float>() : 0.f;
            };
            if (!hooks_.observe(p.admin_user_id, number("CenterX"), number("CenterY"), number("CenterZ"),
                                number("Radius")))
                return reply(false, "ObserveRejected", "観測中心を更新できません。");
            return reply(true, "", "ObservationUpdated");
        }
        if (op == Op::update_world_object || op == Op::spawn_npc) {
            AdminPlacement placement;
            if (!decode(obj, placement))
                throw std::runtime_error("Invalid placement JSON");
            auto kind = placement.kind;
            bool spawn = op == Op::spawn_npc;
            if (spawn) {
                placement.persistent = false;
                placement.zone_name = zone_;
                if (placement.object_id.empty()) {
                    auto guid = common::make_guid().value();
                    std::erase(guid, '-');
                    placement.object_id = guid;
                }
                if (placement.prefab_id.empty())
                    placement.prefab_id = "Entity/Enemy";
            }
            if (!valid_admin_placement(placement, error) || (spawn && kind != AdminWorldPlacementKind::npc))
                return cache(reply(false, spawn ? "SpawnRejected" : "InvalidPlacement", error));
            placement.zone_name = zone_;
            if (!spawn && kind == AdminWorldPlacementKind::npc &&
                !create_admin_object(placement.prefab_id, {}, {}, {1, 1, 1}))
                return cache(reply(false, "PlacementRejected", "未登録の配置プレハブです。"));
            if ((spawn || kind == AdminWorldPlacementKind::spawner) &&
                catalog_.definition(placement.enemy_definition_id).empty())
                return cache(reply(false, spawn ? "SpawnRejected" : "PlacementRejected",
                                   "登録済み EnemyDefinition が見つかりません。"));
            auto staged = placement;
            if (!spawn && kind == AdminWorldPlacementKind::npc)
                staged.kind = AdminWorldPlacementKind::object;
            auto finish = [this, staged, placement, spawn, kind, cache, reply](Preparation status) {
                if (status == Preparation::timed_out)
                    return cache(
                        reply(false, "SpawnTimedOut", "NPC プレハブ生成が時間内に完了しませんでした。"));
                if (status == Preparation::failed)
                    return cache(reply(false, "SpawnRejected", "NPC の生成に失敗しました。"));
                if (status == Preparation::missing)
                    return cache(reply(false, "SpawnRejected", "NPC プレハブを生成できません。"));
                try {
                    auto handle = hooks_.stage(staged);
                    if (!handle)
                        return cache(reply(false, spawn ? "SpawnRejected" : "PlacementRejected",
                                           "配置オブジェクトの生成に失敗しました。"));
                    if (spawn) {
                        try {
                            hooks_.activate(*handle, staged);
                        } catch (...) {
                            hooks_.release(*handle, true);
                            throw;
                        }
                    }
                    Object previous{};
                    if (objects_.try_get_value(placement.object_id, previous))
                        hooks_.release(previous.handle, true);
                    if (!spawn)
                        hooks_.activate(*handle, staged);
                    objects_.insert_or_assign(placement.object_id, {*handle, placement});
                    ++revision_;
                    auto fields = encode(placement);
                    fields["Kind"] = kind == AdminWorldPlacementKind::object ? "Object"
                                     : kind == AdminWorldPlacementKind::npc  ? "Npc"
                                                                             : "Spawner";
                    return cache(reply(true, "", spawn ? "NpcSpawned" : "WorldObjectUpdated",
                                       json::serialize(fields)));
                } catch (const std::exception &) {
                    return cache(
                        reply(false, spawn ? "SpawnRejected" : "ExecutionFailed",
                              spawn ? "NPC の生成に失敗しました。" : "管理操作を適用できませんでした。"));
                }
            };
            if (spawn && hooks_.prepare_npc) {
                auto task = hooks_.prepare_npc(catalog_.definition(placement.enemy_definition_id));
                const auto deadline = started + std::chrono::seconds(12);
                if (task.wait_for(std::chrono::seconds(0)) != std::future_status::ready) {
                    pending_ = PendingSpawn{std::move(task), deadline, std::move(finish), std::move(deliver)};
                    return std::nullopt;
                }
                try {
                    auto asset = task.get();
                    return finish(asset.finished > deadline
                                      ? Preparation::timed_out
                                      : (asset.available ? Preparation::ready : Preparation::missing));
                } catch (const std::exception &) {
                    return finish(Preparation::failed);
                }
            }
            return finish(Preparation::ready);
        }
        return cache(reply(false, "UnsupportedInZone", "この操作はゾーン実行体では処理できません。"));
    } catch (const std::exception &) {
        return cache(reply(false, "ExecutionFailed", "管理操作を適用できませんでした。"));
    }
}
} // namespace seamless::zone
