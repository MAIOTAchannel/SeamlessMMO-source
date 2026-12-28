#include <seamless/progress/runtime_settings.hpp>
#include <charconv>

namespace seamless::progress {
std::optional<RuntimeSettings> parse_runtime_settings(std::optional<std::string_view> mode,
                                                     std::optional<std::string_view> reward_proof) {
    if (mode == "Canonical" && !reward_proof)
        return RuntimeSettings{RuntimeMode::canonical, false};
    if (mode != "IsolatedProof" || (reward_proof && reward_proof != "true" && reward_proof != "false"))
        return std::nullopt;
    return RuntimeSettings{RuntimeMode::isolated_proof, reward_proof == "true"};
}
std::optional<unsigned> parse_bounded_positive_int(std::optional<std::string_view> value,
                                                   unsigned fallback, unsigned maximum) {
    if (!value)
        return fallback;
    unsigned result{};
    const auto [end, ec] = std::from_chars(value->data(), value->data() + value->size(), result);
    if (ec != std::errc{} || end != value->data() + value->size() || result < 1 || result > maximum)
        return std::nullopt;
    return result;
}
}
