#include <seamless/gameshared/catalogs.hpp>
#include "wire.hpp"
#include "catalog_json.hpp"
#include <boost/json.hpp>
#include <algorithm>
#include <array>
#include <cerrno>
#include <charconv>
#include <cmath>
#include <fstream>
#include <unordered_set>

namespace seamless::gameshared {
namespace {
namespace json = boost::json;
using namespace std::string_view_literals;
constexpr std::int32_t inventory_slots = 24;
constexpr std::int32_t max_gold = 1'000'000'000;
constexpr std::int32_t max_quantity = 1'000'000;
constexpr std::array categories{"Consumable"sv, "Equipment"sv, "Material"sv};
constexpr std::array slots{"Weapon"sv, "Head"sv, "Body"sv};
constexpr std::array objectives{"Kill"sv, "VisitZone"sv, "Gather"sv, "Craft"sv, "Equip"sv};
constexpr std::array effects{"None"sv, "PowerStrike"sv, "Guard"sv, "Heal"sv, "Cleave"sv,
    "Berserk"sv, "Counter"sv, "Barrier"sv, "Regeneration"sv, "Purify"sv, "Dash"sv};

char lower_ascii(char value) {
    return value >= 'A' && value <= 'Z' ? static_cast<char>(value - 'A' + 'a') : value;
}
bool equal_ignore_case(std::string_view a, std::string_view b) {
    return std::ranges::equal(a, b, {}, lower_ascii, lower_ascii);
}
bool nonblank(std::string_view text) { return wire::utf8(text, true); }

const json::value null_value;
struct Fields {
    const json::object& data;
    bool exact{};
    bool valid{true};

    const json::value& at(std::string_view key) const {
        if (exact) {
            auto* value = data.if_contains(key);
            return value ? *value : null_value;
        }
        const json::value* result = &null_value;
        for (const auto& value : data)
            if (equal_ignore_case(value.key(), key)) result = &value.value();
        return *result;
    }

    std::optional<std::string> nullable_text(std::string_view key) {
        const auto& v = at(key);
        if (v.is_null()) return std::nullopt;
        if (const auto* s = v.if_string()) return std::string(*s);
        valid = false;
        return std::nullopt;
    }
    std::string text(std::string_view key) { return nullable_text(key).value_or(""); }

    std::int32_t integer(std::string_view key, std::int32_t fallback = 0, bool required = false, bool nullable = false) {
        const auto& v = at(key);
        if (!required && (&v == &null_value || (nullable && v.is_null()))) return fallback;
        if (auto n = v.if_int64(); n && *n >= INT32_MIN && *n <= INT32_MAX)
            return static_cast<std::int32_t>(*n);
        valid = false;
        return fallback;
    }

    bool boolean(std::string_view key, bool fallback = false, bool required = false, bool nullable = false) {
        const auto& v = at(key);
        if (!required && (&v == &null_value || (nullable && v.is_null()))) return fallback;
        if (auto b = v.if_bool()) return *b;
        valid = false;
        return fallback;
    }

    double number(std::string_view key) {
        const auto& v = at(key);
        if (&v == &null_value) return 0;
        if (auto n = v.if_double()) return *n;
        if (auto n = v.if_int64()) return static_cast<double>(*n);
        if (auto n = v.if_uint64()) return static_cast<double>(*n);
        valid = false;
        return 0;
    }

