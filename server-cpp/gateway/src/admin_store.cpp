/**
 * @file admin_store.cpp
 * @brief 管理者ワールドストア(AdminStore)の実装。ワールド文書のJSONファイルによる永続化、
 * ビルドジョブ要求・状態ファイルの読み書き、および .NET 側(System.Text.Json)と互換のJSON入出力を提供する。
 */

#include <seamless/gateway/admin_store.hpp>

#include <seamless/gateway/ports.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <algorithm>
#include <cmath>
#include <charconv>
#include <codecvt>
#include <locale>
#include <fstream>
#include <fcntl.h>
#include <unistd.h>

namespace seamless::gateway {
namespace {
namespace json = boost::json;
namespace fs = std::filesystem;
using namespace gameshared;

/**
 * @brief 管理者DTO群のフィールド一覧(JSONキー名とメンバの対応)を定義する visit_fields オーバーロード群(20〜139行付近)。
 * @details 各オーバーロードは DTO の全フィールドに対して visit(JSONキー名, メンバ) を順に呼び、
 * 全て true を返せば true を返す。decode / encode がこの定義を使って JSON との相互変換を行う。
 * 最後の引数は DTO の型でオーバーロードを選ぶためのタグ(常に nullptr)。
 */
template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminWorldZoneSpecificationDto *) {
    return visit("ZoneName", v.zone_name)
        && visit("ClientScene", v.client_scene)
        && visit("ServerScene", v.server_scene);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminWorldPlacementDto *) {
    return visit("ObjectId", v.object_id)
        && visit("ZoneName", v.zone_name)
        && visit("Kind", v.kind)
        && visit("Persistent", v.persistent)
        && visit("PrefabId", v.prefab_id)
        && visit("EnemyDefinitionId", v.enemy_definition_id)
        && visit("SpawnMaxAlive", v.spawn_max_alive)
        && visit("SpawnRadius", v.spawn_radius)
        && visit("PositionX", v.position_x)
        && visit("PositionY", v.position_y)
        && visit("PositionZ", v.position_z)
        && visit("RotationX", v.rotation_x)
        && visit("RotationY", v.rotation_y)
        && visit("RotationZ", v.rotation_z)
        && visit("RotationW", v.rotation_w)
        && visit("ScaleX", v.scale_x)
        && visit("ScaleY", v.scale_y)
        && visit("ScaleZ", v.scale_z)
        && visit("MetadataJson", v.metadata_json);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminEnemyTuningOverrideDto *) {
    return visit("ZoneName", v.zone_name)
        && visit("Scope", v.scope)
        && visit("TargetId", v.target_id)
        && visit("EnemyDefinitionId", v.enemy_definition_id)
        && visit("MaxHealth", v.max_health)
        && visit("AttackDamage", v.attack_damage)
        && visit("MoveSpeed", v.move_speed)
        && visit("DetectionRadius", v.detection_radius)
        && visit("AttackCooldownSec", v.attack_cooldown_sec)
        && visit("ExperienceReward", v.experience_reward)
        && visit("RespawnDelaySec", v.respawn_delay_sec);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminWorldDocumentDto *) {
    return visit("SchemaVersion", v.schema_version)
        && visit("WorldId", v.world_id)
        && visit("SaveId", v.save_id)
        && visit("Revision", v.revision)
        && visit("SourceRevision", v.source_revision)
        && visit("SavedAtUnixMilliseconds", v.saved_at_unix_milliseconds)
        && visit("ZoneSpecifications", v.zone_specifications)
        && visit("Placements", v.placements)
        && visit("EnemyTuningOverrides", v.enemy_tuning_overrides);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminTransferPlayerRequest *) {
    return visit("PlayerUserId", v.player_user_id)
        && visit("SpawnX", v.spawn_x)
        && visit("SpawnY", v.spawn_y)
        && visit("SpawnZ", v.spawn_z)
        && visit("VelocityX", v.velocity_x)
        && visit("VelocityY", v.velocity_y)
        && visit("VelocityZ", v.velocity_z);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminWorldSaveRequest *) {
    return visit("WorldId", v.world_id);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminWorldLoadRequest *) {
    return visit("WorldId", v.world_id)
        && visit("SaveId", v.save_id);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminBuildWorldRequest *) {
    return visit("WorldId", v.world_id)
        && visit("SaveId", v.save_id)
        && visit("Target", v.target);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminBuildStatusRequest *) {
    return visit("JobId", v.job_id);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminWorldMetadataRequest *) {
    return visit("WorldId", v.world_id);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminWorldMetadataDto *) {
    return visit("WorldId", v.world_id)
        && visit("SaveId", v.save_id)
        && visit("Revision", v.revision)
        && visit("SourceRevision", v.source_revision)
        && visit("SavedAtUnixMilliseconds", v.saved_at_unix_milliseconds);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminBuildJobDescriptorDto *) {
    return visit("JobId", v.job_id)
        && visit("WorldId", v.world_id)
        && visit("Revision", v.revision)
        && visit("WorldJson", v.world_json)
        && visit("Target", v.target)
        && visit("CreatedAtUnixMilliseconds", v.created_at_unix_milliseconds);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminBuildJobStatusDto *) {
    return visit("JobId", v.job_id)
        && visit("State", v.state)
        && visit("Message", v.message)
        && visit("ArtifactPath", v.artifact_path)
        && visit("WorldId", v.world_id)
        && visit("Revision", v.revision);
}

template<class Visitor> bool visit_fields(auto &v, Visitor &&visit, const AdminBuildJobSummaryDto *) {
    return visit("JobId", v.job_id)
        && visit("WorldId", v.world_id)
        && visit("Revision", v.revision)
        && visit("Target", v.target)
        && visit("CreatedAtUnixMilliseconds", v.created_at_unix_milliseconds);
}

/**
 * @brief JSON オブジェクトを DTO へ復元する(定義は後方)。
 */
template<class T> bool decode(const json::object &, T &);
/**
 * @brief JSON 値を型 T の値へ読み込む。
 * @details string(null は空文字列)、bool、enum(基底整数)、整数(範囲外は失敗)、浮動小数、
 * 配列(emplace_back を持つコンテナ)、DTO(入れ子オブジェクト)に対応する。
 * @return 型が合わない場合 false。
 */
template<class T> bool read_value(const json::value &v, T &out) {
    if constexpr (std::is_same_v<T, std::string>) {
        if (v.is_null()) out.clear();
        else if (auto *s = v.if_string()) out.assign(s->data(), s->size());
        else return false;
    } else if constexpr (std::is_same_v<T, bool>) {
        if (!v.is_bool()) return false;
        out = v.as_bool();
    } else if constexpr (std::is_enum_v<T>) {
        std::underlying_type_t<T> number{};
        if (!read_value(v, number)) return false;
        out = static_cast<T>(number);
    } else if constexpr (std::is_integral_v<T>) {
        if (!v.is_int64() || !std::in_range<T>(v.as_int64())) return false;
        out = static_cast<T>(v.as_int64());
    } else if constexpr (std::is_floating_point_v<T>) {
        if (!v.is_number()) return false;
        const auto number = v.to_number<double>();
        out = static_cast<T>(number);
    } else if constexpr (requires { out.emplace_back(); }) {
        const auto *items = v.if_array();
        if (!items) return false;
        for (const auto &item : *items)
            if (!read_value(item, out.emplace_back())) return false;
    } else {
        const auto *object = v.if_object();
        return object && decode(*object, out);
    }
    return true;
}
/**
 * @brief JSON オブジェクトを DTO へ復元する。存在しないキーはそのまま(既定値)、存在して型が合わなければ失敗。
 */
template<class T> bool decode(const json::object &object, T &dto) {
    return visit_fields(dto, [&](const char *name, auto &field) {
        const auto *value = object.if_contains(name);
        return !value || read_value(*value, field);
    }, static_cast<const T *>(nullptr));
}
/**
 * @brief DTO を JSON オブジェクトへ変換する(定義は後方)。
 */
template<class T> json::object encode(const T &);
/**
 * @brief フィールド値を JSON 値へ変換する(enum は基底整数、コンテナは配列、DTO は入れ子オブジェクト)。
 */
template<class T> json::value write_value(const T &field) {
    if constexpr (std::is_enum_v<T>) return static_cast<std::underlying_type_t<T>>(field);
    else if constexpr (std::is_same_v<T, std::string> || std::is_arithmetic_v<T>) return json::value(field);
    else if constexpr (requires { field.begin(); field.end(); }) {
        json::array values;
        for (const auto &item : field) values.push_back(write_value(item));
        return values;
    } else return encode(field);
}
/**
 * @brief DTO を visit_fields の定義順に JSON オブジェクトへ変換する。
 */
template<class T> json::object encode(const T &dto) {
    json::object object;
    visit_fields(dto, [&](const char *name, const auto &field) {
        object.emplace(name, write_value(field));
        return true;
    }, static_cast<const T *>(nullptr));
    return object;
}
/**
 * @brief JSON 文字列を admin_parse でオブジェクトに解析し DTO へ復元する。
 * @return 解析・復元のどちらかが失敗すれば false。
 */
template<class T> bool parse_dto(std::string_view text, T &out) {
    const auto object = admin_parse(text);
    return object && decode(*object, out);
}

/**
 * @brief ファイルを読み込み JSON として解析する(先頭の UTF-8 BOM は除去、最大深さ 64、数値は精密モード)。
 * @return 読み込み・解析に失敗した場合は空。
 */
std::optional<json::value> read_json(const fs::path &path) {
    std::ifstream input(path, std::ios::binary);
    if (!input) return {};
    std::string text((std::istreambuf_iterator<char>(input)), {});
    if (input.bad()) return {};
    if (text.starts_with("\xef\xbb\xbf")) text.erase(0, 3);
    boost::system::error_code error;
    auto value = json::parse(text, error, {}, {.max_depth = 64, .numbers = json::number_precision::precise});
    if (error) return {};
    return value;
}

/**
 * @brief ワールド文書の Placements のいずれかが MetadataJson に明示的な null を持つか返す。
 * @note null の MetadataJson を含む文書は不正として扱われる(保存時・読込時の検証に使う)。
 */
bool has_null_metadata(const json::value &document) {
    const auto *object = document.if_object();
    const auto *placements = object ? object->if_contains("Placements") : nullptr;
    if (!placements || !placements->is_array()) return false;
    for (const auto &item : placements->as_array()) {
        const auto *placement = item.if_object();
        const auto *metadata = placement ? placement->if_contains("MetadataJson") : nullptr;
        if (metadata && metadata->is_null()) return true;
    }
    return false;
}

/**
 * @brief 1ワールド分のファイル内容(最新の文書・保存ID別の版・リクエストID別の保存結果)。
 * @note ファイル(<world>.world.json)の Document / Versions / RequestResults に対応する。
 */
struct WorldEnvelope {
    std::optional<AdminWorldDocumentDto> document;
    common::DotnetDictionary<std::string, AdminWorldDocumentDto> versions;
    common::DotnetDictionary<std::string, std::string> requests;
};

/**
 * @brief ワールドID から保存ファイルのパス(<directory>/<world>.world.json)を返す。
 */
fs::path world_path(const fs::path &directory, const std::string &world) {
    return directory / (world + ".world.json");
}

/**
 * @brief ワールドファイルを読み込んで検証し WorldEnvelope に展開する。
 * @return ファイルが存在しない場合や内容が null の場合は true(空の envelope)。
 *         読めない・形式不正・世界ID不一致・文書検証失敗・MetadataJson が null のときは false。
 * @note Versions の各キーは識別子として妥当で、版の save_id と一致する必要がある。
 */
bool read_envelope(const fs::path &path, const std::string &world, WorldEnvelope &out) {
    std::error_code error;
    if (!fs::is_regular_file(path, error))
        return !error || error == std::errc::no_such_file_or_directory;
    const auto data = read_json(path);
    if (!data) return false;
    if (data->is_null()) return true;
    const auto *object = data->if_object();
    if (!object) return false;
    if (const auto *value = object->if_contains("Document"); value && !value->is_null()) {
        auto &document = out.document.emplace();
        if (!read_value(*value, document) || document.world_id != world || has_null_metadata(*value) ||
            !validate_admin_world_document(&document).empty()) return false;
    }
    if (const auto *value = object->if_contains("Versions"); value && !value->is_null()) {
        const auto *versions = value->if_object();
        if (!versions) return false;
        for (const auto &field : *versions) {
            AdminWorldDocumentDto version;
            if (!is_admin_identifier(field.key()) || !read_value(field.value(), version) ||
                version.world_id != world || version.save_id != field.key() || has_null_metadata(field.value()) ||
                !validate_admin_world_document(&version).empty()) return false;
            out.versions.add(std::string(field.key()), std::move(version));
        }
    }
    if (const auto *value = object->if_contains("RequestResults"); value && !value->is_null()) {
        const auto *requests = value->if_object();
        if (!requests) return false;
        for (const auto &field : *requests) {
            std::string save_id;
            if (!read_value(field.value(), save_id)) return false;
            out.requests.add(std::string(field.key()), std::move(save_id));
        }
    }
    return true;
}

/**
 * @brief ファイルを排他的新規作成(O_EXCL)で書き込む。既存ファイルがある場合は失敗する。
 * @return 全バイトの書き込みと close に成功すれば true。
 */
bool write_exclusive(const fs::path &path, std::string_view bytes) {
    const int fd = ::open(path.c_str(), O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0666);
    if (fd < 0) return false;
    bool written = true;
    while (!bytes.empty()) {
        const auto count = ::write(fd, bytes.data(), bytes.size());
        if (count < 0 && errno == EINTR) continue;
        if (count <= 0) { written = false; break; }
        bytes.remove_prefix(static_cast<std::size_t>(count));
    }
    return ::close(fd) == 0 && written;
}

/**
 * @brief WorldEnvelope を一時ファイルへ書いてからリネームで置き換え、ワールドファイルを更新する。
 * @return 成功なら true。失敗時は一時ファイルを削除して false。
 */
bool write_envelope(const fs::path &path, Entropy &entropy, const WorldEnvelope &envelope) {
    json::object versions, requests;
    for (const auto &[id, version] : envelope.versions) versions.emplace(id, encode(version));
    for (const auto &[id, save] : envelope.requests) requests.emplace(id, save);
    const json::value document = envelope.document ? json::value(encode(*envelope.document)) : json::value(nullptr);
    auto temporary = path;
    temporary += "." + admin_guid(entropy) + ".tmp";
    const auto text = admin_json(json::object{{"Document", document}, {"Versions", std::move(versions)},
                                              {"RequestResults", std::move(requests)}});
    std::error_code error;
    if (write_exclusive(temporary, text)) {
        fs::rename(temporary, path, error);
        if (!error) return true;
    }
    fs::remove(temporary, error);
    return false;
}

/**
 * @brief ワールド文書からメタデータ(ID・保存ID・リビジョン・元リビジョン・保存時刻)を取り出す。
 */
AdminWorldMetadataDto metadata(const AdminWorldDocumentDto &d) {
    return {d.world_id, d.save_id, d.revision, d.source_revision, d.saved_at_unix_milliseconds};
}

/**
 * @brief ワールド文書を読み出す。
 * @param save 保存ID。空白のみ/空なら最新の文書、指定があればその版。
 * @param out 読み出した文書の格納先。
 * @return 成功時は空文字列、失敗時はエラーコード(InvalidWorld / WorldStoreUnavailable / NotFound)。
 */
std::string load(const fs::path &directory, const std::string &world, const std::string &save,
                 AdminWorldDocumentDto &out) {
    if (!is_admin_identifier(world)) return "InvalidWorld";
    WorldEnvelope envelope;
    if (!read_envelope(world_path(directory, world), world, envelope)) return "WorldStoreUnavailable";
    if (is_null_or_whitespace(save)) {
        if (!envelope.document) return "NotFound";
        out = std::move(*envelope.document);
        return {};
    }
    if (!is_admin_identifier(save) || !envelope.versions.try_get_value(save, out)) return "NotFound";
    return {};
}

/**
 * @brief ストア内の全ワールドの全版のメタデータを JSON 配列で返す。
 * @details ワールドIDの序数比較昇順、同一ワールド内はリビジョン降順に並べ、先頭 100 件に制限する。
 * 読めないファイルは読み飛ばす。
 */
json::array list_metadata(const fs::path &directory) {
    std::vector<AdminWorldMetadataDto> metadata_rows;
    for (const auto &entry : fs::directory_iterator(directory)) {
        auto filename = entry.path().filename().string();
        constexpr std::string_view suffix = ".world.json";
        if (!filename.ends_with(suffix)) continue;
        filename.resize(filename.size() - suffix.size());
        WorldEnvelope envelope;
        if (!is_admin_identifier(filename) || !read_envelope(entry.path(), filename, envelope)) continue;
        for (const auto &[id, document] : envelope.versions) metadata_rows.push_back(metadata(document));
    }
    std::stable_sort(metadata_rows.begin(), metadata_rows.end(), [](const auto &a, const auto &b) {
        if (a.world_id != b.world_id) return compare_ordinal(a.world_id, b.world_id) < 0;
        return a.revision > b.revision;
    });
    json::array output;
    for (const auto &row : metadata_rows | std::views::take(100)) output.push_back(encode(row));
    return output;
}

/**
 * @brief エラーコードとメッセージのみを持つ失敗応答を作る(リビジョンは -1)。
 */
AdminStoreResponse error_response(std::string error, std::string message) {
    return {std::move(error), std::move(message), {}, -1, {}};
}
/**
 * @brief DTO を JSON 化したペイロードを持つ成功応答を作る。
 */
template<class T>
AdminStoreResponse dto_response(const T &dto, const std::string &world, std::int64_t revision) {
    return {{}, {}, world, revision, admin_json(encode(dto))};
}
} // namespace

