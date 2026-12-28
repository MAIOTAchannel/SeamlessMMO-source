#pragma once
#include "config.hpp"
#include "session_entity_id.hpp"
#include <seamless/common/crypto.hpp>

namespace seamless::gateway {
struct AuthenticatedUser {
    std::string user_id, display_name;
};

inline std::optional<AuthenticatedUser> try_authenticate(const Options &options, std::string_view token,
                                                         std::string_view declared_user, common::AuthTime now) {
    if (token.empty())
        return {};
    if (options.allow_dev_token && common::fixed_time_equal(token, "dev-token")) {
        if (session_blank(declared_user))
            return {};
        return AuthenticatedUser{std::string(declared_user), {}};
    }
    auto claims = common::validate_auth_token(token, options.auth_secret, now);
    if (!claims || (!session_blank(declared_user) && declared_user != claims->user_id))
        return {};
    return AuthenticatedUser{claims->user_id, claims->display_name};
}

inline std::optional<common::AuthTokenClaims> try_authenticate_remote(const Options &options, std::string_view token,
                                                                     std::string_view declared_user, common::AuthTime now) {
    auto claims = common::validate_auth_token(token, options.auth_secret, now);
    if (!claims || !claims->has_stable_auth_session_id() ||
        (!session_blank(declared_user) && declared_user != claims->user_id))
        return {};
    return claims;
}
} // namespace seamless::gateway
