#include <seamless/progress/request_policy.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <charconv>
#include <stdexcept>

namespace seamless::progress {
bool valid_service_secret(std::string_view secret) {
    try {
        return !gameshared::is_null_or_whitespace(secret);
    } catch (const std::invalid_argument&) {
        // An invalid UTF-8 sequence becomes a non-whitespace replacement character in .NET.
        return true;
    }
}
void register_request_policy(common::HttpServer& server, std::string secret) {
    server.use_header([secret = std::move(secret)](const common::HttpRequestHeader& header) {
        using namespace common;
        std::string_view target = header.target();
        auto path = target.substr(0, target.find('?'));
        constexpr std::string_view recovery = "/api/progress/lifecycle-recovery";
        const bool is_recovery = path.starts_with(recovery) &&
            (path.size() == recovery.size() || path[recovery.size()] == '/');
        // LifecycleRecoveryRequestLimits.MaxRequestBytes measured from the reference assembly.
        const std::size_t limit = is_recovery ? 80292U : 4096U;
        const auto length = header[http::field::content_length];
        std::uint64_t bytes = 0;
        if (!length.empty() && std::from_chars(length.data(), length.data() + length.size(), bytes).ec == std::errc{} && bytes > limit) {
            auto reply = response(http::status::payload_too_large);
            reply.keep_alive(false);
            return HttpHeaderDecision{std::move(reply), limit};
        }
        const auto values = header.equal_range("X-Progress-Secret");
        std::string supplied;
        for (auto it = values.first; it != values.second; ++it) {
            if (it != values.first) supplied += ',';
            supplied += it->value();
        }
        if (values.first == values.second || !fixed_time_equal(supplied, secret))
            return HttpHeaderDecision{response(http::status::unauthorized), limit};
        return HttpHeaderDecision{std::nullopt, limit};
    });
}
}

