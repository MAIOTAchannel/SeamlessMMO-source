using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 冒険用の固定地点で実行できる相互作用の種類です。
/// </summary>
public enum AdventureInteractionKind
{
    Unknown = 0,
    QuestRequester = 1,
    CraftingStation = 2,
    GatheringPoint = 3,
}

/// <summary>
/// 冒険用ワールドのゾーンと固定 Node 配置を Client / Server で共有する正本です。
/// </summary>
[CreateAssetMenu(fileName = "AdventureWorldLayout", menuName = "SeamlessMMO/Adventure World Layout")]
public sealed class AdventureWorldLayout : ScriptableObject
{
    public const string VillageZoneName = "AdventureTrailVillage";
    public const int VillageZoneIntId = 11;
    public const string GrasslandZoneName = "AdventureTrailGrassland";
    public const int GrasslandZoneIntId = 12;

    public const string RequesterNodeId = "trail_village_requester";
    public const string CraftingStationNodeId = "trail_village_crafting_station";
    public const string IronOreNodeId = "trail_grassland_iron_ore_01";
    public const string FiberNodeId = "trail_grassland_fiber_01";

    public const string RequesterContentId = "q_trail_preparation";
    public const string CraftingStationContentId = "recipe_trail_armor";
    public const string IronOreContentId = "material_iron_ore";
    public const string FiberContentId = "material_fiber";

    private static readonly string[] RequiredNodeIds =
    {
        RequesterNodeId,
        CraftingStationNodeId,
        IronOreNodeId,
        FiberNodeId,
    };

    /// <summary>Server Zone 一つ分のワールド範囲と復帰地点です。</summary>
    [Serializable]
    public sealed class ZoneDefinition
    {
        [SerializeField] private string zoneName;
        [SerializeField] private int zoneIntId;
        [SerializeField] private Bounds bounds;
        [SerializeField] private Vector3 respawnAnchor;

        public string ZoneName => zoneName;
        public int ZoneIntId => zoneIntId;
        public Bounds Bounds => bounds;
        public Vector3 RespawnAnchor => respawnAnchor;
    }

    /// <summary>Client / Server が同じ座標と識別子で参照する固定 Node です。</summary>
    [Serializable]
    public sealed class NodeDefinition
    {
        [SerializeField] private string nodeId;
        [SerializeField] private AdventureInteractionKind interactionKind;
        [SerializeField] private string zoneName;
        [SerializeField] private Vector3 worldPosition;
        [SerializeField] private float radius;
        [SerializeField] private string contentId;

        public string NodeId => nodeId;
        public AdventureInteractionKind InteractionKind => interactionKind;
        public string ZoneName => zoneName;
        public Vector3 WorldPosition => worldPosition;
        public float Radius => radius;
        public string ContentId => contentId;
    }

    [SerializeField] private List<ZoneDefinition> zones = new();
    [SerializeField] private List<NodeDefinition> nodes = new();

    /// <summary>定義済み Zone の読み取り専用一覧です。</summary>
    public IReadOnlyList<ZoneDefinition> Zones => zones;

    /// <summary>定義済み Node の読み取り専用一覧です。</summary>
    public IReadOnlyList<NodeDefinition> Nodes => nodes;

    public bool TryGetZone(string zoneName, out ZoneDefinition zone)
    {
        if (zones != null)
        {
            foreach (ZoneDefinition candidate in zones)
            {
                if (candidate != null && string.Equals(candidate.ZoneName, zoneName, StringComparison.Ordinal))
                {
                    zone = candidate;
                    return true;
                }
            }
        }

        zone = null;
        return false;
    }

    public bool TryGetZone(int zoneIntId, out ZoneDefinition zone)
    {
        if (zones != null)
        {
            foreach (ZoneDefinition candidate in zones)
            {
                if (candidate != null && candidate.ZoneIntId == zoneIntId)
                {
                    zone = candidate;
                    return true;
                }
            }
        }

        zone = null;
        return false;
    }

    public bool TryGetNode(string nodeId, out NodeDefinition node)
    {
        if (nodes != null)
        {
            foreach (NodeDefinition candidate in nodes)
            {
                if (candidate != null && string.Equals(candidate.NodeId, nodeId, StringComparison.Ordinal))
                {
                    node = candidate;
                    return true;
                }
            }
        }

        node = null;
        return false;
    }

    /// <summary>
    /// 全定義を検査し、見つかった問題を一件ずつ返します。
    /// 不正な要素があっても例外を送出せず、残りの定義も検査します。
    /// </summary>
    public IReadOnlyList<string> ValidateLayout()
    {
        var errors = new List<string>();
        CollectValidationErrors(errors);
        return errors;
    }

