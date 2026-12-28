#pragma once
#include "recovery_validated_event.hpp"
#include "recovery_event_http.hpp"
#include <packets.hpp>

namespace seamless::gateway {
// ZoneEventTransportCompletion and its frozen ZoneEventTransportSource. Main-thread use only.
std::optional<std::string> saved_event_sha256(std::string_view);
struct CompletedZoneEvent {
    netpacket::packets::ZoneProgressEventRequest2Packet request;
    netpacket::packets::ZoneProgressEventTerminal2Packet ack;
    std::shared_ptr<const ZoneConnection> registration;
    gameshared::ZoneProgressEvent envelope;
    std::string hash, response_json;
    std::function<bool()> current;
};
}
