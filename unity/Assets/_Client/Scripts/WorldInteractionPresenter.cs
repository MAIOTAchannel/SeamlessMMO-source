using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.StarterTown;
using Seamless.Gameplay;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// 配置済みの町サービス・採取点と、未配置時の代替ノードに対するクライアント側近接操作。
/// 既存のメニューと通信経路へ接続し、シーンアセットやネットワークエンティティは変更しない。
/// </summary>
public sealed class WorldInteractionPresenter : MonoBehaviour, INetworkPacketHandler
{
    // スポーン直後から案内を出せるよう、最も近い台座は約 2.4m に置く。
    private const float InteractDistance = 4f;
    private const float FeedbackDuration = 2.5f;
    private const float GatherResponseTimeoutSec = 8f;
    private const float ServiceEntryTimeoutSec = 5f;
    private const string StarterTownScenePath = "Assets/_Client/Scenes/StarterTown/StarterTown.unity";
    private const float GroundRayStartHeight = 64f;
    private const float GroundRayDistance = 160f;

    private enum InteractionKind { Shop, Crafting, Gather, Quest, Guild }

    public readonly struct CalloutGeometry
    {
        public Vector2 Anchor { get; }
        public Vector2 Elbow { get; }
        public Vector2 End { get; }
        public Vector2 Label { get; }
        public bool PointsRight { get; }

        public CalloutGeometry(Vector2 anchor, Vector2 elbow, Vector2 end, Vector2 label, bool pointsRight)
        {
            Anchor = anchor;
            Elbow = elbow;
            End = end;
            Label = label;
            PointsRight = pointsRight;
        }
    }

    private readonly struct Definition
    {
        public readonly string ObjectName;
        public readonly InteractionKind Kind;
        public readonly string Label;
        public readonly string GatherNodeId;
        public readonly Vector3 Offset;
        public readonly PrimitiveType Primitive;
        public readonly Vector3 Scale;
        public readonly Color Color;

        public Definition(string objectName, InteractionKind kind, string label, string gatherNodeId,
            Vector3 offset, PrimitiveType primitive, Vector3 scale, Color color)
        {
            ObjectName = objectName;
            Kind = kind;
            Label = label;
            GatherNodeId = gatherNodeId;
            Offset = offset;
            Primitive = primitive;
            Scale = scale;
            Color = color;
        }
    }

    private sealed class Interactable
    {
        public Transform Transform;
        public InteractionKind Kind;
        public string Label;
        public string GatherNodeId;
        public string MaterialId;
        public string NodeId;
        public bool IsFixedAdventureNode;
        public TownServicePoint ServicePoint;
        public string ServicePointId;
    }

    private static readonly Definition[] Definitions =
    {
        new("WorldShopNpc", InteractionKind.Shop, "ショップ", string.Empty,
            new Vector3(0f, 0f, 2.4f), PrimitiveType.Capsule, new Vector3(1f, 2f, 1f), new Color(0.95f, 0.68f, 0.25f)),
        new("WorldCraftingStation", InteractionKind.Crafting, "合成", string.Empty,
            new Vector3(-2.4f, 0f, 0f), PrimitiveType.Cube, new Vector3(2.0f, 1.1f, 1.3f), new Color(0.48f, 0.30f, 0.16f)),
        new("WorldGatherWood", InteractionKind.Gather, "木材", "forest-tree",
            new Vector3(2.4f, 0f, 0f), PrimitiveType.Cylinder, new Vector3(1.1f, 1.7f, 1.1f), new Color(0.32f, 0.55f, 0.22f)),
        new("WorldGatherIronOre", InteractionKind.Gather, "鉄鉱石", "iron-vein",
            new Vector3(0f, 0f, -2.4f), PrimitiveType.Sphere, new Vector3(1.35f, 1.1f, 1.35f), new Color(0.40f, 0.44f, 0.49f)),
        new("WorldGatherHerb", InteractionKind.Gather, "薬草", "herb-patch",
            new Vector3(-2.4f, 0f, 2.4f), PrimitiveType.Cylinder, new Vector3(0.6f, 0.75f, 0.6f), new Color(0.28f, 0.78f, 0.36f)),
        new("WorldGatherFiber", InteractionKind.Gather, "繊維", "fiber-bush",
            new Vector3(2.4f, 0f, 2.4f), PrimitiveType.Capsule, new Vector3(0.55f, 0.95f, 0.55f), new Color(0.82f, 0.76f, 0.42f)),
        new("WorldGatherCrystal", InteractionKind.Gather, "結晶", "crystal-vein",
            new Vector3(-2.4f, 0f, -2.4f), PrimitiveType.Cube, new Vector3(1f, 1.6f, 1f), new Color(0.36f, 0.76f, 0.96f)),
    };

    private readonly List<Interactable> _interactables = new();
    private readonly List<TownServicePoint> _townServicePoints = new();
    private Interactable _pendingServiceEntry;
    private string _pendingServiceRequestId;
    private float _pendingServiceDeadline;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    public event Action<string, bool> DevelopmentServiceEntryCompleted;
#endif
#if DEVELOPMENT_BUILD
    public event Action<string, bool, string> DevelopmentServiceProbeCompleted;
    private string _developmentProbePointId;
    private string _developmentProbeRequestId;
    private float _developmentProbeDeadline;
#endif
    private Client _client;
    private ClientInventorySystem _inventory;
    private GameObject _localPlayer;
    private Transform _runtimeRoot;
    private InteractionKind _openModalKind;
    private bool _modalOpen;
    private bool _gathering;
    private float _gatherTimeoutAt;
    private string _feedback = string.Empty;
    private float _feedbackUntil;
    private Transform _feedbackTarget;
    private bool _lastAdventureMode;
    private int _lastAdventureZoneId = int.MinValue;
    private bool _adventureResultSubscribed;
    private PendingGatherParticle _pendingGatherParticle;
    private bool _suppressUnfencedGatherParticles;
    private bool _serviceRegistrySubscribed;
    private bool _servicesDirty = true;

    private sealed class PendingGatherParticle
    {
        public Transform Target;
        public GameplayParticleKind Kind;
        public int TransferGeneration;
        public int SceneHandle;
        public string ExpectedMaterialId;
        public long AdventureOperationSequence;
        public long CommandEpoch;
        public long RequestedSequence;
        public bool SuppressEmission;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        // Client の Awake より先に実行される構成でも、実証モードへ旧 progress UI を足さない。
        if (TradeProofMode.IsEnabled())
            return;

        Client client = FindFirstObjectByType<Client>();
        if (client != null && !client.TradeProofEnabled && client.GetComponent<WorldInteractionPresenter>() == null)
            client.gameObject.AddComponent<WorldInteractionPresenter>();
    }

