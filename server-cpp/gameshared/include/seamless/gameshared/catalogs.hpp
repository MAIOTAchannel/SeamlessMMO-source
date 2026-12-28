#pragma once

#include <cstdint>
#include <filesystem>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace seamless::gameshared {
enum class ItemCategory : std::int32_t { consumable, equipment, material };
enum class EquipmentSlot : std::int32_t { weapon, head, body };
enum class QuestObjectiveKind : std::int32_t { kill, visit_zone, gather, craft, equip };
enum class SkillEffectKind : std::int32_t {
    none, power_strike, guard, heal, cleave, berserk, counter, barrier, regeneration, purify, dash
};

struct ItemDefinition {
    std::string id, name;
    ItemCategory category{};
    std::int32_t definition_version{1};
    bool tradable{};
    std::optional<EquipmentSlot> equip_slot;
    std::int32_t max_stack{};
    bool can_purchase{true};
    std::int32_t flat_defense{}, buy_price{}, sell_price{};
};
struct ItemCount {
    std::string item_id;
    std::int32_t count{};
};
struct RecipeDefinition {
    std::string id, name, result_item_id;
    std::int32_t result_count{};
    std::vector<ItemCount> ingredients;
};
struct ItemCatalog {
    static constexpr std::string_view default_file_name = "items.json";
    std::int32_t catalog_version{}, starting_gold{};
    std::vector<ItemCount> starting_items;
    std::vector<ItemDefinition> items;
    std::vector<RecipeDefinition> recipes;
    const ItemDefinition* find(std::string_view id) const;
    const RecipeDefinition* find_recipe(std::string_view id) const;
    std::optional<std::string> fingerprint() const;
};

struct QuestObjective {
    QuestObjectiveKind kind{};
    std::string target_id, description;
    std::int32_t required_count{};
};
struct QuestDefinition {
    std::string id, title, summary, unavailable_reason;
    std::optional<std::string> requester_node_id, prerequisite_quest_id;
    std::int32_t reward_experience{};
    bool can_abandon{true};
    std::vector<QuestObjective> objectives;
};
struct QuestCatalog {
    static constexpr std::string_view default_file_name = "quests.json";
    std::int32_t max_active_quests{};
    std::vector<QuestDefinition> quests;
    const QuestDefinition* find(std::string_view id) const;
};
struct SkillDefinition {
    std::string id, name, description, parent_skill_id;
    std::int32_t required_level{}, point_cost{}, tree_row{}, tree_column{};
    double cooldown_seconds{};
    SkillEffectKind effect_kind{};
    double power_multiplier{}, duration_seconds{}, range{}, half_angle_deg{}, value_percent{}, distance{};
};
struct SkillCatalog {
    static constexpr std::string_view default_file_name = "skills.json";
    std::vector<SkillDefinition> skills;
    const SkillDefinition* find(std::string_view id) const;
};

enum class CatalogError { none, file_not_found, read_error, invalid_json, invalid_definition };
struct CatalogDiagnostic {
    CatalogError error{};
    std::string exception_type{};
    std::string message{};
};

enum class CatalogStartupAction { loaded, disable_feature, reject_startup };
CatalogStartupAction catalog_startup_action(CatalogError error, std::string_view exception_type, bool progress);
template<class Catalog>
struct CatalogResult {
    Catalog value;
    CatalogError error{};
    std::string exception_type{};
    std::string message{};
    explicit operator bool() const { return error == CatalogError::none; }
};

CatalogResult<ItemCatalog> parse_items(std::string_view json, bool progress_metadata = false);
CatalogResult<QuestCatalog> parse_quests(std::string_view json);
CatalogResult<SkillCatalog> parse_skills(std::string_view json);
CatalogResult<ItemCatalog> load_items(const std::filesystem::path& path, bool progress_metadata = false);
CatalogResult<QuestCatalog> load_quests(const std::filesystem::path& path);
CatalogResult<SkillCatalog> load_skills(const std::filesystem::path& path);
std::optional<std::string> progress_catalog_bundle_fingerprint(
    const ItemCatalog& items, const QuestCatalog& quests, const SkillCatalog& skills);
bool valid_inventory_stack(const ItemCatalog& catalog, std::string_view id,
    std::int32_t version, std::int64_t quantity, std::int32_t slot);
struct KillRewardDefinition {
    std::string enemy_id;
    std::int64_t experience{};
    std::string drop_item_id;
    std::int32_t drop_definition_version{1};
    std::int64_t drop_max_stack{};
    bool has_drop() const;
};
struct RewardCatalog {
    static constexpr std::string_view default_file_name = "reward-catalog.json";
    std::vector<KillRewardDefinition> definitions;
    const KillRewardDefinition* find(std::string_view enemy_id) const;
};
CatalogResult<RewardCatalog> parse_rewards(std::string_view input);
CatalogResult<RewardCatalog> load_rewards(const std::filesystem::path& path);

enum class CatalogKind { item, quest, skill, reward };
std::string_view catalog_environment_variable(CatalogKind kind, bool progress = false);
std::filesystem::path catalog_path(CatalogKind kind,
    const std::optional<std::string>& configured, const std::filesystem::path& default_directory = {});
bool valid_equipment_item(const ItemCatalog& catalog, std::string_view id, std::int32_t version, std::int32_t slot);
bool valid_discovered_item(const ItemCatalog& catalog, std::string_view id, std::int32_t version);
}
