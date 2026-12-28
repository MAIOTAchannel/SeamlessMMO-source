#include <seamless/progress/aspnet_json.hpp>
#include <boost/json.hpp>

#include <algorithm>
#include <array>
#include <charconv>
#include <cmath>
#include <stdexcept>

namespace seamless::progress {
namespace {
struct CodePointRange {
    unsigned first;
    unsigned last;
};

// Generated from .NET 10 JavaScriptEncoder.UnsafeRelaxedJsonEscaping.WillEncode
// for every valid BMP scalar. The writer escapes supplementary scalars separately.
constexpr CodePointRange escaped_bmp[] = {
#include "aspnet_json_escaped_bmp.inc"
};

bool escape_bmp(unsigned scalar) {
    auto range = std::ranges::lower_bound(escaped_bmp, scalar, {}, &CodePointRange::last);
    return range != std::end(escaped_bmp) && range->first <= scalar;
}

void unicode_escape(std::string& out, unsigned unit) {
    constexpr char hex[] = "0123456789ABCDEF";
    out += "\\u";
    for (unsigned shift : {12U, 8U, 4U, 0U}) out += hex[(unit >> shift) & 0xfU];
}

unsigned read_scalar(std::string_view text, std::size_t& offset) {
    auto lead = static_cast<unsigned char>(text[offset++]);
    if (lead < 0x80) return lead;
    if (lead < 0xc2 || lead > 0xf4) throw std::invalid_argument("Invalid UTF-8");
    const unsigned extra = lead < 0xe0 ? 1U : lead < 0xf0 ? 2U : 3U;
    unsigned scalar = lead & (0x7fU >> (extra + 1));
    if (extra > text.size() - offset) throw std::invalid_argument("Invalid UTF-8");
    for (unsigned i = 0; i < extra; ++i) {
        auto byte = static_cast<unsigned char>(text[offset++]);
        if ((byte & 0xc0U) != 0x80U) throw std::invalid_argument("Invalid UTF-8");
        scalar = (scalar << 6) | (byte & 0x3fU);
    }
    if ((extra == 2 && scalar < 0x800) || (extra == 3 && scalar < 0x10000) ||
        (scalar >= 0xd800 && scalar <= 0xdfff) || scalar > 0x10ffff)
        throw std::invalid_argument("Invalid UTF-8");
    return scalar;
}

void append_string(std::string& out, std::string_view text) {
    out += '"';
    for (std::size_t offset = 0; offset < text.size();) {
        const auto start = offset;
        auto scalar = read_scalar(text, offset);
        if (scalar > 0xffff) {
            scalar -= 0x10000;
            unicode_escape(out, 0xd800 + (scalar >> 10));
            unicode_escape(out, 0xdc00 + (scalar & 0x3ffU));
        } else {
            switch (scalar) {
                case '"': out += "\\\""; break;
                case '\\': out += "\\\\"; break;
                case '\b': out += "\\b"; break;
                case '\f': out += "\\f"; break;
                case '\n': out += "\\n"; break;
                case '\r': out += "\\r"; break;
                case '\t': out += "\\t"; break;
                default:
                    if (escape_bmp(scalar)) unicode_escape(out, scalar);
                    else out.append(text.substr(start, offset - start));
                    break;
            }
        }
    }
    out += '"';
}

void append_double(std::string& out, double number) {
    if (!std::isfinite(number)) throw std::invalid_argument("Non-finite JSON number");
    std::array<char, 64> text{};
    const auto converted = std::to_chars(text.data(), text.data() + text.size(), number, std::chars_format::scientific);
    if (converted.ec != std::errc{}) throw std::runtime_error("Cannot format JSON number");
    std::string_view repr(text.data(), static_cast<std::size_t>(converted.ptr - text.data()));
    const auto exponent_mark = repr.find('e');
    auto mantissa = repr.substr(0, exponent_mark);
    auto exponent_text = repr.substr(exponent_mark + 1);
    int exponent{};
    const char* first = exponent_text.data() + (exponent_text.front() == '+' ? 1 : 0);
    const char* last = exponent_text.data() + exponent_text.size();
    const auto parsed = std::from_chars(first, last, exponent);
    if (parsed.ec != std::errc{} || parsed.ptr != last) throw std::runtime_error("Cannot format JSON exponent");
    // System.Text.Json writes a double in general format with shortest round-trip digits.
    if (exponent < -4 || exponent >= 17) {
        out.append(mantissa);
        out += 'E';
        out.append(exponent_text);
        return;
    }
    if (mantissa.front() == '-') {
        out += '-';
        mantissa.remove_prefix(1);
    }
    std::string digits(mantissa);
    std::erase(digits, '.');
    if (exponent < 0) {
        out += "0.";
        out.append(static_cast<std::size_t>(-1 - exponent), '0');
        out += digits;
    } else {
        auto whole = static_cast<std::size_t>(exponent + 1);
        out.append(digits, 0, whole);
        if (whole > digits.size()) out.append(whole - digits.size(), '0');
        else if (whole < digits.size()) {
            out += '.';
            out.append(digits, whole);
        }
    }
}

void append_value(std::string& out, const boost::json::value& value) {
    switch (value.kind()) {
        case boost::json::kind::null: out += "null"; break;
        case boost::json::kind::bool_: out += value.as_bool() ? "true" : "false"; break;
        case boost::json::kind::int64: out += std::to_string(value.as_int64()); break;
        case boost::json::kind::uint64: out += std::to_string(value.as_uint64()); break;
        case boost::json::kind::double_: append_double(out, value.as_double()); break;
        case boost::json::kind::string: append_string(out, value.as_string()); break;
        case boost::json::kind::array: {
            out += '[';
            bool first = true;
            for (const auto& item : value.as_array()) {
                if (!first) out += ',';
                first = false;
                append_value(out, item);
            }
            out += ']';
            break;
        }
        case boost::json::kind::object: {
            out += '{';
            bool first = true;
            for (const auto& item : value.as_object()) {
                if (!first) out += ',';
                first = false;
                append_string(out, item.key());
                out += ':';
                append_value(out, item.value());
            }
            out += '}';
            break;
        }
    }
}
}

common::HttpResponse aspnet_json_reply(common::http::status status, const boost::json::value& value) {
    std::string body;
    append_value(body, value);
    auto reply = common::response(status, std::move(body), "application/json; charset=utf-8");
    reply.erase(common::http::field::content_length);
    reply.chunked(true);
    return reply;
}

}
