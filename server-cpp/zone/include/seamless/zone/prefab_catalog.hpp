#pragma once
#include "world_pack.hpp"
namespace seamless::zone {
inline const world_node* lookup_prefab(const world_pack& pack, const std::string& key) {
    auto entry = pack.prefabs.find(key);
    return entry == pack.prefabs.end() ? nullptr : &pack.nodes.at(entry->second);
}
}
