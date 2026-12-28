#pragma once
#include <optional>
#include <string_view>

namespace seamless::progress {
enum class RuntimeMode { canonical, isolated_proof };
struct RuntimeSettings {
    RuntimeMode mode;
    bool isolated_reward_proof;
};
std::optional<RuntimeSettings> parse_runtime_settings(std::optional<std::string_view> mode,
                                                     std::optional<std::string_view> reward_proof);
std::optional<unsigned> parse_bounded_positive_int(std::optional<std::string_view> value,
                                                   unsigned fallback, unsigned maximum);
}
