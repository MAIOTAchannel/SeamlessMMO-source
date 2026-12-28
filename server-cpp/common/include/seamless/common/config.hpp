#pragma once
#include <optional>
#include <stdexcept>
#include <string>
#include <string_view>

namespace seamless::common {
inline constexpr int configuration_exit_code = 78;
class ConfigurationError : public std::runtime_error {
public:
    using std::runtime_error::runtime_error;
};
std::optional<std::string> env_raw(const char* name);
std::optional<std::string> env_string(const char* name);
std::string require_env(const char* name);
std::optional<int> env_integer(const char* name);
std::optional<bool> parse_boolean(std::string_view value);
bool env_boolean(const char* name, bool fallback = false, bool strict = false);
int configuration_failure(const ConfigurationError& error);
}
