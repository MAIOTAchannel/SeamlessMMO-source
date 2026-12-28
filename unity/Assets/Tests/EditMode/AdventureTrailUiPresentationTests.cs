using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

[TestFixture]
public sealed class AdventureTrailUiPresentationTests
{
    [Test]
    public void CraftingModal_UsesTheFixedNodeSubmissionPath()
    {
        Assert.That(WorldInteractionPresenter.IsAdventureInteractionBlockedByModal(true, true, false), Is.True);
        Assert.That(WorldInteractionPresenter.IsAdventureInteractionBlockedByModal(true, true, true), Is.False,
            "仕立て台 recipe row は開いている modal から固定 Node の permit 経路を送れる。");
    }

    /// <summary>
    /// VS-08 で追加した合成モーダルは、表示文言や gate 判定だけでは不十分です。
    /// 実際の HudRow click が legacy CraftRequest ではなく、開いている固定 station の
    /// NodeId を持つ Adventure request を Gateway peer へ送ることまで確認します。
    /// </summary>
    [Test]
    public void CraftingModalRow_Click_SendsFixedStationAdventureRequestToPeer()
    {
        using var gateway = new CaptureGateway();
        GameObject clientObject = new("AdventureCraftUiClient");
        GameObject stationObject = new("AdventureCraftStation");
        AdventureWorldLayout layout = ScriptableObject.CreateInstance<AdventureWorldLayout>();

        try
        {
            Client client = clientObject.AddComponent<Client>();
            InitializeClientNetwork(client);
            ClientInventorySystem inventory = clientObject.GetComponent<ClientInventorySystem>()
                ?? clientObject.AddComponent<ClientInventorySystem>();
            WorldInteractionPresenter presenter = clientObject.GetComponent<WorldInteractionPresenter>()
                ?? clientObject.AddComponent<WorldInteractionPresenter>();
            // EditMode AddComponent は Awake を実行しない。production Awake と同じ依存を明示する。
            SetField(presenter, "_client", client);
            SetField(presenter, "_inventory", inventory);
            ConnectCapturePeer(client, gateway);
            SetAdventureBinding(client, AdventureWorldLayout.VillageZoneIntId, "village-instance", 3);

            ConfigureLayout(layout);
            AdventureTrailNodeMarker station = stationObject.AddComponent<AdventureTrailNodeMarker>();
            station.ConfigureForEditor(layout, AdventureWorldLayout.CraftingStationNodeId, Array.Empty<string>());
            Invoke(presenter, "BuildFixedAdventureInteractions");
            Invoke(inventory, "OnRecipeState", new RecipeStatePacket
            {
                RecipeId = AdventureWorldLayout.CraftingStationContentId,
                Name = "旅人の胴当て",
                ResultItemId = "armor_trail",
                ResultCount = 1,
                IngredientCount = 0,
            });

            FrostShopOverlayPresenter shopOverlay = clientObject.GetComponent<FrostShopOverlayPresenter>()
                ?? clientObject.AddComponent<FrostShopOverlayPresenter>();
            Type kindType = typeof(WorldInteractionPresenter).GetNestedType("InteractionKind", BindingFlags.NonPublic);
            Invoke(presenter, "OpenModal", Enum.Parse(kindType, "Crafting"));

            Assert.That(shopOverlay.IsOpen, Is.True);
            Assert.That(shopOverlay.TryInvokeRow("craft-recipe-0"), Is.True);
            Assert.That(PumpUntil(client, gateway, () => gateway.AdventureInteraction != null), Is.True);

            AdventureInteractionRequestPacket request = gateway.AdventureInteraction;
            Assert.That(request.NodeId, Is.EqualTo(AdventureWorldLayout.CraftingStationNodeId));
            Assert.That(request.InteractionKind, Is.EqualTo((int)AdventureInteractionKind.CraftingStation));
            Assert.That(request.ZoneInstanceId, Is.EqualTo("village-instance"));
            Assert.That(request.TransferGeneration, Is.EqualTo(3));
            Assert.That(request.AdventureOperationPermit, Is.EqualTo("test-permit"));
            Assert.That(gateway.CraftRequestCount, Is.Zero, "Adventure modal must not bypass the fixed Node path.");
        }
        finally
        {
            HudInputGate.ResetForTests();
            Object.DestroyImmediate(layout);
            Object.DestroyImmediate(stationObject);
            Object.DestroyImmediate(clientObject);
            if (FrostUiRoot.Instance != null)
                Object.DestroyImmediate(FrostUiRoot.Instance.gameObject);
        }
    }

