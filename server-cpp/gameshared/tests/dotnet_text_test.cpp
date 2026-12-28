#include <seamless/gameshared/dotnet_text.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/netpacket/net_data.hpp>
#include <boost/json.hpp>
#include <gtest/gtest.h>

#include "../src/wire.hpp"
#include <charconv>
#include <fstream>
#include <limits>
#include <stdexcept>
#include <vector>

namespace seamless::gameshared {
namespace {
namespace json = boost::json;

const json::object& vectors() {
    static const auto data = [] {
        std::ifstream file(GAMESHARED_DOTNET_TEXT_JSON, std::ios::binary);
        return json::parse(std::string(std::istreambuf_iterator<char>(file), {})).as_object();
    }();
    return data;
}

std::string_view string_value(const json::value& value) { return value.as_string(); }

std::string hex_bytes(std::span<const std::uint8_t> bytes) {
    constexpr std::string_view digits = "0123456789ABCDEF";
    std::string hex;
    for (const auto byte : bytes) {
        hex.push_back(digits[byte >> 4]);
        hex.push_back(digits[byte & 0xf]);
    }
    return hex;
}

std::string from_hex_units(std::string_view hex, bool join_pairs = true) {
    std::vector<char32_t> units;
    while (!hex.empty()) {
        if (hex.size() < 4) throw std::invalid_argument("Invalid test vector");
        unsigned int unit = 0;
        const auto end = hex.data() + 4;
        if (std::from_chars(hex.data(), end, unit, 16).ptr != end)
            throw std::invalid_argument("Invalid test vector");
        units.push_back(unit);
        hex.remove_prefix(4);
    }
    std::string text;
    for (std::size_t i = 0; i < units.size(); ++i) {
        auto point = units[i];
        if (join_pairs && point >= 0xd800 && point <= 0xdbff && i + 1 < units.size() &&
            units[i + 1] >= 0xdc00 && units[i + 1] <= 0xdfff) {
            point = 0x10000 + ((point - 0xd800) << 10) + (units[++i] - 0xdc00);
        }
        wire::append_utf8(text, point);
    }
    return text;
}

TEST(DotnetText, ComparisonsAndHashEquivalence) {
    const auto& cases = vectors().at("Comparisons").as_array();
    std::vector<std::string> strings;
    for (const auto& value : cases)
        strings.push_back(from_hex_units(string_value(value.as_object().at("Input"))));

    for (std::size_t i = 0; i < cases.size(); ++i) {
        const auto& row = cases[i].as_object();
        SCOPED_TRACE(string_value(row.at("Input")));
        EXPECT_EQ(from_hex_units(string_value(row.at("Fold"))), fold_ordinal(strings[i]));
        const auto unjoined = from_hex_units(string_value(row.at("Input")), false);
        EXPECT_EQ(fold_ordinal(strings[i]), fold_ordinal(unjoined));
        EXPECT_EQ(0, compare_ordinal(strings[i], unjoined));
        EXPECT_TRUE(equals_ordinal_ignore_case(strings[i], unjoined));
        EXPECT_EQ(hash_ordinal_ignore_case(strings[i]), hash_ordinal_ignore_case(unjoined));

        const auto ordinal = string_value(row.at("Ordinal"));
        const auto ignore_case = string_value(row.at("IgnoreCase"));
        const auto equals = string_value(row.at("Equals"));
        ASSERT_EQ(ordinal.size(), cases.size());
        ASSERT_EQ(ignore_case.size(), cases.size());
        ASSERT_EQ(equals.size(), cases.size());
        for (std::size_t j = 0; j < cases.size(); ++j) {
            SCOPED_TRACE(string_value(cases[j].as_object().at("Input")));
            EXPECT_EQ(ordinal[j] - '1', compare_ordinal(strings[i], strings[j]));
            EXPECT_EQ(ignore_case[j] - '1', compare_ordinal_ignore_case(strings[i], strings[j]));
            EXPECT_EQ(equals[j] == '1', equals_ordinal_ignore_case(strings[i], strings[j]));
            if (equals[j] == '1') {
                EXPECT_EQ(hash_ordinal_ignore_case(strings[i]), hash_ordinal_ignore_case(strings[j]));
            }
        }
    }
}

TEST(DotnetText, UnicodeFoldAndWhitespace) {
    std::vector<char32_t> whitespace;
    std::string folds;
    folds.reserve(0x110000 * 4);
    for (char32_t point = 0; point <= 0x10ffff; ++point) {
        if (is_dotnet_whitespace(point)) whitespace.push_back(point);
        std::string input;
        wire::append_utf8(input, point);
        const auto folded = fold_ordinal(input);
        auto remaining = std::string_view(folded);
        char32_t mapped = 0;
        ASSERT_TRUE(!remaining.empty() && wire::next(remaining, mapped, true) && remaining.empty())
            << static_cast<unsigned int>(point);
        for (unsigned int shift = 0; shift < 32; shift += 8)
            folds.push_back(static_cast<char>((mapped >> shift) & 0xffU));
    }
    std::vector<char32_t> expected;
    for (const auto& value : vectors().at("Whitespace").as_array())
        expected.push_back(static_cast<char32_t>(value.as_int64()));
    EXPECT_EQ(expected, whitespace);
    const auto digest = common::sha256(folds);
    ASSERT_TRUE(digest);
    constexpr std::string_view digits = "0123456789ABCDEF";
    std::string hex;
    for (const auto byte : *digest) {
        const auto value = static_cast<unsigned char>(byte);
        hex.push_back(digits[value >> 4]);
        hex.push_back(digits[value & 0xf]);
    }
    EXPECT_EQ(string_value(vectors().at("FoldDigest")), hex);
}

TEST(DotnetText, WhitespaceTrimAndUtf16Length) {
    EXPECT_EQ(vectors().at("NullIsBlank").as_bool(), is_null_or_whitespace({}));
    for (const auto& value : vectors().at("Trims").as_array()) {
        const auto& row = value.as_object();
        const auto units = string_value(row.at("Input"));
        SCOPED_TRACE(units);
        const auto input = from_hex_units(units);
        EXPECT_EQ(row.at("Length").to_number<std::size_t>(), utf16_length(input));
        EXPECT_EQ(row.at("Length").to_number<std::size_t>(), utf16_length(from_hex_units(units, false)));
        EXPECT_EQ(row.at("Blank").as_bool(), is_null_or_whitespace(input));
        EXPECT_EQ(from_hex_units(string_value(row.at("Trim"))), trim(input));
        EXPECT_EQ(from_hex_units(string_value(row.at("Start"))), trim_start(input));
        EXPECT_EQ(from_hex_units(string_value(row.at("End"))), trim_end(input));
    }
}

void expect_netpacket(std::string_view input, std::size_t max, const json::object& expected) {
    netpacket::NetDataWriter writer;
    if (!expected.at("Error").is_null()) {
        EXPECT_EQ(string_value(expected.at("Error")), "EncoderFallbackException");
    }
    EXPECT_EQ(writer.put(input, max), expected.at("Error").is_null());
    EXPECT_EQ(hex_bytes(writer.bytes()), string_value(expected.at("Bytes")));
}

void expect_serialized_slice(std::string_view actual, const json::object& expected) {
    EXPECT_EQ(actual, from_hex_units(string_value(expected.at("Units"))));
    expect_netpacket(actual, 0, expected.at("NetPacket").as_object());

    const auto redis = string_value(expected.at("Redis"));
    const auto http = std::span(reinterpret_cast<const std::uint8_t*>(redis.data()), redis.size());
    EXPECT_EQ(string_value(expected.at("Http")), hex_bytes(http));
    const auto decoded = json::parse(redis).as_object();
    const auto replaced = wire::replace_utf16_surrogates(actual);
    ASSERT_TRUE(replaced);
    EXPECT_EQ(string_value(decoded.at("Text")), *replaced);
    EXPECT_EQ(from_hex_units(string_value(expected.at("Decoded"))), *replaced);
    const auto cpp_payload = json::serialize(json::object{{"Text", *replaced}});
    EXPECT_EQ(json::parse(cpp_payload), decoded);
}

TEST(DotnetText, Utf16SlicingAndSerialization) {
    const auto& rows = vectors().at("Slices").as_array();
    for (std::size_t i = 0; i < rows.size(); ++i) {
        SCOPED_TRACE(i);
        const auto& row = rows[i].as_object();
        const auto units = string_value(row.at("Input"));
        const auto input = from_hex_units(units);
        const auto unjoined = from_hex_units(units, false);
        const auto max = row.at("Max").to_number<std::size_t>();
        const auto start = row.at("Start").to_number<std::size_t>();
        const auto length = row.at("Length").to_number<std::size_t>();
        const auto prefix = utf16_prefix(input, max);
        expect_serialized_slice(prefix, row.at("Prefix").as_object());
        EXPECT_EQ(utf16_prefix(unjoined, max), prefix);
        if (row.at("Error").is_null()) {
            const auto substring = utf16_substring(input, start, length);
            expect_serialized_slice(substring, row.at("Substring").as_object());
            EXPECT_EQ(utf16_substring(unjoined, start, length), substring);
        } else {
            EXPECT_EQ(string_value(row.at("Error")), "ArgumentOutOfRangeException");
            EXPECT_THROW(utf16_substring(input, start, length), std::out_of_range);
        }
        expect_netpacket(input, max, row.at("CappedNetPacket").as_object());
    }
    constexpr auto max = std::numeric_limits<std::size_t>::max();
    EXPECT_EQ(utf16_prefix("a", max), "a");
    EXPECT_THROW(utf16_substring("a", max, 1), std::out_of_range);
    EXPECT_THROW(utf16_substring("aa", 1, max), std::out_of_range);
}

TEST(DotnetText, InvalidUtf8IsRejected) {
    for (const auto& value : vectors().at("InvalidUtf8").as_array()) {
        const auto hex = string_value(value);
        SCOPED_TRACE(hex);
        std::string invalid;
        for (std::size_t i = 0; i < hex.size(); i += 2) {
            unsigned int byte = 0;
            const char* start = hex.data() + i;
            ASSERT_EQ(start + 2, std::from_chars(start, start + 2, byte, 16).ptr);
            invalid.push_back(static_cast<char>(byte));
        }
        EXPECT_THROW(fold_ordinal(invalid), std::invalid_argument);
        EXPECT_THROW(equals_ordinal_ignore_case(invalid, invalid), std::invalid_argument);
        EXPECT_THROW(hash_ordinal_ignore_case(invalid), std::invalid_argument);
        EXPECT_THROW(compare_ordinal_ignore_case("X", invalid), std::invalid_argument);
        EXPECT_THROW(compare_ordinal_ignore_case(invalid, ""), std::invalid_argument);
        EXPECT_THROW(compare_ordinal(invalid, "X"), std::invalid_argument);
        EXPECT_THROW(is_null_or_whitespace(invalid), std::invalid_argument);
        EXPECT_THROW(trim(invalid), std::invalid_argument);
        EXPECT_THROW(trim_start(invalid), std::invalid_argument);
        EXPECT_THROW(trim_end(invalid), std::invalid_argument);
        EXPECT_THROW(utf16_length(invalid), std::invalid_argument);
        EXPECT_THROW(utf16_prefix(invalid, 0), std::invalid_argument);
        EXPECT_THROW(utf16_substring(invalid, 0, 0), std::invalid_argument);
    }
}

} // namespace
} // namespace seamless::gameshared