    const json::array& array(std::string_view key) {
        static const json::array empty;
        const auto& v = at(key);
        if (const auto* list = v.if_array()) return *list;
        if (!v.is_null()) valid = false;
        return empty;
    }
};

template<class Enum, std::size_t Size>
std::optional<Enum> enumeration(std::string_view text, const std::array<std::string_view, Size>& names) {
    text = trim(text);
    if (text.empty()) return std::nullopt;
    if (text.starts_with('+')) {
        text.remove_prefix(1);
        if (text.empty() || text.front() < '0' || text.front() > '9') return std::nullopt;
    }
    std::int32_t number = 0;
    const auto parsed = std::from_chars(text.data(), text.data() + text.size(), number);
    if (parsed.ec == std::errc{} && parsed.ptr == text.data() + text.size())
        return static_cast<Enum>(number);
    number = 0;
    for (;;) {
        const auto comma = text.find(',');
        const auto part = trim(text.substr(0, comma));
        const auto match = std::ranges::find_if(names, [&](auto name) { return equal_ignore_case(name, part); });
        if (match == names.end()) return std::nullopt;
        number |= static_cast<std::int32_t>(match - names.begin());
        if (comma == text.npos) break;
        text.remove_prefix(comma + 1);
    }
    return static_cast<Enum>(number);
}

template<class Enum, std::size_t N>
bool defined(Enum value, const std::array<std::string_view, N>&) {
    auto number = static_cast<std::int32_t>(value);
    return number >= 0 && static_cast<std::size_t>(number) < N;
}

// File.ReadAllText recognizes a Unicode BOM before handing text to System.Text.Json.
std::string catalog_file_text(std::string text) {
    std::string_view input = text;
    unsigned width = 0;
    bool big_endian = false;
    if (input.starts_with("\xff\xfe\0\0"sv)) width = 4;
    else if (input.starts_with("\0\0\xfe\xff"sv)) { width = 4; big_endian = true; }
    else if (input.starts_with("\xff\xfe"sv)) width = 2;
    else if (input.starts_with("\xfe\xff"sv)) { width = 2; big_endian = true; }
    if (width == 0) {
        if (input.starts_with("\xef\xbb\xbf")) input.remove_prefix(3);
        // StreamReader uses replacement fallback for malformed UTF-8.
        std::string result;
        while (!input.empty()) {
            const auto before = input;
            char32_t point = 0;
            if (wire::next(input, point)) {
                result.append(before.substr(0, before.size() - input.size()));
                continue;
            }
            const auto first = static_cast<unsigned char>(input.front());
            const unsigned width_utf8 = first >= 0xc2 && first <= 0xdf ? 2 :
                first >= 0xe0 && first <= 0xef ? 3 : first >= 0xf0 && first <= 0xf4 ? 4 : 1;
            unsigned length = 1;
            for (; length < width_utf8 && length < input.size(); ++length) {
                const auto byte = static_cast<unsigned char>(input[length]);
                if ((byte & 0xc0U) != 0x80U || (length == 1 &&
                    ((first == 0xe0 && byte < 0xa0) || (first == 0xed && byte >= 0xa0) ||
                     (first == 0xf0 && byte < 0x90) || (first == 0xf4 && byte >= 0x90)))) break;
            }
            input.remove_prefix(length);
            result.append("\xef\xbf\xbd");
        }
        return result;
    }
    input.remove_prefix(width);
    auto read_unit = [&] {
        std::uint32_t value = 0;
        for (unsigned i = 0; i < width; ++i) {
            const auto byte = static_cast<unsigned char>(input[big_endian ? i : width - i - 1]);
            value = (value << 8) | byte;
        }
        input.remove_prefix(width);
        return value;
    };
    std::string result;
    while (input.size() >= width) {
        auto scalar = read_unit();
        if (width == 2 && scalar >= 0xd800 && scalar <= 0xdbff && input.size() >= width) {
            const auto remaining = input;
            const auto trail = read_unit();
            if (trail >= 0xdc00 && trail <= 0xdfff)
                scalar = 0x10000 + ((scalar - 0xd800) << 10) + (trail - 0xdc00);
            else
                input = remaining;
        }
        wire::append_utf8(result, scalar > 0x10ffff || (scalar >= 0xd800 && scalar <= 0xdfff) ? 0xfffdU : scalar);
    }
    if (!input.empty()) wire::append_utf8(result, 0xfffd);
    return result;
}

template<class Catalog, class Parse>
CatalogResult<Catalog> load(const std::filesystem::path& path, Parse parse, bool throws = false, bool decode_file = true) {
    std::error_code status_error;
    const auto status = std::filesystem::status(path, status_error);
    if (!throws && (status_error || !std::filesystem::exists(status)))
        return {{}, CatalogError::file_not_found, {}, "カタログが見つかりません: " + path.string()};
    if (status.type() == std::filesystem::file_type::not_found || std::filesystem::is_directory(status)) {
        if (!throws) return {{}, CatalogError::file_not_found, {}, "カタログが見つかりません: " + path.string()};
        if (std::filesystem::is_directory(status))
            return {{}, CatalogError::read_error, "UnauthorizedAccessException", "Access to the path '" + path.string() + "' is denied."};
        auto parent = path.parent_path();
        if (!parent.empty() && !std::filesystem::exists(parent, status_error))
            return {{}, CatalogError::file_not_found, "DirectoryNotFoundException", "Could not find a part of the path '" + path.string() + "'."};
        return {{}, CatalogError::file_not_found, "FileNotFoundException", "Could not find file '" + path.string() + "'."};
    }
    errno = 0;
    std::ifstream input(path, std::ios::binary);
    if (!input) {
        if (errno == EACCES || errno == EPERM)
            return {{}, CatalogError::read_error, "UnauthorizedAccessException", "Access to the path '" + path.string() + "' is denied."};
        return {{}, CatalogError::read_error, throws ? "IOException" : "", "カタログを読めません: " + path.string()};
    }
    std::string text;
    try {
        text.assign(std::istreambuf_iterator<char>(input), std::istreambuf_iterator<char>{});
    } catch (const std::ios_base::failure&) {
        return {{}, CatalogError::read_error, throws ? "IOException" : "", "カタログを読めません: " + path.string()};
    }
    return decode_file ? parse(catalog_file_text(std::move(text))) : parse(text);
}

std::string skill_effect_error(const SkillDefinition& s) {
    const auto within = [](double x, double maximum) { return x > 0 && x <= maximum; };
    for (auto value : {s.power_multiplier, s.duration_seconds, s.range, s.half_angle_deg, s.value_percent, s.distance})
        if (!std::isfinite(value) || value < 0) return "効果パラメータに NaN, Infinity, または負値が含まれています。";
    switch (s.effect_kind) {
        case SkillEffectKind::power_strike:
        case SkillEffectKind::cleave: {
            const std::string name = s.effect_kind == SkillEffectKind::power_strike ? "PowerStrike" : "Cleave";
            if (!within(s.power_multiplier, 10)) return name + " の powerMultiplier は 0 超 10.0 以下である必要があります。";
            if (!within(s.range, 50)) return name + " の range は 0 超 50.0 以下である必要があります。";
            if (!within(s.half_angle_deg, 180)) return name + " の halfAngleDeg は 0 超 180.0 以下である必要があります。";
            return {};
        }
        case SkillEffectKind::guard:
            if (!within(s.duration_seconds, 300)) return "Guard の durationSeconds は 0 超 300.0 以下である必要があります。";
            if (!within(s.value_percent, 1)) return "Guard の valuePercent（軽減率）は 0 超 1.0 以下である必要があります。";
            return {};
        case SkillEffectKind::heal:
            return within(s.value_percent, 10) ? "" : "Heal の valuePercent（回復率）は 0 超 10.0 以下である必要があります。";
        case SkillEffectKind::berserk:
            if (!within(s.duration_seconds, 300)) return "Berserk の durationSeconds は 0 超 300.0 以下である必要があります。";
            if (!within(s.value_percent, 10)) return "Berserk の valuePercent（強化倍率）は 0 超 10.0 以下である必要があります。";
            return {};
        case SkillEffectKind::counter:
            return within(s.duration_seconds, 60) ? "" : "Counter の durationSeconds は 0 超 60.0 以下である必要があります。";
        case SkillEffectKind::barrier:
            if (!within(s.duration_seconds, 300)) return "Barrier の durationSeconds は 0 超 300.0 以下である必要があります。";
            if (!within(s.value_percent, 10)) return "Barrier の valuePercent は 0 超 10.0 以下である必要があります。";
            return {};
        case SkillEffectKind::regeneration:
            if (!within(s.duration_seconds, 300)) return "Regeneration の durationSeconds は 0 超 300.0 以下である必要があります。";
            if (!within(s.value_percent, 1)) return "Regeneration の valuePercent は 0 超 1.0 以下である必要があります。";
            return {};
        case SkillEffectKind::purify:
            return within(s.value_percent, 10) ? "" : "Purify の valuePercent は 0 超 10.0 以下である必要があります。";
        case SkillEffectKind::dash:
            return within(s.distance, 50) ? "" : "Dash の distance は 0 超 50.0 以下である必要があります。";
        default: return "未知の SkillEffectKind: " + std::to_string(static_cast<int>(s.effect_kind));
    }
}

struct CatalogWriter : wire::Writer {
    void number(std::int64_t value) { integer(value); }
    void size(std::size_t value) { number(static_cast<std::int64_t>(value)); }
    void text(std::string_view value) {
        size(value.size());
        bytes.append(value);
    }
    void real(double value) { integer(std::bit_cast<std::uint64_t>(value == 0.0 ? 0.0 : value)); }
    std::optional<std::string> digest() const { return wire::sha256(bytes, true); }
};

template<class T, class Projection>
auto sorted(const std::vector<T>& values, Projection projection) {
    std::vector<const T*> result;
    for (const auto& value : values) result.push_back(&value);
    std::ranges::stable_sort(result, [&](const auto* a, const auto* b) {
        return wire::utf16(a->*projection) < wire::utf16(b->*projection);
    });
    return result;
}

template<class T>
const T* find_id(const std::vector<T>& values, std::string_view id) {
    auto found = std::ranges::find(values, id, &T::id);
    return found == values.end() ? nullptr : &*found;
}
}

const ItemDefinition* ItemCatalog::find(std::string_view id) const { return find_id(items, id); }
const RecipeDefinition* ItemCatalog::find_recipe(std::string_view id) const { return find_id(recipes, id); }
const QuestDefinition* QuestCatalog::find(std::string_view id) const { return find_id(quests, id); }
const SkillDefinition* SkillCatalog::find(std::string_view id) const { return find_id(skills, id); }

namespace {
using catalog_json::Schema;
using catalog_json::invalid_definition;
using catalog_json::null_reference;

template<class Catalog>
CatalogResult<Catalog> failure(CatalogDiagnostic diagnostic) {
    return {{}, diagnostic.error, std::move(diagnostic.exception_type), std::move(diagnostic.message)};
}

template<class Catalog>
CatalogResult<Catalog> invalid(std::string message) {
    return failure<Catalog>(invalid_definition(std::move(message)));
}

std::string_view json_kind(const json::value& value) {
    switch (value.kind()) {
        case json::kind::null: return "Null";
        case json::kind::object: return "Object";
        case json::kind::array: return "Array";
        case json::kind::string: return "String";
        case json::kind::bool_: return value.as_bool() ? "True" : "False";
        default: return "Number";
    }
}

ItemCount item_count(const json::value& row) {
    Fields fields{row.as_object()};
    return {fields.text("itemId"), fields.integer("count")};
}

CatalogResult<ItemCatalog> parse_progress_items(std::string_view input) {
    auto parsed = catalog_json::parse(input, Schema::progress_item);
    if (parsed.diagnostic.error != CatalogError::none) return failure<ItemCatalog>(std::move(parsed.diagnostic));
    if (!parsed.value.is_object()) return failure<ItemCatalog>(catalog_json::progress_object_required(json_kind(parsed.value)));
    Fields root{parsed.value.as_object(), true};
    const auto invalid_metadata = failure<ItemCatalog>(catalog_json::progress_invalid());
    const auto version = root.integer("catalogVersion", 0, true);
    const auto gold = root.integer("startingGold", 0, true);
    const auto& items = root.at("items");
    if (!root.valid || version <= 0 || gold < 0 || gold > max_gold || !items.is_array()) return invalid_metadata;
    for (const auto& row : items.as_array()) {
        if (!row.is_object()) return failure<ItemCatalog>(catalog_json::progress_object_required(json_kind(row)));
        Fields f{row.as_object(), true};
        const auto definition_version = f.integer("definitionVersion", 0, true);
        f.boolean("tradable", false, true);
        const auto stack = f.integer("maxStack", 0, true);
        const auto buy = f.integer("buyPrice", 0, true);
        const auto sell = f.integer("sellPrice", 0, true);
        if (!f.valid || definition_version <= 0 || stack <= 0 || stack > max_quantity || buy < 0 || sell < 0)
            return invalid_metadata;
    }
    auto result = parse_items(input);
    if (!result) return result.exception_type.empty() ? invalid_metadata : std::move(result);
    for (const auto& item : result.value.items)
        if (!defined(item.category, categories) || (item.equip_slot && !defined(*item.equip_slot, slots)))
            return invalid_metadata;
    const auto& starting = root.at("startingItems");
    if (!starting.is_array() || starting.as_array().size() > inventory_slots) return invalid_metadata;
    for (const auto& row : starting.as_array()) {
        if (!row.is_object()) return failure<ItemCatalog>(catalog_json::progress_object_required(json_kind(row)));
        Fields f{row.as_object(), true};
        const auto id = f.text("itemId");
        const auto count = f.integer("count", 0, true);
        const auto* item = result.value.find(id);
        if (!f.valid || !item || count <= 0 || count > item->max_stack) return invalid_metadata;
    }
    return result;
}
} // namespace

CatalogResult<ItemCatalog> parse_items(std::string_view input, bool strict) {
    if (strict) return parse_progress_items(input);
    auto parsed = catalog_json::parse(input, Schema::item);
    if (parsed.diagnostic.error != CatalogError::none) return failure<ItemCatalog>(std::move(parsed.diagnostic));
    if (!parsed.value.is_object()) return invalid<ItemCatalog>("items 配列がありません。");
    Fields root{parsed.value.as_object()};
    if (!root.at("items").is_array()) return invalid<ItemCatalog>("items 配列がありません。");

    ItemCatalog result;
    std::unordered_set<std::string> ids;
    for (const auto& row : root.array("items")) {
        if (row.is_null()) return failure<ItemCatalog>(null_reference());
        Fields f{row.as_object()};
        ItemDefinition item;
        item.id = f.text("id");
        if (!nonblank(item.id)) return invalid<ItemCatalog>("id が空のアイテムがあります。");
        if (!ids.insert(item.id).second) return invalid<ItemCatalog>("アイテム ID が重複しています: " + item.id);
        item.name = f.text("name");
        if (!nonblank(item.name)) item.name = item.id;
        const auto category_text = f.text("category");
        const auto category = enumeration<ItemCategory>(category_text, categories);
        if (!category) return invalid<ItemCatalog>("未知の分類です: " + item.id + " / " + category_text);
        item.category = *category;
        const auto slot = f.text("equipSlot");
        if (*category == ItemCategory::equipment) {
            item.equip_slot = enumeration<EquipmentSlot>(slot, slots);
            if (!item.equip_slot) return invalid<ItemCatalog>("equipment には有効な equipSlot が必要です: " + item.id + " / " + slot);
        } else if (nonblank(slot)) {
            return invalid<ItemCatalog>("equipment 以外に equipSlot は指定できません: " + item.id);
        }
        item.max_stack = f.integer("maxStack");
        if (item.max_stack <= 0) return invalid<ItemCatalog>("maxStack が 0 以下のアイテムがあります: " + item.id);
        item.definition_version = f.integer("definitionVersion", 1, false, true);
        if (item.definition_version <= 0)
            return invalid<ItemCatalog>("definitionVersion が 1 以上ではありません: " + item.id);
        if (item.category == ItemCategory::equipment && item.max_stack != 1)
            return invalid<ItemCatalog>("equipment の maxStack は 1 でなければなりません: " + item.id);
        if (item.id == "armor_trail" && item.equip_slot != EquipmentSlot::body)
            return invalid<ItemCatalog>("armor_trail は body 装備でなければなりません。");
        item.tradable = f.boolean("tradable", false, false, true);
        item.can_purchase = f.boolean("canPurchase", true);
        item.flat_defense = std::max(0, f.integer("flatDefense"));
        item.buy_price = std::max(0, f.integer("buyPrice"));
        item.sell_price = std::max(0, f.integer("sellPrice"));
        result.items.push_back(std::move(item));
    }
    for (const auto& row : root.array("startingItems")) {
        if (row.is_null()) return failure<ItemCatalog>(null_reference());
        auto count = item_count(row);
        if (!ids.contains(count.item_id))
            return invalid<ItemCatalog>("startingItems が未知のアイテムを参照しています: " + count.item_id);
        if (count.count <= 0) return invalid<ItemCatalog>("startingItems の count が 0 以下です: " + count.item_id);
        result.starting_items.push_back(std::move(count));
    }
    std::unordered_set<std::string> recipe_ids;
    for (const auto& row : root.array("recipes")) {
        if (row.is_null()) return failure<ItemCatalog>(null_reference());
        Fields f{row.as_object()};
        RecipeDefinition recipe{f.text("id"), f.text("name"), f.text("resultItemId"), f.integer("resultCount"), {}};
        if (!nonblank(recipe.id) || !recipe_ids.insert(recipe.id).second)
            return invalid<ItemCatalog>("recipe の id が空または重複しています。");
        if (!ids.contains(recipe.result_item_id) || recipe.result_count <= 0)
            return invalid<ItemCatalog>("recipe の結果が不正です: " + recipe.id);
        const auto& ingredients = f.array("ingredients");
        if (ingredients.empty()) return invalid<ItemCatalog>("recipe に素材がありません: " + recipe.id);
        if (!nonblank(recipe.name)) recipe.name = recipe.id;
        for (const auto& ingredient : ingredients) {
            if (ingredient.is_null()) return failure<ItemCatalog>(null_reference());
            auto count = item_count(ingredient);
            if (!ids.contains(count.item_id) || count.count <= 0)
                return invalid<ItemCatalog>("recipe の素材が不正です: " + recipe.id);
            recipe.ingredients.push_back(std::move(count));
        }
        result.recipes.push_back(std::move(recipe));
    }
    result.catalog_version = root.integer("catalogVersion", 1, false, true);
    if (result.catalog_version <= 0) return invalid<ItemCatalog>("catalogVersion が 1 以上ではありません。");
    result.starting_gold = std::max(0, root.integer("startingGold"));
    return {std::move(result)};
}

CatalogResult<QuestCatalog> parse_quests(std::string_view input) {
    auto parsed = catalog_json::parse(input, Schema::quest);
    if (parsed.diagnostic.error != CatalogError::none) return failure<QuestCatalog>(std::move(parsed.diagnostic));
    if (!parsed.value.is_object()) return invalid<QuestCatalog>("quests 配列がありません。");
    Fields root{parsed.value.as_object()};
    if (!root.at("quests").is_array()) return invalid<QuestCatalog>("quests 配列がありません。");
    QuestCatalog result;
    result.max_active_quests = std::max(1, root.integer("maxActiveQuests", 5));
    std::unordered_set<std::string> node_ids;
    for (const auto& node : root.array("requesterNodeIds")) {
        const std::string id = node.is_null() ? "" : std::string(node.as_string());
        if (!nonblank(id) || !node_ids.insert(id).second)
            return invalid<QuestCatalog>("依頼人 Node ID が空または重複しています: " + id);
    }
    std::unordered_set<std::string> ids;
    for (const auto& row : root.array("quests")) {
        if (row.is_null()) return invalid<QuestCatalog>("quests 配列に null のクエストがあります。");
        Fields f{row.as_object()};
        QuestDefinition quest;
        quest.id = f.text("id");
        if (!nonblank(quest.id)) return invalid<QuestCatalog>("id が空のクエストがあります。");
        if (!ids.insert(quest.id).second) return invalid<QuestCatalog>("クエスト ID が重複しています: " + quest.id);
        quest.requester_node_id = f.nullable_text("requesterNodeId");
        if (quest.requester_node_id && !nonblank(*quest.requester_node_id)) quest.requester_node_id.reset();
        if (quest.requester_node_id && !node_ids.contains(*quest.requester_node_id))
            return invalid<QuestCatalog>("未定義の依頼人 Node を参照しています: " + quest.id + " / " + *quest.requester_node_id);
        const auto& entries = f.array("objectives");
        if (entries.empty()) return invalid<QuestCatalog>("目的が 1 つもありません: " + quest.id);
        quest.reward_experience = f.integer("rewardExperience");
        if (quest.reward_experience < 0) return invalid<QuestCatalog>("rewardExperience が 0 未満のクエストがあります: " + quest.id);
        for (const auto& value : entries) {
            if (value.is_null()) return invalid<QuestCatalog>("objectives 配列に null の目的があります: " + quest.id);
            Fields o{value.as_object()};
            const auto kind_text = o.text("kind");
            const auto kind = enumeration<QuestObjectiveKind>(kind_text, objectives);
            if (!kind || !defined(*kind, objectives))
                return invalid<QuestCatalog>("未知の目的種別です: " + quest.id + " / " + kind_text);
            QuestObjective objective;
            objective.kind = *kind;
            objective.target_id = o.text("targetId");
            if (!nonblank(objective.target_id)) return invalid<QuestCatalog>("targetId が空の目的があります: " + quest.id);
            objective.required_count = kind == QuestObjectiveKind::visit_zone ? 1 : o.integer("requiredCount");
            if (objective.required_count <= 0)
                return invalid<QuestCatalog>("requiredCount が 0 以下の目的があります: " + quest.id + " / " + objective.target_id);
            objective.description = o.text("description");
            if (!nonblank(objective.description)) objective.description = objective.target_id;
            quest.objectives.push_back(std::move(objective));
        }
        quest.title = f.nullable_text("title").value_or(quest.id);
        quest.summary = f.text("summary");
        quest.unavailable_reason = f.text("unavailableReason");
        quest.prerequisite_quest_id = f.nullable_text("prerequisiteQuestId");
        if (quest.prerequisite_quest_id && !nonblank(*quest.prerequisite_quest_id)) quest.prerequisite_quest_id.reset();
        quest.can_abandon = f.boolean("canAbandon", true);
        result.quests.push_back(std::move(quest));
    }
    for (const auto& quest : result.quests)
        if (quest.prerequisite_quest_id && !ids.contains(*quest.prerequisite_quest_id))
            return invalid<QuestCatalog>("前提クエストが未定義です: " + quest.id + " / " + *quest.prerequisite_quest_id);
    std::unordered_set<std::string_view> checked;
    for (const auto& quest : result.quests) {
        std::unordered_set<std::string_view> chain;
        const auto* current = &quest;
        while (!checked.contains(current->id)) {
            if (!chain.insert(current->id).second) return invalid<QuestCatalog>("前提クエストが循環しています。");
            if (!current->prerequisite_quest_id) break;
            current = result.find(*current->prerequisite_quest_id);
        }
        checked.insert(chain.begin(), chain.end());
    }
    return {std::move(result)};
}

CatalogResult<SkillCatalog> parse_skills(std::string_view input) {
    auto parsed = catalog_json::parse(input, Schema::skill);
    if (parsed.diagnostic.error != CatalogError::none) return failure<SkillCatalog>(std::move(parsed.diagnostic));
    if (!parsed.value.is_object()) return invalid<SkillCatalog>("skills 配列がありません。");
    Fields root{parsed.value.as_object()};
    if (!root.at("skills").is_array()) return invalid<SkillCatalog>("skills 配列がありません。");
    const auto& definitions = root.array("skills");
    SkillCatalog result;
    std::unordered_set<std::string> ids;
    for (const auto& row : definitions) {
        if (row.is_null()) return failure<SkillCatalog>(null_reference());
        Fields f{row.as_object()};
        SkillDefinition skill;
        skill.id = f.text("id");
        if (!nonblank(skill.id)) return invalid<SkillCatalog>("id が空のスキルがあります。");
        if (!ids.insert(skill.id).second) return invalid<SkillCatalog>("スキル ID が重複しています: " + skill.id);
        skill.required_level = f.integer("requiredLevel");
        if (skill.required_level < 1) return invalid<SkillCatalog>("requiredLevel が 1 未満のスキルがあります: " + skill.id);
        skill.cooldown_seconds = f.number("cooldownSeconds");
        if (skill.cooldown_seconds < 0) return invalid<SkillCatalog>("cooldownSeconds が負のスキルがあります: " + skill.id);
        if (!std::isfinite(skill.cooldown_seconds) || skill.cooldown_seconds > 3600)
            return invalid<SkillCatalog>("cooldownSeconds が不正または範囲外です: " + skill.id);
        skill.point_cost = f.integer("pointCost");
        if (skill.point_cost < 0) return invalid<SkillCatalog>("pointCost が負のスキルがあります: " + skill.id);
        result.skills.push_back(std::move(skill));
    }
    for (std::size_t i = 0; i < definitions.size(); ++i) {
        Fields f{definitions[i].as_object()};
        auto& skill = result.skills[i];
        const auto effect = f.text("effectKind");
        const auto kind = enumeration<SkillEffectKind>(effect, effects);
        if (!kind || kind == SkillEffectKind::none)
            return invalid<SkillCatalog>("未知または未指定の effectKind です: " + skill.id + " (" + effect + ")");
        skill.effect_kind = *kind;
        skill.power_multiplier = f.number("powerMultiplier");
        skill.duration_seconds = f.number("durationSeconds");
        skill.range = f.number("range");
        skill.half_angle_deg = f.number("halfAngleDeg");
        skill.value_percent = f.number("valuePercent");
        skill.distance = f.number("distance");
        const auto error = skill_effect_error(skill);
        if (!error.empty()) return invalid<SkillCatalog>(skill.id + ": " + error);
        skill.name = f.text("name");
        if (!nonblank(skill.name)) skill.name = skill.id;
        skill.description = f.text("description");
        skill.parent_skill_id = f.text("parentSkillId");
        skill.tree_row = f.integer("treeRow");
        skill.tree_column = f.integer("treeColumn");
    }
    for (const auto& skill : result.skills)
        if (!skill.parent_skill_id.empty() && !ids.contains(skill.parent_skill_id))
            return invalid<SkillCatalog>("parentSkillId が未知のスキルを参照しています: " + skill.id);
    return {std::move(result)};
}

CatalogResult<ItemCatalog> load_items(const std::filesystem::path& path, bool progress_metadata) {
    return load<ItemCatalog>(path, [&](std::string_view text) { return parse_items(text, progress_metadata); }, progress_metadata);
}
CatalogResult<QuestCatalog> load_quests(const std::filesystem::path& path) {
    return load<QuestCatalog>(path, parse_quests);
}
CatalogResult<SkillCatalog> load_skills(const std::filesystem::path& path) {
    return load<SkillCatalog>(path, parse_skills);
}

std::optional<std::string> ItemCatalog::fingerprint() const {
    CatalogWriter w;
    w.text("item-catalog-v1");
    w.number(catalog_version);
    w.number(starting_gold);
    w.size(starting_items.size());
    for (const auto& item : starting_items) {
        w.text(item.item_id);
        w.number(item.count);
    }
    w.size(items.size());
    for (const auto* item : sorted(items, &ItemDefinition::id)) {
        w.text(item->id);
        w.text(item->name);
        w.number(static_cast<std::int32_t>(item->category));
        w.number(item->definition_version);
        if (!item->equip_slot) w.text("");
        else if (defined(*item->equip_slot, slots)) w.text(slots[static_cast<std::size_t>(*item->equip_slot)]);
        else w.text(std::to_string(static_cast<std::int32_t>(*item->equip_slot)));
        w.number(item->max_stack);
        w.number(item->buy_price);
        w.number(item->sell_price);
        w.number(item->tradable ? 1 : 0);
    }
    w.size(recipes.size());
    for (const auto* recipe : sorted(recipes, &RecipeDefinition::id)) {
        w.text(recipe->id);
        w.text(recipe->name);
        w.text(recipe->result_item_id);
        w.number(recipe->result_count);
        w.size(recipe->ingredients.size());
        auto ingredients = sorted(recipe->ingredients, &ItemCount::item_id);
        std::ranges::stable_sort(ingredients, [](const auto* a, const auto* b) {
            if (a->item_id == b->item_id) return a->count < b->count;
            return wire::utf16(a->item_id) < wire::utf16(b->item_id);
        });
        for (const auto* ingredient : ingredients) {
            w.text(ingredient->item_id);
            w.number(ingredient->count);
        }
    }
    return w.digest();
}

std::optional<std::string> progress_catalog_bundle_fingerprint(
    const ItemCatalog& items, const QuestCatalog& quests, const SkillCatalog& skills) {
    CatalogWriter q;
    q.text("quest-catalog-v1");
    q.number(quests.max_active_quests);
    q.size(quests.quests.size());
    for (const auto* quest : sorted(quests.quests, &QuestDefinition::id)) {
        q.text(quest->id);
        q.text(quest->title);
        q.text(quest->summary);
        q.number(quest->reward_experience);
        q.size(quest->objectives.size());
        for (const auto& objective : quest->objectives) {
            q.number(static_cast<std::int32_t>(objective.kind));
            q.text(objective.target_id);
            q.number(objective.required_count);
            q.text(objective.description);
        }
    }

    CatalogWriter s;
    s.text("skill-catalog-v1");
    s.size(skills.skills.size());
    for (const auto* skill : sorted(skills.skills, &SkillDefinition::id)) {
        s.text(skill->id);
        s.text(skill->name);
        s.text(skill->description);
        s.number(skill->required_level);
        s.number(skill->point_cost);
        s.text(skill->parent_skill_id);
        s.number(skill->tree_row);
        s.number(skill->tree_column);
        s.real(skill->cooldown_seconds);
        s.number(static_cast<std::int32_t>(skill->effect_kind));
        for (auto parameter : {skill->power_multiplier, skill->duration_seconds, skill->range,
                               skill->half_angle_deg, skill->value_percent, skill->distance})
            s.real(parameter);
    }
    auto item = items.fingerprint();
    auto quest = q.digest();
    auto skill = s.digest();
    if (!item || !quest || !skill) return std::nullopt;
    CatalogWriter bundle;
    bundle.text("progress-catalog-bundle-v1");
    bundle.text(*item);
    bundle.text(*quest);
    bundle.text(*skill);
    return bundle.digest();
}

bool valid_inventory_stack(const ItemCatalog& catalog, std::string_view id,
    std::int32_t version, std::int64_t quantity, std::int32_t slot) {
    const auto* item = catalog.find(id);
    return slot >= 0 && slot < inventory_slots && quantity > 0 &&
        item && item->definition_version == version && quantity <= item->max_stack;
}

bool KillRewardDefinition::has_drop() const { return nonblank(drop_item_id); }

const KillRewardDefinition* RewardCatalog::find(std::string_view enemy_id) const {
    auto found = std::ranges::find(definitions, enemy_id, &KillRewardDefinition::enemy_id);
    return found == definitions.end() ? nullptr : &*found;
}

CatalogResult<RewardCatalog> parse_rewards(std::string_view input) {
    if (input.starts_with("\xef\xbb\xbf")) input.remove_prefix(3);
    auto parsed = catalog_json::parse(input, Schema::reward);
    if (parsed.diagnostic.error != CatalogError::none) return failure<RewardCatalog>(std::move(parsed.diagnostic));
    if (!parsed.value.is_object())
        return failure<RewardCatalog>(invalid_definition("Reward catalog is empty.", "InvalidOperationException"));
    Fields root{parsed.value.as_object()};
    if (&root.at("rewards") != &null_value && root.at("rewards").is_null()) return failure<RewardCatalog>(null_reference());
    RewardCatalog result;
    std::unordered_set<std::string> seen;
    for (const auto& row : root.array("rewards")) {
        if (row.is_null()) return failure<RewardCatalog>(null_reference());
        Fields f{row.as_object()};
        const auto long_value = [&](std::string_view key) -> std::int64_t {
            const auto& field = f.at(key);
            return field.is_int64() ? field.as_int64() : 0;
        };
        KillRewardDefinition reward{f.text("enemyId"), long_value("experience"),
            f.text("dropItemId"), f.integer("dropDefinitionVersion", 1), long_value("dropMaxStack")};
        if (!nonblank(reward.enemy_id) || wire::utf16(reward.enemy_id).size() > 128 ||
            reward.experience < 0 || reward.experience > 1'000'000 || !seen.insert(reward.enemy_id).second ||
            (reward.has_drop() && (wire::utf16(reward.drop_item_id).size() > 128 ||
                reward.drop_definition_version < 1 || reward.drop_max_stack < 1 ||
                reward.drop_max_stack > max_quantity))) {
            return failure<RewardCatalog>(invalid_definition("Reward catalog contains an invalid or duplicate definition.",
                "InvalidOperationException"));
        }
        result.definitions.push_back(std::move(reward));
    }
    if (result.definitions.empty())
        return failure<RewardCatalog>(invalid_definition("Reward catalog has no definitions.", "InvalidOperationException"));
    return {std::move(result)};
}

CatalogResult<RewardCatalog> load_rewards(const std::filesystem::path& path) {
    return load<RewardCatalog>(path, parse_rewards, true, false);
}

CatalogStartupAction catalog_startup_action(CatalogError error, std::string_view exception_type, bool progress) {
    if (error == CatalogError::none) return CatalogStartupAction::loaded;
    return progress || !exception_type.empty() ? CatalogStartupAction::reject_startup : CatalogStartupAction::disable_feature;
}

std::string_view catalog_environment_variable(CatalogKind kind, bool progress) {
    switch (kind) {
        case CatalogKind::item: return progress ? "PROGRESS_ITEM_CATALOG_PATH" : "ITEM_CATALOG_PATH";
        case CatalogKind::quest: return progress ? "PROGRESS_QUEST_CATALOG_PATH" : "QUEST_CATALOG_PATH";
        case CatalogKind::skill: return progress ? "PROGRESS_SKILL_CATALOG_PATH" : "SKILL_CATALOG_PATH";
        case CatalogKind::reward: return "PROGRESS_REWARD_CATALOG_PATH";
    }
    return {};
}

std::filesystem::path catalog_path(CatalogKind kind,
    const std::optional<std::string>& configured, const std::filesystem::path& default_directory) {
    if (configured) return std::filesystem::path(*configured);
    switch (kind) {
        case CatalogKind::item: return default_directory / ItemCatalog::default_file_name;
        case CatalogKind::quest: return default_directory / QuestCatalog::default_file_name;
        case CatalogKind::skill: return default_directory / SkillCatalog::default_file_name;
        case CatalogKind::reward: return default_directory / RewardCatalog::default_file_name;
    }
    return {};
}

bool valid_equipment_item(const ItemCatalog& catalog, std::string_view id, std::int32_t version, std::int32_t slot) {
    const auto* item = catalog.find(id);
    return item && item->definition_version == version && item->category == ItemCategory::equipment &&
        item->equip_slot && static_cast<std::int32_t>(*item->equip_slot) == slot;
}

bool valid_discovered_item(const ItemCatalog& catalog, std::string_view id, std::int32_t version) {
    const auto* item = catalog.find(id);
    return item && item->definition_version == version;
}
}
