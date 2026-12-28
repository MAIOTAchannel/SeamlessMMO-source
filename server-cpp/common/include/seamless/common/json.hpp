#pragma once
#include <boost/json.hpp>
#include <initializer_list>
#include <optional>
#include <string_view>
#include <utility>

namespace seamless::common {
inline const boost::json::value* required_key(const boost::json::object& object, std::string_view key,
                                               boost::json::kind kind) {
    const auto* value = object.if_contains(key);
    return value && value->kind() == kind ? value : nullptr;
}
inline bool exact_keys(const boost::json::object& object, std::initializer_list<std::string_view> keys) {
    if (object.size() != keys.size()) return false;
    for (auto i = keys.begin(); i != keys.end(); ++i) {
        if (!object.contains(*i)) return false;
        for (auto j = keys.begin(); j != i; ++j) if (*i == *j) return false;
    }
    return true;
}
template <class T>
std::optional<T> json_integer(const boost::json::value& value, T minimum, T maximum) {
    const auto checked = [&](auto number) -> std::optional<T> {
        if (std::cmp_less(number, minimum) || std::cmp_greater(number, maximum)) return std::nullopt;
        return static_cast<T>(number);
    };
    if (value.is_int64()) return checked(value.as_int64());
    if (value.is_uint64()) return checked(value.as_uint64());
    return std::nullopt;
}
inline std::optional<double> json_number(const boost::json::value& value, double minimum, double maximum) {
    boost::system::error_code error;
    const auto number = value.to_number<double>(error);
    if (error || !(number >= minimum && number <= maximum)) return std::nullopt;
    return number;
}
}
