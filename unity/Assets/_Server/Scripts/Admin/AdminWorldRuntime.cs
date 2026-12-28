using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Movement;
using Seamless.Admin;
using UnityEngine;

/// <summary>
/// Gateway が署名済み経路で渡した管理コマンドだけを、単一ゾーンの実行状態へ適用します。
/// ワールド変更は revision CAS、requestId 冪等キャッシュ、保存前の全件検査を通過した後にだけ公開します。
/// </summary>
public sealed class AdminWorldRuntime : MonoBehaviour, INetworkPacketHandler
{
    private const int MaximumCompletedRequests = 256;
    private const int MaximumWorldBytes = 1_000_000;
    private const int MaximumPlacements = 2_000;
    private const int MaximumObjectIdLength = 96;
    private const int SpawnDeadlineMilliseconds = 12_000;

    private sealed class RuntimeObject
    {
        public int EntityId;
        public GameObject Object;
        public WorldPlacementWire Placement;
    }

    private sealed class CompletedRequest
    {
        public string Fingerprint;
        public ZoneAdminResultPacket Result;
    }

    [Serializable]
    private sealed class WorldDocumentWire
    {
        public int SchemaVersion = 1;
        public string WorldId = "default";
        public long Revision;
        public WorldPlacementWire[] Placements = Array.Empty<WorldPlacementWire>();
        public EnemyTuningWire[] EnemyTuningOverrides = Array.Empty<EnemyTuningWire>();
        public long SavedAtUnixMilliseconds;
    }

    [Serializable]
    private sealed class WorldPlacementWire
    {
        public string ObjectId;
        public string ZoneName;
        public string PrefabId;
        public string Kind;
        public bool Persistent;
        public string EnemyDefinitionId;
        public int SpawnMaxAlive;
        public float SpawnRadius;
        public float PositionX, PositionY, PositionZ;
        public float RotationX, RotationY, RotationZ, RotationW = 1f;
        public float ScaleX = 1f, ScaleY = 1f, ScaleZ = 1f;
        public string MetadataJson;
    }

    [Serializable]
    private sealed class EnemyTuningWire
    {
        public string ZoneName;
        public string Scope;
        public string TargetId;
        public string EnemyTypeId;
        public int MaxHealth = -1;
        public int AttackDamage = -1;
        public float MoveSpeed = -1f;
        public float DetectionRadius = -1f;
        public float AttackCooldownSec = -1f;
        public int ExperienceReward = -1;
        public float RespawnDelaySec = -1f;
    }

    [Serializable]
    private sealed class TransferWire
    {
        public string PlayerUserId;
        public string DestinationZoneId;
        public string DestinationZoneInstanceId;
    }

    [Serializable]
    private sealed class WorldReferenceWire
    {
        public string WorldId;
        public string Target;
    }

    [Serializable]
    private sealed class DeleteWire { public string ObjectId; }

