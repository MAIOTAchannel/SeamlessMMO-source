#pragma once
#include "state.hpp"

namespace seamless::netpacket::packets { struct ZoneProgressEventTerminal2Packet; }
namespace seamless::gateway {
class Ports;
bool send_zone_event(Ports &, PeerKey, const netpacket::packets::ZoneProgressEventTerminal2Packet &);
}
