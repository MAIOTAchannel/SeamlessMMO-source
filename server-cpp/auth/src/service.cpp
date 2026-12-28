#include <seamless/auth/auth.hpp>
#include <seamless/common/log.hpp>
#include <boost/json/serialize.hpp>
#include <algorithm>
#include "auth.pb.h"

namespace seamless::auth {
namespace {
namespace http = common::http;
namespace wire = ::auth::v1;
using namespace std::chrono_literals;
using Json = boost::json::object;
using common::GrpcStatus;

constexpr auto lifetime = 24h;
constexpr auto rate_error = "Too many attempts. Try again later.";
const std::vector<double> detail_buckets{.001, .0025, .005, .01, .02, .05, .1, .25, .5, 1.0};
const std::vector<double> operation_buckets{.001, .0025, .005, .01, .02, .05, .1, .25, .5, 1.0, 1.5, 2.5, 5.0};
const auto service_error = common::grpc_handler_failure();
const PasswordHash unknown_user_hash{
    std::string(PasswordHash::salt_size, '\0'),
    std::string(PasswordHash::hash_size, '\0'),
    PasswordHash::default_iterations,
};

struct Observation {
    AuthMetrics& metrics;
    const char* operation;
    const char* outcome = "error";
    Stopwatch::time_point start = Stopwatch::now();
    ~Observation() { metrics.record(operation, outcome, start); }
};

class Service {
public:
    Service(const Options& options, const UserStore& store, AuthMetrics& metrics, Clock clock,
            common::RandomSource random)
        : options_(options), store_(store), metrics_(metrics), clock_(std::move(clock)),
          random_(std::move(random)), server_id_(common::resolve_server_id("auth", {"AUTH_SERVER_ID", "POD_NAME"})) {}

    GrpcStatus register_user(const wire::RegisterRequest& req, wire::RegisterReply& reply,
                             const common::GrpcContext& context) {
        Observation observation{metrics_, "register"};
        const auto now = clock_();
        const auto ip = remote_key(context, options_.proxies, options_.loopback);
        const auto retry = registrations_.retry_after(ip, now);
        if (retry > 0s) return limited(reply, observation, ip, retry);
        if (const auto error = credential_error(req.username(), req.password())) {
            registrations_.failure(ip, now);
            audit("auth.register", "invalid_format", ip);
            observation.outcome = "failure";
            reply.set_error(*error);
            return {};
        }
        auto hash = hash_password(req.password(), random_, &metrics_);
        auto id = common::make_guid(random_);
        if (!hash || !id) return service_error;
        std::erase(*id, '-');
        const User user{std::move(*id), req.username(), std::move(*hash)};
        const auto inserted = store_.insert(user, clock_());
        if (inserted == StoreError::constraint) {
            registrations_.failure(ip, now);
            audit("auth.register", "duplicate_username", ip);
            observation.outcome = "failure";
            reply.set_error("Username is already taken.");
            return {};
        }
        if (inserted != StoreError::none) return service_error;
        registrations_.success(ip, now);
        audit("auth.register", "success", ip, {{"username", user.username}, {"userId", user.id}}, user.id);
        observation.outcome = "success";
        auto token = issue(user, now);
        if (!token) return service_error;
        fill_reply(reply, user.id, std::move(*token), now);
        return {};
    }