    private readonly Dictionary<string, RuntimeObject> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CompletedRequest> _completed = new(StringComparer.Ordinal);
    private readonly Queue<string> _completedOrder = new();
    private readonly List<EnemyTuningWire> _tuningOverrides = new();
    private bool _mutationInFlight;
    private AdminWorldZoneSpecificationDto[] _zoneSpecifications = Array.Empty<AdminWorldZoneSpecificationDto>();
    private Server _server;
    private GatewayConnector _connector;
    private long _revision;
    private string _worldId = "default";
    private string _worldPath;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Server server = FindFirstObjectByType<Server>();
        if (server != null && server.GetComponent<AdminWorldRuntime>() == null)
            server.gameObject.AddComponent<AdminWorldRuntime>();
    }

    private void Awake()
    {
        _server = GetComponent<Server>();
        _connector = GetComponent<GatewayConnector>();
        _server?.AddPacketHandler(this);
        _worldPath = ResolveWorldPath();
    }

    /// <summary>現在ゾーンに対応する、起動時またはロード済みワールド文書の scene specification を返します。</summary>
    public bool TryGetCurrentZoneSpecification(out AdminWorldZoneSpecificationDto specification)
    {
        foreach (AdminWorldZoneSpecificationDto zone in _zoneSpecifications)
        {
            if (zone != null && string.Equals(zone.ZoneName, _connector?.LogicalZoneName, StringComparison.Ordinal))
            {
                specification = new AdminWorldZoneSpecificationDto
                {
                    ZoneName = zone.ZoneName,
                    ClientScene = zone.ClientScene,
                    ServerScene = zone.ServerScene,
                };
                return true;
            }
        }
        specification = null;
        return false;
    }

    private void Start()
    {
        LoadStartupWorld();
    }

    private void OnDestroy()
    {
        foreach (RuntimeObject value in _objects.Values)
            Release(value);
        _objects.Clear();
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<ZoneAdminCommandPacket, NetPeer>(OnCommand);
    }

    private void OnCommand(ZoneAdminCommandPacket packet, NetPeer peer)
    {
        if (packet == null || peer == null || _server == null || _connector == null || !_connector.IsRegisteredGatewayPeer(peer))
            return;
        if (!string.Equals(packet.TargetZoneName, _connector.LogicalZoneName, StringComparison.Ordinal) ||
            !string.Equals(packet.TargetZoneInstanceId, _connector.ZoneIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(packet.TargetZoneBootLifecycleId, _connector.BootLifecycleId, StringComparison.Ordinal))
        {
            Send(peer, packet, false, "TargetZoneMismatch", "対象ゾーンがこの実行体と一致しません。", "{}");
            return;
        }
        if (string.IsNullOrWhiteSpace(packet.RequestId) || packet.RequestId.Length > MaximumObjectIdLength)
        {
            Send(peer, packet, false, "InvalidRequestId", "RequestId が不正です。", "{}");
            return;
        }
        if (_completed.TryGetValue(packet.RequestId, out CompletedRequest completed))
        {
            if (!string.Equals(completed.Fingerprint, RequestFingerprint(packet), StringComparison.Ordinal))
            {
                Send(peer, packet, false, "RequestIdConflict", "同じ RequestId に異なる操作内容は指定できません。", "{}");
                return;
            }
            completed.Result.CommandNonce = packet.CommandNonce;
            _server.SendControlPacket(peer, completed.Result);
            return;
        }
        if (_mutationInFlight && IsMutation(packet.Operation))
        {
            Send(peer, packet, false, "MutationInFlight", "先行する管理変更の完了を待ってください。", "{}");
            return;
        }
        if (packet.ExpectedRevision >= 0 && packet.ExpectedRevision != _revision && IsMutation(packet.Operation))
        {
            CacheAndSend(peer, packet, false, "RevisionConflict", "ワールドが他の操作で更新されています。再取得してください。", "{}");
            return;
        }

        try
        {
            switch (packet.Operation)
            {
                case AdminOperation.GetSnapshot:
                case AdminOperation.ListWorlds:
                case AdminOperation.GetWorldMetadata:
                    CacheAndSend(peer, packet, true, string.Empty, "Snapshot", JsonUtility.ToJson(ToSharedDocument(BuildDocument(includeTransient: true), includeTransient: true)));
                    return;
                case AdminOperation.GetCatalog:
                    CacheAndSend(peer, packet, true, string.Empty, "Catalog", BuildCatalogJson());
                    return;
                case AdminOperation.TransferPlayer:
                    ExecuteTransfer(peer, packet);
                    return;
                case AdminOperation.UpdateWorldObject:
                    ExecuteUpsert(peer, packet);
                    return;
                case AdminOperation.DeleteWorldObject:
                    ExecuteDelete(peer, packet);
                    return;
                case AdminOperation.UpdateEnemyTuning:
                    ExecuteTuning(peer, packet);
                    return;
                case AdminOperation.Observe:
                    ExecuteObserve(peer, packet);
                    return;
                case AdminOperation.SaveWorld:
                    ExecuteSave(peer, packet);
                    return;
                case AdminOperation.LoadWorld:
                    ExecuteLoad(peer, packet);
                    return;
                case AdminOperation.SpawnNpc:
                    ExecuteSpawnNpc(peer, packet);
                    return;
                // Gateway が非ゾーン操作を処理済みにして渡すため、ここでは成功を偽装しない。
                default:
                    CacheAndSend(peer, packet, false, "UnsupportedInZone", "この操作はゾーン実行体では処理できません。", "{}");
                    return;
            }
        }
        catch (Exception exception)
        {
            Debug.LogError($"[AdminWorldRuntime] command failed: {exception.GetType().Name}");
            CacheAndSend(peer, packet, false, "ExecutionFailed", "管理操作を適用できませんでした。", "{}");
        }
    }

    private void ExecuteTransfer(NetPeer peer, ZoneAdminCommandPacket packet)
    {
        TransferWire value = JsonUtility.FromJson<TransferWire>(packet.PayloadJson);
        if (value == null || string.IsNullOrWhiteSpace(value.PlayerUserId) || string.IsNullOrWhiteSpace(value.DestinationZoneId) ||
            !_connector.TryRequestAdminPlayerTransfer(value.PlayerUserId, value.DestinationZoneId))
        {
            CacheAndSend(peer, packet, false, "TransferRejected", "対象プレイヤーまたは移動先を確認してください。", "{}");
            return;
        }
        CacheAndSend(peer, packet, true, string.Empty, "TransferRequested", "{}");
    }

    private void ExecuteUpsert(NetPeer peer, ZoneAdminCommandPacket packet)
    {
        AdminWorldPlacementDto requested = JsonUtility.FromJson<AdminWorldPlacementDto>(packet.PayloadJson);
        WorldPlacementWire placement = requested == null ? null : ToWire(requested);
        if (!IsValidPlacement(placement, out string error))
        {
            CacheAndSend(peer, packet, false, "InvalidPlacement", error, "{}");
            return;
        }
        placement.ZoneName = _connector.LogicalZoneName;
        if (!Upsert(placement, out error))
        {
            CacheAndSend(peer, packet, false, "PlacementRejected", error, "{}");
            return;
        }
        _revision++;
        CacheAndSend(peer, packet, true, string.Empty, "WorldObjectUpdated", JsonUtility.ToJson(placement));
    }

    private void ExecuteDelete(NetPeer peer, ZoneAdminCommandPacket packet)
    {
        DeleteWire value = JsonUtility.FromJson<DeleteWire>(packet.PayloadJson);
        if (value == null || !_objects.Remove(value.ObjectId, out RuntimeObject existing))
        {
            CacheAndSend(peer, packet, false, "ObjectNotFound", "削除対象が見つかりません。", "{}");
            return;
        }
        Release(existing);
        _revision++;
        CacheAndSend(peer, packet, true, string.Empty, "WorldObjectDeleted", "{}");
    }

    private void ExecuteTuning(NetPeer peer, ZoneAdminCommandPacket packet)
    {
        AdminEnemyTuningOverrideDto requested = JsonUtility.FromJson<AdminEnemyTuningOverrideDto>(packet.PayloadJson);
        EnemyTuningWire value = requested == null ? null : ToWire(requested);
        if (!IsValidTuning(value))
        {
            CacheAndSend(peer, packet, false, "InvalidTuning", "敵パラメータが許容範囲外です。", "{}");
            return;
        }
        value.ZoneName = _connector.LogicalZoneName;
        int affected = ApplyTuning(value);
        if (!string.Equals(value.Scope, "Type", StringComparison.OrdinalIgnoreCase) && affected == 0)
        {
            CacheAndSend(peer, packet, false, "TuningTargetNotFound", "指定した敵またはスポナーが見つかりません。", "{}");
            return;
        }
        _tuningOverrides.RemoveAll(item => item.Scope == value.Scope && item.TargetId == value.TargetId && item.EnemyTypeId == value.EnemyTypeId);
        _tuningOverrides.Add(value);
        _revision++;
        CacheAndSend(peer, packet, true, string.Empty, "EnemyTuningUpdated", JsonUtility.ToJson(value));
    }

    private void ExecuteSave(NetPeer peer, ZoneAdminCommandPacket packet)
    {
        WorldReferenceWire reference = JsonUtility.FromJson<WorldReferenceWire>(packet.PayloadJson);
        if (reference != null && !string.IsNullOrWhiteSpace(reference.WorldId) && !AdminContractValidation.IsIdentifier(reference.WorldId))
        {
            CacheAndSend(peer, packet, false, "InvalidWorld", "WorldId が共有契約を満たしません。", "{}");
            return;
        }
        if (reference != null && !string.IsNullOrWhiteSpace(reference.WorldId))
            _worldId = reference.WorldId;
        WorldDocumentWire document = BuildDocument(includeTransient: false);
        AdminWorldDocumentDto snapshot = ToSharedDocument(document);
        if (!AdminContractValidation.IsWorldDocument(snapshot, out string validationError))
        {
            CacheAndSend(peer, packet, false, validationError, "保存対象ワールドが共有契約を満たしません。", "{}");
            return;
        }
        // 保存の正本は Gateway の versioned store。読み取り専用になりうる StreamingAssets へは書かない。
        CacheAndSend(peer, packet, true, string.Empty, "WorldSnapshot", JsonUtility.ToJson(snapshot));
    }

    private void ExecuteLoad(NetPeer peer, ZoneAdminCommandPacket packet)
    {
        AdminWorldDocumentDto shared = JsonUtility.FromJson<AdminWorldDocumentDto>(packet.PayloadJson);
        string error = string.Empty;
        if (!AdminContractValidation.IsWorldDocument(shared, out string sharedError) || !TryApplyDocument(ToWire(shared), out error))
        {
            CacheAndSend(peer, packet, false, string.IsNullOrEmpty(sharedError) ? "LoadRejected" : sharedError, error, "{}");
            return;
        }
        _zoneSpecifications = shared.ZoneSpecifications;
        // 保存時点の revision へ戻ると古い操作が再度通るため、ロードも新しい状態遷移として採番します。
        _revision++;
        CacheAndSend(peer, packet, true, string.Empty, "WorldLoaded", JsonUtility.ToJson(ToSharedDocument(BuildDocument(includeTransient: false))));
    }

    private async void ExecuteSpawnNpc(NetPeer peer, ZoneAdminCommandPacket packet)
    {
        if (_mutationInFlight)
        {
            Send(peer, packet, false, "MutationInFlight", "先行する管理変更の完了を待ってください。", "{}");
            return;
        }
        _mutationInFlight = true;
        ZoneAdminCommandPacket command = CopyCommand(packet);
        GameObject obj = null;
        int entityId = -1;
        bool committed = false;
        try
        {
        AdminWorldPlacementDto requested = JsonUtility.FromJson<AdminWorldPlacementDto>(command.PayloadJson);
        WorldPlacementWire placement = requested == null ? null : ToWire(requested);
        if (placement == null)
        {
            CacheAndSend(peer, command, false, "InvalidSpawn", "NPC 生成情報が不正です。", "{}");
            return;
        }
        placement.Kind = string.IsNullOrEmpty(placement.Kind) ? "Npc" : placement.Kind;
        // 直接召喚は一時個体だけを許可し、永続化はスポナーへ集約する。
        placement.Persistent = false;
        placement.ObjectId = string.IsNullOrEmpty(placement.ObjectId) ? Guid.NewGuid().ToString("N") : placement.ObjectId;
        placement.PrefabId = string.IsNullOrEmpty(placement.PrefabId) ? "Entity/Enemy" : placement.PrefabId;
        placement.ZoneName = _connector.LogicalZoneName;
        if (!IsValidPlacement(placement, out string error) || !string.Equals(placement.Kind, "Npc", StringComparison.OrdinalIgnoreCase))
        {
            CacheAndSend(peer, command, false, "SpawnRejected", error, "{}");
            return;
        }
        AdminEnemyCatalog catalog = Resources.Load<AdminEnemyCatalog>(AdminEnemyCatalog.ResourcePath);
        if (catalog == null || !catalog.TryGet(placement.EnemyDefinitionId, out EnemyDefinition definition))
        {
            CacheAndSend(peer, command, false, "SpawnRejected", "登録済み EnemyDefinition が見つかりません。", "{}");
            return;
        }
        Task<GameObject> instantiateTask = NetworkEntitySpawner.InstantiateAsync(definition.PrefabKey, PositionOf(placement));
        if (await Task.WhenAny(instantiateTask, Task.Delay(SpawnDeadlineMilliseconds)) != instantiateTask)
        {
            _ = ReleaseLateSpawnAsync(instantiateTask);
            CacheAndSend(peer, command, false, "SpawnTimedOut", "NPC プレハブ生成が時間内に完了しませんでした。", "{}");
            return;
        }
        obj = await instantiateTask;
        if (obj == null)
        {
            CacheAndSend(peer, command, false, "SpawnRejected", "NPC プレハブを生成できません。", "{}");
            return;
        }
        obj.transform.SetPositionAndRotation(PositionOf(placement), RotationOf(placement));
        obj.transform.localScale = ScaleOf(placement);
        entityId = NetworkEntityManager.SpawnEntityOnServer(obj);
        _connector.RegisterNpcEntity(entityId, definition.PrefabKey);
        FindFirstObjectByType<NpcDirector>()?.RegisterManagedMovement(entityId, obj);
        EnemyBase enemy = EnemySpawner.EnsureEnemyController(obj, definition);
        enemy?.Configure(definition, null);
        if (_objects.TryGetValue(placement.ObjectId, out RuntimeObject previous))
            Release(previous);
        _objects[placement.ObjectId] = new RuntimeObject { EntityId = entityId, Object = obj, Placement = placement };
        if (enemy != null)
            ApplyStoredTuning(enemy, null);
        _connector.RegisterAdminObjectState(new AdminObjectStatePacket
        {
            EntityId = entityId, ObjectId = placement.ObjectId, PrefabId = definition.PrefabKey,
            X = placement.PositionX, Y = placement.PositionY, Z = placement.PositionZ,
            RotX = placement.RotationX, RotY = placement.RotationY, RotZ = placement.RotationZ, RotW = placement.RotationW,
            ScaleX = placement.ScaleX, ScaleY = placement.ScaleY, ScaleZ = placement.ScaleZ, WorldRevision = _revision + 1,
        });
        _connector.PublishMovementUpdate(entityId, new MoveUpdatePacket
        {
            EntityId = entityId, PositionX = obj.transform.position.x, PositionY = obj.transform.position.y, PositionZ = obj.transform.position.z,
        }, forceSend: true);
        _revision++;
        committed = true;
        CacheAndSend(peer, command, true, string.Empty, "NpcSpawned", JsonUtility.ToJson(placement));
        }
        catch (Exception exception)
        {
            Debug.LogError($"[AdminWorldRuntime] NPC spawn failed: {exception.GetType().Name}");
            if (!committed && obj != null)
            {
                if (entityId >= 0)
                {
                    _connector.UnregisterNpcEntity(entityId);
                    NetworkEntityManager.RemoveEntity(entityId);
                }
                else
                    NetworkEntitySpawner.Release(obj);
            }
            CacheAndSend(peer, command, false, "SpawnRejected", "NPC の生成に失敗しました。", "{}");
        }
        finally
        {
            _mutationInFlight = false;
        }
    }

    private void ExecuteObserve(NetPeer peer, ZoneAdminCommandPacket packet)
    {
        AdminObserveRequest value = JsonUtility.FromJson<AdminObserveRequest>(packet.PayloadJson);
        if (value == null || !_connector.TrySetAdminObservation(packet.AdminUserId, new Vector3(value.CenterX, value.CenterY, value.CenterZ), value.Radius))
        {
            Send(peer, packet, false, "ObserveRejected", "観測中心を更新できません。", "{}");
            return;
        }
        Send(peer, packet, true, string.Empty, "ObservationUpdated", "{}");
    }

    private bool Upsert(WorldPlacementWire placement, out string error)
    {
        error = string.Empty;
        if (string.Equals(placement.Kind, "Spawner", StringComparison.OrdinalIgnoreCase))
        {
            AdminEnemyCatalog catalog = Resources.Load<AdminEnemyCatalog>(AdminEnemyCatalog.ResourcePath);
            if (catalog == null || !catalog.TryGet(placement.EnemyDefinitionId, out EnemyDefinition definition))
            {
                error = "登録済み EnemyDefinition が見つかりません。";
                return false;
            }
            GameObject spawnerObject = new($"AdminSpawner_{placement.ObjectId}");
            spawnerObject.transform.SetPositionAndRotation(PositionOf(placement), RotationOf(placement));
            EnemySpawner spawner = spawnerObject.AddComponent<EnemySpawner>();
            spawner.AdminWorldObjectId = placement.ObjectId;
            spawner.Configure(definition, placement.SpawnMaxAlive, placement.SpawnRadius);
            spawner.EnemySpawned += (enemy, _) => ApplyStoredTuning(enemy, spawner);
            if (_objects.TryGetValue(placement.ObjectId, out RuntimeObject existingSpawner))
                Release(existingSpawner);
            _objects[placement.ObjectId] = new RuntimeObject { Object = spawnerObject, EntityId = -1, Placement = placement };
            return true;
        }

        if (!AdminBuiltinObjectFactory.IsRegistered(placement.PrefabId))
        {
            error = "未登録の配置プレハブです。";
            return false;
        }
        GameObject obj = AdminBuiltinObjectFactory.Create(placement.PrefabId, PositionOf(placement), RotationOf(placement), ScaleOf(placement));
        if (_objects.TryGetValue(placement.ObjectId, out RuntimeObject existingObject))
            Release(existingObject);
        int entityId = NetworkEntityManager.SpawnEntityOnServer(obj);
        _connector.RegisterNpcEntity(entityId, placement.PrefabId);
        _connector.RegisterAdminObjectState(new AdminObjectStatePacket
        {
            EntityId = entityId, ObjectId = placement.ObjectId, PrefabId = placement.PrefabId,
            X = placement.PositionX, Y = placement.PositionY, Z = placement.PositionZ,
            RotX = placement.RotationX, RotY = placement.RotationY, RotZ = placement.RotationZ, RotW = placement.RotationW,
            ScaleX = placement.ScaleX, ScaleY = placement.ScaleY, ScaleZ = placement.ScaleZ, WorldRevision = _revision + 1,
        });
        _connector.PublishMovementUpdate(entityId, new MoveUpdatePacket { EntityId = entityId, PositionX = obj.transform.position.x, PositionY = obj.transform.position.y, PositionZ = obj.transform.position.z }, forceSend: true);
        _objects[placement.ObjectId] = new RuntimeObject { Object = obj, EntityId = entityId, Placement = placement };
        return true;
    }

    private void Release(RuntimeObject value)
    {
        if (value == null)
            return;
        if (value.EntityId >= 0)
        {
            _connector?.UnregisterNpcEntity(value.EntityId);
            NetworkEntityManager.RemoveEntity(value.EntityId);
            return;
        }
        if (value.Object != null)
            Destroy(value.Object);
    }

    private int ApplyTuning(EnemyTuningWire tuning)
    {
        int affected = 0;
        EnemyRuntimeTuning runtime = new EnemyRuntimeTuning
        {
            MaxHealth = tuning.MaxHealth, AttackDamage = tuning.AttackDamage, MoveSpeed = tuning.MoveSpeed,
            DetectionRadius = tuning.DetectionRadius, AttackCooldownSec = tuning.AttackCooldownSec,
            ExperienceReward = tuning.ExperienceReward, RespawnDelaySec = tuning.RespawnDelaySec,
        }.Clamp();
        foreach (EnemyBase enemy in FindObjectsByType<EnemyBase>(FindObjectsSortMode.None))
            if (MatchesEnemy(tuning, enemy))
            {
                enemy.ApplyAdminTuning(runtime);
                affected++;
                if (enemy.EntityId >= 0)
                    _connector.BroadcastHealthSnapshot(enemy.EntityId, enemy.gameObject);
            }
        foreach (EnemySpawner spawner in FindObjectsByType<EnemySpawner>(FindObjectsSortMode.None))
            if (Matches(tuning, spawner.AdminWorldObjectId, spawner.Definition != null ? spawner.Definition.EnemyId : string.Empty))
            {
                spawner.ApplyAdminRespawnDelay(runtime.RespawnDelaySec);
                affected++;
                if (string.Equals(tuning.Scope, "Spawner", StringComparison.OrdinalIgnoreCase))
                    foreach (EnemyBase child in FindObjectsByType<EnemyBase>(FindObjectsSortMode.None))
                        if (spawner.Owns(child))
                        {
                            child.ApplyAdminTuning(runtime);
                            if (child.EntityId >= 0)
                                _connector.BroadcastHealthSnapshot(child.EntityId, child.gameObject);
                        }
            }
        return affected;
    }

    private void ApplyStoredTuning(EnemyBase enemy, EnemySpawner spawner)
    {
        foreach (EnemyTuningWire tuning in _tuningOverrides)
        {
            bool enemyMatch = enemy != null && MatchesEnemy(tuning, enemy);
            bool spawnerMatch = spawner != null && Matches(tuning, spawner.AdminWorldObjectId, spawner.Definition != null ? spawner.Definition.EnemyId : string.Empty);
            if (!enemyMatch && !spawnerMatch)
                continue;
            var runtime = new EnemyRuntimeTuning
            {
                MaxHealth = tuning.MaxHealth, AttackDamage = tuning.AttackDamage, MoveSpeed = tuning.MoveSpeed,
                DetectionRadius = tuning.DetectionRadius, AttackCooldownSec = tuning.AttackCooldownSec,
                ExperienceReward = tuning.ExperienceReward, RespawnDelaySec = tuning.RespawnDelaySec,
            }.Clamp();
            enemy?.ApplyAdminTuning(runtime);
            if (enemy != null && enemy.EntityId >= 0)
                _connector.BroadcastHealthSnapshot(enemy.EntityId, enemy.gameObject);
            spawner?.ApplyAdminRespawnDelay(runtime.RespawnDelaySec);
        }
    }

    private static bool Matches(EnemyTuningWire tuning, string objectId, string enemyId)
        => string.Equals(tuning.Scope, "Type", StringComparison.OrdinalIgnoreCase)
            ? string.Equals(tuning.EnemyTypeId, enemyId, StringComparison.Ordinal)
            : string.Equals(tuning.TargetId, objectId, StringComparison.Ordinal);

    private bool MatchesEnemy(EnemyTuningWire tuning, EnemyBase enemy)
    {
        if (enemy == null)
            return false;
        if (string.Equals(tuning.Scope, "Type", StringComparison.OrdinalIgnoreCase))
            return string.Equals(tuning.EnemyTypeId, enemy.Definition != null ? enemy.Definition.EnemyId : string.Empty, StringComparison.Ordinal);
        if (!string.Equals(tuning.Scope, "Entity", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(tuning.TargetId, enemy.EntityId.ToString(), StringComparison.Ordinal))
            return true;
        foreach (KeyValuePair<string, RuntimeObject> entry in _objects)
            if (entry.Value.EntityId == enemy.EntityId)
                return string.Equals(tuning.TargetId, entry.Key, StringComparison.Ordinal);
        return false;
    }

    private WorldDocumentWire BuildDocument(bool includeTransient)
    {
        var placements = new List<WorldPlacementWire>();
        foreach (RuntimeObject value in _objects.Values)
            if (includeTransient || value.Placement.Persistent)
                placements.Add(value.Placement);
        return new WorldDocumentWire
        {
            WorldId = _worldId, Revision = _revision, Placements = placements.ToArray(),
            EnemyTuningOverrides = _tuningOverrides.ToArray(), SavedAtUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
    }

    private void LoadStartupWorld()
    {
        if (!File.Exists(_worldPath))
            return;
        try
        {
            AdminWorldDocumentDto shared = JsonUtility.FromJson<AdminWorldDocumentDto>(File.ReadAllText(_worldPath));
            if (!AdminContractValidation.IsWorldDocument(shared, out string error) || !TryApplyDocument(ToWire(shared), out error))
            {
                Debug.LogError($"[AdminWorldRuntime] startup world rejected: {error}");
                return;
            }
            _zoneSpecifications = shared.ZoneSpecifications;
        }
        catch (Exception exception)
        {
            Debug.LogError($"[AdminWorldRuntime] startup world read failed: {exception.GetType().Name}");
        }
    }

    private bool TryApplyDocument(WorldDocumentWire document, out string error)
    {
        if (!IsValidDocument(document, out error))
            return false;
        if (!CanInstantiateDocument(document, out error))
            return false;
        var placements = new List<WorldPlacementWire>();
        foreach (WorldPlacementWire placement in document.Placements)
            if (string.Equals(placement.ZoneName, _connector.LogicalZoneName, StringComparison.Ordinal))
                placements.Add(placement);

        // 既存状態を公開したまま、先に全 GameObject と定義参照を準備する。ここで失敗した場合は
        // staged だけを破棄するため、ロード失敗で現在のワールドが消えることはありません。
        var staged = new List<RuntimeObject>(placements.Count);
        foreach (WorldPlacementWire placement in placements)
        {
            if (TryStagePlacement(placement, out RuntimeObject value, out error))
            {
                staged.Add(value);
                continue;
            }
            foreach (RuntimeObject created in staged)
                ReleaseStaged(created);
            return false;
        }

        foreach (RuntimeObject old in _objects.Values)
            Release(old);
        _objects.Clear();
        _tuningOverrides.Clear();
        foreach (RuntimeObject value in staged)
        {
            ActivateStaged(value);
            _objects.Add(value.Placement.ObjectId, value);
        }
        foreach (EnemyTuningWire tuning in document.EnemyTuningOverrides ?? Array.Empty<EnemyTuningWire>())
            if (string.Equals(tuning.ZoneName, _connector.LogicalZoneName, StringComparison.Ordinal))
                _tuningOverrides.Add(tuning);
        foreach (EnemyTuningWire tuning in _tuningOverrides)
            ApplyTuning(tuning);
        _worldId = document.WorldId;
        _revision = Math.Max(_revision, document.Revision);
        error = string.Empty;
        return true;
    }

    private bool TryStagePlacement(WorldPlacementWire placement, out RuntimeObject value, out string error)
    {
        value = null;
        error = string.Empty;
        if (string.Equals(placement.Kind, "Spawner", StringComparison.OrdinalIgnoreCase))
        {
            AdminEnemyCatalog catalog = Resources.Load<AdminEnemyCatalog>(AdminEnemyCatalog.ResourcePath);
            if (catalog == null || !catalog.TryGet(placement.EnemyDefinitionId, out EnemyDefinition definition))
            {
                error = "保存ワールドの EnemyDefinition が見つかりません。";
                return false;
            }

            GameObject spawnerObject = new($"AdminSpawner_{placement.ObjectId}");
            spawnerObject.SetActive(false);
            spawnerObject.transform.SetPositionAndRotation(PositionOf(placement), RotationOf(placement));
            spawnerObject.transform.localScale = ScaleOf(placement);
            EnemySpawner spawner = spawnerObject.AddComponent<EnemySpawner>();
            spawner.AdminWorldObjectId = placement.ObjectId;
            spawner.Configure(definition, placement.SpawnMaxAlive, placement.SpawnRadius);
            spawner.EnemySpawned += (enemy, _) => ApplyStoredTuning(enemy, spawner);
            value = new RuntimeObject { Object = spawnerObject, EntityId = -1, Placement = placement };
            return true;
        }

        if (string.Equals(placement.Kind, "Npc", StringComparison.OrdinalIgnoreCase))
        {
            error = "一時 NPC は保存ワールドから復元できません。スポナーを使用してください。";
            return false;
        }

        GameObject obj = AdminBuiltinObjectFactory.Create(placement.PrefabId, PositionOf(placement), RotationOf(placement), ScaleOf(placement));
        if (obj == null)
        {
            error = "保存ワールドの配置プレハブが登録されていません。";
            return false;
        }
        obj.SetActive(false);
        value = new RuntimeObject { Object = obj, EntityId = -1, Placement = placement };
        return true;
    }

    private void ActivateStaged(RuntimeObject value)
    {
        value.Object.SetActive(true);
        if (string.Equals(value.Placement.Kind, "Spawner", StringComparison.OrdinalIgnoreCase))
            return;

        int entityId = NetworkEntityManager.SpawnEntityOnServer(value.Object);
        value.EntityId = entityId;
        _connector.RegisterNpcEntity(entityId, value.Placement.PrefabId);
        _connector.RegisterAdminObjectState(new AdminObjectStatePacket
        {
            EntityId = entityId, ObjectId = value.Placement.ObjectId, PrefabId = value.Placement.PrefabId,
            X = value.Placement.PositionX, Y = value.Placement.PositionY, Z = value.Placement.PositionZ,
            RotX = value.Placement.RotationX, RotY = value.Placement.RotationY, RotZ = value.Placement.RotationZ, RotW = value.Placement.RotationW,
            ScaleX = value.Placement.ScaleX, ScaleY = value.Placement.ScaleY, ScaleZ = value.Placement.ScaleZ, WorldRevision = _revision + 1,
        });
        _connector.PublishMovementUpdate(entityId, new MoveUpdatePacket
        {
            EntityId = entityId, PositionX = value.Object.transform.position.x, PositionY = value.Object.transform.position.y, PositionZ = value.Object.transform.position.z,
        }, forceSend: true);
    }

    private static void ReleaseStaged(RuntimeObject value)
    {
        if (value?.Object != null)
            UnityEngine.Object.Destroy(value.Object);
    }

    private static bool CanInstantiateDocument(WorldDocumentWire document, out string error)
    {
        error = string.Empty;
        AdminEnemyCatalog catalog = Resources.Load<AdminEnemyCatalog>(AdminEnemyCatalog.ResourcePath);
        foreach (WorldPlacementWire placement in document.Placements)
        {
            if (string.Equals(placement.Kind, "Spawner", StringComparison.OrdinalIgnoreCase))
            {
                if (catalog == null || !catalog.TryGet(placement.EnemyDefinitionId, out _))
                {
                    error = "保存ワールドの EnemyDefinition が見つかりません。";
                    return false;
                }
            }
            else if (string.Equals(placement.Kind, "Npc", StringComparison.OrdinalIgnoreCase))
            {
                error = "一時 NPC は保存ワールドに含められません。";
                return false;
            }
            else if (!AdminBuiltinObjectFactory.IsRegistered(placement.PrefabId))
            {
                error = "保存ワールドの配置プレハブが登録されていません。";
                return false;
            }
        }
        return true;
    }

    private static bool TryReadWorld(string path, out WorldDocumentWire document, out string error)
    {
        document = null; error = string.Empty;
        if (!File.Exists(path)) { error = "保存ワールドが見つかりません。"; return false; }
        FileInfo file = new(path);
        if (file.Length > MaximumWorldBytes) { error = "ワールドファイルが上限を超えています。"; return false; }
        try
        {
            AdminWorldDocumentDto shared = JsonUtility.FromJson<AdminWorldDocumentDto>(File.ReadAllText(path));
            if (!AdminContractValidation.IsWorldDocument(shared, out error))
                return false;
            document = ToWire(shared);
        }
        catch { error = "ワールド JSON を読めません。"; return false; }
        return document != null;
    }

    private static bool IsValidDocument(WorldDocumentWire document, out string error)
    {
        error = string.Empty;
        if (document == null || string.IsNullOrWhiteSpace(document.WorldId) || document.Placements == null || document.Placements.Length > MaximumPlacements)
        { error = "ワールド文書のヘッダーまたは配置数が不正です。"; return false; }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (WorldPlacementWire placement in document.Placements)
        {
            if (!IsValidPlacement(placement, out error) || !ids.Add(placement.ObjectId))
            { error = string.IsNullOrEmpty(error) ? "ObjectId が重複しています。" : error; return false; }
        }
        foreach (EnemyTuningWire tuning in document.EnemyTuningOverrides ?? Array.Empty<EnemyTuningWire>())
            if (!IsValidTuning(tuning)) { error = "敵調整が不正です。"; return false; }
        return true;
    }

    private AdminWorldDocumentDto ToSharedDocument(WorldDocumentWire document, bool includeTransient = false)
    {
        EnsureCurrentZoneSpecification();
        var placements = new List<AdminWorldPlacementDto>();
        foreach (WorldPlacementWire placement in document.Placements)
        {
            if (!includeTransient && !placement.Persistent)
                continue;
            placements.Add(new AdminWorldPlacementDto
            {
                ObjectId = placement.ObjectId, ZoneName = placement.ZoneName, PrefabId = placement.PrefabId,
                Kind = ParseKind(placement.Kind), Persistent = placement.Persistent, EnemyDefinitionId = placement.EnemyDefinitionId,
                SpawnMaxAlive = placement.SpawnMaxAlive, SpawnRadius = placement.SpawnRadius,
                PositionX = placement.PositionX, PositionY = placement.PositionY, PositionZ = placement.PositionZ,
                RotationX = placement.RotationX, RotationY = placement.RotationY, RotationZ = placement.RotationZ, RotationW = placement.RotationW,
                ScaleX = placement.ScaleX, ScaleY = placement.ScaleY, ScaleZ = placement.ScaleZ, MetadataJson = placement.MetadataJson ?? string.Empty,
            });
        }
        var tuning = new List<AdminEnemyTuningOverrideDto>();
        foreach (EnemyTuningWire value in document.EnemyTuningOverrides)
        {
            if (!string.Equals(value.ZoneName, _connector.LogicalZoneName, StringComparison.Ordinal))
                continue;
            if (string.Equals(value.Scope, "Entity", StringComparison.OrdinalIgnoreCase))
                continue;
            tuning.Add(new AdminEnemyTuningOverrideDto
            {
                ZoneName = value.ZoneName, Scope = value.Scope, TargetId = value.TargetId, EnemyDefinitionId = value.EnemyTypeId,
                MaxHealth = value.MaxHealth, AttackDamage = value.AttackDamage, MoveSpeed = value.MoveSpeed,
                DetectionRadius = value.DetectionRadius, AttackCooldownSec = value.AttackCooldownSec,
                ExperienceReward = value.ExperienceReward, RespawnDelaySec = value.RespawnDelaySec,
            });
        }
        AdminWorldZoneSpecificationDto currentZone = null;
        foreach (AdminWorldZoneSpecificationDto zone in _zoneSpecifications)
            if (zone != null && string.Equals(zone.ZoneName, _connector.LogicalZoneName, StringComparison.Ordinal))
            {
                currentZone = zone;
                break;
            }
        return new AdminWorldDocumentDto
        {
            SchemaVersion = 1, WorldId = document.WorldId, Revision = document.Revision, SourceRevision = _revision,
            SavedAtUnixMilliseconds = document.SavedAtUnixMilliseconds, ZoneSpecifications = currentZone == null ? Array.Empty<AdminWorldZoneSpecificationDto>() : new[] { currentZone },
            Placements = placements.ToArray(), EnemyTuningOverrides = tuning.ToArray(),
        };
    }

    private static WorldDocumentWire ToWire(AdminWorldDocumentDto source)
    {
        var placements = new List<WorldPlacementWire>();
        foreach (AdminWorldPlacementDto value in source.Placements)
            placements.Add(new WorldPlacementWire
            {
                ObjectId = value.ObjectId, ZoneName = value.ZoneName, PrefabId = value.PrefabId, Kind = value.Kind.ToString(), Persistent = value.Persistent,
                EnemyDefinitionId = value.EnemyDefinitionId, SpawnMaxAlive = value.SpawnMaxAlive, SpawnRadius = value.SpawnRadius,
                PositionX = value.PositionX, PositionY = value.PositionY, PositionZ = value.PositionZ,
                RotationX = value.RotationX, RotationY = value.RotationY, RotationZ = value.RotationZ, RotationW = value.RotationW,
                ScaleX = value.ScaleX, ScaleY = value.ScaleY, ScaleZ = value.ScaleZ, MetadataJson = value.MetadataJson,
            });
        var tuning = new List<EnemyTuningWire>();
        foreach (AdminEnemyTuningOverrideDto value in source.EnemyTuningOverrides)
            tuning.Add(new EnemyTuningWire { ZoneName = value.ZoneName, Scope = value.Scope, TargetId = value.TargetId, EnemyTypeId = value.EnemyDefinitionId, MaxHealth = Mathf.RoundToInt(value.MaxHealth), AttackDamage = Mathf.RoundToInt(value.AttackDamage), MoveSpeed = value.MoveSpeed, DetectionRadius = value.DetectionRadius, AttackCooldownSec = value.AttackCooldownSec, ExperienceReward = value.ExperienceReward, RespawnDelaySec = value.RespawnDelaySec });
        return new WorldDocumentWire { SchemaVersion = source.SchemaVersion, WorldId = source.WorldId, Revision = source.SourceRevision, Placements = placements.ToArray(), EnemyTuningOverrides = tuning.ToArray(), SavedAtUnixMilliseconds = source.SavedAtUnixMilliseconds };
    }

    private static WorldPlacementWire ToWire(AdminWorldPlacementDto value) => new()
    {
        ObjectId = value.ObjectId, ZoneName = value.ZoneName, PrefabId = value.PrefabId, Kind = value.Kind.ToString(), Persistent = value.Persistent,
        EnemyDefinitionId = value.EnemyDefinitionId, SpawnMaxAlive = value.SpawnMaxAlive, SpawnRadius = value.SpawnRadius,
        PositionX = value.PositionX, PositionY = value.PositionY, PositionZ = value.PositionZ,
        RotationX = value.RotationX, RotationY = value.RotationY, RotationZ = value.RotationZ, RotationW = value.RotationW,
        ScaleX = value.ScaleX, ScaleY = value.ScaleY, ScaleZ = value.ScaleZ, MetadataJson = value.MetadataJson,
    };

    private static EnemyTuningWire ToWire(AdminEnemyTuningOverrideDto value) => new()
    {
        ZoneName = value.ZoneName, Scope = value.Scope, TargetId = value.TargetId, EnemyTypeId = value.EnemyDefinitionId,
        MaxHealth = Mathf.RoundToInt(value.MaxHealth), AttackDamage = Mathf.RoundToInt(value.AttackDamage), MoveSpeed = value.MoveSpeed,
        DetectionRadius = value.DetectionRadius, AttackCooldownSec = value.AttackCooldownSec,
        ExperienceReward = value.ExperienceReward, RespawnDelaySec = value.RespawnDelaySec,
    };

    private static AdminWorldPlacementKind ParseKind(string value) => Enum.TryParse(value, true, out AdminWorldPlacementKind kind) ? kind : AdminWorldPlacementKind.Object;

    private void EnsureCurrentZoneSpecification()
    {
        foreach (AdminWorldZoneSpecificationDto zone in _zoneSpecifications)
            if (zone != null && string.Equals(zone.ZoneName, _connector.LogicalZoneName, StringComparison.Ordinal))
                return;
        AdminWorldSceneCatalog catalog = Resources.Load<AdminWorldSceneCatalog>(AdminWorldSceneCatalog.ResourcePath);
        if (catalog != null && catalog.TryGet(gameObject.scene.name, _connector.LogicalZoneName, out AdminWorldZoneSpecificationDto specification))
            _zoneSpecifications = new[] { specification };
    }

    private static bool IsValidPlacement(WorldPlacementWire value, out string error)
    {
        error = string.Empty;
        if (value == null || !AdminContractValidation.IsIdentifier(value.ObjectId) || !AdminContractValidation.IsIdentifier(value.ZoneName) ||
            !AdminContractValidation.IsPayloadJson(value.MetadataJson ?? string.Empty) ||
            !Finite(value.PositionX, value.PositionY, value.PositionZ, value.RotationX, value.RotationY, value.RotationZ, value.RotationW, value.ScaleX, value.ScaleY, value.ScaleZ) ||
            value.ScaleX <= 0f || value.ScaleY <= 0f || value.ScaleZ <= 0f || value.ScaleX > 100f || value.ScaleY > 100f || value.ScaleZ > 100f)
        { error = "ObjectId、ゾーン、座標またはスケールが不正です。"; return false; }
        float rotationMagnitude = value.RotationX * value.RotationX + value.RotationY * value.RotationY + value.RotationZ * value.RotationZ + value.RotationW * value.RotationW;
        if (Mathf.Abs(rotationMagnitude - 1f) > 0.001f)
        {
            error = "回転は単位クォータニオンで指定してください。";
            return false;
        }
        if (string.Equals(value.Kind, "Spawner", StringComparison.OrdinalIgnoreCase))
            return AdminContractValidation.IsCatalogKey(value.EnemyDefinitionId) && value.SpawnMaxAlive is >= 0 and <= 10_000 && value.SpawnRadius >= 0f;
        if (string.Equals(value.Kind, "Npc", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrWhiteSpace(value.EnemyDefinitionId) && AdminContractValidation.IsCatalogKey(value.EnemyDefinitionId);
        return AdminBuiltinObjectFactory.IsRegistered(value.PrefabId);
    }

    private static bool IsValidTuning(EnemyTuningWire value)
    {
        if (value == null || !AdminContractValidation.IsCatalogKey(value.EnemyTypeId) ||
            value.MaxHealth is < 1 or > 1_000_000 || value.AttackDamage is < 0 or > 1_000_000 || value.ExperienceReward is < 0 or > 1_000_000 ||
            value.MoveSpeed is < 0f or > 1_000f || value.DetectionRadius is < 0f or > 10_000f || value.AttackCooldownSec is < 0f or > 300f || value.RespawnDelaySec is < 0f or > 86_400f)
            return false;
        return value.Scope switch
        {
            "Type" => true,
            "Entity" or "Spawner" => !string.IsNullOrWhiteSpace(value.TargetId),
            _ => false,
        };
    }

    private static bool Finite(params float[] values)
    {
        foreach (float value in values) if (float.IsNaN(value) || float.IsInfinity(value)) return false;
        return true;
    }

    private static Vector3 PositionOf(WorldPlacementWire value) => new(value.PositionX, value.PositionY, value.PositionZ);
    private static Quaternion RotationOf(WorldPlacementWire value) => new(value.RotationX, value.RotationY, value.RotationZ, value.RotationW);
    private static Vector3 ScaleOf(WorldPlacementWire value) => new(value.ScaleX, value.ScaleY, value.ScaleZ);
    private static bool IsMutation(AdminOperation operation) => operation is not AdminOperation.GetSnapshot and not AdminOperation.ListWorlds and not AdminOperation.GetWorldMetadata and not AdminOperation.GetCatalog and not AdminOperation.Observe;
    private string ResolveWorldPath() => LaunchArgs.GetString("-adminWorld", Path.Combine(Application.streamingAssetsPath, "AdminWorld", "world.json"));
    private string BuildCatalogJson() => "{\"objects\":[\"Admin/Builtin/Cube\",\"Admin/Builtin/Sphere\",\"Admin/Builtin/Cylinder\"]}";

    private void CacheAndSend(NetPeer peer, ZoneAdminCommandPacket request, bool succeeded, string errorCode, string message, string payloadJson)
    {
        if (!AdminContractValidation.IsPayloadJson(payloadJson))
        {
            succeeded = false;
            errorCode = "PayloadTooLarge";
            message = "応答が制御パケット上限を超えています。";
            payloadJson = "{}";
        }
        var result = new ZoneAdminResultPacket { RequestId = request.RequestId, CommandNonce = request.CommandNonce, Succeeded = succeeded, ErrorCode = errorCode, Message = message, WorldId = _worldId, WorldRevision = _revision, PayloadJson = payloadJson };
        _completed[request.RequestId] = new CompletedRequest { Fingerprint = RequestFingerprint(request), Result = result };
        _completedOrder.Enqueue(request.RequestId);
        while (_completedOrder.Count > MaximumCompletedRequests) _completed.Remove(_completedOrder.Dequeue());
        _server.SendControlPacket(peer, result);
    }

    private void Send(NetPeer peer, ZoneAdminCommandPacket request, bool succeeded, string errorCode, string message, string payloadJson)
    {
        if (!AdminContractValidation.IsPayloadJson(payloadJson))
        {
            succeeded = false;
            errorCode = "PayloadTooLarge";
            message = "応答が制御パケット上限を超えています。";
            payloadJson = "{}";
        }
        _server.SendControlPacket(peer, new ZoneAdminResultPacket { RequestId = request.RequestId, CommandNonce = request.CommandNonce, Succeeded = succeeded, ErrorCode = errorCode, Message = message, WorldId = _worldId, WorldRevision = _revision, PayloadJson = payloadJson });
    }

    private static string RequestFingerprint(ZoneAdminCommandPacket packet)
        => string.Concat(packet.AdminUserId, "|", packet.Operation, "|", packet.TargetZoneName, "|", packet.TargetZoneInstanceId, "|", packet.TargetZoneBootLifecycleId, "|", packet.ExpectedRevision, "|", packet.PayloadJson);

    private static ZoneAdminCommandPacket CopyCommand(ZoneAdminCommandPacket source) => new()
    {
        RequestId = source.RequestId, AdminUserId = source.AdminUserId, Operation = source.Operation,
        TargetZoneName = source.TargetZoneName, TargetZoneInstanceId = source.TargetZoneInstanceId,
        TargetZoneBootLifecycleId = source.TargetZoneBootLifecycleId, ExpectedRevision = source.ExpectedRevision,
        PayloadJson = source.PayloadJson, CommandNonce = source.CommandNonce,
    };

    private static async Task ReleaseLateSpawnAsync(Task<GameObject> instantiateTask)
    {
        try
        {
            GameObject delayed = await instantiateTask;
            if (delayed != null)
                NetworkEntitySpawner.Release(delayed);
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"[AdminWorldRuntime] timed-out NPC spawn ended with {exception.GetType().Name}");
        }
    }
}
