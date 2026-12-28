#pragma once
#include <seamless/gameshared/dotnet_text.hpp>

namespace seamless::gateway {
// Preserve the Gateway API used by units while sharing the .NET text rules.
constexpr bool dotnet_is_whitespace(char32_t character) noexcept {
    return gameshared::is_dotnet_whitespace(character);
}
inline std::string_view dotnet_trim(std::string_view text) {
    return gameshared::trim(text);
}
inline bool dotnet_is_null_or_whitespace(std::string_view text) {
    return gameshared::is_null_or_whitespace(text);
}
} // namespace seamless::gateway
