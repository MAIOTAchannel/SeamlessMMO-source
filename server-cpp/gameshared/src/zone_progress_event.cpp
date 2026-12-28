#include <seamless/gameshared/zone_progress_event.hpp>
#include "wire.hpp"

namespace seamless::gameshared {
namespace {
constexpr std::int32_t magic = 0x5a504556;
constexpr std::uint8_t format_version = 1;
constexpr std::int32_t protocol_version = 2;

bool event_text(std::string_view value) {
    return value.size() <= 128 && wire::utf8(value, true);
}

bool valid(const ZoneProgressEvent& event, bool allow_zero_guid) {
    const auto canonical_guid = [allow_zero_guid](std::string_view id) {
        return wire::guid(id) || (allow_zero_guid && id == "00000000-0000-0000-0000-000000000000");
    };
    if (!canonical_guid(event.event_id) || !canonical_guid(event.placement_id) ||
        !event_text(event.user_id) || !event_text(event.zone_id) ||
        event.session_epoch <= 0 || event.event_sequence <= 0) return false;
    switch (event.kind) {
        case ZoneProgressEventKind::enemy_killed:
            return event.transfer_id.empty() && event_text(event.enemy_id);
        case ZoneProgressEventKind::zone_visited:
            return event.enemy_id.empty() && event.transfer_id == event.event_id;
    }
    return false;
}

struct EventReader : wire::Reader {
    ZoneProgressEventError error{};

    template<class T>
    bool integer(T& field) {
        if (wire::Reader::integer(field)) return true;
        error = ZoneProgressEventError::end_of_stream;
        return false;
    }

    bool text(std::string& field, std::size_t maximum) {
        std::uint32_t size = 0;
        if (!integer(size)) return false;
        if (size > maximum || size > bytes.size() || !wire::utf8(bytes.substr(0, size))) {
            error = ZoneProgressEventError::invalid_data;
            return false;
        }
        field = bytes.substr(0, size);
        bytes.remove_prefix(size);
        return true;
    }
};

ZoneProgressEventDecodeResult decode(std::string_view bytes, bool allow_zero_guid) {
    using enum ZoneProgressEventError;
    if (bytes.size() < min_saved_event_bytes || bytes.size() > max_saved_event_bytes)
        return {{}, invalid_data};
    EventReader reader{{bytes}};
    std::int32_t header = 0;
    std::uint8_t version = 0;
    std::int32_t protocol = 0;
    std::uint8_t kind = 0;
    if (!reader.integer(header) || header != magic ||
        !reader.integer(version) || version != format_version ||
        !reader.integer(protocol) || protocol != protocol_version ||
        !reader.integer(kind) || (kind != 1 && kind != 2))
        return {{}, reader.error == none ? invalid_data : reader.error};

    ZoneProgressEvent event;
    if (!reader.text(event.event_id, 36) || !reader.text(event.user_id, 128) ||
        !reader.integer(event.session_epoch) || !reader.text(event.placement_id, 36) ||
        !reader.integer(event.event_sequence) || !reader.text(event.zone_id, 128) ||
        !reader.text(event.transfer_id, 36) || !reader.text(event.enemy_id, 128))
        return {{}, reader.error};
    if (!reader.bytes.empty()) return {{}, invalid_data};
    event.kind = static_cast<ZoneProgressEventKind>(kind);
    if (!valid(event, allow_zero_guid)) return {{}, invalid_argument};
    return {std::move(event), none};
}
}

std::optional<ZoneProgressEvent> decode_zone_progress_event(std::string_view bytes) {
    return decode(bytes, false).value;
}

ZoneProgressEventDecodeResult decode_zone_progress_event_for_zone(std::string_view bytes) {
    return decode(bytes, true);
}

std::optional<std::string> encode_zone_progress_event(const ZoneProgressEvent& event) {
    if (!valid(event, true)) return std::nullopt;
    wire::Writer writer;
    writer.integer(magic);
    writer.integer(format_version);
    writer.integer(protocol_version);
    writer.integer(static_cast<std::uint8_t>(event.kind));
    writer.text(event.event_id);
    writer.text(event.user_id);
    writer.integer(event.session_epoch);
    writer.text(event.placement_id);
    writer.integer(event.event_sequence);
    writer.text(event.zone_id);
    writer.text(event.transfer_id);
    writer.text(event.enemy_id);
    return writer.bytes;
}
}
