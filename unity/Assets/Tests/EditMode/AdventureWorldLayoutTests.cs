using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

[TestFixture]
public class AdventureWorldLayoutTests
{
    private AdventureWorldLayout layout;

    [SetUp]
    public void SetUp()
    {
        layout = ScriptableObject.CreateInstance<AdventureWorldLayout>();
    }

    [TearDown]
    public void TearDown()
    {
        if (layout != null)
            UnityEngine.Object.DestroyImmediate(layout);
    }

    [Test]
    public void ValidLayout_HasNoErrorsAndSupportsLookups()
    {
        ConfigureValidLayout();

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.IsEmpty(errors);
        Assert.IsTrue(layout.TryGetZone(AdventureWorldLayout.VillageZoneName, out AdventureWorldLayout.ZoneDefinition zone));
        Assert.AreEqual(AdventureWorldLayout.VillageZoneIntId, zone.ZoneIntId);
        Assert.IsTrue(layout.TryGetZone(AdventureWorldLayout.GrasslandZoneIntId, out zone));
        Assert.AreEqual(AdventureWorldLayout.GrasslandZoneName, zone.ZoneName);
        Assert.IsTrue(layout.TryGetNode(AdventureWorldLayout.IronOreNodeId, out AdventureWorldLayout.NodeDefinition node));
        Assert.AreEqual(AdventureInteractionKind.GatheringPoint, node.InteractionKind);
    }