    private void Awake()
    {
        SubscribeServiceRegistry();
        _client = GetComponent<Client>() ?? FindFirstObjectByType<Client>();
        _client?.AddPacketHandler(this);
        SubscribeAdventureResults();
        ResolveInventory();
    }

    private void OnDestroy()
    {
        _pendingServiceEntry = null;
        _pendingServiceRequestId = null;
        UnsubscribeServiceRegistry();
        if (_client != null && _adventureResultSubscribed)
            _client.AdventureOperationCompleted -= OnAdventureOperationCompleted;
        if (_inventory != null)
        {
            _inventory.InventoryChanged -= RedrawOpenModal;
            _inventory.GatherCompleted -= OnGatherCompleted;
        }

        EndGathering();
        if (_modalOpen)
            HudInputGate.IsModalOpen = false;
    }

    private void OnEnable() => SubscribeServiceRegistry();

    private void OnDisable() => UnsubscribeServiceRegistry();

    private void Update()
    {
#if DEVELOPMENT_BUILD
        if (_developmentProbeRequestId != null && Time.unscaledTime >= _developmentProbeDeadline)
        {
            string pointId = _developmentProbePointId;
            _developmentProbeRequestId = null;
            _developmentProbePointId = null;
            DevelopmentServiceProbeCompleted?.Invoke(pointId, false, "Timeout");
        }
#endif
        if (_pendingServiceEntry != null && Time.unscaledTime >= _pendingServiceDeadline)
        {
            _pendingServiceEntry = null;
            _pendingServiceRequestId = null;
            ShowFeedback("サービス地点の確認がタイムアウトしました。");
        }
        ResolveInventory();
        ResolveLocalPlayer();
        bool adventureMode = _client != null && _client.IsAdventureOperationMode;
        int adventureZoneId = _client != null ? _client.CurrentZoneId : int.MinValue;
        if (_servicesDirty && _localPlayer != null && !adventureMode && !_gathering)
            RebuildWorldInteractions();
        if (!_gathering && _localPlayer != null && (adventureMode != _lastAdventureMode ||
            (adventureMode && adventureZoneId != _lastAdventureZoneId)))
        {
            _lastAdventureMode = adventureMode;
            _lastAdventureZoneId = adventureZoneId;
            RebuildWorldInteractions();
        }
        Keyboard keyboard = Keyboard.current;

        if (_gathering)
        {
            if (!IsPendingGatherCurrent())
                ClearPendingGatherParticle();
            if (Time.unscaledTime >= _gatherTimeoutAt)
            {
                // legacy 結果だけは要求番号を持たず、同じ素材の遅延結果を区別できない。
                if (_pendingGatherParticle != null && _pendingGatherParticle.RequestedSequence == 0 &&
                    _pendingGatherParticle.AdventureOperationSequence == 0)
                    _suppressUnfencedGatherParticles = true;
                EndGathering();
                ShowFeedback("採取の応答がありません。もう一度お試しください。");
            }
            else
            {
                SetCalloutVisible(false);
                return;
            }
        }

        if (_modalOpen)
        {
            SetCalloutVisible(false);
            if (keyboard != null && keyboard.escapeKey.wasPressedThisFrame)
                CloseModal();
            return;
        }

        if (HudInputGate.IsModalOpen)
        {
            SetCalloutVisible(false);
            return;
        }

        Interactable nearest = FindNearestInteractable();
        UpdatePrompt(nearest);
        if (nearest == null || keyboard == null || HudInputGate.IsComposingText)
            return;

        Key interactKey = GetInteractKey();
        if (interactKey != Key.None && keyboard[interactKey].wasPressedThisFrame)
            Interact(nearest);
    }

    private void ResolveLocalPlayer()
    {
        _client ??= GetComponent<Client>() ?? FindFirstObjectByType<Client>();
        _client?.AddPacketHandler(this);
        SubscribeAdventureResults();
        GameObject resolved = ResolveLocalPlayerObject();
        if (resolved == null || resolved == _localPlayer)
            return;

        _localPlayer = resolved;
        RebuildWorldInteractions();
    }

    private void SubscribeServiceRegistry()
    {
        if (_serviceRegistrySubscribed)
            return;

        TownServicePoint.RegistryChanged += OnTownServiceRegistryChanged;
        _serviceRegistrySubscribed = true;
        _servicesDirty = true;
    }

    private void UnsubscribeServiceRegistry()
    {
        if (!_serviceRegistrySubscribed)
            return;

        TownServicePoint.RegistryChanged -= OnTownServiceRegistryChanged;
        _serviceRegistrySubscribed = false;
    }

    private void OnTownServiceRegistryChanged() => _servicesDirty = true;

    // Bootstrap 順で Client が後から生成されても、Adventure operation の完了で入力 gate を
    // 必ず解除できるよう一度だけ購読する。
    private void SubscribeAdventureResults()
    {
        if (_client == null || _adventureResultSubscribed)
            return;

        _client.AdventureOperationCompleted += OnAdventureOperationCompleted;
        _adventureResultSubscribed = true;
    }

