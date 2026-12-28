#pragma once
#include <algorithm>
#include <charconv>
#include <string>
#include <string_view>

namespace seamless::common::detail {
// .NET's default double representation uses shortest round-trip digits
// and general-format exponent cutoffs of -4 and 17.
inline std::string dotnet_double(double value) {
    char storage[32];
    const auto printed = std::to_chars(storage, storage + sizeof(storage), value,
                                       std::chars_format::scientific);
    std::string text(storage, printed.ptr);
    const auto marker = text.find('e');
    auto exponent_text = std::string_view(text).substr(marker + 1);
    if (exponent_text.starts_with('+')) exponent_text.remove_prefix(1);
    int exponent = 0;
    std::from_chars(exponent_text.data(), exponent_text.data() + exponent_text.size(), exponent);
    if (exponent < -4 || exponent >= 17) {
        text[marker] = 'E';
        return text;
    }
    const bool negative = text.starts_with('-');
    auto digits = text.substr(negative ? 1u : 0u, marker - (negative ? 1u : 0u));
    digits.erase(std::remove(digits.begin(), digits.end(), '.'), digits.end());
    std::string result = negative ? "-" : "";
    const int point = exponent + 1;
    if (point <= 0) {
        result += "0.";
        result.append(static_cast<std::size_t>(-point), '0');
        result += digits;
    } else {
        const auto offset = static_cast<std::size_t>(point);
        if (offset < digits.size()) digits.insert(offset, 1, '.');
        else digits.append(offset - digits.size(), '0');
        result += digits;
    }
    return result;
}
}
