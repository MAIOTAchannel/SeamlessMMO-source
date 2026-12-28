#include <seamless/progress/json.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <algorithm>
#include <boost/locale/utf.hpp>
#include <charconv>
#include <ctime>
#include "../../common/src/dotnet_number.hpp"
#include <cmath>
#include <set>
#include <vector>

namespace seamless::progress {
namespace {
std::string_view trim_ows(std::string_view s) {
    auto first = s.find_first_not_of(" \t");
    if (first == s.npos) return {};
    return s.substr(first, s.find_last_not_of(" \t") - first + 1);
}
std::optional<std::string_view> json_charset(std::string_view parameters) {
    while (!parameters.empty()) {
        // Do not split semicolons inside a quoted parameter.
        bool quoted = false;
        std::size_t i = 0;
        for (; i < parameters.size(); ++i) {
            if (quoted && parameters[i] == '\\' && i + 1 < parameters.size()) ++i;
            else if (parameters[i] == '"') quoted = !quoted;
            else if (!quoted && parameters[i] == ';') break;
        }
        auto param = trim_ows(parameters.substr(0, i));
        auto eq = param.find('=');
        if (eq != param.npos && boost::beast::iequals(trim_ows(param.substr(0, eq)), "charset"))
            return trim_ows(param.substr(eq + 1));
        if (i == parameters.size()) break;
        parameters.remove_prefix(i + 1);
    }
    return {};
}
void append_utf8(std::string& out, std::uint32_t cp) {
    if (cp < 128) { out.push_back(static_cast<char>(cp)); return; }
    unsigned trailing = cp < 0x800 ? 1 : cp < 0x10000 ? 2 : 3;
    out.push_back(static_cast<char>((0xffU << (7 - trailing)) | (cp >> (6 * trailing))));
    while (trailing) out.push_back(static_cast<char>(0x80 | ((cp >> (6 * --trailing)) & 63)));
}
void transcode_unicode(std::string_view bytes, unsigned width, bool big_endian, std::string& out) {
    auto unit = [&](std::size_t at) {
        std::uint32_t value = 0;
        for (unsigned i = 0; i < width; ++i)
            value = (value << 8) | static_cast<unsigned char>(bytes[at + (big_endian ? i : width - 1 - i)]);
        return value;
    };
    std::size_t i = 0;
    while (i + width <= bytes.size()) {
        auto cp = unit(i);
        i += width;
        if (width == 2 && cp >= 0xd800 && cp <= 0xdbff && i + width <= bytes.size()) {
            auto low = unit(i);
            if (low >= 0xdc00 && low <= 0xdfff) {
                cp = 0x10000 + ((cp - 0xd800) << 10) + low - 0xdc00;
                i += width;
            }
        }
        append_utf8(out, (cp > 0x10ffff || (cp >= 0xd800 && cp <= 0xdfff)) ? 0xfffd : cp);
    }
    if (i != bytes.size()) append_utf8(out, 0xfffd);
}
}
std::optional<common::http::status> read_json_body(const common::HttpRequest& request, std::string& utf8) {
    using common::http::status;
    utf8.clear();
    std::string_view header = request[common::http::field::content_type];
    auto semi = header.find(';');
    auto media = trim_ows(header.substr(0, semi));
    if (header.empty() && request.body().empty()) return status::bad_request;
    if (!boost::beast::iequals(media, "application/json") &&
        !(media.size() >= 17 && boost::beast::iequals(media.substr(0, 12), "application/") &&
          boost::beast::iequals(media.substr(media.size() - 5), "+json")))
        return status::unsupported_media_type;
    if (request.body().empty() && !request.chunked()) return status::bad_request;
    std::string_view bytes = request.body();
    auto charset = json_charset(semi == header.npos ? std::string_view{} : header.substr(semi + 1)).value_or("utf-8");
    auto is = [&](std::initializer_list<std::string_view> names) {
        return std::any_of(names.begin(), names.end(), [&](auto name){ return boost::beast::iequals(charset, name); });
    };
    if (is({"utf-8", "unicode-1-1-utf-8", "unicode-2-0-utf-8", "x-unicode-1-1-utf-8", "x-unicode-2-0-utf-8"})) utf8.assign(bytes);
    else if (is({"utf-16", "utf-16le", "unicode", "ucs-2", "iso-10646-ucs-2"})) transcode_unicode(bytes, 2, false, utf8);
    else if (is({"utf-16be", "unicodefffe"})) transcode_unicode(bytes, 2, true, utf8);
    else if (is({"utf-32", "utf-32le"})) transcode_unicode(bytes, 4, false, utf8);
    else if (is({"utf-32be"})) transcode_unicode(bytes, 4, true, utf8);
    else if (is({"iso-8859-1", "latin1", "iso_8859-1", "iso_8859-1:1987", "iso-ir-100", "iso8859-1", "l1", "ibm819", "cp819", "csisolatin1"}))
        for (char ch : bytes) append_utf8(utf8, static_cast<unsigned char>(ch));
    else if (is({"us-ascii", "ascii", "iso-ir-6", "ansi_x3.4-1968", "ansi_x3.4-1986", "iso646-us", "iso_646.irv:1991", "us", "cp367", "csascii", "ibm367"}))
        for (char ch : bytes) utf8.push_back(static_cast<unsigned char>(ch) < 128 ? ch : '?');
    else return status::internal_server_error;
    if (utf8.starts_with("\xef\xbb\xbf")) utf8.erase(0, 3);
    return {};
}

bool unique_object_keys(std::string_view input, bool ignore_case) {
    std::vector<std::set<std::string>> objects;
    for(std::size_t i=0;i<input.size();++i) {
        if(input[i]=='{'){objects.emplace_back();continue;}
        if(input[i]=='}'){if(objects.empty())return false;objects.pop_back();continue;}
        if(input[i]!='"')continue;
        auto start=i++;
        for(;i<input.size() && input[i]!='"';++i)if(input[i]=='\\')++i;
        if(i>=input.size())return false;
        auto next=input.find_first_not_of(" \t\r\n",i+1);
        if(next==input.npos || input[next]!=':')continue;
        if(objects.empty())return false;
        auto parsed=boost::json::parse(input.substr(start,i-start+1));
        std::string key(parsed.as_string());
        if(ignore_case)for(auto& ch:key)if(ch>='A' && ch<='Z')ch=static_cast<char>(ch-'A'+'a');
        if(!objects.back().insert(std::move(key)).second)return false;
    }
    return objects.empty();
}
std::optional<boost::json::object> exact_object(std::string_view input, std::initializer_list<std::string_view> keys) {
    boost::system::error_code ec;
    auto value=boost::json::parse(input,ec);
    if(ec || !value.is_object()) return {};
    auto& obj=value.as_object();
    if(obj.size()!=keys.size()) return {};
    for(auto key:keys) if(!obj.contains(key)) return {};
    // Boost keeps the last value of repeated keys. Count top-level pairs in the validated source.
    unsigned depth=0;
    std::size_t count=0;
    bool quoted=false;
    for(std::size_t i=0;i<input.size();++i) {
        char c=input[i];
        if(quoted && c=='\\') {++i;continue;}
        if(c=='"') {quoted=!quoted;continue;}
        if(quoted) continue;
        if(c=='{' || c=='[') ++depth;
        if(c=='}' || c==']') --depth;
        if(depth==1 && c==':') ++count;
    }
    if(count!=keys.size()) return {};
    return std::move(obj);
}
std::optional<std::int64_t> integer(const boost::json::value& value,std::int64_t low,std::int64_t high) {
    if(!value.is_int64()) return {};
    auto n=value.as_int64();
    if(n<low || n>high) return {};
    return n;
}
namespace {
void serialize_value(std::string& out,const boost::json::value& value) {
    if(value.is_double()) {
        if(!std::isfinite(value.as_double())) throw std::invalid_argument("Nonfinite JSON number");
        out+=common::detail::dotnet_double(value.as_double());
    } else if(value.is_array()){
        out+='[';
        bool first=true;
        for(auto& v:value.as_array()){if(!first)out+=',';first=false;serialize_value(out,v);}
        out+=']';
    } else if(value.is_object()){
        out+='{';
        bool first=true;
        for(auto& p:value.as_object()){
            if(!first)out+=',';
            first=false;out+=boost::json::serialize(p.key());out+=':';serialize_value(out,p.value());
        }
        out+='}';
    } else out+=boost::json::serialize(value);
}
void escape_unit(std::string& output,unsigned unit) {
    constexpr char digits[]="0123456789ABCDEF";
    output+="\\u";
    for(int shift=12;shift>=0;shift-=4) output+=digits[(unit>>shift)&15];
}
}
common::HttpResponse json_reply(common::http::status status,const boost::json::value& object) {
    std::string text;
    serialize_value(text,object);
    std::string out;
    bool quoted=false;
    for(std::size_t i=0;i<text.size();++i) {
        unsigned char c=static_cast<unsigned char>(text[i]);
        if(quoted && c=='\\' && i+1<text.size()) {
            char escaped=text[++i];
            if(escaped=='"') escape_unit(out,34);
            else if(escaped=='u' && i+4<text.size()) {
                out+="\\u";
                for(int j=0;j<4;++j) out+=static_cast<char>(std::toupper(static_cast<unsigned char>(text[++i])));
            } else {out+='\\';out+=escaped;}
        } else if(c=='"') {quoted=!quoted;out+='"';}
        else if(quoted && (c=='<' || c=='>' || c=='&' || c=='\'' || c=='+' || c=='`' || c==127)) escape_unit(out,c);
        else if(c>=128) {
            unsigned extra=c<224?1U:c<240?2U:3U;
            if(i+extra>=text.size()) throw std::invalid_argument("Invalid UTF-8");
            unsigned cp=c & (0x7fU>>(extra+1));
            while(extra--) cp=(cp<<6)|(static_cast<unsigned char>(text[++i])&63U);
            if(cp>0xffff){cp-=0x10000;escape_unit(out,0xd800+(cp>>10));cp=0xdc00+(cp&1023);}
            escape_unit(out,cp);
        } else out+=static_cast<char>(c);
    }
    auto reply=common::response(status,std::move(out),"application/json; charset=utf-8");
    reply.erase(common::http::field::content_length);
    reply.chunked(true);
    return reply;
}

namespace {
using Kind = DtoValue::Kind;

std::optional<std::string> dto_decode_string(std::string_view raw, bool allow_invalid_utf8 = false);

bool ascii_digit(char c) { return c >= '0' && c <= '9'; }
bool hex_digit(char c) {
    return ascii_digit(c) || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}
char ascii_lower(char c) { return c >= 'A' && c <= 'Z' ? static_cast<char>(c + ('a' - 'A')) : c; }

class DtoParser {
public:
    explicit DtoParser(std::string_view input) : remaining_(input) {}