    [TestCase("far", "OutOfRange")]
    [TestCase("wrong-zone", "ZoneMismatch")]
    [TestCase("dead", "PlayerUnavailable")]
    [TestCase("stale-transfer", "StaleTransfer")]
    [TestCase("other-session", "SessionMismatch")]
    [TestCase("fake-material-recipe-node", "InvalidNode")]
    public void ZoneInteractionValidator_RejectsUntrustedOrInvalidState(string scenario, string expected)
    {
        ConfigureValidLayout();
        var request = new AdventureZoneInteractionRequestPacket
        {
            NodeId = AdventureWorldLayout.IronOreNodeId,
            InteractionKind = (int)AdventureInteractionKind.GatheringPoint,
            SessionId = "session-a",
            UserId = "user-a",
            ZoneInstanceId = "zone-grassland",
            TransferGeneration = 4,
        };
        bool ownsSession = true;
        bool hasTransfer = true;
        int transfer = 4;
        string zoneInstance = "zone-grassland";
        bool alive = true;
        Vector3 position = new(95f, 0f, 0f);

        switch (scenario)
        {
            case "far": position = new Vector3(150f, 0f, 0f); break;
            case "wrong-zone": zoneInstance = "zone-village"; break;
            case "dead": alive = false; break;
            case "stale-transfer": hasTransfer = true; transfer = 5; break;
            case "other-session": ownsSession = false; break;
            case "fake-material-recipe-node":
                request.NodeId = "material_iron_ore";
                request.InteractionKind = (int)AdventureInteractionKind.CraftingStation;
                break;
        }

        string actual = GatewayConnector.ValidateAdventureZoneInteraction(
            layout, request, ownsSession, "user-a", isPrewarmed: false,
            hasTransferSequence: hasTransfer, currentTransferSequence: transfer,
            currentZoneIntId: AdventureWorldLayout.GrasslandZoneIntId, currentZoneInstanceId: zoneInstance,
            playerAlive: alive, playerPosition: position);

        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void ZoneInteractionValidator_RejectsSessionWithoutATransferRecord()
    {
        ConfigureValidLayout();
        var request = new AdventureZoneInteractionRequestPacket
        {
            NodeId = AdventureWorldLayout.IronOreNodeId,
            InteractionKind = (int)AdventureInteractionKind.GatheringPoint,
            SessionId = "session-a", UserId = "user-a", ZoneInstanceId = "zone-grassland", TransferGeneration = 4,
        };

        string actual = GatewayConnector.ValidateAdventureZoneInteraction(
            layout, request, ownsSession: true, sessionUserId: "user-a", isPrewarmed: false,
            hasTransferSequence: false, currentTransferSequence: 4,
            currentZoneIntId: AdventureWorldLayout.GrasslandZoneIntId, currentZoneInstanceId: "zone-grassland",
            playerAlive: true, playerPosition: new Vector3(95f, 0f, 0f));

        Assert.That(actual, Is.EqualTo("StaleTransfer"));
    }

    [Test]
    public void ZoneInteractionValidator_VerifiesOnlyCurrentSessionNodeAndLivingNearbyEntity()
    {
        ConfigureValidLayout();
        var request = new AdventureZoneInteractionRequestPacket
        {
            NodeId = AdventureWorldLayout.IronOreNodeId,
            InteractionKind = (int)AdventureInteractionKind.GatheringPoint,
            SessionId = "session-a", UserId = "user-a", ZoneInstanceId = "zone-grassland", TransferGeneration = 4,
        };

        string actual = GatewayConnector.ValidateAdventureZoneInteraction(
            layout, request, ownsSession: true, sessionUserId: "user-a", isPrewarmed: false,
            hasTransferSequence: true, currentTransferSequence: 4,
            currentZoneIntId: AdventureWorldLayout.GrasslandZoneIntId, currentZoneInstanceId: "zone-grassland",
            playerAlive: true, playerPosition: new Vector3(95f, 0f, 0f));

        Assert.That(actual, Is.EqualTo("Verified"));
    }

    [Test]
    public void ZoneInteractionValidator_UsesPlanarDistanceForGroundAnchoredNodes()
    {
        ConfigureValidLayout();
        var request = new AdventureZoneInteractionRequestPacket
        {
            NodeId = AdventureWorldLayout.IronOreNodeId,
            InteractionKind = (int)AdventureInteractionKind.GatheringPoint,
            SessionId = "session-a", UserId = "user-a", ZoneInstanceId = "zone-grassland", TransferGeneration = 4,
        };

        string verticallyOffsetButNearby = GatewayConnector.ValidateAdventureZoneInteraction(
            layout, request, ownsSession: true, sessionUserId: "user-a", isPrewarmed: false,
            hasTransferSequence: true, currentTransferSequence: 4,
            currentZoneIntId: AdventureWorldLayout.GrasslandZoneIntId, currentZoneInstanceId: "zone-grassland",
            playerAlive: true, playerPosition: new Vector3(96.5f, 8f, 0f));
        string horizontallyFar = GatewayConnector.ValidateAdventureZoneInteraction(
            layout, request, ownsSession: true, sessionUserId: "user-a", isPrewarmed: false,
            hasTransferSequence: true, currentTransferSequence: 4,
            currentZoneIntId: AdventureWorldLayout.GrasslandZoneIntId, currentZoneInstanceId: "zone-grassland",
            playerAlive: true, playerPosition: new Vector3(97.01f, 8f, 0f));

        Assert.That(verticallyOffsetButNearby, Is.EqualTo("Verified"));
        Assert.That(horizontallyFar, Is.EqualTo("OutOfRange"));
    }

    [Test]
    public void DuplicateIds_AreReportedWithoutStoppingValidation()
    {
        ConfigureValidLayout();
        List<AdventureWorldLayout.ZoneDefinition> zones = GetField<List<AdventureWorldLayout.ZoneDefinition>>(layout, "zones");
        zones.Add(CreateZone("AdventureTrailVillage", 12, Vector3.zero));

        List<AdventureWorldLayout.NodeDefinition> nodes = GetField<List<AdventureWorldLayout.NodeDefinition>>(layout, "nodes");
        nodes.Add(CreateNode(
            AdventureWorldLayout.RequesterNodeId,
            AdventureInteractionKind.QuestRequester,
            "AdventureTrailVillage",
            Vector3.zero,
            0f,
            string.Empty));

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains("zoneName 'AdventureTrailVillage' が重複"));
        Assert.That(errors, Has.Some.Contains("zoneIntId '12' が重複"));
        Assert.That(errors, Has.Some.Contains($"nodeId '{AdventureWorldLayout.RequesterNodeId}' が重複"));
        Assert.That(errors, Has.Some.Contains("radius は正の有限値"));
        Assert.That(errors, Has.Some.Contains("contentId が空"));
    }

