#pragma once
#include <seamless/gateway/stores.hpp>
#include <seamless/gameshared/dotnet_text.hpp>

namespace seamless::gateway {
std::string chat_json_text(std::string text);
enum class ChatSendResult { accepted, empty, rate_limited, no_party, no_guild };

inline std::string sanitize_chat(std::string_view raw) {
    std::string clean;
    clean.reserve(raw.size());
    for (std::size_t i = 0; i < raw.size(); ++i) {
        const auto byte = static_cast<unsigned char>(raw[i]);
        if (byte == '\n' || byte == '\r' || byte == '\t') {
            clean.push_back(' ');
        } else if (byte == 0xc2 && i + 1 < raw.size() &&
                   static_cast<unsigned char>(raw[i + 1]) >= 0x80 &&
                   static_cast<unsigned char>(raw[i + 1]) <= 0x9f) {
            ++i; // UTF-8 encoding of C1 controls (Char.IsControl).
        } else if (byte >= 0x20 && byte != 0x7f) {
            clean.push_back(raw[i]);
        }
    }
    return gameshared::utf16_prefix(gameshared::trim(clean), 200);
}

inline ChatSendResult try_send_chat(IChatRateLimitStore &limits, std::string_view user, ChatChannel channel,
                                    std::string_view raw, bool has_party, bool has_guild, StoreTime now,
                                    std::string &sanitized) {
    sanitized = sanitize_chat(raw);
    if (sanitized.empty()) return ChatSendResult::empty;
    if (channel == ChatChannel::party && !has_party) return ChatSendResult::no_party;
    if (channel == ChatChannel::guild && !has_guild) return ChatSendResult::no_guild;
    if (!limits.try_consume(user, now, std::chrono::seconds(1), 3)) return ChatSendResult::rate_limited;
    return ChatSendResult::accepted;
}
} // namespace seamless::gateway
