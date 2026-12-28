#pragma once
#include "progress_snapshot.hpp"
#include <packets.hpp>
namespace seamless::gameshared {
struct QuestCatalog;
}
namespace seamless::gateway {
std::optional<netpacket::packets::DevelopmentProgressProbePacket>
development_progress_probe(const PlayerSnapshot *, const gameshared::QuestCatalog &);
}
