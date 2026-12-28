#include <seamless/progress/json.hpp>
#include <gtest/gtest.h>
#include <charconv>
#include <fstream>
#include <iomanip>
#include <iterator>
#include <sstream>

namespace seamless::progress {
namespace {
enum class Selection : std::uint8_t {};

template<class T, class Read>
bool nullable(const DtoValue& value, boost::json::value& output, Read read) {
    std::optional<T> converted;
    if (!dto_nullable(value, converted, read)) return false;
    if (converted) output = std::move(*converted);
    else output = nullptr;
    return true;
}

template<class Read>
bool array(const DtoValue& value, boost::json::value& output, Read read) {
    return nullable<boost::json::array>(value, output, [&](const DtoValue& input, boost::json::array& result) {
        std::vector<boost::json::value> items;
        if (!dto_array(input, items, read)) return false;
        result = boost::json::array(std::make_move_iterator(items.begin()), std::make_move_iterator(items.end()));
        return true;
    });
}
bool child(const DtoValue& value, boost::json::value& output) {
    return nullable<boost::json::object>(value, output, [](const DtoValue& input, boost::json::object& result) {
        result = {{"Code", 7}, {"Label", "default"}};
        return bind_dto_object(input, [&](std::string_view key, const DtoValue& member) {
            if (dto_name(key, "Code")) return nullable<std::int32_t>(member, result["Code"],
                [](const DtoValue& item, std::int32_t& n) { return dto_int32(item, n); }) && !member.is_null();
            if (dto_name(key, "Label")) return nullable<std::string>(member, result["Label"],
                [](const DtoValue& item, std::string& text) { return dto_string(item, text); });
            return true;
        });
    });
}

std::string date_text(const DtoDateTime& value) {
    using namespace std::chrono;
    const auto day_start = floor<days>(value.clock);
    const year_month_day date(day_start);
    const hh_mm_ss time(value.clock - day_start);
    std::ostringstream out;
    out << std::setfill('0') << std::setw(4) << int(date.year()) << '-'
        << std::setw(2) << unsigned(date.month()) << '-' << std::setw(2) << unsigned(date.day()) << 'T'
        << std::setw(2) << time.hours().count() << ':' << std::setw(2) << time.minutes().count() << ':'
        << std::setw(2) << time.seconds().count();
    if (value.fractional_ticks != 0) {
        auto fraction = std::to_string(value.fractional_ticks + 10000000).substr(1);
        fraction.erase(fraction.find_last_not_of('0') + 1);
        out << '.' << fraction;
    }
    if (value.kind == DtoDateKind::utc) out << 'Z';
    if (value.kind == DtoDateKind::offset || value.kind == DtoDateKind::local) {
        const auto offset = value.offset.count();
        const auto magnitude = offset < 0 ? -offset : offset;
        out << (offset < 0 ? '-' : '+') << std::setw(2) << magnitude / 60 << ':' << std::setw(2) << magnitude % 60;
    }
    return out.str();
}

bool bind_contract(const DtoValue& root, bool strict, boost::json::object& result) {
    return bind_dto_object(root, [&](std::string_view key, const DtoValue& member) {
        auto is = [&](std::string_view name) { return dto_name(key, name, !strict); };
        if (is("Int") || is("Maybe")) {
            const bool maybe = is("Maybe");
            return (maybe || !member.is_null()) && nullable<std::int32_t>(member, result[maybe ? "Maybe" : "Int"],
                [&](const DtoValue& value, std::int32_t& number) { return dto_int32(value, number, !strict); });
        }
        if (is("Long")) return !member.is_null() && nullable<std::int64_t>(member, result["Long"],
            [&](const DtoValue& value, std::int64_t& number) { return dto_int64(value, number, !strict); });
        if (is("Unsigned")) return !member.is_null() && nullable<std::uint64_t>(member, result["Unsigned"],
            [&](const DtoValue& value, std::uint64_t& number) { return dto_uint64(value, number, !strict); });
        if (is("Flag")) return !member.is_null() && nullable<bool>(member, result["Flag"], dto_bool);
        if (is("Text") || is("GatewayInstance") || is("Key"))
            return nullable<std::string>(member, result[is("Text") ? "Text" : is("Key") ? "Key" : "GatewayInstance"],
                [](const DtoValue& value, std::string& text) { return dto_string(value, text); });
        if (is("Child")) return child(member, result["Child"]);
        if (is("Children")) return array(member, result["Children"], child);
        if (is("Numbers")) return array(member, result["Numbers"], [](const DtoValue& item, boost::json::value& output) {
            std::int32_t number{};
            if (!dto_int32(item, number)) return false;
            output = number;
            return true;
        });
        if (is("Choice")) {
            Selection choice{};
            if (!dto_enum(member, choice)) return false;
            result["Choice"] = static_cast<std::uint8_t>(choice);
            return true;
        }
        if (is("Id")) return !member.is_null() && nullable<std::string>(member, result["Id"], dto_guid);
        if (is("When") || is("Date")) {
            DtoDateTime date{};
            const bool with_offset = is("When");
            if (!dto_date_time(member, with_offset ? DtoDateType::date_time_offset : DtoDateType::date_time, date))
                return false;
            result[with_offset ? "When" : "Date"] = date_text(date);
        }
        return true;
    });
}

common::HttpResponse evaluate(std::string_view path, std::string_view input) {
    using common::http::status;
    const bool strict = path == "/strict";
    boost::json::object result{
        {"Int", 0}, {"Long", 0}, {"Unsigned", 0}, {"Flag", false}, {"Maybe", nullptr}, {"Text", nullptr},
        {"Child", nullptr}, {"Numbers", nullptr}, {"Children", nullptr}, {"Choice", 0},
        {"Id", "00000000-0000-0000-0000-000000000000"}, {"When", "0001-01-01T00:00:00+00:00"},
        {"Date", "0001-01-01T00:00:00"}, {"GatewayInstance", nullptr}, {"Key", nullptr}
    };
    const auto root = parse_dto_json(input);
    const auto exact = strict && root ? dto_exact_properties(*root, {"Int"}) : DtoExactProperties::match;
    if (exact == DtoExactProperties::invalid_name ||
        (strict && root && exact == DtoExactProperties::match && !dto_valid_raw_utf8(*root)))
        return common::response(status::internal_server_error);
    if (root && exact == DtoExactProperties::match && bind_contract(*root, strict, result))
        return json_reply(status::ok, result);
    if (strict) return json_reply(status::ok, boost::json::object{{"Outcome", "InvalidInput"}});
    return common::response(status::bad_request);
}

TEST(ProgressDtoBinding, MatchesAspNetReferenceVectors) {
    std::ifstream stream(PROGRESS_BINDING_VECTORS);
    ASSERT_TRUE(stream);
    const auto vectors = boost::json::parse(std::string(std::istreambuf_iterator<char>(stream), {}));
    ASSERT_FALSE(vectors.as_array().empty());
    for (const auto& item : vectors.as_array()) {
        const auto& vector = item.as_object();
        SCOPED_TRACE(vector.at("name").as_string());
        const std::string_view hex = vector.at("bodyHex").as_string();
        std::string input;
        for (std::size_t index = 0; index < hex.size(); index += 2) {
            unsigned char byte{};
            const auto end = hex.data() + index + 2;
            const auto conversion = std::from_chars(hex.data() + index, end, byte, 16);
            ASSERT_EQ(conversion.ec, std::errc{});
            ASSERT_EQ(conversion.ptr, end);
            input.push_back(static_cast<char>(byte));
        }
        const auto response = evaluate(vector.at("path").as_string(), input);
        EXPECT_EQ(response.result_int(), vector.at("status").as_int64());
        const auto& expected = vector.at("body").as_string();
        if (expected.empty()) EXPECT_TRUE(response.body().empty());
        else if (!response.body().empty()) EXPECT_EQ(boost::json::parse(response.body()), boost::json::parse(expected));
        else ADD_FAILURE() << "missing DTO response body";
    }
}
}
}