    [Test]
    public void NonShopArmor_UsesDisplayCatalogForEquipability()
    {
        var armor = new ClientItemDisplayView
        {
            ItemId = "armor_trail", Category = ClientItemCategory.Equipment, EquipSlot = ClientEquipmentSlot.Body,
        };
        Assert.That(ClientInventorySystem.IsEquipableDisplay(armor), Is.True);
        armor.EquipSlot = null;
        Assert.That(ClientInventorySystem.IsEquipableDisplay(armor), Is.False);
    }

    /// <summary>
    /// shop catalog に存在しない合成胴装備も、バッグの実行行から display catalog を根拠に
    /// permit 付き Equip request へ到達することを確認します。
    /// </summary>
    [Test]
    public void BagArmorRow_Click_SendsAdventureEquipRequestForNonShopDisplayCatalogArmor()
    {
        using var gateway = new CaptureGateway();
        GameObject clientObject = new("AdventureBagUiClient");

        try
        {
            Client client = clientObject.AddComponent<Client>();
            InitializeClientNetwork(client);
            ClientInventorySystem inventory = clientObject.GetComponent<ClientInventorySystem>()
                ?? clientObject.AddComponent<ClientInventorySystem>();
            FrostBagPage bag = clientObject.GetComponent<FrostBagPage>() ?? clientObject.AddComponent<FrostBagPage>();
            ConnectCapturePeer(client, gateway);
            SetAdventureBinding(client, AdventureWorldLayout.VillageZoneIntId, "village-instance", 4);

            Invoke(inventory, "OnInventorySlotState", new InventorySlotStatePacket
            {
                SlotIndex = 6,
                ItemId = "armor_trail",
                Count = 1,
            });
            Invoke(inventory, "OnItemDisplayEntry", new ItemDisplayEntryPacket
            {
                ItemId = "armor_trail",
                Name = "旅人の胴当て",
                Category = (int)ClientItemCategory.Equipment,
                EquipSlot = (int)ClientEquipmentSlot.Body,
                MaxStack = 1,
                FlatDefense = 3,
            });

            bag.BuildView();
            bag.OnOpened();
            bag.Refresh();

            Assert.That(bag.DisplayedTiles, Has.Count.GreaterThanOrEqualTo(1));
            StringAssert.Contains("旅人の胴当て", bag.DisplayedTiles[0].Name);
            // タイル選択後に主操作ボタンから装備要求を送る（Frost バッグ UI の導線）。
            Assert.That(bag.TrySelectItemForPrimaryAction("armor_trail", out _), Is.True);
            Assert.That(bag.TryClickSelectedPrimaryAction("armor_trail", out _), Is.True);
            Assert.That(PumpUntil(client, gateway, () => gateway.EquipRequest != null), Is.True);

            EquipmentEquipRequestPacket request = gateway.EquipRequest;
            Assert.That(request.SlotIndex, Is.EqualTo(6));
            Assert.That(request.AdventureOperationPermit, Is.EqualTo("test-permit"));
            Assert.That(request.OperationSequence, Is.EqualTo(1));
            Assert.That(request.ZoneInstanceId, Is.EqualTo("village-instance"));
            Assert.That(request.TransferGeneration, Is.EqualTo(4));
        }
        finally
        {
            HudInputGate.ResetForTests();
            Object.DestroyImmediate(clientObject);
            if (FrostUiRoot.Instance != null)
                Object.DestroyImmediate(FrostUiRoot.Instance.gameObject);
        }
    }

