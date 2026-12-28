#pragma once
#include <cstdint>
#include <string_view>
namespace seamless::common::detail {
inline std::uint32_t next_utf8(std::string_view& text) {
    const auto first = static_cast<unsigned char>(text.front());
    text.remove_prefix(1);
    if (first < 128) return first;
    if (first < 0xc2 || first > 0xf4) return 0xffffffff;
    const int count = first < 0xe0 ? 1 : first < 0xf0 ? 2 : 3;
    std::uint32_t cp = first & (0x7fu >> (count + 1));
    for (int i = 0; i < count; ++i) {
        if (text.empty()) return 0xffffffff;
        const auto byte = static_cast<unsigned char>(text.front());
        if ((byte & 0xc0) != 0x80 || (i == 0 &&
            ((first == 0xe0 && byte < 0xa0) || (first == 0xed && byte >= 0xa0) ||
             (first == 0xf0 && byte < 0x90) || (first == 0xf4 && byte >= 0x90)))) return 0xffffffff;
        text.remove_prefix(1);
        cp = (cp << 6) | (byte & 63);
    }
    return cp;
}
inline bool whitespace(std::uint32_t cp) {
    return (cp >= 9 && cp <= 13) || cp == 32 || cp == 0x85 || cp == 0xa0 ||
           cp == 0x1680 || (cp >= 0x2000 && cp <= 0x200a) ||
           cp == 0x2028 || cp == 0x2029 || cp == 0x202f || cp == 0x205f || cp == 0x3000;
}
inline std::string_view trim(std::string_view text) {
    std::size_t begin = text.size(), end = 0;
    auto remaining = text;
    while (!remaining.empty()) {
        const auto start = text.size() - remaining.size();
        if (!whitespace(next_utf8(remaining))) {
            if (end == 0) begin = start;
            end = text.size() - remaining.size();
        }
    }
    return end ? text.substr(begin, end - begin) : std::string_view{};
}
inline int utf16_length(std::string_view text) {
    int length = 0;
    while (!text.empty()) {
        const auto cp = next_utf8(text);
        if (cp == 0xffffffff) return -1;
        length += cp > 0xffff ? 2 : 1;
    }
    return length;
}
}
