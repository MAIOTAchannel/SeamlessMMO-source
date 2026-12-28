#pragma once

#include <cstdint>
#include <optional>
#include <string>
#include <string_view>

namespace seamless::gameshared {
inline constexpr std::size_t min_saved_event_bytes = 1;
inline constexpr std::size_t max_saved_event_bytes = 32 * 1024;

enum class ZoneProgressEventKind : std::uint8_t { enemy_killed = 1, zone_visited = 2 };

struct ZoneProgressEvent {
    ZoneProgressEventKind kind{};
    std::string event_id;
    std::string user_id;
    std::int64_t session_epoch{};
    std::string placement_id;
    std::int64_t event_sequence{};
    std::string zone_id;
    std::string transfer_id;
    std::string enemy_id;

    bool operator==(const ZoneProgressEvent&) const = default;
};

enum class ZoneProgressEventError { none, invalid_data, end_of_stream, invalid_argument };
struct ZoneProgressEventDecodeResult {
    std::optional<ZoneProgressEvent> value;
    ZoneProgressEventError error{};
};
// Gateway/Progress saved-bytes reader rejects empty GUIDs; the Zone reader follows its own codec.
ZoneProgressEventDecodeResult decode_zone_progress_event_for_zone(std::string_view bytes);
std::optional<ZoneProgressEvent> decode_zone_progress_event(std::string_view bytes);
std::optional<std::string> encode_zone_progress_event(const ZoneProgressEvent& event);
}