    private void RebuildWorldInteractions()
    {
        ClearPendingGatherParticle();
        _suppressUnfencedGatherParticles = false;
        _lastAdventureMode = _client != null && _client.IsAdventureOperationMode;
        _lastAdventureZoneId = _client != null ? _client.CurrentZoneId : int.MinValue;
        _servicesDirty = false;
        _interactables.Clear();
        ClearLegacyFixedAdventureVisuals();
        if (_runtimeRoot != null)
        {
            for (int index = _runtimeRoot.childCount - 1; index >= 0; index--)
            {
                GameObject child = _runtimeRoot.GetChild(index).gameObject;
                child.SetActive(false);
                DestroyRuntimeObject(child);
            }
        }
        else
        {
            _runtimeRoot = new GameObject("WorldInteractionRuntimeRoot").transform;
            _runtimeRoot.SetParent(transform, false);
        }

        // Adventure Zone は scene 固有の固定 Node だけを表示・操作する。ここで古い
        // spawn-relative primitive を残すと、client が作った見せかけの採取点を正規入口と
        // 誤認させるため、通常モードとは明示的に分岐する。
        if (_client != null && _client.IsAdventureOperationMode)
        {
            BuildFixedAdventureInteractions();
            return;
        }

        _runtimeRoot.position = _localPlayer.transform.position;
        TownServicePoint.GetActivePoints(_townServicePoints);
        bool hasShopService = false;
        bool hasCraftingService = false;
        foreach (TownServicePoint servicePoint in _townServicePoints)
        {
            if (servicePoint == null)
                continue;

            RegisterTownServicePoint(servicePoint);
            hasShopService |= servicePoint.ServiceKind == TownServiceKind.Shop;
            hasCraftingService |= servicePoint.ServiceKind == TownServiceKind.Crafting;
        }

        Transform[] sceneTransforms = FindObjectsByType<Transform>(
            FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        foreach (Definition definition in Definitions)
        {
            // 配置済みサービス点がある種類は、旧来の spawn-relative な代替 primitive を作らない。
            if ((definition.Kind == InteractionKind.Shop && hasShopService) ||
                (definition.Kind == InteractionKind.Crafting && hasCraftingService))
                continue;

            if (definition.Kind == InteractionKind.Gather)
            {
                bool foundPlacedNode = false;
                foreach (Transform candidate in sceneTransforms)
                {
                    if (candidate.name != definition.ObjectName || candidate.IsChildOf(_runtimeRoot))
                        continue;

                    if (IsStarterTownGameplayPoint(candidate))
                    {
                        if (TryResolveGatherPoint(candidate, out StarterTownGameplayCatalog.Point point))
                            RegisterWorldInteraction(candidate, definition, point.Id);
                    }
                    else
                        RegisterWorldInteraction(candidate, definition);
                    foundPlacedNode = true;
                }

                // 同じ種類の配置済み採取点をすべて登録し、仮のスポーン周辺ノードは追加しない。
                if (foundPlacedNode || IsStarterTownGameplayScene())
                    continue;
            }

            GameObject existing = GameObject.Find(definition.ObjectName);
            GameObject node;
            if (existing != null && !existing.transform.IsChildOf(_runtimeRoot))
            {
                node = existing;
            }
            else
            {
                node = GameObject.CreatePrimitive(definition.Primitive);
                node.name = definition.ObjectName;
                node.transform.SetParent(_runtimeRoot, false);
                node.transform.position = GroundPosition(_runtimeRoot.position + definition.Offset) +
                    Vector3.up * VisualHeightOffset(definition.Primitive, definition.Scale);
                node.transform.localScale = definition.Scale;
                if (node.TryGetComponent(out Collider collider))
                    collider.isTrigger = true;
                if (node.TryGetComponent(out Renderer renderer))
                    ApplyMarkerColor(renderer, definition.Color, emission: false);
            }

            RegisterWorldInteraction(node.transform, definition);
        }
    }

    private void RegisterWorldInteraction(Transform node, Definition definition, string gatherNodeId = null)
    {
        _interactables.Add(new Interactable
        {
            Transform = node,
            Kind = definition.Kind,
            Label = definition.Label,
            GatherNodeId = gatherNodeId ?? definition.GatherNodeId,
        });
        CreateGlowBase(node, definition);
    }

    private void RegisterTownServicePoint(TownServicePoint servicePoint)
    {
        if (servicePoint == null || !servicePoint.isActiveAndEnabled || !servicePoint.gameObject.activeInHierarchy)
            return;

        string servicePointId = null;
        if (IsStarterTownGameplayPoint(servicePoint.transform))
        {
            if (!TryResolveServicePoint(servicePoint, out StarterTownGameplayCatalog.Point point))
                return;
            servicePointId = point.Id;
        }

        InteractionKind kind = servicePoint.ServiceKind switch
        {
            TownServiceKind.Quest => InteractionKind.Quest,
            TownServiceKind.Guild => InteractionKind.Guild,
            TownServiceKind.Shop => InteractionKind.Shop,
            TownServiceKind.Crafting => InteractionKind.Crafting,
            _ => InteractionKind.Quest,
        };
        _interactables.Add(new Interactable
        {
            Transform = servicePoint.transform,
            Kind = kind,
            Label = servicePoint.JapaneseLabel,
            ServicePoint = servicePoint,
            ServicePointId = servicePointId,
        });
    }

    private bool IsStarterTownGameplayScene() => StarterTownGameplayCatalog.IsEnabled() &&
        _client != null && string.Equals(_client.gameObject.scene.path, StarterTownScenePath, StringComparison.Ordinal);

    private static bool IsStarterTownGameplayPoint(Transform transform) =>
        StarterTownGameplayCatalog.IsEnabled() && transform != null &&
        string.Equals(transform.gameObject.scene.path, StarterTownScenePath, StringComparison.Ordinal);

    private static bool TryResolveGatherPoint(Transform transform, out StarterTownGameplayCatalog.Point point)
    {
        string path = HierarchyPath(transform);
        foreach (StarterTownGameplayCatalog.Point candidate in StarterTownGameplayCatalog.GatherPoints)
            if (string.Equals(candidate.HierarchyPath, path, StringComparison.Ordinal) &&
                Vector3.Distance(transform.position, CatalogPosition(candidate)) <= 0.05f)
            { point = candidate; return true; }
        point = default;
        return false;
    }

    private static bool TryResolveServicePoint(TownServicePoint service, out StarterTownGameplayCatalog.Point point)
    {
        string path = HierarchyPath(service.transform);
        foreach (StarterTownGameplayCatalog.Point candidate in StarterTownGameplayCatalog.ServicePoints)
            if (string.Equals(candidate.HierarchyPath, path, StringComparison.Ordinal) &&
                string.Equals(candidate.Kind, service.ServiceKind.ToString(), StringComparison.Ordinal) &&
                Vector3.Distance(service.transform.position, CatalogPosition(candidate)) <= 0.05f)
            { point = candidate; return true; }
        point = default;
        return false;
    }

    private static Vector3 CatalogPosition(StarterTownGameplayCatalog.Point point) =>
        new((float)point.X, (float)point.Y, (float)point.Z);

    private static string HierarchyPath(Transform transform)
    {
        var names = new List<string>();
        for (Transform current = transform; current != null; current = current.parent)
            names.Add(current.name);
        names.Reverse();
        return string.Join("/", names);
    }

    /// <summary>
    /// AdventureWorldLayout を参照する scene 配置済み marker からだけ操作候補を作る。
    /// ここで生成するのは発光リングという表示補助だけで、NodeId/座標/操作可否は marker と
    /// Zone が保持する正本から変えない。
    /// </summary>
    private void BuildFixedAdventureInteractions()
    {
        AdventureTrailNodeMarker[] markers = FindObjectsByType<AdventureTrailNodeMarker>(
            FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        foreach (AdventureTrailNodeMarker marker in markers)
        {
            if (marker == null || marker.Layout == null ||
                !marker.Layout.TryGetNode(marker.NodeId, out AdventureWorldLayout.NodeDefinition node) ||
                !marker.Layout.TryGetZone(node.ZoneName, out AdventureWorldLayout.ZoneDefinition zone) ||
                (_client != null && zone.ZoneIntId != _client.CurrentZoneId))
                continue;

            if (!TryMapFixedNode(node, out InteractionKind kind, out string label, out Color color))
                continue;

            _interactables.Add(new Interactable
            {
                Transform = marker.transform,
                Kind = kind,
                Label = label,
                MaterialId = node.ContentId,
                NodeId = node.NodeId,
                IsFixedAdventureNode = true,
            });
            CreateFixedGlowBase(marker.transform, _runtimeRoot, color);
        }
    }

    private static bool TryMapFixedNode(AdventureWorldLayout.NodeDefinition node, out InteractionKind kind,
        out string label, out Color color)
    {
        switch (node.InteractionKind)
        {
            case AdventureInteractionKind.QuestRequester:
                kind = InteractionKind.Shop;
                label = "依頼人";
                color = new Color(0.95f, 0.72f, 0.28f);
                return true;
            case AdventureInteractionKind.CraftingStation:
                kind = InteractionKind.Crafting;
                label = "仕立て台";
                color = new Color(0.44f, 0.76f, 0.96f);
                return true;
            case AdventureInteractionKind.GatheringPoint:
                kind = InteractionKind.Gather;
                label = node.ContentId == AdventureWorldLayout.IronOreContentId ? "鉄鉱石" : "繊維";
                color = new Color(0.42f, 0.84f, 0.48f);
                return true;
            default:
                kind = default;
                label = string.Empty;
                color = Color.clear;
                return false;
        }
    }

    /// <summary>
    /// 通常接続のローカル entity と、ネットワーク登録されないオフラインデバッグ player の両方を
    /// 対象にする。オンライン接続中に他人を拾わないよう、後者は未接続時だけ探索する。
    /// </summary>
    private GameObject ResolveLocalPlayerObject()
    {
        if (_client != null)
        {
            if (_client.HasLocalEntity)
            {
                GameObject networkEntity = NetworkEntityManager.GetEntity(_client.LocalEntityId);
                if (networkEntity != null)
                    return networkEntity;
            }

            if (_client.HasLocalEntity || !string.IsNullOrEmpty(_client.SessionId))
                return null;
        }

        MonoBehaviour[] behaviours = FindObjectsByType<MonoBehaviour>(
            FindObjectsInactive.Exclude,
            FindObjectsSortMode.None);
        for (int index = 0; index < behaviours.Length; index++)
        {
            MonoBehaviour behaviour = behaviours[index];
            if (behaviour == null || behaviour.gameObject.name != "Offline Debug Player")
                continue;

            string typeName = behaviour.GetType().Name;
            if (typeName == "OfflineDebugPlayerController" || typeName == "ProceduralLocomotionAnimator")
                return behaviour.gameObject;
        }

        return null;
    }

    /// <summary>地面に発光色の台座だけを置き、ワールド空間の文字表示は行わない。</summary>
    private static void CreateGlowBase(Transform target, Definition definition)
    {
        Transform previous = target.Find("InteractionMarker");
        if (previous != null)
            DestroyRuntimeObject(previous.gameObject);

        var marker = new GameObject("InteractionMarker").transform;
        marker.SetParent(target, worldPositionStays: false);

        GameObject baseRing = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        baseRing.name = "GlowBase";
        baseRing.transform.SetParent(marker, false);
        baseRing.transform.localPosition = new Vector3(0f, -VisualHeightOffset(definition.Primitive, definition.Scale) + 0.06f, 0f);
        baseRing.transform.localScale = new Vector3(1.55f, 0.06f, 1.55f);
        if (baseRing.TryGetComponent(out Collider baseCollider))
            DestroyRuntimeObject(baseCollider);
        if (baseRing.TryGetComponent(out Renderer baseRenderer))
            ApplyGlowBaseMaterial(baseRenderer, definition.Color);
    }

    /// <summary>
    /// 旧実装が fixed marker 直下へ残した表示物を除去する。fixed node は scene 正本で、
    /// zone ごとに表示し直す ring は runtime root の所有物でなければならない。
    /// </summary>
    internal static void ClearLegacyFixedAdventureVisuals()
    {
        AdventureTrailNodeMarker[] markers = FindObjectsByType<AdventureTrailNodeMarker>(
            FindObjectsInactive.Include, FindObjectsSortMode.None);
        foreach (AdventureTrailNodeMarker marker in markers)
        {
            if (marker == null)
                continue;
            Transform visual = marker.transform.Find("AdventureInteractionMarker");
            if (visual != null)
                DestroyRuntimeObject(visual.gameObject);
        }
    }

    private static void CreateFixedGlowBase(Transform target, Transform runtimeRoot, Color color)
    {
        if (target == null || runtimeRoot == null)
            return;

        var marker = new GameObject("AdventureInteractionMarker").transform;
        marker.SetParent(runtimeRoot, worldPositionStays: false);
        marker.position = target.position;
        GameObject baseRing = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        baseRing.name = "FixedNodeGlow";
        baseRing.transform.SetParent(marker, false);
        baseRing.transform.localPosition = new Vector3(0f, 0.08f, 0f);
        baseRing.transform.localScale = new Vector3(1.35f, 0.05f, 1.35f);
        if (baseRing.TryGetComponent(out Collider baseCollider))
            DestroyRuntimeObject(baseCollider);
        if (baseRing.TryGetComponent(out Renderer baseRenderer))
            ApplyGlowBaseMaterial(baseRenderer, color);
    }

    /// <summary>
    /// 実行中は Unity の通常の遅延破棄を保ち、EditMode 検証では同フレームに生成物を片付ける。
    /// </summary>
    private static void DestroyRuntimeObject(UnityEngine.Object target)
    {
        if (target == null)
            return;

        if (Application.isPlaying)
            Destroy(target);
        else
            DestroyImmediate(target);
    }

    private static void ApplyGlowBaseMaterial(Renderer renderer, Color color)
    {
        renderer.sharedMaterial = Resources.Load<Material>("InteractionGlowBase");
        ApplyMarkerColor(renderer, color, emission: true);
    }

    /// <summary>runtime marker の色は MaterialPropertyBlock で上書きし、shared material の clone を作らない。</summary>
    internal static void ApplyMarkerColor(Renderer renderer, Color color, bool emission)
    {
        if (renderer == null)
            return;
        var properties = new MaterialPropertyBlock();
        renderer.GetPropertyBlock(properties);
        properties.SetColor("_Color", color);
        properties.SetColor("_BaseColor", color);
        if (emission)
            properties.SetColor("_EmissionColor", color * 0.8f);
        renderer.SetPropertyBlock(properties);
    }

    private Interactable FindNearestInteractable()
    {
        if (_localPlayer == null)
            return null;

        Interactable nearest = null;
        float bestDistanceSqr = InteractDistance * InteractDistance;
        foreach (Interactable candidate in _interactables)
        {
            if (candidate.Transform == null || !candidate.Transform.gameObject.activeInHierarchy ||
                (candidate.ServicePoint != null && !candidate.ServicePoint.isActiveAndEnabled))
                continue;
            float distanceSqr = (candidate.Transform.position - _localPlayer.transform.position).sqrMagnitude;
            if (distanceSqr <= bestDistanceSqr)
            {
                bestDistanceSqr = distanceSqr;
                nearest = candidate;
            }
        }

        return nearest;
    }

    private void Interact(Interactable interaction)
    {
        if (_gathering || interaction == null || _pendingServiceEntry != null)
            return;

        _feedbackTarget = interaction.Transform;

        if (!string.IsNullOrEmpty(interaction.ServicePointId))
        {
            BeginStarterTownServiceEntry(interaction);
            return;
        }

        if (interaction.Kind is InteractionKind.Quest or InteractionKind.Guild)
        {
            OpenTownServiceMenu(interaction.Kind);
            return;
        }

        if (interaction.IsFixedAdventureNode)
        {
            if (interaction.Kind == InteractionKind.Crafting)
            {
                OpenModal(InteractionKind.Crafting);
                return;
            }

            if (!BeginAdventureInteraction(interaction))
                ShowFeedback("この地点は現在操作できません。");
            return;
        }

        switch (interaction.Kind)
        {
            case InteractionKind.Shop:
                OpenModal(InteractionKind.Shop);
                break;
            case InteractionKind.Crafting:
                OpenModal(InteractionKind.Crafting);
                break;
            case InteractionKind.Gather:
                _inventory ??= FindFirstObjectByType<ClientInventorySystem>();
                if (_inventory == null)
                {
                    ShowFeedback("採取機能を準備中です。");
                    return;
                }
                if (!BeginGathering())
                    return;
                ClientProgressPendingCommand previous = _client?.PendingProgressCommand;
                _inventory.RequestGather(interaction.GatherNodeId);
                if (previous == null)
                    CapturePendingGatherParticle(interaction);
                break;
        }
    }

    private void BeginStarterTownServiceEntry(Interactable interaction)
    {
        ClientZoneCoordinateFrame frame = _client?.GetComponent<ClientZoneCoordinateFrame>();
        NetPeer peer = _client?.NetManager?.FirstPeer;
        if (_client == null || frame == null || peer == null ||
            _client.CurrentSessionState != Client.SessionState.Connected ||
            !StarterTownGameplayCatalog.TryGetService(interaction.ServicePointId, out StarterTownGameplayCatalog.Point point) ||
            _client.CurrentZoneId != point.OwnerZoneId ||
            string.IsNullOrEmpty(_client.CurrentZoneBootLifecycleId) || string.IsNullOrEmpty(frame.BindingNonce) ||
            _localPlayer == null ||
            (interaction.Transform.position - _localPlayer.transform.position).sqrMagnitude > InteractDistance * InteractDistance)
        { ShowFeedback("このサービス地点は現在操作できません。"); return; }

        _pendingServiceEntry = interaction;
        _pendingServiceRequestId = Guid.NewGuid().ToString("D");
        _pendingServiceDeadline = Time.unscaledTime + ServiceEntryTimeoutSec;
        _client.SendControlPacket(peer, new StarterTownServiceEnterRequestPacket
        {
            SessionId = _client.SessionId,
            RequestId = _pendingServiceRequestId,
            PointId = interaction.ServicePointId,
            ZoneId = _client.CurrentZoneId,
            BootLifecycleId = _client.CurrentZoneBootLifecycleId,
            BindingNonce = frame.BindingNonce,
        });
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
        => processor.SubscribeReusable<StarterTownServiceEnterResultPacket, NetPeer>(OnStarterTownServiceEnterResult);

#if DEVELOPMENT_BUILD
    /// <summary>Server-side range/owner checks can be exercised without opening a service UI.</summary>
    public bool DevelopmentProbeServiceEntry(string pointId)
    {
        ClientZoneCoordinateFrame frame = _client?.GetComponent<ClientZoneCoordinateFrame>();
        NetPeer peer = _client?.NetManager?.FirstPeer;
        if (_developmentProbeRequestId != null || _pendingServiceEntry != null ||
            _client == null || frame == null || peer == null ||
            _client.CurrentSessionState != Client.SessionState.Connected ||
            string.IsNullOrEmpty(pointId) || string.IsNullOrEmpty(_client.SessionId) ||
            string.IsNullOrEmpty(_client.CurrentZoneBootLifecycleId) || string.IsNullOrEmpty(frame.BindingNonce))
            return false;
        _developmentProbePointId = pointId;
        _developmentProbeRequestId = Guid.NewGuid().ToString("D");
        _developmentProbeDeadline = Time.unscaledTime + ServiceEntryTimeoutSec;
        _client.SendControlPacket(peer, new StarterTownServiceEnterRequestPacket
        {
            SessionId = _client.SessionId, RequestId = _developmentProbeRequestId,
            PointId = pointId, ZoneId = _client.CurrentZoneId,
            BootLifecycleId = _client.CurrentZoneBootLifecycleId,
            BindingNonce = frame.BindingNonce,
        });
        return true;
    }
#endif

    private void OnStarterTownServiceEnterResult(StarterTownServiceEnterResultPacket result, NetPeer peer)
    {
#if DEVELOPMENT_BUILD
        if (result != null && _client != null && peer == _client.NetManager?.FirstPeer &&
            _developmentProbeRequestId != null &&
            string.Equals(result.RequestId, _developmentProbeRequestId, StringComparison.Ordinal) &&
            string.Equals(result.PointId, _developmentProbePointId, StringComparison.Ordinal))
        {
            string pointId = _developmentProbePointId;
            _developmentProbeRequestId = null;
            _developmentProbePointId = null;
            ClientZoneCoordinateFrame probeFrame = _client.GetComponent<ClientZoneCoordinateFrame>();
            bool currentBinding = probeFrame != null &&
                string.Equals(result.SessionId, _client.SessionId, StringComparison.Ordinal) &&
                result.ZoneId == _client.CurrentZoneId &&
                string.Equals(result.BootLifecycleId, _client.CurrentZoneBootLifecycleId, StringComparison.Ordinal) &&
                string.Equals(result.BindingNonce, probeFrame.BindingNonce, StringComparison.Ordinal);
            DevelopmentServiceProbeCompleted?.Invoke(pointId, currentBinding && result.Accepted,
                currentBinding ? result.Reason ?? string.Empty : "InvalidBinding");
            return;
        }
#endif
        Interactable interaction = _pendingServiceEntry;
        string requestId = _pendingServiceRequestId;
        if (interaction == null || result == null || _client == null || peer != _client.NetManager?.FirstPeer ||
            !string.Equals(result.RequestId, requestId, StringComparison.Ordinal) ||
            !string.Equals(result.PointId, interaction.ServicePointId, StringComparison.Ordinal))
            return;

        _pendingServiceEntry = null;
        _pendingServiceRequestId = null;
        ClientZoneCoordinateFrame frame = _client.GetComponent<ClientZoneCoordinateFrame>();
        bool accepted = result.Accepted && frame != null &&
            string.Equals(result.SessionId, _client.SessionId, StringComparison.Ordinal) &&
            result.ZoneId == _client.CurrentZoneId &&
            string.Equals(result.BootLifecycleId, _client.CurrentZoneBootLifecycleId, StringComparison.Ordinal) &&
            string.Equals(result.BindingNonce, frame.BindingNonce, StringComparison.Ordinal) &&
            interaction.Transform != null && interaction.Transform.gameObject.activeInHierarchy &&
            _localPlayer != null &&
            (interaction.Transform.position - _localPlayer.transform.position).sqrMagnitude <= InteractDistance * InteractDistance;
        if (!accepted)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            DevelopmentServiceEntryCompleted?.Invoke(interaction.ServicePointId, false);
#endif
            ShowFeedback("このサービス地点は現在操作できません。");
            return;
        }

        if (interaction.Kind is InteractionKind.Quest or InteractionKind.Guild)
            OpenTownServiceMenu(interaction.Kind);
        else
            OpenModal(interaction.Kind);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        bool opened = interaction.Kind is InteractionKind.Quest or InteractionKind.Guild
            ? _client.GetComponent<FrostMenuShellPresenter>()?.IsOpen == true
            : _modalOpen;
        DevelopmentServiceEntryCompleted?.Invoke(interaction.ServicePointId, opened);
#endif
    }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    /// <summary>Acceptance automation uses the same proximity-gated interaction entry as the player key.</summary>
    public bool TryDevelopmentInteractPlacedPoint(string pointId)
    {
        if (string.IsNullOrEmpty(pointId) || _localPlayer == null || _gathering || _modalOpen || HudInputGate.IsModalOpen)
            return false;
        Interactable interaction = _interactables.Find(candidate =>
            string.Equals(candidate.ServicePointId, pointId, StringComparison.Ordinal) ||
            string.Equals(candidate.GatherNodeId, pointId, StringComparison.Ordinal));
        if (interaction?.Transform == null || !interaction.Transform.gameObject.activeInHierarchy ||
            (interaction.Transform.position - _localPlayer.transform.position).sqrMagnitude > InteractDistance * InteractDistance)
            return false;
        Interact(interaction);
        return true;
    }

    public void DevelopmentCloseServiceMenu()
    {
        if (_modalOpen) CloseModal();
        _client?.GetComponent<FrostMenuShellPresenter>()?.Close(force: true);
    }
#endif

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    /// <summary>
    /// VS-10 の Development/Test 受入ランナーが、実際に scene に置かれた固定 Node を
    /// 既存の WorldInteractionPresenter 経路で操作するための入口です。
    /// 座標・permit・業務状態を偽装または変更せず、通常 UI が使う BeginAdventureInteraction
    /// と同じ入力 gate / Client packet 経路だけを起動します。
    /// </summary>
    public bool TryDevelopmentInteractFixedNode(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId) || _client == null || !_client.IsAdventureOperationMode || _localPlayer == null)
            return false;

        Interactable interaction = _interactables.Find(candidate => candidate.IsFixedAdventureNode &&
            string.Equals(candidate.NodeId, nodeId, System.StringComparison.Ordinal));
        if (interaction?.Transform == null ||
            (interaction.Transform.position - _localPlayer.transform.position).sqrMagnitude > InteractDistance * InteractDistance)
            return false;

        // Crafting の通常 UI は modal 内の recipe row から allowOpenModal=true で同じ入口を呼ぶ。
        // 受入ランナーは row の見た目を偽装せず、既に同期済みの固定 recipe をその入口へ渡す。
        return BeginAdventureInteraction(interaction, interaction.Kind == InteractionKind.Crafting);
    }
#endif

