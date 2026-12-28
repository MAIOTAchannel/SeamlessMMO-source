#pragma once
#include "ports.hpp"
namespace seamless::gateway {
void register_placement_npc(Ports &);
void flush_pending_npcs(Ports &, const ZoneConnection &);
}