    std::optional<DtoValue> parse() {
        auto root = value(0);
        whitespace();
        if (!remaining_.empty()) return std::nullopt;
        return root;
    }

private:
    void whitespace() {
        while (!remaining_.empty() && std::string_view(" \t\r\n").find(remaining_.front()) != std::string_view::npos)
            remaining_.remove_prefix(1);
    }

    bool take(std::string_view token) {
        if (!remaining_.starts_with(token)) return false;
        remaining_.remove_prefix(token.size());
        return true;
    }

    bool digits() {
        const auto size = remaining_.size();
        while (!remaining_.empty() && ascii_digit(remaining_.front())) remaining_.remove_prefix(1);
        return remaining_.size() != size;
    }

    bool number() {
        take("-");
        if (!take("0") && !digits()) return false;
        if (take(".") && !digits()) return false;
        if (take("e") || take("E")) {
            if (!take("+")) take("-");
            if (!digits()) return false;
        }
        return true;
    }

    bool string() {
        if (!take("\"")) return false;
        while (!remaining_.empty()) {
            if (take("\"")) return true;
            if (take("\\")) {
                if (take("u")) {
                    if (remaining_.size() < 4 || !std::ranges::all_of(remaining_.substr(0, 4), hex_digit))
                        return false;
                    remaining_.remove_prefix(4);
                } else {
                    if (remaining_.empty() || std::string_view("\"\\/bfnrt").find(remaining_.front()) == std::string_view::npos)
                        return false;
                    remaining_.remove_prefix(1);
                }
            } else {
                if (static_cast<unsigned char>(remaining_.front()) < 0x20) return false;
                remaining_.remove_prefix(1);
            }
        }
        return false;
    }