    /// <summary>全定義の検査結果を呼び出し側のリストへ追記します。</summary>
    public void CollectValidationErrors(List<string> errors)
    {
        if (errors == null)
            throw new ArgumentNullException(nameof(errors));

        var zonesByName = new Dictionary<string, ZoneDefinition>(StringComparer.Ordinal);
        var zoneIntIds = new HashSet<int>();

        if (zones == null)
        {
            errors.Add("Zone 一覧が null です。");
        }
        else
        {
            for (int index = 0; index < zones.Count; index++)
            {
                ZoneDefinition zone = zones[index];
                if (zone == null)
                {
                    errors.Add($"Zone[{index}] が null です。");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(zone.ZoneName))
                {
                    errors.Add($"Zone[{index}] の zoneName が空です。");
                }
                else if (!zonesByName.TryAdd(zone.ZoneName, zone))
                {
                    errors.Add($"zoneName '{zone.ZoneName}' が重複しています。");
                }

                if (!zoneIntIds.Add(zone.ZoneIntId))
                    errors.Add($"zoneIntId '{zone.ZoneIntId}' が重複しています。");

                if (zone.ZoneIntId < 1 || zone.ZoneIntId > byte.MaxValue)
                    errors.Add($"Zone '{DisplayId(zone.ZoneName)}' の zoneIntId は 1..255 の範囲でなければなりません。");

                bool boundsCenterIsFinite = IsFinite(zone.Bounds.center);
                bool boundsSizeIsFinite = IsFinite(zone.Bounds.size);
                bool boundsSizeIsPositive = zone.Bounds.size.x > 0f &&
                                            zone.Bounds.size.y > 0f &&
                                            zone.Bounds.size.z > 0f;
                bool respawnAnchorIsFinite = IsFinite(zone.RespawnAnchor);
                if (!boundsCenterIsFinite)
                    errors.Add($"Zone '{DisplayId(zone.ZoneName)}' の bounds center は有限値でなければなりません。");
                if (!boundsSizeIsFinite)
                    errors.Add($"Zone '{DisplayId(zone.ZoneName)}' の bounds size は有限値でなければなりません。");
                if (!boundsSizeIsPositive)
                    errors.Add($"Zone '{DisplayId(zone.ZoneName)}' の bounds size の各軸は正の値でなければなりません。");
                if (!respawnAnchorIsFinite)
                    errors.Add($"Zone '{DisplayId(zone.ZoneName)}' の respawn anchor は有限値でなければなりません。");
                else if (boundsCenterIsFinite && boundsSizeIsFinite && boundsSizeIsPositive &&
                         !zone.Bounds.Contains(zone.RespawnAnchor))
                {
                    errors.Add(
                        $"Zone '{DisplayId(zone.ZoneName)}' の respawn anchor {zone.RespawnAnchor} が bounds 外です。");
                }
            }

            if (zones.Count != 2)
                errors.Add($"Zone 定義は必須の2件だけでなければなりません（現在 {zones.Count} 件）。");

            ValidateRequiredZone(zonesByName, VillageZoneName, VillageZoneIntId, errors);
            ValidateRequiredZone(zonesByName, GrasslandZoneName, GrasslandZoneIntId, errors);

            foreach (ZoneDefinition zone in zones)
            {
                if (zone != null && !IsRequiredZoneName(zone.ZoneName))
                    errors.Add($"余分または誤名の Zone '{DisplayId(zone.ZoneName)}' があります。");
            }
        }

        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        if (nodes == null)
        {
            errors.Add("Node 一覧が null です。");
        }
        else
        {
            for (int index = 0; index < nodes.Count; index++)
            {
                NodeDefinition node = nodes[index];
                if (node == null)
                {
                    errors.Add($"Node[{index}] が null です。");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(node.NodeId))
                {
                    errors.Add($"Node[{index}] の nodeId が空です。");
                }
                else if (!nodeIds.Add(node.NodeId))
                {
                    errors.Add($"nodeId '{node.NodeId}' が重複しています。");
                }

                bool worldPositionIsFinite = IsFinite(node.WorldPosition);
                if (!worldPositionIsFinite)
                    errors.Add($"Node '{DisplayId(node.NodeId)}' の world position は有限値でなければなりません。");

                if (string.IsNullOrWhiteSpace(node.ZoneName))
                {
                    errors.Add($"Node '{DisplayId(node.NodeId)}' の zoneName が空です。");
                }
                else if (!zonesByName.TryGetValue(node.ZoneName, out ZoneDefinition zone))
                {
                    errors.Add($"Node '{DisplayId(node.NodeId)}' が未知の Zone '{node.ZoneName}' を参照しています。");
                }
                else if (worldPositionIsFinite && IsFinite(zone.Bounds.center) && IsFinite(zone.Bounds.size) &&
                         zone.Bounds.size.x > 0f && zone.Bounds.size.y > 0f && zone.Bounds.size.z > 0f &&
                         !zone.Bounds.Contains(node.WorldPosition))
                {
                    errors.Add(
                        $"Node '{DisplayId(node.NodeId)}' の world position {node.WorldPosition} が Zone '{node.ZoneName}' の bounds 外です。");
                }

                if (node.Radius <= 0f || float.IsNaN(node.Radius) || float.IsInfinity(node.Radius))
                    errors.Add($"Node '{DisplayId(node.NodeId)}' の radius は正の有限値でなければなりません。");

                if (string.IsNullOrWhiteSpace(node.ContentId))
                    errors.Add($"Node '{DisplayId(node.NodeId)}' の contentId が空です。");

                if (node.InteractionKind == AdventureInteractionKind.Unknown)
                    errors.Add($"Node '{DisplayId(node.NodeId)}' の interactionKind が未設定です。");
                else if (!Enum.IsDefined(typeof(AdventureInteractionKind), node.InteractionKind))
                    errors.Add($"Node '{DisplayId(node.NodeId)}' の interactionKind '{(int)node.InteractionKind}' は未定義です。");

                ValidateRequiredNode(node, errors);
            }
        }

        foreach (string requiredNodeId in RequiredNodeIds)
        {
            if (!nodeIds.Contains(requiredNodeId))
                errors.Add($"必須 Node '{requiredNodeId}' がありません。");
        }
    }

