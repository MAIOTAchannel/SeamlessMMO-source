#pragma once
#include <seamless/common/auth_token.hpp>
#include <algorithm>
#include <bit>
#include <charconv>
#include <mutex>

namespace seamless::gateway {
// String.IsNullOrWhiteSpace on decoded packet strings (Unicode White_Space).
inline bool session_blank(std::string_view value) {
    static constexpr std::string_view spaces[] = {
        "\xC2\x85", "\xC2\xA0", "\xE1\x9A\x80", "\xE2\x80\xA8", "\xE2\x80\xA9",
        "\xE2\x80\xAF", "\xE2\x81\x9F", "\xE3\x80\x80"};
    while (!value.empty()) {
        if (value.front() == ' ' || (value.front() >= '\t' && value.front() <= '\r')) {
            value.remove_prefix(1);
        } else if (value.starts_with("\xE2\x80") && value.size() >= 3 &&
                   static_cast<unsigned char>(value[2]) >= 0x80 && static_cast<unsigned char>(value[2]) <= 0x8a) {
            value.remove_prefix(3);
        } else {
            auto found = std::ranges::find_if(spaces, [&](auto s) { return value.starts_with(s); });
            if (found == std::end(spaces))
                return false;
            value.remove_prefix(found->size());
        }
    }
    return true;
}

class GatewayEntityIdGenerator {
    std::string base_;
    std::mutex mutex_;
    std::int64_t sequence_{};

  public:
    GatewayEntityIdGenerator(std::string gateway_id, common::AuthTime boot) {
        auto seconds = std::chrono::duration_cast<std::chrono::seconds>(boot.time_since_epoch()).count();
        seconds = std::max<std::int64_t>(0, seconds - 1577836800);
        char buffer[32];
        const auto end = std::to_chars(std::begin(buffer), std::end(buffer), seconds, 36).ptr;
        base_ = "-" + (session_blank(gateway_id) ? "gateway-local" : gateway_id) + "-" +
                std::string(buffer, end) + "-";
    }
    std::string prefix_for(std::string_view kind) const { return std::string(kind) + base_; }
    std::string next(std::string_view kind) {
        std::lock_guard lock(mutex_);
        sequence_ = std::bit_cast<std::int64_t>(static_cast<std::uint64_t>(sequence_) + 1);
        return prefix_for(kind) + std::to_string(sequence_);
    }
    void observe_existing_id(std::string_view kind, std::string_view id) {
        const auto prefix = prefix_for(kind);
        if (!id.starts_with(prefix))
            return;
        id.remove_prefix(prefix.size());
        if (id.empty() || id.front() < '0' || id.front() > '9')
            return;
        std::int64_t observed{};
        const auto [end, ec] = std::from_chars(id.data(), id.data() + id.size(), observed);
        if (ec == std::errc{} && end == id.data() + id.size()) {
            std::lock_guard lock(mutex_);
            sequence_ = std::max(sequence_, observed);
        }
    }
};
} // namespace seamless::gateway
