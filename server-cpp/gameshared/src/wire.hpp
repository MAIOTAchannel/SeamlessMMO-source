#pragma once

#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <bit>
#include <cstdint>
#include <limits>
#include <string>
#include <string_view>
#include <type_traits>

namespace seamless::gameshared::wire {
inline bool whitespace(char32_t c) {
    return is_dotnet_whitespace(c);
}

inline bool next(std::string_view& text, char32_t& c, bool utf16_code_units = false) {
    const auto first = static_cast<unsigned char>(text.front());
    if (first < 0x80) {
        c = first;
        text.remove_prefix(1);
        return true;
    }
    if (first < 0xc2 || first > 0xf4) return false;
    const unsigned count = first < 0xe0 ? 2 : first < 0xf0 ? 3 : 4;
    if (text.size() < count) return false;
    c = first & (0x7fU >> count);
    for (unsigned i = 1; i < count; ++i) {
        const auto byte = static_cast<unsigned char>(text[i]);
        if ((byte & 0xc0U) != 0x80U) return false;
        c = (c << 6) | (byte & 0x3fU);
    }
    if ((count == 3 && c < 0x800) || (count == 4 && c < 0x10000) ||
        (!utf16_code_units && c >= 0xd800 && c <= 0xdfff) || c > 0x10ffff) return false;
    text.remove_prefix(count);
    return true;
}

inline bool utf8(std::string_view text, bool nonblank = false) {
    bool has_content = false;
    while (!text.empty()) {
        char32_t c = 0;
        if (!next(text, c)) return false;
        has_content |= !whitespace(c);
    }
    return has_content || !nonblank;
}

inline void append_utf16(std::u16string& result, char32_t c) {
    if (c <= 0xffff) {
        result.push_back(static_cast<char16_t>(c));
    } else {
        c -= 0x10000;
        result.push_back(static_cast<char16_t>(0xd800 + (c >> 10)));
        result.push_back(static_cast<char16_t>(0xdc00 + (c & 0x3ff)));
    }
}

inline std::u16string utf16(std::string_view text) {
    std::u16string result;
    while (!text.empty()) {
        char32_t c = 0;
        if (!next(text, c)) return {};
        append_utf16(result, c);
    }
    return result;
}

inline void append_utf8(std::string& result, char32_t scalar) {
    if (scalar < 0x80) {
        result.push_back(static_cast<char>(scalar));
        return;
    }
    const unsigned length = scalar < 0x800 ? 2 : scalar < 0x10000 ? 3 : 4;
    result.push_back(static_cast<char>((0xffU << (8 - length)) | (scalar >> (6 * (length - 1)))));
    for (unsigned shift = 6 * (length - 1); shift != 0;) {
        shift -= 6;
        result.push_back(static_cast<char>(0x80 | ((scalar >> shift) & 0x3f)));
    }
}

struct TextLength {
    std::size_t utf16_units{};
    bool nonblank{};
};

inline std::optional<TextLength> text_length(std::string_view text) {
    TextLength result;
    while (!text.empty()) {
        char32_t point = 0;
        if (!next(text, point, true)) return std::nullopt;
        result.utf16_units += point > 0xffff ? 2 : 1;
        result.nonblank |= !whitespace(point);
    }
    return result;
}

// UTF-8 text may carry a surrogate code unit as a three-byte sequence in memory.
inline std::optional<std::string> replace_utf16_surrogates(std::string_view text) {
    std::string result;
    result.reserve(text.size());
    while (!text.empty()) {
        const auto before = text;
        char32_t point = 0;
        if (!next(text, point, true)) return std::nullopt;
        if (point >= 0xd800 && point <= 0xdfff)
            result.append("\xef\xbf\xbd");
        else
            result.append(before.substr(0, before.size() - text.size()));
    }
    return result;
}

inline bool lower_hex(std::string_view text, std::size_t size) {
    if (text.size() != size) return false;
    return text.find_first_not_of("0123456789abcdef") == text.npos;
}

inline bool guid(std::string_view text, bool compact = false) {
    if (text.size() != (compact ? 32U : 36U)) return false;
    bool nonzero = false;
    for (std::size_t i = 0; i < text.size(); ++i) {
        if (!compact && (i == 8 || i == 13 || i == 18 || i == 23)) {
            if (text[i] != '-') return false;
        } else {
            if (!lower_hex(text.substr(i, 1), 1)) return false;
            nonzero |= text[i] != '0';
        }
    }
    return nonzero;
}

struct Writer {
    std::string bytes;

    template<typename T>
    void integer(T value) {
        auto bits = static_cast<std::make_unsigned_t<T>>(value);
        for (std::size_t i = sizeof(T); i > 0; --i)
            bytes.push_back(static_cast<char>((bits >> ((i - 1) * 8)) & 0xffU));
    }
    void text(std::string_view value) {
        integer(static_cast<std::int32_t>(value.size()));
        bytes.append(value);
    }
};

struct Reader {
    std::string_view bytes;

    template<typename T>
    bool integer(T& value) {
        if (bytes.size() < sizeof(T)) return false;
        std::make_unsigned_t<T> bits = 0;
        for (unsigned char byte : bytes.substr(0, sizeof(T)))
            bits = static_cast<std::make_unsigned_t<T>>((bits << 8) | byte);
        value = std::bit_cast<T>(bits);
        bytes.remove_prefix(sizeof(T));
        return true;
    }
    bool text(std::string& value, std::size_t maximum) {
        std::uint32_t size = 0;
        if (!integer(size) || size > maximum || size > bytes.size()) return false;
        auto field = bytes.substr(0, size);
        if (!utf8(field)) return false;
        value = field;
        bytes.remove_prefix(size);
        return true;
    }
};

inline bool can_write(std::string_view text) {
    return text.size() <= static_cast<std::size_t>(std::numeric_limits<std::int32_t>::max()) && utf8(text);
}

inline std::string hex(std::string_view bytes, bool upper = false) {
    const char* digits = upper ? "0123456789ABCDEF" : "0123456789abcdef";
    std::string result;
    result.reserve(bytes.size() * 2);
    for (unsigned char byte : bytes) {
        result.push_back(digits[byte >> 4]);
        result.push_back(digits[byte & 15]);
    }
    return result;
}

inline std::optional<std::string> sha256(std::string_view bytes, bool upper = false) {
    auto digest = common::sha256(bytes);
    if (!digest) return std::nullopt;
    return hex(*digest, upper);
}
}
