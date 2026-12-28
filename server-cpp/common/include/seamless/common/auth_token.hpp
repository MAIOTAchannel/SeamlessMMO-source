#pragma once
#include <chrono>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>

namespace seamless::common {
enum class AuthTokenVersion { v1 = 1, v2, v3 };
using AuthTime = std::chrono::sys_time<std::chrono::duration<std::int64_t, std::ratio<1, 10000000>>>;
inline constexpr std::string_view empty_guid = "00000000-0000-0000-0000-000000000000";
struct AuthTokenClaims {
    AuthTokenVersion version;
    std::string user_id;
    std::string display_name;
    std::string auth_session_id;
    std::chrono::sys_seconds issued_at;
    std::chrono::sys_seconds expires_at;
    bool has_stable_auth_session_id() const;
};
std::optional<std::string> issue_auth_token(AuthTokenVersion version, std::string_view user_id,
    std::string_view display_name, std::string_view session_id, AuthTime issued_at,
    AuthTime::duration lifetime, std::string_view secret);
std::optional<AuthTokenClaims> validate_auth_token(std::string_view token,
    std::string_view secret, AuthTime now);
}