std::string admin_guid(Entropy &entropy) {
    auto guid = common::make_guid([&](auto bytes) {
        entropy.fill(std::as_writable_bytes(bytes));
        return true;
    }).value();
    std::erase(guid, '-');
    return guid;
}

std::int64_t admin_unix_ms(common::AuthTime now) {
    return std::chrono::floor<std::chrono::milliseconds>(now.time_since_epoch()).count();
}
std::optional<json::object> admin_parse(std::string_view text) {
    boost::system::error_code error;
    auto value = json::parse(text, error, {}, {.max_depth = 64, .numbers = json::number_precision::precise});
    if (error || !value.is_object()) return {};
    return std::move(value.as_object());
}
namespace {
/**
 * @brief 文字列を System.Text.Json の既定エンコーダ互換でJSON文字列としてエスケープして追記する。
 * @details 制御文字・非ASCII・HTML上の特殊文字(" ' & + < > `)は \uXXXX(大文字16進)に、
 * \ \b \f \n \r \t は短縮形にする。保存サイズ上限がエスケープ後のバイト数で判定されるため、この形式に揃えている。
 */
void append_string(std::string &out, std::string_view value) {
    std::wstring_convert<std::codecvt_utf8_utf16<char16_t>, char16_t> convert;
    out += '"';
    for (char16_t c : convert.from_bytes(value.begin(), value.end())) {
        switch (c) {
        case u'\\': out += "\\\\"; break;
        case u'\b': out += "\\b"; break;
        case u'\f': out += "\\f"; break;
        case u'\n': out += "\\n"; break;
        case u'\r': out += "\\r"; break;
        case u'\t': out += "\\t"; break;
        default:
            // System.Text.Json's default JavaScriptEncoder escapes non-ASCII
            // and HTML-sensitive characters. The escaped byte count is a store limit.
            if (c < 0x20 || c >= 0x7f || std::u16string_view(u"\"'&+<>`").find(c) != std::u16string_view::npos) {
                out += "\\u";
                constexpr std::string_view hex = "0123456789ABCDEF";
                for (int shift : {12, 8, 4, 0}) out += hex[(c >> shift) & 0xf];
            } else out += static_cast<char>(c);
        }
    }
    out += '"';
}

/**
 * @brief JSON 値を .NET 互換の表記で文字列へ追記する(キー順は保持)。
 * @note 浮動小数は単精度(float)の最短ラウンドトリップ表記にし、指数が小さい範囲では固定小数表記に、
 *       指数記号は大文字 E にする。
 */
void append_json(std::string &out, const json::value &value) {
    if (const auto *object = value.if_object()) {
        out += '{';
        bool first = true;
        for (const auto &entry : *object) {
            if (!std::exchange(first, false)) out += ',';
            append_string(out, entry.key());
            out += ':';
            append_json(out, entry.value());
        }
        out += '}';
    } else if (const auto *array = value.if_array()) {
        out += '[';
        bool first = true;
        for (const auto &item : *array) {
            if (!std::exchange(first, false)) out += ',';
            append_json(out, item);
        }
        out += ']';
    } else if (const auto *string = value.if_string()) {
        append_string(out, *string);
    } else if (value.is_double()) {
        // Admin DTOs carry Single values. Emit the shortest Single round trip.
        char buffer[64];
        const auto number = static_cast<float>(value.as_double());
        auto [end, ec] = std::to_chars(std::begin(buffer), std::end(buffer), number, std::chars_format::scientific);
        if (ec != std::errc{}) throw std::runtime_error("Could not serialize admin numeric field");
        const auto *exponent = std::find(std::begin(buffer), end, 'e');
        if (exponent != end) {
            int magnitude{};
            std::from_chars(exponent + 2, end, magnitude);
            const int power = exponent[1] == '-' ? -magnitude : magnitude;
            if (power >= -4 && power < std::numeric_limits<float>::max_digits10) {
                auto fixed = std::to_chars(std::begin(buffer), std::end(buffer), number, std::chars_format::fixed);
                if (fixed.ec != std::errc{}) throw std::runtime_error("Could not serialize admin numeric field");
                end = fixed.ptr;
            }
        }
        for (const char *i = buffer; i != end; ++i) out += *i == 'e' ? 'E' : *i;
    } else out += json::serialize(value);
}
} // namespace