    bool container(DtoValue& result, unsigned depth) {
        if (depth == 64) return false;
        const bool object = take("{");
        if (!object) take("[");
        result.kind = object ? Kind::object : Kind::array;
        const std::string_view close = object ? "}" : "]";
        whitespace();
        if (take(close)) return true;
        do {
            whitespace();
            std::string_view key;
            if (object) {
                key = remaining_;
                if (!string()) return false;
                key = key.substr(0, key.size() - remaining_.size());
                whitespace();
                if (!take(":")) return false;
            }
            auto child = value(depth + 1);
            if (!child) return false;
            child->raw_key = key;
            result.children.push_back(std::move(*child));
            whitespace();
        } while (take(","));
        return take(close);
    }

    std::optional<DtoValue> value(unsigned depth) {
        whitespace();
        if (remaining_.empty()) return std::nullopt;
        const auto start = remaining_;
        DtoValue result{};
        switch (remaining_.front()) {
        case '{': case '[':
            if (!container(result, depth)) return std::nullopt;
            break;
        case '"':
            result.kind = Kind::string;
            if (!string()) return std::nullopt;
            break;
        case 't': case 'f':
            result.kind = Kind::boolean;
            if (!take("true") && !take("false")) return std::nullopt;
            break;
        case 'n':
            result.kind = Kind::null;
            if (!take("null")) return std::nullopt;
            break;
        default:
            result.kind = Kind::number;
            if (!number()) return std::nullopt;
        }
        result.raw = start.substr(0, start.size() - remaining_.size());
        return result;
    }

