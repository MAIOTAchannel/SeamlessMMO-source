#include <seamless/auth/auth.hpp>
#include <seamless/common/config.hpp>
#include <gtest/gtest.h>
#include <boost/json.hpp>
#include <sqlite3.h>
#include <atomic>
#include <filesystem>
#include <barrier>
#include <future>
#include <sstream>
#include <poll.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include <unistd.h>
#include "auth.pb.h"

namespace seamless::auth {
namespace {
using namespace std::chrono_literals;
const Time now = std::chrono::sys_seconds(1700000000s);
using Variables = std::unordered_map<std::string, std::string>;
Environment environment(Variables values) {
    return [values = std::move(values)](const char* name) -> std::optional<std::string> {
        const auto it = values.find(name);
        return it == values.end() ? std::nullopt : std::optional(it->second);
    };
}

TEST(AuthOptions, DefaultsAndEnvironmentPrecedence) {
    auto config = Options::read(environment({{"AUTH_ENVIRONMENT", " development "},
        {"DOTNET_ENVIRONMENT", "Production"}, {"AUTH_PORT", "65536"}}));
    EXPECT_EQ(config.environment, "development");
    EXPECT_EQ(config.port, 7070);
    EXPECT_EQ(config.database, "auth.db");
    EXPECT_FALSE(config.loopback);
    EXPECT_FALSE(config.proxy_configured);
    EXPECT_TRUE(Options::read(environment({{"AUTH_ENVIRONMENT", "Development"},
        {"AUTH_BIND_LOOPBACK_ONLY", " YES "}})).loopback);
}

TEST(AuthOptions, RejectsInvalidBindingCidrAndCertificateStore) {
    for (const auto* invalid : {"", " ", "maybe", "on"})
        EXPECT_THROW(Options::read(environment({{"AUTH_ENVIRONMENT", "Development"},
            {"AUTH_BIND_LOOPBACK_ONLY", invalid}})), common::ConfigurationError);
    EXPECT_THROW(Options::read(environment({{"AUTH_ENVIRONMENT", "Development"},
        {"AUTH_TRUSTED_PROXY_CIDRS", "127.0.0.1/33"}})), common::ConfigurationError);
    EXPECT_THROW(Options::read(environment({{"AUTH_ENVIRONMENT", "Development"},
        {"AUTH_TLS_CERT_STORE_THUMBPRINT", std::string(40, 'a')}})), common::ConfigurationError);
}

TEST(AuthOptions, ProductionRequiresSecretAndTlsEvenOnLoopback) {
    EXPECT_THROW(Options::read(environment({})), common::ConfigurationError);
    Variables values{{"AUTH_TOKEN_SECRET", "test-only-production-placeholder"}, {"AUTH_BIND_LOOPBACK_ONLY", "true"}};
    EXPECT_THROW(Options::read(environment(values)), common::ConfigurationError);
    values["AUTH_TLS_TERMINATED_BY_PROXY"] = "true";
    EXPECT_TRUE(Options::read(environment(values)).proxy_tls);
    values["AUTH_TLS_TERMINATED_BY_PROXY"] = "false";
    values["AUTH_REQUIRE_HTTPS"] = "false";
    EXPECT_NO_THROW(Options::read(environment(values)));
}

TEST(AuthProxy, ParsesAndNormalizesNetworksAndMappedPeers) {
    ProxyTrust proxies;
    EXPECT_FALSE(proxies.trusted(boost::asio::ip::make_address("10.42.1.2")));
    EXPECT_FALSE(proxies.forwarded_client("203.0.113.1"));
    EXPECT_FALSE(proxies.add("127.0.0.1/33"));
    EXPECT_TRUE(proxies.add("10.42.30.10/16"));
    EXPECT_TRUE(proxies.add("fd00:1234::/48"));
    EXPECT_TRUE(proxies.add("192.0.2.7"));
    EXPECT_TRUE(proxies.trusted(boost::asio::ip::make_address("::ffff:10.42.1.2")));
    EXPECT_TRUE(proxies.trusted(boost::asio::ip::make_address("fd00:1234::1234")));
    EXPECT_TRUE(proxies.trusted(boost::asio::ip::make_address("192.0.2.7")));
    EXPECT_FALSE(proxies.trusted(boost::asio::ip::make_address("192.0.2.8")));
}

TEST(AuthProxy, WalksTrustedHopsAndUsesOnlyTrustedPeerHeaders) {
    ProxyTrust proxies;
    ASSERT_TRUE(proxies.add("10.42.0.0/16"));
    const auto client = proxies.forwarded_client("198.51.100.1, 203.0.113.2, 10.42.3.4");
    ASSERT_TRUE(client);
    EXPECT_EQ(client->to_string(), "203.0.113.2");
    EXPECT_FALSE(proxies.forwarded_client("203.0.113.2, invalid, 10.42.3.4"));
    EXPECT_FALSE(proxies.forwarded_client("10.42.1.1, 10.42.3.4"));
    common::http::fields metadata;
    metadata.insert("x-forwarded-for", "203.0.113.2");
    common::GrpcContext ctx{metadata, {}, {}, {}, {}};
    EXPECT_EQ(remote_key(ctx, proxies, false), "ip:unknown");
    ctx.connection.emplace();
    ctx.connection->remote_address = boost::asio::ip::make_address("127.0.0.1");
    EXPECT_EQ(remote_key(ctx, proxies, true), "ip:ipv4:127.0.0.1");
    ctx.connection->remote_address = boost::asio::ip::make_address("10.42.3.4");
    EXPECT_EQ(remote_key(ctx, proxies, false), "ip:203.0.113.2");
}

TEST(AuthRateLimit, LocksOnThresholdAndActiveLockSurvivesSuccess) {
    RateLimiter limiter(2, 5min, 15min);
    EXPECT_FALSE(limiter.failure("ip:test", now));
    EXPECT_TRUE(limiter.failure("ip:test", now + 5min));
    EXPECT_EQ(limiter.retry_after("ip:test", now + 5min), 15min);
    limiter.success("ip:test", now + 6min);
    EXPECT_EQ(limiter.retry_after("ip:test", now + 20min - 1s), 1s);
    EXPECT_EQ(limiter.retry_after("ip:test", now + 20min), 0s);
    EXPECT_FALSE(limiter.failure("ip:test", now + 20min));
}

TEST(AuthRateLimit, WindowResetSuccessAndBoundedEviction) {
    RateLimiter limiter(2, 1min, 2min, 2);
    EXPECT_FALSE(limiter.failure("x", now));
    EXPECT_FALSE(limiter.failure("x", now + 61s));
    limiter.success("x", now + 61s);
    EXPECT_FALSE(limiter.failure("x", now + 62s));
    EXPECT_TRUE(limiter.failure("x", now + 63s));
    EXPECT_FALSE(limiter.failure("y", now + 64s));
    EXPECT_FALSE(limiter.failure("z", now + 65s));
    EXPECT_EQ(limiter.retry_after("x", now + 65s), 0s);
    EXPECT_EQ(username_key("　ÜsER "), "user:üser");
    EXPECT_NE(username_key("ip:test"), "ip:test");
}

TEST(AuthRateLimit, KeepsFailureAtWindowBoundaryButDropsItOneTickLater) {
    RateLimiter at_boundary(2, 5min, 15min);
    RateLimiter past_boundary(2, 5min, 15min);
    ASSERT_FALSE(at_boundary.failure("user:test", now));
    ASSERT_FALSE(past_boundary.failure("user:test", now));
    EXPECT_TRUE(at_boundary.failure("user:test", now + 5min));
    EXPECT_FALSE(past_boundary.failure("user:test", now + 5min + Time::duration{1}));
}

TEST(AuthRateLimit, LoginUsernameKeysUseBoundedStorageWithExistingEquivalence) {
    EXPECT_EQ(login_username_key("　ÜsER "), login_username_key("üser"));
    EXPECT_EQ(login_username_key(" A\tB "), login_username_key("a\tb"));
    EXPECT_EQ(login_username_key("　\r\n"), std::optional(std::string{}));
    const std::string long_name(4 * 1024 * 1024 - 8, 'A');
    const auto digest = login_username_key(long_name);
    ASSERT_TRUE(digest);
    EXPECT_EQ(digest->size(), 5U + 32U);
    EXPECT_NE(digest, login_username_key(long_name + "X"));
    EXPECT_NE(login_username_key("ip:test"), "ip:test");
}

TEST(AuthPassword, SaltHashAndPersistedIterationCount) {
    const auto fixed_salt = [](std::span<unsigned char> target) {
        std::fill(target.begin(), target.end(), 1);
        return true;
    };
    const auto stored = hash_password("test-pass", fixed_salt);
    ASSERT_TRUE(stored);
    EXPECT_EQ(stored->iterations, 100000);
    EXPECT_EQ(stored->salt, std::string(16, '\1'));
    EXPECT_EQ(stored->hash.size(), 32);
    EXPECT_TRUE(verify_password("test-pass", *stored));
    EXPECT_FALSE(verify_password("test-fail", *stored));
    const PasswordHash legacy{"salt", *common::pbkdf2_sha256("test-pass", "salt", 231, 24), 231};
    EXPECT_TRUE(verify_password("test-pass", legacy));
    EXPECT_FALSE(verify_password("test-pass", {legacy.salt, legacy.hash, 232}));
    EXPECT_FALSE(credential_error("日本語_４", "😀😀😀😀"));
    EXPECT_TRUE(credential_error("𐐀ab", "12345678"));
}

TEST(AuthToken, V3ClaimsExpiryAndSignature) {
    constexpr auto guid = "10325476-98ba-4cde-8f01-23456789abcd";
    constexpr auto secret = "test-token-key";
    const auto token = common::issue_auth_token(common::AuthTokenVersion::v3, "test-user", "Display",
        guid, now, 24h, secret);
    ASSERT_TRUE(token);
    const auto claims = common::validate_auth_token(*token, secret, now);
    ASSERT_TRUE(claims);
    EXPECT_EQ(claims->user_id, "test-user");
    EXPECT_EQ(claims->auth_session_id, guid);
    EXPECT_EQ(claims->expires_at, now + 24h);
    EXPECT_FALSE(common::validate_auth_token(*token, secret, now + 25h));
    EXPECT_FALSE(common::validate_auth_token(*token, "different-key", now));
    EXPECT_FALSE(common::validate_auth_token(*token + "a", secret, now));
}

class AuthStore : public testing::Test {
protected:
    const std::filesystem::path path = std::filesystem::temp_directory_path() /
        ("auth-" + *common::make_guid() + ".db");
    const UserStore store{path.string()};