    [Test]
    public void QuestSign_ChangesFromProgressToReportAndNextPreview()
    {
        var quest = new ClientQuestView
        {
            RequesterNodeId = AdventureWorldLayout.RequesterNodeId,
            Status = ClientQuestStatus.Active,
            NextObjective = "鉄鉱石を集める",
        };
        var quests = new List<ClientQuestView> { quest };
        StringAssert.Contains("進行中", AdventureTrailQuestSignPresenter.BuildLabelText(quests, quest.RequesterNodeId));

        quest.Status = ClientQuestStatus.Completed;
        quest.NextObjective = "仕立て台へ向かう";
        StringAssert.Contains("報告できます", AdventureTrailQuestSignPresenter.BuildLabelText(quests, quest.RequesterNodeId));

        quest.Status = ClientQuestStatus.Claimed;
        quest.NextObjective = "守護者の依頼";
        StringAssert.Contains("守護者の依頼", AdventureTrailQuestSignPresenter.BuildLabelText(quests, quest.RequesterNodeId));

        // QuestService は最終 objective の Claim 後、次目的地を空で同期する。
        quest.NextObjective = string.Empty;
        string finalLabel = AdventureTrailQuestSignPresenter.BuildLabelText(quests, quest.RequesterNodeId);
        StringAssert.Contains("次の依頼を確認", finalLabel);
        Assert.That(finalLabel, Does.Not.Contain("次:"));
    }

    [Test]
    public void QuestSign_UsesAuthoritativeTwoQuestAdventureSnapshotsInCatalogOrder()
    {
        var intro = new ClientQuestView
        {
            QuestId = "q_trail_preparation", RequesterNodeId = AdventureWorldLayout.RequesterNodeId,
            Status = ClientQuestStatus.Claimed, NextObjective = string.Empty,
        };
        var guardian = new ClientQuestView
        {
            QuestId = "q_trail_guardian", RequesterNodeId = AdventureWorldLayout.RequesterNodeId,
            Status = ClientQuestStatus.Active, NextObjective = "Trail Guardian を倒す",
        };
        var snapshot = new List<ClientQuestView> { intro, guardian };
        StringAssert.Contains("進行中", AdventureTrailQuestSignPresenter.BuildLabelText(snapshot, intro.RequesterNodeId));
        StringAssert.Contains("Trail Guardian", AdventureTrailQuestSignPresenter.BuildLabelText(snapshot, intro.RequesterNodeId));

        guardian.Status = ClientQuestStatus.Completed;
        guardian.NextObjective = "依頼人へ報告する";
        StringAssert.Contains("報告できます", AdventureTrailQuestSignPresenter.BuildLabelText(snapshot, intro.RequesterNodeId));

        guardian.Status = ClientQuestStatus.Claimed;
        guardian.NextObjective = string.Empty;
        string finalLabel = AdventureTrailQuestSignPresenter.BuildLabelText(snapshot, intro.RequesterNodeId);
        StringAssert.Contains("次の依頼を確認", finalLabel);
        Assert.That(finalLabel, Does.Not.Contain("次:"));
    }

    [Test]
    public void AcceptedActionVisuals_HaveDistinctShapesAndVisibleLabels()
    {
        ActionStatusVisual.Style attack = ActionStatusVisual.Describe(CombatActionKind.Attack);
        ActionStatusVisual.Style guard = ActionStatusVisual.Describe(CombatActionKind.Guard);
        ActionStatusVisual.Style heal = ActionStatusVisual.Describe(CombatActionKind.Heal);
        ActionStatusVisual.Style dodge = ActionStatusVisual.Describe(CombatActionKind.Dodge);

        Assert.That(new[] { attack.Label, guard.Label, heal.Label, dodge.Label }, Is.EquivalentTo(new[] { "斬撃", "防御", "回復", "回避" }));
        Assert.That(guard.Primitive, Is.Not.EqualTo(heal.Primitive));
        Assert.That(heal.Primitive, Is.Not.EqualTo(dodge.Primitive));
        Assert.That(PlayerActionAnimationPresenter.ResolveClipName(CombatActionKind.Guard), Is.Empty);
        Assert.That(PlayerActionAnimationPresenter.ResolveClipName(CombatActionKind.Heal), Is.Empty);
        Assert.That(PlayerActionAnimationPresenter.ResolveClipName(CombatActionKind.Dodge), Is.EqualTo("Roll"));
    }

