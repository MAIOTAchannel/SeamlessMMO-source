#include <seamless/zonemanager/lease.hpp>
#include <seamless/common/config.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/common/json.hpp>
#include "redis_scripts.hpp"
#include <algorithm>
#include <cctype>

namespace seamless::zonemanager {
namespace json = boost::json;
namespace http = common::http;

namespace {
constexpr std::string_view base = "/internal/zone-outbox-leases/";
constexpr Number max_lease_body = 4096;
constexpr auto credential_header = "X-Zone-Outbox-Lease-Credential";
constexpr auto validator_header = "X-Zone-Outbox-Lease-Validator-Credential";
constexpr auto token_header = "X-Zone-Outbox-Fencing-Token";
constexpr auto leases = "outbox-leases";
constexpr auto guards = "outbox-lease-guards";
constexpr auto counter = "outbox-fencing-counter";
constexpr auto zones = "zones";
constexpr Number max_date = 253402300799999;

std::string all_headers(const http::fields& request, const char* name) {
    std::string value;
    const auto [begin, end] = request.equal_range(name);
    for (auto it = begin; it != end; ++it) {
        if (it != begin) value += ',';
        value += it->value();
    }
    return value;
}

std::size_t utf16_length(std::string_view text) {
    std::size_t size = 0;
    for (unsigned char c : text) {
        if ((c & 0xc0) != 0x80) size += c >= 0xf0 ? 2U : 1U;
    }
    return size;
}

std::string ascii_lower(std::string text) {
    for (char& c : text) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return text;
}

void append_be(std::string& data, std::uint64_t value, int bytes) {
    for (int i = bytes - 1; i >= 0; --i) data.push_back(static_cast<char>((value >> (8 * i)) & 0xff));
}

void append_text(std::string& data, const std::string& value) {
    append_be(data, value.size(), 4);
    data += value;
}

// Boost.JSON collapses duplicate keys. Once the parsed value is known to be a
// flat object, count key delimiters in the original wire body to detect them.
std::size_t property_count(std::string_view body) {
    bool in_string = false, escaped = false;
    std::size_t count = 0;
    for (char c : body) {
        if (escaped) escaped = false;
        else if (in_string && c == '\\') escaped = true;
        else if (c == '"') in_string = !in_string;
        else if (!in_string && c == ':') ++count;
    }
    return count;
}

bool valid_text(const std::string& text) {
    return text.size() <= 128 && !blank(text) && text.find("\xef\xbf\xbd") == std::string::npos;
}

bool guid_n(std::string_view value) {
    return value.size() == 32 && std::ranges::all_of(value, [](unsigned char c) { return std::isxdigit(c) != 0; });
}

enum class Action { acquire, renew, release, validate, check };
struct LeaseRequest {
    LeaseIdentity identity;
    std::string holder, request, mode;
    Number ttl{}, token{}, expiry{};
};

std::optional<LeaseRequest> parse_request(const common::HttpRequest& request, bool validation) {
    const auto size = decimal(all_headers(request, "Content-Length"));
    if (!size || *size <= 0 || *size > max_lease_body) return {};
    boost::system::error_code error;
    const auto doc = json::parse(request.body(), error);
    if (error || !doc.is_object()) return {};
    const auto& fields = doc.as_object();
    if (fields.size() != (validation ? 10U : 9U) || property_count(request.body()) != fields.size()) return {};
    const auto str = [&](const char* key) -> std::string {
        const auto* value = fields.if_contains(key);
        return value && value->is_string() ? std::string(value->as_string()) : "";
    };
    const auto num = [&](const char* key) -> Number {
        const auto* value = fields.if_contains(key);
        return value && value->is_int64() ? value->as_int64() : 0;
    };
    LeaseRequest result{{str("ZoneId"), str("UserId"), str("PlacementId"),
                         num("RuntimeGeneration"), num("SessionEpoch")},
                        str("HolderId"), str("RequestId"), str("Mode")};
    auto& id = result.identity;
    id.placement = ascii_lower(std::move(id.placement));
    if (utf16_length(result.holder) != 32 || utf16_length(result.request) != 32 ||
        !valid_text(id.zone) || !valid_text(id.user) || !common::is_guid_d(id.placement) ||
        id.generation <= 0 || id.generation > maximum_generation || id.epoch <= 0) return {};
    const auto start = result.mode.find_first_not_of(" \t\r\n");
    if (start == std::string::npos) return {};
    result.mode = result.mode.substr(start, result.mode.find_last_not_of(" \t\r\n") - start + 1);
    if (result.mode == "Active" || result.mode == "0" || result.mode == "+0" || result.mode == "-0") result.mode = "active";
    else if (result.mode == "Recovery" || result.mode == "1" || result.mode == "+1") result.mode = "recovery";
    else return {};
    if (validation) {
        const auto token = str("FencingToken");
        result.token = decimal(token).value_or(0);
        result.expiry = num("ExpiresUnixMilliseconds");
        if (result.token <= 0 || token != std::to_string(result.token) ||
            result.expiry <= 0 || result.expiry > max_date) return {};
    } else {
        result.ttl = num("TtlMilliseconds");
        if (result.ttl <= 0 || result.ttl > 3600000) return {};
    }
    return result;
}

common::HttpResponse lease_reply(std::string outcome, Number token = 0, Number expiry = 0, bool validation = false) {
    json::value fencing = token;
    if (validation) fencing = json::string(token ? std::to_string(token) : "");
    return common::response(http::status::ok,
        json::serialize(json::object{{"Outcome", outcome}, {"FencingToken", fencing}, {"ExpiresUnixMilliseconds", expiry}}),
        "application/json; charset=utf-8");
}

Number reply_number(const json::value& value) {
    return value.is_string() ? decimal(value.as_string()).value_or(0) : 0;
}

common::HttpResponse execute(Redis& redis, Action action, const LeaseRequest& request) {
    using std::to_string;
    const auto& identity = request.identity;
    const auto field = identity_field(identity);
    const auto generation = to_string(identity.generation);
    const auto token = to_string(request.token);
    try {
        switch (action) {
        case Action::acquire: {
            if (!guid_n(request.holder) || !guid_n(request.request)) return lease_reply("Invalid");
            const auto reply = redis.eval(scripts::outboxlease_acquire, {zones, leases, counter, guards},
                {request.holder, request.request, field, identity.zone, generation, identity.user,
                 to_string(identity.epoch), ascii_lower(identity.placement), request.mode, to_string(request.ttl)});
            const auto& values = reply.as_array();
            const auto status = values.at(0).as_string();
            if (status == "notlive") return lease_reply("NotLive");
            if (status == "conflict") return lease_reply("Conflict");
            if (status != "acquired" && status != "replay") return lease_reply("Invalid");
            const auto fencing = reply_number(values.at(1));
            const auto expiry = reply_number(values.at(2));
            if (fencing <= 0 || expiry <= 0 || expiry > max_date) return lease_reply("Invalid");
            return lease_reply(status == "acquired" ? "Acquired" : "Replay", fencing, expiry);
        }
        case Action::renew: {
            const auto reply = redis.eval(scripts::outboxlease_renew, {zones, leases, guards},
                {field, request.holder, request.request, request.mode, token, to_string(request.ttl),
                 identity.zone, generation});
            const auto expiry = reply_number(reply);
            return expiry > 0 && expiry <= max_date ? lease_reply("Renewed", request.token, expiry) : lease_reply("Fenced");
        }
        case Action::release: {
            const auto reply = redis.eval(scripts::outboxlease_release, {leases, guards},
                {field, request.holder, request.request, request.mode, token});
            return lease_reply(reply.as_int64() == 1 ? "Released" : "Fenced");
        }
        case Action::validate:
        case Action::check: {
            const auto reply = redis.eval(scripts::outboxlease_validate, {zones, leases, guards},
                {field, request.holder, request.request, request.mode, token, identity.zone, generation, to_string(request.expiry)});
            const auto& values = reply.as_array();
            const auto expiry = values.at(0).as_string() == "valid" ? reply_number(values.at(1)) : 0;
            return expiry > 0 ? lease_reply("Valid", request.token, expiry, true) : lease_reply("Invalid", 0, 0, true);
        }
        }
    } catch (const RedisError&) {
        if (action == Action::validate || action == Action::check) return lease_reply("Unavailable", 0, 0, true);
        return lease_reply(action == Action::acquire ? "Unavailable" : "Fenced");
    }
    return lease_reply("Invalid");
}
}

std::string identity_field(const LeaseIdentity& identity) {
    std::string data;
    append_text(data, identity.zone);
    append_be(data, static_cast<std::uint64_t>(identity.generation), 8);
    append_text(data, identity.user);
    append_be(data, static_cast<std::uint64_t>(identity.epoch), 8);
    append_text(data, ascii_lower(identity.placement));
    const auto digest = common::sha256(data);
    if (!digest) throw std::runtime_error("Unable to derive outbox identity");
    std::string result = "i:";
    constexpr std::string_view hex = "0123456789abcdef";
    for (unsigned char byte : *digest) {
        result += hex[byte >> 4];
        result += hex[byte & 15];
    }
    return result;
}

LeaseCredentials LeaseCredentials::from_environment() {
    const auto required = [](const char* name) {
        auto value = common::env_raw(name);
        if (!value) throw common::ConfigurationError(std::string(name) + " is required.");
        return *value;
    };
    LeaseCredentials result{required("ZONE_OUTBOX_LEASE_ACTIVE_SECRET"),
                            required("ZONE_OUTBOX_LEASE_RECOVERY_SECRET"),
                            required("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET")};
    const auto valid = [](const std::string& secret) {
        const auto size = utf16_length(secret);
        return size >= 16 && size <= 512;
    };
    if (!valid(result.active) || !valid(result.recovery) || !valid(result.validator) ||
        common::fixed_time_equal(result.active, result.recovery) ||
        common::fixed_time_equal(result.active, result.validator) ||
        common::fixed_time_equal(result.recovery, result.validator))
        throw common::ConfigurationError("Outbox lease credentials are invalid.");
    return result;
}

void register_lease_routes(common::HttpServer& server, Redis& redis, LeaseCredentials credentials) {
    const std::pair<std::string_view, Action> routes[] = {{"acquire", Action::acquire}, {"renew", Action::renew},
        {"release", Action::release}, {"validate", Action::validate}, {"check", Action::check}};
    server.use_header([](const common::HttpRequestHeader& request) -> common::HttpHeaderDecision {
        const auto* route = common::current_http_route();
        if (!route || route->method != http::verb::post || !route->pattern.starts_with(base)) return {};
        const auto size = decimal(all_headers(request, "Content-Length"));
        if (!size || *size <= 0 || *size > max_lease_body) {
            auto reply = common::response(http::status::forbidden);
            reply.keep_alive(false);
            return {std::move(reply), {}};
        }
        return {};
    });
    for (const auto& [path, action] : routes) {
        server.route_with_limit(http::verb::post, std::string(base) + std::string(path),
            [&redis, credentials, action](const common::HttpRequest& request, const common::PathParameters&) {
                const auto forbidden = [] { return common::response(http::status::forbidden); };
                const bool validation = action == Action::validate || action == Action::check;
                if (action == Action::validate &&
                    !common::fixed_time_equal(all_headers(request, validator_header), credentials.validator)) return forbidden();
                auto parsed = parse_request(request, validation);
                if (!parsed) return forbidden();
                if (action != Action::validate && !common::fixed_time_equal(all_headers(request, credential_header),
                    parsed->mode == "active" ? credentials.active : credentials.recovery)) return forbidden();
                if (action == Action::renew || action == Action::release) {
                    parsed->token = decimal(all_headers(request, token_header)).value_or(0);
                    if (parsed->token <= 0)
                        return action == Action::release ? forbidden() : common::response(http::status::bad_request);
                }
                return execute(redis, action, *parsed);
            }, max_lease_body);
    }
}
}
