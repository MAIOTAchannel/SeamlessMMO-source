#include <seamless/auth/auth.hpp>
#include <seamless/common/config.hpp>
#include <boost/asio/ip/network_v4.hpp>
#include <boost/asio/ip/network_v6.hpp>
#include <arpa/inet.h>
#include <algorithm>
#include <charconv>
#include <cstdio>
#include <filesystem>
#include <tuple>

namespace seamless::auth {
namespace {
struct Range { char32_t first, last; };
struct LowerRange { char32_t first, last; int delta; };
#include "unicode_data.inc"

char32_t next(std::string_view text, std::size_t& index) {
    const auto first = static_cast<unsigned char>(text[index++]);
    if (first < 128) return first;
    const unsigned size = first >= 0xf0 ? 4 : first >= 0xe0 ? 3 : 2;
    char32_t result = first & (0x7fU >> size);
    if (first < 0xc2 || first > 0xf4 || size - 1 > text.size() - index) return 0xfffd;
    for (unsigned i = 1; i < size; ++i) {
        const auto byte = static_cast<unsigned char>(text[index]);
        if ((byte & 0xc0) != 0x80) return 0xfffd;
        ++index;
        result = (result << 6) | (byte & 0x3f);
    }
    return result;
}

void append_utf8(std::string& text, char32_t value) {
    if (value < 128) {
        text.push_back(static_cast<char>(value));
        return;
    }
    const unsigned count = value < 0x800 ? 2 : value < 0x10000 ? 3 : 4;
    const unsigned prefix = 0x100U - (1U << (8 - count));
    text.push_back(static_cast<char>(prefix | (value >> (6 * (count - 1)))));
    for (unsigned i = count - 1; i > 0; --i)
        text.push_back(static_cast<char>(0x80 | ((value >> (6 * (i - 1))) & 0x3f)));
}

bool whitespace(char32_t c) {
    return (c >= 9 && c <= 13) || c == 0x20 || c == 0x85 || c == 0xa0 || c == 0x1680 ||
        (c >= 0x2000 && c <= 0x200a) || c == 0x2028 || c == 0x2029 || c == 0x202f ||
        c == 0x205f || c == 0x3000;
}

template<typename T, std::size_t Size>
const T* containing(const T (&ranges)[Size], char32_t value) {
    const auto* found = std::lower_bound(std::begin(ranges), std::end(ranges), value,
        [](const T& range, char32_t code) { return range.last < code; });
    return found != std::end(ranges) && found->first <= value ? found : nullptr;
}

std::optional<int> integer(std::string_view text) {
    text = trim(text);
    if (text.starts_with('+')) {
        text.remove_prefix(1);
        if (text.starts_with('-')) return {};
    }
    int value = 0;
    if (text.empty()) return {};
    auto result = std::from_chars(text.data(), text.data() + text.size(), value);
    if (result.ec != std::errc{} || result.ptr != text.data() + text.size()) return {};
    return value;
}

std::optional<Address> parse_address(std::string_view value) {
    if (value.find('\0') != value.npos) return {};
    boost::system::error_code error;
    auto address = boost::asio::ip::make_address(value, error);
    if (!error) return address;
    // IPAddress.TryParse also recognizes the traditional abbreviated IPv4 forms.
    in_addr v4{};
    if (value.empty() || value.find_first_of(" \t\r\n") != value.npos ||
        inet_aton(std::string(value).c_str(), &v4) == 0) return {};
    return boost::asio::ip::address_v4(ntohl(v4.s_addr));
}

Address network_of(const Address& address, int prefix) {
    using namespace boost::asio::ip;
    if (address.is_v4())
        return network_v4(address.to_v4(), static_cast<unsigned short>(prefix)).network();
    return network_v6(address.to_v6(), static_cast<unsigned short>(prefix)).network();
}
}

Time utc_now() {
    return std::chrono::time_point_cast<Time::duration>(std::chrono::system_clock::now());
}

std::string format_time(Time time, bool offset, bool trim_fraction) {
    using namespace std::chrono;
    const auto day = floor<days>(time);
    const year_month_day date(day);
    const hh_mm_ss parts(time - day);
    char buffer[64];
    std::snprintf(buffer, sizeof(buffer), "%04d-%02u-%02uT%02d:%02d:%02d.%07d",
        int(date.year()), unsigned(date.month()), unsigned(date.day()), int(parts.hours().count()),
        int(parts.minutes().count()), int(parts.seconds().count()), int(parts.subseconds().count()));
    std::string result(buffer);
    if (trim_fraction) {
        while (result.back() == '0') result.pop_back();
        if (result.back() == '.') result.pop_back();
    }
    return result + (offset ? "+00:00" : "Z");
}

std::size_t utf16_length(std::string_view text) {
    std::size_t length = 0;
    for (std::size_t index = 0; index < text.size();)
        length += next(text, index) > 0xffff ? 2U : 1U;
    return length;
}

std::string_view trim(std::string_view text) {
    std::size_t begin = text.size();
    std::size_t end = 0;
    for (std::size_t index = 0; index < text.size();) {
        const auto start = index;
        if (whitespace(next(text, index))) continue;
        begin = std::min(begin, start);
        end = index;
    }
    return end ? text.substr(begin, end - begin) : std::string_view{};
}

std::optional<std::string> credential_error(std::string_view username, std::string_view password) {
    const auto length = utf16_length(username);
    if (length < 3 || length > 32 || trim(username).empty())
        return "Username must be 3-32 characters.";
    for (std::size_t index = 0; index < username.size();) {
        const auto character = next(username, index);
        if (character != '_' && character != '-' && !containing(letters_digits, character))
            return "Username may contain only letters, digits, '_' and '-'.";
    }
    if (utf16_length(password) < 8) return "Password must be at least 8 characters.";
    return {};
}

std::string username_key(std::string_view username) {
    username = trim(username);
    if (username.empty()) return {};
    std::string key = "user:";
    for (std::size_t index = 0; index < username.size();) {
        const auto character = next(username, index);
        const auto* range = containing(lowercase, character);
        append_utf8(key, range ? static_cast<char32_t>(static_cast<int>(character) + range->delta) : character);
    }
    return key;
}

std::optional<std::string> login_username_key(std::string_view username) {
    const auto normalized = username_key(username);
    if (normalized.empty()) return std::string{};
    const auto digest = common::sha256(normalized);
    if (!digest) return std::nullopt;
    // Keep the username namespace separate from the peer key and bound retained bytes.
    return "user:" + *digest;
}

bool ProxyTrust::add(std::string_view cidr) {
    const auto slash = cidr.find('/');
    const auto address = parse_address(cidr.substr(0, slash));
    if (!address) return false;
    const int maximum = address->is_v4() ? 32 : 128;
    const auto prefix = slash == cidr.npos ? std::optional(maximum) : integer(cidr.substr(slash + 1));
    if (!prefix || *prefix < 0 || *prefix > maximum) return false;
    networks_.emplace_back(network_of(*address, *prefix), *prefix);
    return true;
}

bool ProxyTrust::trusted(Address address) const {
    if (address.is_v6() && address.to_v6().is_v4_mapped())
        address = boost::asio::ip::make_address_v4(boost::asio::ip::v4_mapped, address.to_v6());
    return std::ranges::any_of(networks_, [&](const auto& entry) {
        return address.is_v4() == entry.first.is_v4() && network_of(address, entry.second) == entry.first;
    });
}

std::optional<Address> ProxyTrust::forwarded_client(std::string_view chain) const {
    if (networks_.empty()) return {};
    while (!chain.empty()) {
        const auto comma = chain.rfind(',');
        const auto address = parse_address(trim(chain.substr(comma == chain.npos ? 0 : comma + 1)));
        if (!address || !trusted(*address)) return address;
        if (comma == chain.npos) return {};
        chain = chain.substr(0, comma);
    }
    return {};
}

std::string remote_key(const common::GrpcContext& context, const ProxyTrust& proxies, bool loopback) {
    if (!context.connection) return "ip:unknown";
    const auto& remote = context.connection->remote_address;
    if (proxies.trusted(remote)) {
        std::string chain;
        const auto [begin, end] = context.metadata.equal_range("X-Forwarded-For");
        for (auto it = begin; it != end; ++it) {
            if (it != begin) chain += ',';
            chain += it->value();
        }
        const auto client = proxies.forwarded_client(chain);
        return client ? "ip:" + client->to_string() : "ip:unknown";
    }
    if (remote.is_v4() && loopback) return "ip:ipv4:" + remote.to_string();
    const auto address = remote.is_v4() ? "::ffff:" + remote.to_string() : remote.to_string();
    return "ip:ipv6:[" + address + "]";
}

Options Options::read(const Environment& env) {
    Options options;
    const auto value = [&](const char* name) {
        const auto raw = env(name);
        return raw ? std::string(trim(*raw)) : std::string{};
    };
    for (const auto* name : {"AUTH_ENVIRONMENT", "DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT"}) {
        options.environment = value(name);
        if (!options.environment.empty()) break;
    }
    if (options.environment.empty()) options.environment = "Production";
    const bool development = username_key(options.environment) == "user:development";
    constexpr std::string_view dev_secret = "SomeAuthTokenSecret";
    options.secret = value("AUTH_TOKEN_SECRET");
    if (options.secret.empty()) options.secret = dev_secret;
    options.database = value("AUTH_DB_PATH");
    if (options.database.empty()) options.database = "auth.db";
    if (const auto port = integer(value("AUTH_PORT")); port && *port > 0 && *port <= 65535)
        options.port = static_cast<unsigned short>(*port);
    options.certificate = value("AUTH_TLS_CERT_PATH");
    options.key = value("AUTH_TLS_KEY_PATH");
    options.certificate_password = value("AUTH_TLS_CERT_PASSWORD");
    options.proxy_tls = common::parse_boolean(value("AUTH_TLS_TERMINATED_BY_PROXY")).value_or(false);
    const auto require_tls = common::parse_boolean(value("AUTH_REQUIRE_HTTPS")).value_or(!development);
    std::vector<std::string> errors;
    if (const auto bind = env("AUTH_BIND_LOOPBACK_ONLY")) {
        const auto enabled = common::parse_boolean(*bind);
        if (!enabled) errors.emplace_back("AUTH_BIND_LOOPBACK_ONLY は true または false を指定してください。");
        else options.loopback = *enabled;
    }
    const auto store_thumbprint = env("AUTH_TLS_CERT_STORE_THUMBPRINT");
    if (store_thumbprint) {
        const auto hex = [](char ch) { return (ch >= '0' && ch <= '9') ||
            (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F'); };
        if (store_thumbprint->size() != 40 || !std::ranges::all_of(*store_thumbprint, hex))
            errors.emplace_back("AUTH_TLS_CERT_STORE_THUMBPRINT は40桁の16進数で指定してください。");
        if (!options.certificate.empty() || !options.key.empty() || !options.certificate_password.empty() || options.proxy_tls)
            errors.emplace_back("証明書ストアモードとファイル／プロキシTLSモードは併用できません。");
        errors.emplace_back("証明書ストアモードはWindowsのみ対応します。");
    }
    const auto cidrs = value("AUTH_TRUSTED_PROXY_CIDRS");
    options.proxy_configured = !cidrs.empty();
    auto remaining = std::string_view(cidrs);
    while (!remaining.empty()) {
        const auto comma = remaining.find(',');
        const auto entry = trim(remaining.substr(0, comma));
        if (!entry.empty() && !options.proxies.add(entry))
            errors.emplace_back("AUTH_TRUSTED_PROXY_CIDRS の項目を解釈できません: " + std::string(entry));
        if (comma == remaining.npos) break;
        remaining.remove_prefix(comma + 1);
    }
    if (!development && options.secret == dev_secret)
        errors.emplace_back("AUTH_TOKEN_SECRET が未設定、または開発用の既定値のままです。");
    if (require_tls && !store_thumbprint && options.certificate.empty() && !options.proxy_tls) {
        errors.emplace_back("平文 HTTP で待ち受けようとしています。AUTH_TLS_CERT_PATH で証明書を渡すか、"
            "TLS を終端する Ingress の背後に置いて AUTH_TLS_TERMINATED_BY_PROXY=true を設定してください。");
    }
    const auto check_file = [&](const std::string& path, std::string_view name) {
        std::error_code error;
        if (!path.empty() && !std::filesystem::is_regular_file(path, error))
            errors.emplace_back(std::string(name) + " のファイルがありません: " + path);
    };
    check_file(options.certificate, "AUTH_TLS_CERT_PATH");
    check_file(options.key, "AUTH_TLS_KEY_PATH");

    if (!errors.empty()) {
        std::string message = "環境 '" + options.environment + "' の AuthServer 設定を拒否しました: ";
        for (const auto& error : errors) {
            if (&error != &errors.front()) message += " / ";
            message += error;
        }
        throw common::ConfigurationError(message);
    }
    return options;
}

std::string Options::describe() const {
    const auto* transport = !certificate.empty() ? "https(in-process)" :
        proxy_tls ? "http(tls-terminated-by-proxy)" : "http(plaintext)";
    return "environment=" + environment + ", port=" + std::to_string(port) + ", transport=" + transport +
        ", db=" + database + ", trustedProxyCidrs=" + (proxy_configured ? "configured" : "none");
}

common::HttpServerOptions make_http_options(const Options& options) {
    common::HttpServerOptions listener;
    listener.address = options.loopback ? "127.0.0.1" : "::";
    listener.port = options.port;
    listener.workers = 4;
    listener.handler_workers = 4;
    // ASP.NET Core queues requests on the shared thread pool without a count limit. Ordinary
    // register/login bodies are tiny, so let many wait. The memory budget of the previous
    // four-request queue (four maximum-size gRPC-Web bodies) is kept as a byte limit.
    listener.handler_queue_limit = 1024;
    listener.handler_queue_bytes_limit = std::size_t{4} * 16'777'240;
    listener.health_workers = 2;
    listener.health_queue_limit = 16;
    return listener;
}

RateLimiter::RateLimiter(std::size_t failures, Time::duration window, Time::duration lockout,
                         std::size_t capacity)
    : failures_(failures), capacity_(capacity), window_(window), lockout_(lockout) {
    if (!failures || !capacity || window <= Time::duration::zero() || lockout <= Time::duration::zero())
        throw std::invalid_argument("Invalid limiter parameters");
}

Time::duration RateLimiter::retry_after(const std::string& key, Time now) const {
    const std::scoped_lock lock(mutex_);
    const auto it = entries_.find(key);
    return it != entries_.end() && it->second.locked_until > now
        ? it->second.locked_until - now : Time::duration::zero();
}

bool RateLimiter::failure(const std::string& key, Time now) {
    if (key.empty()) return false;
    const std::scoped_lock lock(mutex_);
    auto it = entries_.find(key);
    if (it == entries_.end()) {
        if (entries_.size() >= capacity_) {
            std::erase_if(entries_, [&](const auto& entry) {
                return entry.second.locked_until <= now && now - entry.second.touched > window_;
            });
            if (entries_.size() >= capacity_) {
                const auto oldest = std::ranges::min_element(entries_, {}, [](const auto& entry) {
                    return std::tie(entry.second.touched, entry.second.inserted);
                });
                entries_.erase(oldest);
            }
        }
        it = entries_.try_emplace(key).first;
        it->second.inserted = next_sequence_++;
    }
    auto& attempts = it->second;
    attempts.touched = now;
    std::erase_if(attempts.failures, [&](Time failed) { return now - failed > window_; });
    attempts.failures.push_back(now);
    if (attempts.failures.size() < failures_) return false;
    attempts.locked_until = now + lockout_;
    attempts.failures.clear();
    return true;
}

void RateLimiter::success(const std::string& key, Time now) {
    const std::scoped_lock lock(mutex_);
    const auto it = entries_.find(key);
    if (it == entries_.end()) return;
    if (it->second.locked_until > now) it->second.touched = now;
    else entries_.erase(it);
}
}
