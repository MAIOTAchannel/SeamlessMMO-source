#pragma once

#include <seamless/common/crypto.hpp>
#include <seamless/common/grpc_web.hpp>
#include <seamless/common/metrics.hpp>
#include <seamless/common/auth_token.hpp>
#include <boost/asio/ip/address.hpp>
#include <cstdint>
#include <mutex>
#include <unordered_map>
#include <vector>

namespace seamless::auth {
using Address = boost::asio::ip::address;
using Time = common::AuthTime;
using Clock = std::function<Time()>;
using Stopwatch = std::chrono::steady_clock;
Time utc_now();
std::string format_time(Time time, bool offset = false, bool trim_fraction = false);
std::size_t utf16_length(std::string_view text);
std::string_view trim(std::string_view text);
std::optional<std::string> credential_error(std::string_view username, std::string_view password);
std::string username_key(std::string_view username);
std::optional<std::string> login_username_key(std::string_view username);

class ProxyTrust {
public:
    bool add(std::string_view cidr);
    bool trusted(Address address) const;
    std::optional<Address> forwarded_client(std::string_view chain) const;
private:
    std::vector<std::pair<Address, int>> networks_;
};
std::string remote_key(const common::GrpcContext& context, const ProxyTrust& proxies, bool loopback);

using Environment = std::function<std::optional<std::string>(const char*)>;
struct Options {
    std::string environment, secret, database, certificate, key, certificate_password;
    unsigned short port = 7070;
    bool proxy_tls = false, loopback = false;
    bool proxy_configured = false;
    ProxyTrust proxies;
    static Options read(const Environment& env);
    std::string describe() const;
};

common::HttpServerOptions make_http_options(const Options& options);

class RateLimiter {
public:
    RateLimiter(std::size_t failures, Time::duration window, Time::duration lockout,
                std::size_t capacity = 20000);
    Time::duration retry_after(const std::string& key, Time now) const;
    bool failure(const std::string& key, Time now);
    void success(const std::string& key, Time now);
private:
    struct Attempts {
        std::vector<Time> failures;
        Time locked_until = Time::min();
        Time touched{};
        std::uint64_t inserted = 0;
    };
    std::size_t failures_, capacity_;
    Time::duration window_, lockout_;
    mutable std::mutex mutex_;
    std::unordered_map<std::string, Attempts> entries_;
    std::uint64_t next_sequence_ = 0;
};

struct AuthMetrics {
    common::Metrics metrics;
    common::Metrics::Metric operations, duration, pbkdf2, sqlite, version, users;
    AuthMetrics();
    void record(std::string_view operation, std::string_view outcome, Stopwatch::time_point start);
};
double elapsed(Stopwatch::time_point start);

struct PasswordHash {
    static constexpr int salt_size = 16;
    static constexpr int hash_size = 32;
    static constexpr int default_iterations = 100000;
    std::string salt, hash;
    int iterations = 0;
};
std::optional<PasswordHash> hash_password(std::string_view password,
    const common::RandomSource& random = common::secure_random, AuthMetrics* metrics = nullptr);
bool verify_password(std::string_view password, const PasswordHash& stored, AuthMetrics* metrics = nullptr);
struct User {
    std::string id, username;
    PasswordHash password;
};
struct ManagedUser {
    std::string id, username, created;
    std::optional<std::string> last_login;
    std::int64_t version = 0;
};
enum class StoreError { none, sqlite, busy, constraint, conflict };
template<typename T>
struct StoreResult {
    T value{};
    StoreError error = StoreError::none;
    explicit operator bool() const { return error == StoreError::none; }
};
class UserStore {
public:
    explicit UserStore(std::string path, bool existing = false, AuthMetrics* metrics = nullptr);
    StoreError initialize() const;
    StoreResult<bool> has_revision() const;
    StoreError insert(const User& user, Time now) const;
    StoreResult<std::optional<User>> find(std::string_view username) const;
    StoreError update_login(std::string_view id, Time now) const;
    StoreResult<std::int64_t> count() const;
    StoreResult<std::vector<ManagedUser>> list(std::string_view search, int limit, int offset) const;
    StoreResult<ManagedUser> create(const User& user, Time now) const;
    StoreResult<ManagedUser> update(std::string_view id, std::int64_t version, std::string_view username,
                                   const std::optional<PasswordHash>& password) const;
    StoreError remove(std::string_view id, std::int64_t version) const;
private:
    std::string path_;
    bool existing_;
    AuthMetrics* metrics_;
};

int run_cli(std::istream& input, std::ostream& output, const Environment& env);
void register_service(common::HttpServer& server, const Options& options, const UserStore& store,
    AuthMetrics& metrics, Clock clock = utc_now, common::RandomSource random = common::secure_random);
}
