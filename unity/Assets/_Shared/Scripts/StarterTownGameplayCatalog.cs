#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.Gameplay
{
    /// <summary>Immutable Stage 4 authoring anchors shared by Unity, Gateway, and Progress.</summary>
    public static class StarterTownGameplayCatalog
    {
        public const int CatalogVersion = 1;
        public const string EnableEnvironmentVariable = "STARTERTOWN_GAMEPLAY_ENABLED";

        public readonly struct Zone
        {
            public Zone(string name, int id, double minX, double maxX, double minZ, double maxZ)
            { Name = name; Id = id; MinX = minX; MaxX = maxX; MinZ = minZ; MaxZ = maxZ; }
            public string Name { get; }
            public int Id { get; }
            public double MinX { get; }
            public double MaxX { get; }
            public double MinZ { get; }
            public double MaxZ { get; }
        }

        public readonly struct Point
        {
            public Point(string id, string kind, string materialId, string ownerZoneName, int ownerZoneId,
                double x, double y, double z, double radius, string hierarchyPath)
            {
                Id = id; Kind = kind; MaterialId = materialId; OwnerZoneName = ownerZoneName;
                OwnerZoneId = ownerZoneId; X = x; Y = y; Z = z; Radius = radius; HierarchyPath = hierarchyPath;
            }
            public string Id { get; }
            public string Kind { get; }
            public string MaterialId { get; }
            public string OwnerZoneName { get; }
            public int OwnerZoneId { get; }
            public double X { get; }
            public double Y { get; }
            public double Z { get; }
            public double Radius { get; }
            public string HierarchyPath { get; }
        }

        private static readonly Zone[] ZonesData =
        {
            new Zone("StarterTown", 21, -255, -10, -100, 650),
            new Zone("StarterTownWest", 22, -550, -255, -600, 650),
            new Zone("StarterTownEast", 23, -10, 550, -600, 650),
            new Zone("StarterTownSouth", 24, -255, -10, -600, -100),
        };

        // IDs are fixed independently of hierarchy order. Positions are the source interaction transforms.
        private static readonly Point[] GatherData =
        {
            new Point("startertown-crystal-vein-01", "Gather", "material_crystal", "StarterTown", 21, -208, 23.87657928466797, 169, 4, "41_Gathering_Points_20260929/WorldGatherCrystal"),
            new Point("startertown-fiber-bush-01", "Gather", "material_fiber", "StarterTownEast", 23, 45, 13.553570747375488, 48, 4, "41_Gathering_Points_20260929/WorldGatherFiber"),
            new Point("startertown-herb-patch-01", "Gather", "material_herb", "StarterTown", 21, -20, 17.527725219726562, 13, 4, "41_Gathering_Points_20260929/WorldGatherHerb"),
            new Point("startertown-iron-vein-01", "Gather", "material_iron_ore", "StarterTownWest", 22, -272, 21.889074325561523, -8, 4, "41_Gathering_Points_20260929/WorldGatherIronOre"),
            new Point("startertown-forest-tree-01", "Gather", "material_wood", "StarterTown", 21, -20, 16.28513526916504, 41, 4, "41_Gathering_Points_20260929/WorldGatherWood"),
            new Point("startertown-crystal-vein-02", "Gather", "material_crystal", "StarterTown", 21, -244, 18.981136322021484, -14, 4, "42_Gathering_Expansion_20260929/Crystal_02_SouthwestRocks/WorldGatherCrystal"),
            new Point("startertown-crystal-vein-03", "Gather", "material_crystal", "StarterTown", 21, -122, 33.04866409301758, 269, 4, "42_Gathering_Expansion_20260929/Crystal_03_NorthRocks/WorldGatherCrystal"),
            new Point("startertown-fiber-bush-02", "Gather", "material_fiber", "StarterTown", 21, -65, 12.74464225769043, -50, 4, "42_Gathering_Expansion_20260929/Fiber_02_SouthRoad/WorldGatherFiber"),
            new Point("startertown-fiber-bush-03", "Gather", "material_fiber", "StarterTownEast", 23, 136, 14.890849113464355, 45, 4, "42_Gathering_Expansion_20260929/Fiber_03_EastBridge/WorldGatherFiber"),
            new Point("startertown-herb-patch-02", "Gather", "material_herb", "StarterTownEast", 23, 19, 15.608031272888184, 20, 4, "42_Gathering_Expansion_20260929/Herb_02_EastRoad/WorldGatherHerb"),
            new Point("startertown-herb-patch-03", "Gather", "material_herb", "StarterTown", 21, -159, 14.331704139709473, -65, 4, "42_Gathering_Expansion_20260929/Herb_03_SouthBank/WorldGatherHerb"),
            new Point("startertown-iron-vein-02", "Gather", "material_iron_ore", "StarterTownWest", 22, -301, 26.18280029296875, 4, 4, "42_Gathering_Expansion_20260929/Iron_02_WestCliff/WorldGatherIronOre"),
            new Point("startertown-iron-vein-03", "Gather", "material_iron_ore", "StarterTown", 21, -217, 21.65283203125, 162, 4, "42_Gathering_Expansion_20260929/Iron_03_NorthwestRocks/WorldGatherIronOre"),
            new Point("startertown-forest-tree-02", "Gather", "material_wood", "StarterTown", 21, -243, 24.708789825439453, 39, 4, "42_Gathering_Expansion_20260929/Wood_02_WestGate/WorldGatherWood"),
            new Point("startertown-forest-tree-03", "Gather", "material_wood", "StarterTown", 21, -139, 30.815006256103516, 184, 4, "42_Gathering_Expansion_20260929/Wood_03_NorthTrail/WorldGatherWood"),
        };

        private static readonly Point[] ServiceData =
        {
            new Point("startertown-service-crafting-01", "Crafting", "", "StarterTown", 21, -61.70000076293945, 18.88951873779297, 58.400001525878906, 4, "27_HillsideTown_Imported/Props/Cartwright_Workbench"),
            new Point("startertown-service-quest-01", "Quest", "", "StarterTown", 21, -104.06587982177734, 18.48982810974121, 27.962018966674805, 4, "27_HillsideTown_Imported/Role_Dressing_20260928/Market_Community_Edge/Role_Market_Noticeboard"),
            new Point("startertown-service-guild-01", "Guild", "", "StarterTown", 21, -123.30000305175781, 26.315380096435547, 107.5, 4, "43_Town_Services_20260929/Guild_Receptionist"),
            new Point("startertown-service-quest-02", "Quest", "", "StarterTown", 21, -104, 18.52669906616211, 31.299999237060547, 4, "43_Town_Services_20260929/Quest_Receptionist"),
            new Point("startertown-service-shop-01", "Shop", "", "StarterTown", 21, -132.96580505371094, 18.527942657470703, 38.09396743774414, 4, "Town_Ambient_Residents_20260929/Cloth_Merchant"),
        };

        public static IReadOnlyList<Zone> Zones { get; } = Array.AsReadOnly(ZonesData);
        public static IReadOnlyList<Point> GatherPoints { get; } = Array.AsReadOnly(GatherData);
        public static IReadOnlyList<Point> ServicePoints { get; } = Array.AsReadOnly(ServiceData);
        public static string Fingerprint { get; } = ComputeFingerprint();

        public static bool IsEnabled(Func<string, string?>? environment = null)
            => string.Equals((environment ?? Environment.GetEnvironmentVariable)(EnableEnvironmentVariable), "true", StringComparison.OrdinalIgnoreCase);

        public static bool IsStarterTownZone(string zoneName)
        {
            foreach (Zone zone in ZonesData)
                if (string.Equals(zone.Name, zoneName, StringComparison.Ordinal)) return true;
            return false;
        }

        public static bool TryGetGather(string id, out Point point)
        {
            foreach (Point value in GatherData)
                if (string.Equals(value.Id, id, StringComparison.Ordinal)) { point = value; return true; }
            point = default; return false;
        }

        public static bool TryGetService(string id, out Point point)
        {
            foreach (Point value in ServiceData)
                if (string.Equals(value.Id, id, StringComparison.Ordinal)) { point = value; return true; }
            point = default; return false;
        }

        public static bool TryResolveZone(double worldX, double worldZ, out Zone owner)
        {
            foreach (Zone zone in ZonesData)
                if (worldX >= zone.MinX && (worldX < zone.MaxX || zone.MaxX == 550 && worldX == 550) &&
                    worldZ >= zone.MinZ && (worldZ < zone.MaxZ || zone.MaxZ == 650 && worldZ == 650))
                { owner = zone; return true; }
            owner = default; return false;
        }

        private static string ComputeFingerprint()
        {
            var text = new StringBuilder("StarterTownGameplayCatalog/").Append(CatalogVersion);
            foreach (Zone value in ZonesData)
                text.Append('|').Append(value.Name).Append('|').Append(value.Id).Append('|').Append(F(value.MinX)).Append('|').Append(F(value.MaxX)).Append('|').Append(F(value.MinZ)).Append('|').Append(F(value.MaxZ));
            foreach (Point value in GatherData) AppendPoint(text, value);
            foreach (Point value in ServiceData) AppendPoint(text, value);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()));
                var hex = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash) hex.Append(value.ToString("X2", CultureInfo.InvariantCulture));
                return hex.ToString();
            }
        }

        private static void AppendPoint(StringBuilder text, Point value)
            => text.Append('|').Append(value.Id).Append('|').Append(value.Kind).Append('|').Append(value.MaterialId)
                .Append('|').Append(value.OwnerZoneName).Append('|').Append(value.OwnerZoneId)
                .Append('|').Append(F(value.X)).Append('|').Append(F(value.Y)).Append('|').Append(F(value.Z))
                .Append('|').Append(F(value.Radius)).Append('|').Append(value.HierarchyPath);
        private static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    }
}