    void TearDown() override { std::filesystem::remove(path); }
};

common::HttpCall rpc_call(unsigned short port, std::string_view method) {
    common::HttpCall call;
    call.url = "http://127.0.0.1:" + std::to_string(port) + "/auth.v1.AuthService/" + std::string(method);
    return call;
}

TEST_F(AuthStore, ConcurrentRegistrationOverSeparateConnectionsCreatesOneAccount) {
    ASSERT_EQ(store.initialize(), StoreError::none);
    const auto options = Options::read(environment({{"AUTH_ENVIRONMENT", "Development"}}));
    AuthMetrics metrics;
    common::HttpServerOptions listener;
    listener.workers = 4;
    common::HttpServer server(listener);
    register_service(server, options, store, metrics);
    const auto port = server.start();
    std::barrier start(2);
    const auto register_user = [&](std::string_view username) {
        ::auth::v1::RegisterRequest request;
        ::auth::v1::RegisterReply reply;
        request.set_username(username.data(), username.size());
        request.set_password("registration-fixture");
        start.arrive_and_wait();
        const auto result = common::grpc_unary(rpc_call(port, "Register"), request, reply);
        return std::make_pair(result.status, reply);
    };
    auto first = std::async(std::launch::async, register_user, "SameUser");
    auto second = std::async(std::launch::async, register_user, "sameuser");
    const auto [first_status, first_reply] = first.get();
    const auto [second_status, second_reply] = second.get();
    EXPECT_EQ(first_status.code, 0);
    EXPECT_EQ(second_status.code, 0);
    ASSERT_NE(first_reply.success(), second_reply.success());
    const auto& failure = first_reply.success() ? second_reply : first_reply;
    EXPECT_EQ(failure.error(), "Username is already taken.");
    EXPECT_EQ(store.count().value, 1);
}

TEST_F(AuthStore, UnknownUserStillRunsOnePasswordDerivationAndReturnsNormalFailure) {
    ASSERT_EQ(store.initialize(), StoreError::none);
    const auto options = Options::read(environment({{"AUTH_ENVIRONMENT", "Development"}}));
    AuthMetrics metrics;
    common::HttpServer server;
    register_service(server, options, store, metrics);
    const auto port = server.start();
    ::auth::v1::LoginRequest request;
    ::auth::v1::LoginReply reply;
    request.set_username("Nobody");
    request.set_password("login-fixture");
    const auto result = common::grpc_unary(rpc_call(port, "Login"), request, reply);
    ASSERT_EQ(result.status.code, 0);
    EXPECT_FALSE(reply.success());
    EXPECT_EQ(reply.error(), "Invalid username or password.");
    EXPECT_NE(metrics.metrics.render().find("auth_pbkdf2_duration_seconds_count 1\n"), std::string::npos);
}

class SqliteProcessLock {
public:
    enum class Mode { exclusive, writer };