    [Test]
    public void UnknownZone_IsReported()
    {
        ConfigureValidLayout();
        AdventureWorldLayout.NodeDefinition requester = GetField<List<AdventureWorldLayout.NodeDefinition>>(layout, "nodes")[0];
        SetField(requester, "zoneName", "MissingZone");

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains("未知の Zone 'MissingZone'"));
    }

    [Test]
    public void PositionsOutsideBounds_AreReportedForNodeAndRespawn()
    {
        ConfigureValidLayout();
        AdventureWorldLayout.ZoneDefinition village = GetField<List<AdventureWorldLayout.ZoneDefinition>>(layout, "zones")[0];
        SetField(village, "respawnAnchor", new Vector3(100f, 0f, 0f));
        AdventureWorldLayout.NodeDefinition requester = GetField<List<AdventureWorldLayout.NodeDefinition>>(layout, "nodes")[0];
        SetField(requester, "worldPosition", new Vector3(-100f, 0f, 0f));

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains("respawn anchor").And.Contains("bounds 外"));
        Assert.That(errors, Has.Some.Contains($"Node '{AdventureWorldLayout.RequesterNodeId}'").And.Contains("bounds 外"));
    }

    [Test]
    public void NonFiniteBoundsRespawnAndNodePosition_AreReported()
    {
        ConfigureValidLayout();
        AdventureWorldLayout.ZoneDefinition village = GetField<List<AdventureWorldLayout.ZoneDefinition>>(layout, "zones")[0];
        SetField(village, "bounds", new Bounds(
            new Vector3(float.NaN, 0f, 0f),
            new Vector3(40f, float.PositiveInfinity, 40f)));
        SetField(village, "respawnAnchor", new Vector3(float.PositiveInfinity, 0f, 0f));
        AdventureWorldLayout.NodeDefinition requester = GetField<List<AdventureWorldLayout.NodeDefinition>>(layout, "nodes")[0];
        SetField(requester, "worldPosition", new Vector3(float.NaN, 0f, 0f));

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains("bounds center は有限値"));
        Assert.That(errors, Has.Some.Contains("bounds size は有限値"));
        Assert.That(errors, Has.Some.Contains("respawn anchor は有限値"));
        Assert.That(errors, Has.Some.Contains($"Node '{AdventureWorldLayout.RequesterNodeId}'").And.Contains("world position は有限値"));
    }

    [Test]
    public void BoundsWithZeroSizeAxis_AreReported()
    {
        ConfigureValidLayout();
        AdventureWorldLayout.ZoneDefinition village = GetField<List<AdventureWorldLayout.ZoneDefinition>>(layout, "zones")[0];
        SetField(village, "bounds", new Bounds(Vector3.zero, new Vector3(40f, 0f, 40f)));

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains("bounds size の各軸は正の値"));
    }

    [Test]
    public void MissingRequiredNode_IsReported()
    {
        ConfigureValidLayout();
        GetField<List<AdventureWorldLayout.NodeDefinition>>(layout, "nodes").RemoveAt(3);

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains($"必須 Node '{AdventureWorldLayout.FiberNodeId}'"));
    }

    [Test]
    public void NullElements_AreReportedAndRemainingDefinitionsAreValidated()
    {
        ConfigureValidLayout();
        GetField<List<AdventureWorldLayout.ZoneDefinition>>(layout, "zones").Add(null);
        GetField<List<AdventureWorldLayout.NodeDefinition>>(layout, "nodes").Add(null);

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains("Zone[2] が null"));
        Assert.That(errors, Has.Some.Contains("Node[4] が null"));
    }

    [Test]
    public void Zones_MustContainExactlyTheTwoRequiredNames()
    {
        ConfigureValidLayout();
        List<AdventureWorldLayout.ZoneDefinition> zones = GetField<List<AdventureWorldLayout.ZoneDefinition>>(layout, "zones");
        zones.RemoveAt(1);
        zones.Add(CreateZone("AdventureTrailGrasslandTypo", AdventureWorldLayout.GrasslandZoneIntId, new Vector3(100f, 0f, 0f)));
        zones.Add(CreateZone("ExtraZone", 13, new Vector3(200f, 0f, 0f)));

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains("Zone 定義は必須の2件だけ"));
        Assert.That(errors, Has.Some.Contains($"必須 Zone '{AdventureWorldLayout.GrasslandZoneName}' がありません"));
        Assert.That(errors, Has.Some.Contains("余分または誤名の Zone 'AdventureTrailGrasslandTypo'"));
        Assert.That(errors, Has.Some.Contains("余分または誤名の Zone 'ExtraZone'"));
    }

    [Test]
    public void ZoneIntIds_MustMatchTopologyAndStayInByteRange()
    {
        ConfigureValidLayout();
        List<AdventureWorldLayout.ZoneDefinition> zones = GetField<List<AdventureWorldLayout.ZoneDefinition>>(layout, "zones");
        SetField(zones[0], "zoneIntId", 0);
        SetField(zones[1], "zoneIntId", 256);

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains($"必須 Zone '{AdventureWorldLayout.VillageZoneName}' の zoneIntId は {AdventureWorldLayout.VillageZoneIntId}"));
        Assert.That(errors, Has.Some.Contains($"必須 Zone '{AdventureWorldLayout.GrasslandZoneName}' の zoneIntId は {AdventureWorldLayout.GrasslandZoneIntId}"));
        Assert.That(errors, Has.Some.Contains("zoneIntId は 1..255").And.Contains("AdventureTrailVillage"));
        Assert.That(errors, Has.Some.Contains("zoneIntId は 1..255").And.Contains("AdventureTrailGrassland"));
    }

    [Test]
    public void RequiredNodeMetadata_MustMatchCanonicalMeaning()
    {
        ConfigureValidLayout();
        List<AdventureWorldLayout.NodeDefinition> nodes = GetField<List<AdventureWorldLayout.NodeDefinition>>(layout, "nodes");
        SetField(nodes[0], "interactionKind", AdventureInteractionKind.GatheringPoint);
        SetField(nodes[1], "zoneName", AdventureWorldLayout.GrasslandZoneName);
        SetField(nodes[2], "contentId", AdventureWorldLayout.FiberContentId);

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains($"必須 Node '{AdventureWorldLayout.RequesterNodeId}' の interactionKind"));
        Assert.That(errors, Has.Some.Contains($"必須 Node '{AdventureWorldLayout.CraftingStationNodeId}' の zoneName"));
        Assert.That(errors, Has.Some.Contains($"必須 Node '{AdventureWorldLayout.IronOreNodeId}' の contentId"));
    }

    [Test]
    public void UndefinedInteractionKind_IsReported()
    {
        ConfigureValidLayout();
        AdventureWorldLayout.NodeDefinition fiber = GetField<List<AdventureWorldLayout.NodeDefinition>>(layout, "nodes")[3];
        SetField(fiber, "interactionKind", (AdventureInteractionKind)999);

        IReadOnlyList<string> errors = layout.ValidateLayout();

        Assert.That(errors, Has.Some.Contains("interactionKind '999' は未定義"));
    }

    [Test]
    public void AssetSerialization_RoundTripsAllCanonicalDefinitions()
    {
        ConfigureValidLayout();
        string assetPath = $"Assets/Tests/EditMode/__AdventureWorldLayoutSerialization_{Guid.NewGuid():N}.asset";

        try
        {
            AssetDatabase.CreateAsset(layout, assetPath);
            EditorUtility.SetDirty(layout);
            AssetDatabase.SaveAssets();
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);

            AdventureWorldLayout loaded = AssetDatabase.LoadAssetAtPath<AdventureWorldLayout>(assetPath);
            Assert.IsNotNull(loaded);
            Assert.IsEmpty(loaded.ValidateLayout());
            Assert.AreEqual(2, loaded.Zones.Count);
            Assert.AreEqual(4, loaded.Nodes.Count);
            Assert.IsTrue(loaded.TryGetZone(AdventureWorldLayout.GrasslandZoneIntId, out AdventureWorldLayout.ZoneDefinition zone));
            Assert.AreEqual(new Vector3(100f, 0f, 0f), zone.RespawnAnchor);
            Assert.IsTrue(loaded.TryGetNode(AdventureWorldLayout.FiberNodeId, out AdventureWorldLayout.NodeDefinition node));
            Assert.AreEqual(AdventureWorldLayout.FiberContentId, node.ContentId);
            Assert.AreEqual(new Vector3(105f, 0f, 0f), node.WorldPosition);
        }
        finally
        {
            AssetDatabase.DeleteAsset(assetPath);
            layout = null;
        }
    }

    [Test]
    public void ZoneInteractionValidator_ConvertsAuthoredNodeIntoTheLocalZoneFrame()
    {
        ConfigureValidLayout();
        var request = new AdventureZoneInteractionRequestPacket
        {
            NodeId = AdventureWorldLayout.IronOreNodeId,
            InteractionKind = (int)AdventureInteractionKind.GatheringPoint,
            SessionId = "session-a", UserId = "user-a", ZoneInstanceId = "zone-grassland", TransferGeneration = 4,
        };

        string actual = GatewayConnector.ValidateAdventureZoneInteraction(
            layout, request, ownsSession: true, sessionUserId: "user-a", isPrewarmed: false,
            hasTransferSequence: true, currentTransferSequence: 4,
            currentZoneIntId: AdventureWorldLayout.GrasslandZoneIntId, currentZoneInstanceId: "zone-grassland",
            playerAlive: true, playerPosition: new Vector3(-5f, 0f, 0f), zoneOrigin: new Vector3(100f, 0f, 0f));

        Assert.That(actual, Is.EqualTo("Verified"));
    }

    private void ConfigureValidLayout()
    {
        SetField(layout, "zones", new List<AdventureWorldLayout.ZoneDefinition>
        {
            CreateZone(AdventureWorldLayout.VillageZoneName, AdventureWorldLayout.VillageZoneIntId, Vector3.zero),
            CreateZone(AdventureWorldLayout.GrasslandZoneName, AdventureWorldLayout.GrasslandZoneIntId, new Vector3(100f, 0f, 0f)),
        });

        SetField(layout, "nodes", new List<AdventureWorldLayout.NodeDefinition>
        {
            CreateNode(AdventureWorldLayout.RequesterNodeId, AdventureInteractionKind.QuestRequester,
                AdventureWorldLayout.VillageZoneName, new Vector3(-5f, 0f, 0f), 2f, AdventureWorldLayout.RequesterContentId),
            CreateNode(AdventureWorldLayout.CraftingStationNodeId, AdventureInteractionKind.CraftingStation,
                AdventureWorldLayout.VillageZoneName, new Vector3(5f, 0f, 0f), 2f, AdventureWorldLayout.CraftingStationContentId),
            CreateNode(AdventureWorldLayout.IronOreNodeId, AdventureInteractionKind.GatheringPoint,
                AdventureWorldLayout.GrasslandZoneName, new Vector3(95f, 0f, 0f), 2f, AdventureWorldLayout.IronOreContentId),
            CreateNode(AdventureWorldLayout.FiberNodeId, AdventureInteractionKind.GatheringPoint,
                AdventureWorldLayout.GrasslandZoneName, new Vector3(105f, 0f, 0f), 2f, AdventureWorldLayout.FiberContentId),
        });
    }

    private static AdventureWorldLayout.ZoneDefinition CreateZone(string name, int id, Vector3 center)
    {
        var zone = new AdventureWorldLayout.ZoneDefinition();
        SetField(zone, "zoneName", name);
        SetField(zone, "zoneIntId", id);
        SetField(zone, "bounds", new Bounds(center, new Vector3(40f, 10f, 40f)));
        SetField(zone, "respawnAnchor", center);
        return zone;
    }

    private static AdventureWorldLayout.NodeDefinition CreateNode(
        string nodeId,
        AdventureInteractionKind interactionKind,
        string zoneName,
        Vector3 position,
        float radius,
        string contentId)
    {
        var node = new AdventureWorldLayout.NodeDefinition();
        SetField(node, "nodeId", nodeId);
        SetField(node, "interactionKind", interactionKind);
        SetField(node, "zoneName", zoneName);
        SetField(node, "worldPosition", position);
        SetField(node, "radius", radius);
        SetField(node, "contentId", contentId);
        return node;
    }

    private static T GetField<T>(object target, string fieldName)
    {
        return (T)GetFieldInfo(target, fieldName).GetValue(target);
    }

    private static void SetField<T>(object target, string fieldName, T value)
    {
        GetFieldInfo(target, fieldName).SetValue(target, value);
    }

    private static FieldInfo GetFieldInfo(object target, string fieldName)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, $"{target.GetType().Name}.{fieldName} が見つかりません。");
        return field;
    }
}