std::string admin_json(const json::value &value) {
    std::string out;
    append_json(out, value);
    return out;
}
bool admin_decode(const json::object &object, AdminTransferPlayerRequest &out) {
    return decode(object, out);
}

AdminStore::AdminStore(std::string_view worlds, std::string_view jobs)
    : worlds_(worlds) {
    constexpr auto setting = "SEAMLESS_ADMIN_WORLD_STORE";
    if (is_null_or_whitespace(worlds))
        throw std::invalid_argument(std::string(setting) + " must name a writable persistent directory.");
    try {
        worlds_ = fs::absolute(worlds_).lexically_normal();
        fs::create_directories(worlds_);
        auto probe = (worlds_ / ".write-probe-XXXXXX").string();
        const int fd = ::mkstemp(probe.data());
        if (fd < 0) throw std::runtime_error("Could not open writability probe");
        const bool removed = ::unlink(probe.c_str()) == 0;
        const bool written = ::write(fd, "\0", 1) == 1 && ::fsync(fd) == 0;
        const bool closed = ::close(fd) == 0;
        if (!removed || !written || !closed) throw std::runtime_error("Writability probe failed");
    } catch (const std::exception &) {
        throw std::invalid_argument(std::string(setting) + " directory '" + worlds_.string() +
            "' is not writable or is invalid. Set SEAMLESS_ADMIN_WORLD_STORE to the intended persistent directory "
            "and grant write access. The default is 'admin-worlds' relative to the working directory; no data was relocated.");
    }
    if (!is_null_or_whitespace(jobs)) {
        jobs_ = fs::absolute(fs::path(jobs));
        fs::create_directories(jobs_);
    }
}