    explicit SqliteProcessLock(const std::filesystem::path& db_path, Mode mode = Mode::exclusive) {
        int sockets[2];
        if (socketpair(AF_UNIX, SOCK_STREAM, 0, sockets) != 0) return;
        pid_ = fork();
        if (pid_ == 0) {
            close(sockets[0]);
            sqlite3* db = nullptr;
            const auto* begin = mode == Mode::exclusive ? "BEGIN EXCLUSIVE;" : "BEGIN IMMEDIATE;";
            if (sqlite3_open_v2(db_path.c_str(), &db, SQLITE_OPEN_READWRITE, nullptr) != SQLITE_OK ||
                sqlite3_exec(db, begin, nullptr, nullptr, nullptr) != SQLITE_OK)
                _exit(1);
            char byte = 'L';
            if (write(sockets[1], &byte, 1) != 1 || read(sockets[1], &byte, 1) != 0)
                _exit(2);
            if (sqlite3_exec(db, "ROLLBACK;", nullptr, nullptr, nullptr) != SQLITE_OK) _exit(3);
            _exit(sqlite3_close(db) == SQLITE_OK ? 0 : 4);
        }
        close(sockets[1]);
        socket_ = sockets[0];
    }

    bool locked() const {
        pollfd ready{socket_, POLLIN, 0};
        char byte = '\0';
        return pid_ > 0 && poll(&ready, 1, 3000) == 1 &&
            read(socket_, &byte, 1) == 1 && byte == 'L';
    }

