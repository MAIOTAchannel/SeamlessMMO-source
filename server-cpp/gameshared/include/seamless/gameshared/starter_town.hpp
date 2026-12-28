#pragma once

#include <cstdint>
#include <optional>
#include <span>
#include <string>
#include <string_view>

namespace seamless::gameshared {
inline constexpr std::int32_t starter_town_catalog_version = 1;
inline constexpr std::string_view starter_town_enable_variable = "STARTERTOWN_GAMEPLAY_ENABLED";

struct StarterTownZone {
    std::string_view name;
    std::int32_t id;
    double min_x, max_x, min_z, max_z;
};

struct StarterTownPoint {
    std::string_view id, kind, material_id, owner_zone_name;
    std::int32_t owner_zone_id;
    double x, y, z, radius;
    std::string_view hierarchy_path;
};

std::span<const StarterTownZone> starter_town_zones();
std::span<const StarterTownPoint> starter_town_gather_points();
std::span<const StarterTownPoint> starter_town_service_points();
bool starter_town_enabled(std::string_view value);
bool is_starter_town_zone(std::string_view name);
const StarterTownPoint* find_starter_town_gather(std::string_view id);
const StarterTownPoint* find_starter_town_service(std::string_view id);
const StarterTownZone* resolve_starter_town_zone(double world_x, double world_z);
std::optional<std::string> starter_town_fingerprint();
}