    GrpcStatus login(const wire::LoginRequest& req, wire::LoginReply& reply, const common::GrpcContext& context) {
        Observation observation{metrics_, "login"};
        const auto now = clock_();
        const auto ip = remote_key(context, options_.proxies, options_.loopback);
        const auto username = login_username_key(req.username());
        if (!username) return service_error;
        const auto retry = std::max(logins_.retry_after(ip, now), logins_.retry_after(*username, now));
        if (retry > 0s) return limited(reply, observation, ip, retry);
        const auto user = store_.find(req.username());
        if (!user) return service_error;
        const auto& hash = user.value ? user.value->password : unknown_user_hash;
        const bool matches = verify_password(req.password(), hash, &metrics_);
        if (!user.value || !matches) {
            const bool ip_locked = logins_.failure(ip, now);
            const bool user_locked = logins_.failure(*username, now);
            audit("auth.login", "failure", ip, {{"lockedOut", ip_locked || user_locked ? "true" : "false"}});
            observation.outcome = "failure";
            reply.set_error("Invalid username or password.");
            return {};
        }
        auto token = issue(*user.value, now);
        if (!token || store_.update_login(user.value->id, clock_()) != StoreError::none) return service_error;
        logins_.success(ip, now);
        logins_.success(*username, now);
        audit("auth.login", "success", ip, {{"username", user.value->username}, {"userId", user.value->id},
              {"expiresAt", format_time(now + lifetime, true)}}, user.value->id);
        observation.outcome = "success";
        fill_reply(reply, user.value->id, std::move(*token), now);
        return {};
    }

    GrpcStatus validate(const wire::ValidateTokenRequest& req, wire::ValidateTokenReply& reply,
                        const common::GrpcContext& context) const {
        const auto ip = remote_key(context, options_.proxies, options_.loopback);
        const auto claims = common::validate_auth_token(req.auth_token(), options_.secret, clock_());
        if (!claims) {
            audit("auth.validate", "failure", ip);
            return {};
        }
        audit("auth.validate", "success", ip, {{"userId", claims->user_id},
              {"expiresAt", format_time(claims->expires_at, true)}}, claims->user_id);
        reply.set_valid(true);
        reply.set_user_id(claims->user_id);
        reply.set_expires_at_unix(claims->expires_at.time_since_epoch().count());
        return {};
    }

private:
    template<typename Reply>
    GrpcStatus limited(Reply& reply, Observation& observation, const std::string& ip, Time::duration retry) {
        audit(std::string("auth.") + observation.operation, "rate_limited", ip,
              {{"retryAfterSeconds", std::to_string(std::chrono::duration_cast<std::chrono::seconds>(retry).count())}});
        observation.outcome = "rate_limited";
        reply.set_error(rate_error);
        return {};
    }

    template<typename Reply>
    static void fill_reply(Reply& reply, const std::string& id, std::string token, Time now) {
        reply.set_success(true);
        reply.set_user_id(id);
        reply.set_auth_token(std::move(token));
        reply.set_expires_at_unix(std::chrono::floor<std::chrono::seconds>(now + lifetime).time_since_epoch().count());
    }

    std::optional<std::string> issue(const User& user, Time now) const {
        const auto session = common::make_guid(random_);
        if (!session) return {};
        return common::issue_auth_token(common::AuthTokenVersion::v3, user.id, user.username,
                                       *session, now, lifetime, options_.secret);
    }

    void audit(std::string event, std::string outcome, const std::string& ip, Json fields = {},
               std::string player = {}) const {
        common::StructuredEvent entry;
        entry.source = "auth";
        entry.server_id = server_id_;
        entry.event = std::move(event);
        entry.outcome = std::move(outcome);
        entry.player_id = std::move(player);
        fields["remoteIp"] = ip;
        entry.extra = std::move(fields);
        entry.timestamp = clock_();
        common::write_event(entry);
    }

