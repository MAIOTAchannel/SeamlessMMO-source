#pragma once
#include "stores.hpp"
#include <boost/locale/encoding_utf.hpp>
#include <seamless/common/crypto.hpp>
namespace seamless::gateway::store_detail {
inline bool whitespace(char16_t c) {
    return (c >= 9 && c <= 13) || c == 32 || c == 0x85 || c == 0xa0 || c == 0x1680 || (c >= 0x2000 && c <= 0x200a) ||
           c == 0x2028 || c == 0x2029 || c == 0x202f || c == 0x205f || c == 0x3000;
}
inline bool canonical(std::string_view value, std::size_t limit, bool required) {
    if (value.empty())
        return !required;
    auto utf =
        boost::locale::conv::utf_to_utf<char16_t>(value.data(), value.data() + value.size(), boost::locale::conv::stop);
    return utf.size() <= limit && !whitespace(utf.front()) && !whitespace(utf.back()) &&
           std::ranges::none_of(utf, [](char16_t c) { return c < 32 || (c >= 127 && c <= 159); });
}
inline void validate_issue(std::string_view user, std::string_view guild, std::string_view from) {
    for (auto s : {user, guild, from})
        if (!canonical(s, 160, true))
            throw std::invalid_argument("Invalid guild invite identifier");
}
inline void validate_claim(std::string_view user, std::string_view guild, std::string_view from, std::int64_t revision,
                           std::string_view auth, std::string_view operation) {
    validate_issue(user, guild, from);
    if (revision <= 0)
        throw std::out_of_range("Invalid guild invite revision");
    for (auto s : {auth, operation})
        if (!common::is_guid_d(s) || s.find_first_of("ABCDEF") != s.npos || s == "00000000-0000-0000-0000-000000000000")
            throw std::invalid_argument("Invalid guild invite operation identity");
}
} // namespace seamless::gateway::store_detail
