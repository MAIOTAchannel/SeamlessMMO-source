#include <seamless/common/auth_token.hpp>
#include <seamless/common/crypto.hpp>
#include "utf8.hpp"
#include <charconv>
#include <vector>

namespace seamless::common {
namespace {
constexpr std::int64_t min_seconds = -62135596800;
constexpr std::int64_t max_seconds = 253402300799;
constexpr auto min_time = AuthTime{std::chrono::seconds(min_seconds)};
constexpr auto max_time = AuthTime{std::chrono::seconds(max_seconds)} + AuthTime::duration(9999999);
std::vector<std::string_view> split(std::string_view text, char separator) {
    std::vector<std::string_view> parts;
    while (true) {
        const auto pos = text.find(separator);
        parts.push_back(text.substr(0, pos));
        if (pos == text.npos) return parts;
        text.remove_prefix(pos + 1);
    }
}
std::string replace_invalid_utf8(std::string_view data) {
    std::string result;
    while (!data.empty()) {
        const auto remaining = data;
        if (detail::next_utf8(data) == 0xffffffff) result += "\xef\xbf\xbd";
        else result += remaining.substr(0, remaining.size() - data.size());
    }
    return result;
}
std::optional<std::int64_t> parse_seconds(std::string_view value, bool canonical) {
    auto input = value;
    if (!canonical) {
        while (input.ends_with('\0')) input.remove_suffix(1);
        if (input.starts_with('+')) {
            input.remove_prefix(1);
            if (input.starts_with('-')) return std::nullopt;
        }
    }
    if (input.empty()) return std::nullopt;
    std::int64_t result = 0;
    const auto end = input.data() + input.size();
    const auto parsed = std::from_chars(input.data(), end, result);
    if (parsed.ec != std::errc{} || parsed.ptr != end || result < min_seconds ||
        result > max_seconds || (canonical && std::to_string(result) != value)) return std::nullopt;
    return result;
}
std::optional<std::string> signature(std::string_view secret, std::string_view payload, bool v3) {
    if (detail::utf16_length(secret) < 0) {
        if (v3) return std::nullopt;
        return hmac_sha256(replace_invalid_utf8(secret), payload);
    }
    return v3 ? hmac_sha256(secret, "v3." + std::string(payload)) : hmac_sha256(secret, payload);
}
}
bool AuthTokenClaims::has_stable_auth_session_id() const {
    return version == AuthTokenVersion::v3 && auth_session_id != empty_guid;
}
std::optional<std::string> issue_auth_token(AuthTokenVersion version, std::string_view user_id,
    std::string_view display_name, std::string_view session_id, AuthTime issued_at,
    AuthTime::duration lifetime, std::string_view secret) {
    const auto number = static_cast<int>(version);
    if (number < 1 || number > 3 || user_id.empty() || user_id.find('|') != user_id.npos ||
        issued_at < min_time || issued_at > max_time ||
        lifetime > max_time - issued_at || lifetime < min_time - issued_at) return std::nullopt;
    if (number == 1) display_name = {};
    const auto user_length = detail::utf16_length(user_id);
    const auto display_length = detail::utf16_length(display_name);
    if (display_name.find('|') != display_name.npos || user_length < 0 || display_length < 0)
        return std::nullopt;
    const auto issued = std::chrono::floor<std::chrono::seconds>(issued_at);
    const auto expires = std::chrono::floor<std::chrono::seconds>(issued_at + lifetime);
    const bool v3 = number == 3;
    if (v3 && (user_length > 256 || display_length > 256 ||
        !is_guid_d(session_id) || session_id == empty_guid || expires <= issued)) return std::nullopt;
    std::string payload(user_id);
    payload += '|';
    if (number >= 2) { payload += display_name; payload += '|'; }
    if (v3) { payload += session_id; payload += '|'; }
    payload += std::to_string(issued.time_since_epoch().count()) + "|" +
               std::to_string(expires.time_since_epoch().count());
    const auto mac = signature(secret, payload, v3);
    if (!mac) return std::nullopt;
    auto token = "v" + std::to_string(number) + "." + base64url_encode(payload) + "." + base64url_encode(*mac);
    if (v3 && token.size() > 2048) return std::nullopt;
    return token;
}
std::optional<AuthTokenClaims> validate_auth_token(std::string_view token,
    std::string_view secret, AuthTime now) {
    if (token.empty() || token.size() > 2048) return std::nullopt;
    const auto parts = split(token, '.');
    if (parts.size() != 3 || (parts[0] != "v1" && parts[0] != "v2" && parts[0] != "v3"))
        return std::nullopt;
    const int number = parts[0][1] - '0';
    const bool v3 = number == 3;
    auto payload = base64url_decode(parts[1], v3);
    const auto mac = base64url_decode(parts[2], v3);
    if (!payload || !mac || mac->size() != 32) return std::nullopt;
    const auto expected = signature(secret, *payload, v3);
    if (!expected || !fixed_time_equal(*mac, *expected)) return std::nullopt;
    if (detail::utf16_length(*payload) < 0) {
        if (v3) return std::nullopt;
        *payload = replace_invalid_utf8(*payload);
    }
    const auto fields = split(*payload, '|');
    const auto issued_index = static_cast<std::size_t>(number);
    if (fields.size() != issued_index + 2 || fields.front().empty()) return std::nullopt;
    if (v3 && (detail::utf16_length(fields[0]) > 256 || detail::utf16_length(fields[1]) > 256 ||
        !is_guid_d(fields[2]) || fields[2] == empty_guid)) return std::nullopt;
    const auto issued = parse_seconds(fields[issued_index], v3);
    const auto expires = parse_seconds(fields[issued_index + 1], v3);
    if (!issued || !expires || *issued > *expires || (v3 && *issued == *expires)) return std::nullopt;
    const std::chrono::sys_seconds expiration{std::chrono::seconds(*expires)};
    if (now >= expiration) return std::nullopt;
    return AuthTokenClaims{static_cast<AuthTokenVersion>(number), std::string(fields[0]),
        number == 1 ? "" : std::string(fields[1]), std::string(v3 ? fields[2] : empty_guid),
        std::chrono::sys_seconds{std::chrono::seconds(*issued)}, expiration};
}
}