    const Options& options_;
    const UserStore& store_;
    AuthMetrics& metrics_;
    Clock clock_;
    common::RandomSource random_;
    std::string server_id_;
    RateLimiter registrations_{20, 10min, 15min};
    RateLimiter logins_{10, 5min, 15min};
};

auto json_response(std::string body) {
    return common::response(http::status::ok, std::move(body), "application/json; charset=utf-8");
}

constexpr common::GrpcReceiveOptions receive_limits{.max_message_size = 4 * 1024 * 1024};

template<typename Request, typename Reply>
void unary(common::HttpServer& server, std::string path, std::shared_ptr<Service> service,
           GrpcStatus (Service::*method)(const Request&, Reply&, const common::GrpcContext&)) {
    common::register_grpc_unary<Request, Reply>(server, std::move(path),
        [service = std::move(service), method](const auto& request, auto& reply, const auto& context) {
            return ((*service).*method)(request, reply, context);
        }, {}, receive_limits);
}
}

AuthMetrics::AuthMetrics()
    : operations(metrics.counter("auth_operations_total", "Login and registration operations by result.",
                                 {"operation", "outcome"})),
      duration(metrics.histogram("auth_operation_duration_seconds", "Login and registration operation duration.",
                                 operation_buckets, {"operation", "outcome"})),
      pbkdf2(metrics.histogram("auth_pbkdf2_duration_seconds", "PBKDF2 hash and verification duration.", detail_buckets)),
      sqlite(metrics.histogram("auth_sqlite_operation_duration_seconds", "SQLite INSERT, SELECT, and UPDATE duration.",
                               detail_buckets, {"operation"})),
      version(metrics.gauge("auth_route_metrics_version", "Version of Auth route observations.")),
      users(metrics.gauge("auth_users_total", "Number of registered users.")) {
    version.set(1);
}

void AuthMetrics::record(std::string_view operation, std::string_view outcome, Stopwatch::time_point start) {
    const common::Metrics::Labels labels{std::string(operation), std::string(outcome)};
    operations.add(1, labels);
    duration.observe(elapsed(start), labels);
}

double elapsed(Stopwatch::time_point start) {
    return std::chrono::duration<double>(Stopwatch::now() - start).count();
}

void register_service(common::HttpServer& server, const Options& options, const UserStore& store,
                      AuthMetrics& metrics, Clock clock, common::RandomSource random) {
    auto service = std::make_shared<Service>(options, store, metrics, clock, std::move(random));
    unary(server, "/auth.v1.AuthService/Register", service, &Service::register_user);
    unary(server, "/auth.v1.AuthService/Login", service, &Service::login);
    common::register_grpc_unary<wire::ValidateTokenRequest, wire::ValidateTokenReply>(server,
        "/auth.v1.AuthService/ValidateToken", [service](const auto& request, auto& reply, const auto& context) {
            return service->validate(request, reply, context);
        }, {}, receive_limits);
    // The C# host maps gRPC-Web without a CORS policy.
    for (const auto* path : {"/auth.v1.AuthService/Register", "/auth.v1.AuthService/Login",
                            "/auth.v1.AuthService/ValidateToken"}) {
        server.route(http::verb::options, path, [](const auto&, const auto&) {
            auto reply = common::response(http::status::method_not_allowed);
            reply.set(http::field::allow, "POST");
            return reply;
        });
    }
    server.route(http::verb::get, "/", [](const auto&, const auto&) {
        return common::response(http::status::ok, "AuthServer gRPC is running.", "text/plain; charset=utf-8");
    });
    const common::HttpRouteOptions health_route{.body_limit = {}, .health_check = true};
    server.route_with_options(http::verb::get, "/healthz",
        [](const auto&, const auto&) { return json_response("\"ok\""); }, health_route);
    server.route_with_options(http::verb::get, "/readyz", [&store](const auto&, const auto&) {
        if (store.count()) return json_response("\"ready\"");
        common::plain_log("WARN", "readiness probe failed: SqliteException");
        return common::response(http::status::service_unavailable);
    }, health_route);
    server.route(http::verb::get, "/api/auth/stats", [&store, clock](const auto&, const auto&) {
        const auto count = store.count();
        if (!count) return common::response(http::status::internal_server_error);
        return json_response(boost::json::serialize(Json{
            {"generatedAtUtc", format_time(clock(), false, true)}, {"userCount", count.value}}));
    });
    server.route_with_options(http::verb::get, "/metrics", [&store, &metrics](const auto&, const auto&) {
        const auto count = store.count();
        if (!count) return common::response(http::status::service_unavailable);
        metrics.users.set(static_cast<double>(count.value));
        return common::response(http::status::ok, metrics.metrics.render() + common::render_process_metrics(), "text/plain; version=0.0.4; charset=utf-8");
    }, health_route);
}
}