    private bool BeginAdventureInteraction(Interactable interaction, bool allowOpenModal = false)
    {
        if (interaction == null || _client == null || !_client.IsAdventureOperationMode ||
            string.IsNullOrEmpty(interaction.NodeId) || _gathering ||
            IsAdventureInteractionBlockedByModal(_modalOpen, HudInputGate.IsModalOpen, allowOpenModal))
            return false;

        if (!BeginGathering(allowOpenModal))
            return false;

        int interactionKind = interaction.Kind switch
        {
            InteractionKind.Shop => (int)AdventureInteractionKind.QuestRequester,
            InteractionKind.Crafting => (int)AdventureInteractionKind.CraftingStation,
            InteractionKind.Gather => (int)AdventureInteractionKind.GatheringPoint,
            _ => 0,
        };
        if (_client.TrySendAdventureInteraction(interaction.NodeId, interactionKind,
                GetAdventureZoneInstanceId(), GetAdventureTransferGeneration()))
        {
            if (interaction.Kind == InteractionKind.Gather)
                CapturePendingGatherParticle(interaction);
            return true;
        }

        EndGathering();
        return false;
    }

    private string GetAdventureZoneInstanceId()
    {
        // Client が保持する binding と同値だけを AdventureOperationClientState が許可する。
        // ここでは強い型を増やさず、permit state が不一致なら fail-closed にする。
        return _client != null ? _client.AdventureZoneInstanceId : string.Empty;
    }

