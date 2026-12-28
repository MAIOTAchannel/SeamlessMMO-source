#include <seamless/gameshared/dotnet_text.hpp>
#include "wire.hpp"

#include <algorithm>
#include <functional>
#include <stdexcept>

namespace seamless::gameshared {
namespace {

struct CaseRange {
    char32_t start, end;
    int step, delta;
};
#include "ordinal_case_ranges.inc"

char32_t fold_scalar(char32_t point) {
    if (point >= 'A' && point <= 'Z') return point - 'A' + 'a';
    if (point < 0x80) return point;
    const auto range = std::ranges::lower_bound(ordinal_case_ranges, point, {}, &CaseRange::end);
    if (range != std::end(ordinal_case_ranges) && point >= range->start &&
        (point - range->start) % static_cast<unsigned>(range->step) == 0)
        return static_cast<char32_t>(static_cast<std::int32_t>(point) + range->delta);
    return point;
}

char32_t next_unit_or_scalar(std::string_view& text) {
    char32_t point = 0;
    if (!wire::next(text, point, true)) throw std::invalid_argument("Malformed UTF-8 text");
    return point;
}

constexpr bool is_high_surrogate(char32_t unit) { return unit >= 0xd800 && unit <= 0xdbff; }
constexpr bool is_low_surrogate(char32_t unit) { return unit >= 0xdc00 && unit <= 0xdfff; }

constexpr char32_t join_surrogates(char32_t high, char32_t low) {
    return 0x10000 + ((high - 0xd800) << 10) + (low - 0xdc00);
}

char32_t next_character(std::string_view& text) {
    const auto first = next_unit_or_scalar(text);
    if (!is_high_surrogate(first) || text.empty()) return first;
    auto remaining = text;
    char32_t second = 0;
    if (!wire::next(remaining, second, true) || !is_low_surrogate(second)) return first;
    text = remaining;
    return join_surrogates(first, second);
}

std::u16string to_utf16(std::string_view text) {
    std::u16string result;
    while (!text.empty()) wire::append_utf16(result, next_unit_or_scalar(text));
    return result;
}

std::string from_utf16(std::u16string_view units) {
    std::string text;
    text.reserve(units.size());
    while (!units.empty()) {
        char32_t point = units.front();
        units.remove_prefix(1);
        if (is_high_surrogate(point) && !units.empty() && is_low_surrogate(units.front())) {
            point = join_surrogates(point, units.front());
            units.remove_prefix(1);
        }
        wire::append_utf8(text, point);
    }
    return text;
}

char32_t ignore_case_order(char32_t point) {
    // ICU's ordinal ignore-case compares uppercase values. A valid UTF-16
    // pair sorts after every single code unit, including isolated surrogates.
    const auto folded = fold_scalar(point);
    return folded >= 'a' && folded <= 'z' ? folded - 'a' + 'A' : folded;
}

struct TextExtent {
    std::size_t first_nonblank;
    std::size_t after_last_nonblank;
};

TextExtent text_extent(std::string_view text) {
    TextExtent result{text.size(), 0};
    const auto length = text.size();
    while (!text.empty()) {
        const auto start = length - text.size();
        if (!is_dotnet_whitespace(next_unit_or_scalar(text))) {
            if (result.after_last_nonblank == 0) result.first_nonblank = start;
            result.after_last_nonblank = length - text.size();
        }
    }
    return result;
}

} // namespace

std::string fold_ordinal(std::string_view text) {
    std::string result;
    result.reserve(text.size());
    while (!text.empty()) wire::append_utf8(result, fold_scalar(next_character(text)));
    return result;
}

bool equals_ordinal_ignore_case(std::string_view left, std::string_view right) {
    return compare_ordinal_ignore_case(left, right) == 0;
}

std::size_t hash_ordinal_ignore_case(std::string_view text) {
    return std::hash<std::string>{}(fold_ordinal(text));
}

int compare_ordinal_ignore_case(std::string_view left, std::string_view right) {
    int order = 0;
    while (order == 0 && !left.empty() && !right.empty()) {
        const auto lhs = ignore_case_order(next_character(left));
        const auto rhs = ignore_case_order(next_character(right));
        order = (lhs > rhs) - (lhs < rhs);
    }
    if (order == 0) order = static_cast<int>(!left.empty()) - static_cast<int>(!right.empty());
    // Validate the rest of both strings even if their order has been decided.
    while (!left.empty()) next_unit_or_scalar(left);
    while (!right.empty()) next_unit_or_scalar(right);
    return order;
}

int compare_ordinal(std::string_view left, std::string_view right) {
    const auto order = to_utf16(left).compare(to_utf16(right));
    return (order > 0) - (order < 0);
}

bool is_null_or_whitespace(std::string_view text) {
    return text_extent(text).after_last_nonblank == 0;
}

std::string_view trim(std::string_view text) {
    const auto [first, last] = text_extent(text);
    return text.substr(first, last == 0 ? 0 : last - first);
}

std::string_view trim_start(std::string_view text) {
    return text.substr(text_extent(text).first_nonblank);
}

std::string_view trim_end(std::string_view text) {
    return text.substr(0, text_extent(text).after_last_nonblank);
}

std::size_t utf16_length(std::string_view text) {
    const auto length = wire::text_length(text);
    if (!length) throw std::invalid_argument("Malformed UTF-8 text");
    return length->utf16_units;
}

std::string utf16_prefix(std::string_view text, std::size_t max_code_units) {
    const auto units = to_utf16(text);
    return from_utf16(std::u16string_view(units).substr(0, max_code_units));
}

std::string utf16_substring(std::string_view text, std::size_t start, std::size_t length) {
    const auto units = to_utf16(text);
    if (start > units.size() || length > units.size() - start)
        throw std::out_of_range("UTF-16 substring range exceeds the input");
    return from_utf16(std::u16string_view(units).substr(start, length));
}

} // namespace seamless::gameshared
