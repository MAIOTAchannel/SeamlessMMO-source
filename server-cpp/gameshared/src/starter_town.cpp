#include <seamless/gameshared/starter_town.hpp>
#include "wire.hpp"
#include <algorithm>
#include <charconv>

namespace seamless::gameshared {
namespace {
constexpr StarterTownZone zones[] = {
    StarterTownZone{"StarterTown", 21, -255, -10, -100, 650},
    StarterTownZone{"StarterTownWest", 22, -550, -255, -600, 650},
    StarterTownZone{"StarterTownEast", 23, -10, 550, -600, 650},
    StarterTownZone{"StarterTownSouth", 24, -255, -10, -600, -100},
};
constexpr StarterTownPoint gather[] = {
    StarterTownPoint{"startertown-crystal-vein-01", "Gather", "material_crystal", "StarterTown", 21, -208, 23.87657928466797, 169, 4, "41_Gathering_Points_20260929/WorldGatherCrystal"},
    StarterTownPoint{"startertown-fiber-bush-01", "Gather", "material_fiber", "StarterTownEast", 23, 45, 13.553570747375488, 48, 4, "41_Gathering_Points_20260929/WorldGatherFiber"},
    StarterTownPoint{"startertown-herb-patch-01", "Gather", "material_herb", "StarterTown", 21, -20, 17.527725219726562, 13, 4, "41_Gathering_Points_20260929/WorldGatherHerb"},
    StarterTownPoint{"startertown-iron-vein-01", "Gather", "material_iron_ore", "StarterTownWest", 22, -272, 21.889074325561523, -8, 4, "41_Gathering_Points_20260929/WorldGatherIronOre"},
    StarterTownPoint{"startertown-forest-tree-01", "Gather", "material_wood", "StarterTown", 21, -20, 16.28513526916504, 41, 4, "41_Gathering_Points_20260929/WorldGatherWood"},
    StarterTownPoint{"startertown-crystal-vein-02", "Gather", "material_crystal", "StarterTown", 21, -244, 18.981136322021484, -14, 4, "42_Gathering_Expansion_20260929/Crystal_02_SouthwestRocks/WorldGatherCrystal"},
    StarterTownPoint{"startertown-crystal-vein-03", "Gather", "material_crystal", "StarterTown", 21, -122, 33.04866409301758, 269, 4, "42_Gathering_Expansion_20260929/Crystal_03_NorthRocks/WorldGatherCrystal"},
    StarterTownPoint{"startertown-fiber-bush-02", "Gather", "material_fiber", "StarterTown", 21, -65, 12.74464225769043, -50, 4, "42_Gathering_Expansion_20260929/Fiber_02_SouthRoad/WorldGatherFiber"},
    StarterTownPoint{"startertown-fiber-bush-03", "Gather", "material_fiber", "StarterTownEast", 23, 136, 14.890849113464355, 45, 4, "42_Gathering_Expansion_20260929/Fiber_03_EastBridge/WorldGatherFiber"},
    StarterTownPoint{"startertown-herb-patch-02", "Gather", "material_herb", "StarterTownEast", 23, 19, 15.608031272888184, 20, 4, "42_Gathering_Expansion_20260929/Herb_02_EastRoad/WorldGatherHerb"},
    StarterTownPoint{"startertown-herb-patch-03", "Gather", "material_herb", "StarterTown", 21, -159, 14.331704139709473, -65, 4, "42_Gathering_Expansion_20260929/Herb_03_SouthBank/WorldGatherHerb"},
    StarterTownPoint{"startertown-iron-vein-02", "Gather", "material_iron_ore", "StarterTownWest", 22, -301, 26.18280029296875, 4, 4, "42_Gathering_Expansion_20260929/Iron_02_WestCliff/WorldGatherIronOre"},
    StarterTownPoint{"startertown-iron-vein-03", "Gather", "material_iron_ore", "StarterTown", 21, -217, 21.65283203125, 162, 4, "42_Gathering_Expansion_20260929/Iron_03_NorthwestRocks/WorldGatherIronOre"},
    StarterTownPoint{"startertown-forest-tree-02", "Gather", "material_wood", "StarterTown", 21, -243, 24.708789825439453, 39, 4, "42_Gathering_Expansion_20260929/Wood_02_WestGate/WorldGatherWood"},
    StarterTownPoint{"startertown-forest-tree-03", "Gather", "material_wood", "StarterTown", 21, -139, 30.815006256103516, 184, 4, "42_Gathering_Expansion_20260929/Wood_03_NorthTrail/WorldGatherWood"},
};
constexpr StarterTownPoint services[] = {
    StarterTownPoint{"startertown-service-crafting-01", "Crafting", "", "StarterTown", 21, -61.70000076293945, 18.88951873779297, 58.400001525878906, 4, "27_HillsideTown_Imported/Props/Cartwright_Workbench"},
    StarterTownPoint{"startertown-service-quest-01", "Quest", "", "StarterTown", 21, -104.06587982177734, 18.48982810974121, 27.962018966674805, 4, "27_HillsideTown_Imported/Role_Dressing_20260928/Market_Community_Edge/Role_Market_Noticeboard"},
    StarterTownPoint{"startertown-service-guild-01", "Guild", "", "StarterTown", 21, -123.30000305175781, 26.315380096435547, 107.5, 4, "43_Town_Services_20260929/Guild_Receptionist"},
    StarterTownPoint{"startertown-service-quest-02", "Quest", "", "StarterTown", 21, -104, 18.52669906616211, 31.299999237060547, 4, "43_Town_Services_20260929/Quest_Receptionist"},
    StarterTownPoint{"startertown-service-shop-01", "Shop", "", "StarterTown", 21, -132.96580505371094, 18.527942657470703, 38.09396743774414, 4, "Town_Ambient_Residents_20260929/Cloth_Merchant"},
};

const StarterTownPoint* find(std::span<const StarterTownPoint> points, std::string_view id) {
    const auto found = std::ranges::find(points, id, &StarterTownPoint::id);
    return found == points.end() ? nullptr : &*found;
}
}

std::span<const StarterTownZone> starter_town_zones() { return zones; }
std::span<const StarterTownPoint> starter_town_gather_points() { return gather; }
std::span<const StarterTownPoint> starter_town_service_points() { return services; }

bool starter_town_enabled(std::string_view value) {
    return std::ranges::equal(value, std::string_view{"true"}, {}, [](char c) {
        return c >= 'A' && c <= 'Z' ? static_cast<char>(c - 'A' + 'a') : c;
    });
}
bool is_starter_town_zone(std::string_view name) {
    return std::ranges::find(zones, name, &StarterTownZone::name) != std::end(zones);
}
const StarterTownPoint* find_starter_town_gather(std::string_view id) { return find(gather, id); }
const StarterTownPoint* find_starter_town_service(std::string_view id) { return find(services, id); }

const StarterTownZone* resolve_starter_town_zone(double x, double z) {
    for (const auto& zone : zones) {
        if (x >= zone.min_x && (x < zone.max_x || (zone.max_x == 550 && x == 550)) &&
            z >= zone.min_z && (z < zone.max_z || (zone.max_z == 650 && z == 650))) return &zone;
    }
    return nullptr;
}

std::optional<std::string> starter_town_fingerprint() {
    std::string text = "StarterTownGameplayCatalog/" + std::to_string(starter_town_catalog_version);
    auto append = [&text](std::string_view field) { text.push_back('|'); text.append(field); };
    auto append_real = [&append](double value) {
        // The fixed catalog values require only .NET round-trip fixed decimal notation.
        char digits[128];
        auto result = std::to_chars(std::begin(digits), std::end(digits), value, std::chars_format::fixed);
        append(std::string_view(digits, static_cast<std::size_t>(result.ptr - digits)));
    };
    for (const auto& zone : zones) {
        append(zone.name);
        append(std::to_string(zone.id));
        for (double value : {zone.min_x, zone.max_x, zone.min_z, zone.max_z}) append_real(value);
    }
    for (auto points : {starter_town_gather_points(), starter_town_service_points()}) {
        for (const auto& point : points) {
            append(point.id);
            append(point.kind);
            append(point.material_id);
            append(point.owner_zone_name);
            append(std::to_string(point.owner_zone_id));
            for (double value : {point.x, point.y, point.z, point.radius}) append_real(value);
            append(point.hierarchy_path);
        }
    }
    return wire::sha256(text, true);
}
}
