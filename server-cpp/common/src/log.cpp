#include <seamless/common/log.hpp>
#include <seamless/common/config.hpp>
#include <seamless/common/crypto.hpp>
#include <boost/json/serialize.hpp>
#include <boost/json/array.hpp>
#include "utf8.hpp"
#include "dotnet_number.hpp"
#include <cstdio>
#include <iostream>
#include <syncstream>
#include <unistd.h>
#include <cmath>

namespace seamless::common {
namespace {
void emit(std::string_view line, const LogSink& sink) {
    if (sink) sink(line);
    else std::osyncstream(std::cout) << line << '\n' << std::flush;
}
void hex_escape(std::string& out, std::uint32_t cp) {
    constexpr std::string_view hex = "0123456789ABCDEF";
    out += "\\u";
    for (int shift = 12; shift >= 0; shift -= 4) out += hex[(cp >> shift) & 15];
}
// Utf8JsonWriter uses the default JavaScript encoder, including HTML-sensitive ASCII.
void quote(std::string& out, std::string_view value) {
    out += '"';
    while (!value.empty()) {
        auto cp = detail::next_utf8(value);
        switch (cp) {
        case '\b': out += "\\b"; break;
        case '\f': out += "\\f"; break;
        case '\n': out += "\\n"; break;
        case '\r': out += "\\r"; break;
        case '\t': out += "\\t"; break;
        case '\\': out += "\\\\"; break;
        default:
            if (cp == 0xffffffff) cp = 0xfffd;
            if (cp >= 32 && cp <= 126 && std::string_view("\"'&<>+`").find(static_cast<char>(cp)) ==
                std::string_view::npos) out += static_cast<char>(cp);
            else if (cp <= 0xffff) hex_escape(out, cp);
            else {
                cp -= 0x10000;
                hex_escape(out, 0xd800 + (cp >> 10));
                hex_escape(out, 0xdc00 + (cp & 1023));
            }
        }
    }
    out += '"';
}
}
void plain_log(std::string_view level, std::string_view message, const LogSink& sink) {
    emit("[" + std::string(level) + "] " + std::string(message), sink);
}
std::string sanitize(std::string_view value) {
    std::string result;
    while (!value.empty()) {
        const auto original = value;
        const auto cp = detail::next_utf8(value);
        if (cp == '\r' || cp == '\n' || cp == '\t') result += ' ';
        else if (cp >= 32 && !(cp >= 127 && cp <= 159))
            result += original.substr(0, original.size() - value.size());
    }
    return result;
}
void assert_safe_key(std::string_view key) {
    if (detail::trim(key).empty()) throw std::invalid_argument("Property name must not be empty");
    std::string lower(key);
    for (auto& ch : lower) if (ch >= 'A' && ch <= 'Z') ch = static_cast<char>(ch + 32);
    for (const auto fragment : {"password", "passwd", "token", "secret", "authorization", "cookie",
             "apikey", "api_key", "privatekey", "private_key", "credential", "rawpacket", "raw_packet",
             "connectionstring"}) {
        if (lower.find(fragment) != lower.npos) throw std::invalid_argument("Forbidden secret-like property name");
    }
}
std::string resolve_server_id(std::string_view prefix, std::initializer_list<const char*> names) {
    for (const auto* name : names) {
        if (!name || detail::trim(name).empty()) continue;
        if (const auto raw = env_raw(name); raw && !detail::trim(*raw).empty()) return sanitize(*raw);
    }
    if (const auto host = env_raw("HOSTNAME"); host && !detail::trim(*host).empty()) return sanitize(*host);
    char host[256]{};
    if (gethostname(host, sizeof(host) - 1) == 0 && !detail::trim(host).empty())
        return sanitize(std::string(prefix) + "-" + host);
    return sanitize(prefix);
}
namespace {
void append_nested(std::string& out, const boost::json::value& value) {
    if (value.is_object()) {
        out += '{';
        bool first = true;
        for (const auto& member : value.as_object()) {
            assert_safe_key(member.key());
            if (member.value().is_string() && member.value().as_string().empty()) continue;
            if (!first) out += ',';
            first = false;
            quote(out, member.key());
            out += ':';
            append_nested(out, member.value());
        }
        out += '}';
    } else if (value.is_array()) {
        out += '[';
        bool first = true;
        for (const auto& element : value.as_array()) {
            if (!first) out += ',';
            first = false;
            append_nested(out, element);
        }
        out += ']';
    } else if (value.is_string()) quote(out, sanitize(value.as_string()));
    else if (value.is_double() && std::isfinite(value.as_double())) out += detail::dotnet_double(value.as_double());
    else if (value.is_bool() || value.is_int64() || value.is_uint64()) out += boost::json::serialize(value);
    else throw std::invalid_argument("Unsupported extra event field");
}
}
std::string format_event(const StructuredEvent& event) {
    if (event.level != "normal" && event.level != "full") throw std::invalid_argument("Unsupported event level");
    const auto id = event.event_id ? event.event_id : make_guid();
    if (!id || !is_guid_d(*id)) throw std::invalid_argument("Invalid event GUID");
    const auto ts = event.timestamp.value_or(std::chrono::floor<AuthTime::duration>(
        std::chrono::system_clock::now()));
    const auto day = std::chrono::floor<std::chrono::days>(ts);
    const std::chrono::year_month_day date{day};
    const std::chrono::hh_mm_ss clock{ts - day};
    char stamp[64]{};
    std::snprintf(stamp, sizeof(stamp), "%04d-%02u-%02uT%02lld:%02lld:%02lld.%07lldZ",
        static_cast<int>(date.year()), static_cast<unsigned>(date.month()), static_cast<unsigned>(date.day()),
        static_cast<long long>(clock.hours().count()), static_cast<long long>(clock.minutes().count()),
        static_cast<long long>(clock.seconds().count()), static_cast<long long>(clock.subseconds().count()));
    std::string out = "{\"seamlessEvent\":true";
    const auto key = [&](std::string_view name) { out += ','; quote(out, name); out += ':'; };
    const auto write = [&](std::string_view name, std::string_view value) { key(name); quote(out, sanitize(value)); };
    write("eventSchema", "seamless.v1");
    write("eventId", *id);
    write("ts", stamp);
    write("level", event.level);
    write("source", event.source);
    write("serverId", event.server_id);
    write("event", event.event);
    write("outcome", event.outcome);
    const auto optional = [&](std::string_view name, std::string_view value) {
        if (!detail::trim(value).empty()) write(name, value);
    };
    optional("playerId", event.player_id);
    optional("subjectPlayerId", event.subject_player_id);
    optional("operationId", event.operation_id);
    optional("sessionId", event.session_id);
    optional("zoneId", event.zone_id);
    optional("actor", event.actor);
    for (const auto& field : event.extra) {
        assert_safe_key(field.key());
        const auto& value = field.value();
        if (value.is_string()) {
            if (!value.as_string().empty()) write(field.key(), value.as_string());
        } else if (value.is_bool() || value.is_int64() || value.is_uint64() ||
                   (value.is_double() && std::isfinite(value.as_double()))) {
            key(field.key());
            if (value.is_double()) out += detail::dotnet_double(value.as_double());
            else out += boost::json::serialize(value);
        } else if (value.is_array() || value.is_object()) {
            key(field.key());
            append_nested(out, value);
        } else throw std::invalid_argument("Unsupported extra event field");
    }
    out += '}';
    return out;
}
void write_event(const StructuredEvent& event, const LogSink& sink) { emit(format_event(event), sink); }
}
