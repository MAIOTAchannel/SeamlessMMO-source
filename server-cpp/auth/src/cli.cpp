#include <seamless/auth/auth.hpp>
#include <seamless/common/json.hpp>
#include <charconv>
#include <filesystem>
#include <iostream>

namespace seamless::auth {
namespace {
namespace json = boost::json;
struct CliError {
    int status;
    const char* message;
};
constexpr std::size_t input_limit = 64 * 1024;
constexpr CliError bad_request{400, "要求を確認してください。"};

std::optional<std::string> optional_string(const json::object& request, std::string_view key,
                                           std::size_t limit) {
    const auto* value = request.if_contains(key);
    if (!value || value->is_null()) return {};
    if (!value->is_string()) throw bad_request;
    const auto& text = value->as_string();
    if (text.find('\0') != text.npos || utf16_length(text) > limit) throw bad_request;
    return std::string(text);
}

std::string required_string(const json::object& request, std::string_view key, std::size_t limit) {
    auto text = optional_string(request, key, limit);
    if (!text || text->empty()) throw bad_request;
    return std::move(*text);
}

int optional_integer(const json::object& request, std::string_view key, int fallback, int minimum, int maximum) {
    const auto* value = request.if_contains(key);
    if (!value || value->is_null()) return fallback;
    const auto number = common::json_integer(*value, minimum, maximum);
    if (!number) throw bad_request;
    return *number;
}

std::int64_t required_version(const json::object& request) {
    const auto text = required_string(request, "version", 32);
    std::int64_t value = 0;
    const auto result = std::from_chars(text.data(), text.data() + text.size(), value);
    if (text.front() == '-' || result.ec != std::errc{} || result.ptr != text.data() + text.size())
        throw CliError{400, "表示を更新して再試行してください。"};
    return value;
}

void check_error(StoreError error) {
    switch (error) {
        case StoreError::none: return;
        case StoreError::busy:
            throw CliError{503, "アカウントデータが使用中です。少し待ってから再試行してください。"};
        case StoreError::constraint:
            throw CliError{409, "同じユーザー名のアカウントが既にあります。"};
        case StoreError::conflict:
            throw CliError{409, "アカウントは変更または削除されています。表示を更新して再試行してください。"};
        case StoreError::sqlite: throw CliError{500, "アカウント操作に失敗しました。"};
    }
}

json::object public_row(const ManagedUser& row) {
    return {{"userId", row.id}, {"username", row.username}, {"createdAtUtc", row.created},
            {"lastLoginUtc", row.last_login ? json::value(*row.last_login) : json::value(nullptr)},
            {"version", std::to_string(row.version)}};
}

std::string new_user_id() {
    auto guid = common::make_guid();
    if (!guid) throw CliError{500, "アカウント操作に失敗しました。"};
    std::erase(*guid, '-');
    return std::move(*guid);
}

std::optional<PasswordHash> prepare_password(std::string_view username, const std::optional<std::string>& password) {
    if (credential_error(username, password ? std::string_view(*password) : "xxxxxxxx"))
        throw CliError{400, "ユーザー名またはパスワードの形式を確認してください。"};
    if (!password) return {};
    auto hash = hash_password(*password);
    if (!hash) throw CliError{500, "アカウント操作に失敗しました。"};
    return hash;
}

json::object execute(const json::object& request, const UserStore& store) {
    const auto action = required_string(request, "action", 16);
    if (action == "list") {
        const auto search = optional_string(request, "search", 128).value_or("");
        const auto limit = optional_integer(request, "limit", 50, 1, 100);
        const auto offset = optional_integer(request, "offset", 0, 0, 1000000);
        const auto records = store.list(search, limit, offset);
        check_error(records.error);
        json::array rows;
        for (const auto& row : records.value) {
            if (rows.size() == static_cast<std::size_t>(limit)) break;
            rows.push_back(public_row(row));
        }
        return {{"ok", true}, {"rows", std::move(rows)}, {"hasMore", records.value.size() > std::size_t(limit)}};
    }
    if (action == "create") {
        const auto username = required_string(request, "username", 32);
        const auto password = required_string(request, "password", input_limit);
        auto hash = prepare_password(username, password);
        const auto result = store.create({new_user_id(), username, std::move(*hash)}, utc_now());
        check_error(result.error);
        return {{"ok", true}, {"changed", 1}, {"row", public_row(result.value)}};
    }
    if (action == "update" || action == "delete") {
        const auto id = required_string(request, "userId", 128);
        const auto version = required_version(request);
        if (action == "delete") {
            check_error(store.remove(id, version));
            return {{"ok", true}, {"changed", 1}};
        }
        const auto username = required_string(request, "username", 32);
        const auto password = optional_string(request, "password", input_limit);
        const auto result = store.update(id, version, username, prepare_password(username, password));
        check_error(result.error);
        return {{"ok", true}, {"changed", 1}, {"row", public_row(result.value)}};
    }
    throw CliError{400, "操作を確認してください。"};
}
}

int run_cli(std::istream& input, std::ostream& output, const Environment& env) {
    json::object response;
    try {
        std::string text;
        char chunk[4096];
        while (input.read(chunk, sizeof(chunk)) || input.gcount() > 0) {
            text.append(chunk, static_cast<std::size_t>(input.gcount()));
            if (text.size() > input_limit * 3)
                throw CliError{400, "要求が大きすぎます。"};
        }
        if (utf16_length(text) > input_limit) throw CliError{400, "要求が大きすぎます。"};
        if (text.empty()) throw bad_request;
        if (text.starts_with("\xef\xbb\xbf")) text.erase(0, 3);
        json::parse_options parsing;
        parsing.max_depth = 16;
        const auto request = json::parse(text, {}, parsing);
        if (!request.is_object()) throw bad_request;
        const auto options = Options::read(env);
        if (!std::filesystem::is_regular_file(options.database))
            throw CliError{400, "既存のアカウントデータを開けません。AuthServer の設定を確認してください。"};
        const UserStore store(options.database, true);
        const auto revision = store.has_revision();
        check_error(revision.error);
        if (!revision.value) throw CliError{400, "アカウント管理には更新済みの AuthServer が必要です。"};
        response = execute(request.as_object(), store);
    } catch (const CliError& error) {
        response = {{"ok", false}, {"status", error.status}, {"error", error.message}};
    } catch (...) {
        response = {{"ok", false}, {"status", 500}, {"error", "アカウント操作に失敗しました。"}};
    }
    output << json::serialize(response) << std::flush;
    return 0;
}
}