    private int GetAdventureTransferGeneration()
        => _client != null ? _client.AdventureTransferGeneration : 0;

    /// <summary>
    /// 採取要求の送信から結果受信まで、既存のモーダル入力ゲートでゲームプレイ操作を止める。
    /// この時点でゼロ入力を送っておくことで、要求フレームまで保持されていた移動・ジャンプ・
    /// ダッシュをサーバー側でも直ちに停止する。
    /// </summary>
    private bool BeginGathering(bool allowOpenModal = false)
    {
        if (_gathering || IsAdventureInteractionBlockedByModal(_modalOpen, HudInputGate.IsModalOpen, allowOpenModal))
            return false;

        _gathering = true;
        _gatherTimeoutAt = Time.unscaledTime + GatherResponseTimeoutSec;
        HudInputGate.IsModalOpen = true;
        _client ??= GetComponent<Client>() ?? FindFirstObjectByType<Client>();
        _client?.StopGameplayInputImmediately();
        SetCalloutVisible(false);
        return true;
    }

    internal static bool IsAdventureInteractionBlockedByModal(bool modalOpen, bool inputGateModalOpen,
        bool allowOpenModal)
        => !allowOpenModal && (modalOpen || inputGateModalOpen);

    /// <summary>採取専用の入力ゲートを解放する。ショップ・合成モーダルは同時に開けないため保持しない。</summary>
    private void EndGathering()
    {
        if (!_gathering)
            return;

        _gathering = false;
        _gatherTimeoutAt = 0f;
        ClearPendingGatherParticle();
        if (!_modalOpen)
            HudInputGate.IsModalOpen = false;
    }