    [Test]
    public void AcceptedGuardPacket_ReachesPresenterAndCreatesTheVisibleActionLabel()
    {
        var entity = new GameObject("AcceptedActionEntity");
        var combatHost = new GameObject("ClientCombatSystem");
        const int entityId = 970001;
        try
        {
            NetworkEntityManager.RegisterEntity(entityId, entity);
            ClientCombatSystem combat = combatHost.AddComponent<ClientCombatSystem>();
            MethodInfo accepted = typeof(ClientCombatSystem).GetMethod(
                "OnCombatActionAccepted", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(accepted, Is.Not.Null);
            accepted.Invoke(combat, new object[]
            {
                new CombatActionAcceptedPacket { EntityId = entityId, ActionKind = (int)CombatActionKind.Guard },
            });
            GameObject visual = GameObject.Find($"ActionStatusVisual_{entity.transform.GetInstanceID()}");
            Assert.That(visual, Is.Not.Null);
            GameObject label = GameObject.Find($"ActionStatusLabel_{entity.transform.GetInstanceID()}");
            Assert.That(label.GetComponent<TextMesh>().text, Is.EqualTo("防御"));
            Assert.That(label.transform.lossyScale.y, Is.EqualTo(1f).Within(0.001f),
                "label は非等方に縮小された primitive 子にしない。");
        }
        finally
        {
            GameObject visual = GameObject.Find($"ActionStatusVisual_{entity.transform.GetInstanceID()}");
            if (visual != null)
                Object.DestroyImmediate(visual);
            NetworkEntityManager.RemoveEntity(entityId, recycle: false);
            Object.DestroyImmediate(combatHost);
            Object.DestroyImmediate(entity);
        }
    }

    [Test]
    public void FixedMarkerVisuals_AreRemovedBeforeTheNextZoneRebuild()
    {
        var markerObject = new GameObject("FixedAdventureMarker");
        var visual = new GameObject("AdventureInteractionMarker");
        try
        {
            markerObject.AddComponent<AdventureTrailNodeMarker>();
            visual.transform.SetParent(markerObject.transform, worldPositionStays: false);

            WorldInteractionPresenter.ClearLegacyFixedAdventureVisuals();

            Assert.That(markerObject.transform.Find("AdventureInteractionMarker"), Is.Null);
        }
        finally
        {
            if (visual != null)
                Object.DestroyImmediate(visual);
            Object.DestroyImmediate(markerObject);
        }
    }

    [Test]
    public void RebuildWorldInteractions_VillageToGrasslandToNormal_ReplacesActiveRuntimeHierarchy()
    {
        GameObject clientObject = new("AdventureRebuildClient");
        GameObject localPlayer = new("AdventureRebuildLocalPlayer");
        AdventureWorldLayout layout = ScriptableObject.CreateInstance<AdventureWorldLayout>();
        var nodeObjects = new List<GameObject>();

        try
        {
            Client client = clientObject.AddComponent<Client>();
            InitializeClientNetwork(client);
            WorldInteractionPresenter presenter = clientObject.GetComponent<WorldInteractionPresenter>()
                ?? clientObject.AddComponent<WorldInteractionPresenter>();
            // Awake を経由しない fixture でも、runtime と同じ Client binding から分岐させる。
            SetField(presenter, "_client", client);
            ConfigureLayout(layout);
            foreach (AdventureWorldLayout.NodeDefinition definition in layout.Nodes)
            {
                var nodeObject = new GameObject(definition.NodeId);
                nodeObject.transform.position = definition.WorldPosition;
                nodeObject.AddComponent<AdventureTrailNodeMarker>().ConfigureForEditor(
                    layout, definition.NodeId, Array.Empty<string>());
                nodeObjects.Add(nodeObject);
            }

            SetField(presenter, "_localPlayer", localPlayer);
            SetAdventureBinding(client, AdventureWorldLayout.VillageZoneIntId, "village-instance", 1);
            Invoke(presenter, "RebuildWorldInteractions");
            CollectionAssert.AreEquivalent(
                new[] { "AdventureInteractionMarker", "AdventureInteractionMarker" },
                ActiveRuntimeChildNames(presenter));

            SetAdventureBinding(client, AdventureWorldLayout.GrasslandZoneIntId, "grassland-instance", 2);
            Invoke(presenter, "RebuildWorldInteractions");
            CollectionAssert.AreEquivalent(
                new[] { "AdventureInteractionMarker", "AdventureInteractionMarker" },
                ActiveRuntimeChildNames(presenter));
            CollectionAssert.AreEquivalent(
                new[] { AdventureWorldLayout.IronOreNodeId, AdventureWorldLayout.FiberNodeId },
                ActiveRuntimeMarkerTargets(presenter));

            Invoke(client, "OnAdventureOperationPermit", new AdventureOperationPermitPacket { IsAdventureMode = false });
            Invoke(presenter, "RebuildWorldInteractions");
            CollectionAssert.AreEquivalent(
                new[]
                {
                    "WorldShopNpc", "WorldCraftingStation", "WorldGatherWood", "WorldGatherIronOre",
                    "WorldGatherHerb", "WorldGatherFiber", "WorldGatherCrystal",
                },
                ActiveRuntimeChildNames(presenter));
        }
        finally
        {
            HudInputGate.ResetForTests();
            foreach (GameObject nodeObject in nodeObjects)
                Object.DestroyImmediate(nodeObject);
            Object.DestroyImmediate(layout);
            Object.DestroyImmediate(localPlayer);
            Object.DestroyImmediate(clientObject);
        }
    }

    [Test]
    public void JapaneseWorldLabels_UseTheSharedHudFontResolver()
    {
        Assert.That(AdventureTrailQuestSignPresenter.ResolveLabelFont(), Is.SameAs(HudFont.Resolve()));
        Assert.That(ActionStatusVisual.ResolveLabelFont(), Is.SameAs(HudFont.Resolve()));
    }

    [Test]
    public void MarkerColorOverride_DoesNotCloneTheSharedMaterialAcrossRebuilds()
    {
        GameObject marker = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        try
        {
            Renderer renderer = marker.GetComponent<Renderer>();
            Material shared = renderer.sharedMaterial;
            WorldInteractionPresenter.ApplyMarkerColor(renderer, Color.cyan, emission: true);
            WorldInteractionPresenter.ApplyMarkerColor(renderer, Color.magenta, emission: true);

            Assert.That(renderer.sharedMaterial, Is.SameAs(shared));
            var properties = new MaterialPropertyBlock();
            renderer.GetPropertyBlock(properties);
            Assert.That(properties.GetColor("_Color"), Is.EqualTo(Color.magenta));
        }
        finally
        {
            Object.DestroyImmediate(marker);
        }
    }

    private static void ConnectCapturePeer(Client client, CaptureGateway gateway)
    {
        // 本番の StartSession と同じく、接続前に progress attempt を開いておく。
        // PeerConnected は attempt の無い peer を即切断するため、これが無いと serverPeer が確定しない。
        MethodInfo begin = typeof(Client).GetMethod("BeginProgressAttempt", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(begin, Is.Not.Null, "Client.BeginProgressAttempt が見つかりません。");
        begin.Invoke(client, new object[] { "test-user", "test-token", new System.Threading.Tasks.TaskCompletionSource<string>() });
        client.NetManager.Connect("127.0.0.1", gateway.Port,
            NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
        Assert.That(PumpUntil(client, gateway, () => client.IsConnected), Is.True,
            "test client did not connect to its local capture peer.");
    }

    private static void InitializeClientNetwork(Client client)
    {
        MethodInfo awake = typeof(Client).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(awake, Is.Not.Null, "Client.Awake が見つかりません。");
        awake.Invoke(client, null);
        Assert.That(client.NetManager, Is.Not.Null, "Client.Awake は NetManager を初期化しなければなりません。");
    }

    private static void SetAdventureBinding(Client client, int zoneId, string zoneInstanceId, int transferGeneration)
    {
        SetAutoProperty(client, "SessionId", "test-session");
        client.SetCurrentZone(zoneId);
        Invoke(client, "OnAdventureOperationPermit", new AdventureOperationPermitPacket
        {
            IsAdventureMode = true,
            AdventureOperationPermit = "test-permit",
            AdventurePermitEpoch = 1,
            SessionId = "test-session",
            ZoneId = zoneId,
            ZoneInstanceId = zoneInstanceId,
            TransferGeneration = transferGeneration,
            ExpiresAtUnixMilliseconds = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds(),
        });
    }

    private static bool PumpUntil(Client client, CaptureGateway gateway, Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            gateway.Poll();
            client.NetManager.PollEvents();
            if (condition())
                return true;
            Thread.Sleep(5);
        }

        gateway.Poll();
        client.NetManager.PollEvents();
        return condition();
    }

    private static void ConfigureLayout(AdventureWorldLayout layout)
    {
        var village = new AdventureWorldLayout.ZoneDefinition();
        SetField(village, "zoneName", AdventureWorldLayout.VillageZoneName);
        SetField(village, "zoneIntId", AdventureWorldLayout.VillageZoneIntId);
        SetField(village, "bounds", new Bounds(Vector3.zero, new Vector3(40f, 10f, 40f)));
        SetField(village, "respawnAnchor", Vector3.zero);
        var grassland = new AdventureWorldLayout.ZoneDefinition();
        SetField(grassland, "zoneName", AdventureWorldLayout.GrasslandZoneName);
        SetField(grassland, "zoneIntId", AdventureWorldLayout.GrasslandZoneIntId);
        SetField(grassland, "bounds", new Bounds(new Vector3(100f, 0f, 0f), new Vector3(40f, 10f, 40f)));
        SetField(grassland, "respawnAnchor", new Vector3(100f, 0f, 0f));
        SetField(layout, "zones", new List<AdventureWorldLayout.ZoneDefinition> { village, grassland });
        SetField(layout, "nodes", new List<AdventureWorldLayout.NodeDefinition>
        {
            CreateNode(AdventureWorldLayout.RequesterNodeId, AdventureInteractionKind.QuestRequester,
                AdventureWorldLayout.VillageZoneName, new Vector3(-5f, 0f, 0f), AdventureWorldLayout.RequesterContentId),
            CreateNode(AdventureWorldLayout.CraftingStationNodeId, AdventureInteractionKind.CraftingStation,
                AdventureWorldLayout.VillageZoneName, new Vector3(5f, 0f, 0f), AdventureWorldLayout.CraftingStationContentId),
            CreateNode(AdventureWorldLayout.IronOreNodeId, AdventureInteractionKind.GatheringPoint,
                AdventureWorldLayout.GrasslandZoneName, new Vector3(95f, 0f, 0f), AdventureWorldLayout.IronOreContentId),
            CreateNode(AdventureWorldLayout.FiberNodeId, AdventureInteractionKind.GatheringPoint,
                AdventureWorldLayout.GrasslandZoneName, new Vector3(105f, 0f, 0f), AdventureWorldLayout.FiberContentId),
        });
    }

    private static AdventureWorldLayout.NodeDefinition CreateNode(string id, AdventureInteractionKind kind,
        string zoneName, Vector3 position, string contentId)
    {
        var node = new AdventureWorldLayout.NodeDefinition();
        SetField(node, "nodeId", id);
        SetField(node, "interactionKind", kind);
        SetField(node, "zoneName", zoneName);
        SetField(node, "worldPosition", position);
        SetField(node, "radius", 2f);
        SetField(node, "contentId", contentId);
        return node;
    }

    private static string[] ActiveRuntimeChildNames(WorldInteractionPresenter presenter)
    {
        Transform root = (Transform)GetField(presenter, "_runtimeRoot").GetValue(presenter);
        var names = new List<string>();
        for (int index = 0; index < root.childCount; index++)
        {
            Transform child = root.GetChild(index);
            if (child.gameObject.activeSelf)
                names.Add(child.name);
        }
        return names.ToArray();
    }

    private static string[] ActiveRuntimeMarkerTargets(WorldInteractionPresenter presenter)
    {
        Transform root = (Transform)GetField(presenter, "_runtimeRoot").GetValue(presenter);
        var names = new List<string>();
        for (int index = 0; index < root.childCount; index++)
        {
            Transform child = root.GetChild(index);
            if (child.gameObject.activeSelf && child.name == "AdventureInteractionMarker")
            {
                AdventureTrailNodeMarker nearest = FindNearestMarker(child.position);
                names.Add(nearest.NodeId);
            }
        }
        return names.ToArray();
    }

    private static AdventureTrailNodeMarker FindNearestMarker(Vector3 position)
    {
        AdventureTrailNodeMarker[] markers = Object.FindObjectsByType<AdventureTrailNodeMarker>(
            FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        AdventureTrailNodeMarker nearest = null;
        float nearestDistance = float.MaxValue;
        foreach (AdventureTrailNodeMarker marker in markers)
        {
            float distance = (marker.transform.position - position).sqrMagnitude;
            if (distance < nearestDistance)
            {
                nearest = marker;
                nearestDistance = distance;
            }
        }
        return nearest;
    }

    private static void Invoke(object target, string methodName, object argument = null)
    {
        MethodInfo method = target.GetType().GetMethod(methodName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null, $"{target.GetType().Name}.{methodName} が見つかりません。");
        method.Invoke(target, argument == null ? null : new[] { argument });
    }

    private static FieldInfo GetField(object target, string fieldName)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null, $"{target.GetType().Name}.{fieldName} が見つかりません。");
        return field;
    }

    private static void SetField<T>(object target, string fieldName, T value)
        => GetField(target, fieldName).SetValue(target, value);

    private static void SetAutoProperty<T>(object target, string propertyName, T value)
    {
        FieldInfo backingField = target.GetType().GetField($"<{propertyName}>k__BackingField",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(backingField, Is.Not.Null, $"{target.GetType().Name}.{propertyName} の backing field が見つかりません。");
        backingField.SetValue(target, value);
    }

    private sealed class CaptureGateway : IDisposable
    {
        private readonly EventBasedNetListener _listener = new();
        private readonly NetManager _net;
        private readonly NetPacketProcessor _processor = new();

        public CaptureGateway()
        {
            _net = new NetManager(_listener) { ChannelsCount = NetworkManagerBase.ChannelCount };
            using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                Port = ((IPEndPoint)reservation.Client.LocalEndPoint).Port;
            Assert.That(_net.Start(Port), Is.True);
            _listener.ConnectionRequestEvent += request => request.AcceptIfKey(
                NetworkEndpointConfig.ResolveConnectionKey(NetworkEndpointConfig.DevConnectionKey));
            _processor.SubscribeReusable<SessionHelloPacket>(_ => { });
            _processor.SubscribeReusable<SessionHello2Packet>(_ => { });
            _processor.SubscribeReusable<AdventureInteractionRequestPacket>(packet => AdventureInteraction = packet);
            _processor.SubscribeReusable<EquipmentEquipRequestPacket>(packet => EquipRequest = packet);
            _processor.SubscribeReusable<CraftRequestPacket>(_ => CraftRequestCount++);
            _listener.NetworkReceiveEvent += (peer, reader, channel, _) =>
            {
                try
                {
                    if (channel == NetworkManagerBase.ControlChannel)
                        _processor.ReadAllPackets(reader, peer);
                }
                finally
                {
                    reader.Recycle();
                }
            };
        }

        public int Port { get; }
        public AdventureInteractionRequestPacket AdventureInteraction { get; private set; }
        public EquipmentEquipRequestPacket EquipRequest { get; private set; }
        public int CraftRequestCount { get; private set; }

        public void Poll() => _net.PollEvents();
        public void Dispose() => _net.Stop();
    }
}
