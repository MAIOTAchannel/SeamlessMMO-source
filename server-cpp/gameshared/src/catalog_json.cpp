#include "catalog_json.hpp"
#include "wire.hpp"
#include <seamless/gameshared/dotnet_text.hpp>

#include <algorithm>
#include <charconv>
#include <limits>
#include <unordered_set>

namespace seamless::gameshared::catalog_json {
namespace {
namespace json = boost::json;
using namespace std::string_view_literals;

enum class Dto {
    any, string, integer, nullable_integer, long_integer, boolean, nullable_boolean, real,
    item_catalog, item, starting_item, recipe, ingredient, quest_catalog, quest, objective, skill_catalog, skill,
    reward_catalog, reward, items, starting_items, recipes, ingredients, quests, objectives, strings, skills, rewards,
};
struct Field {
    std::string_view name;
    Dto type;
};
using enum Dto;

std::span<const Field> fields(Dto type) {
    static constexpr Field item_root[]{{"catalogversion", nullable_integer}, {"startinggold", integer},
        {"items", items}, {"startingitems", starting_items}, {"recipes", recipes}};
    static constexpr Field item_fields[]{{"id", string}, {"name", string}, {"category", string}, {"equipslot", string},
        {"maxstack", integer}, {"definitionversion", nullable_integer}, {"tradable", nullable_boolean},
        {"canpurchase", boolean}, {"flatdefense", integer}, {"buyprice", integer}, {"sellprice", integer}};
    static constexpr Field count_fields[]{{"itemid", string}, {"count", integer}};
    static constexpr Field recipe_fields[]{{"id", string}, {"name", string}, {"ingredients", ingredients},
        {"resultitemid", string}, {"resultcount", integer}};
    static constexpr Field quest_root[]{{"quests", quests}, {"maxactivequests", integer}, {"requesternodeids", strings}};
    static constexpr Field quest_fields[]{{"id", string}, {"title", string}, {"summary", string}, {"objectives", objectives},
        {"rewardexperience", integer}, {"requesternodeid", string}, {"prerequisitequestid", string},
        {"canabandon", boolean}, {"unavailablereason", string}};
    static constexpr Field objective_fields[]{{"kind", string}, {"targetid", string}, {"requiredcount", integer}, {"description", string}};
    static constexpr Field skill_root[]{{"skills", skills}};
    static constexpr Field skill_fields[]{{"id", string}, {"name", string}, {"description", string}, {"requiredlevel", integer},
        {"pointcost", integer}, {"parentskillid", string}, {"treerow", integer}, {"treecolumn", integer},
        {"cooldownseconds", real}, {"effectkind", string}, {"powermultiplier", real}, {"durationseconds", real},
        {"range", real}, {"halfangledeg", real}, {"valuepercent", real}, {"distance", real}};
    static constexpr Field reward_root[]{{"rewards", rewards}};
    static constexpr Field reward_fields[]{{"enemyid", string}, {"experience", long_integer}, {"dropitemid", string},
        {"dropdefinitionversion", integer}, {"dropmaxstack", long_integer}};
    switch (type) {
        case item_catalog: return item_root;
        case item: return item_fields;
        case starting_item: case ingredient: return count_fields;
        case recipe: return recipe_fields;
        case quest_catalog: return quest_root;
        case quest: return quest_fields;
        case objective: return objective_fields;
        case skill_catalog: return skill_root;
        case skill: return skill_fields;
        case reward_catalog: return reward_root;
        case reward: return reward_fields;
        default: return {};
    }
}

Dto element_type(Dto type) {
    switch (type) {
        case items: return item;
        case starting_items: return starting_item;
        case recipes: return recipe;
        case ingredients: return ingredient;
        case quests: return quest;
        case objectives: return objective;
        case strings: return string;
        case skills: return skill;
        case rewards: return reward;
        default: return any;
    }
}

std::string type_name(Dto type) {
    switch (type) {
        case string: return "System.String";
        case integer: return "System.Int32";
        case nullable_integer: return "System.Nullable`1[System.Int32]";
        case long_integer: return "System.Int64";
        case boolean: return "System.Boolean";
        case nullable_boolean: return "System.Nullable`1[System.Boolean]";
        case real: return "System.Double";
        case item_catalog: return "GatewayServer.ItemCatalog+CatalogDto";
        case item: return "GatewayServer.ItemCatalog+ItemDto";
        case starting_item: return "GatewayServer.ItemCatalog+StartingItemDto";
        case recipe: return "GatewayServer.ItemCatalog+RecipeDto";
        case ingredient: return "GatewayServer.ItemCatalog+RecipeIngredientDto";
        case quest_catalog: return "GatewayServer.QuestCatalog+CatalogDto";
        case quest: return "GatewayServer.QuestCatalog+QuestDto";
        case objective: return "GatewayServer.QuestCatalog+QuestObjectiveDto";
        case skill_catalog: return "GatewayServer.SkillCatalog+CatalogDto";
        case skill: return "GatewayServer.SkillCatalog+SkillDto";
        case reward_catalog: return "Seamless.Progress.RewardCatalog+RewardCatalogFile";
        case reward: return "Seamless.Progress.KillRewardDefinition";
        case rewards: return "Seamless.Progress.KillRewardDefinition[]";
        case any: return {};
        default: return "System.Collections.Generic.List`1[" + type_name(element_type(type)) + "]";
    }
}

bool expects_object(Dto type) { return !fields(type).empty(); }
bool requires_value(Dto type) { return type == integer || type == long_integer || type == boolean || type == real; }

std::string invalid_utf16_escape_message(std::string_view token) {
    constexpr auto missing = "Cannot read incomplete UTF-16 JSON text as string with missing low surrogate.";
    const auto code_unit = [](std::string_view digits) {
        std::uint32_t value = 0;
        std::from_chars(digits.data(), digits.data() + digits.size(), value, 16);
        return value;
    };
    const auto invalid_value = [](std::uint32_t value) {
        char digits[8];
        const auto end = std::to_chars(std::begin(digits), std::end(digits), value, 16).ptr;
        std::string hex(digits, end);
        for (char& digit : hex)
            if (digit >= 'a' && digit <= 'f') digit = static_cast<char>(digit - 'a' + 'A');
        return "Cannot read invalid UTF-16 JSON text as string. Invalid surrogate value: '0x" + hex + "'.";
    };
    for (std::size_t i = 1; i + 1 < token.size(); ++i) {
        if (token[i] != '\\') continue;
        if (token[++i] != 'u') continue;
        const auto unit = code_unit(token.substr(i + 1, 4));
        i += 4;
        if (unit >= 0xdc00 && unit <= 0xdfff) return invalid_value(unit);
        if (unit < 0xd800 || unit > 0xdbff) continue;
        if (!token.substr(i + 1).starts_with("\\u")) return missing;
        const auto trail = code_unit(token.substr(i + 3, 4));
        if (trail < 0xdc00 || trail > 0xdfff) return invalid_value(trail);
        i += 6;
    }
    return missing;
}

struct ParseFailure {
    CatalogDiagnostic diagnostic;
};

class Parser {
public:
    Parser(std::string_view input, Schema schema)
        : input_(input), schema_(schema), allow_extensions_(schema != Schema::progress_item && schema != Schema::reward) {}