    private void OpenModal(InteractionKind kind)
    {
        if (_gathering || HudInputGate.IsModalOpen)
            return;

        _inventory ??= FindFirstObjectByType<ClientInventorySystem>();
        _openModalKind = kind;

        FrostShopOverlayPresenter frostShop = GetComponent<FrostShopOverlayPresenter>() ??
            FindFirstObjectByType<FrostShopOverlayPresenter>();
        if (frostShop == null)
        {
            ShowFeedback("ショップ・合成画面を準備中です。");
            return;
        }

        _modalOpen = true;
        _client?.StopGameplayInputImmediately();
        SetCalloutVisible(false);
        if (kind == InteractionKind.Shop)
        {
            frostShop.OpenShop(onClosed: () => _modalOpen = false);
        }
        else
        {
            bool adventureMode = _client != null && _client.IsAdventureOperationMode;
            Action<string> craftOverride = adventureMode
                ? _ =>
                {
                    Interactable station = _interactables.Find(candidate => candidate.IsFixedAdventureNode &&
                        candidate.NodeId == AdventureWorldLayout.CraftingStationNodeId);
                    if (!BeginAdventureInteraction(station, allowOpenModal: true))
                        ShowFeedback("仕立て台の操作を開始できません。");
                }
                : null;
            frostShop.OpenCrafting(adventureMode, craftOverride, onClosed: () => _modalOpen = false);
        }
    }

