#pragma once
#include "types.hpp"
#include <map>
#include <string>
#include <string_view>

namespace seamless::zone {
struct world_pack;
using ShapeIdTable = std::map<std::string, ShapeId>;
ShapeIdTable pack_shape_ids(const world_pack &pack);
ShapeId runtime_shape_id(std::string_view stable_key);
} // namespace seamless::zone