    Document run(Dto root) {
        try {
            auto result = value(root, "$", 0);
            space("$");
            if (position_ != input_.size())
                syntax(quoted(current()) + " is invalid after a single JSON value. Expected end of data.", "$");
            if (strict_document() && metadata_error_.error != CatalogError::none) return {{}, std::move(metadata_error_)};
            return {std::move(result), {}};
        } catch (ParseFailure& failure) {
            return {{}, std::move(failure.diagnostic)};
        }
    }

private:
    bool strict_document() const { return schema_ == Schema::progress_item; }
    bool at_end() const { return position_ == input_.size(); }
    char current() const { return at_end() ? '\0' : input_[position_]; }
    static std::string quoted(char c) {
        if (static_cast<unsigned char>(c) < 0x20 || static_cast<unsigned char>(c) >= 0x7f)
            return "'0x" + wire::hex(std::string_view(&c, 1), true) + "'";
        return std::string("'") + c + "'";
    }
    std::string location(std::string_view path) const {
        const auto prefix = input_.substr(0, position_);
        const auto newline = prefix.rfind('\n');
        const auto column = newline == prefix.npos ? position_ : position_ - newline - 1;
        return (strict_document() ? "" : " Path: " + std::string(path) + " |") +
            " LineNumber: " + std::to_string(std::ranges::count(prefix, '\n')) +
            " | BytePositionInLine: " + std::to_string(column) + ".";
    }
    [[noreturn]] void json_error(std::string message, std::string_view path) const {
        message += location(path);
        const bool gateway = schema_ != Schema::reward && !strict_document();
        if (gateway) message.insert(0, "JSON の解析に失敗しました: ");
        throw ParseFailure{{CatalogError::invalid_json,
            gateway ? "" : strict_document() ? "JsonReaderException" : "JsonException", std::move(message)}};
    }
    [[noreturn]] void syntax(std::string message, std::string_view path) const {
        json_error(std::move(message), path);
    }
    [[noreturn]] void bad_type(Dto type, std::string_view path) const {
        json_error("The JSON value could not be converted to " + type_name(type) + ".", path);
    }
    void note_metadata_error(CatalogDiagnostic diagnostic) {
        if (metadata_error_.error == CatalogError::none) metadata_error_ = std::move(diagnostic);
    }
    void space(std::string_view path) {
        while (!at_end()) {
            const auto c = current();
            if (c == ' ' || c == '\r' || c == '\n' || c == '\t') {
                ++position_;
            } else if (allow_extensions_ && c == '/' && position_ + 1 < input_.size()) {
                const auto next = input_[position_ + 1];
                if (next == '/') {
                    const auto end = input_.find_first_of("\r\n", position_ + 2);
                    position_ = end == input_.npos ? input_.size() : end;
                } else if (next == '*') {
                    const auto end = input_.find("*/", position_ + 2);
                    if (end == input_.npos) syntax("Expected end of comment, but instead reached end of data.", path);
                    position_ = end + 2;
                } else {
                    break;
                }
            } else {
                break;
            }
        }
    }
    static std::string path_property(std::string_view path, std::string_view name) {
        if (name.find_first_of(". []'\"/()\\\t\r\n") != name.npos)
            return std::string(path) + "['" + std::string(name) + "']";
        return std::string(path) + "." + std::string(name);
    }
    std::optional<std::string> string_token(std::string_view path) {
        const auto start = position_++;
        bool malformed_utf16_escape = false;
        while (!at_end()) {
            const auto c = current();
            if (c == '"') {
                ++position_;
                boost::system::error_code error;
                auto result = json::parse(input_.substr(start, position_ - start), error);
                if (!error) return std::string(result.as_string());
                if (malformed_utf16_escape || schema_ == Schema::reward) return std::nullopt;
                syntax("Invalid UTF-8 JSON text in string.", path);
            }
            if (static_cast<unsigned char>(c) < 0x20)
                syntax(quoted(c) + " is invalid within a JSON string. The string should be correctly escaped.", path);
            if (c != '\\') {
                ++position_;
                continue;
            }
            ++position_;
            if (at_end()) break;
            if (current() == 'u') {
                ++position_;
                const auto hex_start = position_;
                for (unsigned i = 0; i < 4; ++i) {
                    if (at_end()) syntax("Expected end of string, but instead reached end of data.", path);
                    if ("0123456789abcdefABCDEF"sv.find(current()) == std::string_view::npos)
                        syntax(quoted(current()) + " is not a hex digit following '\\u' within a JSON string. The string should be correctly escaped.", path);
                    ++position_;
                }
                const auto lead = input_[hex_start];
                const auto next = input_[hex_start + 1];
                malformed_utf16_escape |= (lead == 'd' || lead == 'D') && "89abcdefABCDEF"sv.find(next) != std::string_view::npos;
            } else {
                if ("\"\\/bfnrt"sv.find(current()) == std::string_view::npos)
                    syntax(quoted(current()) + " is an invalid escapable character within a JSON string. The string should be correctly escaped.", path);
                ++position_;
            }
        }
        syntax("Expected end of string, but instead reached end of data.", path);
    }
    json::value value(Dto expected, const std::string& path, unsigned depth) {
        space(path);
        if (at_end()) {
            if (depth == 0) syntax("The input does not contain any JSON tokens. Expected the input to start with a valid JSON token, when isFinalBlock is true.", path);
            syntax("Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed.", path);
        }
        const auto c = current();
        if (c == '{' || c == '[') {
            if (depth == 64) syntax("The maximum configured depth of 64 has been exceeded. Cannot read next JSON " +
                std::string(c == '{' ? "object." : "array."), path);
            ++position_;
            if (expected != any && (c == '{' ? !expects_object(expected) : element_type(expected) == any))
                bad_type(expected, path);
            return c == '{' ? json::value(object(expected, path, depth + 1)) : json::value(array(expected, path, depth + 1));
        }
        if (c == '"') {
            auto token = string_token(path);
            if (expected != any && (expected != string || !token)) bad_type(expected, path);
            return token ? json::value(*token) : json::value(nullptr);
        }
        if (c == 'n') {
            literal("null", path);
            if (requires_value(expected)) bad_type(expected, path);
            return nullptr;
        }
        if (c == 't' || c == 'f') {
            const bool truth = c == 't';
            literal(truth ? "true" : "false", path);
            if (expected != any && expected != boolean && expected != nullable_boolean) bad_type(expected, path);
            return truth;
        }
        if (c == '-' || (c >= '0' && c <= '9')) return number(expected, path);
        syntax(quoted(c) + " is an invalid start of a value.", path);
    }
    void literal(std::string_view token, std::string_view path) {
        std::size_t length = 0;
        while (length < token.size() && !at_end() && current() == token[length]) {
            ++length;
            ++position_;
        }
        if (length != token.size()) {
            const auto projected = std::string(token.substr(0, length)) + (at_end() ? "" : std::string(1, current()));
            syntax("'" + projected + "' is an invalid JSON literal. Expected the literal '" + std::string(token) + "'.", path);
        }
    }
    json::value number(Dto expected, std::string_view path) {
        const auto start = position_;
        const auto digit = [this] { return current() >= '0' && current() <= '9'; };
        const auto sign_digits = [&] {
            ++position_;
            if (!digit())
                syntax(quoted(current()) + " is invalid within a number, immediately after a sign character ('+' or '-'). Expected a digit ('0'-'9').", path);
        };
        if (current() == '-') sign_digits();
        if (current() == '0') {
            ++position_;
            if (digit()) syntax("Invalid leading zero before " + quoted(current()) + ".", path);
        } else {
            while (digit()) ++position_;
        }
        if (current() == '.') {
            ++position_;
            if (!digit())
                syntax(quoted(current()) + " is invalid within a number, immediately after a decimal point ('.'). Expected a digit ('0'-'9').", path);
            while (digit()) ++position_;
        }
        if (current() == 'e' || current() == 'E') {
            ++position_;
            if (current() == '-' || current() == '+') sign_digits();
            else if (!digit())
                syntax(quoted(current()) + " is invalid within a number, immediately after an exponent ('E' or 'e'). Expected a digit ('0'-'9').", path);
            while (digit()) ++position_;
        }
        if (!at_end() && " \t\r\n,]}/"sv.find(current()) == std::string_view::npos)
            syntax(quoted(current()) + " is an invalid end of a number. Expected a delimiter.", path);

        const auto token = input_.substr(start, position_ - start);
        if (expected == any || expected == real) {
            boost::system::error_code error;
            json::parse_options options;
            options.numbers = json::number_precision::precise;
            auto result = json::parse(token, error, {}, options);
            if (!error) return result;
            // The lexer verified the grammar. JsonDocument permits an unbounded numeric token,
            // while a deserialized Double uses IEEE infinity for numeric overflow.
            return token.starts_with('-') ? -std::numeric_limits<double>::infinity() : std::numeric_limits<double>::infinity();
        }
        if (expected != integer && expected != nullable_integer && expected != long_integer) bad_type(expected, path);
        std::int64_t integer_value{};
        const auto result = std::from_chars(token.data(), token.data() + token.size(), integer_value);
        if (result.ec != std::errc{} || result.ptr != token.data() + token.size() ||
            (expected != long_integer && (integer_value < INT32_MIN || integer_value > INT32_MAX))) bad_type(expected, path);
        return integer_value;
    }
 
