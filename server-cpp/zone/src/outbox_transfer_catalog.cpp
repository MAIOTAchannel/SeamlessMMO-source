#include <boost/json/basic_parser_impl.hpp>
#include <boost/json.hpp>
#include <boost/locale/utf.hpp>
#include <iconv.h>
#include <cerrno>
#include <charconv>
#include <cmath>
#include <fstream>
#include <limits>
#include <seamless/zone/outbox_transfer_catalog.hpp>

namespace seamless::zone {
namespace {
// File.ReadAllText detects the BOM, defaults to UTF-8, and replaces malformed code units.
std::optional<std::string> decode_catalog(std::string_view bytes) {
    using namespace std::string_view_literals;
    struct Encoding {
        std::string_view bom;
        const char *name;
        std::size_t unit;
    };
    Encoding input{""sv, "UTF-8", 1};
    for (const Encoding encoding :
         {Encoding{"\xff\xfe\0\0"sv, "UTF-32LE", 4}, Encoding{"\0\0\xfe\xff"sv, "UTF-32BE", 4},
          Encoding{"\xff\xfe"sv, "UTF-16LE", 2}, Encoding{"\xfe\xff"sv, "UTF-16BE", 2},
          Encoding{"\xef\xbb\xbf"sv, "UTF-8", 1}}) {
        if (bytes.starts_with(encoding.bom)) {
            input = encoding;
            break;
        }
    }
    bytes.remove_prefix(input.bom.size());
    auto converter = iconv_open("UTF-8", input.name);
    if (converter == (iconv_t)-1)
        return {};
    struct Close {
        iconv_t converter;
        ~Close() { iconv_close(converter); }
    } close{converter};
    char *source = const_cast<char *>(bytes.data());
    auto remaining = bytes.size();
    std::string result;
    while (remaining) {
        char buffer[4096];
        char *output = buffer;
        std::size_t space = sizeof(buffer);
        const auto converted = iconv(converter, &source, &remaining, &output, &space);
        const int error = errno;
        result.append(buffer, sizeof(buffer) - space);
        if (converted != static_cast<std::size_t>(-1) || error == E2BIG)
            continue;
        if (error != EILSEQ && error != EINVAL)
            return {};
        std::size_t skip = error == EINVAL ? remaining : std::min(remaining, input.unit);
        if (error == EILSEQ && input.unit == 1) {
            const auto lead = static_cast<unsigned char>(*source);
            const int width = boost::locale::utf::utf_traits<char>::trail_length(*source);
            while (width > 0 && skip <= static_cast<unsigned>(width) && skip < remaining) {
                const auto next = static_cast<unsigned char>(source[skip]);
                if (next < 0x80 || next > 0xbf ||
                    (skip == 1 && ((lead == 0xe0 && next < 0xa0) || (lead == 0xed && next >= 0xa0) ||
                                   (lead == 0xf0 && next < 0x90) || (lead == 0xf4 && next >= 0x90))))
                    break;
                ++skip;
            }
        }
        result += "\xef\xbf\xbd";
        source += skip;
        remaining -= skip;
    }
    return result;
}

// JsonUtility keeps the first property with a given name. Build the parsed object
// using emplace so later duplicates do not overwrite its value.
struct FirstField {
    using Error = boost::system::error_code;
    using Text = boost::json::string_view;
    using Value = boost::json::value;
    static constexpr auto max_object_size = boost::json::object::max_size();
    static constexpr auto max_array_size = boost::json::array::max_size();
    static constexpr auto max_string_size = boost::json::string::max_size();
    static constexpr auto max_key_size = max_string_size;
    struct Frame {
        Value value;
        std::string key;
    };
    std::vector<Frame> stack;
    Value document;
    std::string text;
    bool append(Value value) {
        if (stack.empty())
            document = std::move(value);
        else if (auto *array = stack.back().value.if_array())
            array->push_back(std::move(value));
        else
            stack.back().value.as_object().emplace(stack.back().key, std::move(value));
        return true;
    }
    bool finish() {
        auto v = std::move(stack.back().value);
        stack.pop_back();
        return append(std::move(v));
    }
    bool on_document_begin(Error &) { return true; }
    bool on_document_end(Error &) { return true; }
    bool on_object_begin(Error &) {
        stack.push_back({boost::json::object{}, {}});
        return true;
    }
    bool on_object_end(std::size_t, Error &) { return finish(); }
    bool on_array_begin(Error &) {
        stack.push_back({boost::json::array{}, {}});
        return true;
    }
    bool on_array_end(std::size_t, Error &) { return finish(); }
    bool on_key_part(Text part, std::size_t, Error &) {
        text.append(part);
        return true;
    }
    bool on_key(Text part, std::size_t, Error &) {
        text.append(part);
        stack.back().key.swap(text);
        text.clear();
        return true;
    }
    bool on_string_part(Text part, std::size_t, Error &) {
        text.append(part);
        return true;
    }
    bool on_string(Text part, std::size_t, Error &) {
        text.append(part);
        auto ok = append(Value(text));
        text.clear();
        return ok;
    }
    bool on_int64(std::int64_t v, Text, Error &) { return append(v); }
    bool on_uint64(std::uint64_t v, Text, Error &) { return append(v); }
    bool on_double(double v, Text, Error &) { return append(v); }
    bool on_bool(bool v, Error &) { return append(v); }
    bool on_null(Error &) { return append(nullptr); }
    bool on_number_part(Text, Error &) { return true; }
    bool on_comment_part(Text, Error &) { return true; }
    bool on_comment(Text, Error &) { return true; }
};
// JsonUtility converts a decimal prefix at offset zero. A field with no numeric prefix defaults to zero.
double string_cooldown(std::string_view value) {
    if (value.starts_with("+-"))
        return 0;
    if (value.starts_with('+'))
        value.remove_prefix(1);
    const auto first = value.starts_with('-') ? value.substr(1) : value;
    if (first.empty() || (first.front() != '.' && (first.front() < '0' || first.front() > '9')))
        return 0;
    double seconds = 0;
    auto parsed = std::from_chars(value.data(), value.data() + value.size(), seconds, std::chars_format::fixed);
    if (parsed.ec == std::errc::result_out_of_range)
        return std::numeric_limits<double>::infinity();
    return seconds;
}
} // namespace

std::optional<gameshared::TransferSkillCatalogSnapshot>
load_transfer_skill_catalog(const std::filesystem::path &path) {
    std::ifstream input(path, std::ios::binary);
    if (!input)
        return {};
    std::string bytes{std::istreambuf_iterator<char>(input), {}};
    auto json = decode_catalog(bytes);
    if (!json)
        return {};
    boost::json::basic_parser<FirstField> parser({});
    boost::system::error_code error;
    auto size = parser.write_some(false, json->data(), json->size(), error);
    if (error || json->find_first_not_of(" \t\n\r", size) != std::string::npos)
        return {};
    auto *doc = parser.handler().document.if_object();
    auto *skills = doc ? doc->if_contains("skills") : nullptr;
    if (!skills)
        return {};
    std::vector<gameshared::TransferSkillCatalogEntry> entries;
    if (skills->is_null())
        return gameshared::TransferSkillCatalogSnapshot::create(entries);
    if (!skills->is_array() || skills->as_array().size() > 256)
        return {};
    for (const auto &v : skills->as_array()) {
        auto obj = v.if_object();
        auto id = obj ? obj->if_contains("id") : nullptr;
        if (!id || !(id->is_string() || id->is_number() || id->is_bool()))
            return {};
        std::string name;
        if (id->is_double()) {
            // A fixed six-decimal ID longer than the wire limit cannot enter the catalog.
            char buffer[128];
            auto converted = std::to_chars(buffer, buffer + sizeof(buffer), id->as_double(),
                                           std::chars_format::fixed, 6);
            if (converted.ec != std::errc{})
                return {};
            name.assign(buffer, converted.ptr);
        } else {
            name = id->is_string() ? std::string(id->as_string()) : boost::json::serialize(*id);
        }
        double seconds = 0;
        if (auto cooldown = obj->if_contains("cooldownSeconds")) {
            if (cooldown->is_number())
                seconds = cooldown->to_number<double>(error);
            else if (auto str = cooldown->if_string())
                seconds = string_cooldown(*str);
        }
        if (error || !std::isfinite(seconds) || seconds < 0 || seconds > 3600)
            return {};
        entries.push_back({std::move(name), static_cast<std::int64_t>(std::ceil(seconds * 1000))});
    }
    return gameshared::TransferSkillCatalogSnapshot::create(entries);
}
} // namespace seamless::zone