    private void CloseModal()
    {
        if (!_modalOpen)
            return;

        FrostShopOverlayPresenter frostShop = GetComponent<FrostShopOverlayPresenter>() ??
            FindFirstObjectByType<FrostShopOverlayPresenter>();
        if (frostShop != null && frostShop.IsOpen)
            frostShop.Close();

        _modalOpen = false;
        HudInputGate.IsModalOpen = false;
    }

    private void RedrawOpenModal()
    {
        if (!_modalOpen)
            return;

        FrostShopOverlayPresenter frostShop = GetComponent<FrostShopOverlayPresenter>() ??
            FindFirstObjectByType<FrostShopOverlayPresenter>();
        if (frostShop != null && frostShop.IsOpen)
            frostShop.Refresh();
    }

    private void OnAdventureOperationCompleted(AdventureOperationResultPacket result)
    {
        if (!_gathering || result == null)
            return;

        // Shop/Craft も同じ input gate を使う。採取 context がない完了通知は従来どおり解除する。
        if (_pendingGatherParticle != null && !MatchesAdventureGatherResult(result))
            return;
        if (result.Succeeded && _pendingGatherParticle != null)
            EmitPendingGatherParticle();
        EndGathering();
        ShowFeedback(result.Succeeded ? "操作完了。状態を同期しました。" :
            (string.IsNullOrEmpty(result.Message) ? "操作は受理されませんでした。" : result.Message));
        if (_modalOpen)
            RedrawOpenModal();
    }

    private void OnGatherCompleted(ClientGatherResultView result)
    {
        if (result == null || (_pendingGatherParticle != null && !MatchesGatherResult(result)))
            return;

        if (_gathering && result.IsGranted)
            EmitPendingGatherParticle();
        EndGathering();

        if (result.IsCanonicalV2)
        {
            if (result.Recorded && string.Equals(result.Outcome, "Ok", System.StringComparison.Ordinal))
                ShowFeedback("採取が完了しました。");
            else
                ShowFeedback("採取できませんでした。");
            return;
        }

        switch (result.Result)
        {
            case 0:
                ShowFeedback($"採取成功: {MaterialName(result.MaterialId)} x{System.Math.Max(1L, result.GrantedCount)}");
                break;
            case 2:
                ShowFeedback($"採取はあと {result.RemainingCooldownSeconds:0.0} 秒です。");
                break;
            case 3:
                ShowFeedback("所持品がいっぱいです。");
                break;
            default:
                ShowFeedback("この素材は採取できません。");
                break;
        }
    }

    private void OpenTownServiceMenu(InteractionKind kind)
    {
        if (_client == null || _client.CurrentSessionState != Client.SessionState.Connected)
        {
            ShowFeedback("サービス接続を準備中です。");
            return;
        }

        FrostMenuShellPresenter frostMenu = _client.GetComponent<FrostMenuShellPresenter>() ??
            FindFirstObjectByType<FrostMenuShellPresenter>();
        string pageId = kind == InteractionKind.Quest ? "quest" : "guild";
        if (frostMenu == null || !frostMenu.TryOpenPage(pageId))
            ShowFeedback("サービスメニューを準備中です。");
    }

    /// <summary>要求時の node と zone binding を保持し、遅延応答を移動先の演出へ誤用しない。</summary>
    private void CapturePendingGatherParticle(Interactable interaction)
    {
        if (interaction?.Transform == null || interaction.Kind != InteractionKind.Gather)
            return;
        ClientProgressPendingCommand command = interaction.IsFixedAdventureNode ? null : _client?.PendingProgressCommand;
        _pendingGatherParticle = new PendingGatherParticle
        {
            Target = interaction.Transform,
            Kind = ResolveGatherParticleKind(interaction.MaterialId, interaction.GatherNodeId, interaction.NodeId),
            TransferGeneration = GetAdventureTransferGeneration(),
            SceneHandle = interaction.Transform.gameObject.scene.handle,
            ExpectedMaterialId = interaction.MaterialId ?? string.Empty,
            AdventureOperationSequence = interaction.IsFixedAdventureNode && _client != null
                ? _client.AdventureOperationInFlightSequence : 0L,
            CommandEpoch = command?.Metadata.CommandEpoch ?? 0,
            RequestedSequence = command?.Metadata.Sequence ?? 0,
            SuppressEmission = command == null && !interaction.IsFixedAdventureNode && _suppressUnfencedGatherParticles,
        };
    }

    private void EmitPendingGatherParticle()
    {
        if (!IsPendingGatherCurrent() || _pendingGatherParticle.SuppressEmission)
            return;
        Transform target = _pendingGatherParticle.Target;
        Renderer renderer = target.GetComponentInChildren<Renderer>();
        Vector3 position = renderer != null ? renderer.bounds.center : target.position;
        GameplayParticleRuntime.Emit(_pendingGatherParticle.Kind, position, Vector3.up);
    }

    private bool IsPendingGatherCurrent()
    {
        if (_pendingGatherParticle == null || _pendingGatherParticle.Target == null)
            return false;
        if (!_pendingGatherParticle.Target.gameObject.scene.isLoaded ||
            _pendingGatherParticle.Target.gameObject.scene.handle != _pendingGatherParticle.SceneHandle)
            return false;
        return _pendingGatherParticle.Target.gameObject.activeInHierarchy &&
            (_client == null || _pendingGatherParticle.TransferGeneration == GetAdventureTransferGeneration());
    }

    private void ClearPendingGatherParticle() => _pendingGatherParticle = null;

    private bool MatchesAdventureGatherResult(AdventureOperationResultPacket result)
        => _pendingGatherParticle != null && _pendingGatherParticle.AdventureOperationSequence > 0L &&
           result.OperationSequence == _pendingGatherParticle.AdventureOperationSequence;