    json::object object(Dto expected, const std::string& path, unsigned depth) {
        json::object result;
        std::unordered_set<std::string> names;
        bool after_comma = false;
        for (;;) {
            space(path);
            if (current() == '}') {
                if (after_comma && !allow_extensions_)
                    syntax("The JSON object contains a trailing comma at the end which is not supported in this mode. Change the reader options.", path);
                ++position_;
                return result;
            }
            if (at_end() && !after_comma)
                syntax("Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed.", path);
            if (current() != '"')
                syntax(quoted(current()) + " is an invalid start of a property name. Expected a '\"'.", path);
            const auto key_start = position_;
            auto key = string_token(path);
            if (!key) {
                if (strict_document()) {
                    note_metadata_error(invalid_definition(invalid_utf16_escape_message(input_.substr(key_start, position_ - key_start)),
                        "InvalidOperationException"));
                } else if (expected != any) {
                    space(path);
                    if (current() == ':') ++position_;
                    bad_type(expected, path);
                }
            }
            const auto folded = fold_ordinal(key.value_or(""));
            if (strict_document() && key && !names.insert(folded).second) note_metadata_error(progress_invalid());
            Dto type = any;
            for (const auto& field : fields(expected))
                if (field.name == folded) { type = field.type; break; }
            const auto key_path = key ? path_property(path, *key) : path;
            space(path);
            if (current() != ':')
                syntax(quoted(current()) + " is invalid after a property name. Expected a ':'.", path);
            ++position_;
            auto member = value(type, key_path, depth);
            // DTO deserialization overwrites values in encounter order, including case aliases.
            if (key) result.insert_or_assign(type == any ? *key : folded, std::move(member));
            space(path);
            if (current() == '}') { ++position_; return result; }
            if (at_end())
                syntax("Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed.", path);
            if (current() != ',')
                syntax(quoted(current()) + " is invalid after a value. Expected either ',', '}', or ']'.", key_path);
            ++position_;
            after_comma = true;
        }
    }
    json::array array(Dto expected, const std::string& path, unsigned depth) {
        json::array result;
        bool after_comma = false;
        for (;;) {
            space(path);
            if (current() == ']') {
                if (after_comma && !allow_extensions_)
                    syntax("The JSON array contains a trailing comma at the end which is not supported in this mode. Change the reader options.", path);
                ++position_;
                return result;
            }
            const auto indexed = path + "[" + std::to_string(result.size()) + "]";
            result.push_back(value(element_type(expected), indexed, depth));
            space(path);
            if (current() == ']') { ++position_; return result; }
            if (at_end())
                syntax("Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed.",
                    path + "[" + std::to_string(result.size()) + "]");
            if (current() != ',')
                syntax(quoted(current()) + " is invalid after a value. Expected either ',', '}', or ']'.", indexed);
            ++position_;
            after_comma = true;
        }
    }

    std::string_view input_;
    Schema schema_;
    bool allow_extensions_;
    std::size_t position_{};
    CatalogDiagnostic metadata_error_;
};
} // namespace

Document parse(std::string_view input, Schema schema) {
    if (schema != Schema::reward && !wire::utf8(input)) {
        if (wire::text_length(input))
            return {{}, {CatalogError::invalid_json, "ArgumentException", "Cannot transcode invalid UTF-16 string to UTF-8 JSON text."}};
        return {{}, {CatalogError::invalid_json, schema == Schema::reward ? "JsonException" : "",
            "Invalid UTF-8 JSON text."}};
    }
    const auto type = schema == Schema::item ? item_catalog : schema == Schema::quest ? quest_catalog :
        schema == Schema::skill ? skill_catalog : schema == Schema::reward ? reward_catalog : any;
    return Parser(input, schema).run(type);
}

}
