#pragma once
#include <boost/locale/utf.hpp>
#include <cstdint>
#include <string>
#include <string_view>

namespace seamless::gateway {
// System.Text.Json's default BasicLatin encoder (NormalProgressClient.cs:36).
inline std::string progress_json_string(std::string_view value) {
    std::string result{'"'};
    auto escape = [&](std::uint32_t unit) {
        constexpr char hex[] = "0123456789ABCDEF";
        result += "\\u";
        for (int shift : {12, 8, 4, 0})
            result += hex[(unit >> shift) & 15U];
    };
    auto cursor = value.begin();
    while (cursor != value.end()) {
        auto code = boost::locale::utf::utf_traits<char>::decode(cursor, value.end());
        switch (code) {
        case '\b':
            result += "\\b";
            break;
        case '\t':
            result += "\\t";
            break;
        case '\n':
            result += "\\n";
            break;
        case '\f':
            result += "\\f";
            break;
        case '\r':
            result += "\\r";
            break;
        case '\\':
            result += "\\\\";
            break;
        default:
            if (code == boost::locale::utf::illegal || code == boost::locale::utf::incomplete)
                code = 0xfffd;
            if (code > 0xffff) {
                code -= 0x10000;
                escape(0xd800 + (code >> 10));
                escape(0xdc00 + (code & 1023));
            } else if (code < 32 || code >= 127 ||
                       std::string_view("\"&'+<>\x60").find(static_cast<char>(code)) != std::string_view::npos)
                escape(code);
            else
                result += static_cast<char>(code);
        }
    }
    result += '"';
    return result;
}
inline std::string normal_session_body(std::string_view user, std::string_view auth, std::string_view claim,
                                       std::string_view gateway, std::int64_t token) {
    return "{\"ProtocolVersion\":2,\"UserId\":" + progress_json_string(user) +
           ",\"SessionId\":\"\",\"AuthSessionId\":" + progress_json_string(auth) +
           ",\"ConsumerClaimId\":" + progress_json_string(claim) +
           ",\"GatewayInstanceId\":" + progress_json_string(gateway) +
           ",\"RoutingOwnerFencingToken\":" + std::to_string(token) + "}";
}
} // namespace seamless::gateway
