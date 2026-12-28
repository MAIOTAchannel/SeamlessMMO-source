namespace GatewayServer
{
    internal enum GatherResult
    {
        Granted = 0,
        UnknownMaterial = 1,
        OnCooldown = 2,
        InventoryFull = 3,
    }

    /// <summary>採取可能な素材を限定し、ユーザー・素材ごとに連打を抑制します。</summary>
    internal sealed class GatherService
    {
        private static readonly IReadOnlyDictionary<string, string> NodeItems = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["forest-tree"] = "material_wood", ["iron-vein"] = "material_iron_ore", ["herb-patch"] = "material_herb",
            ["fiber-bush"] = "material_fiber", ["crystal-vein"] = "material_crystal",
        };
        private static readonly HashSet<string> AllowedMaterialIds = new(StringComparer.Ordinal)
        {
            "material_wood", "material_iron_ore", "material_herb", "material_fiber", "material_crystal",
        };
        private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(2);
        private readonly Dictionary<(string UserId, string MaterialId), DateTime> _nextAvailableUtc = new();

        /// <summary>ネットワーク入力の node ID をサーバー定義済みの付与 item へ解決する。</summary>
        public static bool TryResolveNode(string nodeId, out string itemId)
            => NodeItems.TryGetValue(nodeId ?? string.Empty, out itemId!);

        public GatherResult TryGather(string userId, string materialId, DateTime nowUtc, out float remainingCooldownSeconds)
        {
            remainingCooldownSeconds = 0f;
            string normalizedMaterialId = materialId ?? string.Empty;
            if (!AllowedMaterialIds.Contains(normalizedMaterialId))
                return GatherResult.UnknownMaterial;

            var key = (userId, normalizedMaterialId);
            if (_nextAvailableUtc.TryGetValue(key, out DateTime nextAvailableUtc) && nowUtc < nextAvailableUtc)
            {
                remainingCooldownSeconds = (float)(nextAvailableUtc - nowUtc).TotalSeconds;
                return GatherResult.OnCooldown;
            }

            _nextAvailableUtc[key] = nowUtc + Cooldown;
            return GatherResult.Granted;
        }
    }
}