AdminStoreResponse AdminStore::request(Clock &clock, Entropy &entropy, AdminOperation operation,
                                       std::string_view payload) {
    if (operation == AdminOperation::list_worlds) return {{}, {}, {}, -1, admin_json(list_metadata(worlds_))};
    if (operation == AdminOperation::get_world_metadata) {
        AdminWorldMetadataRequest request;
        constexpr auto message = "The world metadata request was rejected.";
        if (!parse_dto(payload, request)) return error_response("InvalidRequest", message);
        AdminWorldDocumentDto document;
        const auto error = load(worlds_, request.world_id, {}, document);
        if (!error.empty()) return error_response(error, message);
        return dto_response(metadata(document), document.world_id, document.revision);
    }
    if (operation == AdminOperation::load_world) {
        constexpr auto message = "The requested saved world was not found.";
        AdminWorldLoadRequest request;
        if (!parse_dto(payload, request)) return error_response("InvalidRequest", message);
        AdminWorldDocumentDto document;
        const auto error = load(worlds_, request.world_id, request.save_id, document);
        if (!error.empty()) return error_response(error, message);
        auto response = dto_response(document, document.world_id, document.revision);
        if (!is_admin_payload_json(response.payload))
            return error_response("WorldLimit", "The selected saved world exceeds the one-packet load limit.");
        return response;
    }
    if (jobs_.empty()) return error_response("BuildUnavailable", "SEAMLESS_ADMIN_BUILD_QUEUE is not configured.");
    if (operation == AdminOperation::build_status) {
        constexpr auto message = "The build status request was rejected.";
        AdminBuildStatusRequest request;
        if (!parse_dto(payload, request)) return error_response("InvalidRequest", message);
        if (!is_admin_identifier(request.job_id)) return error_response("InvalidJob", message);
        const auto path = jobs_ / (request.job_id + ".status.json");
        std::error_code io;
        if (!fs::is_regular_file(path, io)) return error_response("NotFound", message);
        const auto json = read_json(path);
        AdminBuildJobStatusDto status;
        if (!json || !read_value(*json, status) || status.job_id != request.job_id ||
            !is_admin_identifier(status.world_id) || status.revision < 1 ||
            (status.state != "Running" && status.state != "Succeeded" && status.state != "Failed"))
            return error_response("BuildQueueUnavailable", message);
        return dto_response(status, status.world_id, status.revision);
    }
    constexpr auto message = "The build request was rejected.";
    AdminBuildWorldRequest request;
    if (!parse_dto(payload, request)) return error_response("InvalidRequest", message);
    AdminWorldDocumentDto document;
    const auto error = load(worlds_, request.world_id, request.save_id, document);
    if (!error.empty()) return error_response(error, message);
    if (request.target != AdminBuildTarget::windows && request.target != AdminBuildTarget::linux)
        return error_response("InvalidTarget", message);
    auto world_json = admin_json(encode(document));
    if (world_json.size() > maximum_admin_world_json_length) return error_response("WorldLimit", message);
    const AdminBuildJobDescriptorDto descriptor{admin_guid(entropy), document.world_id, document.revision,
        std::move(world_json), request.target == AdminBuildTarget::windows ? "windows" : "linux",
        admin_unix_ms(clock.utc())};
    const auto job_path = jobs_ / (descriptor.job_id + ".request.json");
    if (!write_exclusive(job_path, admin_json(encode(descriptor)))) return error_response("BuildQueueUnavailable", message);
    const AdminBuildJobSummaryDto summary{descriptor.job_id, descriptor.world_id, descriptor.revision,
                                          descriptor.target, descriptor.created_at_unix_milliseconds};
    return dto_response(summary, summary.world_id, summary.revision);
}