    private static void ValidateRequiredZone(
        IReadOnlyDictionary<string, ZoneDefinition> zonesByName,
        string requiredName,
        int requiredIntId,
        List<string> errors)
    {
        if (!zonesByName.TryGetValue(requiredName, out ZoneDefinition zone))
        {
            errors.Add($"必須 Zone '{requiredName}' がありません。");
            return;
        }

        if (zone.ZoneIntId != requiredIntId)
        {
            errors.Add(
                $"必須 Zone '{requiredName}' の zoneIntId は {requiredIntId} でなければなりません（現在 {zone.ZoneIntId}）。");
        }
    }

    private static bool IsRequiredZoneName(string zoneName)
    {
        return string.Equals(zoneName, VillageZoneName, StringComparison.Ordinal) ||
               string.Equals(zoneName, GrasslandZoneName, StringComparison.Ordinal);
    }

    private static void ValidateRequiredNode(NodeDefinition node, List<string> errors)
    {
        AdventureInteractionKind expectedKind;
        string expectedZoneName;
        string expectedContentId;

        switch (node.NodeId)
        {
            case RequesterNodeId:
                expectedKind = AdventureInteractionKind.QuestRequester;
                expectedZoneName = VillageZoneName;
                expectedContentId = RequesterContentId;
                break;
            case CraftingStationNodeId:
                expectedKind = AdventureInteractionKind.CraftingStation;
                expectedZoneName = VillageZoneName;
                expectedContentId = CraftingStationContentId;
                break;
            case IronOreNodeId:
                expectedKind = AdventureInteractionKind.GatheringPoint;
                expectedZoneName = GrasslandZoneName;
                expectedContentId = IronOreContentId;
                break;
            case FiberNodeId:
                expectedKind = AdventureInteractionKind.GatheringPoint;
                expectedZoneName = GrasslandZoneName;
                expectedContentId = FiberContentId;
                break;
            default:
                return;
        }

        if (node.InteractionKind != expectedKind)
        {
            errors.Add(
                $"必須 Node '{node.NodeId}' の interactionKind は {expectedKind} でなければなりません。");
        }

        if (!string.Equals(node.ZoneName, expectedZoneName, StringComparison.Ordinal))
            errors.Add($"必須 Node '{node.NodeId}' の zoneName は '{expectedZoneName}' でなければなりません。");

        if (!string.Equals(node.ContentId, expectedContentId, StringComparison.Ordinal))
            errors.Add($"必須 Node '{node.NodeId}' の contentId は '{expectedContentId}' でなければなりません。");
    }

    private static string DisplayId(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? "<empty>" : value;
    }

    private static bool IsFinite(Vector3 value)
    {
        return !float.IsNaN(value.x) && !float.IsInfinity(value.x) &&
               !float.IsNaN(value.y) && !float.IsInfinity(value.y) &&
               !float.IsNaN(value.z) && !float.IsInfinity(value.z);
    }
}