    std::string_view remaining_;
};

template<class Integer>
bool dto_integer(const DtoValue& value, Integer& output, bool allow_quoted) {
    auto digits = value.raw;
    std::optional<std::string> decoded;
    if (allow_quoted && value.kind == Kind::string) {
        decoded = dto_decode_string(value.raw);
        if (!decoded) return false;
        digits = *decoded;
        if constexpr (std::is_signed_v<Integer>) {
            if (digits.starts_with('+')) {
                digits.remove_prefix(1);
                if (digits.starts_with('-')) return false;
            }
        }
    } else if (value.kind != Kind::number) {
        return false;
    }
    Integer parsed{};
    auto [end, error] = std::from_chars(digits.data(), digits.data() + digits.size(), parsed);
    if (error != std::errc{} || end != digits.data() + digits.size()) return false;
    output = parsed;
    return true;
}
}

std::optional<DtoValue> parse_dto_json(std::string_view utf8) { return DtoParser(utf8).parse(); }

bool dto_name(std::string_view actual, std::string_view expected, bool ignore_case) {
    if (!ignore_case) return actual == expected;
    return gameshared::equals_ordinal_ignore_case(actual, expected);
}

namespace {
std::optional<std::string> dto_decode_string(std::string_view raw, bool allow_invalid_utf8) {
    boost::system::error_code error;
    boost::json::parse_options options;
    options.allow_invalid_utf8 = allow_invalid_utf8;
    auto value = boost::json::parse(raw, error, {}, options);
    if (error || !value.is_string()) return std::nullopt;
    return std::string(value.as_string());
}

}

bool detail::dto_property_name(std::string_view raw, std::optional<std::string>& output) {
    output = dto_decode_string(raw);
    if (output || raw.find('\\') == std::string_view::npos) return true;
    // UTF-8 byte sequences that cannot name a declared member are skipped.
    // An invalid UTF-16 escape at this level is a DTO binding error.
    return dto_decode_string(raw, true).has_value();
}

DtoExactProperties dto_exact_properties(const DtoValue& value, std::initializer_list<std::string_view> keys) {
    using Result = DtoExactProperties;
    if (!value.is_object()) return Result::mismatch;
    std::vector<std::string_view> seen;
    for (const auto& member : value.children) {
        auto name = dto_decode_string(member.raw_key);
        if (!name) return Result::invalid_name;
        const auto allowed = std::ranges::find(keys, *name);
        if (allowed == keys.end() || std::ranges::find(seen, *allowed) != seen.end()) return Result::mismatch;
        seen.push_back(*allowed);
    }
    return seen.size() == keys.size() ? Result::match : Result::mismatch;
}

bool dto_valid_raw_utf8(const DtoValue& value) {
    namespace utf = boost::locale::utf;
    auto cursor = value.raw.begin();
    const auto end = value.raw.end();
    while (cursor != end) {
        const auto point = utf::utf_traits<char>::decode(cursor, end);
        if (point == utf::illegal || point == utf::incomplete) return false;
    }
    return true;
}
bool dto_string(const DtoValue& value, std::optional<std::string>& output) {
    if (value.is_null()) {
        output.reset();
        return true;
    }
    if (value.kind != Kind::string) return false;
    auto decoded = dto_decode_string(value.raw);
    if (!decoded) return false;
    output = std::move(decoded);
    return true;
}

bool dto_string(const DtoValue& value, std::string& output) {
    std::optional<std::string> decoded;
    if (!dto_string(value, decoded)) return false;
    output = decoded ? std::move(*decoded) : std::string{};
    return true;
}

bool dto_bool(const DtoValue& value, bool& output) {
    if (value.kind != Kind::boolean) return false;
    output = value.raw == "true";
    return true;
}

bool dto_int64(const DtoValue& value, std::int64_t& output, bool allow_quoted) {
    return dto_integer(value, output, allow_quoted);
}

bool dto_uint64(const DtoValue& value, std::uint64_t& output, bool allow_quoted) {
    return dto_integer(value, output, allow_quoted);
}

bool dto_int32(const DtoValue& value, std::int32_t& output, bool allow_quoted) {
    return dto_integer(value, output, allow_quoted);
}

bool dto_guid(const DtoValue& value, std::string& lowercase_d) {
    std::string guid;
    if (!dto_string(value, guid)) return false;
    std::ranges::transform(guid, guid.begin(), ascii_lower);
    if (!common::is_guid_d(guid)) return false;
    lowercase_d = std::move(guid);
    return true;
}

namespace {
using namespace std::chrono;

bool date_digits(std::string_view& text, std::size_t count, unsigned& output) {
    if (text.size() < count || !std::ranges::all_of(text.substr(0, count), ascii_digit)) return false;
    const auto end = text.data() + count;
    auto parsed = std::from_chars(text.data(), end, output);
    if (parsed.ptr != end || parsed.ec != std::errc{}) return false;
    text.remove_prefix(count);
    return true;
}

bool date_separator(std::string_view& text, char c) {
    if (!text.starts_with(c)) return false;
    text.remove_prefix(1);
    return true;
}

bool date_offset(std::string_view& text, minutes& offset) {
    const bool negative = date_separator(text, '-');
    if (!negative && !date_separator(text, '+')) return false;
    unsigned h{}, m{};
    if (!date_digits(text, 2, h) || (date_separator(text, ':') && !date_digits(text, 2, m))) return false;
    if (h > 14 || m > 59 || (h == 14 && m != 0)) return false;
    offset = minutes(h * 60 + m);
    if (negative) offset = -offset;
    return true;
}

minutes local_offset_at(sys_seconds instant) {
    const auto stamp = static_cast<std::time_t>(instant.time_since_epoch().count());
    std::tm fields{};
#ifdef _WIN32
    if (localtime_s(&fields, &stamp) != 0) return {};
#else
    if (!localtime_r(&stamp, &fields)) return {};
#endif
    const auto day_in_local_time = sys_days(year(fields.tm_year + 1900) / (fields.tm_mon + 1) / fields.tm_mday);
    const auto clock = day_in_local_time + hours(fields.tm_hour) + minutes(fields.tm_min) + seconds(fields.tm_sec);
    return duration_cast<minutes>(clock - instant);
}

minutes local_offset_for(sys_seconds clock) {
    const auto day_start = floor<days>(clock);
    const year_month_day calendar(day_start);
    const hh_mm_ss time(clock - day_start);
    std::tm fields{};
    fields.tm_year = int(calendar.year()) - 1900;
    fields.tm_mon = int(unsigned(calendar.month())) - 1;
    fields.tm_mday = int(unsigned(calendar.day()));
    fields.tm_hour = int(time.hours().count());
    fields.tm_min = int(time.minutes().count());
    fields.tm_sec = int(time.seconds().count());
    fields.tm_isdst = 0;
    const auto standard_time = seconds(std::mktime(&fields));
    if (fields.tm_isdst == 1) {
        // mktime normalized a daylight time interpreted as standard time.
        fields.tm_hour = int(time.hours().count());
        fields.tm_min = int(time.minutes().count());
        fields.tm_sec = int(time.seconds().count());
        fields.tm_mday = int(unsigned(calendar.day()));
        fields.tm_mon = int(unsigned(calendar.month())) - 1;
        fields.tm_year = int(calendar.year()) - 1900;
        fields.tm_isdst = -1;
        const auto converted = seconds(std::mktime(&fields));
        if (fields.tm_year == int(calendar.year()) - 1900 &&
            fields.tm_mon == int(unsigned(calendar.month())) - 1 && fields.tm_mday == int(unsigned(calendar.day())) &&
            fields.tm_hour == int(time.hours().count()) && fields.tm_min == int(time.minutes().count()) &&
            fields.tm_sec == int(time.seconds().count()))
            return duration_cast<minutes>(clock.time_since_epoch() - converted);
    }
    return duration_cast<minutes>(clock.time_since_epoch() - standard_time);
}

bool date_clock_in_range(sys_seconds clock) {
    return clock >= sys_days(year(1) / 1 / 1) && clock < sys_days(year(10000) / 1 / 1);
}
}

bool dto_date_time(const DtoValue& value, DtoDateType type, DtoDateTime& output) {
    std::string decoded;
    if (!dto_string(value, decoded)) return false;
    std::string_view text = decoded;
    unsigned y{}, m{}, d{}, h{}, min{}, sec{};
    if (!date_digits(text, 4, y) || !date_separator(text, '-') || !date_digits(text, 2, m) ||
        !date_separator(text, '-') || !date_digits(text, 2, d)) return false;
    const auto date = year(static_cast<int>(y)) / m / d;
    if (y == 0 || !date.ok()) return false;

    auto kind = DtoDateKind::unspecified;
    minutes offset{};
    std::uint32_t fraction{};
    if (!text.empty()) {
        if (!date_separator(text, 'T') || !date_digits(text, 2, h) || !date_separator(text, ':') ||
            !date_digits(text, 2, min)) return false;
        if (date_separator(text, ':')) {
            if (!date_digits(text, 2, sec)) return false;
            if (date_separator(text, '.')) {
                unsigned digits{};
                while (!text.empty() && ascii_digit(text.front())) {
                    if (digits < 7) fraction = fraction * 10 + static_cast<unsigned>(text.front() - '0');
                    text.remove_prefix(1);
                    ++digits;
                }
                if (digits == 0 || digits > 16) return false;
                while (digits++ < 7) fraction *= 10;
            }
        }
        if (date_separator(text, 'Z')) kind = DtoDateKind::utc;
        else if (!text.empty()) {
            if (!date_offset(text, offset)) return false;
            kind = DtoDateKind::offset;
        }
    }
    if (!text.empty() || h > 23 || min > 59 || sec > 59) return false;

    sys_seconds clock = sys_days(date) + hours(h) + minutes(min) + seconds(sec);
    if (type == DtoDateType::date_time_offset) {
        if (kind == DtoDateKind::unspecified) offset = local_offset_for(clock);
        if (!date_clock_in_range(clock - offset)) return false;
        kind = DtoDateKind::offset;
    } else if (kind == DtoDateKind::offset) {
        const auto instant = clock - offset;
        if (!date_clock_in_range(instant)) return false;
        offset = local_offset_at(instant);
        clock = instant + offset;
        const auto first = sys_seconds(sys_days(year(1) / 1 / 1));
        const auto last = sys_seconds(sys_days(year(10000) / 1 / 1)) - seconds(1);
        if (clock < first) fraction = 0;
        if (clock > last) fraction = 9999999;
        clock = std::clamp(clock, first, last);
        kind = DtoDateKind::local;
    }
    output = {clock, offset, fraction, kind};
    return true;
}

}


