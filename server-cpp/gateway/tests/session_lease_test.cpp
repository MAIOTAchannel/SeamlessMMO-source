#include <seamless/gateway/config.hpp>
#include <seamless/gateway/session_auth.hpp>
#include <seamless/common/crypto.hpp>
#include <gtest/gtest.h>
#include <map>
namespace seamless::gateway {
using namespace std::chrono_literals;
TEST(SessionAuth, RemoteAuthenticationAcceptsOnlySignedV3Metadata) {
    Options options;
    options.auth_secret = "session-auth-test-key";
    common::AuthTime now{std::chrono::seconds{1700000000}};
    const std::string id = "00000000-0000-0000-0000-000000000071";
    for (auto version : {common::AuthTokenVersion::v1, common::AuthTokenVersion::v2, common::AuthTokenVersion::v3}) {
        auto token = common::issue_auth_token(version, "user-42", "Alice", id, now, 1h, options.auth_secret);
        ASSERT_TRUE(token);
        auto user = try_authenticate(options, *token, "", now);
        ASSERT_TRUE(user);
        EXPECT_EQ(user->user_id, "user-42");
        EXPECT_EQ(user->display_name, version == common::AuthTokenVersion::v1 ? "" : "Alice");
        EXPECT_FALSE(try_authenticate(options, *token, "USER-42", now));
        EXPECT_FALSE(try_authenticate(options, *token, "user-42", now + 2h));
        auto claims = try_authenticate_remote(options, *token, "user-42", now);
        EXPECT_EQ(claims.has_value(), version == common::AuthTokenVersion::v3);
        if (claims) {
            EXPECT_EQ(claims->auth_session_id, id);
            EXPECT_EQ(claims->display_name, "Alice");
        }
    }
    EXPECT_FALSE(try_authenticate(options, "dev-token", "user-42", now));
    options.allow_dev_token = true;
    EXPECT_TRUE(try_authenticate(options, "dev-token", "user-42", now));
    EXPECT_FALSE(try_authenticate(options, "dev-token", "\xE3\x80\x80", now));
    EXPECT_FALSE(try_authenticate_remote(options, "dev-token", "user-42", now));
}
TEST(SessionLease, CSharpGatewaySessionLeaseCases) {
    std::map<std::string, std::string> values{
        {"GATEWAY_ENVIRONMENT", "Development"},
        {"GATEWAY_PROGRESS_MODE", "remote"},
        {"PROGRESS_SERVICE_ADDRESS", "http://127.0.0.1"},
        {"PROGRESS_SERVICE_SECRET", "progress"},
        {"ZONE_OUTBOX_LEASE_VALIDATOR_SECRET", "validator-for-this-test"},
        {"ZONE_TRANSFER_HANDOFF_SECRET", common::base64_encode(std::string(32, 'g'))},
        {"GATEWAY_REALTIME_STORE", "redis"},
        {"GATEWAY_REDIS_CONNECTION_STRING", "localhost:6379"},
        {"ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS", "1024"},
        {"GATEWAY_MAX_REGISTERED_ZONES", "64"}};
    auto read = [&] {
        return read_options([&](const char *name) -> std::optional<std::string> {
            auto it = values.find(name);
            if (it == values.end())
                return {};
            return it->second;
        });
    };
    EXPECT_EQ(read().lease, 30s);
    EXPECT_EQ(read().renew_interval(), 10s);
    EXPECT_EQ(read().admission_lease(), 15s);
    for (auto seconds : {6, 10, 300}) {
        values["GATEWAY_SESSION_LEASE_SECONDS"] = std::to_string(seconds);
        EXPECT_EQ(read().lease, std::chrono::seconds(seconds));
    }
    for (auto raw : {"", "5", "301", "-10", "10.5", " 10", "ten"}) {
        values["GATEWAY_SESSION_LEASE_SECONDS"] = raw;
        EXPECT_THROW(read(), std::invalid_argument);
    }
    values.erase("GATEWAY_SESSION_LEASE_SECONDS");
    EXPECT_FALSE(read().ghost_transport_direct);
    for (auto [text, direct] : {std::pair{"redis", false}, {"direct", true}, {"Direct", true}}) {
        values["GATEWAY_GHOST_TRANSPORT"] = text;
        EXPECT_EQ(read().ghost_transport_direct, direct) << text;
    }
    values["GATEWAY_GHOST_TRANSPORT"] = "stream";
    EXPECT_THROW(read(), std::invalid_argument);
}
} // namespace seamless::gateway