AdminStoreResponse AdminStore::save_snapshot(Clock &clock, Entropy &entropy, const std::string &request_id,
    const std::string &zone, std::string_view request_json, const std::string &world,
    std::int64_t source_revision, std::string_view snapshot) {
    constexpr auto message = "The authoritative snapshot was not saved.";
    AdminWorldSaveRequest request;
    AdminWorldDocumentDto saved;
    const auto snapshot_data = admin_parse(snapshot);
    if (!parse_dto(request_json, request) || !snapshot_data || !decode(*snapshot_data, saved) ||
        request.world_id != saved.world_id ||
        world != saved.world_id || source_revision != saved.source_revision || !is_admin_request_id(request_id) ||
        !is_admin_identifier(zone))
        return error_response("InvalidWorld", message);
    if (auto error = validate_admin_world_document(&saved); !error.empty())
        return error_response(std::string(error), message);
    if (has_null_metadata(*snapshot_data)) return error_response("InvalidPlacement", message);

    WorldEnvelope envelope;
    const auto path = world_path(worlds_, world);
    if (!read_envelope(path, world, envelope)) return error_response("WorldStoreUnavailable", message);
    std::string prior_id;
    AdminWorldDocumentDto prior;
    if (envelope.requests.try_get_value(request_id, prior_id) && envelope.versions.try_get_value(prior_id, prior))
        return dto_response(prior, prior.world_id, source_revision);

    const auto outside_zone = [&](const auto &v) { return v.zone_name != zone; };
    if (saved.zone_specifications.size() != 1 || outside_zone(saved.zone_specifications.front()) ||
        std::ranges::any_of(saved.placements, outside_zone) ||
        std::ranges::any_of(saved.enemy_tuning_overrides, outside_zone))
        return error_response("InvalidZoneSnapshot", message);
    std::int64_t previous_revision = 0;
    if (envelope.document) {
        auto &previous = *envelope.document;
        previous_revision = previous.revision;
        const auto merge = [&]<class T>(std::vector<T> &incoming, std::vector<T> &old) {
            std::erase_if(old, [&](const auto &item) { return !outside_zone(item); });
            old.insert(old.end(), std::make_move_iterator(incoming.begin()), std::make_move_iterator(incoming.end()));
            incoming = std::move(old);
        };
        merge(saved.zone_specifications, previous.zone_specifications);
        merge(saved.placements, previous.placements);
        merge(saved.enemy_tuning_overrides, previous.enemy_tuning_overrides);
        if (auto error = validate_admin_world_document(&saved); !error.empty())
            return error_response(std::string(error), message);
    }
    if (previous_revision == std::numeric_limits<std::int64_t>::max())
        throw std::overflow_error("World revision overflow");
    saved.revision = previous_revision + 1;
    saved.save_id = admin_guid(entropy);
    saved.saved_at_unix_milliseconds = admin_unix_ms(clock.utc());
    auto response = dto_response(saved, saved.world_id, source_revision);
    if (response.payload.size() > maximum_admin_world_json_length) return error_response("WorldLimit", message);
    envelope.document = saved;
    envelope.versions.insert_or_assign(saved.save_id, saved);
    envelope.requests.insert_or_assign(request_id, saved.save_id);
    if (envelope.requests.count() > 256) {
        std::vector<std::string> keys;
        for (const auto &[id, save] : envelope.requests) keys.push_back(id);
        std::ranges::sort(keys, [](const auto &a, const auto &b) { return compare_ordinal(a, b) < 0; });
        for (std::size_t i = 0; i < keys.size() - 256; ++i) envelope.requests.remove(keys[i]);
    }
    if (!write_envelope(path, entropy, envelope)) return error_response("WorldStoreUnavailable", message);
    return response;
}

} // namespace seamless::gateway