    bool release() {
        if (socket_ >= 0) {
            close(socket_);
            socket_ = -1;
        }
        if (pid_ <= 0) return false;
        int status = 0;
        const auto child = std::exchange(pid_, -1);
        return waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0;
    }

    ~SqliteProcessLock() { release(); }
    SqliteProcessLock(const SqliteProcessLock&) = delete;
    SqliteProcessLock& operator=(const SqliteProcessLock&) = delete;
private:
    pid_t pid_ = -1;
    int socket_ = -1;
};

TEST_F(AuthStore, WaitsForExclusiveSqliteLockHeldByAnotherProcess) {
    ASSERT_EQ(store.initialize(), StoreError::none);
    SqliteProcessLock lock(path);
    ASSERT_TRUE(lock.locked());
    std::promise<void> starting;
    auto writer = std::async(std::launch::async, [&] {
        starting.set_value();
        return store.insert({"new-id", "Created", {"salt", "hash", 1000}}, now);
    });
    starting.get_future().wait();
    const auto while_locked = writer.wait_for(250ms);
    EXPECT_TRUE(lock.release());
    EXPECT_EQ(while_locked, std::future_status::timeout);
    EXPECT_EQ(writer.get(), StoreError::none);
    ASSERT_TRUE(store.count());
    EXPECT_EQ(store.count().value, 1);
}

TEST_F(AuthStore, HealthRoutesRespondWhileEveryLoginHandlerWaitsToWrite) {
    ASSERT_EQ(store.initialize(), StoreError::none);
    const auto hash = hash_password("login-fixture");
    ASSERT_TRUE(hash);
    ASSERT_EQ(store.insert({"login-id", "KnownUser", *hash}, now), StoreError::none);
    // A reserved SQLite lock blocks updates while allowing readiness and metrics to read.
    SqliteProcessLock lock(path, SqliteProcessLock::Mode::writer);
    ASSERT_TRUE(lock.locked());

    auto options = Options::read(environment({{"AUTH_ENVIRONMENT", "Development"}}));
    options.loopback = true;
    options.port = 0;
    const auto listener = make_http_options(options);
    ASSERT_EQ(listener.handler_workers, 4U);
    std::atomic<unsigned> clock_calls{0};
    std::promise<void> all_handlers_started;
    auto started = all_handlers_started.get_future();
    AuthMetrics metrics;
    common::HttpServer server(listener);
    register_service(server, options, store, metrics, [&] {
        // Before the blocked UPDATE, each login reads the clock at entry and after PBKDF2.
        if (++clock_calls == 2 * listener.handler_workers) all_handlers_started.set_value();
        return now;
    });
    const auto port = server.start();
    std::vector<std::future<bool>> logins;
    for (unsigned i = 0; i < listener.handler_workers; ++i) {
        logins.push_back(std::async(std::launch::async, [port] {
            ::auth::v1::LoginRequest request;
            ::auth::v1::LoginReply reply;
            request.set_username("KnownUser");
            request.set_password("login-fixture");
            auto call = rpc_call(port, "Login");
            call.timeout = 12s;
            const auto result = common::grpc_unary(std::move(call), request, reply);
            return result.status.code == 0 && reply.success();
        }));
    }
    EXPECT_EQ(started.wait_for(5s), std::future_status::ready);
    const std::pair<std::string_view, std::string_view> health_checks[]{
        {"/healthz", "\"ok\""}, {"/readyz", "\"ready\""}, {"/metrics", "auth_users_total 1\n"}
    };
    for (const auto& [route, body] : health_checks) {
        SCOPED_TRACE(route);
        common::HttpCall call;
        call.url = "http://127.0.0.1:" + std::to_string(port) + std::string(route);
        call.timeout = 1s;
        const auto result = common::http_request(call);
        EXPECT_FALSE(result.error) << result.error.message();
        EXPECT_TRUE(result.response);
        if (result.response) {
            EXPECT_EQ(result.response->result(), common::http::status::ok);
            EXPECT_NE(result.response->body().find(body), std::string::npos);
        }
    }
    for (auto& login : logins) EXPECT_EQ(login.wait_for(0ms), std::future_status::timeout);
    EXPECT_TRUE(lock.release());
    for (auto& login : logins) EXPECT_TRUE(login.get());
    server.stop();
    server.wait_for_handlers();
}

TEST_F(AuthStore, MigratesLegacyDbAndPreservesRows) {
    sqlite3* handle = nullptr;
    ASSERT_EQ(sqlite3_open(path.string().c_str(), &handle), SQLITE_OK);
    const int created = sqlite3_exec(handle,
        "CREATE TABLE users(user_id TEXT PRIMARY KEY, username TEXT NOT NULL UNIQUE COLLATE NOCASE,"
        " password_salt BLOB NOT NULL,password_hash BLOB NOT NULL,hash_iterations INTEGER NOT NULL,"
        " created_at_utc TEXT NOT NULL,last_login_utc TEXT);"
        "INSERT INTO users VALUES('id','Original',x'cafe',x'babe',123,'2026-01-01T00:00:00.0000000Z',NULL);",
        nullptr, nullptr, nullptr);
    sqlite3_close(handle);
    ASSERT_EQ(created, SQLITE_OK);
    EXPECT_FALSE(store.has_revision().value);
    ASSERT_EQ(store.initialize(), StoreError::none);
    EXPECT_TRUE(store.has_revision().value);
    const auto user = store.find("original");
    ASSERT_TRUE(user && user.value);
    EXPECT_EQ(user.value->password.iterations, 123);
    EXPECT_EQ(user.value->password.salt, "\xca\xfe");
    EXPECT_EQ(store.count().value, 1);
    EXPECT_EQ(store.insert({"other", "ORIGINAL", {"salt", "hash", 1}}, now), StoreError::constraint);
    EXPECT_EQ(store.update_login("id", now), StoreError::none);
    const auto list = store.list("ORIG", 50, 0);
    ASSERT_EQ(list.value.size(), 1U);
    EXPECT_EQ(list.value[0].last_login, format_time(now));
    EXPECT_EQ(list.value[0].version, 0);
}

TEST_F(AuthStore, CliMutationsAndOptimisticConcurrency) {
    ASSERT_EQ(store.initialize(), StoreError::none);
    const auto env = environment({{"AUTH_ENVIRONMENT", "Development"}, {"AUTH_DB_PATH", path.string()}});
    auto run = [&](std::string text) {
        std::istringstream input(std::move(text));
        std::ostringstream output;
        EXPECT_EQ(run_cli(input, output, env), 0);
        return boost::json::parse(output.str()).as_object();
    };
    auto added = run(R"({"action":"create","username":"User_abc","password":"test-pass"})");
    ASSERT_EQ(added.at("ok"), true);
    auto user = added.at("row").as_object();
    const std::string id(user.at("userId").as_string());
    EXPECT_EQ(user.at("version"), "0");
    EXPECT_EQ(user.at("lastLoginUtc"), nullptr);
    const auto result = run("\xef\xbb\xbf{\"action\":\"list\",\"search\":\"_\"}");
    EXPECT_EQ(result.at("rows").as_array().size(), 1U);
    auto edit = run("{\"action\":\"update\",\"username\":\"Userxyz\",\"version\":\"0\",\"userId\":\"" + id + "\"}");
    EXPECT_EQ(edit.at("row").as_object().at("version"), "1");
    const std::string delete_prefix = "{\"action\":\"delete\",\"userId\":\"" + id + "\",\"version\":\"";
    EXPECT_EQ(run(delete_prefix + "0\"}").at("status"), 409);
    EXPECT_EQ(run(delete_prefix + "1\"}").at("changed"), 1);
    EXPECT_EQ(store.count().value, 0);
}
}
}
