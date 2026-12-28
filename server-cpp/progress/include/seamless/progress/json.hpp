#pragma once
#include <seamless/common/http.hpp>
#include <boost/json.hpp>
#include <initializer_list>
#include <chrono>
#include <type_traits>
#include <utility>
#include <vector>

namespace seamless::progress {
std::optional<common::http::status> read_json_body(const common::HttpRequest& request, std::string& utf8);
bool unique_object_keys(std::string_view validated_json, bool ignore_case);
std::optional<boost::json::object> exact_object(std::string_view input, std::initializer_list<std::string_view> keys);
std::optional<std::int64_t> integer(const boost::json::value&, std::int64_t low, std::int64_t high);
common::HttpResponse json_reply(common::http::status status, const boost::json::value& object);

// The input buffer must outlive the tree. Members are kept in source order,
// including repeated names. String values and member names are decoded on use.
struct DtoValue {
    enum class Kind { null, boolean, number, string, array, object };
    Kind kind;
    std::string_view raw;
    std::string_view raw_key;
    std::vector<DtoValue> children;

    bool is_null() const { return kind == Kind::null; }
    bool is_object() const { return kind == Kind::object; }
    bool is_array() const { return kind == Kind::array; }
};

std::optional<DtoValue> parse_dto_json(std::string_view utf8);
bool dto_name(std::string_view actual, std::string_view expected, bool ignore_case = true);
enum class DtoExactProperties { match, mismatch, invalid_name };
DtoExactProperties dto_exact_properties(const DtoValue&, std::initializer_list<std::string_view> keys);
// Validates the original UTF-8 bytes when a route uses JsonElement.GetRawText().
bool dto_valid_raw_utf8(const DtoValue&);

namespace detail {
bool dto_property_name(std::string_view raw, std::optional<std::string>& output);
}

template<class Visitor>
bool bind_dto_object(const DtoValue& value, Visitor&& visit) {
    if (!value.is_object()) return false;
    for (const auto& member : value.children) {
        std::optional<std::string> key;
        if (!detail::dto_property_name(member.raw_key, key) || (key && !visit(*key, member))) return false;
    }
    return true;
}

template<class T, class Reader>
bool dto_nullable(const DtoValue& value, std::optional<T>& output, Reader&& read) {
    if (value.is_null()) {
        output.reset();
        return true;
    }
    T converted{};
    if (!read(value, converted)) return false;
    output = std::move(converted);
    return true;
}

template<class T, class Reader>
bool dto_array(const DtoValue& value, std::vector<T>& output, Reader&& read) {
    if (!value.is_array()) return false;
    std::vector<T> converted;
    converted.reserve(value.children.size());
    for (const auto& entry : value.children) {
        T item{};
        if (!read(entry, item)) return false;
        converted.push_back(std::move(item));
    }
    output = std::move(converted);
    return true;
}
bool dto_string(const DtoValue&, std::string& output); // DTO null clears output
bool dto_string(const DtoValue&, std::optional<std::string>& output);
bool dto_bool(const DtoValue&, bool& output);
bool dto_int64(const DtoValue&, std::int64_t& output, bool allow_quoted = true);
bool dto_uint64(const DtoValue&, std::uint64_t& output, bool allow_quoted = true);
bool dto_int32(const DtoValue&, std::int32_t& output, bool allow_quoted = true);

template<class Enum>
bool dto_enum(const DtoValue& value, Enum& output) {
    using Underlying = std::underlying_type_t<Enum>;
    std::conditional_t<std::is_signed_v<Underlying>, std::int64_t, std::uint64_t> number{};
    if constexpr (std::is_signed_v<Underlying>) {
        if (!dto_int64(value, number, false)) return false;
    } else if (!dto_uint64(value, number, false)) {
        return false;
    }
    if (!std::in_range<Underlying>(number)) return false;
    output = static_cast<Enum>(static_cast<Underlying>(number));
    return true;
}

bool dto_guid(const DtoValue&, std::string& lowercase_d);
enum class DtoDateType { date_time, date_time_offset };
enum class DtoDateKind { unspecified, utc, local, offset };
struct DtoDateTime {
    std::chrono::sys_seconds clock; // Calendar fields represented on the UTC timeline
    std::chrono::minutes offset;
    std::uint32_t fractional_ticks; // 100-nanosecond units after the whole second
    DtoDateKind kind;
};
bool dto_date_time(const DtoValue&, DtoDateType, DtoDateTime& output);

}

