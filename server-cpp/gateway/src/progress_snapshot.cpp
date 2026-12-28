#include <seamless/gateway/progress_text.hpp>
#include <algorithm>

#include <limits>
#include <seamless/gateway/progress_snapshot.hpp>
#include <stdexcept>
#include <string_view>

namespace seamless::gateway {
bool progress_guid(std::string_view id) {
    if (id.size() != 36 || id == "00000000-0000-0000-0000-000000000000")
        return false;
    for (std::size_t i = 0; i < id.size(); ++i) {
        char c = id[i];
        if (i == 8 || i == 13 || i == 18 || i == 23) {
            if (c != '-')
                return false;
        } else if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f'))
            return false;
    }
    return true;
}
namespace {
using Object = boost::json::object;
std::string str(const Object &o, const char *key) {
    const auto *v = o.if_contains(key);
    return v ? std::string(v->as_string()) : std::string{};
}
std::int64_t integer(const Object &o, const char *key) {
    const auto *v = o.if_contains(key);
    return v ? v->as_int64() : 0;
}
std::int32_t i32(const Object &o, const char *key) {
    auto n = integer(o, key);
    if (n < INT32_MIN || n > INT32_MAX)
        throw std::invalid_argument(key);
    return static_cast<std::int32_t>(n);
}
bool present(const Object &o, const char *key) {
    auto *value = o.if_contains(key);
    return value && !value->is_null();
}
const boost::json::array &array(const Object &o, const char *key) {
    static const boost::json::array empty;
    auto *value = o.if_contains(key);
    return value ? value->as_array() : empty;
}
} // namespace
PlayerSnapshot decode_player_snapshot(const Object &o) {
    // Project declared DTO properties in declaration order. Unknown properties are discarded
    // by System.Text.Json, and absent DTO properties retain their constructor defaults.
    auto rows = [&](const char *key, auto project) {
        boost::json::array result;
        for (const auto &v : array(o,key)) result.emplace_back(project(v.as_object()));
        return result;
    };
    auto strings = [&](const char *key) {
        boost::json::array result;
        for (const auto &v : array(o,key)) result.emplace_back(v.as_string());
        return result;
    };
    const auto &status = o.at("Status").as_object();
    Object player{
        {"CatalogVersion",i32(o,"CatalogVersion")},{"UserId",str(o,"UserId")},
        {"ProgressRevision",integer(o,"ProgressRevision")},{"Gold",integer(o,"Gold")},
        {"Inventory",rows("Inventory",[](const Object &r){return Object{
            {"StackId",str(r,"StackId")},{"Slot",i32(r,"Slot")},{"ItemId",str(r,"ItemId")},
            {"DefinitionVersion",i32(r,"DefinitionVersion")},{"Quantity",integer(r,"Quantity")}};})},
        {"Equipment",rows("Equipment",[](const Object &r){return Object{
            {"EquipmentSlot",i32(r,"EquipmentSlot")},{"StackId",str(r,"StackId")},{"ItemId",str(r,"ItemId")},
            {"DefinitionVersion",i32(r,"DefinitionVersion")}};})},
        {"DiscoveredItems",rows("DiscoveredItems",[](const Object &r){return Object{
            {"ItemId",str(r,"ItemId")},{"DefinitionVersion",i32(r,"DefinitionVersion")}};})},
        {"Status",Object{{"Level",i32(status,"Level")},{"Experience",integer(status,"Experience")},
                         {"UnspentSkillPoints",i32(status,"UnspentSkillPoints")},{"CharacterClass",i32(status,"CharacterClass")}}},
        {"ClaimedExperience",integer(o,"ClaimedExperience")},
        {"Quests",rows("Quests",[](const Object &r){
            auto counts=array(r,"ObjectiveCounts");
            for(const auto &n:counts) (void)n.as_int64();
            return Object{{"QuestId",str(r,"QuestId")},{"Status",i32(r,"Status")},{"ObjectiveCounts",std::move(counts)}};
        })},
        {"LearnedSkillIds",strings("LearnedSkillIds")},{"SkillLoadout",strings("SkillLoadout")},
        {"EnemyKills",rows("EnemyKills",[](const Object &r){return Object{
            {"EnemyId",str(r,"EnemyId")},{"Count",integer(r,"Count")}};})},
        {"CatalogFingerprint",str(o,"CatalogFingerprint")}
    };
    return {std::move(player)};
}
bool valid_progress_player(const Object &p, std::string_view user, int version, std::string_view fingerprint) {
    if (version <= 0 || !progress_nonblank(fingerprint,512) || str(p, "UserId") != user || integer(p, "ProgressRevision") < 0 || i32(p, "CatalogVersion") != version ||
        str(p, "CatalogFingerprint") != fingerprint)
        return false;
    const auto &status = p.at("Status").as_object();
    if (i32(status, "Level") <= 0 || integer(status, "Experience") < 0 || i32(status, "UnspentSkillPoints") < 0)
        return false;
    for (auto name : {"Inventory", "Equipment", "DiscoveredItems"}) {
        for (const auto &value : array(p, name)) {
            const auto &row = value.as_object();
            if (str(row, "ItemId").size() > 128 || i32(row, "DefinitionVersion") <= 0)
                return false;
            if (std::string_view(name) == "DiscoveredItems")
                continue;
            if (!progress_guid(str(row, "StackId")))
                return false;
            if (std::string_view(name) == "Inventory") {
                if (i32(row, "Slot") < 0 || integer(row, "Quantity") <= 0)
                    return false;
            } else if (i32(row, "EquipmentSlot") < 0)
                return false;
        }
    }
    for (const auto &q : array(p, "Quests")) {
        const auto &row = q.as_object();
        if (str(row, "QuestId").size() > 128)
            return false;
        for (const auto &n : array(row, "ObjectiveCounts"))
            (void)n.as_int64();
    }
    for (const auto &skill : array(p, "LearnedSkillIds"))
        if (skill.as_string().size() > 128)
            return false;
    for (const auto &skill : array(p, "SkillLoadout"))
        (void)skill.as_string();
    for (const auto &enemy : array(p, "EnemyKills"))
        if (str(enemy.as_object(), "EnemyId").size() > 128 || integer(enemy.as_object(), "Count") < 0)
            return false;
    return true;
}
NormalAdmissionResponse decode_normal_admission(std::string_view bytes, std::string_view user, int version,
                                                std::string_view fingerprint, bool *valid_response, bool canonical) {
    if (valid_response) *valid_response=false;
    try {
        auto doc = boost::json::parse(bytes);
        const auto &o = doc.as_object();
        auto outcome = str(o, "Outcome");
        NormalAdmissionResponse r;
        r.session_epoch = integer(o, "SessionEpoch");
        r.consumer_epoch = integer(o, "ConsumerEpoch");
        r.command_epoch = integer(o, "CommandEpoch");
        r.next_sequence = integer(o, "NextSequence");
        if (outcome != "Ok") {
            constexpr std::string_view known[]{"InvalidInput",
                                               "Busy",
                                               "Unavailable",
                                               "SessionRegistrationConflict",
                                               "SessionExpired",
                                               "ConsumerSuperseded",
                                               "LegacyMigrationRequired",
                                               "PlacementDrainRequired",
                                               "LimitExceeded"};
            if (std::ranges::find(known, outcome) != std::end(known) && !present(o, "Player") &&
                !present(o, "RecoveryPlacementHint") && !r.session_epoch && !r.consumer_epoch &&
                !r.command_epoch && !r.next_sequence)
            {
                r.outcome = outcome;
                if (valid_response) *valid_response=true;
            }
            return r;
        }
        auto remote_version = i32(o, "CatalogVersion");
        auto remote_fingerprint = str(o, "CatalogFingerprint");
        if (r.session_epoch <= 0 || (canonical ? r.consumer_epoch <= 0 : r.consumer_epoch != 0) || r.command_epoch <= 0 || r.next_sequence <= 0 ||
            remote_version <= 0 || remote_fingerprint.size() > 512 ||
            !progress_nonblank(remote_fingerprint))
            return {};
        auto &player = o.at("Player").as_object();
        if (!valid_progress_player(player, user, remote_version, remote_fingerprint))
            return {};
        if (present(o, "RecoveryPlacementHint")) {
            if (!canonical) return {};
            const auto &h = o.at("RecoveryPlacementHint").as_object();
            auto zone = str(h, "ZoneId"), name = str(h, "ZoneName"), id = str(h, "PlacementId");
            if (str(h, "State") != "Active" || !progress_guid(id) || zone.size() > 128 || name.size() > 128 ||
                !progress_nonblank(zone) ||
                !progress_nonblank(name) ||
                integer(h, "SessionEpoch") != r.session_epoch)
                return {};
            r.hint =
                std::make_shared<RecoveryPlacementHint>(RecoveryPlacementHint{id, zone, name, r.session_epoch});
        }
        if (remote_version != version || remote_fingerprint != fingerprint) {
            if (valid_response) *valid_response=true;
            r.outcome = "CatalogMismatch";
            return r;
        }
        r.outcome = "Ok";
        r.player = std::make_shared<PlayerSnapshot>(decode_player_snapshot(player));
        if (valid_response) *valid_response=true;
        return r;
    } catch (const std::exception &) {
        return {};
    }
}
} // namespace seamless::gateway
