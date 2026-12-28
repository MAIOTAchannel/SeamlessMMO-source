#include <seamless/gateway/config.hpp>
#include <seamless/gateway/progress_placement.hpp>
#include <seamless/gateway/progress_security.hpp>
#include <seamless/gameshared/zone_transfer.hpp>
#include <array>
#include <seamless/gateway/text.hpp>
#include <seamless/common/crypto.hpp>
#include <boost/url.hpp>
#include <boost/asio/ip/address.hpp>
#include <algorithm>
#include <charconv>
#include <limits>
#include <boost/locale/encoding_utf.hpp>
#include <cwctype>
#include <locale.h>
#include <stdexcept>

namespace seamless::gateway {
namespace {
std::string trim(const std::string &s) {
    return std::string(dotnet_trim(s));
}
enum class IntegerStyle { digits_only, signed_whitespace };
int integer(std::string_view s, int fallback, IntegerStyle style = IntegerStyle::digits_only) {
    if (style == IntegerStyle::signed_whitespace) {
        constexpr std::string_view whitespace = " \t\n\v\f\r";
        const auto first = s.find_first_not_of(whitespace);
        if (first == s.npos) return fallback;
        s = s.substr(first, s.find_last_not_of(whitespace) - first + 1);
        if (s.front() == '+') {
            s.remove_prefix(1);
            if (s.empty() || s.front() == '-') return fallback;
        }
    } else if (s.empty() || s.front() == '-') {
        return fallback;
    }
    int v{};
    auto [end, err] = std::from_chars(s.data(), s.data() + s.size(), v);
    return err == std::errc{} && end == s.data() + s.size() ? v : fallback;
}
std::u16string utf16(const std::string &s) {
    return boost::locale::conv::utf_to_utf<char16_t>(s, boost::locale::conv::stop);
}
struct UnicodeLocale {
    locale_t locale = newlocale(LC_CTYPE_MASK, "C.UTF-8", nullptr);
    ~UnicodeLocale() {
        if (locale)
            freelocale(locale);
    }
};
bool letter_or_digit(char16_t c) {
    static const UnicodeLocale data;
    return data.locale && iswalnum_l(c, data.locale);
}
std::string normalize_id(const std::string &raw) {
    static const UnicodeLocale data;
    auto s = utf16(trim(raw));
    if (s.size() > 64)
        s.resize(64);
    for (auto &c : s) {
        if (letter_or_digit(c))
            c = static_cast<char16_t>(towlower_l(c, data.locale));
        else if (c != u'_' && c != u'.')
            c = u'-';
    }
    auto first = s.find_first_not_of(u'-');
    if (first == s.npos)
        return {};
    return boost::locale::conv::utf_to_utf<char>(s.substr(first, s.find_last_not_of(u'-') - first + 1));
}
void reject(const std::string &reason) { throw std::invalid_argument(reason); }
bool valid_origin(const std::string &raw, bool require_loopback_http = true) {
    auto parsed = boost::urls::parse_uri(raw);
    if (!parsed)
        return false;
    auto u = *parsed;
    if (!u.has_authority() || u.host().empty() || u.has_userinfo() || u.has_query() || u.has_fragment() ||
        !(u.path().empty() || u.path() == "/"))
        return false;
    if (u.scheme_id() == boost::urls::scheme::https)
        return true;
    boost::system::error_code error;
    auto ip = boost::asio::ip::make_address(u.host_address(), error);
    return u.scheme_id() == boost::urls::scheme::http &&
           (!require_loopback_http || gameshared::equals_ordinal_ignore_case(u.host(), "localhost") || (!error && ip.is_loopback()));
}
} // namespace
unsigned Options::effective_progress_placement_limit() const {
    using Bridge = ProgressPlacementBridge;
    return progress_placement_limit.value_or(static_cast<unsigned>(std::clamp(
        max_placements, static_cast<int>(Bridge::default_limit), static_cast<int>(Bridge::maximum_limit))));
}
Options read_options(const Environment &env) {
    auto value = [&](const char *name, std::string fallback = "") {
        auto v = env(name);
        return v && !trim(*v).empty() ? *v : fallback;
    };
    if (!gameshared::equals_ordinal_ignore_case(trim(value("GATEWAY_PROGRESS_MODE")), "remote"))
        reject("GatewayServer requires GATEWAY_PROGRESS_MODE=remote.");
    if (!valid_origin(value("PROGRESS_SERVICE_ADDRESS")))
        reject("Invalid PROGRESS_SERVICE_ADDRESS");
    auto auth = trim(value("AUTH_TOKEN_SECRET", "SomeAuthTokenSecret"));
    auto server = trim(value("GATEWAY_SERVER_SECRET", "SomeServerSecret"));
    Options options;
    options.key = trim(value("GATEWAY_CONNECTION_KEY", "SomeConnectionKey"));
    auto progress = trim(value("PROGRESS_SERVICE_SECRET")),
         validator = trim(value("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"));
    if (progress.empty() || validator.empty())
        reject("Missing remote service credential");
    for (const auto &other : {auth, server, options.key, progress})
        if (common::fixed_time_equal(validator, other))
            reject("Invalid validator credential");
    auto handoff = trim(value("ZONE_TRANSFER_HANDOFF_SECRET"));
    const std::array<std::string_view, 5> existing{auth, server, options.key, progress, validator};
    if (!gameshared::valid_remote_handoff_secret(handoff, existing))
        throw GatewaySecurityConfigurationError(
            "remote progress には他 credential と異なる 32-byte ZONE_TRANSFER_HANDOFF_SECRET が必要です。");
    if (!gameshared::equals_ordinal_ignore_case(value("GATEWAY_REALTIME_STORE"), "redis") || value("GATEWAY_REDIS_CONNECTION_STRING").empty())
        reject("Invalid remote realtime store");
    auto environment = value("GATEWAY_ENVIRONMENT",
                             value("DOTNET_ENVIRONMENT", value("ASPNETCORE_ENVIRONMENT", "Production")));
    const auto dev = trim(value("GATEWAY_ALLOW_DEV_TOKEN"));
    const bool allow_dev = dev == "1" || gameshared::equals_ordinal_ignore_case(dev, "true") ||
                           gameshared::equals_ordinal_ignore_case(dev, "yes");
    const bool development = gameshared::equals_ordinal_ignore_case(trim(environment), "development");
    if (!development &&
        (auth == "SomeAuthTokenSecret" || server == "SomeServerSecret" ||
         options.key == "SomeConnectionKey" || allow_dev))
        reject("Invalid production security configuration");
    options.initial_zone = env("GATEWAY_DEFAULT_INITIAL_ZONE_NAME").value_or("Zone_Default");
    auto zone_name = utf16(options.initial_zone);
    if (zone_name.empty() || zone_name.size() > 128 || dotnet_is_whitespace(zone_name.front()) ||
        dotnet_is_whitespace(zone_name.back()) ||
        std::ranges::any_of(zone_name, [](char16_t c) { return c < 32 || (c >= 127 && c <= 159); }))
        reject("Invalid initial zone");
    for (auto name : {"PROGRESS_STORE", "PROGRESS_DB_PATH", "PROGRESS_POSTGRES_CONNECTION_STRING"})
        if (env(name))
            reject(std::string("GatewayServer rejects legacy database configuration (") + name + ").");
    int lease = integer(env("GATEWAY_SESSION_LEASE_SECONDS").value_or("30"), -1);
    if (lease < 6 || lease > 300)
        reject("GATEWAY_SESSION_LEASE_SECONDS must be an integer from 6 through 300.");
    options.lease = std::chrono::seconds(lease);
    for (auto name :
         {"GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS", "GATEWAY_PROGRESS_CLIENT_QUEUE_TIMEOUT_SECONDS",
          "GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS"}) {
        int timeout = integer(value(name, "1"), -1);
        if (timeout < 1 || timeout > 30)
            reject("InvalidOperationException");
    }
    options.client_queue_timeout =
        std::chrono::seconds(integer(value("GATEWAY_PROGRESS_CLIENT_QUEUE_TIMEOUT_SECONDS"), 1));
    auto bounded_progress = [&](const char* name, const char* fallback, int low, int high) {
        int n=integer(value(name, fallback), -1);
        if(n<low || n>high) reject(std::string("Invalid ")+name);
        return static_cast<unsigned>(n);
    };
    const auto poll_queue_fallback = std::to_string(options.client_queue_timeout.count());
    options.progress_poll_client_queue_timeout = std::chrono::seconds(
        bounded_progress("GATEWAY_PROGRESS_POLL_CLIENT_QUEUE_TIMEOUT_SECONDS", poll_queue_fallback.c_str(), 1, 30));
    options.progress_poll_interval=std::chrono::seconds(bounded_progress("GATEWAY_PROGRESS_POLL_INTERVAL_SECONDS", "2", 1, 30));
    options.progress_http_concurrency=bounded_progress("GATEWAY_PROGRESS_HTTP_CONCURRENCY", "16", 4, 128);
    options.progress_http_waiting=bounded_progress("GATEWAY_PROGRESS_HTTP_WAITING", "32", 8, 512);
    options.progress_poll_http_concurrency=bounded_progress("GATEWAY_PROGRESS_POLL_HTTP_CONCURRENCY", "8", 1, 64);
    options.progress_poll_http_waiting=bounded_progress("GATEWAY_PROGRESS_POLL_HTTP_WAITING", "32", 4, 256);
    int poll_grace = integer(env("GATEWAY_PROGRESS_POLL_FAILURE_GRACE_SECONDS").value_or("30"), -1);
    if (poll_grace < 0 || poll_grace > 120)
        reject("InvalidOperationException");
    options.progress_poll_failure_grace = std::chrono::seconds(poll_grace);
    int placements = integer(value("ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS"), 0);
    int zones = integer(value("GATEWAY_MAX_REGISTERED_ZONES"), 0);
    if (placements <= 0 || zones <= 0 || placements > std::numeric_limits<int>::max() / zones)
        reject("InvalidOperationException");
    auto port = [&](const char *name, int fallback) {
        int n = integer(value(name), fallback, IntegerStyle::signed_whitespace);
        if (n < 0 || n > 65535)
            reject("Invalid UDP or metrics port");
        return static_cast<std::uint16_t>(n);
    };
    options.client_port = port("GATEWAY_UDP_PORT", 9050);
    options.zone_port = port("GATEWAY_ZONE_UDP_PORT", options.client_port + 1);
    options.metrics_port = port("GATEWAY_METRICS_PORT", 9184);
    int sleep = integer(value("GATEWAY_LOOP_SLEEP_MS"), 1, IntegerStyle::signed_whitespace);
    options.sleep = std::chrono::milliseconds(sleep < 0 ? 1 : sleep);
    options.max_placements = placements;
    options.max_zones = zones;
    if (auto raw = env("GATEWAY_PROGRESS_PLACEMENT_LIMIT")) {
        const int limit = integer(*raw, -1);
        if (limit < 1 || limit > static_cast<int>(ProgressPlacementBridge::maximum_limit))
            reject("GATEWAY_PROGRESS_PLACEMENT_LIMIT must be an integer from 1 through 32768.");
        options.progress_placement_limit = static_cast<unsigned>(limit);
    }
    if (placements > std::numeric_limits<int>::max() / zones / 2)
        reject("InvalidOperationException");
    const auto ghosts = trim(value("GATEWAY_GHOST_TRANSPORT", "redis"));
    options.ghost_transport_direct = gameshared::equals_ordinal_ignore_case(ghosts, "direct");
    if (!options.ghost_transport_direct && !gameshared::equals_ordinal_ignore_case(ghosts, "redis"))
        reject("GATEWAY_GHOST_TRANSPORT must be redis or direct.");
    options.redis_connection = value("GATEWAY_REDIS_CONNECTION_STRING");
    options.redis_prefix = trim(value("GATEWAY_REDIS_PREFIX", "seamlessmmo"));
    auto prefix = utf16(options.redis_prefix);
    if (prefix.size() > 128 || std::ranges::any_of(prefix, [](char16_t c) {
            return !letter_or_digit(c) && c != u':' && c != u'-' && c != u'_';
        }))
        reject("Invalid GATEWAY_REDIS_PREFIX");
    options.auth_secret = auth;
    options.server_secret = server;
    options.progress_secret = progress;
    options.lease_validator_secret = validator;
    options.handoff_secret = handoff;
    options.progress_address = value("PROGRESS_SERVICE_ADDRESS");
    options.zone_manager_address = value("ZONEMANAGER_ADDRESS", "http://localhost:7060");
    const auto validator_length = gameshared::utf16_length(validator);
    if (!valid_origin(options.zone_manager_address, false) || validator_length < 16 ||
        validator_length > 512 || progress.size() > 4096)
        reject("ArgumentException");
    options.starter_town_diagnostics = gameshared::equals_ordinal_ignore_case(value("STARTERTOWN_GAMEPLAY_DIAGNOSTICS"), "true");
    options.enable_test_commands = gameshared::equals_ordinal_ignore_case(value("GATEWAY_VS00_ENABLE_TEST_COMMANDS"), "true");
    options.allow_dev_token = development && allow_dev;
    options.quest_catalog = env("QUEST_CATALOG_PATH").value_or("quests.json");
    options.item_catalog = env("ITEM_CATALOG_PATH").value_or("items.json");
    options.skill_catalog = env("SKILL_CATALOG_PATH").value_or("skills.json");
    options.gateway_id = normalize_id(value("GATEWAY_ID"));
    if (options.gateway_id.empty())
        options.gateway_id = normalize_id(value("HOSTNAME"));
    if (options.gateway_id.empty())
        options.gateway_id = "gateway-local";
    options.admin_world_store = env("SEAMLESS_ADMIN_WORLD_STORE").value_or("admin-worlds");
    options.admin_build_queue = value("SEAMLESS_ADMIN_BUILD_QUEUE");
    options.admin_user_ids = value("SEAMLESS_ADMIN_USER_IDS");
    options.coordinator_queue_timeout =
        std::chrono::seconds(integer(value("GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS"), 1));
    options.request_timeout =
        std::chrono::seconds(integer(value("GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS"), 3));
    return options;
}
} // namespace seamless::gateway