    private bool MatchesGatherResult(ClientGatherResultView result)
    {
        if (_pendingGatherParticle == null)
            return false;
        if (result.IsCanonicalV2)
            return _pendingGatherParticle.RequestedSequence > 0 &&
                _pendingGatherParticle.RequestedSequence == result.RequestedSequence &&
                _pendingGatherParticle.CommandEpoch == result.CommandEpoch;
        if (_pendingGatherParticle.RequestedSequence > 0 || _pendingGatherParticle.AdventureOperationSequence > 0)
            return false;
        return string.IsNullOrEmpty(_pendingGatherParticle.ExpectedMaterialId) || string.IsNullOrEmpty(result.MaterialId) ||
            string.Equals(_pendingGatherParticle.ExpectedMaterialId, result.MaterialId, System.StringComparison.Ordinal);
    }

    internal static GameplayParticleKind ResolveGatherParticleKind(string materialId, string gatherNodeId, string nodeId)
    {
        string source = (materialId ?? string.Empty) + " " + (gatherNodeId ?? string.Empty) + " " + (nodeId ?? string.Empty);
        foreach (string token in source.Split(new[] { ' ', '_', '-' }, System.StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(token, "ore", System.StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "iron", System.StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "crystal", System.StringComparison.OrdinalIgnoreCase))
                return GameplayParticleKind.GatherOre;
            if (string.Equals(token, "wood", System.StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "tree", System.StringComparison.OrdinalIgnoreCase))
                return GameplayParticleKind.GatherWood;
        }
        return GameplayParticleKind.GatherHerb;
    }

    /// <summary>Frost モード用の現在の近接操作・フィードバック表示値。</summary>
    public FrostGatherPromptState CurrentFrostPrompt { get; private set; } = FrostGatherPromptState.Hidden;

    private void UpdatePrompt(Interactable nearest)
    {
        if (Time.unscaledTime < _feedbackUntil)
        {
            CurrentFrostPrompt = FrostGatherPromptViewModel.BuildFeedback(_feedback);
            return;
        }

        if (nearest == null)
        {
            CurrentFrostPrompt = FrostGatherPromptState.Hidden;
            return;
        }

        string action = DescribeInteraction(nearest);
        string keyName = GetInteractKeyName();
        CurrentFrostPrompt = FrostGatherPromptViewModel.BuildAction(keyName, action);
    }

    private void ShowFeedback(string message)
    {
        _feedback = message ?? string.Empty;
        _feedbackUntil = Time.unscaledTime + FeedbackDuration;
        CurrentFrostPrompt = FrostGatherPromptViewModel.BuildFeedback(_feedback);
    }

    private void SetCalloutVisible(bool visible)
    {
        if (!visible)
            CurrentFrostPrompt = FrostGatherPromptState.Hidden;
    }

    public static bool TryBuildCalloutGeometry(
        Vector2 screenPoint,
        Vector2 screenSize,
        Vector2 referenceResolution,
        float matchWidthOrHeight,
        out CalloutGeometry geometry)
    {
        if (screenSize.x <= 0f || screenSize.y <= 0f || referenceResolution.x <= 0f || referenceResolution.y <= 0f)
        {
            geometry = default;
            return false;
        }

        float widthScale = screenSize.x / referenceResolution.x;
        float heightScale = screenSize.y / referenceResolution.y;
        float logScale = Mathf.Lerp(Mathf.Log(widthScale), Mathf.Log(heightScale), Mathf.Clamp01(matchWidthOrHeight));
        float scale = Mathf.Exp(logScale);
        Vector2 canvasSize = screenSize / Mathf.Max(0.0001f, scale);
        Vector2 referencePoint = screenPoint / Mathf.Max(0.0001f, scale) - canvasSize * 0.5f;
        float halfWidth = canvasSize.x * 0.5f;
        float halfHeight = canvasSize.y * 0.5f;
        Vector2 anchor = new Vector2(
            Mathf.Clamp(referencePoint.x, -halfWidth + 28f, halfWidth - 28f),
            Mathf.Clamp(referencePoint.y, -halfHeight + 28f, halfHeight - 52f));
        bool pointsRight = anchor.x < halfWidth - 260f;
        float direction = pointsRight ? 1f : -1f;
        Vector2 elbow = anchor + new Vector2(56f * direction, 44f);
        Vector2 end = elbow + new Vector2(132f * direction, 0f);
        end.x = Mathf.Clamp(end.x, -halfWidth + 170f, halfWidth - 170f);
        Vector2 label = end + new Vector2(12f * direction, 24f);
        label.x = Mathf.Clamp(label.x, -halfWidth + 170f, halfWidth - 170f);
        label.y = Mathf.Clamp(label.y, -halfHeight + 40f, halfHeight - 40f);
        geometry = new CalloutGeometry(anchor, elbow, end, label, pointsRight);
        return true;
    }

    private void ResolveInventory()
    {
        if (_inventory != null)
            return;

        _inventory = GetComponent<ClientInventorySystem>() ?? FindFirstObjectByType<ClientInventorySystem>();
        if (_inventory == null)
            return;

        _inventory.InventoryChanged += RedrawOpenModal;
        _inventory.GatherCompleted += OnGatherCompleted;
    }

    private static Vector3 GroundPosition(Vector3 position)
    {
        if (Physics.Raycast(position + Vector3.up * GroundRayStartHeight, Vector3.down,
                out RaycastHit hit, GroundRayDistance, ~0, QueryTriggerInteraction.Ignore))
            position.y = hit.point.y;
        return position;
    }

    private static float VisualHeightOffset(PrimitiveType primitive, Vector3 scale) =>
        primitive == PrimitiveType.Capsule || primitive == PrimitiveType.Cylinder
            ? scale.y
            : scale.y * 0.5f;

    private static string DescribeInteraction(Interactable interaction)
    {
        if (interaction.ServicePoint != null || interaction.Kind is InteractionKind.Quest or InteractionKind.Guild)
            return interaction.Label;

        return interaction.Kind switch
        {
            InteractionKind.Shop => "ショップ",
            InteractionKind.Crafting => "合成",
            _ => $"{interaction.Label}を採取",
        };
    }

    private static string MaterialName(string materialId) => materialId switch
    {
        "material_wood" => "木材",
        "material_iron_ore" => "鉄鉱石",
        "material_herb" => "薬草",
        "material_fiber" => "繊維",
        "material_crystal" => "結晶",
        _ => materialId,
    };

    private static Key GetInteractKey() => ClientSettingsService.Instance != null
        ? ClientSettingsService.Instance.GetBoundKey(ClientSettingId.InteractKey)
        : Key.E;

    private static string GetInteractKeyName()
    {
        Key key = GetInteractKey();
        return key == Key.None ? "操作" : key.ToString();
    }
}
