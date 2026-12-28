#include <seamless/common/config.hpp>
#include <seamless/common/log.hpp>
#include "utf8.hpp"
#include <algorithm>
#include <charconv>
#include <cstdlib>

namespace seamless::common {
std::optional<std::string> env_raw(const char* name) {
    if (const auto* value = std::getenv(name)) return std::string(value);
    return std::nullopt;
}
std::optional<std::string> env_string(const char* name) {
    const auto value = env_raw(name);
    if (!value) return std::nullopt;
    const auto trimmed = detail::trim(*value);
    if (trimmed.empty()) return std::nullopt;
    return std::string(trimmed);
}
std::string require_env(const char* name) {
    auto value = env_string(name);
    if (!value) throw ConfigurationError(std::string(name) + " is required");
    return std::move(*value);
}
std::optional<int> env_integer(const char* name) {
    const auto value = env_raw(name);
    if (!value) return std::nullopt;
    auto input = detail::trim(*value);
    if (input.starts_with('+')) {
        input.remove_prefix(1);
        if (input.starts_with('-')) return std::nullopt;
    }
    if (input.empty()) return std::nullopt;
    int result = 0;
    const auto end = input.data() + input.size();
    const auto parsed = std::from_chars(input.data(), end, result);
    if (parsed.ec != std::errc{} || parsed.ptr != end) return std::nullopt;
    return result;
}
std::optional<bool> parse_boolean(std::string_view value) {
    std::string lower(detail::trim(value));
    for (auto& ch : lower) if (ch >= 'A' && ch <= 'Z') ch = static_cast<char>(ch + 32);
    if (lower == "true" || lower == "yes" || lower == "1") return true;
    if (lower == "false" || lower == "no" || lower == "0") return false;
    return std::nullopt;
}
bool env_boolean(const char* name, bool fallback, bool strict) {
    const auto value = env_string(name);
    if (!value) return fallback;
    const auto parsed = parse_boolean(*value);
    if (!parsed && strict) throw ConfigurationError(std::string(name) + " requires a boolean");
    return parsed.value_or(fallback);
}
int configuration_failure(const ConfigurationError& error) {
    plain_log("FATAL", error.what());
    return configuration_exit_code;
}
}
