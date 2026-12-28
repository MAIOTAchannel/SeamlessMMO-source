#pragma once
#include <boost/json.hpp>
#include <array>
#include <cstdint>
#include <filesystem>
#include <map>
#include <string>
#include <vector>

namespace seamless::zone {
struct world_chunk {
    std::uint32_t kind, count, stride;
    std::vector<std::uint8_t> bytes;
};
struct world_shape {
    std::string id, type, material;
    bool enabled, trigger;
    float contact_offset;
    boost::json::object dimensions;
};
struct world_node {
    std::vector<world_shape> shapes;
    std::string id, scope, parent;
    unsigned layer;
    bool active, active_in_hierarchy;
    std::array<float, 16> matrix;
    boost::json::object properties;
};
struct world_pack {
    boost::json::object manifest, assets;
    std::map<std::string, world_node> nodes;
    std::map<std::string, std::string> prefabs;
    std::vector<world_chunk> geometry;
};
// Throws std::runtime_error (or a derived exception) on invalid input.
world_pack load_pack(const std::filesystem::path& directory);
}


